// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using JIM.Application.Resources;
using JIM.Application.Localisation;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using JIM.Application;
using JIM.Application.Diagnostics;
using JIM.Application.Interfaces;
using JIM.Application.Servers;
using JIM.Application.Services;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;
using JIM.Utilities;
using Microsoft.EntityFrameworkCore;
using Serilog;
using JIM.Worker.Models;

namespace JIM.Worker.Processors;

public partial class SyncImportTaskProcessor
{
    private readonly JimApplication _jim;
    private readonly ISyncRepository _syncRepo;
    private readonly ISyncServer _syncServer;
    private readonly ISyncEngine _syncEngine;
    private readonly IConnector _connector;
    private readonly ConnectedSystem _connectedSystem;
    private readonly ConnectedSystemRunProfile _connectedSystemRunProfile;
    private readonly ActivityInitiatorType _initiatedByType;
    private readonly Guid? _initiatedById;
    private readonly string? _initiatedByName;
    private readonly JIM.Models.Activities.Activity _activity;

    /// <summary>The warnings the Connector raised during this run, kept for the Activity once the read is done (#1468).</summary>
    private readonly JIM.Models.Activities.ConnectorWarningCollector _connectorWarnings = new();
    private readonly List<ActivityRunProfileExecutionItem> _activityRunProfileExecutionItems;

    // The holds standing when the Connector began reading (#2021, #2039): the objects with a change awaiting Exchange still
    // on the Exchange queue, and the Metaverse Objects still owed an Initial Password. A delivery made while the import
    // runs removes its row after the import may already have read the object, so what the import shows can predate it;
    // anything held at the start stays held until the next import. Empty until RecordHoldsStandingAtImportStartAsync runs.
    private IReadOnlySet<Guid> _exchangeHoldsQueuedAtImportStart = new HashSet<Guid>();
    private IReadOnlySet<Guid> _metaverseObjectsOwedPasswordAtImportStart = new HashSet<Guid>();

    // The objects with an exported change still to be confirmed when the Connector began reading: on every Connected
    // System, those with a change an earlier import found not confirmed (#3247), and where the Connector declares an
    // export settling window, also those with a change no import has judged since it was sent (#3224). The import judges
    // every one of them, whether or not it returns the object: a Full Import does not pass one over as unchanged, a Delta
    // Import of an eventually consistent Connected System has the Connector read the latter again where it can, and
    // whichever the import still does not return are judged from what JIM holds (JudgeUnreconciledSettlingHoldsAsync).
    // Empty until RecordHoldsStandingAtImportStartAsync runs.
    private IReadOnlySet<Guid> _exportsAwaitingConfirmationAtImportStart = new HashSet<Guid>();

    // Those awaiting their first judgement, with their Object Type and External ID, kept only until they are handed to the
    // Connector to read again.
    private List<ExportAwaitingConfirmationSummary>? _exportAwaitingConfirmationSummaries;

    // The attributes of each object this run could not read and so left as JIM held them, for a Connected System whose
    // Connector declares an export settling window (#3224): what JIM holds for one is no evidence that an exported change
    // to it took, since the export itself wrote it there. Only objects with such an attribute are named, which is
    // nearly none.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, IReadOnlySet<int>> _unreadableAttributeIdsByCsoId = new();

    // Whether this run read every object in its scope, and at least one, so RetryUnconfirmedExportedCreatesAsync judged the
    // exported Creates it did not list (#1695, #3210). The judge of the objects the import did not return then leaves
    // every Create to that step: a complete read is the better witness of an object's absence, and neither states the
    // other's verdict a second time.
    private bool _completeReadJudgedExportedCreates;
    private readonly IDbContextFactory<JIM.PostgresData.JimDbContext>? _dbContextFactory;

    /// <summary>
    /// Narrates the run as steps an administrator can follow (#454). Never null; callers that do
    /// not track phases get a reporter that records nothing.
    /// </summary>
    private readonly ActivityPhaseReporter _phases;

    /// <summary>
    /// The clock the run's progress writes are paced by (<see cref="ActivityProgressThrottle"/>); a test drives it.
    /// </summary>
    private readonly TimeProvider _time;

    /// <summary>
    /// Paces the progress writes of a call-based import's pages (#2521) while they are read; null otherwise, when progress
    /// is written as it is reported. See <see cref="ReportProgressAsync"/>.
    /// </summary>
    private ActivityProgressThrottle? _progressThrottle;

    // The objects this run's batch hydration loaded whole and matched to an imported object, by instance (#2908). Only these
    // can be reconciled from the values the import holds once their batch is saved; any other object in the update list
    // (one found deleted, one found by another route, one loaded in part) is reloaded for reconciliation. Each batch's
    // entries are removed once it is reconciled, so the set holds nothing for long.
    private readonly HashSet<ConnectedSystemObject> _connectedSystemObjectsLoadedWhole = new(ReferenceEqualityComparer.Instance);
    // Companion ID set for the connectedSystemObjectsToBeUpdated list, giving O(1) membership
    // checks. The previous linear List.Any scan per existing object was O(n^2) across the import:
    // ~1.4x10^11 Guid comparisons at Scale500k25kGroups (524,997 existing CSOs). Maintain this set
    // at every site that appends to the update list.
    private readonly HashSet<Guid> _csoIdsQueuedForUpdate = new();
    private readonly CancellationTokenSource _cancellationTokenSource;

    /// <summary>
    /// Batch size for create and update phases of full import. Limits EF change tracker pressure
    /// and enables per-batch progress reporting. Chosen to balance throughput vs memory usage.
    /// Settable at construction only so a test can make a run cross batches.
    /// </summary>
    internal int ImportBatchSize { get; init; } = 2000;

    /// <summary>
    /// When true, the run records <see cref="PeakHeldAttributeValues"/>: the Full Import memory harness's counter (#2521,
    /// Phase 0). Off by default, so a run that is not being measured pays nothing for it.
    /// </summary>
    internal bool MeasureHeldAttributeValues { get; init; }

    /// <summary>
    /// The most attribute values the run held on Connected System Objects at once, while
    /// <see cref="MeasureHeldAttributeValues"/> is set: a deterministic stand-in for the run's memory, which grows with the
    /// pages a run holds before it saves them. Sampled after each Connector page is processed, once references are resolved,
    /// and after each save batch; at each sample it counts every value and pending addition on the objects the run holds to
    /// create or update. Values loaded and released between two samples (a page's hydration, reconciliation's reloads) are
    /// not counted; nor are values held elsewhere, such as the import objects of the page being read.
    /// </summary>
    internal long PeakHeldAttributeValues { get; private set; }

    /// <summary>
    /// How many Connected System Objects deletion detection loaded whole (#2521, Phase 3): the objects it marks deleted,
    /// which go on to be saved with the run's updates. Always counted; it costs one increment per object loaded.
    /// </summary>
    internal int DeletionCandidatesLoadedWhole { get; private set; }

    /// <summary>
    /// How many Object Type change replacements (#2049) the run held apart from the objects it is to create when deletion
    /// detection began (#2521, Phase 3): a replacement exists only on condition that deletion detection retires what it
    /// replaces, so it is not one of the run's creates until then.
    /// </summary>
    internal int ObjectTypeChangeReplacementsHeldApart { get; private set; }

    /// <summary>
    /// How many External ID values the run held for deletion detection when it began (#2521, Phase 3): every value it
    /// read, over every page, once per Object Type.
    /// </summary>
    internal long ImportedExternalIdValuesHeld { get; private set; }

    /// <summary>
    /// The base the deletion limits' percentage is measured against: the Connected System Objects in the run's scope that
    /// are not already Obsolete, counted as the run starts, before it saves anything. Null when the Run Profile sets no
    /// deletion limit, or before the run has started; deletion detection then counts it when asked.
    /// </summary>
    private int? _deletionLimitBaseAtStart;

    /// <summary>
    /// When true, the Connected System has no existing CSOs, so all imported objects are known to be new.
    /// This eliminates N unnecessary DB round-trips during first-ever imports.
    /// </summary>
    private bool _csIsEmpty;

    /// <summary>
    /// #2521: the Connected System's import-incomplete marker (<see cref="ConnectedSystem.ImportIncompleteSince"/>) as the
    /// run started: set means an earlier import stopped part-way through writing what it read.
    /// </summary>
    private DateTime? _importIncompleteAtStart;

    /// <summary>
    /// #2521: whether this run has marked the Connected System import incomplete, which it does once, before its first
    /// write (<see cref="MarkImportIncompleteBeforeFirstWriteAsync"/>).
    /// </summary>
    private bool _importIncompleteMarked;

    /// <summary>
    /// External ID → CSO import state lookup, keyed by <see cref="CsoLookupKey"/>. This is the "lookup" phase of the
    /// Lookup/Hydrate seam (#440); SPEC-1082 D8 widened its projection to also carry each CSO's stored import content
    /// hash/fingerprint/status/partition, so the Full Import skip predicate can be evaluated with zero extra database
    /// round trips. Null while the Connected System holds no objects.
    /// <para>
    /// A Full Import loads every object JIM holds into it once, at the start (<see cref="LoadEveryCsoExternalIdAsync"/>).
    /// A Delta Import looks up only the External IDs each page returns, replacing it page by page
    /// (<see cref="PrepareCsoExternalIdLookupForPageAsync"/>, #2705), unless the page shows that loading every object is
    /// cheaper or the only exact answer, when it loads every object once and keeps that for the rest of the run. Either
    /// way it reflects what was saved before the run: objects this run creates are saved only after its last page, and an
    /// earlier page's copy of an object is found through <see cref="_earlierPageCopies"/>, not here.
    /// </para>
    /// </summary>
    private CsoImportStateLookup? _csoExternalIdLookup;

    /// <summary>#2705: how many objects the Connected System held when the run started.</summary>
    private int _csoCountAtStart;

    /// <summary>#2705: how many External IDs this run has looked up page by page, for <see cref="ReasonToLoadEveryCsoExternalIdAsync"/>.</summary>
    private int _externalIdsLookedUpThisRun;

    /// <summary>#2835: how many objects the pages looked up page by page returned, for projecting the run's lookups.</summary>
    private int _objectsLookedUpThisRun;

    /// <summary>
    /// #2835: how many objects the Connector said this run would hand over, where it said
    /// (<see cref="IConnectorProgress.ReportExpectedObjectCountAsync"/>), so a Delta Import can project its page lookups
    /// over the run from its first page.
    /// </summary>
    private int? _connectorExpectedObjectCount;

    /// <summary>
    /// #2835: on a Delta Import, the Object Types that held at least one object when the run started. Only these can
    /// answer an External ID, since the lookup reflects what was saved before the run, so a deletion the Connector reported
    /// without its Object Type, and the cross-type check (#2049), are looked up under these alone: an OpenLDAP schema
    /// declares about a hundred Object Types, each with entryUUID as its External ID, while the objects use two. Null on
    /// any other run, where every Object Type is asked about.
    /// </summary>
    private IReadOnlySet<int>? _objectTypeIdsHeldAtStart;

    /// <summary>
    /// #2705: whether the database's <c>lower()</c> folds as JIM does (<see cref="ISyncRepository.DoesDatabaseFoldCaseLikeIdentifierKeyAsync"/>),
    /// asked once per run on the first page that looks up a value ignoring case.
    /// </summary>
    private bool? _databaseFoldsCaseLikeIdentifierKey;

    /// <summary>
    /// #2705: below this many External IDs looked up in a run (projected over the run where the Connector says how many
    /// objects it holds), the per-page lookup never gives way to loading every one: either costs a few tens of
    /// milliseconds, whatever the Connected System holds.
    /// </summary>
    private const int ExternalIdsLookedUpBeforeLoadingEveryOneIsConsidered = 1_000;

    /// <summary>
    /// #2835: what looking up one External ID page by page costs, in microseconds. Measured at 500,000 objects on the
    /// leaver's Delta Import (#2835): 5,937 ms for 266,580 External IDs sent, 22 microseconds each; #2705 measured 15.
    /// </summary>
    private const double MicrosecondsPerExternalIdLookedUp = 20;

    /// <summary>
    /// #2835: what loading every object's External ID costs, in microseconds per object JIM holds. Measured at 525,000
    /// objects: 3,030 ms, 5.8 microseconds each. With <see cref="MicrosecondsPerExternalIdLookedUp"/>, page lookups cost
    /// more than one load once a run looks up External IDs for more than 30% of the objects JIM holds.
    /// </summary>
    private const double MicrosecondsPerObjectLoaded = 6;

    /// <summary>
    /// SPEC-1082 D5: object type schema fingerprints, computed once per object type per run and
    /// cached here since <see cref="ImportContentHashCalculator.CalculateTypeFingerprint"/> is
    /// deterministic for a given <see cref="ConnectedSystemObjectType"/> shape.
    /// </summary>
    private readonly Dictionary<int, Guid> _typeFingerprintCache = new();

    /// <summary>
    /// SPEC-1082 D12: count of objects skipped (hydration and diff) via the content-hash admission
    /// ticket during this Full Import. Logged in the end-of-import summary.
    /// </summary>
    private int _hashSkippedCount;

    /// <summary>
    /// #2723: where each object this run reads is, from its Connector (<see cref="IConnectorPartitionPlacement"/>), for the
    /// Partition recorded against it. Prepared once, as the run starts, so the Connector parses its Partitions once. Null
    /// for a Connector that cannot place objects, or a Connected System with no Partitions: every object then follows the
    /// rule from before placement, the Run Profile's Partition.
    /// </summary>
    private ConnectedSystemPartitionPlacement? _partitionPlacement;

    /// <summary>
    /// #2723: per Object Type name, case-insensitive, the attributes whose value identifies an object to its Connector for
    /// placement, in the order they are tried: the Secondary External ID (for a directory, the distinguished name), then
    /// the External ID. Built on first use per run; the schema does not change mid-import.
    /// </summary>
    private readonly Dictionary<string, IReadOnlyList<ConnectedSystemObjectTypeAttribute>> _placementIdentifierAttributes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>#2723: objects this run's Connector placed in a Partition, for the end-of-import placement summary.</summary>
    private int _placedInAPartitionCount;

    /// <summary>
    /// #2723: objects this run's Connector could place in no Partition (outside every one, or with no identifier it could
    /// read), each of which kept the Partition JIM held for it, for the end-of-import placement summary.
    /// </summary>
    private int _placedInNoPartitionCount;

    /// <summary>
    /// #2723: existing objects whose recorded Partition this run changed, for the end-of-import placement summary. A
    /// Partition-only change gets no execution item: it is not a change an administrator acts on.
    /// </summary>
    private int _partitionRestampedCount;

    // The outcome of each object the run read, for the Activity's message (#2129). Each object read lands in one of
    // created (the create list), updated, unchanged (these plus _hashSkippedCount), a reported deletion, or none of them
    // because it was rejected with an error. Each is counted where its outcome is decided, at the end of that branch, so
    // an object whose processing throws first is reported by its error alone. The update list cannot stand in for these:
    // it holds every existing object compared, changed or not, for reference resolution and reconciliation.

    /// <summary>
    /// Existing objects this run changed: at least one attribute value, or an object JIM provisioned now confirmed as
    /// present in the Connected System: the objects whose comparison gave their execution item an Update.
    /// </summary>
    private int _updatedObjectCount;

    /// <summary>
    /// Objects this run read and left as they were, other than those skipped by their content hash
    /// (<see cref="_hashSkippedCount"/>): compared and found unchanged, or a delete the Connector reported for an object
    /// JIM no longer held or already held as deleted.
    /// </summary>
    private int _unchangedObjectCount;

    /// <summary>
    /// Deletes the Connector reported, in any import type, for objects JIM held, which this run marked as deleted.
    /// </summary>
    private int _connectorReportedDeletionCount;

    /// <summary>
    /// Objects deletion detection newly marked as deleted because a run that read every object in its scope
    /// (<see cref="ReadEveryObjectInScope"/>) no longer found them. These are not among the objects the run read. An
    /// object retired by an allowed Object Type change is not one of them: the run read it under its new type and counted
    /// it as created.
    /// </summary>
    private int _detectedDeletionCount;

    /// <summary>
    /// #2720: what the Connector said on the run's first page about whether it read every object in the Run Profile's
    /// scope (<see cref="ConnectedSystemImportResult.CompleteRead"/>). Null until the first page arrives; every later page
    /// must say the same, or the run fails (<see cref="RecordWhetherTheConnectorReadEveryObject"/>).
    /// </summary>
    private bool? _connectorReadEveryObject;

    /// <summary>
    /// #2720: whether this run read every object in its scope, so that an object JIM holds and the run did not return is
    /// no longer in the Connected System. A Full Import always does. A Delta Import does when its Connector read everything
    /// instead of its changes, as one does when it has no watermark or cannot continue from the one it has. Absence is
    /// evidence of a deletion only on such a run, so deletion detection, and the retry of an exported Create no import has
    /// confirmed, follow this rather than the Run Profile's type.
    /// </summary>
    private bool ReadEveryObjectInScope =>
        _connectedSystemRunProfile.RunType == ConnectedSystemRunType.FullImport || _connectorReadEveryObject == true;

    /// <summary>
    /// #2720: a Delta Import whose Connector read every object instead of its changes. Its deletions are found by absence
    /// rather than read from a change log, so its watermark advances only once that check has run to completion.
    /// </summary>
    private bool IsDeltaImportThatReadEveryObject =>
        _connectedSystemRunProfile.RunType == ConnectedSystemRunType.DeltaImport && _connectorReadEveryObject == true;

    /// <summary>
    /// #2715: for a Connector that keeps a Delta Import watermark per Partition (<see cref="IConnectorPartitionWatermarks"/>),
    /// the watermark JIM handed it for each Partition the run targets, by Partition id, null where none was recorded. Fixed
    /// for the run once handed over. Null for any other Connector: JIM hands it none, so it may return none.
    /// </summary>
    private IReadOnlyDictionary<int, string?>? _partitionWatermarksHanded;

    /// <summary>
    /// #2715: the Partitions the run targets, by id, as they stood when it started: the Partitions whose watermarks it
    /// was handed and may record, named as the Activity records them. Empty unless the Connector keeps a watermark per
    /// Partition.
    /// </summary>
    private Dictionary<int, ConnectedSystemPartition> _partitionWatermarkTargets = new();

    /// <summary>
    /// Deletes the Connector reported that a Delta Import withheld because, together, they exceeded the Run Profile's
    /// deletion limits (#2089). They were read, and are left exactly as JIM held them.
    /// </summary>
    private int _withheldDeletionCount;

    /// <summary>
    /// #2089: each delete the Connector reported that this run marked an object deleted for, with what the object was
    /// before, so a Delta Import whose deletes exceed the Run Profile's limits can put every one back before anything is
    /// saved. A delete a later page supersedes (#2074) is taken out again, so this holds only the deletes still standing.
    /// </summary>
    private readonly List<ConnectorReportedDelete> _connectorReportedDeletes = new();

    /// <summary>
    /// How many objects of each Object Type (by id) arrived this run with an External ID the Connector could not read
    /// (#2066). Deletion detection holds those types back; see <see cref="HoldBackObjectTypesWithUnreadableExternalIds"/>.
    /// </summary>
    private readonly Dictionary<int, int> _unreadableExternalIdCounts = new();

    /// <summary>
    /// #3013: per Object Type, how many objects this run returned with no External ID value at all. Like an unreadable
    /// External ID, each is an object the source holds that JIM cannot tell apart from the others, so deletion detection
    /// holds the type back.
    /// </summary>
    private readonly Dictionary<int, int> _missingExternalIdCounts = new();

    /// <summary>
    /// SPEC-1082 D10: Verification Mode counters. Populated only when
    /// <see cref="ConnectedSystemRunProfile.VerifyImportContentHashes"/> is true.
    /// </summary>
    private int _verificationDangerousDisagreementCount;
    private int _verificationBenignMismatchCount;

    /// <summary>
    /// #2153: what putting this run's imported values into the form JIM holds them did, for the end-of-import summary.
    /// </summary>
    private readonly ImportValueNormalisationSummary _normalisationSummary = new();

    /// <summary>
    /// #2153: each Object Type's date and true or false attributes by name, built once per run, so the import normaliser
    /// acts only on attributes the schema says hold those types. Keyed by Object Type name, case-insensitive, as an import
    /// object names its type; a name the schema does not know maps to null.
    /// </summary>
    private readonly Dictionary<string, IReadOnlyDictionary<string, AttributeDataType>?> _dateAndBooleanAttributeCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// #2153: value-less rows swept from attributes an import carried, for the end-of-import summary.
    /// </summary>
    private int _valuelessRowsSweptCount;

    /// <summary>
    /// #874: snapshots of rejected imported objects recorded so far in this run, capped at
    /// <see cref="ImportedObjectSnapshot.MaxSnapshotsPerRun"/>; and how many items past the cap were marked instead.
    /// </summary>
    private int _importedObjectSnapshotCount;
    private int _importedObjectSnapshotsOverRunLimitCount;

    /// <summary>
    /// #2049: Connected System Objects this run saw arriving under another Object Type and refused to re-type. The
    /// directory object is still there, so deletion detection must not retire it just because the import did not
    /// return it under the type JIM holds it as.
    /// </summary>
    private readonly HashSet<Guid> _csoIdsHeldUnderAnotherObjectType = new();

    /// <summary>
    /// #2049: per Object Type id, the other Object Types' External ID attributes an unmatched object is probed
    /// against. Computed once per type per run; the schema does not change mid-import.
    /// </summary>
    private readonly Dictionary<int, List<(ConnectedSystemObjectType ObjectType, ConnectedSystemObjectTypeAttribute ExternalIdAttribute)>> _crossTypeProbeTargets = new();

    /// <summary>
    /// #2049: Object Type changes this run refused, and those it carried out because the Run Profile allows them.
    /// Logged in the end-of-import summary.
    /// </summary>
    private int _objectTypeChangesRefusedCount;
    private int _objectTypeChangesAllowedCount;

    /// <summary>
    /// #2049: Object Type changes this run is carrying out because its Run Profile allows them. Each replacement is
    /// kept only if deletion detection retires every object it replaces; see
    /// <see cref="ReconcileCarriedOutObjectTypeChanges"/>.
    /// </summary>
    private readonly List<CarriedOutObjectTypeChange> _objectTypeChangesCarriedOut = new();
    private bool _objectTypeChangesReconciled;

    /// <summary>
    /// #2074: what each object's copy on an earlier page of this Delta Import did, by duplicate detection key, so a later
    /// page's copy of the same object can take its place (<see cref="SupersedeEarlierPageCopy"/>). Only copies that left
    /// a change behind are held: one that was rejected, or a delete of nothing, has nothing to undo.
    /// </summary>
    private readonly Dictionary<string, EarlierPageCopy> _earlierPageCopies = new(StringComparer.Ordinal);

    /// <summary>
    /// Controls how much detail is recorded for sync outcome graphs on each RPEI.
    /// Loaded once at import start from service settings.
    /// </summary>
    private ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel _syncOutcomeTrackingLevel =
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None;


    public SyncImportTaskProcessor(
        JimApplication jimApplication,
        ISyncRepository syncRepository,
        ISyncServer syncServer,
        ISyncEngine syncEngine,
        IConnector connector,
        ConnectedSystem connectedSystem,
        ConnectedSystemRunProfile connectedSystemRunProfile,
        WorkerTask workerTask,
        CancellationTokenSource cancellationTokenSource,
        IDbContextFactory<JIM.PostgresData.JimDbContext>? dbContextFactory = null,
        ActivityPhaseReporter? phaseReporter = null,
        TimeProvider? timeProvider = null)
    {
        _jim = jimApplication;
        _time = timeProvider ?? TimeProvider.System;
        _syncRepo = syncRepository;
        _syncServer = syncServer;
        _syncEngine = syncEngine;
        _connector = connector;
        _connectedSystem = connectedSystem;
        _cancellationTokenSource = cancellationTokenSource;
        _connectedSystemRunProfile = connectedSystemRunProfile;
        _initiatedByType = workerTask.InitiatedByType;
        _initiatedById = workerTask.InitiatedById;
        _initiatedByName = workerTask.InitiatedByName;
        _activity = workerTask.Activity;
        _dbContextFactory = dbContextFactory;
        _phases = phaseReporter ?? ActivityPhaseReporter.None;

        // RPEIs are maintained separately during processing and flushed incrementally via raw SQL bulk insert
        // at natural boundaries (after CSO creates, updates, and reconciliation). This avoids accumulating
        // the entire run's RPEIs in memory before persisting. The raw SQL bulk insert only uses scalar FKs,
        // so there is no risk of EF persisting CSOs prematurely via navigation properties.
        _activityRunProfileExecutionItems = new List<ActivityRunProfileExecutionItem>();
        // Summary stats are accumulated incrementally via AccumulateActivitySummaryStats during each flush.
        // RPEI lookup for reconciliation is populated during the update-phase flush only.
    }

    public async Task PerformImportAsync()
    {
        // This processor handles both full and delta imports; the span name reflects which.
        // Mirrors the FullSync / DeltaSync pattern (two distinct span names), so downstream
        // consumers (local Step 6 perf tree, JIM-Bench dashboards) can differentiate.
        var importSpanName = _connectedSystemRunProfile.RunType == ConnectedSystemRunType.DeltaImport
            ? "DeltaImport"
            : "FullImport";
        using var importSpan = Diagnostics.Sync.StartSpan(importSpanName);
        importSpan.SetTag("connectedSystemId", _connectedSystem.Id);
        importSpan.SetTag("connectedSystemName", _connectedSystem.Name);
        // Use ConnectorDefinition.Name so all four root spans (FullSync, DeltaSync, Import, Export)
        // identify the connector with the same string. Worker.cs already dereferences
        // connectedSystem.ConnectorDefinition.Name when creating the connector instance, so this
        // navigation property is reliably populated by the time we reach this processor.
        importSpan.SetTag("connectorType", _connectedSystem.ConnectorDefinition.Name);

        Log.Verbose("PerformImportAsync: Starting");

        if (_connectedSystem.ObjectTypes == null)
            throw new InvalidDataException("PerformImportAsync: _connectedSystem.ObjectTypes was null. Cannot continue.");

        // #2723: prepared once for the whole run, so the Connector parses the Connected System's Partitions once rather
        // than once per object.
        _partitionPlacement = ConnectedSystemPartitionPlacement.Prepare(_connector, _connectedSystem.Partitions);

        // #2521: whether an earlier import stopped part-way, which decides whether this run may take the marker down.
        _importIncompleteAtStart = _connectedSystem.ImportIncompleteSince;

        // Check if the Connected System has any existing CSOs. If it's empty (first-ever import),
        // we can skip all FindMatchingCso lookups since every object is guaranteed to be new.
        // This eliminates N unnecessary DB round-trips for initial imports.
        var csoCountAtStart = await _syncRepo.GetConnectedSystemObjectCountAsync(_connectedSystem.Id);
        _csoCountAtStart = csoCountAtStart;
        _csIsEmpty = csoCountAtStart == 0;
        if (_csIsEmpty)
        {
            Log.Information("PerformImportAsync: Connected System {ConnectedSystemId} has no existing CSOs. Skipping CSO lookups for this import.", _connectedSystem.Id);
        }
        else if (_connectedSystemRunProfile.RunType == ConnectedSystemRunType.DeltaImport)
        {
            // A Delta Import returns only what changed, often one or two objects, so it looks up only the External IDs each
            // page returns (#2705) rather than loading every object JIM holds: at 525,000 objects that load took 3.6 s on
            // every Delta Import, and held the whole lookup in memory for the run.
            _objectTypeIdsHeldAtStart = await _syncRepo.GetConnectedSystemObjectTypeIdsInUseAsync(_connectedSystem.Id);
            Log.Information("PerformImportAsync: Delta Import of Connected System {ConnectedSystemId}, which holds {CsoCount} CSOs of {ObjectTypeCount} Object Type(s). Looking up External IDs page by page.",
                _connectedSystem.Id, csoCountAtStart, _objectTypeIdsHeldAtStart.Count);
        }
        else
        {
            // A Full Import returns every object, so it looks up every object JIM holds: one read of them all, into a
            // lightweight dictionary for O(1) lookups, replaces N per-object queries. ~200 bytes per CSO. See #440.
            await LoadEveryCsoExternalIdAsync("a Full Import looks up every object");
        }

        // The deletion limits' percentage base is what JIM held when the run started (#2521): counted now, before anything
        // is saved, so it stays the same whichever order the run saves and detects deletions in. The Pending Exports a
        // confirming import reconciles are no longer loaded here: each save batch loads its own.
        await CaptureDeletionLimitBaseAsync();

        // Load sync outcome tracking level once at start of import
        _syncOutcomeTrackingLevel = await _syncServer.GetSyncOutcomeTrackingLevelAsync();

        // The whole-run average for the completion message; started here so it covers reading, processing and saving.
        var throughput = new ThroughputTracker();

        // we keep track of all processed CSOs here, so we can bulk-persist later, when all waves of CSO changes are prepared
        var connectedSystemObjectsToBeCreated = new List<ConnectedSystemObject>();
        var connectedSystemObjectsToBeUpdated = new List<ConnectedSystemObject>();

        // we keep track of the external ids for all imported objects (over all pages, if applicable) so we can look for deletions
        // later: their values only, by Object Type, not the attributes that carried them (#2521).
        var externalIdsImported = new ImportedExternalIds();
        var totalObjectsImported = 0;

        // Cross-page duplicate detection: Track external IDs seen across ALL pages of an import run.
        // This is defence-in-depth for directory servers that may return duplicate objects across pages
        // (e.g., Samba AD with faulty paging). Memory-efficient: ~124 bytes per object for string keys.
        // Key format: "{objectTypeId}:{externalIdValue}" (same as per-page tracking), the value already in its comparable
        // form (GetDuplicateDetectionKey), so the set compares ordinally.
        var crossPageSeenExternalIds = new HashSet<string>(StringComparer.Ordinal);

        // A Connector is the only thing that can know how many objects a Connected System holds
        // before it has finished handing them over, so the fetching step has a total only where the
        // Connector states one. Nothing is invented in its place: without a statement the window
        // stays open and the Activity counts up without a percentage, which is all JIM can honestly
        // show. See IConnectorProgress.
        int? expectedObjectCount = null;
        var objectsReadInCurrentCall = 0;

        void ApplyFetchCountingWindow()
        {
            var processed = totalObjectsImported + objectsReadInCurrentCall;
            _activity.ObjectsProcessed = processed;

            // A stated total is the Connector's best answer, not a guarantee; more objects arriving
            // than it expected raises the total rather than pushing the bar past complete.
            _activity.ObjectsToProcess = expectedObjectCount is { } expected ? Math.Max(expected, processed) : 0;
        }

        async Task ReportExpectedObjectCountAsync(int count)
        {
            expectedObjectCount = count;
            _connectorExpectedObjectCount = count;
            ApplyFetchCountingWindow();
            await ReportProgressAsync();
        }

        async Task ReportObjectsReadAsync(int count)
        {
            objectsReadInCurrentCall = count;
            ApplyFetchCountingWindow();
            await ReportProgressAsync();
        }

        var importPhaseSw = System.Diagnostics.Stopwatch.StartNew();

        // What each excluded Container cost this run, accumulated across every call the Connector answers
        // (#1255). Declared out here because both import shapes report it and the Activity carries one figure
        // per Container for the run, not per page.
        var entriesDiscardedByExclusion = new Dictionary<int, long>();

        // The watermark a call-based Connector returned with its first page, held back until the run has staged
        // everything it read (#1868). It stands for every change the pages covered, so recording it any earlier
        // lets a run that fails or is cancelled before staging tell the next Delta Import that changes JIM never
        // staged are already imported, and that run would silently skip them. Null means there is nothing to record.
        string? watermarkToRecord = null;

        // The watermark the run reached, recorded on its Activity once it completes. Unlike watermarkToRecord it is kept
        // when it equals the one the run started from: the run still reached it.
        string? watermarkReached = null;

        // #2715: what a Connector that keeps a watermark per Partition returned with the first page that carried any,
        // held back like watermarkToRecord until the run has staged everything it read. A value is recorded, a null clears
        // that Partition's watermark, and a Partition left out keeps the one it has. Unlike watermarkToRecord, a value equal
        // to the one handed over is still recorded, so each Partition's watermark says when an import last read it.
        Dictionary<int, string?>? partitionWatermarksReached = null;

        // Why the run must leave every watermark as it started, its Connected System's and each Partition's alike, or null
        // while it may record what it reached. Each way out below that drops watermarkToRecord says why here; the first
        // reason found is the one kept.
        string? reasonToRecordNoWatermark = null;

        await RecordHoldsStandingAtImportStartAsync();

        // The fetching step is entered by each branch below, once the work it names is about to
        // start: a call-based import connects first, and entering the later step here would close
        // connecting out before it began.
        switch (_connector)
        {
            case IConnectorImportUsingCalls callBasedImportConnector:
            {
                using var connectorSpan = Diagnostics.Connector.StartSpan("CallBasedImport");

                // Inject certificate provider for connectors that support it
                if (callBasedImportConnector is IConnectorCertificateAware certificateAwareConnector)
                {
                    var certificateProvider = new CertificateProviderService(_jim);
                    certificateAwareConnector.SetCertificateProvider(certificateProvider);
                }

                // Inject credential protection for connectors that support it (for password decryption)
                if (callBasedImportConnector is IConnectorCredentialAware credentialAwareConnector)
                {
                    var credentialProtection = new CredentialProtectionService(
                        DataProtectionHelper.CreateProvider());
                    credentialAwareConnector.SetCredentialProtection(credentialProtection);
                }

                // Hand the SCIM 2.0 Service Provider Connector its Connected System's store
                if (callBasedImportConnector is IConnectorScimResourceStoreAware storeAwareConnector)
                    storeAwareConnector.SetScimResourceStore(new ScimResourceStoreService(_jim, _connectedSystem.Id));

                // Hand a Connector that keeps a watermark per Partition the one JIM holds for each Partition the run reads
                // (#2715), before the connection opens, as the services above are handed over. Once per run: every page is
                // read from the same values, as every page is handed the same persisted connector data below, so anything
                // the Connector builds from them on the first page (an LDAP paging cookie) still holds on the next.
                if (callBasedImportConnector is IConnectorPartitionWatermarks partitionWatermarksConnector)
                    await HandTheConnectorItsPartitionWatermarksAsync(partitionWatermarksConnector);

                // #2521 decision 7: a Full Import hands a Connector that reads its Object Types one search at a time the
                // order a synchronisation pages them in (#2492), referenced types first, likewise before the connection
                // opens. A Delta Import reads changes, which come in the order they were made.
                if (callBasedImportConnector is IConnectorObjectTypeReadOrder readOrderConnector && _connectedSystemRunProfile.RunType == ConnectedSystemRunType.FullImport)
                    await HandTheConnectorTheObjectTypeReadOrderAsync(readOrderConnector);

                // #3224: a Delta Import of an eventually consistent Connected System hands a Connector that can read one
                // object again the objects with an export awaiting confirmation, likewise before the connection opens,
                // so each is judged from a real read whether or not the Connected System reports it as changed. A Full
                // Import reads every object anyway.
                if (callBasedImportConnector is IConnectorObjectsToReadAgain readAgainConnector && _exportSettlingCutoff != null &&
                    _connectedSystemRunProfile.RunType == ConnectedSystemRunType.DeltaImport)
                    HandTheConnectorTheObjectsAwaitingConfirmation(readAgainConnector);
                _exportAwaitingConfirmationSummaries = null;

                // Tracks whether the import phase below completed without throwing. Read from the
                // finally block to decide whether a failure while persisting CloseImportConnection's
                // return value may safely propagate on its own, or must be logged and swallowed so it
                // does not replace/mask an import failure that is already unwinding through the same
                // finally block (see the finally block below for the full rationale).
                var importPhaseSucceeded = false;

                await _phases.EnterAsync(RunPhaseKeys.ImportConnect);

                try
                {
                    // Opened inside the try, so a connection that fails to open is still closed by the
                    // finally block below (#1875). Failing to connect is exactly when a connector has state
                    // to hand back at close, such as a pinned domain controller the failure invalidated
                    // (issue #230); opened outside, that state was never persisted and every later run
                    // failed against the same unreachable server.
                    using (Diagnostics.Connector.StartSpan("OpenImportConnection"))
                    {
                        callBasedImportConnector.OpenImportConnection(_connectedSystem.SettingValues, _connectedSystem.PersistedConnectorData, Log.Logger);
                    }

                    // Every page is read under this step, however many the Connected System returns, so
                    // it stays the step running for as long as objects are arriving.
                    await _phases.EnterAsync(RunPhaseKeys.ImportFetch);

                    var initialPage = true;
                    var paginationTokens = new List<ConnectedSystemPaginationToken>();
                    var pageNumber = 0;

                    // A page can spend minutes inside a single connector call (root DSE query, container
                    // enumeration, paged fetch), during which our own page message cannot move. Give the
                    // connector a way to narrate what it is doing, straight onto the Activity message
                    // (issue #637). Emits are serialised because a connector may fan out internally, and
                    // a failure to narrate must never fail the import.
                    var connectorProgress = _phases.CreateConnectorProgress(
                        message => ReportProgressAsync(message),
                        ReportExpectedObjectCountAsync,
                        ReportObjectsReadAsync,
                        reportMessageDetail: message => ReportProgressAsync(message),
                        warnings: _connectorWarnings);

                    // Keep track of the original persisted data at the START of the import.
                    // This is critical for delta imports where subsequent pages must use the SAME
                    // watermark (USN) as the first page to query for changes.
                    // The connector will return a NEW watermark on the first page that we'll save
                    // only once the run has staged everything it read (#1868).
                    var originalPersistedData = _connectedSystem.PersistedConnectorData;
                    _activity.ImportWatermarkFrom = originalPersistedData;
                    string? newPersistedData = null;

                    // A Connector handing over a page at a time reports progress several times per page; written as
                    // reported, that was a commit each, thousands of them at scale (#2521). While the pages are read, the
                    // Activity's message, counters and steps are written at most once a second instead, latest first, and
                    // exactly as they stand when the read ends, stops or fails (the finally below).
                    var progressThrottle = new ActivityProgressThrottle(_syncRepo, _activity, _phases, _time);
                    _progressThrottle = progressThrottle;
                    try
                    {
                        while (initialPage || paginationTokens.Count > 0)
                        {
                            if (_cancellationTokenSource.IsCancellationRequested)
                            {
                                Log.Information("PerformImportAsync: Cancellation requested. Stopping before next import page.");
                                break;
                            }

                            // perform the import for this page
                            // IMPORTANT: Always pass the ORIGINAL persisted data to ensure consistent
                            // watermark queries across all pages of a delta import.
                            ConnectedSystemImportResult result;
                            var fetchMessage = pageNumber > 0
                                ? ActivityMessage.Create(nameof(ActivityMessages.ProgressImportingFromSystemPage), ActivityMessage.Plain(pageNumber + 1))
                                : ActivityMessage.Create(nameof(ActivityMessages.ProgressImportingFromSystem));
                            await ReportProgressAsync(fetchMessage);
                            using (Diagnostics.Connector.StartSpan("ImportPage")
                                .SetTag("connectedSystemId", _connectedSystem.Id)
                                .SetTag("pageNumber", pageNumber)
                                .SetTag("cumulativeObjectCount", totalObjectsImported)
                                .SetTag("wallClockOffsetMs", importPhaseSw.Elapsed.TotalMilliseconds))
                            {
                                result = await callBasedImportConnector.ImportAsync(_connectedSystem, _connectedSystemRunProfile, paginationTokens, originalPersistedData, Log.Logger, _cancellationTokenSource.Token, connectorProgress);
                            }

                            // The Connector has finished with this page, so its steps stop being shown
                            // as running; what happens next is JIM's.
                            await _phases.ExitConnectorPhasesAsync();
                            pageNumber++;

                            // Decided from the first page, before any object is processed, and held to on every later one: whether
                            // an object missing from this run is gone depends on it (#2720).
                            RecordWhetherTheConnectorReadEveryObject(result, pageNumber);

                            // Likewise before any of the page's objects is processed: a Partition watermark JIM did not hand the
                            // Connector fails the run before anything is staged (#2715).
                            CheckThePartitionWatermarksTheConnectorReturned(result, pageNumber);

                            totalObjectsImported += result.ImportObjects.Count;

                            Log.Information("MetricsCheckpoint: Import processed={ObjectsProcessed} elapsed={ElapsedMs}ms cs={ConnectedSystemName}",
                                totalObjectsImported, (long)importPhaseSw.Elapsed.TotalMilliseconds, _connectedSystem.Name);

                            // The page is delivered, so whatever the Connector reported while producing
                            // it is now part of the running total rather than something to add to it.
                            objectsReadInCurrentCall = 0;
                            ApplyFetchCountingWindow();
                            // How many have arrived is rendered from the Activity's counters, so the
                            // message says only what those cannot: which page is being read. A single
                            // page adds nothing over the running step's own name.
                            if (pageNumber > 1 || result.PaginationTokens.Count > 0)
                                await ReportProgressAsync(ActivityMessage.Create(nameof(ActivityMessages.ProgressReadingPage), pageNumber));
                            else
                                await ReportProgressAsync(string.Empty);

                            // add the external ids from this page worth of results to our external-id collection for later deletion calculation
                            AddExternalIdsToCollection(result, externalIdsImported);

                            // make sure we pass the pagination tokens back in on the next page (if there is one)
                            paginationTokens = result.PaginationTokens;

                            // Capture the new persisted connector data from the first page only.
                            // Subsequent pages return null (indicating "no change"), so we only capture once.
                            // We'll save this only once the run has staged everything it read (#1868), which
                            // also keeps it from affecting watermark queries on subsequent pages.
                            if (result.PersistedConnectorData != null && newPersistedData == null)
                            {
                                Log.Debug($"ExecuteAsync: captured new persisted connector data from page {pageNumber}. old value: '{LogSanitiser.Sanitise(originalPersistedData)}', new value: '{LogSanitiser.Sanitise(result.PersistedConnectorData)}'");
                                newPersistedData = result.PersistedConnectorData;
                            }

                            // The Partition watermarks are taken the same way (#2715): from the first page that carries any,
                            // copied so that nothing the Connector does afterwards can change them, and recorded only once the
                            // run has staged everything it read.
                            if (result.PartitionWatermarks != null && partitionWatermarksReached == null)
                            {
                                partitionWatermarksReached = new Dictionary<int, string?>(result.PartitionWatermarks);
                                Log.Debug("PerformImportAsync: Captured the Connector's watermarks for {Count} Partition(s) from page {Page}; they are recorded once the run has staged everything it read.",
                                    partitionWatermarksReached.Count, pageNumber);
                            }

                            CollectConnectorWarning(result);

                            AccumulateExclusionDiscards(result, entriesDiscardedByExclusion);

                            // process the results from this page
                            using (Diagnostics.Sync.StartSpan("ProcessImportObjects").SetTag("objectCount", result.ImportObjects.Count))
                            {
                                await ProcessImportedPageAsync(result, connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated, crossPageSeenExternalIds);
                            }

                            SampleHeldAttributeValues(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);

                            if (initialPage)
                            {
                                initialPage = false;

                                // The first page's figures are the first an administrator sees of the read, so they are not
                                // left to wait for the interval.
                                await progressThrottle.FlushAsync();
                            }

                            if (_cancellationTokenSource.IsCancellationRequested)
                            {
                                Log.Information("PerformImportAsync: Cancellation requested after processing page {Page}. Stopping.", pageNumber);
                                break;
                            }
                        }
                    }
                    finally
                    {
                        // Whatever has not been written yet is written now, before anything after the read (or the
                        // failure handling above it) writes the Activity, so nothing the throttle writes lands after it.
                        _progressThrottle = null;
                        await progressThrottle.DisposeAsync();
                    }

                    // Every page has been read, but nothing has been staged yet, so the new watermark is only
                    // remembered here; it is recorded at the end of the run, once staging has succeeded (#1868).
                    watermarkReached = newPersistedData;
                    if (newPersistedData != null && newPersistedData != originalPersistedData)
                        watermarkToRecord = newPersistedData;

                    // Reached only if nothing above threw; used by the finally block below to tell a
                    // genuine import failure apart from a clean run.
                    importPhaseSucceeded = true;
                }
                finally
                {
                    string? closeReturn;
                    using (Diagnostics.Connector.StartSpan("CloseImportConnection"))
                    {
                        // In a finally so an import that fails part-way still releases the connection and the
                        // temporary trust directory prepared for it, rather than leaving both to the connector
                        // instance being garbage collected.
                        closeReturn = callBasedImportConnector.CloseImportConnection();
                    }

                    // Persist connector state the connector chose to override at close, e.g. because
                    // opening/using the connection invalidated a previously persisted pin (issue #230).
                    // It is persisted here, even when opening the connection (#1875) or reading the pages
                    // failed, and it always wins over whatever the pages themselves reported. The page
                    // watermark is only recorded at the end of the run (#1868), after this, so it is
                    // dropped rather than left to overwrite the value the connector chose. Null (the
                    // overwhelmingly common case) means "nothing to override" and must not persist.
                    if (closeReturn != null)
                    {
                        watermarkToRecord = null;
                        watermarkReached = null;
                        // The pages' Partition watermarks were taken under the state the Connector has just overridden,
                        // so none is recorded either (#2715); each Partition's next import starts where this one did.
                        partitionWatermarksReached = null;
                        reasonToRecordNoWatermark ??= "the Connector returned data when it closed the import connection, which overrides what its pages reported";

                        try
                        {
                            await _syncServer.UpdateConnectedSystemPersistedConnectorDataAsync(_connectedSystem, closeReturn);
                            _activity.ImportWatermarkTo = closeReturn;
                        }
                        catch (Exception persistEx) when (!importPhaseSucceeded)
                        {
                            // The import itself already failed and that exception is propagating out of
                            // this finally block. A .NET finally block that itself throws replaces the
                            // in-flight exception rather than chaining it, which would silently hide the
                            // import's own failure behind an unrelated persistence error. Log and let the
                            // original import failure continue to unwind instead.
                            Log.Error(persistEx,
                                "PerformImportAsync: Failed to persist connector data returned by CloseImportConnection while the import itself is failing for Connected System {ConnectedSystemId}. The import's own failure takes precedence and will propagate.",
                                _connectedSystem.Id);
                        }
                    }
                }

                break;
            }
            case IConnectorImportUsingFiles fileBasedImportConnector:
            {
                using var connectorSpan = Diagnostics.Connector.StartSpan("FileBasedImport");

                // file based connectors return all the results from the Connected System in one go. no paging.
                await _phases.EnterAsync(RunPhaseKeys.ImportFetch, ActivityMessage.Create(nameof(ActivityMessages.ProgressImportingFromFile)));
                ConnectedSystemImportResult result;

                // The whole file is read inside this one call, so what the Connector reports about
                // it is the only progress an operator sees until it returns (issue #637).
                var connectorProgress = _phases.CreateConnectorProgress(
                    async message => await _syncRepo.UpdateActivityMessageAsync(_activity, message),
                    ReportExpectedObjectCountAsync,
                    ReportObjectsReadAsync,
                    reportMessageDetail: async message => await _syncRepo.UpdateActivityMessageAsync(_activity, message),
                    warnings: _connectorWarnings);

                using (Diagnostics.Connector.StartSpan("ReadFile"))
                {
                    result = await fileBasedImportConnector.ImportAsync(_connectedSystem, _connectedSystemRunProfile, Log.Logger, _cancellationTokenSource.Token, connectorProgress);
                }

                await _phases.ExitConnectorPhasesAsync();
                RecordWhetherTheConnectorReadEveryObject(result, pageNumber: 1);
                CollectConnectorWarning(result);
                // JIM hands a file-based Connector no Partition watermarks, so it may return none (#2715).
                CheckThePartitionWatermarksTheConnectorReturned(result, pageNumber: 1);
                objectsReadInCurrentCall = 0;
                totalObjectsImported = result.ImportObjects.Count;
                connectorSpan.SetTag("objectCount", totalObjectsImported);

                AccumulateExclusionDiscards(result, entriesDiscardedByExclusion);

                // Progress is now initialised inside ProcessImportObjectsAsync

                // add the external ids from the results to our external id collection for later deletion calculation
                AddExternalIdsToCollection(result, externalIdsImported);

                using (Diagnostics.Sync.StartSpan("ProcessImportObjects").SetTag("objectCount", totalObjectsImported))
                {
                    // File-based imports are single-page, so crossPageSeenExternalIds is not needed
                    // but we pass null for consistency with the method signature. A Full Import splits the file into units.
                    await ProcessImportedPageAsync(result, connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated, crossPageSeenExternalIds: null);
                }

                SampleHeldAttributeValues(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);

                // Mark file processing complete
                _activity.ObjectsProcessed = totalObjectsImported;
                await _syncRepo.UpdateActivityAsync(_activity);
                break;
            }
            default:
                throw new NotSupportedException("Connector inheritance type is not supported (not calls, not files)");
        }

        // Connector warnings are notes about how the import was performed, not about any one object, so they go on the
        // Activity itself: an execution item with no Connected System Object would inflate the error counts. Recorded
        // before the cancellation check for the same reason as the exclusion figure below (#1468).
        ActivityMessage.AddConnectorWarnings(_activity, _connectorWarnings);

        // Recorded before the cancellation check below, because an abandoned run still read and threw those
        // entries away and the administrator asking why it was slow is owed the figure either way.
        await RecordExclusionDiscardsAsync(entriesDiscardedByExclusion);

        // If cancelled during import, skip all post-import phases (deletions, references, persistence). A Delta Import's
        // in-memory CSO collections are discarded cleanly, as nothing has been persisted yet. A Full Import keeps the units
        // it saved and discards the one it was building; the import-incomplete marker it set before the first unit holds
        // synchronisation back until a Full Import completes (#2521).
        if (_cancellationTokenSource.IsCancellationRequested)
        {
            Log.Information("PerformImportAsync: Cancellation requested. Skipping persistence and post-import phases ({Units} unit(s) already saved).", StagedUnitCount);
            await CloseStoppedStagedRunAsync();
            return;
        }

        // The last unit of a Full Import, before anything that reads what the run saved (#2521).
        if (StagesUnits)
            await StageUnitAsync(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);

        // A Delta Import's deletes are decided as one, once every page has been read and before anything is saved (#2089).
        // Withheld, they must be read again: the watermark the run started with is kept, as for a run that fails, so the
        // next Delta Import reports them again until an administrator acts on the warning.
        if (_connectedSystemRunProfile.RunType == ConnectedSystemRunType.DeltaImport
            && await WithholdConnectorReportedDeletesOverTheLimitsAsync(connectedSystemObjectsToBeUpdated))
        {
            watermarkToRecord = null;
            watermarkReached = null;
            reasonToRecordNoWatermark ??= "it withheld the deletes its Connector reported, which the next Delta Import must read again";
        }

        // Deletion detection: an object JIM holds that the run did not return is gone, but only where the run read every
        // object in its scope (#2720): a Full Import, or a Delta Import whose Connector read everything instead of its
        // changes. A Delta Import that read changes returns only what changed, so absence from it says nothing; the deletes
        // its Connector reports are applied in ProcessImportObjectsAsync, via ObjectChangeType.Deleted.
        // A run that read nothing is not taken as proof that everything was deleted: it more likely failed to collect the
        // data. If every object really has gone, an administrator clears the Connected System instead.
        var deletionDetectionCompleted = false;
        if (totalObjectsImported > 0 && ReadEveryObjectInScope)
        {
            // Deletion detection is the run's first write: it removes stale Pending Exports, and the Unconfirmed Create
            // retry below marks exports for retry.
            await MarkImportIncompleteBeforeFirstWriteAsync();

            // Get count of existing CSOs to determine how many we need to check for deletions.
            // Scope to the Run Profile's partition so that partition-scoped full imports only
            // check their own CSOs, not CSOs from other partitions (which would be false deletions).
            var deletionPartitionId = _connectedSystemRunProfile.Partition?.Id;
            var existingCsoCount = await _syncRepo.GetConnectedSystemObjectCountAsync(_connectedSystem.Id, deletionPartitionId);
            _activity.ObjectsToProcess = existingCsoCount;
            _activity.ObjectsProcessed = 0;
            await _phases.EnterAsync(RunPhaseKeys.ImportDeletions);
            var deletionsSw = System.Diagnostics.Stopwatch.StartNew();
            using (Diagnostics.Sync.StartSpan("ProcessDeletions"))
            {
                deletionDetectionCompleted = await ProcessConnectedSystemObjectDeletionsAsync(externalIdsImported, connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated, deletionPartitionId);
            }
            deletionsSw.Stop();
            Log.Information("PerformImportAsync: PHASE TIMING — Deletion detection: {DeletionSeconds:F1}s ({ExistingCount} existing CSOs checked)",
                deletionsSw.Elapsed.TotalSeconds, existingCsoCount);

            // Retry an exported Create this complete read never confirmed. Separate from deletion
            // detection above, which deliberately excludes Pending Provisioning CSOs (an absent one must
            // never be marked Obsolete); see SyncEngine.IsExportedCreateUnseenByCompleteRead.
            var retrySw = System.Diagnostics.Stopwatch.StartNew();
            using (Diagnostics.Sync.StartSpan("RetryUnconfirmedExportedCreates"))
            {
                await RetryUnconfirmedExportedCreatesAsync(externalIdsImported, ObjectsUpdatedThisRun(connectedSystemObjectsToBeUpdated),
                    deletionPartitionId, totalObjectsImported);
            }
            retrySw.Stop();
            Log.Information("PerformImportAsync: PHASE TIMING: Unconfirmed Create retry: {RetrySeconds:F1}s", retrySw.Elapsed.TotalSeconds);
        }

        // Deletion detection and the retry are the last to read the External IDs the run read, so they are released here
        // rather than held through the save phase (#2521).
        externalIdsImported.Clear();

        // A Delta Import that read every object stands in for a Full Import, and its deletions are found by absence rather
        // than read from a change log (#2720). Where that check did not run to completion (refused by the Run Profile's
        // deletion limits, an Object Type held back because an External ID could not be read, or nothing read at all),
        // recording the new watermark would leave the next Delta Import reading only the changes after it, and the objects
        // gone before it in JIM for good. The run keeps the watermark it started with instead, as one that withholds the
        // deletes its Connector reported does (#2089), so the next Delta Import reads everything and checks again.
        if (IsDeltaImportThatReadEveryObject && !deletionDetectionCompleted)
        {
            Log.Warning("PerformImportAsync: This Delta Import read every object in scope, but its deletion detection did not run to completion " +
                "({ObjectsRead} objects read). The watermark the run started with is kept, so the next Delta Import reads every object and checks again.",
                totalObjectsImported);
            watermarkToRecord = null;
            watermarkReached = null;
            reasonToRecordNoWatermark ??= "it read every object instead of its changes, and its deletion detection did not run to completion";
        }

        // An Object Type change is only carried out where deletion detection retired what it replaces (#2049). It
        // always runs on a Full Import that read anything, which is the only kind of run that can carry one out, so
        // this only matters if that ever stops being true: a replacement nothing retired its predecessor for is
        // withdrawn rather than left beside it.
        if (!_objectTypeChangesReconciled)
            ReconcileCarriedOutObjectTypeChanges(new HashSet<Guid>(), connectedSystemObjectsToBeCreated);

        // What deletion detection marked and has not saved yet, and the Object Type change replacements that stood (#2521).
        if (StagesUnits && !_cancellationTokenSource.IsCancellationRequested)
            await StageUnitAsync(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);

        importPhaseSw.Stop();
        Log.Information("PerformImportAsync: PHASE TIMING — Import + processing: {ImportPhaseSeconds:F1}s",
            importPhaseSw.Elapsed.TotalSeconds);

        Log.Information("PerformImportAsync: Import complete. CSOs to create: {Creates}, to update: {Updates}, GC heap: {HeapMB:N0}MB, Working set: {WorkingSetMB:N0}MB",
            StagesUnits ? _stagedCreateCount : connectedSystemObjectsToBeCreated.Count,
            StagesUnits ? _stagedUpdateCount : connectedSystemObjectsToBeUpdated.Count,
            GC.GetTotalMemory(false) / 1024 / 1024,
            System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1024 / 1024);

        if (_cancellationTokenSource.IsCancellationRequested)
        {
            Log.Information("PerformImportAsync: Cancellation requested after deletion detection. Skipping persistence.");
            await CloseStoppedStagedRunAsync();
            return;
        }

        int createdCount;
        int updatedObjectCount;
        PendingExportReconciliationRun? reconciliation;
        if (StagesUnits)
        {
            // A Full Import saved every unit as it went (#2521). What is left is the references a unit saved before the object
            // they name was read, the change records' references written by identifier alone, and the summary.
            createdCount = _stagedCreateCount;
            updatedObjectCount = _stagedUpdateCount;
            reconciliation = _unitReconciliation;

            _activity.ObjectsToProcess = _outstandingReferenceHolders.Count;
            _activity.ObjectsProcessed = 0;
            await _phases.EnterAsync(RunPhaseKeys.ImportResolveReferences);
            var sweepSw = System.Diagnostics.Stopwatch.StartNew();
            await ResolveOutstandingReferencesAsync();
            ReportReferenceResolutionSummary();

            // The run's last writes: what the units wrote by an identifier the fix-ups can still resolve (an object
            // saved by an earlier run), in the values and in the change records, and the identifiers objects this run
            // did not save kept for an object it created, such as a restored member (#3205).
            await _phases.EnterAsync(RunPhaseKeys.ImportSave);
            await FixupCrossBatchReferencesAsync();
            await _syncRepo.UpdateActivityAsync(_activity);
            sweepSw.Stop();
            Log.Information("PerformImportAsync: PHASE TIMING: Reference sweep: {SweepSeconds:F1}s ({ObjectsWithRefs} objects with references saved before what they name); {Units} unit(s) saved, the largest live heap at a unit boundary {PeakLiveMB:N0}MB",
                sweepSw.Elapsed.TotalSeconds, _outstandingReferenceHolders.Count, StagedUnitCount, PeakUnitBoundaryLiveHeapBytes / 1024 / 1024);
            _outstandingReferenceHolders.Clear();
        }
        else
        {
            // now that all objects have been imported, we can attempt to resolve unresolved reference attribute values
            // i.e. attempt to convert unresolved reference strings into hard links to other Connected System Objects
            var objectsWithReferences = connectedSystemObjectsToBeCreated.Count(cso => cso.AttributeValues.Any(av => !string.IsNullOrEmpty(av.UnresolvedReferenceValue))) +
                                        connectedSystemObjectsToBeUpdated.Count(cso => cso.PendingAttributeValueAdditions.Any(av => !string.IsNullOrEmpty(av.UnresolvedReferenceValue)));
            _activity.ObjectsToProcess = objectsWithReferences;
            _activity.ObjectsProcessed = 0;
            await _phases.EnterAsync(RunPhaseKeys.ImportResolveReferences);
            var resolveRefsSw = System.Diagnostics.Stopwatch.StartNew();
            using (Diagnostics.Sync.StartSpan("ResolveReferences"))
            {
                await ResolveReferencesAsync(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);
            }
            resolveRefsSw.Stop();
            Log.Information("PerformImportAsync: PHASE TIMING — Reference resolution: {ResolveRefsSeconds:F1}s ({ObjectsWithRefs} objects with refs)",
                resolveRefsSw.Elapsed.TotalSeconds, objectsWithReferences);
            SampleHeldAttributeValues(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);

            // now persist all CSOs which will also create the required Change Objects within the Activity.
            var totalChanges = connectedSystemObjectsToBeCreated.Count + connectedSystemObjectsToBeUpdated.Count;
            _activity.ObjectsToProcess = totalChanges;
            _activity.ObjectsProcessed = 0;
            // Force GC before the memory-intensive save phase to reclaim import result objects,
            // temporary strings, and other transient allocations from the import processing.
            // At 100K objects, this can reclaim hundreds of MB.
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
            Log.Information("PerformImportAsync: Starting save phase. Creates: {Creates}, Updates: {Updates}, RPEIs: {Rpeis}, GC heap: {HeapMB:N0}MB, Working set: {WorkingSetMB:N0}MB",
                connectedSystemObjectsToBeCreated.Count, connectedSystemObjectsToBeUpdated.Count, _activityRunProfileExecutionItems.Count,
                GC.GetTotalMemory(true) / 1024 / 1024,
                System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1024 / 1024);
            await _phases.EnterAsync(RunPhaseKeys.ImportSave);
            var savePhaseSw = System.Diagnostics.Stopwatch.StartNew();
            var createsToSave = connectedSystemObjectsToBeCreated.Count;
            using (var persistSpan = Diagnostics.Database.StartSpan("PersistConnectedSystemObjects"))
            {
                persistSpan.SetTag("createCount", createsToSave);
                persistSpan.SetTag("updateCount", connectedSystemObjectsToBeUpdated.Count);

                // Log RPEI error status before persistence
                var rpeiWithErrors = _activityRunProfileExecutionItems.Where(r => r.ErrorType != null && r.ErrorType != ActivityRunProfileExecutionItemErrorType.NotSet).ToList();
                if (rpeiWithErrors.Count > 0)
                {
                    Log.Warning("About to persist {RpeiCount} RPEIs. {RpeiErrorCount} have errors: {ErrorDetails}",
                        _activityRunProfileExecutionItems.Count,
                        rpeiWithErrors.Count,
                        string.Join("; ", rpeiWithErrors.Select(r => $"[Id={r.Id}, ErrorType={r.ErrorType}, Message={LogSanitiser.Sanitise(r.ErrorMessage)}]")));
                }

                reconciliation = await StageImportedObjectsAsync(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);
            }

            // Objects saved more than once are reconciled now, once each, as every object was once the save phase was over.
            if (reconciliation != null && !_cancellationTokenSource.IsCancellationRequested)
                await ReconcileDeferredAsync(reconciliation);

            savePhaseSw.Stop();
            Log.Information("PerformImportAsync: PHASE TIMING — Save (create + update): {SavePhaseSeconds:F1}s ({Creates} creates, {Updates} updates)",
                savePhaseSw.Elapsed.TotalSeconds, createsToSave, connectedSystemObjectsToBeUpdated.Count);

            createdCount = createsToSave;
            updatedObjectCount = connectedSystemObjectsToBeUpdated.Count;
        }

        // Pending Export reconciliation (the confirming import) ran as each update batch was saved, above. What it decided
        // for the batches it reached stands, and the execution items it raised for objects the import did not change are
        // recorded whatever happens next, so no Pending Export it deleted goes unreported.
        if (_cancellationTokenSource.IsCancellationRequested)
        {
            Log.Information("PerformImportAsync: Cancellation requested. Skipping the rest of reconciliation.");
            if (StagesUnits)
                await CloseStoppedStagedRunAsync();
            else if (reconciliation != null)
            {
                CompletePendingExportReconciliation(reconciliation);
                await FlushImportRpeisAsync([], alsoCountInActivityTotals: reconciliation.RaisedItemTotals);
            }
            return;
        }

        // Note: connectedSystemObjectsToBeUpdated's CSOs no longer have populated AttributeValues
        // at this point - ReleaseHydratedAttributeValues cleared each batch's above, once
        // persisted and reconciled, to bound memory at scale (#1079 Regression B). The holds
        // below need only their ids.
        var updatedCsoIds = ObjectsUpdatedThisRun(connectedSystemObjectsToBeUpdated);

        _activity.ObjectsToProcess = reconciliation?.ReconciledCount ?? 0;
        _activity.ObjectsProcessed = _activity.ObjectsToProcess;
        await _phases.EnterAsync(RunPhaseKeys.ImportReconcile);
        var reconcileSw = System.Diagnostics.Stopwatch.StartNew();
        if (reconciliation != null)
        {
            await ConfirmRemovalsOfReferencesToDeletedObjectsAsync(reconciliation);
            using (Diagnostics.Sync.StartSpan("CompletePendingExportReconciliation"))
            {
                CompletePendingExportReconciliation(reconciliation);
            }
        }

        // A change held until its Initial Password is delivered is judged at every import, not only one that returns its
        // account (#2039): reconciliation above covers only the objects this import updated, and an unchanged account
        // is skipped by its hash on a Full Import and never returned by a Delta Import.
        using (Diagnostics.Sync.StartSpan("JudgeUnreconciledInitialPasswordHolds"))
        {
            await JudgeUnreconciledInitialPasswordHoldsAsync(updatedCsoIds);
        }

        // Likewise a change awaiting Exchange whose queued change has gone without Exchange touching the object (#2021).
        using (Diagnostics.Sync.StartSpan("JudgeUnreconciledExchangeHolds"))
        {
            await JudgeUnreconciledExchangeHoldsAsync(updatedCsoIds);
        }

        // Likewise an exported change an eventually consistent Connected System has not shown, on an object this import
        // did not return (#3224): held and stated inside the Connector's settling window, reported and sent again after.
        using (Diagnostics.Sync.StartSpan("JudgeUnreconciledSettlingHolds"))
        {
            await JudgeUnreconciledSettlingHoldsAsync(updatedCsoIds);
        }
        reconcileSw.Stop();
        Log.Information("PerformImportAsync: PHASE TIMING — Reconciliation: {ReconcileSeconds:F1}s ({UpdateCount} CSOs)",
            reconcileSw.Elapsed.TotalSeconds, updatedObjectCount);

        // Validate all RPEIs before persisting - catch any that have no CSO and no error (indicates a bug)
        // Check for RPEIs where: Create operation, no CSO ID assigned, and no error recorded
        var orphanedRpeis = _activityRunProfileExecutionItems
            .Where(r => r.ObjectChangeType == ObjectChangeType.Added &&
                        r.ConnectedSystemObjectId == null &&
                        r.ErrorType == ActivityRunProfileExecutionItemErrorType.NotSet)
            .ToList();

        if (orphanedRpeis.Count > 0)
        {
            foreach (var orphanedRpei in orphanedRpeis)
            {
                var extId = orphanedRpei.ConnectedSystemObject?.ExternalIdAttributeValue?.StringValue ?? "[unknown]";
                var hasCsoRef = orphanedRpei.ConnectedSystemObject != null;
                Log.Error("VALIDATION FAILURE: RPEI has ObjectChangeType=Create but no ConnectedSystemObjectId and no error. HasCsoRef={HasCsoRef}, ExtId={ExtId}. This is a bug! Setting error type.",
                    hasCsoRef, LogSanitiser.Sanitise(extId));
                orphanedRpei.ErrorType = ActivityRunProfileExecutionItemErrorType.CsoCreationFailed;
                ActivityMessage.SetError(orphanedRpei, ActivityMessage.Create(nameof(ActivityMessages.ImportOrphanedItem), extId, hasCsoRef.ToString()));
            }
        }

        // Flush any remaining RPEIs (e.g., from reconciliation or validation)
        var remainingRpeiCount = _activityRunProfileExecutionItems.Count;
        _activity.ObjectsToProcess = remainingRpeiCount;
        _activity.ObjectsProcessed = 0;
        await _phases.EnterAsync(RunPhaseKeys.ImportRecordResults, ActivityMessage.Create(nameof(ActivityMessages.ProgressRecordingResults)));
        await FlushImportRpeisAsync(alsoCountInActivityTotals: reconciliation?.RaisedItemTotals);
        _activity.ObjectsProcessed = remainingRpeiCount;

        // Summary stats were accumulated incrementally during each FlushImportRpeisAsync call (production).
        // In tests (EF fallback), RPEIs were added to Activity.RunProfileExecutionItems — compute stats
        // from them now so tests that check stats before CompleteActivityBasedOnExecutionResultsAsync work.
        if (_activity.RunProfileExecutionItems.Count > 0)
            Worker.CalculateActivitySummaryStats(_activity);

        // Everything this run read is now staged and its results recorded, so the watermark the Connector returned
        // can finally be recorded (#1868). Every earlier way out of the run (an exception, or cancellation) leaves the
        // watermark the run started with, so the next Delta Import re-reads what this one did not stage; re-reading
        // an already staged change is harmless, skipping an unstaged one is not.
        if (_partitionWatermarksHanded != null)
        {
            // A Connector that keeps a watermark per Partition (#2715): its persisted connector data and each Partition's
            // watermark are recorded by one write, so neither lands without the other.
            await RecordPartitionWatermarksAsync(watermarkToRecord, partitionWatermarksReached, reasonToRecordNoWatermark);
        }
        else if (watermarkToRecord != null)
        {
            Log.Debug("PerformImportAsync: Recording the Connector's new watermark for Connected System {ConnectedSystemId} now that the run has staged everything it read. Old value: '{OldWatermark}', new value: '{NewWatermark}'",
                _connectedSystem.Id, LogSanitiser.Sanitise(_connectedSystem.PersistedConnectorData), LogSanitiser.Sanitise(watermarkToRecord));
            await _syncServer.UpdateConnectedSystemPersistedConnectorDataAsync(_connectedSystem, watermarkToRecord);
        }

        if (watermarkReached != null)
            _activity.ImportWatermarkTo = watermarkReached;

        // Everything the run read is saved, so what it marked is whole again, and so is what an earlier stopped run left,
        // where this run read all of it (#2521).
        await SettleImportIncompleteMarkerAsync(totalObjectsImported);

        // The run is done: leave the Activity describing the whole of it, not its last internal phase. Every
        // phase above set the counters to its own work (the flush just now to the handful of items it had
        // left, usually none) and the phase label as the message, so a finished import read "0 / 0" and
        // "Recording results" for ever after. The message follows the synchronisation and export processors'
        // shape, average throughput included, so the three run types read alike on the Activity list.
        _activity.ObjectsToProcess = totalObjectsImported;
        _activity.ObjectsProcessed = totalObjectsImported;
        var unchangedCount = _hashSkippedCount + _unchangedObjectCount;
        _activity.MessageDetail = ActivityMessage.ImportComplete(totalObjectsImported, createdCount, _updatedObjectCount, unchangedCount,
            _connectorReportedDeletionCount, _detectedDeletionCount, _activity.TotalErrors, throughput.CompletionArgument(totalObjectsImported),
            _withheldDeletionCount);

        await _syncRepo.UpdateActivityAsync(_activity);

        // SPEC-1082 D12: end-of-import summary, alongside the phase timings above.
        Log.Information("PerformImportAsync: Content hash summary: Total objects: {TotalObjects}, Skipped by hash: {SkippedByHash}, Created: {Created}, Updated (hydrated and diffed): {Updated}",
            totalObjectsImported, _hashSkippedCount, createdCount, updatedObjectCount);
        Log.Information("PerformImportAsync: Value normalisation summary: Dates canonicalised: {DatesCanonicalised}, Exact duplicates collapsed: {DuplicatesCollapsed}, Sub-microsecond collisions reported: {CollisionsReported}, True or false surpluses reported: {BooleanSurplusesReported}, Value-less rows swept: {ValuelessRowsSwept}",
            _normalisationSummary.DatesCanonicalised, _normalisationSummary.DuplicatesCollapsed, _normalisationSummary.CollisionsReported,
            _normalisationSummary.BooleanSurplusesReported, _valuelessRowsSweptCount);
        Log.Information("PerformImportAsync: Rejected object snapshot summary: Recorded: {Recorded}, Not recorded (run limit of {RunLimit} reached): {OverRunLimit}",
            _importedObjectSnapshotCount, ImportedObjectSnapshot.MaxSnapshotsPerRun, _importedObjectSnapshotsOverRunLimitCount);
        if (_connectedSystemRunProfile.VerifyImportContentHashes)
        {
            Log.Information("PerformImportAsync: Verification Mode summary: Dangerous disagreements: {DangerousDisagreements}, Benign mismatches: {BenignMismatches}",
                _verificationDangerousDisagreementCount, _verificationBenignMismatchCount);
        }

        // #2129: what became of each object read. Every object read is created, updated, unchanged, a reported deletion
        // (applied, or withheld by the Run Profile's deletion limits, #2089), or rejected with an error, so the rejected
        // figure is what is left; detected deletions were not read and stand apart. A negative remainder means an object
        // was counted twice, which is a counting fault, not a data fault.
        var rejectedCount = totalObjectsImported - createdCount - _updatedObjectCount - unchangedCount - _connectorReportedDeletionCount - _withheldDeletionCount;
        Log.Information("PerformImportAsync: Outcome summary: Objects read: {TotalObjects}, Created: {Created}, Updated: {Updated}, Unchanged: {Unchanged} ({SkippedByHash} by content hash, {OtherUnchanged} compared or already deleted), Deleted: {ReportedDeletions} reported by the Connector and {DetectedDeletions} detected, Deletions withheld: {WithheldDeletions}, Rejected: {Rejected}, Errors: {Errors}",
            totalObjectsImported, createdCount, _updatedObjectCount, unchangedCount, _hashSkippedCount, _unchangedObjectCount,
            _connectorReportedDeletionCount, _detectedDeletionCount, _withheldDeletionCount, rejectedCount, _activity.TotalErrors);
        if (rejectedCount < 0)
        {
            Log.Warning("PerformImportAsync: The outcome counts exceed the {TotalObjects} objects read by {Excess}, so at least one object was counted twice. The Activity's message over-reports by that many; the objects themselves were processed as their execution items record.",
                totalObjectsImported, -rejectedCount);
        }

        if (_objectTypeChangesRefusedCount > 0)
        {
            Log.Warning("PerformImportAsync: Object Type change summary: Refused: {Refused}, Allowed: {Allowed}. Each refused object is reported on its own Run Profile Execution Item; the objects JIM holds were kept as they are.",
                _objectTypeChangesRefusedCount, _objectTypeChangesAllowedCount);
        }
        else if (_objectTypeChangesAllowedCount > 0)
        {
            Log.Information("PerformImportAsync: Object Type change summary: Refused: 0, Allowed: {Allowed}.", _objectTypeChangesAllowedCount);
        }

        // #2723: where the run placed what it read. An object in no Partition kept the Partition JIM held for it, which a
        // Partition-scoped run's deletion detection reads, so that is worth a warning: usually the Connected System's
        // Partitions are out of date.
        if (_partitionPlacement != null)
        {
            if (_placedInNoPartitionCount > 0)
            {
                Log.Warning("PerformImportAsync: Partition placement summary: Placed in a Partition: {Placed}, In no Partition: {InNoPartition}, Existing objects whose Partition changed: {Restamped}. " +
                    "An object in no Partition keeps the Partition JIM held for it, and a new one takes the Run Profile's; if one of the Connected System's Partitions is missing, retrieve its hierarchy.",
                    _placedInAPartitionCount, _placedInNoPartitionCount, _partitionRestampedCount);
            }
            else
            {
                Log.Information("PerformImportAsync: Partition placement summary: Placed in a Partition: {Placed}, In no Partition: {InNoPartition}, Existing objects whose Partition changed: {Restamped}.",
                    _placedInAPartitionCount, _placedInNoPartitionCount, _partitionRestampedCount);
            }
        }

        importSpan.SetTag("totalObjectsImported", totalObjectsImported);
        importSpan.SetTag("readEveryObjectInScope", ReadEveryObjectInScope);
        importSpan.SetTag("objectsCreated", createdCount);
        importSpan.SetTag("objectsUpdated", updatedObjectCount);
        importSpan.SetTag("objectsSkippedByHash", _hashSkippedCount);
        importSpan.SetTag("objectsChanged", _updatedObjectCount);
        importSpan.SetTag("objectsUnchanged", unchangedCount);
        importSpan.SetTag("objectsDeletedByConnector", _connectorReportedDeletionCount);
        importSpan.SetTag("objectsDeletionDetected", _detectedDeletionCount);
        importSpan.SetTag("objectsDeletionWithheld", _withheldDeletionCount);
        importSpan.SetTag("objectTypeChangesRefused", _objectTypeChangesRefusedCount);
        importSpan.SetTag("objectTypeChangesAllowed", _objectTypeChangesAllowedCount);
        if (_partitionPlacement != null)
        {
            importSpan.SetTag("objectsPlacedInAPartition", _placedInAPartitionCount);
            importSpan.SetTag("objectsPlacedInNoPartition", _placedInNoPartitionCount);
            importSpan.SetTag("objectsPartitionChanged", _partitionRestampedCount);
        }
        if (_connectedSystemRunProfile.VerifyImportContentHashes)
        {
            importSpan.SetTag("verificationDangerousDisagreements", _verificationDangerousDisagreementCount);
            importSpan.SetTag("verificationBenignMismatches", _verificationBenignMismatchCount);
        }
        importSpan.SetSuccess();
    }

    /// <summary>
    /// The save phase: writes the run's creates and updates in batches, with their execution items and change records, stamps
    /// each batch's content hash, and reconciles each update batch's Pending Exports once it is saved, releasing each
    /// batch's values as it goes. A Delta Import calls it once, at the end of the run; a Full Import once per unit (#2521).
    /// </summary>
    /// <param name="stagingUnit">True when saving one unit of a Full Import: the batch progress is left to the read it is
    /// part of, the cross-batch fix-ups wait for the end of the run, and the run's reconciliation carries on from unit to
    /// unit.</param>
    /// <returns>The run's Pending Export reconciliation, for the caller to complete; null when there was nothing to reconcile.</returns>
    private async Task<PendingExportReconciliationRun?> StageImportedObjectsAsync(List<ConnectedSystemObject> connectedSystemObjectsToBeCreated,
        List<ConnectedSystemObject> connectedSystemObjectsToBeUpdated, bool stagingUnit = false)
    {
        var createdCount = connectedSystemObjectsToBeCreated.Count;

        // The batches below commit one at a time, so a run that stops between them leaves the Connector Space holding part
        // of what it read: the Connected System is marked first (#2521). A run with nothing to save leaves it as it is.
        if (createdCount > 0 || connectedSystemObjectsToBeUpdated.Count > 0)
            await MarkImportIncompleteBeforeFirstWriteAsync();

        // Pre-generate IDs for ALL CSOs before batch saves begin. This eliminates
        // the cross-batch FK gap where a group in batch 1 references a user in batch 3
        // whose ID is still Guid.Empty. With all IDs assigned upfront, the per-batch
        // ReferenceValueId fixup in CreateConnectedSystemObjectsAsync can resolve ALL
        // reference FKs regardless of batch boundaries. Time-ordered, so the rows land on the
        // growing end of each index keyed on them (#2929).
        foreach (var cso in connectedSystemObjectsToBeCreated)
            TimeOrderedIds.AssignMissing(cso);

        // Sort CSOs so non-referencing objects (e.g., users) come before referencing objects
        // (e.g., groups with member DNs). Combined with committed ID tracking below, this
        // ensures referenced CSOs are already committed when referencing CSOs are persisted,
        // eliminating most cross-batch FK violations and reducing FixupCrossBatchReferenceIdsAsync work.
        connectedSystemObjectsToBeCreated.Sort((a, b) =>
        {
            var aHasRefs = a.AttributeValues.Any(av => av.ReferenceValueId.HasValue || av.ReferenceValue != null || !string.IsNullOrEmpty(av.UnresolvedReferenceValue));
            var bHasRefs = b.AttributeValues.Any(av => av.ReferenceValueId.HasValue || av.ReferenceValue != null || !string.IsNullOrEmpty(av.UnresolvedReferenceValue));
            return aHasRefs.CompareTo(bHasRefs); // false (0) before true (1)
        });

        // Process CSO creates in batches to bound memory. CreateConnectedSystemObjectsAsync
        // creates ConnectedSystemObjectChange graphs (~20 ChangeAttribute + ChangeAttributeValue
        // objects per CSO). At 100K CSOs this creates ~2-6M objects consuming 3-7GB if done at once.
        // Batching ensures change objects are persisted with their batch and released per batch (#2909).
        // We consume from the front of the list so processed CSOs and their attribute values
        // (~400MB at 100K objects) become GC-eligible immediately.
        var totalCreatedSoFar = 0;
        var totalToCreate = connectedSystemObjectsToBeCreated.Count;

        // Track CSO IDs committed in previous batches, of this unit and every earlier one (#2521). Passed to
        // CreateConnectedSystemObjectsAsync so that FKs pointing to already-committed CSOs are preserved instead of being nulled.
        var committedCsoIds = _csoIdsCreatedThisRun;

        while (connectedSystemObjectsToBeCreated.Count > 0)
        {
            var batchSize = Math.Min(ImportBatchSize, connectedSystemObjectsToBeCreated.Count);
            Log.Information("PerformImportAsync: Starting batch {BatchStart}-{BatchEnd} of {Total}",
                totalCreatedSoFar, totalCreatedSoFar + batchSize, totalToCreate);
            var csoBatch = connectedSystemObjectsToBeCreated.GetRange(0, batchSize);

            // Extract just the RPEIs for this batch of CSOs using object references.
            var batchCsoSet = new HashSet<ConnectedSystemObject>(csoBatch);
            var batchRpeis = _activityRunProfileExecutionItems
                .Where(r => r.ConnectedSystemObject != null && batchCsoSet.Contains(r.ConnectedSystemObject))
                .ToList();

            // The batch's objects and its history are written together (#2909): the execution items are readied
            // first, so the change records built for the objects name them, and then the objects, their values,
            // the items and the change records are written in one call, which leaves nothing of the batch if any
            // part of it fails.
            PrepareImportRpeisForWrite(batchRpeis);
            var batchRpeiCount = batchRpeis.Count;
            var batchSw = System.Diagnostics.Stopwatch.StartNew();
            var usedRawSql = await _syncServer.CreateConnectedSystemObjectsAsync(csoBatch, batchRpeis, committedCsoIds);
            _itemsCountedAsWritten |= usedRawSql;
            Log.Debug("PerformImportAsync: CreateConnectedSystemObjectsAsync took {ElapsedMs}ms for {Count} CSOs and {RpeiCount} RPEIs",
                batchSw.ElapsedMilliseconds, batchSize, batchRpeiCount);

            // Sync the FK on RPEIs from CSO IDs (pre-generated before the batch loop)
            foreach (var rpei in batchRpeis)
            {
                if (rpei.ConnectedSystemObject != null)
                    rpei.ConnectedSystemObjectId = rpei.ConnectedSystemObject.Id;
            }

            // SPEC-1082 D7: stamp this create batch's requested hashes now that its attribute
            // value writes (inside CreateConnectedSystemObjectsAsync) have committed.
            await StampBatchImportStateAsync(csoBatch, batchRpeis);

            // Track committed CSO IDs so future batches can preserve FK references to them
            foreach (var cso in csoBatch)
                committedCsoIds.Add(cso.Id);

            // Remove batch RPEIs from the main list and release them: they were written with their objects.
            _activityRunProfileExecutionItems.RemoveAll(r => r.ConnectedSystemObject != null && batchCsoSet.Contains(r.ConnectedSystemObject));
            ReleaseWrittenImportRpeis(batchRpeis, usedRawSql);

            // Remove processed CSOs from the front of the list so their attribute values
            // (~20 per CSO × ~200 bytes = ~4KB per CSO) become GC-eligible immediately.
            connectedSystemObjectsToBeCreated.RemoveRange(0, batchSize);

            totalCreatedSoFar += batchSize;
            Log.Information("PerformImportAsync: Batch complete ({Processed}/{Total}). GC heap: {HeapMB:N0}MB, Working set: {WorkingSetMB:N0}MB",
                totalCreatedSoFar, totalToCreate,
                GC.GetTotalMemory(false) / 1024 / 1024,
                System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1024 / 1024);
            if (!stagingUnit)
            {
                _activity.ObjectsProcessed = totalCreatedSoFar;
                await _syncRepo.UpdateActivityMessageAsync(_activity, ActivityMessage.Create(nameof(ActivityMessages.ProgressCreatingCsos)));
                await _syncRepo.UpdateActivityProgressOutOfBandAsync(_activity);
            }
            SampleHeldAttributeValues(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);
        }

        // A unit leaves them to the end of the run (#2521), when every unit is saved; so, as nothing then resolves a unit's
        // values between its save and its reconciliation, what it holds is what it saved.
        var crossBatchFixed = stagingUnit ? 0 : await FixupCrossBatchReferencesAsync();

        // Process CSO updates in batches to reduce EF change tracker pressure and report progress.
        // UpdateConnectedSystemObjectsAsync builds ConnectedSystemObjectChange graphs and EF tracks
        // child entity changes (attribute value adds/deletes). At 100K CSOs this creates millions of
        // tracked entities consuming GBs if done at once. Batching ensures SaveChangesAsync processes
        // only ~2K entities at a time and progress is reported after each batch.
        // Note: unlike the create phase, we don't RemoveRange here because the holds judged after the
        // save phase (JudgeUnreconciled*HoldsAsync) need the full list of updated CSO ids.
        var totalToUpdate = connectedSystemObjectsToBeUpdated.Count;

        // Pending Export reconciliation runs as each update batch is saved (#2908), judging each object from the values
        // the import holds for it, exactly as saved, before they are released below. Reloading every object after the
        // save phase cost the 500,000-object confirming import 79 s.
        var updatedCsoIds = connectedSystemObjectsToBeUpdated.Select(cso => cso.Id).ToList();
        var reconciliation = stagingUnit
            ? await PrepareUnitReconciliationAsync(updatedCsoIds)
            : await BeginPendingExportReconciliationAsync(updatedCsoIds);

        if (!stagingUnit)
        {
            _activity.ObjectsProcessed = createdCount;
            await _syncRepo.UpdateActivityAsync(_activity);
        }

        for (var batchStart = 0; batchStart < totalToUpdate; batchStart += ImportBatchSize)
        {
            var batchSize = Math.Min(ImportBatchSize, totalToUpdate - batchStart);
            Log.Information("PerformImportAsync: Starting update batch {BatchStart}-{BatchEnd} of {Total}",
                batchStart, batchStart + batchSize, totalToUpdate);
            var csoBatch = connectedSystemObjectsToBeUpdated.GetRange(batchStart, batchSize);

            // Extract just the RPEIs for this batch of CSOs.
            // Update-phase CSOs already have real IDs, so we match by ConnectedSystemObjectId.
            var batchCsoIds = new HashSet<Guid>(csoBatch.Select(c => c.Id));
            var batchRpeis = _activityRunProfileExecutionItems
                .Where(r => r.ConnectedSystemObjectId.HasValue && batchCsoIds.Contains(r.ConnectedSystemObjectId.Value))
                .ToList();

            // The batch's Pending Exports, loaded as it is reached rather than all at once (#2521); the next batch's start
            // loading alongside this one's save. Then what each object reconciliation may judge from memory holds before the
            // save, so that afterwards it can be shown to hold exactly what was written (#2908). Neither is taken once
            // cancellation is requested: the batches still saved are left to the next import to reconcile, as the whole
            // run's were before.
            var reconcileThisBatch = reconciliation != null && !_cancellationTokenSource.IsCancellationRequested;
            if (reconcileThisBatch)
            {
                var nextBatchStart = batchStart + batchSize;
                var nextBatch = nextBatchStart < totalToUpdate
                    ? connectedSystemObjectsToBeUpdated.GetRange(nextBatchStart, Math.Min(ImportBatchSize, totalToUpdate - nextBatchStart))
                    : null;
                await LoadBatchPendingExportsAsync(reconciliation!, csoBatch, nextBatch);
            }

            var valuesBeforeSave = reconcileThisBatch ? CaptureValuesBeforeSave(reconciliation!, csoBatch) : null;

            // Read before the save, which folds each object's pending changes into its values.
            var enabledSinceJimDisabledThem = AccountsEnabledSinceJimDisabledThem(csoBatch);

            using (Diagnostics.Sync.StartSpan("UpdateConnectedSystemObjectsBatch").SetTag("csoCount", batchSize))
            {
                await _syncServer.UpdateConnectedSystemObjectsAsync(csoBatch, batchRpeis);
            }
            await _syncRepo.UpdateConnectedSystemObjectDisabledByJimAsync(enabledSinceJimDisabledThem);

            // SPEC-1082 D7: stamp this update batch's requested hashes now that its attribute
            // value writes have committed, and BEFORE ReleaseHydratedAttributeValues below.
            await StampBatchImportStateAsync(csoBatch, batchRpeis);

            // The execution items reconciliation merges its outcomes onto, taken before the flush empties the list: an
            // object's first. Only update-phase items are needed; a created object has no Pending Export.
            var importItemsByCsoId = new Dictionary<Guid, ActivityRunProfileExecutionItem>(batchRpeis.Count);
            foreach (var rpei in batchRpeis.Where(r => r.ConnectedSystemObjectId.HasValue))
                importItemsByCsoId.TryAdd(rpei.ConnectedSystemObjectId!.Value, rpei);

            // Remove batch RPEIs from the main list and flush them
            _activityRunProfileExecutionItems.RemoveAll(r => r.ConnectedSystemObjectId.HasValue && batchCsoIds.Contains(r.ConnectedSystemObjectId.Value));
            _itemsCountedAsWritten |= await FlushImportRpeisAsync(batchRpeis);

            // Reconcile this batch's Pending Exports while the import still holds its objects' values, and write the
            // outcomes it merges onto the items just flushed, so neither the values nor the outcomes accumulate.
            if (reconcileThisBatch)
                await ReconcileSavedBatchAsync(reconciliation!, csoBatch, valuesBeforeSave!, importItemsByCsoId, crossBatchFixed > 0);
            foreach (var cso in csoBatch)
                _connectedSystemObjectsLoadedWhole.Remove(cso);

            // Release this batch's hydrated AttributeValues now that it's been persisted. See
            // ReleaseHydratedAttributeValues for why this is safe (#1079 Regression B: an OOM
            // kill on 2026-07-21 traced to these values otherwise staying resident for the
            // rest of the run). Note this batch was hydrated via GetConnectedSystemObjectsByIdsAsync
            // with AsNoTrackingWithIdentityResolution, so it was never in the change tracker in
            // the first place; ClearChangeTracker() below does not touch it.
            ReleaseHydratedAttributeValues(csoBatch);

            // Clear the change tracker after each update batch, in case anything else in this
            // DbContext scope (e.g. RPEIs/Activity entities) was tracked during the batch. This
            // prevents tracker bloat from accumulating across 50+ batches of 2000 CSOs each.
            _syncRepo.ClearChangeTracker();

            Log.Information("PerformImportAsync: Update batch complete ({Processed}/{Total}). GC heap: {HeapMB:N0}MB, Working set: {WorkingSetMB:N0}MB",
                batchStart + batchSize, totalToUpdate,
                GC.GetTotalMemory(false) / 1024 / 1024,
                System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1024 / 1024);
            if (!stagingUnit)
            {
                _activity.ObjectsProcessed = createdCount + batchStart + batchSize;
                await _syncRepo.UpdateActivityMessageAsync(_activity, ActivityMessage.Create(nameof(ActivityMessages.ProgressUpdatingCsos)));
                await _syncRepo.UpdateActivityProgressOutOfBandAsync(_activity);
            }
            SampleHeldAttributeValues(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);
        }

        return reconciliation;
    }

    /// <summary>
    /// The cross-batch fix-ups, once every create is saved: a reference value written without its object's id (its object
    /// in a later batch, or saved by an earlier run) is matched to the object whose Secondary External ID it names, and so is
    /// each such value of the change records. Returns how many reference values were fixed up.
    /// </summary>
    /// <remarks>
    /// The first fix-up covers every outstanding value of the Connected System, not only those of the objects this run
    /// saved, and matches by External ID as well where the import's own lookup would (#3205): an object this run created
    /// may be one that an object it did not save still names, as a group names a member that was deleted in the source
    /// and restored under the same identifier. It marks each object holding a value it links pending synchronisation,
    /// so the next synchronisation processes it.
    /// </remarks>
    private async Task<int> FixupCrossBatchReferencesAsync()
    {
        // Defence-in-depth: fix up any remaining unresolved ReferenceValueId FKs via SQL.
        // With upfront ID pre-generation, cross-batch references within the same import run
        // should already be resolved. This fixup still handles edge cases such as cross-run
        // references (e.g., groups imported in a later run referencing users from a prior run).
        var crossBatchFixed = await _syncRepo.FixupCrossBatchReferenceIdsAsync(_connectedSystem.Id);
        if (crossBatchFixed > 0)
            Log.Information("PerformImportAsync: Fixed up {Count} cross-batch reference FKs after all create batches completed.", crossBatchFixed);

        var changeRecordFixed = await _syncRepo.FixupCrossBatchChangeRecordReferenceIdsAsync(_connectedSystem.Id);
        if (changeRecordFixed > 0)
            Log.Information("PerformImportAsync: Fixed up {Count} cross-batch change record reference FKs after all create batches completed.", changeRecordFixed);

        return crossBatchFixed;
    }

    /// <summary>
    /// Run Profile Safeguards (#1618, Layer 2): what deletion detection found, sorted into the two
    /// groups <see cref="ApplyDeletionCandidatesAsync"/> treats differently, as summaries (#2521): a candidate is held as
    /// its id, status and Object Type until it is applied, and only the ones marked as deleted are ever loaded whole.
    /// Objects not found in the Connector Space, and objects already processed elsewhere in this import run, are dropped
    /// before this point and never appear in either list; see <see cref="ResolveAndClassifyDeletionCandidatesAsync{T}"/>.
    /// </summary>
    /// <param name="AlreadyObsolete">
    /// Candidates already <see cref="ConnectedSystemObjectStatus.Obsolete"/> when resolved: this is not
    /// their first missing import, so applying only clears any stale Pending Export against them.
    /// </param>
    /// <param name="NewlyMarked">
    /// Candidates that would be newly marked as deleted this run: the count the Run Profile's
    /// <see cref="ConnectedSystemRunProfile.MaxDetectedDeletions"/> and
    /// <see cref="ConnectedSystemRunProfile.MaxDetectedDeletionsPercent"/> limits are checked against.
    /// </param>
    private sealed record DeletionCandidates(List<ConnectedSystemObjectExternalIdMatch> AlreadyObsolete, List<ConnectedSystemObjectExternalIdMatch> NewlyMarked);

    /// <summary>
    /// How many deletion candidates are resolved, or applied, at a time (#2521): one statement resolves this many missing
    /// External IDs, and one clears this many candidates' stale Pending Exports and loads the ones to mark.
    /// </summary>
    private const int DeletionCandidateBatchSize = 1000;

    /// <summary>
    /// Run Profile Safeguards (#1618, Layer 2) Phase A: resolves which Connected System Objects
    /// deletion detection would act on, with no side effects, so Phase B
    /// (<see cref="ApplyDeletionCandidatesAsync"/>) can decide whether the whole run's worth of
    /// detected deletions is within the Run Profile's limits before anything is touched.
    /// </summary>
    /// <param name="updatedCsoIds">The ids of the objects this run already updated. They are not deletion candidates even
    /// if their External ID is not in the import (e.g. because their External ID was updated during import processing and
    /// the new value is not in <paramref name="externalIdsImported"/>).</param>
    private async Task<DeletionCandidates> ResolveDeletionCandidatesAsync(ImportedExternalIds externalIdsImported, IEnumerable<Guid> updatedCsoIds, int? partitionId, IReadOnlyCollection<ConnectedSystemObjectType> objectTypesToCheck)
    {
        var candidates = new DeletionCandidates([], []);

        var processedCsoIds = updatedCsoIds.ToHashSet();

        // An object the import returned under another Object Type, and that this run refused to re-type, is still
        // in the Connected System (#2049): its absence from its own type's External IDs is not a deletion.
        processedCsoIds.UnionWith(_csoIdsHeldUnderAnotherObjectType);

        // have any objects been deleted in the Connected System since our last import? A deselected Object Type is
        // walked here too (see ResolveDeletionDetectionObjectTypesAsync): the import no longer returns its objects,
        // so every one of them is missing, which is exactly what taking the type out of management means.
        foreach (var objectType in objectTypesToCheck)
        {
            // what's the external id attribute for this object type?
            var objectTypeExternalIdAttribute = objectType.Attributes.Single(q => q.IsExternalId);

            // The External IDs this run read for the type. Whether a held text value is among them follows the External
            // ID's case-exact declaration (#2051); the other types compare by value, a decimal numerically.
            var imported = externalIdsImported.ForObjectType(objectType.Id, objectTypeExternalIdAttribute.CaseExact);

            // For each type: the External IDs JIM holds (objects of the type in the run's scope, not Pending Provisioning),
            // less the ones the run read, each held value once; each missing one is then resolved to the object it names.
            switch (objectTypeExternalIdAttribute.Type)
            {
                case AttributeDataType.Number:
                {
                    var held = await _syncRepo.GetAllExternalIdAttributeValuesOfTypeIntAsync(_connectedSystem.Id, objectType.Id, partitionId);
                    await ResolveAndClassifyDeletionCandidatesAsync(HeldValuesNotImported(held, imported.Ints, EqualityComparer<int>.Default),
                        objectType.Id, partitionId, objectTypeExternalIdAttribute.Id, processedCsoIds, candidates);
                    break;
                }
                case AttributeDataType.Text:
                {
                    var held = await _syncRepo.GetAllExternalIdAttributeValuesOfTypeStringAsync(_connectedSystem.Id, objectType.Id, partitionId);
                    await ResolveAndClassifyDeletionCandidatesAsync(
                        HeldValuesNotImported(held, imported.Strings, IdentifierKey.Comparer(objectTypeExternalIdAttribute.CaseExact)),
                        objectType.Id, partitionId, objectTypeExternalIdAttribute.Id, processedCsoIds, candidates);
                    break;
                }
                case AttributeDataType.Guid:
                {
                    var held = await _syncRepo.GetAllExternalIdAttributeValuesOfTypeGuidAsync(_connectedSystem.Id, objectType.Id, partitionId);
                    await ResolveAndClassifyDeletionCandidatesAsync(HeldValuesNotImported(held, imported.Guids, EqualityComparer<Guid>.Default),
                        objectType.Id, partitionId, objectTypeExternalIdAttribute.Id, processedCsoIds, candidates);
                    break;
                }
                case AttributeDataType.LongNumber:
                {
                    var held = await _syncRepo.GetAllExternalIdAttributeValuesOfTypeLongAsync(_connectedSystem.Id, objectType.Id, partitionId);
                    await ResolveAndClassifyDeletionCandidatesAsync(HeldValuesNotImported(held, imported.Longs, EqualityComparer<long>.Default),
                        objectType.Id, partitionId, objectTypeExternalIdAttribute.Id, processedCsoIds, candidates);
                    break;
                }
                case AttributeDataType.Decimal:
                {
                    // Oracle's NUMBER is discovered as Decimal, so this is the ordinary sequence-backed
                    // primary key on that provider (#1283). Set comparison is safe without normalising
                    // the scale: equal decimals hash equally regardless of how many trailing zeros
                    // they carry, so 4200.00m and 4200m are the same member.
                    var held = await _syncRepo.GetAllExternalIdAttributeValuesOfTypeDecimalAsync(_connectedSystem.Id, objectType.Id, partitionId);
                    await ResolveAndClassifyDeletionCandidatesAsync(HeldValuesNotImported(held, imported.Decimals, EqualityComparer<decimal>.Default),
                        objectType.Id, partitionId, objectTypeExternalIdAttribute.Id, processedCsoIds, candidates);
                    break;
                }
                case AttributeDataType.NotSet:
                case AttributeDataType.DateTime:
                case AttributeDataType.Binary:
                case AttributeDataType.Reference:
                case AttributeDataType.Boolean:
                default:
                    // Name what could not be handled. A bare ArgumentOutOfRangeException here cost a
                    // day of Scenario 016 triage: deletion detection is the phase that decides whether
                    // an object still exists, so a failure must say which Object Type and which type
                    // of anchor it could not answer for (#1283).
                    throw new ArgumentOutOfRangeException(
                        nameof(objectTypeExternalIdAttribute),
                        objectTypeExternalIdAttribute.Type,
                        $"Deletion detection cannot handle an external ID attribute of type {objectTypeExternalIdAttribute.Type} " +
                        $"('{objectTypeExternalIdAttribute.Name}' on Object Type '{objectType.Name}').");
            }
        }

        return candidates;
    }

    /// <summary>
    /// The held External IDs the run did not read, each once, in the order held: what <c>Enumerable.Except</c> with
    /// <paramref name="comparer"/> gives, without copying the imported set. <paramref name="imported"/> compares as
    /// <paramref name="comparer"/> does.
    /// </summary>
    private static List<T> HeldValuesNotImported<T>(IEnumerable<T> held, IReadOnlySet<T> imported, IEqualityComparer<T> comparer)
    {
        var seen = new HashSet<T>(comparer);
        return held.Where(value => !imported.Contains(value) && seen.Add(value)).ToList();
    }

    /// <summary>
    /// Resolves each missing External ID to the Connected System Object it names, a batch at a time, as a summary, and
    /// sorts it into <paramref name="candidates"/> by its status, with no side effects. An External ID no object holds
    /// (already gone, or the External ID changed mid-run) is dropped, as is an object already processed elsewhere in this
    /// import run (e.g. matched by a secondary External ID): neither is a deletion candidate.
    /// </summary>
    /// <param name="missingExternalIds">The values of the External ID attribute deletion detection found missing.</param>
    /// <param name="objectTypeId">The Object Type whose External IDs were compared.</param>
    /// <param name="partitionId">The run's Partition, or null for a run of the whole Connected System. A missing value resolves
    /// only among the objects compared, so an object holding the same value elsewhere is never the one marked (#2948).</param>
    /// <param name="connectedSystemAttributeId">The attribute that represents the External ID in the current Connected System.</param>
    /// <param name="processedCsoIds">CSOs already updated elsewhere in this import run, which must not be treated as deletion
    /// candidates even if their External ID is not in the import.</param>
    /// <param name="candidates">Where each candidate is sorted.</param>
    /// <typeparam name="T">The type for the External ID attribute.</typeparam>
    private async Task ResolveAndClassifyDeletionCandidatesAsync<T>(List<T> missingExternalIds, int objectTypeId, int? partitionId,
        int connectedSystemAttributeId, HashSet<Guid> processedCsoIds, DeletionCandidates candidates) where T : notnull
    {
        foreach (var batch in missingExternalIds.Chunk(DeletionCandidateBatchSize))
        {
            var matches = await _syncRepo.GetConnectedSystemObjectExternalIdMatchesAsync(_connectedSystem.Id, objectTypeId, partitionId, connectedSystemAttributeId, batch);
            for (var i = 0; i < batch.Length; i++)
            {
                var match = matches[i];
                if (match == null)
                {
                    Log.Information("ResolveAndClassifyDeletionCandidatesAsync: CSO with external id '{ExternalId}' not found. No work to do.",
                        LogSanitiser.Sanitise(batch[i].ToString()));
                    continue;
                }

                // Skip CSOs that were already processed in this import run (e.g., matched by secondary external ID).
                // Their external ID may have been updated during import, so they appear as "not in import" by old ID.
                if (processedCsoIds.Contains(match.Id))
                {
                    Log.Debug("ResolveAndClassifyDeletionCandidatesAsync: CSO {CsoId} was already processed in this import run. Skipping obsolete.",
                        match.Id);
                    continue;
                }

                if (match.Status == ConnectedSystemObjectStatus.Obsolete)
                    candidates.AlreadyObsolete.Add(match);
                else
                    candidates.NewlyMarked.Add(match);
            }
        }
    }

    /// <summary>
    /// Run Profile Safeguards (#1618, Layer 2) orchestrator: resolves every deletion candidate
    /// (Phase A, no side effects), decides whether the count of objects that would be newly marked as
    /// deleted is within the Run Profile's <see cref="ConnectedSystemRunProfile.MaxDetectedDeletions"/>
    /// and <see cref="ConnectedSystemRunProfile.MaxDetectedDeletionsPercent"/> limits, and either
    /// refuses outright (Phase B leaves every candidate untouched, including the stale Pending Export
    /// cleanup for already-Obsolete ones) or applies exactly today's per-candidate behaviour.
    /// </summary>
    /// <returns>
    /// True when deletion detection checked every Object Type it covers and applied what it found; false when it was
    /// refused by the Run Profile's limits, or held an Object Type back because an External ID could not be read (#2066).
    /// A Delta Import that read every object keeps its watermark on false (#2720). A deselected Object Type an enabled
    /// Synchronisation Rule still manages does not count against it: no import reads that type, so no later read could
    /// find what this one did not.
    /// </returns>
    /// <summary>
    /// The accounts in this batch JIM disabled (#3356) that the import shows have been enabled since, each with null, the
    /// value that clears the record. Only a change from disabled to enabled counts: a value simply missing proves nothing,
    /// since a directory need not return its lock attribute, nor JIM be able to hold its value.
    /// </summary>
    private Dictionary<Guid, DateTime?> AccountsEnabledSinceJimDisabledThem(List<ConnectedSystemObject> batch)
    {
        var enabled = new Dictionary<Guid, DateTime?>();
        var disabledByJim = batch.Where(cso => cso.DisabledByJimAt != null && cso.Status != ConnectedSystemObjectStatus.Obsolete).ToList();
        if (disabledByJim.Count == 0 || _connector is not IConnectorDisableMethod connector ||
            connector.DescribeDisableMethod(_connectedSystem.SettingValues, _connectedSystem.PersistedConnectorData) is not { Attribute: { } attributeName } method)
            return enabled;

        foreach (var cso in disabledByJim)
        {
            var attributeId = _connectedSystem.ObjectTypes?.FirstOrDefault(type => type.Id == cso.TypeId)?.Attributes
                .FirstOrDefault(attribute => attribute.Name.Equals(attributeName, StringComparison.OrdinalIgnoreCase))?.Id;
            bool MarksDisabled(ConnectedSystemObjectAttributeValue value) => value.AttributeId == attributeId && connector.MarksAccountDisabled(method, value);

            if (attributeId == null || !cso.PendingAttributeValueRemovals.Any(MarksDisabled))
                continue;
            if (!cso.AttributeValues.Except(cso.PendingAttributeValueRemovals).Concat(cso.PendingAttributeValueAdditions).Any(MarksDisabled))
                enabled[cso.Id] = null;
        }

        return enabled;
    }

    private async Task<bool> ProcessConnectedSystemObjectDeletionsAsync(ImportedExternalIds externalIdsImported, List<ConnectedSystemObject> connectedSystemObjectsToBeCreated, List<ConnectedSystemObject> connectedSystemObjectsToBeUpdated, int? partitionId)
    {
        if (_connectedSystem.ObjectTypes == null)
            return false;

        // What the run holds for deletion detection (#2521): the External IDs it read, and the Object Type change
        // replacements it holds apart from its creates until deletion detection has decided them (#2049).
        ImportedExternalIdValuesHeld = externalIdsImported.ValueCount;
        ObjectTypeChangeReplacementsHeldApart = _objectTypeChangesCarriedOut.Count(change => !connectedSystemObjectsToBeCreated.Contains(change.Replacement));
        Log.Information("ProcessConnectedSystemObjectDeletionsAsync: comparing against {ImportedExternalIdCount} imported External ID value(s); {ReplacementCount} Object Type change replacement(s) held until deletion detection decides them.",
            ImportedExternalIdValuesHeld, ObjectTypeChangeReplacementsHeldApart);

        var typeChangeRetirements = PrepareObjectTypeChangeRetirements();

        var resolvedObjectTypes = await ResolveDeletionDetectionObjectTypesAsync();
        var objectTypesToCheck = HoldBackObjectTypesWithUnreadableExternalIds(resolvedObjectTypes);
        var everyObjectTypeChecked = objectTypesToCheck.Count == resolvedObjectTypes.Count;
        var candidates = await ResolveDeletionCandidatesAsync(externalIdsImported, ObjectsUpdatedThisRun(connectedSystemObjectsToBeUpdated), partitionId, objectTypesToCheck);

        // The limits guard against objects the import did not find, which may mean the import itself is wrong. An
        // object retired by an Object Type change the Run Profile allows is not one of those: the import returned it,
        // under its new type, and its replacement exists only on condition it is retired (#2049).
        var newlyMarkedCount = candidates.NewlyMarked.Count(candidate => !typeChangeRetirements.Contains(candidate.Id));

        var maxCount = _connectedSystemRunProfile.MaxDetectedDeletions;
        var maxPercent = _connectedSystemRunProfile.MaxDetectedDeletionsPercent;

        // The base the percentage limit is measured against: the Connected System Objects in the run's scope that are
        // not already Obsolete, counted before this run saves anything (as the run started, #2521). An Obsolete object
        // awaiting the synchronisation that removes it is no longer in the Connected System, so counting it would let a
        // larger share through.
        var existingCsoCount = maxCount.HasValue || maxPercent.HasValue
            ? await GetDeletionLimitBaseAsync(partitionId)
            : 0;

        var countLimitExceeded = maxCount.HasValue && newlyMarkedCount > maxCount.Value;
        var percentLimitExceeded = maxPercent.HasValue && ShareThreshold.Exceeds(newlyMarkedCount, existingCsoCount, maxPercent.Value);

        // The candidates marked as deleted this run, so that one named twice is marked once.
        var markedThisRun = new HashSet<Guid>();

        if (countLimitExceeded || percentLimitExceeded)
        {
            // Refused: nothing is touched, not even the stale Pending Export cleanup for candidates
            // already Obsolete. The import that fed this detection may itself be wrong (a broken filter
            // or base DN), so nothing about the Connector Space's existing state may be changed on the
            // strength of it. A Delta Import that read every object may also have withheld deletes its
            // Connector reported (#2089); the counter carries both.
            _activity.DetectedDeletionsWithheld = _withheldDeletionCount + newlyMarkedCount;

            ActivityMessage.AddWarning(_activity,
                ActivityMessage.RefusedDeletionDetection(newlyMarkedCount, existingCsoCount, maxCount, maxPercent, _connectedSystemRunProfile.RunType));

            Log.Warning("ProcessConnectedSystemObjectDeletionsAsync: deletion detection refused. {NewlyMarkedCount} of {ExistingCsoCount} Connected System Objects in scope would have been newly marked as deleted, above the Run Profile's limit(s) (MaxDetectedDeletions={MaxCount}, MaxDetectedDeletionsPercent={MaxPercent}). None were marked; {AlreadyObsoleteCount} already-Obsolete candidate(s) also left untouched.",
                newlyMarkedCount, existingCsoCount, maxCount, maxPercent, candidates.AlreadyObsolete.Count);

            var retiredByTypeChange = candidates.AlreadyObsolete.Concat(candidates.NewlyMarked)
                .Where(candidate => typeChangeRetirements.Contains(candidate.Id))
                .ToList();
            await ApplyDeletionCandidatesAsync(retiredByTypeChange, connectedSystemObjectsToBeUpdated, markedThisRun);

            ReconcileCarriedOutObjectTypeChanges(retiredByTypeChange.Select(candidate => candidate.Id).ToHashSet(), connectedSystemObjectsToBeCreated, markedThisRun);
            return false;
        }

        _activity.DetectedDeletionsWithheld = _withheldDeletionCount;

        // Applied: exactly today's per-candidate behaviour. Already-Obsolete candidates only ever
        // needed the stale Pending Export cleanup (they were Obsolete before this run started); newly
        // marked candidates get the cleanup, an execution item and the status change.
        await ApplyDeletionCandidatesAsync(candidates.AlreadyObsolete, connectedSystemObjectsToBeUpdated, markedThisRun);
        await ApplyDeletionCandidatesAsync(candidates.NewlyMarked, connectedSystemObjectsToBeUpdated, markedThisRun);

        // The Activity's message reports these as no longer found (#2129), so it counts what the limits count: an object
        // retired by an Object Type change was found, under its new type, and is already counted once, as created.
        _detectedDeletionCount = newlyMarkedCount;

        if (candidates.NewlyMarked.Count > 0 || candidates.AlreadyObsolete.Count > 0)
        {
            Log.Information("ProcessConnectedSystemObjectDeletionsAsync: deletion detection applied. {NewlyMarkedCount} Connected System Object(s) newly marked as deleted, {AlreadyObsoleteCount} already-Obsolete candidate(s) re-checked for stale Pending Exports.",
                candidates.NewlyMarked.Count, candidates.AlreadyObsolete.Count);
        }

        ReconcileCarriedOutObjectTypeChanges(
            candidates.NewlyMarked.Concat(candidates.AlreadyObsolete).Select(candidate => candidate.Id).ToHashSet(),
            connectedSystemObjectsToBeCreated, markedThisRun);

        return everyObjectTypeChecked;
    }

    /// <summary>
    /// #2521: marks the Connected System import incomplete before the run's first write, once per run. Committed at once,
    /// so however the run stops after this (a failure, cancellation, the Worker's memory guard, or the process ending)
    /// the marker stands, and Full and Delta Synchronisation refuse to read the half-saved import. A run that stops before
    /// calling this wrote nothing, and leaves the Connected System as it was. Every path that writes what the run read
    /// calls this first; a run that saves in units calls it before its first unit.
    /// </summary>
    private async Task MarkImportIncompleteBeforeFirstWriteAsync()
    {
        if (_importIncompleteMarked)
            return;

        // Whole microseconds, as the database stores a time, so the time held back can be compared with this run's own.
        var now = _time.GetUtcNow().UtcDateTime;
        var startedWritingAt = now.AddTicks(-(now.Ticks % 10));
        var held = await _syncRepo.MarkImportIncompleteAsync(_connectedSystem.Id, startedWritingAt);

        // A marker set since the run loaded the Connected System (a parallel Schedule step's import of the same system,
        // or one that stopped in between) is not this run's to take down: treat it as one an earlier run left.
        if (_importIncompleteAtStart == null && held != startedWritingAt)
            _importIncompleteAtStart = held;

        _connectedSystem.ImportIncompleteSince = held;
        _importIncompleteMarked = true;
        Log.Debug("MarkImportIncompleteBeforeFirstWriteAsync: Connected System {ConnectedSystemId} marked import incomplete (since {Since:o}) before the run's first write.",
            _connectedSystem.Id, _connectedSystem.ImportIncompleteSince);
    }

    /// <summary>
    /// #2521: once the run has saved everything it read, takes the import-incomplete marker down where it may. The marker
    /// this run set is cleared: the run completed. One an earlier stopped run left is cleared only by a run that read every
    /// object of the whole Connected System, and so re-read whatever the stopped run left half-saved: a Full Import, or a
    /// Delta Import whose Connector read every object (#2720), with no Partition scope, that read something or found the
    /// Connected System empty. Detected deletions refused by the Run Profile's limits do not stop it: those objects are
    /// kept as they were, not half-saved. Any other run leaves the marker standing and says so on its Activity.
    /// </summary>
    private async Task SettleImportIncompleteMarkerAsync(int totalObjectsImported)
    {
        if (_importIncompleteAtStart == null && !_importIncompleteMarked)
            return;

        var readTheWholeConnectedSystem = ReadEveryObjectInScope
                                          && _connectedSystemRunProfile.Partition == null
                                          && (totalObjectsImported > 0 || _csIsEmpty);

        if (_importIncompleteAtStart == null || readTheWholeConnectedSystem)
        {
            await _syncRepo.ClearImportIncompleteAsync(_connectedSystem.Id);
            _connectedSystem.ImportIncompleteSince = null;
            if (_importIncompleteAtStart is { } stoppedRunBeganWriting)
            {
                Log.Information("SettleImportIncompleteMarkerAsync: This run read every object of Connected System {ConnectedSystemId} and saved it, so the import " +
                    "that stopped part-way (it began writing at {StoppedAt:o}) is whole again. Synchronisation of the Connected System may run.",
                    _connectedSystem.Id, stoppedRunBeganWriting);
            }

            return;
        }

        ActivityMessage.AddWarning(_activity, ActivityMessage.ImportStillIncomplete(_connectedSystem,
            readOnlyChanges: !ReadEveryObjectInScope, scopedToOnePartition: _connectedSystemRunProfile.Partition != null));
        Log.Warning("SettleImportIncompleteMarkerAsync: Connected System {ConnectedSystemId} stays marked import incomplete (since {Since:o}): this run " +
            "(Run Profile {RunProfileId}, {RunType}, Partition {PartitionId}, {ObjectsRead} objects read, read every object in scope: {ReadEveryObject}) did not read every object " +
            "of the whole Connected System. Synchronisation of it is refused until a Full Import of every selected Partition completes.",
            _connectedSystem.Id, _connectedSystem.ImportIncompleteSince, _connectedSystemRunProfile.Id, _connectedSystemRunProfile.RunType,
            _connectedSystemRunProfile.Partition?.Id, totalObjectsImported, ReadEveryObjectInScope);
    }

    /// <summary>
    /// Counts the deletion limits' percentage base as the run starts (#2521), when the Run Profile sets a limit: the
    /// Connected System Objects in the Run Profile's scope that are not already Obsolete. A Connected System that held
    /// nothing at the start holds nothing to count.
    /// </summary>
    private async Task CaptureDeletionLimitBaseAsync()
    {
        if (_connectedSystemRunProfile.MaxDetectedDeletions == null && _connectedSystemRunProfile.MaxDetectedDeletionsPercent == null)
            return;

        _deletionLimitBaseAtStart = _csIsEmpty
            ? 0
            : await _syncRepo.GetNonObsoleteConnectedSystemObjectCountAsync(_connectedSystem.Id, _connectedSystemRunProfile.Partition?.Id);
    }

    /// <summary>
    /// The deletion limits' percentage base: the one counted as the run started, or, for deletion detection asked outside
    /// a run, counted now.
    /// </summary>
    private async Task<int> GetDeletionLimitBaseAsync(int? partitionId) =>
        _deletionLimitBaseAtStart is { } countedAtStart && partitionId == _connectedSystemRunProfile.Partition?.Id
            ? countedAtStart
            : await _syncRepo.GetNonObsoleteConnectedSystemObjectCountAsync(_connectedSystem.Id, partitionId);

    /// <summary>
    /// Records the attribute values the run holds on the objects it is to create or update, when measuring
    /// (<see cref="PeakHeldAttributeValues"/>).
    /// </summary>
    private void SampleHeldAttributeValues(IReadOnlyCollection<ConnectedSystemObject> connectedSystemObjectsToBeCreated,
        IReadOnlyCollection<ConnectedSystemObject> connectedSystemObjectsToBeUpdated)
    {
        if (!MeasureHeldAttributeValues)
            return;

        // An Object Type change's replacement is held apart from the creates until deletion detection decides it (#2521).
        IEnumerable<ConnectedSystemObject> heldApart = _objectTypeChangesReconciled ? [] : _objectTypeChangesCarriedOut.Select(change => change.Replacement);
        var held = connectedSystemObjectsToBeCreated.Concat(connectedSystemObjectsToBeUpdated).Concat(heldApart)
            .Sum(cso => (long)cso.AttributeValues.Count + cso.PendingAttributeValueAdditions.Count);
        PeakHeldAttributeValues = Math.Max(PeakHeldAttributeValues, held);
    }

    /// <summary>
    /// The ids of the objects this run updated: those in the update list, or, for a Full Import, which saves and releases
    /// each unit's (#2521), every one it queued for update over the run.
    /// </summary>
    private IReadOnlySet<Guid> ObjectsUpdatedThisRun(IEnumerable<ConnectedSystemObject> connectedSystemObjectsToBeUpdated) =>
        StagesUnits ? _csoIdsQueuedForUpdate : connectedSystemObjectsToBeUpdated.Select(cso => cso.Id).ToHashSet();

    /// <summary>
    /// #2049: the held objects deletion detection retires for the Object Type changes this run carried out. An object
    /// returned more than once is rejected before it can carry out a change (#2063), so every change here has its
    /// replacement still to be created.
    /// </summary>
    private HashSet<Guid> PrepareObjectTypeChangeRetirements() =>
        _objectTypeChangesCarriedOut.SelectMany(change => change.Held.CsoIds).ToHashSet();

    /// <summary>
    /// #2049: keeps each carried-out Object Type change whose held objects were all retired, adding its replacement to the
    /// run's creates, and withdraws the replacement of any other, so one directory object never ends up as two Connected
    /// System Objects. A held object outside deletion detection's reach (another partition, or a deselected Object Type
    /// an enabled Synchronisation Rule still manages) is the case this exists for. Until now each replacement was held
    /// apart from the creates (#2521).
    /// </summary>
    /// <param name="markedThisRun">#2521: the held objects deletion detection newly marked as deleted this run, which the
    /// single save phase held in memory beside the replacements when it resolved references.</param>
    private void ReconcileCarriedOutObjectTypeChanges(HashSet<Guid> retiredCsoIds, ICollection<ConnectedSystemObject> connectedSystemObjectsToBeCreated,
        IReadOnlySet<Guid>? markedThisRun = null)
    {
        _objectTypeChangesReconciled = true;

        var standing = new List<ConnectedSystemObject>();
        foreach (var change in _objectTypeChangesCarriedOut)
        {
            if (change.Held.CsoIds.All(retiredCsoIds.Contains))
            {
                connectedSystemObjectsToBeCreated.Add(change.Replacement);
                standing.Add(change.Replacement);
                (_csoIdsRetiredByStandingObjectTypeChanges ??= []).UnionWith(change.Held.CsoIds);
                _objectTypeChangesAllowedCount++;

                var newlyRetiredTypeNames = change.Held.Matches
                    .Where(match => markedThisRun?.Contains(match.Entry.CsoId) == true)
                    .Select(match => match.ObjectType.Name)
                    .ToList();
                if (newlyRetiredTypeNames.Count > 0)
                    _standingReplacementsBesideRetiredObjects[change.Replacement] = newlyRetiredTypeNames;
            }
            else
                WithdrawObjectTypeChange(change);
        }

        // #2521: a Full Import's earlier units saved their references to these by identifier; the sweep resolves them to
        // the replacements, as the whole run's in-memory resolution did, ahead of the database.
        if (StagesUnits && standing.Count > 0)
        {
            foreach (var replacement in standing)
                TimeOrderedIds.AssignMissing(replacement);
            _standingReplacementLookups = BuildExternalIdLookups(standing, []);
        }
    }

    /// <summary>
    /// #2049: takes back an Object Type change deletion detection could not complete: the replacement is not created,
    /// the item reports why, and the held object stays as it is.
    /// </summary>
    private void WithdrawObjectTypeChange(CarriedOutObjectTypeChange change)
    {
        _csoIdsHeldUnderAnotherObjectType.UnionWith(change.Held.CsoIds);
        _objectTypeChangesRefusedCount++;

        var heldTypeName = change.Held.Primary.ObjectType.Name;
        var arrivingTypeName = change.ArrivingObjectType.Name;
        var item = change.ExecutionItem;
        item.ConnectedSystemObject = null;
        item.ConnectedSystemObjectId = null;
        item.ObjectChangeType = ObjectChangeType.NotSet;
        item.SyncOutcomes.Clear();
        item.ObjectTypeSnapshot = arrivingTypeName;
        item.ErrorType = ActivityRunProfileExecutionItemErrorType.ObjectTypeChanged;
        item.ErrorMessageDetail = ActivityMessage.ImportObjectTypeChangeWithdrawn(heldTypeName, arrivingTypeName);

        Log.Warning("ProcessConnectedSystemObjectDeletionsAsync: Object Type change for External ID '{ExternalId}' withdrawn: held CSO {CsoId} of type '{HeldObjectType}' was not retired by deletion detection, so the replacement of type '{ObjectType}' is not created.",
            LogSanitiser.Sanitise(item.ExternalIdSnapshot), change.Held.Primary.Entry.CsoId,
            LogSanitiser.Sanitise(heldTypeName), LogSanitiser.Sanitise(arrivingTypeName));
    }

    /// <summary>
    /// Takes out of deletion detection every Object Type with an object whose External ID the Connector could not read
    /// this run (#2066), and says so on the Activity. JIM cannot tell which object that was, so every object of the type
    /// it holds is a candidate for having been it; marking any of them deleted could remove one the source still holds.
    /// Deletion detection resumes for the type on the next run that reads every object and every External ID: a Full
    /// Import, or a Delta Import that reads everything, which this run's kept watermark makes the next one (#2720).
    /// </summary>
    private List<ConnectedSystemObjectType> HoldBackObjectTypesWithUnreadableExternalIds(List<ConnectedSystemObjectType> objectTypes)
    {
        if (_unreadableExternalIdCounts.Count == 0 && _missingExternalIdCounts.Count == 0)
            return objectTypes;

        var unreadable = HeldBack(objectTypes, _unreadableExternalIdCounts);
        var missing = HeldBack(objectTypes, _missingExternalIdCounts);
        if (unreadable.Count == 0 && missing.Count == 0)
            return objectTypes;

        if (unreadable.Count > 0)
            AddActivityWarning(ActivityMessage.UnreadableExternalIds(unreadable, _connectedSystemRunProfile.RunType)!);
        if (missing.Count > 0)
            AddActivityWarning(ActivityMessage.MissingExternalIds(missing, _connectedSystemRunProfile.RunType)!);

        Log.Warning("ProcessConnectedSystemObjectDeletionsAsync: deletion detection held back for Object Type(s) with objects JIM cannot identify. Unreadable External IDs: {Unreadable}. No External ID: {Missing}",
            string.Join(", ", unreadable.Select(item => $"{item.ObjectTypeName} ({item.Count})")),
            string.Join(", ", missing.Select(item => $"{item.ObjectTypeName} ({item.Count})")));

        return objectTypes.Where(ot => !_unreadableExternalIdCounts.ContainsKey(ot.Id) && !_missingExternalIdCounts.ContainsKey(ot.Id)).ToList();

        static List<(string ObjectTypeName, int Count)> HeldBack(List<ConnectedSystemObjectType> types, Dictionary<int, int> counts) =>
            types.Where(ot => counts.ContainsKey(ot.Id)).Select(ot => (ot.Name, counts[ot.Id])).ToList();
    }

    private void AddActivityWarning(JimMessage warning) => ActivityMessage.AddWarning(_activity, warning);

    /// <summary>
    /// Keeps the warning a page's result carries for the Activity (#1468). Its error type is its key, so a Connector that
    /// returns the same warning on every page (a Delta Import that fell back to a full read) shows it once, and a
    /// different warning on a later page is kept beside it rather than dropped.
    /// </summary>
    private void CollectConnectorWarning(ConnectedSystemImportResult result)
    {
        if (string.IsNullOrWhiteSpace(result.WarningMessage))
            return;

        Log.Warning("PerformImportAsync: Connector reported warning: {WarningMessage}", LogSanitiser.Sanitise(result.WarningMessage));
        _connectorWarnings.Add(result.WarningMessage, result.WarningMessageDetail, result.WarningErrorType?.ToString());
    }

    /// <summary>
    /// Which Object Types deletion detection walks (#1474): every selected one, and every deselected one that can
    /// hold objects, unless an enabled Synchronisation Rule is still bound to it.
    /// </summary>
    /// <remarks>
    /// Deselecting an Object Type takes it out of management, as deselecting a Partition or a Container does. The
    /// Connector stops returning its objects, so every one already imported is missing from this Full Import, and
    /// obsoleting them is what disconnects them and recalls their contributions on the next synchronisation. A
    /// deselected type used to be skipped here outright, which left its objects joined and contributing values that
    /// were never refreshed again.
    ///
    /// A deselected type with no External ID was never configured, so it cannot hold objects and is passed over
    /// rather than queried. Every other deselected type costs one query per Full Import, including the hundreds of
    /// classes a directory's schema discovery lists and gives an External ID to; for a type that never held objects
    /// that query is a probe of the (Connected System, Object Type) index that returns nothing.
    ///
    /// A deselected type an enabled Synchronisation Rule is still bound to is held back, and the Activity says so.
    /// Saving that configuration is refused, but a database can still hold one from before the refusal existed or
    /// from a change made outside the save paths, and obsoleting objects an outbound rule still targets would
    /// disconnect them only for the rule to act on them again. Leaving them in place is the fail-safe; the warning
    /// names the rules to disable.
    /// </remarks>
    private async Task<List<ConnectedSystemObjectType>> ResolveDeletionDetectionObjectTypesAsync()
    {
        var objectTypes = _connectedSystem.ObjectTypes!.Where(ot => ot.Selected).ToList();

        var deselectedObjectTypes = _connectedSystem.ObjectTypes!
            .Where(ot => !ot.Selected && ot.Attributes.Any(a => a.IsExternalId))
            .ToList();
        if (deselectedObjectTypes.Count == 0)
            return objectTypes;

        var enabledSyncRules = await _syncRepo.GetSyncRulesAsync(_connectedSystem.Id, includeDisabled: false);
        var heldBack = new List<(string ObjectTypeName, IReadOnlyList<string> SyncRuleNames)>();

        foreach (var objectType in deselectedObjectTypes)
        {
            var boundSyncRuleNames = enabledSyncRules
                .Where(rule => rule.ConnectedSystemObjectTypeId == objectType.Id)
                .Select(rule => rule.Name)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (boundSyncRuleNames.Count == 0)
            {
                objectTypes.Add(objectType);
                continue;
            }

            heldBack.Add((objectType.Name, boundSyncRuleNames));
            Log.Warning("ResolveDeletionDetectionObjectTypesAsync: Object Type {ObjectType} is deselected but {SyncRuleCount} enabled Synchronisation Rule(s) are still bound to it ({SyncRules}); its Connected System Objects are left out of deletion detection.",
                objectType.Name, boundSyncRuleNames.Count, string.Join(", ", boundSyncRuleNames));
        }

        if (heldBack.Count > 0)
        {
            if (ActivityMessage.DeselectedObjectTypesHeldBack(heldBack) is { } warning)
                ActivityMessage.AddWarning(_activity, warning);
        }

        return objectTypes;
    }

    /// <summary>
    /// Flushes accumulated import RPEIs to the database via raw SQL bulk insert,
    /// then clears the list for the next phase.
    /// </summary>
    /// <param name="rpeisToFlush">Optional explicit list of RPEIs to flush. If null, flushes
    /// and clears <see cref="_activityRunProfileExecutionItems"/>.</param>
    /// <param name="countInActivityTotals">False to write the items without counting them in the Activity's totals, for items
    /// a later flush counts (see <paramref name="alsoCountInActivityTotals"/>).</param>
    /// <param name="alsoCountInActivityTotals">The totals of items already written without being counted, counted now together
    /// with these: the Activity's totals are worked out per flush (whether any item carries an outcome decides how items are
    /// counted), so items always counted together are counted together still (#2908). Held as totals, so the items
    /// themselves were released when written (#2521).</param>
    /// <returns>Whether the items were written by the bulk writer, which counts them into the Activity's totals here; false
    /// where the repository records them on the Activity instead (the in-memory one), which totals them at the end.</returns>
    private async Task<bool> FlushImportRpeisAsync(List<ActivityRunProfileExecutionItem>? rpeisToFlush = null, bool countInActivityTotals = true,
        ExecutionItemTotals? alsoCountInActivityTotals = null)
    {
        var rpeis = rpeisToFlush ?? _activityRunProfileExecutionItems;

        if (rpeis.Count == 0)
        {
            if (countInActivityTotals && alsoCountInActivityTotals is { IsEmpty: false })
                alsoCountInActivityTotals.AddTo(_activity);
            return false;
        }

        PrepareImportRpeisForWrite(rpeis);

        var usedRawSql = await _syncRepo.BulkInsertRpeisAsync(rpeis);

        // Sync change object FKs: an update batch's change records are built before their items are given ids, so they
        // name their items only now that real Ids exist, before the change objects are persisted.
        foreach (var rpei in rpeis)
        {
            if (rpei.ConnectedSystemObjectChange != null)
                rpei.ConnectedSystemObjectChange.ActivityRunProfileExecutionItemId = rpei.Id;
        }

        // Persist CSO change records separately; raw SQL bulk insert only covers
        // RPEI scalar columns, not the ConnectedSystemObjectChange navigation graph.
        // This must happen for both production and test paths.
        // An import writes one batch at a time, so a large batch's change records may spread across the parallel
        // connections (#2909).
        await _syncRepo.PersistRpeiCsoChangesAsync(rpeis, allowParallelWrite: true);

        ReleaseWrittenImportRpeis(rpeis, usedRawSql, countInActivityTotals, alsoCountInActivityTotals);
        return usedRawSql;
    }

    /// <summary>
    /// Readies import RPEIs to be written: each is given its Activity and an id, snapshots its object's display fields,
    /// and has its outcome summary built. Writes nothing.
    /// </summary>
    private void PrepareImportRpeisForWrite(List<ActivityRunProfileExecutionItem> rpeis)
    {
        foreach (var rpei in rpeis)
        {
            rpei.ActivityId = _activity.Id;
            if (rpei.Id == Guid.Empty)
                rpei.Id = TimeOrderedIds.New();

            // Snapshot CSO display fields (ExternalId, DisplayName, ObjectType) for historical preservation.
            // Defence-in-depth: ensures snapshots are populated even if individual code paths missed them.
            if (rpei.ConnectedSystemObject != null)
                rpei.SnapshotCsoDisplayFields(rpei.ConnectedSystemObject);
        }

        // Build outcome summaries before persisting
        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
        {
            foreach (var rpei in rpeis)
                SyncOutcomeBuilder.BuildOutcomeSummary(rpei);
        }
    }

    /// <summary>
    /// Releases import RPEIs once they and their change records are written: lets their change graphs and objects be
    /// collected, accumulates the Activity's summary stats from them, and clears the list.
    /// </summary>
    /// <param name="usedRawSql">Whether the RPEIs were written outside the change tracker (production), rather than left
    /// tracked by the in-memory test repository.</param>
    /// <param name="countInActivityTotals">False to release the items without counting them in the Activity's totals, for
    /// items a later flush counts; see <see cref="FlushImportRpeisAsync"/> (#2908).</param>
    /// <param name="alsoCountInActivityTotals">The totals of items already written without being counted, counted now
    /// together with these; see <see cref="FlushImportRpeisAsync"/>.</param>
    private void ReleaseWrittenImportRpeis(List<ActivityRunProfileExecutionItem> rpeis, bool usedRawSql, bool countInActivityTotals = true,
        ExecutionItemTotals? alsoCountInActivityTotals = null)
    {
        // Release the change object graphs to allow GC. At 100K CSOs with ~20 attributes each,
        // the ConnectedSystemObjectChange + ChangeAttribute + ChangeAttributeValue objects
        // consume ~3-7GB of memory if held until activity completion.
        foreach (var rpei in rpeis)
            rpei.ConnectedSystemObjectChange = null;

        if (usedRawSql)
        {
            // Production: accumulate summary stats from this batch before releasing RPEIs.
            // Stats are computed incrementally per-flush, eliminating the need to keep all RPEIs
            // in memory for a final calculation (which caused OOM at 100K+ objects).
            // Counted as one list with the items already written whose totals were held back, so the totals are those of
            // counting every item together (#2908, #2521).
            if (countInActivityTotals)
            {
                var totals = ExecutionItemTotals.Of(rpeis);
                if (alsoCountInActivityTotals != null)
                    totals.Add(alsoCountInActivityTotals);
                totals.AddTo(_activity);
            }

            // Null out CSO navigation on RPEIs so the CSO objects become GC-eligible.
            // The ConnectedSystemObjectId FK is already set, so the navigation is not needed.
            // At 100K CSOs × ~3KB each, this releases ~300MB incrementally per batch.
            foreach (var rpei in rpeis)
                rpei.ConnectedSystemObject = null;

            // Detach from change tracker so no subsequent SaveChangesAsync re-inserts or
            // overwrites them with stale in-memory state.
            _syncRepo.DetachRpeisFromChangeTracker(rpeis);
        }
        else
        {
            // Test environments (EF fallback): add RPEIs to the Activity's navigation collection
            // so test assertions can inspect them. EF in-memory may auto-populate inverse
            // navigation properties from AddRange in some cases (when change tracking detects
            // the ActivityId FK), so check before adding to avoid duplicates.
            // Stats are computed at activity completion by CalculateActivitySummaryStats
            // in CompleteActivityBasedOnExecutionResultsAsync (assignment, not accumulation).
            foreach (var rpei in rpeis)
            {
                if (!_activity.RunProfileExecutionItems.Contains(rpei))
                    _activity.RunProfileExecutionItems.Add(rpei);
            }
        }

        rpeis.Clear();
    }

    /// <summary>
    /// Run Profile Safeguards (#1618, Layer 2) Phase B: applies deletion detection to already-resolved candidates, in
    /// order, a batch at a time (#2521). Every candidate has any stale Pending Export cleared, by id, one statement a
    /// batch; a candidate not already Obsolete is then loaded whole, marked as deleted and queued for update, which records
    /// its deletion. Called only once the whole run's worth of candidates has been confirmed within the Run Profile's
    /// limits (or, when refused, for the retirements an allowed Object Type change needs), and never re-resolves a
    /// candidate.
    /// </summary>
    /// <remarks>
    /// A candidate named twice (two missing values resolving to one object) is marked once: the second time it is already
    /// Obsolete, as it was when each candidate was held whole and the second application found the first one's status.
    /// </remarks>
    private async Task ApplyDeletionCandidatesAsync(IReadOnlyList<ConnectedSystemObjectExternalIdMatch> candidates,
        List<ConnectedSystemObject> connectedSystemObjectsToBeUpdated, HashSet<Guid> markedThisRun)
    {
        foreach (var batch in candidates.Chunk(DeletionCandidateBatchSize))
        {
            // Clean up any stale Pending Exports for these CSOs. When a CSO's object is deleted from the target system,
            // any Exported-status Delete PEs (awaiting confirmation) or other stale PEs are no longer relevant. Without this
            // cleanup, stale PEs accumulate and can cause duplicate PE errors when subsequent operations create new PEs
            // for other CSOs.
            //
            // This runs for already-Obsolete candidates too, and must: export evaluation does not exclude Obsolete
            // objects, so a synchronisation on another Connected System can stage an export against one at any point
            // between imports, and that export would be sent to a target object that no longer exists. Reporting nothing
            // must not become doing nothing.
            //
            // A Delete JIM sent is confirmed by the object being gone, and the deletion item raised below records which
            // export it confirms (#3087), as a Delta Import does for an object the Connector reports deleted.
            var clearedExports = await _syncRepo.DeletePendingExportsOfDeletedObjectsAsync(batch.Select(candidate => candidate.Id).Distinct().ToList());
            if (clearedExports.Count > 0)
                Log.Information("ApplyDeletionCandidatesAsync: Cleaned up {Count} stale Pending Export(s) for {CandidateCount} obsolete CSO(s)",
                    clearedExports.Count, batch.Length);

            // An object stays Obsolete until a synchronisation run on its own Connected System deletes it, so every
            // import in between finds it missing all over again. Only the first of those is a deletion: the rest need
            // nothing of the object but the cleanup above, so they are never loaded.
            var idsToMark = batch
                .Where(candidate => candidate.Status != ConnectedSystemObjectStatus.Obsolete && !markedThisRun.Contains(candidate.Id))
                .Select(candidate => candidate.Id)
                .Distinct()
                .ToList();
            if (idsToMark.Count == 0)
                continue;

            var loaded = await _syncRepo.GetConnectedSystemObjectsForDeletionDetectionAsync(_connectedSystem.Id, idsToMark);
            DeletionCandidatesLoadedWhole += loaded.Count;
            if (loaded.Count != idsToMark.Count)
                Log.Warning("ApplyDeletionCandidatesAsync: {Missing} of {Count} Connected System Object(s) resolved as deletion candidates were no longer found when loaded; they are not marked as deleted.",
                    idsToMark.Count - loaded.Count, idsToMark.Count);

            // In the candidates' order, as each was applied when they were held whole.
            var loadedById = loaded.ToDictionary(cso => cso.Id);
            var deletionItems = new Dictionary<Guid, (ActivityRunProfileExecutionItem Item, ConnectedSystemObject Cso)>();
            foreach (var cso in idsToMark.Where(loadedById.ContainsKey).Select(id => loadedById[id]))
            {
                deletionItems[cso.Id] = (MarkDeletionDetected(cso, connectedSystemObjectsToBeUpdated), cso);
                markedThisRun.Add(cso.Id);
            }

            // Before the batch is saved below, so each confirmation is written with its deletion item.
            var confirmedDeletes = RecordDeletesConfirmedByObjectDeletion(clearedExports, deletionItems);
            if (confirmedDeletes > 0)
                Log.Information("ApplyDeletionCandidatesAsync: The deletions confirmed {ConfirmedDeletes} exported Delete(s)", confirmedDeletes);

            // A Full Import saves the objects it marks a batch at a time, as it saved what it read (#2521), rather than
            // holding every one it marks to the end.
            if (StagesUnits && connectedSystemObjectsToBeUpdated.Count >= ImportBatchSize)
                await StageUnitAsync([], connectedSystemObjectsToBeUpdated);
        }
    }

    /// <summary>
    /// Records that deletion detection found an object missing for the first time: an execution item reporting the
    /// deletion, the object marked Obsolete, and the object queued for update, which saves its status and records its
    /// change. The synchronisation that follows deletes it.
    /// </summary>
    /// <returns>The execution item recording the deletion.</returns>
    private ActivityRunProfileExecutionItem MarkDeletionDetected(ConnectedSystemObject cso, ICollection<ConnectedSystemObject> connectedSystemObjectsToBeUpdated)
    {
        // we need to create a Run Profile execution item for the object deletion. it will get persisted in the activity tree.
        var activityRunProfileExecutionItem = new ActivityRunProfileExecutionItem();
        _activityRunProfileExecutionItems.Add(activityRunProfileExecutionItem);
        activityRunProfileExecutionItem.Activity = _activity;  // Set Activity for initiator tracking in CSO change history
        activityRunProfileExecutionItem.ObjectChangeType = ObjectChangeType.Deleted;
        activityRunProfileExecutionItem.ConnectedSystemObject = cso;
        activityRunProfileExecutionItem.ConnectedSystemObjectId = cso.Id;
        // Snapshot CSO display fields so they're preserved even after CSO is deleted
        activityRunProfileExecutionItem.SnapshotCsoDisplayFields(cso);

        // Record a DeletionDetected outcome so the outcome tree shows what happened during import.
        // The actual deletion and CsoDeleted outcome happen during the subsequent sync run.
        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            SyncOutcomeBuilder.AddRootOutcome(activityRunProfileExecutionItem,
                ActivityRunProfileExecutionItemSyncOutcomeType.DeletionDetected);

        // mark it obsolete internally, so that it's deleted when a synchronisation Run Profile is performed.
        // Note: The RPEI uses DeletionDetected (user-facing), but the CSO status uses Obsolete (internal state)
        cso.Status = ConnectedSystemObjectStatus.Obsolete;
        cso.LastUpdated = DateTime.UtcNow;

        // add it to the list of objects to be updated. this will persist and create a change object in the activity tree.
        _csoIdsQueuedForUpdate.Add(cso.Id);
        connectedSystemObjectsToBeUpdated.Add(cso);
        return activityRunProfileExecutionItem;
    }

    /// <summary>
    /// Maximum number of unseen candidates' Pending Export ids to load in a single
    /// <see cref="ISyncRepository.GetExportedCreatePendingExportsForPendingProvisioningCsosAsync"/> full-graph
    /// call, mirroring <see cref="CsoHydrationChunkSize"/>'s rationale: keeps individual queries (and their
    /// parameter counts) bounded even when an unusually large fraction of a type's candidates turn out unseen.
    /// </summary>
    private const int UnseenExportedCreateRetryChunkSize = 1000;

    /// <summary>
    /// Finds every exported Create Pending Export this complete read (<see cref="ReadEveryObjectInScope"/>: a Full
    /// Import, or a Delta Import that read every object, #2720) did not confirm, and marks it for
    /// retry. Deliberately separate from <see cref="ProcessConnectedSystemObjectDeletionsAsync"/>:
    /// deletion detection excludes Pending Provisioning CSOs outright
    /// (<c>ConnectedSystemRepository.BuildDeletionDetectionQuery</c>), because an absent one must never
    /// be marked Obsolete; so a Create that was exported and simply never reported back by any
    /// subsequent import is invisible to it, and nothing else ever revisits such an object: reconciliation
    /// (<see cref="SyncEngine.Reconciliation.ReconcileCsoAgainstPendingExport"/>) only runs for a CSO an
    /// import actually returned. Without this step the Pending Export sits Status Exported forever and
    /// the CSO never leaves Pending Provisioning (see <see cref="ISyncEngine.IsExportedCreateUnseenByCompleteRead"/>'s
    /// own doc comment for the full mechanics of why).
    /// <para>
    /// Two-phase to stay cheap on the ordinary case, where every candidate was confirmed by the very next
    /// Full Import (measured 25 seconds loading the full graph for 100,000 such candidates): first, an
    /// early exit skips every query outright when no candidate could possibly qualify (a complete read
    /// checked with <c>wasSeen: false</c>, the most permissive input
    /// <see cref="ISyncEngine.IsExportedCreateUnseenByCompleteRead"/> can be given, since its complete-read and
    /// totalObjectsImported checks do not depend on <c>wasSeen</c> and the <c>!wasSeen</c> term can only
    /// relax further by being true). Second, for each selected Object Type, a lean Summary-tier
    /// projection (<see cref="ISyncRepository.GetExportedCreatePendingExportRetryCandidateSummariesAsync"/>)
    /// decides "was this candidate seen?" for every candidate without materialising a single entity; only
    /// the (usually far smaller, often empty) genuinely unseen subset is then loaded as the full graph and
    /// mutated.
    /// </para>
    /// <para>
    /// An eventually consistent Connected System can leave an object it has just created out of a list for a while, so
    /// where its Connector declares a settling window (#3210) an unseen Create last sent inside it is held and not marked
    /// for retry: nothing is written for its Pending Export, and an execution item states it as information
    /// (<see cref="RecordExportedCreatesHeldForSettling"/>). The check reads only the unseen candidates already loaded as
    /// full graphs, and nothing at all when the Connector declares no window.
    /// </para>
    /// </summary>
    /// <param name="externalIdsImported">Every External Id this run actually saw, across all pages, by Object Type.</param>
    /// <param name="updatedCsoIds">The ids of the CSOs already processed elsewhere in this import run: a CSO named here was
    /// seen this run even if its current External Id is not (yet) reflected in <paramref name="externalIdsImported"/>.</param>
    /// <param name="partitionId">The run's partition, if partitioned.</param>
    /// <param name="totalObjectsImported">How many objects this run read in total, across every object type - the same
    /// "no objects imported means do nothing" guard the caller already applies before deletion detection.</param>
    private async Task RetryUnconfirmedExportedCreatesAsync(
        ImportedExternalIds externalIdsImported,
        IReadOnlySet<Guid> updatedCsoIds,
        int? partitionId,
        int totalObjectsImported)
    {
        if (_connectedSystem.ObjectTypes == null)
            return;

        // No candidate could possibly qualify unless this run read every object in its scope, and at least
        // one: see the class remarks above for why `wasSeen: false` is a safe stand-in for every
        // candidate's own (as yet unknown) wasSeen value at this point.
        if (!_syncEngine.IsExportedCreateUnseenByCompleteRead(ReadEveryObjectInScope, totalObjectsImported, wasSeen: false))
            return;

        _completeReadJudgedExportedCreates = true;
        var processedCsoIds = new HashSet<Guid>(updatedCsoIds);
        processedCsoIds.UnionWith(_csoIdsHeldUnderAnotherObjectType);
        var retried = new List<PendingExport>();
        // Allocated only when a Create is held, which needs a Connector that declares a settling window (#3210).
        List<PendingExport>? heldForSettling = null;

        foreach (var selectedObjectType in _connectedSystem.ObjectTypes.Where(ot => ot.Selected))
        {
            var candidateSummaries = await _syncRepo.GetExportedCreatePendingExportRetryCandidateSummariesAsync(
                _connectedSystem.Id, selectedObjectType.Id, partitionId);

            if (candidateSummaries.Count == 0)
                continue;

            var importedExternalIdsForType = externalIdsImported.ForObjectType(selectedObjectType.Id,
                selectedObjectType.Attributes.FirstOrDefault(a => a.IsExternalId)?.CaseExact ?? false);

            // The runType/totalObjectsImported guard above already holds for every candidate; the only
            // thing left to decide per candidate is whether it was seen this run.
            var unseenPendingExportIds = candidateSummaries
                .Where(summary => !processedCsoIds.Contains(summary.ConnectedSystemObjectId) &&
                    !importedExternalIdsForType.Contains(summary.ExternalIdStringValue, summary.ExternalIdIntValue,
                        summary.ExternalIdLongValue, summary.ExternalIdDecimalValue, summary.ExternalIdGuidValue))
                .Select(summary => summary.PendingExportId)
                .Distinct()
                .ToList();

            if (unseenPendingExportIds.Count == 0)
                continue;

            foreach (var chunk in unseenPendingExportIds.Chunk(UnseenExportedCreateRetryChunkSize))
            {
                var candidates = await _syncRepo.GetExportedCreatePendingExportsForPendingProvisioningCsosAsync(
                    _connectedSystem.Id, selectedObjectType.Id, partitionId, chunk);

                foreach (var pendingExport in candidates)
                {
                    var cso = pendingExport.ConnectedSystemObject;
                    if (cso == null)
                        continue;

                    // Sent too recently for an eventually consistent Connected System to be expected to list the
                    // object (#3210): left exactly as it is, and the next complete read judges it again.
                    if (SyncEngine.IsExportedCreateInsideExportSettlingWindow(pendingExport, _exportSettlingCutoff))
                    {
                        (heldForSettling ??= []).Add(pendingExport);
                        continue;
                    }

                    MarkExportedCreateForRetry(pendingExport);
                    pendingExport.RecordNotConfirmedImport(_importStartedAt);
                    retried.Add(pendingExport);
                }
            }
        }

        if (heldForSettling != null)
            RecordExportedCreatesHeldForSettling(heldForSettling);

        if (retried.Count == 0)
            return;

        await _syncRepo.UpdateUntrackedPendingExportsAsync(retried);

        foreach (var pendingExport in retried)
        {
            var cso = pendingExport.ConnectedSystemObject!;
            var executionItem = new ActivityRunProfileExecutionItem
            {
                Activity = _activity,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                ObjectChangeType = ObjectChangeType.Updated,
                ErrorType = ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed,
                ErrorMessageDetail = WithNotConfirmedRun(ActivityMessage.Create(nameof(ActivityMessages.ExportedCreateNotConfirmed)), pendingExport)
            };
            executionItem.SnapshotCsoDisplayFields(cso);

            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                SyncOutcomeBuilder.AddRootOutcome(executionItem, ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed);

            _activityRunProfileExecutionItems.Add(executionItem);
        }

        Log.Information("RetryUnconfirmedExportedCreatesAsync: {Count} exported Create(s) not seen by this complete read; marked for retry.",
            retried.Count);
    }

    /// <summary>
    /// Applies the retry transition to one exported Create a Full Import did not see at all: the same
    /// transition reconciliation applies to a change that fails to confirm, applied here to every change
    /// still awaiting confirmation, since none of them were confirmed - nothing was seen at all. Each is
    /// sent again at the next export run, however many times it has been sent before (#2119). The Pending Export's
    /// ChangeType stays Create (unlike <see cref="SyncEngine.TransitionCreateToUpdateOnceObjectConfirmed"/>:
    /// there is nothing here to prove the object exists), so the retry correctly goes out as a Create.
    /// </summary>
    private static void MarkExportedCreateForRetry(PendingExport pendingExport)
    {
        foreach (var attrChange in pendingExport.AttributeValueChanges.Where(ac =>
                     ac.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation ||
                     ac.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed))
        {
            attrChange.Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;
        }

        SyncEngine.UpdatePendingExportStatus(pendingExport);
    }

    /// <summary>
    /// Adds the External IDs on CSOs returned in an import result to a collection to help with resolving references later.
    /// </summary>
    /// <param name="importResult">The entire, or a page's worth of import results from a Connected System to retrieve External IDs from.</param>
    /// <param name="externalIdsImported">The collection used to store all External IDs, over all pages of import results.</param>
    private void AddExternalIdsToCollection(ConnectedSystemImportResult importResult, ImportedExternalIds externalIdsImported)
    {
        if (_connectedSystem.ObjectTypes == null)
            return;

        // add the external ids from the results to our external id collection
        foreach (var importedObject in importResult.ImportObjects)
        {
            // Skip delete objects — they have no ObjectType or external ID attributes.
            // Deletion detection uses the *absence* of an external ID from this collection
            // rather than its presence.
            if (importedObject.ChangeType == ObjectChangeType.Deleted || string.IsNullOrEmpty(importedObject.ObjectType))
                continue;

            // Find the object type for the imported object in our schema. An object naming a type that is
            // not in the schema, or arriving without its external ID attribute, cannot be matched to a CSO
            // and so cannot protect one from deletion; skip it here and let ProcessImportObjectsAsync
            // report it against its own Run Profile Execution Item. These were Single() calls, which threw
            // and took the entire import down before a single object could be reported.
            var connectedSystemObjectType = _connectedSystem.ObjectTypes.SingleOrDefault(q => q.Name.Equals(importedObject.ObjectType, StringComparison.OrdinalIgnoreCase));
            if (connectedSystemObjectType == null)
            {
                Log.Debug("AddExternalIdsToCollection: Imported object names object type '{ObjectType}', which is not in the schema. Excluding it from deletion detection",
                    LogSanitiser.Sanitise(importedObject.ObjectType));
                continue;
            }

            // what is the external id attribute for this object type in our schema?
            var externalIdAttributeName = connectedSystemObjectType.Attributes.Single(q => q.IsExternalId).Name;
            var externalIdAttribute = importedObject.Attributes.SingleOrDefault(q => q.Name.Equals(externalIdAttributeName, StringComparison.OrdinalIgnoreCase));
            if (externalIdAttribute == null)
            {
                Log.Debug("AddExternalIdsToCollection: Imported object of type '{ObjectType}' has no '{ExternalIdAttribute}' attribute. Excluding it from deletion detection",
                    LogSanitiser.Sanitise(importedObject.ObjectType), LogSanitiser.Sanitise(externalIdAttributeName));

                // The source holds an External ID the Connector could not read (#2066), so the object exists but cannot
                // be told apart from the others. Deletion detection holds its Object Type back rather than find the
                // object JIM holds for it missing.
                if (UnreadableAttributeNames(importedObject).Contains(externalIdAttributeName))
                    _unreadableExternalIdCounts[connectedSystemObjectType.Id] = _unreadableExternalIdCounts.GetValueOrDefault(connectedSystemObjectType.Id) + 1;
                // #3013: the source holds the object with no External ID at all. The per-object loop rejects it; deletion
                // detection holds its Object Type back for the same reason as above.
                else
                    _missingExternalIdCounts[connectedSystemObjectType.Id] = _missingExternalIdCounts.GetValueOrDefault(connectedSystemObjectType.Id) + 1;

                continue;
            }

            if (!HasExternalIdValue(externalIdAttribute))
            {
                _missingExternalIdCounts[connectedSystemObjectType.Id] = _missingExternalIdCounts.GetValueOrDefault(connectedSystemObjectType.Id) + 1;
                continue;
            }

            // Objects the Connector flagged with an error stay in this collection when they do have a
            // usable external ID: they exist in the Connected System, and deleting their CSO because one
            // attribute failed to parse would be data loss.
            externalIdsImported.Add(connectedSystemObjectType.Id, externalIdAttribute);
        }
    }

    /// <summary>
    /// #874: records what the Connector returned for an object the import rejected before a Connected System Object
    /// existed for it, so its item shows the evidence beside the error. An item with a Connected System Object has its
    /// change record for that, and gets nothing here. Recorded centrally, from the one place every rejected object passes
    /// through, so a rejection added later is covered without anyone remembering to. Past
    /// <see cref="ImportedObjectSnapshot.MaxSnapshotsPerRun"/> in a run, the item records only that the limit was reached.
    /// </summary>
    /// <returns>True when a snapshot of the object was recorded.</returns>
    /// <remarks>
    /// The object is as the import left it: null attributes and unreadable values (#2066) have been removed by then. The
    /// unreadable values are on the item's own record of them, so nothing is lost from the administrator's view.
    /// </remarks>
    private bool RecordRejectedObjectSnapshot(ConnectedSystemImportObject importObject, ActivityRunProfileExecutionItem item)
    {
        if (item.ConnectedSystemObjectId.HasValue || item.ConnectedSystemObject != null)
            return false;

        if (_importedObjectSnapshotCount >= ImportedObjectSnapshot.MaxSnapshotsPerRun)
        {
            if (_importedObjectSnapshotsOverRunLimitCount++ == 0)
                Log.Information("RecordRejectedObjectSnapshot: {RunLimit} rejected objects recorded in this run. Later rejected objects record only that the limit was reached.",
                    ImportedObjectSnapshot.MaxSnapshotsPerRun);
            item.ImportedObjectSnapshotJson = ImportedObjectSnapshot.CreateRunLimitReached().ToJson();
            return false;
        }

        item.ImportedObjectSnapshotJson = ImportedObjectSnapshot.Record(importObject, AttributesNamedInError(importObject, item.ErrorType)).ToJson();
        _importedObjectSnapshotCount++;
        return true;
    }

    /// <summary>
    /// The attributes an import error is about, which a snapshot keeps in preference to the rest when it has to drop
    /// some for size: the repeated attributes of a duplicate attribute error, the attributes the schema does not hold
    /// for an unexpected attribute error, and the External ID for an error about it.
    /// </summary>
    private List<string> AttributesNamedInError(ConnectedSystemImportObject importObject, ActivityRunProfileExecutionItemErrorType? errorType)
    {
        var objectType = _connectedSystem.ObjectTypes?.SingleOrDefault(ot => ot.Name.Equals(importObject.ObjectType, StringComparison.OrdinalIgnoreCase));
        return errorType switch
        {
            ActivityRunProfileExecutionItemErrorType.DuplicateImportedAttributes => importObject.Attributes
                .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).SelectMany(g => g.Select(a => a.Name)).ToList(),
            ActivityRunProfileExecutionItemErrorType.UnexpectedAttribute when objectType != null => importObject.Attributes
                .Where(a => !objectType.Attributes.Any(sa => sa.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase))).Select(a => a.Name).ToList(),
            ActivityRunProfileExecutionItemErrorType.MissingExternalIdAttributeValue or ActivityRunProfileExecutionItemErrorType.DuplicateObject
                when objectType != null => objectType.Attributes.Where(a => a.IsExternalId).Select(a => a.Name).ToList(),
            _ => []
        };
    }

    /// <summary>
    /// Translates a Connector's classification of an import problem into JIM's Run Profile Execution Item
    /// vocabulary, so administrators filter Connector-reported problems the same way as JIM's own.
    /// </summary>
    private static ActivityRunProfileExecutionItemErrorType MapConnectorImportError(ConnectedSystemImportObjectError connectorError)
    {
        return connectorError switch
        {
            ConnectedSystemImportObjectError.CouldNotDetermineObjectType => ActivityRunProfileExecutionItemErrorType.CouldNotMatchObjectType,
            ConnectedSystemImportObjectError.ExternalIdAttributes => ActivityRunProfileExecutionItemErrorType.MissingExternalIdAttributeValue,
            ConnectedSystemImportObjectError.ConfigurationError => ActivityRunProfileExecutionItemErrorType.ConnectorConfigurationError,
            ConnectedSystemImportObjectError.AttributeValueError => ActivityRunProfileExecutionItemErrorType.ImportAttributeValueError,

            // A Connector built against a newer JIM could report a classification this build does not know.
            // Surface it as an error rather than dropping it; the Connector's message still explains it.
            _ => ActivityRunProfileExecutionItemErrorType.UnhandledError
        };
    }

    /// <summary>
    /// #2817: asks the database about the multi-valued references of this page's matched objects before they are loaded,
    /// so each is loaded with only the values its comparison could still decide either way. Asks about an object only
    /// where the page compares exactly one imported object with it, as an update; answers that cannot stand in for the
    /// values they leave out (<see cref="HeldReferenceValueAnswer.IsCompleteIgnoringCase"/>) are dropped, and those
    /// attributes are loaded whole.
    /// </summary>
    /// <returns>The answers to load by, by object and attribute.</returns>
    private async Task<Dictionary<Guid, Dictionary<int, HeldReferenceValueAnswer>>> AskAboutHeldReferenceValuesAsync(CsoHydrationPageResult hydration,
        Dictionary<ConnectedSystemImportObject, ConnectedSystemObjectType> matchedObjectTypes, HashSet<Guid> csoIdsToHydrate)
    {
        var answersByCsoId = new Dictionary<Guid, Dictionary<int, HeldReferenceValueAnswer>>();

        var questions = ComparedOnceAsAnUpdate(hydration, matchedObjectTypes, csoIdsToHydrate)
            .SelectMany(m => HeldReferenceValueQuestionsFor(m.ImportObject, m.CsoId, m.ObjectType))
            .ToList();
        if (questions.Count == 0)
            return answersByCsoId;

        using var span = Diagnostics.Sync.StartSpan("AskAboutHeldReferenceValues")
            .SetTag("questionCount", questions.Count)
            .SetTag("importedValueCount", questions.Sum(q => q.Values.Count));

        // #2836: an attribute held exactly as imported would be answered with nothing undecided, so it is answered so
        // without asking: a confirming Delta Import, after an export whose optimistic apply already wrote the change, finds
        // every group current, and asking would compare every member only to learn that nothing changed.
        HashSet<(Guid ConnectedSystemObjectId, int AttributeId)> heldAsImported;
        using (Diagnostics.Sync.StartSpan("FindAttributesHeldAsImported"))
            heldAsImported = await _syncRepo.GetReferenceAttributesHeldAsImportedAsync(questions);
        var toAsk = questions.Where(q => !heldAsImported.Contains((q.ConnectedSystemObjectId, q.AttributeId))).ToList();

        var answers = toAsk.Count == 0 ? [] : await _syncRepo.GetHeldReferenceValueAnswersAsync(toAsk);
        answers.AddRange(questions.Where(q => heldAsImported.Contains((q.ConnectedSystemObjectId, q.AttributeId)))
            .Select(q => new HeldReferenceValueAnswer(q)));
        span.SetTag("heldAsImportedCount", questions.Count - toAsk.Count);

        // The folding question is asked only when an answer depends on it: where every imported value was matched exactly,
        // nothing is matched ignoring case.
        if (answers.Any(a => a.UnmatchedIncomingValues.Count > 0))
            _databaseFoldsCaseLikeIdentifierKey ??= await _syncRepo.DoesDatabaseFoldCaseLikeIdentifierKeyAsync();
        var databaseFolds = _databaseFoldsCaseLikeIdentifierKey ?? false;

        var loadedWhole = 0;
        foreach (var answer in answers)
        {
            if (!answer.IsCompleteIgnoringCase(databaseFolds))
            {
                loadedWhole++;
                continue;
            }

            if (!answersByCsoId.TryGetValue(answer.Question.ConnectedSystemObjectId, out var byAttributeId))
            {
                byAttributeId = new Dictionary<int, HeldReferenceValueAnswer>();
                answersByCsoId[answer.Question.ConnectedSystemObjectId] = byAttributeId;
            }

            byAttributeId[answer.Question.AttributeId] = answer;
        }

        span.SetTag("undecidedHeldValueCount", answers.Sum(a => a.UnmatchedValueIds.Count));
        span.SetTag("relatedHeldValueCount", answers.Sum(a => a.RelatedValues.Count));
        span.SetTag("undecidedImportedValueCount", answers.Sum(a => a.UnmatchedIncomingValues.Count));
        span.SetTag("loadedWholeCount", loadedWhole);
        span.SetSuccess();

        if (loadedWhole > 0)
            Log.Debug("AskAboutHeldReferenceValuesAsync: {LoadedWhole} of {Answers} multi-valued reference attribute(s) loaded whole: an imported value " +
                "matched no held value exactly, and the database cannot be relied on to find what it matches ignoring case", loadedWhole, answers.Count);

        return answersByCsoId;
    }

    /// <summary>
    /// #2817: the page's matched objects that one imported object, and only one, is compared with as an update: neither a
    /// delete, nor matched under another Object Type, nor flagged by the Connector beyond an unreadable value (#2066). An
    /// object two import objects on the page are matched to is compared twice (or rejected as a repeat), each time with
    /// other values, so nothing about one comparison stands for it.
    /// </summary>
    private static IEnumerable<(ConnectedSystemImportObject ImportObject, Guid CsoId, ConnectedSystemObjectType ObjectType)> ComparedOnceAsAnUpdate(
        CsoHydrationPageResult hydration, IReadOnlyDictionary<ConnectedSystemImportObject, ConnectedSystemObjectType> matchedObjectTypes,
        IReadOnlySet<Guid> hydratedCsoIds) =>
        hydration.MatchedImportState
            .GroupBy(m => m.Value.CsoId)
            .Where(g => g.Count() == 1)
            .Select(g => g.Single())
            .Where(m => hydratedCsoIds.Contains(m.Value.CsoId)
                        && m.Key.ChangeType != ObjectChangeType.Deleted
                        && m.Key.ErrorType is null or ConnectedSystemImportObjectError.NotSet or ConnectedSystemImportObjectError.AttributeValueError
                        && !hydration.CrossTypeMatches.ContainsKey(m.Key)
                        && matchedObjectTypes.ContainsKey(m.Key))
            .Select(m => (m.Key, m.Value.CsoId, matchedObjectTypes[m.Key]));

    /// <summary>
    /// #2986: of the page's objects compared once as an update, the reference attributes their kept DNs settle (see
    /// <see cref="FindReferenceAttributesSettledByHeldDns"/>), by object, each with the imported object it was found settled
    /// against. Objects with none are left out.
    /// </summary>
    private static Dictionary<Guid, SettledReferenceAttributes> FindSettledReferenceAttributes(CsoHydrationPageResult hydration)
    {
        var settledByCsoId = new Dictionary<Guid, SettledReferenceAttributes>();
        foreach (var (importObject, csoId, objectType) in ComparedOnceAsAnUpdate(hydration, hydration.MatchedObjectTypes, hydration.HydratedCsos.Keys.ToHashSet()))
        {
            var settled = FindReferenceAttributesSettledByHeldDns(importObject, hydration.HydratedCsos[csoId], objectType);
            if (settled.Count > 0)
                settledByCsoId[csoId] = new SettledReferenceAttributes(importObject, hydration.HydratedCsos[csoId], settled);
        }

        return settledByCsoId;
    }

    /// <summary>
    /// #2986: the reference attributes left out of an object's External ID lookup because its kept DNs settle them, and
    /// what they were found settled for: one imported object, compared with one loaded instance.
    /// </summary>
    private sealed record SettledReferenceAttributes(ConnectedSystemImportObject ImportObject, ConnectedSystemObject Instance, IReadOnlySet<int> AttributeIds);

    /// <summary>
    /// #2817: what a Delta Import asks the database about an object it is about to compare with <paramref name="importObject"/>:
    /// one question per multi-valued reference attribute of <paramref name="objectType"/> the imported object carries values
    /// for, with the values exactly as the comparison will read them (distinct ignoring case, first kept, as
    /// <c>DeduplicateImportObjectAttributes</c> leaves them). Nothing about an attribute the Connector could not read a value
    /// of (#2066), which the comparison leaves as it is; nothing about an imported object carrying an attribute twice, which
    /// is rejected; and nothing about values PostgreSQL cannot hold as text (a NUL character, or half a surrogate pair),
    /// which the comparison sees loaded whole as before.
    /// </summary>
    internal static List<HeldReferenceValueQuestion> HeldReferenceValueQuestionsFor(ConnectedSystemImportObject importObject, Guid csoId,
        ConnectedSystemObjectType objectType)
    {
        var questions = new List<HeldReferenceValueQuestion>();
        if (importObject.Attributes.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            return questions;

        var unreadable = UnreadableAttributeNames(importObject);
        foreach (var attribute in objectType.Attributes.Where(a =>
                     a.Type == AttributeDataType.Reference && a.AttributePlurality == AttributePlurality.MultiValued && !unreadable.Contains(a.Name)))
        {
            var imported = importObject.Attributes.SingleOrDefault(a => a.Name.Equals(attribute.Name, StringComparison.OrdinalIgnoreCase));
            if (imported is not { HasReferenceValues: true })
                continue;

            var values = imported.ReferenceValues.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (values.Any(value => !CanBeHeldAsDatabaseText(value)))
                continue;

            questions.Add(new HeldReferenceValueQuestion(csoId, attribute.Id, values));
        }

        return questions;
    }

    /// <summary>Whether PostgreSQL can take the value as text: no NUL character, and no half of a surrogate pair.</summary>
    private static bool CanBeHeldAsDatabaseText(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (character == '\0')
                return false;
            if (char.IsHighSurrogate(character) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                i++;
            else if (char.IsSurrogate(character))
                return false;
        }

        return true;
    }

    /// <summary>
    /// #2817: loads the objects a page compares, each with every value except, of an attribute <paramref name="answersByCsoId"/>
    /// answers for it, those its answer settles; the answers go with the objects
    /// (<see cref="ConnectedSystemObject.PartiallyLoadedAttributes"/>), and the comparison uses each such attribute only
    /// with its answer. Fails rather than hand on an object whose loaded values are not exactly those its answer left
    /// undecided, since the comparison would then read a value it did not load as one the object does not hold.
    /// </summary>
    internal static async Task<List<ConnectedSystemObject>> LoadConnectedSystemObjectsForComparisonAsync(ISyncRepository syncRepo, int connectedSystemId,
        IReadOnlyCollection<Guid> csoIds, IReadOnlyDictionary<Guid, Dictionary<int, HeldReferenceValueAnswer>> answersByCsoId)
    {
        var loaded = new List<ConnectedSystemObject>(csoIds.Count);

        // Objects loaded alike in one call: those loaded whole, and those leaving out the same attributes.
        var loadGroups = csoIds.GroupBy(id => answersByCsoId.TryGetValue(id, out var byAttributeId)
            ? string.Join(",", byAttributeId.Keys.Order())
            : string.Empty);
        foreach (var loadGroup in loadGroups)
        {
            foreach (var chunk in loadGroup.Chunk(CsoHydrationChunkSize))
            {
                if (loadGroup.Key.Length == 0)
                {
                    loaded.AddRange(await syncRepo.GetConnectedSystemObjectsByIdsAsync(connectedSystemId, chunk));
                    continue;
                }

                var excludedAttributeIds = answersByCsoId[chunk[0]].Keys.ToList();
                var includedValueIds = chunk.SelectMany(id => answersByCsoId[id].Values.SelectMany(a => a.UnmatchedValueIds)).ToList();
                var csos = await syncRepo.GetConnectedSystemObjectsByIdsAsync(connectedSystemId, chunk, excludedAttributeIds, includedValueIds);
                foreach (var cso in csos)
                {
                    var answers = answersByCsoId[cso.Id];
                    foreach (var (attributeId, answer) in answers)
                    {
                        var loadedValueIds = cso.AttributeValues
                            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == attributeId)
                            .Select(av => av.Id)
                            .ToHashSet();
                        if (!loadedValueIds.SetEquals(answer.UnmatchedValueIds))
                            throw new InvalidOperationException(
                                $"Connected System Object {cso.Id} was loaded with {loadedValueIds.Count} value(s) of attribute {attributeId}, where the database's " +
                                $"answer left {answer.UnmatchedValueIds.Count} undecided. Its values changed between the two reads; the import stops rather than " +
                                "compare values it did not load.");
                    }

                    cso.PartiallyLoadedAttributes = answers.ToDictionary(pair => pair.Key,
                        pair => (PartiallyLoadedAttribute)new ImportPartiallyLoadedAttribute(pair.Key, AttributeNameOf(cso, pair.Key), pair.Value));
                }

                loaded.AddRange(csos);
            }
        }

        return loaded;
    }

    /// <summary>
    /// #2817: the External IDs of the objects each of <paramref name="csos"/> holds references to, for its comparison:
    /// read from the database for every attribute loaded whole, and taken from the answer for an attribute loaded in part,
    /// whose members' External IDs are the ones reading would cost. Every object has an entry.
    /// </summary>
    /// <remarks>
    /// #2521: the database is asked only about objects holding a resolved reference among the values they were loaded with,
    /// which for an attribute loaded whole is every value the object holds. The question reads nothing else (a resolved
    /// reference's own row), so any other object's answer is known to be empty without asking. An import reading pages of
    /// 100 users who hold no references asked once per page for nothing: 5,000 round trips at 500,000 users.
    /// </remarks>
    internal static async Task<Dictionary<Guid, Dictionary<Guid, string>>> GetReferenceExternalIdsForComparisonAsync(ISyncRepository syncRepo,
        IReadOnlyCollection<ConnectedSystemObject> csos, IReadOnlyDictionary<Guid, IReadOnlySet<int>>? settledAttributeIdsByCsoId = null)
    {
        var result = new Dictionary<Guid, Dictionary<Guid, string>>(csos.Count);
        if (csos.Count == 0)
            return result;

        // Left out of the question: an attribute loaded in part (answered from what it was loaded by), and an attribute whose
        // comparison its kept DNs settle (#2986).
        List<int> LeftOut(ConnectedSystemObject cso) =>
            (cso.PartiallyLoadedAttributes?.Keys ?? [])
            .Concat(settledAttributeIdsByCsoId?.GetValueOrDefault(cso.Id) ?? (IEnumerable<int>)[])
            .Distinct()
            .Order()
            .ToList();

        var leftOutByCso = csos.ToDictionary(cso => cso, LeftOut, (IEqualityComparer<ConnectedSystemObject>)ReferenceEqualityComparer.Instance);

        foreach (var cso in csos.Where(cso => !HoldsResolvedReferenceToLookUp(cso, leftOutByCso[cso])))
            result[cso.Id] = new Dictionary<Guid, string>();

        foreach (var lookupGroup in csos.Where(cso => HoldsResolvedReferenceToLookUp(cso, leftOutByCso[cso]))
                     .GroupBy(cso => string.Join(",", leftOutByCso[cso])))
        {
            var ids = lookupGroup.Select(cso => cso.Id).ToList();
            var excluded = leftOutByCso[lookupGroup.First()];
            foreach (var (csoId, externalIds) in await syncRepo.GetReferenceExternalIdsForCsosAsync(ids, excluded.Count > 0 ? excluded : null))
                result[csoId] = externalIds;
        }

        foreach (var cso in csos.Where(c => c.PartiallyLoadedAttributes is { Count: > 0 }))
        {
            if (!result.TryGetValue(cso.Id, out var externalIds))
            {
                externalIds = new Dictionary<Guid, string>();
                result[cso.Id] = externalIds;
            }

            foreach (var (referencedId, externalId) in ImportAnswersOf(cso)!.Values.SelectMany(a => a.ReferencedExternalIds))
                externalIds.TryAdd(referencedId, externalId);
        }

        return result;
    }

    /// <summary>
    /// #2986: the reference attributes of <paramref name="cso"/> whose comparison with <paramref name="importObject"/> no
    /// referenced object's External ID can change, so the lookup can leave them out. The comparison
    /// (<see cref="UpdateConnectedSystemObjectFromImportObject"/>) keeps a held value whose kept DN
    /// (<see cref="ConnectedSystemObjectAttributeValue.UnresolvedReferenceValue"/>) matches an imported value exactly, and
    /// adds an imported value only when no kept DN matches it exactly; External IDs are consulted only past those two
    /// checks. So where every held value of an attribute kept a DN among the imported values, and every imported value is
    /// among the kept DNs, the External IDs decide nothing. A confirming Full Import finds every group so.
    /// </summary>
    /// <remarks>
    /// Named only where the attribute was loaded whole and holds a resolved reference (otherwise the lookup reads nothing
    /// for it), and never: where the imported object carries the attribute twice (it is rejected), where the Connector
    /// could not read one of its values (#2066; the comparison passes it over), or where an imported value repeats
    /// ignoring case (the comparison de-duplicates first, and the value it drops could then leave a held DN unmatched).
    /// </remarks>
    internal static HashSet<int> FindReferenceAttributesSettledByHeldDns(ConnectedSystemImportObject importObject, ConnectedSystemObject cso,
        ConnectedSystemObjectType objectType)
    {
        var settled = new HashSet<int>();
        var unreadable = UnreadableAttributeNames(importObject);
        foreach (var attribute in objectType.Attributes.Where(a =>
                     a.Type == AttributeDataType.Reference && !unreadable.Contains(a.Name) && cso.IsAttributeWhollyLoaded(a.Id)))
        {
            var imported = importObject.Attributes.Where(a => a.Name.Equals(attribute.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (imported.Count != 1 || !imported[0].HasReferenceValues)
                continue;

            var importedValues = imported[0].ReferenceValues;
            var importedOrdinal = new HashSet<string>(importedValues, StringComparer.Ordinal);
            if (new HashSet<string>(importedValues, StringComparer.OrdinalIgnoreCase).Count != importedValues.Count)
                continue;

            var held = cso.AttributeValues.Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == attribute.Id).ToList();
            if (!held.Any(av => av.ReferenceValueId.HasValue)
                || held.Any(av => av.UnresolvedReferenceValue == null || !importedOrdinal.Contains(av.UnresolvedReferenceValue)))
                continue;

            var keptDns = held.Select(av => av.UnresolvedReferenceValue!).ToHashSet(StringComparer.Ordinal);
            if (importedOrdinal.All(keptDns.Contains))
                settled.Add(attribute.Id);
        }

        return settled;
    }

    /// <summary>
    /// #2521: whether the database could know the External ID of anything <paramref name="cso"/> references, for
    /// <see cref="GetReferenceExternalIdsForComparisonAsync"/>: whether it holds a resolved reference in an attribute that
    /// was loaded whole and is not left out of the question. An attribute loaded in part is left out, and answered from what
    /// it was loaded by; so is one whose kept DNs settle its comparison (#2986).
    /// </summary>
    private static bool HoldsResolvedReferenceToLookUp(ConnectedSystemObject cso, IReadOnlyCollection<int> leftOutAttributeIds) =>
        cso.AttributeValues.Any(value => (value.ReferenceValueId.HasValue || value.ReferenceValue != null)
            && (value.AttributeId != 0 ? value.AttributeId : value.Attribute?.Id ?? 0) is var attributeId
            && cso.IsAttributeWhollyLoaded(attributeId)
            && !leftOutAttributeIds.Contains(attributeId));

    /// <summary>
    /// #2817: the answers a Delta Import loaded an object's attributes in part by, by attribute id; null for an object loaded
    /// whole. Throws for an attribute loaded in part any other way (#2816's export load): only an answer can stand in for the
    /// values the comparison did not load.
    /// </summary>
    internal static IReadOnlyDictionary<int, HeldReferenceValueAnswer>? ImportAnswersOf(ConnectedSystemObject cso)
    {
        if (cso.PartiallyLoadedAttributes is not { Count: > 0 } partiallyLoaded)
            return null;

        var notAnswered = partiallyLoaded.Values.FirstOrDefault(attribute => attribute is not ImportPartiallyLoadedAttribute);
        if (notAnswered != null)
            throw new InvalidOperationException(
                $"Connected System Object {cso.Id}'s '{notAnswered.AttributeName}' values were loaded in part {notAnswered.Describe()}, not by a " +
                "Delta Import's answer. The import stops rather than compare values it did not load.");

        return partiallyLoaded.ToDictionary(pair => pair.Key, pair => ((ImportPartiallyLoadedAttribute)pair.Value).Answer);
    }

    /// <summary>
    /// #2817: the name of an attribute an object holds, from its Object Type, for <see cref="ImportPartiallyLoadedAttribute"/>.
    /// Throws where the Object Type does not name it: an attribute loaded in part must be known by name, or a reader asking by
    /// name would read its loaded values as all it holds.
    /// </summary>
    private static string AttributeNameOf(ConnectedSystemObject cso, int attributeId) =>
        cso.Type?.Attributes?.FirstOrDefault(attribute => attribute.Id == attributeId)?.Name
        ?? throw new InvalidOperationException(
            $"Connected System Object {cso.Id} was loaded without most of the values of attribute {attributeId}, which its Object Type does not name. " +
            "The import stops rather than compare values it did not load.");

    /// <summary>
    /// #2817: a later page's copy of an object takes the earlier copy's place on the instance the earlier page changed
    /// (#2074), and is compared with what this page knows of it, never with what the earlier page's answer left loaded: of
    /// every attribute either loaded in part, the instance takes this page's values and this page's answer.
    /// </summary>
    private static void TakeThisPagesViewOfPartiallyLoadedAttributes(ConnectedSystemObject held, IReadOnlyDictionary<Guid, ConnectedSystemObject> hydratedCsoPage)
    {
        hydratedCsoPage.TryGetValue(held.Id, out var thisPage);
        if (held.PartiallyLoadedAttributes == null && thisPage?.PartiallyLoadedAttributes == null)
            return;

        if (thisPage == null)
            throw new InvalidOperationException(
                $"Connected System Object {held.Id} was loaded in part by an earlier page and this page did not load it. The import stops rather than " +
                "compare values it did not load.");

        var attributeIds = (held.PartiallyLoadedAttributes?.Keys ?? []).Concat(thisPage.PartiallyLoadedAttributes?.Keys ?? []).ToHashSet();
        held.AttributeValues.RemoveAll(av => attributeIds.Contains(av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id ?? 0));
        held.AttributeValues.AddRange(thisPage.AttributeValues.Where(av => attributeIds.Contains(av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id ?? 0)));

        held.PartiallyLoadedAttributes = thisPage.PartiallyLoadedAttributes;
    }

    /// <summary>
    /// Maximum number of CSO IDs to hydrate in a single <see cref="ISyncRepository.GetConnectedSystemObjectsByIdsAsync"/>
    /// call. Chunking keeps individual queries (and their parameter counts) bounded at very large page sizes.
    /// </summary>
    private const int CsoHydrationChunkSize = 1000;

    /// <summary>
    /// SPEC-1082 D8: page-scoped, transient carrier for the hydration pre-fetch's results. Released
    /// with the page (D13); never retained beyond <see cref="ProcessImportObjectsAsync"/>. Keyed by
    /// import object reference (default reference equality; <see cref="ConnectedSystemImportObject"/>
    /// does not override Equals/GetHashCode) since import objects have no stable identity of their own
    /// until matched to a CSO.
    /// </summary>
    private sealed class CsoHydrationPageResult
    {
        public Dictionary<Guid, ConnectedSystemObject> HydratedCsos { get; } = new();
        public Dictionary<ConnectedSystemImportObject, Guid> IncomingHashes { get; } = new();
        public Dictionary<ConnectedSystemImportObject, CsoImportStateLookupEntry> MatchedImportState { get; } = new();

        /// <summary>
        /// The Object Type each matched import object was matched under: what the questions a Delta Import asks (#2817) and
        /// the reference attributes settled by kept DNs (#2986) are worked out against.
        /// </summary>
        public Dictionary<ConnectedSystemImportObject, ConnectedSystemObjectType> MatchedObjectTypes { get; } = new();

        public HashSet<ConnectedSystemImportObject> SkipEligible { get; } = new();

        /// <summary>
        /// The page's batched secondary external ID resolution for import objects with no primary
        /// external ID match (see <see cref="HydrateCsoPageAsync"/>). A missing key means
        /// "uncovered": the value could not be resolved in the batch (no secondary external id
        /// attribute, a non-Text secondary id, or more than one CSO sharing the value) and
        /// <see cref="HydrateCsoAsync"/> must fall back to its single-object query. A present key
        /// with a null value is a confirmed "no match" (zero rows, or the sole match was not Pending
        /// Provisioning). A present key with a value is the matched Pending Provisioning CSO's id,
        /// already included in <see cref="HydratedCsos"/> above.
        /// </summary>
        public Dictionary<ConnectedSystemImportObject, Guid?> SecondaryMatches { get; } = new();

        /// <summary>
        /// #2049: import objects with no match under their own Object Type whose External ID JIM already holds
        /// under another one (see <see cref="FindHeldUnderAnotherObjectType"/>). Only recorded where the Connector
        /// vouches that an External ID names one object across every Object Type. For a delete, the held object
        /// is included in <see cref="HydratedCsos"/> above, since the delete is applied to it.
        /// </summary>
        public Dictionary<ConnectedSystemImportObject, HeldUnderAnotherObjectType> CrossTypeMatches { get; } = new();

        /// <summary>
        /// #2723: where the Connector placed each of the page's objects that could be created or updated (see
        /// <see cref="PlaceImportObjects"/>): a Partition, or null where it placed the object in none. A missing key means
        /// the object was not placed: a delete, an object the Connector could not read, or a run with no placement.
        /// </summary>
        public Dictionary<ConnectedSystemImportObject, ConnectedSystemPartition?> Placements { get; } = new();
    }

    /// <summary>
    /// #2049: the Connected System Objects JIM holds under other Object Types, matched by External ID to an import
    /// object arriving under another. Usually one; more only where an earlier type change has not been synchronised
    /// away yet, which is why every one of them is protected or retired, never just the first found.
    /// </summary>
    /// <param name="Matches">Each held object, with the Object Type JIM holds it under.</param>
    private sealed record HeldUnderAnotherObjectType(IReadOnlyList<HeldObject> Matches)
    {
        /// <summary>
        /// The held object that stands for the directory object: one still in use where there is one, since an
        /// obsolete object is already on its way out.
        /// </summary>
        public HeldObject Primary => Matches.FirstOrDefault(match => match.Entry.Status != ConnectedSystemObjectStatus.Obsolete) ?? Matches[0];

        public IEnumerable<Guid> CsoIds => Matches.Select(match => match.Entry.CsoId);
    }

    /// <param name="Entry">The held object's lookup entry.</param>
    /// <param name="ObjectType">The Object Type JIM holds it under.</param>
    private sealed record HeldObject(CsoImportStateLookupEntry Entry, ConnectedSystemObjectType ObjectType);

    /// <summary>
    /// #2049: an Object Type change a Full Import that allows them carried out: the replacement it created, the item
    /// reporting it, and the held objects deletion detection must retire for the change to be complete.
    /// </summary>
    private sealed record CarriedOutObjectTypeChange(
        ActivityRunProfileExecutionItem ExecutionItem,
        ConnectedSystemObject Replacement,
        ConnectedSystemObjectType ArrivingObjectType,
        HeldUnderAnotherObjectType Held);

    /// <summary>
    /// #2153: an Object Type's date and true or false attributes, by name, built on first use per run.
    /// </summary>
    private IReadOnlyDictionary<string, AttributeDataType>? GetDateAndBooleanAttributes(string? objectTypeName)
    {
        if (objectTypeName == null)
            return null;

        if (_dateAndBooleanAttributeCache.TryGetValue(objectTypeName, out var lookup))
            return lookup;

        var objectType = _connectedSystem.ObjectTypes?.FirstOrDefault(ot => ot.Name.Equals(objectTypeName, StringComparison.OrdinalIgnoreCase));
        lookup = objectType == null ? null : ImportValueNormaliser.BuildDateAndBooleanLookup(objectType);
        _dateAndBooleanAttributeCache[objectTypeName] = lookup;
        return lookup;
    }

    /// <summary>
    /// SPEC-1082 D5: returns the schema fingerprint for an object type, computing and caching it on
    /// first use per run. Deterministic for a given schema shape, so caching across the whole run
    /// (not just a page) is safe and avoids recomputing it per object.
    /// </summary>
    private Guid GetTypeFingerprint(ConnectedSystemObjectType objectType)
    {
        if (_typeFingerprintCache.TryGetValue(objectType.Id, out var fingerprint))
            return fingerprint;

        fingerprint = ImportContentHashCalculator.CalculateTypeFingerprint(objectType);
        _typeFingerprintCache[objectType.Id] = fingerprint;
        return fingerprint;
    }

    /// <summary>
    /// Pre-fetch phase (#988): resolves every import object in this page to a candidate CSO ID via the
    /// existing <see cref="LookupCsoByExternalId"/> dictionary lookup, then hydrates all distinct matched
    /// IDs with a small, bounded number of batch queries (chunked at <see cref="CsoHydrationChunkSize"/>)
    /// instead of one query per object. This eliminates the N+1 that remained after #440's lookup-only fix.
    /// <para>
    /// SPEC-1082 D8: for Full Import only, and never in Verification Mode, also computes each
    /// candidate's incoming content hash (D3) and evaluates the skip predicate BEFORE deciding to
    /// hydrate. Skip-eligible objects are excluded from the batch hydration query entirely - the
    /// hydration this method exists to batch is exactly the cost a skip avoids.
    /// </para>
    /// <para>
    /// #2723: first places every object of the page that could be created or updated (<see cref="PlaceImportObjects"/>),
    /// even on a first-ever import, since the skip predicate, the create and the update all record where it is.
    /// </para>
    /// </summary>
    /// <returns>The page's hydrated CSOs, placements and SPEC-1082 skip-predicate results, for use by the per-object processing loop.</returns>
    private async Task<CsoHydrationPageResult> HydrateCsoPageAsync(ConnectedSystemImportResult connectedSystemImportResult)
    {
        var result = new CsoHydrationPageResult();

        // #2723: placed first, before the skip predicate below needs it, and whether or not JIM holds anything yet: a
        // first-ever import records a Partition for every object it creates.
        PlaceImportObjects(connectedSystemImportResult, result.Placements);

        // Nothing to pre-fetch on a first-ever import (_csIsEmpty) - every object is new by
        // definition, and HydrateCsoAsync's own _csIsEmpty short-circuit means the secondary lookup
        // below is never consulted for this run either.
        if (_csIsEmpty || _connectedSystem.ObjectTypes == null)
            return result;

        var pageObjectCount = connectedSystemImportResult.ImportObjects.Count;
        using var span = Diagnostics.Sync.StartSpan("HydrateCsoPage").SetTag("pageObjectCount", pageObjectCount);

        // The skip predicate is only ever evaluated for a Full Import that is not running in
        // Verification Mode (D10: verification hydrates and diffs everything on purpose).
        var skipEligibleForRun = _connectedSystemRunProfile.RunType == ConnectedSystemRunType.FullImport
            && !_connectedSystemRunProfile.VerifyImportContentHashes;

        // Only import objects with a resolvable object type that carries an External Id attribute
        // are candidates for hydration; project the resolved type alongside so the loop below does
        // not repeat the lookup.
        var hydrationCandidates = connectedSystemImportResult.ImportObjects
            .Where(io => !string.IsNullOrEmpty(io.ObjectType))
            .Select(io => (ImportObject: io, ObjectType: _connectedSystem.ObjectTypes.SingleOrDefault(
                t => t.Name.Equals(io.ObjectType, StringComparison.OrdinalIgnoreCase))))
            .Where(pair => pair.ObjectType != null && pair.ObjectType.Attributes.Any(a => a.IsExternalId));

        var csoIdsToHydrate = new HashSet<Guid>();

        // The Object Type each matched import object was matched under, for the questions a Delta Import asks (#2817) and the
        // reference attributes settled by kept DNs (#2986).
        var matchedObjectTypes = result.MatchedObjectTypes;

        // Secondary external ID candidates for this page's import objects with NO primary match,
        // batched per object type so HydrateCsoAsync's Pending Provisioning confirmation (one query
        // per unmatched object before this fix) costs one query per type per page instead. Keyed by
        // (object type id, the type's current secondary external id attribute id) so the batch
        // query can filter on that attribute id as a known constant (index use; see
        // ConnectedSystemRepository.GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync), then
        // by the secondary value, since more than one import object can legitimately carry the same
        // value (duplicate detection elsewhere is what raises an error for that; this pre-fetch pass
        // tolerates it rather than assuming uniqueness).
        var secondaryLookupCandidates = new Dictionary<(int ObjectTypeId, int SecondaryAttributeId), Dictionary<string, List<ConnectedSystemImportObject>>>();

        foreach (var (importObject, csObjectType) in hydrationCandidates)
        {
            // Malformed import objects (missing/multi-valued/empty External Id attribute) are swallowed
            // here and left for the per-object loop to raise properly via its own RPEI error handling;
            // this pre-fetch pass only cares about collecting candidate IDs to hydrate in bulk.
            CsoImportStateLookupEntry? entry;
            try
            {
                entry = LookupCsoImportStateByExternalId(importObject, csObjectType!);
            }
            catch (MissingExternalIdAttributeException)
            {
                continue;
            }
            catch (ExternalIdAttributeNotSingleValuedException)
            {
                continue;
            }
            catch (ExternalIdAttributeValueMissingException)
            {
                continue;
            }
            catch (InvalidDataException)
            {
                continue;
            }

            if (!entry.HasValue)
            {
                if (FindHeldUnderAnotherObjectType(importObject, csObjectType!) is { } heldElsewhere)
                {
                    result.CrossTypeMatches[importObject] = heldElsewhere;

                    // A delete is applied to the object JIM holds, so it needs that object's full graph; refusing
                    // a change of Object Type needs only its identity.
                    if (importObject.ChangeType == ObjectChangeType.Deleted)
                        csoIdsToHydrate.Add(heldElsewhere.Primary.Entry.CsoId);
                }

                CollectSecondaryLookupCandidate(importObject, csObjectType!, secondaryLookupCandidates);
                continue;
            }

            var matchedEntry = entry.Value;
            result.MatchedImportState[importObject] = matchedEntry;
            matchedObjectTypes[importObject] = csObjectType!;

            // Compute the incoming hash for every matched candidate on a Full Import (needed both
            // for the skip decision here and, in Verification Mode, for the post-diff comparison in
            // ProcessImportObjectsAsync). Cache-miss or Delta Import candidates never need it: D7
            // never trusts a Delta Import payload's hash (conservative v1), so computing it here
            // would be wasted work.
            if (_connectedSystemRunProfile.RunType == ConnectedSystemRunType.FullImport)
                result.IncomingHashes[importObject] = ImportContentHashCalculator.CalculateContentHash(importObject, csObjectType!);

            var skipEligible = skipEligibleForRun
                && result.IncomingHashes.TryGetValue(importObject, out var incomingHash)
                && matchedEntry.ImportStateHash.HasValue && matchedEntry.ImportStateHash.Value == incomingHash
                && matchedEntry.ImportStateFingerprint.HasValue && matchedEntry.ImportStateFingerprint.Value == GetTypeFingerprint(csObjectType!)
                && matchedEntry.Status == ConnectedSystemObjectStatus.Normal
                && importObject.ChangeType != ObjectChangeType.Deleted
                // The Partition JIM holds is the one the run would record (#2723): an object whose Partition would change
                // must reach the update below, which records it.
                && matchedEntry.PartitionId == PartitionIdToRecord(result.Placements.GetValueOrDefault(importObject), matchedEntry.PartitionId)
                // An object the Connector flagged is never skipped (#2066): a skipped object gets no execution item, so
                // the error would go unreported, and an unreadable value can leave the readable content unchanged.
                && importObject.ErrorType is null or ConnectedSystemImportObjectError.NotSet
                // Nor is an object with an exported change still to be confirmed: one an earlier import found not
                // confirmed, on any Connected System (#3247), or one awaiting its first judgement on an eventually
                // consistent one (#3224). The import that judged it stamped the object with what it read, the value from
                // before the change, so the same answer again would pass for unchanged and the change would never be
                // judged, or reported, again. Diffed, it is reconciled like any object the import returns.
                && !_exportsAwaitingConfirmationAtImportStart.Contains(matchedEntry.CsoId);

            if (skipEligible)
            {
                result.SkipEligible.Add(importObject);
                // Deliberately NOT added to csoIdsToHydrate: this is exactly the hydration cost D8 exists to avoid.
                continue;
            }

            csoIdsToHydrate.Add(matchedEntry.CsoId);
        }

        // Resolve this page's secondary-external-id candidates, one batch query per object type,
        // BEFORE the hydration pass below, so any confirmed Pending Provisioning matches are folded
        // into the same chunked GetConnectedSystemObjectsByIdsAsync hydration as the primary matches
        // above - not a second round of per-object queries.
        if (secondaryLookupCandidates.Count > 0)
            await ResolveSecondaryLookupCandidatesAsync(secondaryLookupCandidates, result, csoIdsToHydrate);

        if (csoIdsToHydrate.Count > 0)
        {
            // #2817: a Delta Import asks the database about the multi-valued references of the objects it is about to
            // compare, and loads of each only the values the answer leaves undecided.
            var answersByCsoId = _connectedSystemRunProfile.RunType == ConnectedSystemRunType.DeltaImport
                ? await AskAboutHeldReferenceValuesAsync(result, matchedObjectTypes, csoIdsToHydrate)
                : new Dictionary<Guid, Dictionary<int, HeldReferenceValueAnswer>>();

            foreach (var cso in await LoadConnectedSystemObjectsForComparisonAsync(_syncRepo, _connectedSystem.Id, csoIdsToHydrate, answersByCsoId))
                result.HydratedCsos[cso.Id] = cso;
        }

        span.SetTag("hydratedCsoCount", result.HydratedCsos.Count);
        span.SetTag("skippedCount", result.SkipEligible.Count);
        return result;
    }

    /// <summary>
    /// #2723: asks the Connector where each object of the page that could be created or updated is, once per object, and
    /// records the answer in <paramref name="placements"/>: a Partition, or null where the object is in none. A delete is
    /// never placed (the object is gone, and keeps the Partition it was recorded against), nor is an object the Connector
    /// could not read, from which nothing is created or updated. Places nothing on a run with no placement. Must never
    /// throw on a malformed object: this runs before the per-object loop validates anything, and that loop reports it.
    /// </summary>
    private void PlaceImportObjects(ConnectedSystemImportResult connectedSystemImportResult, Dictionary<ConnectedSystemImportObject, ConnectedSystemPartition?> placements)
    {
        if (_partitionPlacement == null)
            return;

        foreach (var importObject in connectedSystemImportResult.ImportObjects.Where(IsPlaceable))
        {
            var partition = _partitionPlacement.Place(GetPlacementIdentifier(importObject));
            placements[importObject] = partition;
            if (partition == null)
                _placedInNoPartitionCount++;
            else
                _placedInAPartitionCount++;
        }
    }

    /// <summary>
    /// #2723: whether an import object is placed: anything a run might create or update from, which excludes a delete and
    /// an object the Connector could not read. One with an unreadable attribute value is still imported, so is placed.
    /// </summary>
    private static bool IsPlaceable(ConnectedSystemImportObject importObject) =>
        importObject.ChangeType != ObjectChangeType.Deleted
        && importObject.ErrorType is null or ConnectedSystemImportObjectError.NotSet or ConnectedSystemImportObjectError.AttributeValueError;

    /// <summary>
    /// #2723: what identifies an import object to its Connector for placement: its Secondary External ID where its Object
    /// Type has one and the object carries it (for a directory, the distinguished name), else its External ID. Null where
    /// it carries neither, or its Object Type is not one JIM knows.
    /// </summary>
    private string? GetPlacementIdentifier(ConnectedSystemImportObject importObject) =>
        GetPlacementIdentifierAttributes(importObject.ObjectType)
            .Select(attribute => GetPlacementIdentifierValue(importObject, attribute))
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));

    /// <summary>
    /// #2723: the attributes that identify an object of the named Object Type for placement, in the order tried (see
    /// <see cref="_placementIdentifierAttributes"/>); empty for an Object Type JIM does not know.
    /// </summary>
    private IReadOnlyList<ConnectedSystemObjectTypeAttribute> GetPlacementIdentifierAttributes(string? objectTypeName)
    {
        if (string.IsNullOrEmpty(objectTypeName))
            return [];

        if (_placementIdentifierAttributes.TryGetValue(objectTypeName, out var attributes))
            return attributes;

        // FirstOrDefault rather than SingleOrDefault: the per-object loop resolves the Object Type itself and reports what
        // it cannot, so this must not throw first.
        var objectType = _connectedSystem.ObjectTypes?.FirstOrDefault(ot => ot.Name.Equals(objectTypeName, StringComparison.OrdinalIgnoreCase));
        attributes = objectType == null
            ? []
            : new[] { objectType.Attributes.FirstOrDefault(a => a.IsSecondaryExternalId), objectType.Attributes.FirstOrDefault(a => a.IsExternalId) }
                .OfType<ConnectedSystemObjectTypeAttribute>()
                .ToList();
        _placementIdentifierAttributes[objectTypeName] = attributes;
        return attributes;
    }

    /// <summary>
    /// #2723: an import object's first value for an identifying attribute, as text, or null where it carries none.
    /// FirstOrDefault rather than SingleOrDefault: an attribute the object repeats is the per-object loop's to reject.
    /// </summary>
    private static string? GetPlacementIdentifierValue(ConnectedSystemImportObject importObject, ConnectedSystemObjectTypeAttribute attribute)
    {
        var importAttribute = importObject.Attributes.FirstOrDefault(a => a.Name.Equals(attribute.Name, StringComparison.OrdinalIgnoreCase));
        if (importAttribute == null)
            return null;

        return attribute.Type switch
        {
            AttributeDataType.Text => importAttribute.StringValues.FirstOrDefault(),
            AttributeDataType.Guid when importAttribute.GuidValues.Count > 0 => importAttribute.GuidValues[0].ToString(),
            AttributeDataType.Number when importAttribute.IntValues.Count > 0 => importAttribute.IntValues[0].ToString(CultureInfo.InvariantCulture),
            AttributeDataType.LongNumber when importAttribute.LongValues.Count > 0 => importAttribute.LongValues[0].ToString(CultureInfo.InvariantCulture),
            AttributeDataType.Decimal when importAttribute.DecimalValues.Count > 0 => ExternalIdValue.ToCanonicalString(importAttribute.DecimalValues[0]),
            _ => null
        };
    }

    /// <summary>
    /// #2723: the Partition to record for an object this run reads: where its Connector placed it; else, where it placed
    /// it in none or cannot place objects, the Partition JIM already holds for it; else the Run Profile's, the rule from
    /// before placement. So a Connector that cannot place objects keeps exactly that rule, and nothing is ever cleared.
    /// </summary>
    /// <param name="placement">Where the Connector placed the object, or null for no answer.</param>
    /// <param name="storedPartitionId">The Partition JIM holds for the object; null for a new one.</param>
    private int? PartitionIdToRecord(ConnectedSystemPartition? placement, int? storedPartitionId) =>
        placement?.Id ?? storedPartitionId ?? _connectedSystemRunProfile.Partition?.Id;

    /// <summary>
    /// Records an import object with no primary external ID match as a candidate for the page's
    /// batched secondary external ID lookup, using the same value extraction
    /// <see cref="HydrateCsoAsync"/>'s per-object fallback uses (the import attribute matched by
    /// name case-insensitively, first Text value). Only Text secondary external IDs are batched,
    /// matching the single-object method's only supported case; anything else (no secondary
    /// external id attribute, a non-Text type, or a missing/duplicated/empty import attribute) is
    /// deliberately left uncovered for <see cref="HydrateCsoAsync"/>'s per-object fallback to
    /// resolve (and, for a genuinely duplicated attribute, raise) exactly as it does today. Must
    /// never throw: this runs before the per-object loop's own duplicate-attribute validation, so a
    /// malformed import object here must fall through quietly rather than failing the whole page.
    /// </summary>
    private static void CollectSecondaryLookupCandidate(
        ConnectedSystemImportObject importObject,
        ConnectedSystemObjectType csObjectType,
        Dictionary<(int ObjectTypeId, int SecondaryAttributeId), Dictionary<string, List<ConnectedSystemImportObject>>> candidates)
    {
        var secondaryExternalIdAttribute = csObjectType.Attributes.FirstOrDefault(a => a.IsSecondaryExternalId);
        if (secondaryExternalIdAttribute is not { Type: AttributeDataType.Text })
            return;

        // Deliberately avoids SingleOrDefault: a duplicated attribute name would throw here, before
        // the per-object loop's own duplicate-attribute check has had a chance to reject the object
        // properly. Anything other than exactly one match is left uncovered instead.
        var matchingAttributes = importObject.Attributes.Where(
            csioa => csioa.Name.Equals(secondaryExternalIdAttribute.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matchingAttributes.Count != 1 || matchingAttributes[0].StringValues.Count == 0)
            return;

        var value = matchingAttributes[0].StringValues[0];
        var candidateKey = (ObjectTypeId: csObjectType.Id, SecondaryAttributeId: secondaryExternalIdAttribute.Id);
        if (!candidates.TryGetValue(candidateKey, out var valuesForType))
        {
            valuesForType = new Dictionary<string, List<ConnectedSystemImportObject>>();
            candidates[candidateKey] = valuesForType;
        }

        if (!valuesForType.TryGetValue(value, out var importObjectsForValue))
        {
            importObjectsForValue = new List<ConnectedSystemImportObject>();
            valuesForType[value] = importObjectsForValue;
        }

        importObjectsForValue.Add(importObject);
    }

    /// <summary>
    /// Resolves this page's secondary-external-id candidates (collected by
    /// <see cref="CollectSecondaryLookupCandidate"/>), one batch query per object type, and folds
    /// the outcome into <paramref name="result"/>. A value matched by exactly one Pending
    /// Provisioning CSO is queued into <paramref name="csoIdsToHydrate"/> for the same chunked
    /// hydration the primary-match path uses (so this adds zero extra hydration queries) and logs
    /// the same "confirms a provisioned object" line the single-object method used to log itself.
    /// A value matched by zero rows, or by exactly one non-Pending-Provisioning CSO, is recorded as
    /// a confirmed "no match". A value matched by more than one CSO is left out of
    /// <see cref="CsoHydrationPageResult.SecondaryMatches"/> entirely, so <see cref="HydrateCsoAsync"/>
    /// falls back to the single-object query, preserving its <c>SingleOrDefaultAsync</c>
    /// throw-on-duplicate behaviour.
    /// </summary>
    private async Task ResolveSecondaryLookupCandidatesAsync(
        Dictionary<(int ObjectTypeId, int SecondaryAttributeId), Dictionary<string, List<ConnectedSystemImportObject>>> secondaryLookupCandidates,
        CsoHydrationPageResult result,
        HashSet<Guid> csoIdsToHydrate)
    {
        foreach (var ((objectTypeId, secondaryAttributeId), valuesForType) in secondaryLookupCandidates)
        {
            var rows = await _syncRepo.GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync(
                _connectedSystem.Id, objectTypeId, secondaryAttributeId, valuesForType.Keys.ToList());

            var rowsByValue = rows
                .GroupBy(r => r.Value, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            foreach (var (value, importObjectsForValue) in valuesForType)
            {
                if (!rowsByValue.TryGetValue(value, out var matchingRows))
                {
                    foreach (var io in importObjectsForValue)
                        result.SecondaryMatches[io] = null;
                    continue;
                }

                // More than one CSO shares this secondary external ID value: leave it uncovered so
                // HydrateCsoAsync falls back to the single-object query, whose SingleOrDefaultAsync
                // throws on the same ambiguity today.
                if (matchingRows.Count > 1)
                    continue;

                var match = matchingRows[0];
                if (match.Status != ConnectedSystemObjectStatus.PendingProvisioning)
                {
                    // Already Normal (or any other status): if it still existed under this secondary
                    // identity, the primary ID lookup would have found it. Confirmed non-match.
                    foreach (var io in importObjectsForValue)
                        result.SecondaryMatches[io] = null;
                    continue;
                }

                csoIdsToHydrate.Add(match.ConnectedSystemObjectId);
                foreach (var io in importObjectsForValue)
                {
                    result.SecondaryMatches[io] = match.ConnectedSystemObjectId;
                    Log.Information("HydrateCsoPageAsync: Found PendingProvisioning CSO {CsoId} by secondary external ID '{SecondaryId}'. This confirms a provisioned object.",
                        match.ConnectedSystemObjectId, LogSanitiser.Sanitise(value));
                }
            }
        }
    }

    /// <summary>
    /// Reports the run's progress: the message given, if any, and the Activity's counters as they stand. Through the
    /// throttle while a call-based import's pages are read (#2521), which writes at most once a second; written at once
    /// otherwise.
    /// </summary>
    /// <param name="message">The Activity's new message, or null to report only its counters.</param>
    private Task ReportProgressAsync(JimMessage message)
    {
        if (_progressThrottle is { } throttle)
            return throttle.ReportAsync(message);

        return _syncRepo.UpdateActivityMessageAsync(_activity, message);
    }

    /// <summary>
    /// <see cref="ReportProgressAsync(JimMessage)"/> for narration that is not JIM's own wording (a Connector's), written as
    /// English only.
    /// </summary>
    private Task ReportProgressAsync(string? message = null)
    {
        if (_progressThrottle is { } throttle)
            return throttle.ReportAsync(message);

        return message != null
            ? _syncRepo.UpdateActivityMessageAsync(_activity, message)
            : _syncRepo.UpdateActivityAsync(_activity);
    }

    /// <param name="classifiedPage">#2521: for one part of a Connector page larger than a Full Import's unit, which External
    /// IDs the whole page repeats and which an earlier page returned, worked out once for the page, whose External IDs were
    /// looked up then too; null for a whole page, which works both out itself.</param>
    private async Task ProcessImportObjectsAsync(ConnectedSystemImportResult connectedSystemImportResult, ICollection<ConnectedSystemObject> connectedSystemObjectsToBeCreated, ICollection<ConnectedSystemObject> connectedSystemObjectsToBeUpdated, HashSet<string>? crossPageSeenExternalIds = null,
        (HashSet<string> RepeatedOnThisPage, HashSet<string> ReturnedOnAnEarlierPage)? classifiedPage = null)
    {
        if (_connectedSystem.ObjectTypes == null)
            throw new InvalidDataException("ProcessImportObjectsAsync: _connectedSystem.ObjectTypes was null. Cannot continue.");

        // This page's items by outcome, for the summary logged at its end.
        var pageSuccessCount = 0;
        var pageErrorCount = 0;
        var pageDuplicateCount = 0;
        var pageSnapshotCount = 0;

        // #2153: every imported date takes the form JIM holds it in (UTC, to the microsecond) before anything reads it,
        // so the content hash, duplicate detection, the diff and the database write all see one form. Without this a
        // sub-microsecond source value was "changed" on every honest diff and raised a false Verification Mode alarm.
        // The normaliser also reports what JIM cannot hold: two dates less than a microsecond apart, or both true and
        // false for a true or false attribute. A reported attribute is left as JIM held it.
        foreach (var importObject in connectedSystemImportResult.ImportObjects)
            ImportValueNormaliser.Normalise(importObject, GetDateAndBooleanAttributes(importObject.ObjectType), _normalisationSummary);

        // Batch-hydrate this page's matched CSOs in one pass (#988), instead of relying on
        // per-object hydration inside the loop below. SPEC-1082 D8: also computes incoming hashes
        // and skip-eligibility for this page's candidates.
        // #2705: look up the External IDs this page returns, before anything below asks whether JIM holds an object. #1066:
        // on the way, a deletion the Connector reported without its Object Type takes the type of the object its External
        // ID names, before anything below files objects by type.
        if (classifiedPage == null)
            await PrepareCsoExternalIdLookupForPageAsync(connectedSystemImportResult, crossPageSeenExternalIds);

        var hydrationResult = await HydrateCsoPageAsync(connectedSystemImportResult);
        var hydratedCsoPage = hydrationResult.HydratedCsos;

        // Batch-fetch the reference external ID lookups for the whole hydrated page in one query.
        // The per-object loop below previously issued GetReferenceExternalIdsAsync once per
        // existing CSO: 535K individual round trips at Scale500k25kGroups. Every hydrated CSO ID
        // is guaranteed a (possibly empty) entry, so only CSOs matched outside the hydrated page
        // fall back to the single-CSO query.
        // #2817: an attribute a Delta Import loaded in part has its members' External IDs from the answer it loaded them by.
        // #2986: an attribute whose kept DNs settle its comparison is left out: no External ID can change what it stages.
        Dictionary<Guid, Dictionary<Guid, string>> pageReferenceExternalIds;
        var settledReferenceAttributes = FindSettledReferenceAttributes(hydrationResult);
        using (Diagnostics.Sync.StartSpan("LoadReferenceExternalIds")
                   .SetTag("csoCount", hydratedCsoPage.Count)
                   .SetTag("settledAttributeCount", settledReferenceAttributes.Values.Sum(s => s.AttributeIds.Count)))
        {
            pageReferenceExternalIds = await GetReferenceExternalIdsForComparisonAsync(_syncRepo, hydratedCsoPage.Values,
                settledReferenceAttributes.ToDictionary(pair => pair.Key, pair => pair.Value.AttributeIds));
        }

        // Find the External IDs this page returns more than once, and those an earlier page already returned, before
        // any object is processed (#2063). Every copy of an object repeated on this page is then rejected before
        // anything is created or updated from it: JIM has no reason to prefer one copy over another (#280), and
        // taking the first copy back once the second turns up is too late for an object JIM already holds, whose
        // update has been applied by then.
        // A part of a page was classified with the whole page, without sweeping its empty values; they are swept here, where
        // classifying the page in one piece would have swept them (#2521).
        var (repeatedOnThisPage, returnedOnAnEarlierPage) = classifiedPage
            ?? FindDuplicateExternalIds(connectedSystemImportResult.ImportObjects, crossPageSeenExternalIds);
        if (classifiedPage != null)
        {
            foreach (var importObject in connectedSystemImportResult.ImportObjects)
                _ = GetDuplicateDetectionKey(importObject);
        }

        // A Delta Import reads changes in order, so a later page's copy of an object is a later change to it, such as a
        // re-insert after a delete, and takes the earlier copy's place (#2074). A Full Import reads every object once, so
        // there a repeat across pages is a paging fault, and the later copy is rejected.
        var laterPagesSupersede = crossPageSeenExternalIds != null && _connectedSystemRunProfile.RunType == ConnectedSystemRunType.DeltaImport;

        // Set up progress tracking for this batch of imported objects.
        // At ~50ms per object (cache-miss), 100 objects = ~5 seconds between UI updates.
        var totalObjectsInBatch = connectedSystemImportResult.ImportObjects.Count;
        _activity.ObjectsToProcess = totalObjectsInBatch;
        _activity.ObjectsProcessed = 0;

        // A step of its own rather than a message, because this is different work from fetching and
        // it is what the figures below measure for most of an import. Nested inside the fetching
        // step: a Connector that returns a page at a time alternates between the two.
        await _phases.EnterAsync(RunPhaseKeys.ImportProcess);
        const int progressUpdateInterval = 100;

        // CSO matching uses a pre-fetched external ID dictionary (O(1) lookup) + per-object hydration by ID.
        // See #440 for the Lookup/Hydrate design and scaling analysis.
        // Future: page-level batch hydration (#440 Option B) and persistent caching (#436).
        var importIndex = -1;
        foreach (var importObject in connectedSystemImportResult.ImportObjects)
        {
            importIndex++;

            // this will store the detail for the import object that will persist in the history for the run
            var activityRunProfileExecutionItem = new ActivityRunProfileExecutionItem();
            activityRunProfileExecutionItem.Activity = _activity;  // Set Activity for initiator tracking in CSO change history
            _activityRunProfileExecutionItems.Add(activityRunProfileExecutionItem);

            // #2074: the object's duplicate detection key, and the object JIM holds whose earlier-page change this copy
            // takes the place of.
            string? duplicateKey = null;
            ConnectedSystemObject? supersededHeldCso = null;

            try
            {
            try
            {
                // The Connector may have flagged a problem with this object while reading it. Record that
                // first, before JIM's own validation: a flagged object would otherwise trip a later check
                // and report a misleading cause (i.e. "missing external ID" when the truth is that the row
                // would not parse). The Connector chose the severity and JIM honours it, rather than
                // re-deciding: an object-level problem means there is nothing importable, whereas an
                // attribute-level one means the object is sound apart from a single value.
                if (importObject.ErrorType is not null and not ConnectedSystemImportObjectError.NotSet)
                {
                    activityRunProfileExecutionItem.ErrorType = MapConnectorImportError(importObject.ErrorType.Value);
                    if (importObject.AttributeValueErrors is { Count: > 0 } unreadableValues)
                        activityRunProfileExecutionItem.ErrorMessageDetail = ActivityMessage.UnreadableAttributeValues(unreadableValues);
                    else if (importObject.ErrorMessageDetail != null)
                        activityRunProfileExecutionItem.ErrorMessageDetail = importObject.ErrorMessageDetail;
                    else
                        activityRunProfileExecutionItem.ErrorMessage = importObject.ErrorMessage;

                    // The values themselves, each with its attribute's type, and where the object was read from, so the
                    // item can show what came in and the administrator can find it in the source (#2066).
                    activityRunProfileExecutionItem.AttributeValueErrorsJson = ImportedAttributeValueErrors.Record(
                        importObject.AttributeValueErrors,
                        _connectedSystem.ObjectTypes.SingleOrDefault(ot => ot.Name.Equals(importObject.ObjectType, StringComparison.OrdinalIgnoreCase)))?.ToJson();
                    activityRunProfileExecutionItem.SourceLocation = importObject.SourceLocation;

                    if (importObject.ErrorType != ConnectedSystemImportObjectError.AttributeValueError)
                    {
                        Log.Warning("ProcessImportObjectsAsync: Connector reported {ErrorType} for the imported object at index {Index}. Skipping it: {ErrorMessage}",
                            importObject.ErrorType, importIndex, LogSanitiser.Sanitise(importObject.ErrorMessage));
                        continue;
                    }

                    // An unreadable External ID leaves nothing to match the object by. The item reports the value; deletion
                    // detection holds the Object Type back (see AddExternalIdsToCollection), so the object JIM holds for it
                    // is not marked deleted for want of being recognised.
                    if (HasUnreadableExternalId(importObject))
                    {
                        Log.Warning("ProcessImportObjectsAsync: Connector could not read the External ID of the imported object at index {Index}. Skipping it: {ErrorMessage}",
                            importIndex, LogSanitiser.Sanitise(activityRunProfileExecutionItem.ErrorMessage));
                        continue;
                    }

                    // An attribute value that would not parse is not a reason to withhold the whole object:
                    // its identity and every other attribute are intact, the Connector deliberately returned
                    // it rather than stopping, and skipping it would freeze the identity (name, department,
                    // leaver status) over one malformed value. The error above records what did not flow.
                    Log.Warning("ProcessImportObjectsAsync: Connector reported an attribute value error for the imported object at index {Index}. Importing the values that did parse: {ErrorMessage}",
                        importIndex, LogSanitiser.Sanitise(activityRunProfileExecutionItem.ErrorMessage));

                    // An attribute with an unreadable value is left as JIM already held it (#2066): what was read of it
                    // is only part of what the source holds, so it is dropped here, and the update below skips the
                    // attribute rather than reading its absence as "the source holds no value".
                    RemoveUnreadableAttributes(importObject);
                }

                // validate the results.
                // are any of the attribute values duplicated? stop processing if so
                var duplicateAttributeNames = importObject.Attributes.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(n => n.Key).ToList();
                if (duplicateAttributeNames is { Count: > 0 })
                {
                    activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.DuplicateImportedAttributes;
                    ActivityMessage.SetError(activityRunProfileExecutionItem, ActivityMessage.Create(nameof(ActivityMessages.ImportDuplicateAttributes), string.Join(", ", duplicateAttributeNames)));

                    // The item records the object as returned, both copies of the attribute included (#874); see
                    // RecordRejectedObjectSnapshot, in the finally below.
                    continue;
                }

                // is this a new, or existing object for the Connected System within JIM?
                // find the external id attribute(s) for this Connected System Object Type, and then pull out the right type attribute values from the imported object.

                // match the string object type to a name of an object type in the schema…
                var csObjectType = _connectedSystem.ObjectTypes.SingleOrDefault(q => q.Name.Equals(importObject.ObjectType, StringComparison.OrdinalIgnoreCase));
                if (csObjectType == null || !csObjectType.Attributes.Any(a => a.IsExternalId))
                {
                    activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.CouldNotMatchObjectType;
                    activityRunProfileExecutionItem.ErrorMessageDetail = importObject.ChangeType == ObjectChangeType.Deleted && string.IsNullOrEmpty(importObject.ObjectType)
                        ? ActivityMessage.Create(nameof(ActivityMessages.ImportDeletionWithoutObjectType))
                        : ActivityMessage.ImportObjectTypeNotFound(_connectedSystem.Id, importObject.ObjectType);
                    continue;
                }

                // precautionary pre-processing...
                RemoveNullImportObjectAttributes(importObject);

                // Same-batch duplicate detection: Check if another object in THIS batch has the same external ID.
                // If so, error BOTH objects - we don't pick a "random winner" based on file order.
                // This forces the data owner to fix the source data.
                var externalIdAttribute = csObjectType.Attributes.First(a => a.IsExternalId);

                // DEBUG: Log what attributes are present in this import object
                Log.Debug("ProcessImportObjectsAsync: Import object at index {Index}. ObjectType: {ObjectType}. Expected external ID attribute: {ExternalIdAttrName}. Available attributes: {Attributes}",
                    importIndex, importObject.ObjectType, externalIdAttribute.Name,
                    string.Join(", ", importObject.Attributes.Select(a => a.Name)));

                var externalIdImportAttr = importObject.Attributes.SingleOrDefault(a => a.Name.Equals(externalIdAttribute.Name, StringComparison.OrdinalIgnoreCase));

                // #3013: an object with no External ID value cannot be told apart from any other, so nothing could ever match
                // it again: rejected here, before anything is created or updated from it. On an empty Connected System
                // nothing below looks the External ID up, which is how such an object used to be created unanchored. A
                // deletion is identified differently, and goes on to the deletion handling below.
                if (importObject.ChangeType != ObjectChangeType.Deleted && (externalIdImportAttr == null || !HasExternalIdValue(externalIdImportAttr)))
                {
                    activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.MissingExternalIdAttributeValue;
                    activityRunProfileExecutionItem.ErrorMessageDetail = ActivityMessage.MissingExternalId(externalIdAttribute.Name);
                    Log.Warning("ProcessImportObjectsAsync: Import object at index {Index} has no value for External ID attribute '{ExternalIdName}'. Rejecting it.",
                        importIndex, externalIdAttribute.Name);
                    continue;
                }

                if (externalIdImportAttr != null)
                {
                    // Extract the external ID value as a string for tracking (works for all data types)
                    var externalIdValue = GetDuplicateDetectionExternalIdValue(externalIdImportAttr, externalIdAttribute.Type);

                    if (!string.IsNullOrEmpty(externalIdValue))
                    {
                        // Composite key: objectTypeId:externalIdValue to handle multiple object types in same import
                        duplicateKey = GetDuplicateDetectionKey(csObjectType, externalIdAttribute, externalIdValue);

                        // DEBUG: Log the external ID value extracted
                        Log.Debug("ProcessImportObjectsAsync: Extracted external ID value '{ExternalIdValue}' from import object at index {Index}. Duplicate key: {DuplicateKey}",
                            LogSanitiser.Sanitise(externalIdValue), importIndex, LogSanitiser.Sanitise(duplicateKey));

                        // Snapshot the external ID for error reporting
                        activityRunProfileExecutionItem.ExternalIdSnapshot = externalIdValue;

                        // An earlier page of a Delta Import returned this object: this copy is a later change to it and takes
                        // the earlier copy's place (#2074), unless this page repeats it too, which rejects every copy below.
                        if (laterPagesSupersede && returnedOnAnEarlierPage.Contains(duplicateKey) && !repeatedOnThisPage.Contains(duplicateKey))
                        {
                            supersededHeldCso = SupersedeEarlierPageCopy(duplicateKey, externalIdValue, connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);
                        }
                        // An earlier page of a Full Import returned this object already, so this copy is rejected. Directory
                        // servers that do not page properly (e.g. Samba AD) can repeat an object across pages.
                        else if (returnedOnAnEarlierPage.Contains(duplicateKey))
                        {
                            activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.DuplicateObject;
                            ActivityMessage.SetError(activityRunProfileExecutionItem, ActivityMessage.Create(nameof(ActivityMessages.ImportDuplicateExternalIdAcrossPages), externalIdValue));
                            Log.Warning("ProcessImportObjectsAsync: Cross-page duplicate external ID '{ExternalId}' at index {Index}. An earlier page already returned it. Rejecting this copy.",
                                LogSanitiser.Sanitise(externalIdValue), importIndex);
                            continue;
                        }

                        // This page returns the object more than once: every copy is rejected, so the data owner fixes
                        // the source rather than JIM picking a winner by order.
                        if (repeatedOnThisPage.Contains(duplicateKey))
                        {
                            activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.DuplicateObject;
                            ActivityMessage.SetError(activityRunProfileExecutionItem, ActivityMessage.Create(nameof(ActivityMessages.ImportDuplicateExternalIdInBatch), externalIdValue));
                            Log.Warning("ProcessImportObjectsAsync: Duplicate external ID '{ExternalId}' at index {Index}. This page returns it more than once, so every copy is rejected.",
                                LogSanitiser.Sanitise(externalIdValue), importIndex);

                            // Nothing replaces an object JIM holds under another Object Type, so it is kept (#2049).
                            if (hydrationResult.CrossTypeMatches.TryGetValue(importObject, out var repeatedHeldElsewhere))
                                _csoIdsHeldUnderAnotherObjectType.UnionWith(repeatedHeldElsewhere.CsoIds);

                            continue;
                        }
                    }
                }

                // SPEC-1082 D8: skip check, INSTEAD of TryAndFindMatchingConnectedSystemObjectAsync,
                // for objects the pre-fetch already proved unchanged (hash+fingerprint match, Normal
                // status, not a delete, its Partition already the one it would record). Mirrors the existing no-op
                // path immediately below (RPEI removal); skipped objects are NOT added to the update list. Their external ID was already
                // collected for deletion detection at page level before processing (AddExternalIdsToCollection),
                // so a genuinely missing object still obsoletes; see ImportContentHashSkipTests.
                if (hydrationResult.SkipEligible.Contains(importObject))
                {
                    _hashSkippedCount++;
                    _activityRunProfileExecutionItems.Remove(activityRunProfileExecutionItem);
                    Log.Debug("ProcessImportObjectsAsync: Skipping hydration and diff for import object with external ID '{ExternalId}' - content hash unchanged since last stamp.",
                        LogSanitiser.Sanitise(activityRunProfileExecutionItem.ExternalIdSnapshot));
                    continue;
                }

                // see if we already have a matching Connected System Object for this imported object within JIM
                ConnectedSystemObject? connectedSystemObject;
                using (Diagnostics.Sync.StartSpan("FindMatchingCso"))
                {
                    // The object an earlier page changed is used as that page left it, put back: a page's hydration reads
                    // what was saved before the run, which knows nothing of the earlier page (#2074).
                    connectedSystemObject = supersededHeldCso
                        ?? await TryAndFindMatchingConnectedSystemObjectAsync(importObject, csObjectType, hydratedCsoPage, hydrationResult);

                    // #2817: the earlier page may have loaded it in part for its own values; this page compares it with its own.
                    if (supersededHeldCso != null)
                    {
                        TakeThisPagesViewOfPartiallyLoadedAttributes(supersededHeldCso, hydratedCsoPage);

                        // #2908: compared on two pages, so reconciliation reloads it rather than reason about both.
                        _connectedSystemObjectsLoadedWhole.Remove(supersededHeldCso);
                    }
                }

                // Handle delete requests from delta imports (e.g., LDAP changelog)
                // When a connector specifies Delete, mark the existing CSO as Obsolete internally
                if (importObject.ChangeType == ObjectChangeType.Deleted)
                {
                    // A Connector types a deleted object from what it last knew of it and from the current Object
                    // Type selection, which can differ from the type JIM holds it under (#2049). Where External IDs
                    // name one object across every type, the delete belongs to the object JIM holds; dropping it
                    // left that object in place until a Full Import noticed it was gone.
                    if (connectedSystemObject == null
                        && hydrationResult.CrossTypeMatches.TryGetValue(importObject, out var deletedHeldElsewhere)
                        && hydratedCsoPage.TryGetValue(deletedHeldElsewhere.Primary.Entry.CsoId, out var deletedCso))
                    {
                        Log.Information("ProcessImportObjectsAsync: Connector requested delete for an object of type '{ObjectType}', which JIM holds as CSO {CsoId} of type '{HeldObjectType}'. Applying the delete to it.",
                            LogSanitiser.Sanitise(importObject.ObjectType), deletedCso.Id, LogSanitiser.Sanitise(deletedHeldElsewhere.Primary.ObjectType.Name));
                        connectedSystemObject = deletedCso;
                    }

                    if (connectedSystemObject is { Status: ConnectedSystemObjectStatus.Obsolete })
                    {
                        // The connector is replaying a delete for an object JIM already knows is gone: an
                        // object stays Obsolete until a synchronisation run deletes it, so a changelog
                        // re-read can hand the same delete back before that happens. Only the first is a
                        // deletion; another would claim this run deleted something it did not touch. Drop
                        // the item exactly as the no-matching-object arm below does.
                        _activityRunProfileExecutionItems.Remove(activityRunProfileExecutionItem);
                        Log.Debug("ProcessImportObjectsAsync: Connector requested delete for CSO {CsoId}, which is already Obsolete and awaiting a synchronisation run. Nothing to report.",
                            connectedSystemObject.Id);
                        _unchangedObjectCount++;
                    }
                    else if (connectedSystemObject != null)
                    {
                        // RPEI uses DeletionDetected (user-facing), CSO status uses Obsolete (internal state)
                        activityRunProfileExecutionItem.ObjectChangeType = ObjectChangeType.Deleted;
                        activityRunProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
                        activityRunProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
                        // Snapshot CSO display fields so they're preserved even after CSO is deleted
                        activityRunProfileExecutionItem.SnapshotCsoDisplayFields(connectedSystemObject);
                        if (laterPagesSupersede && duplicateKey != null)
                            _earlierPageCopies[duplicateKey] = new EarlierPageCopy(activityRunProfileExecutionItem, connectedSystemObject, connectedSystemObject.Status,
                                CreatedCso: null, CountedAs: EarlierPageCopyCount.Deletion);
                        _connectorReportedDeletes.Add(new ConnectorReportedDelete(activityRunProfileExecutionItem, connectedSystemObject,
                            connectedSystemObject.Status, connectedSystemObject.LastUpdated));
                        connectedSystemObject.Status = ConnectedSystemObjectStatus.Obsolete;
                        connectedSystemObject.LastUpdated = DateTime.UtcNow;

                        // Queued once: listed twice, reference resolution fails the run on a duplicate External ID (#2911).
                        if (_csoIdsQueuedForUpdate.Add(connectedSystemObject.Id))
                            connectedSystemObjectsToBeUpdated.Add(connectedSystemObject);

                        // Record a DeletionDetected outcome so the outcome tree shows what happened during import.
                        // The actual deletion and CsoDeleted outcome happen during the subsequent sync run.
                        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                            SyncOutcomeBuilder.AddRootOutcome(activityRunProfileExecutionItem,
                                ActivityRunProfileExecutionItemSyncOutcomeType.DeletionDetected);

                        Log.Information("ProcessImportObjectsAsync: Connector requested delete for object with external ID in type '{ObjectType}'. Marking CSO {CsoId} for deletion.",
                            importObject.ObjectType, connectedSystemObject.Id);
                        _connectorReportedDeletionCount++;
                    }
                    else
                    {
                        // Connector says delete, but we don't have the object - nothing to do, remove the RPEI
                        _activityRunProfileExecutionItems.Remove(activityRunProfileExecutionItem);
                        Log.Debug("ProcessImportObjectsAsync: Connector requested delete for object type '{ObjectType}' but no matching CSO found. Ignoring.",
                            importObject.ObjectType);
                        _unchangedObjectCount++;
                    }
                    continue;
                }

                // is new - new cso required
                // is existing - apply any changes to the cso from the import object
                if (connectedSystemObject == null)
                {
                    // The object is not new: JIM holds it under another Object Type (#2049). Importing it as a new
                    // object would leave the held one missing from its own type, so deletion detection would retire
                    // it and its Metaverse Object could be deleted and deprovisioned everywhere. Refuse unless the
                    // administrator has asked for the change, and keep the held object as it is.
                    var heldElsewhere = hydrationResult.CrossTypeMatches.GetValueOrDefault(importObject);
                    if (heldElsewhere != null)
                    {
                        if (!ObjectTypeChangesAllowed)
                        {
                            RefuseObjectTypeChange(activityRunProfileExecutionItem, heldElsewhere, csObjectType);
                            continue;
                        }

                        Log.Information("ProcessImportObjectsAsync: Object with External ID '{ExternalId}' is held as CSO {CsoId} of type '{HeldObjectType}' and now arrives as type '{ObjectType}'. The Run Profile allows Object Type changes, so it is imported as a new object and the held one is left to deletion detection.",
                            LogSanitiser.Sanitise(activityRunProfileExecutionItem.ExternalIdSnapshot), heldElsewhere.Primary.Entry.CsoId,
                            LogSanitiser.Sanitise(heldElsewhere.Primary.ObjectType.Name), LogSanitiser.Sanitise(csObjectType.Name));
                    }

                    // Connector said Update but no CSO exists — this is expected behaviour
                    // (e.g. delta import without a prior full import, or CSO was purged)
                    if (importObject.ChangeType == ObjectChangeType.Updated)
                    {
                        Log.Debug("ProcessImportObjectsAsync: Connector indicated Update for object type '{ObjectType}' but no matching CSO found. Creating new object instead. " +
                            "ConnectedSystem: {ConnectedSystemId} ({ConnectedSystemName}), RunProfile: {RunProfileId} ({RunProfileName}), Activity: {ActivityId}",
                            importObject.ObjectType,
                            _connectedSystem.Id, _connectedSystem.Name,
                            _connectedSystemRunProfile.Id, _connectedSystemRunProfile.Name,
                            _activity.Id);
                    }

                    activityRunProfileExecutionItem.ObjectChangeType = ObjectChangeType.Added;

                    // Note: ExternalIdSnapshot is already set earlier in the duplicate detection block (line ~564)
                    // for all data types (Text, Number, LongNumber, Guid). No need to set it again here.

                    connectedSystemObject = CreateConnectedSystemObjectFromImportObject(importObject, csObjectType, activityRunProfileExecutionItem,
                        PartitionIdToRecord(hydrationResult.Placements.GetValueOrDefault(importObject), storedPartitionId: null));

                    // An allowed Object Type change whose replacement could not be built must not retire the held
                    // object, or the directory object would vanish from JIM altogether (#2049).
                    if (connectedSystemObject == null && heldElsewhere != null)
                        _csoIdsHeldUnderAnotherObjectType.UnionWith(heldElsewhere.CsoIds);

                    // cso could be null at this point if the create-cso flow failed due to unexpected import attributes, etc.
                    if (connectedSystemObject != null)
                    {
                        activityRunProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
                        activityRunProfileExecutionItem.SnapshotCsoDisplayFields(connectedSystemObject);

                        // An Object Type change's replacement exists only on condition that deletion detection retires
                        // what it replaces (#2049), so it is held apart from the run's creates until that is decided
                        // (#2521); ReconcileCarriedOutObjectTypeChanges adds it to them if it stands.
                        if (heldElsewhere != null)
                            _objectTypeChangesCarriedOut.Add(new CarriedOutObjectTypeChange(activityRunProfileExecutionItem, connectedSystemObject, csObjectType, heldElsewhere));
                        else
                            connectedSystemObjectsToBeCreated.Add(connectedSystemObject);

                        if (laterPagesSupersede && duplicateKey != null)
                            _earlierPageCopies[duplicateKey] = new EarlierPageCopy(activityRunProfileExecutionItem, HeldCso: null, HeldStatusBefore: default,
                                connectedSystemObject, EarlierPageCopyCount.Creation);

                        // SPEC-1082 D7: Full Import created objects request a stamp with the incoming
                        // hash + current type fingerprint, written after this create batch commits
                        // (D6 stamp-ordering invariant). Delta Import creates are not stamped (D7):
                        // a delta payload is not trusted to be full-state, so the object is left
                        // unstamped for the next Full Import to honestly diff and stamp.
                        // An object with an unreadable value is left unstamped (#2066): what JIM stored for it is not what
                        // the Connector sent, so the next Full Import must diff it honestly rather than trust a hash.
                        if (_connectedSystemRunProfile.RunType == ConnectedSystemRunType.FullImport && importObject.AttributeValueErrors is not { Count: > 0 })
                        {
                            connectedSystemObject.PendingImportStateHash = ImportContentHashCalculator.CalculateContentHash(importObject, csObjectType);
                            connectedSystemObject.PendingImportStateFingerprint = GetTypeFingerprint(csObjectType);
                            connectedSystemObject.PendingImportStateStampRequested = true;
                        }

                        // Build sync outcome for new CSO
                        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                        {
                            SyncOutcomeBuilder.AddRootOutcome(activityRunProfileExecutionItem,
                                ActivityRunProfileExecutionItemSyncOutcomeType.CsoAdded,
                                detailCount: importObject.Attributes.Count);
                        }
                    }
                    else
                    {
                        // Ensure the RPEI has an error type if CSO creation failed but no specific error was set
                        if (activityRunProfileExecutionItem.ErrorType == ActivityRunProfileExecutionItemErrorType.NotSet)
                        {
                            activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.CsoCreationFailed;
                            var extIdForError = activityRunProfileExecutionItem.ExternalIdSnapshot ?? "[unknown]";
                            ActivityMessage.SetError(activityRunProfileExecutionItem, ActivityMessage.Create(nameof(ActivityMessages.ImportCsoCreationFailed), extIdForError));
                            Log.Error("ProcessImportObjectsAsync: CSO creation failed for external ID '{ExternalId}' with no specific error. This indicates a bug in import processing.",
                                LogSanitiser.Sanitise(extIdForError));
                        }
                    }
                }
                else
                {
                    // Connector said Add but object already exists — this is expected behaviour
                    // (e.g. first delta import after a full import where the accesslog still contains the original add entries)
                    if (importObject.ChangeType == ObjectChangeType.Added)
                    {
                        Log.Debug("ProcessImportObjectsAsync: Connector indicated Add for object type '{ObjectType}' but CSO {CsoId} already exists. Updating instead. " +
                            "ConnectedSystem: {ConnectedSystemId} ({ConnectedSystemName}), RunProfile: {RunProfileId} ({RunProfileName}), Activity: {ActivityId}",
                            importObject.ObjectType, connectedSystemObject.Id,
                            _connectedSystem.Id, _connectedSystem.Name,
                            _connectedSystemRunProfile.Id, _connectedSystemRunProfile.Name,
                            _activity.Id);
                    }

                    // Transition PendingProvisioning CSOs to Normal status now that import confirms they exist
                    // in the Connected System. This is essential for proper reconciliation and subsequent lookups.
                    var statusTransitioned = false;
                    var statusBeforeImport = connectedSystemObject.Status;
                    if (connectedSystemObject.Status == ConnectedSystemObjectStatus.PendingProvisioning)
                    {
                        Log.Debug("ProcessImportObjectsAsync: Transitioning CSO {CsoId} from PendingProvisioning to Normal status. Object now confirmed in Connected System.",
                            connectedSystemObject.Id);
                        connectedSystemObject.Status = ConnectedSystemObjectStatus.Normal;
                        statusTransitioned = true;
                    }

                    // #2723: record where the object is now, so every Partition-scoped reader (deletion detection, the
                    // deletion limits' base, the retry of an unconfirmed exported Create) sees it in the Partition that
                    // holds it. A Partition-only change is not one to report: it gets no execution item of its own and is
                    // counted into the run's placement summary. Never cleared: an object its Connector cannot place keeps
                    // the Partition JIM holds for it.
                    var partitionIdToRecord = PartitionIdToRecord(hydrationResult.Placements.GetValueOrDefault(importObject), connectedSystemObject.PartitionId);
                    if (connectedSystemObject.PartitionId != partitionIdToRecord)
                    {
                        Log.Debug("ProcessImportObjectsAsync: Recording CSO {CsoId} against Partition {PartitionId}, where it was recorded against {PreviousPartitionId}.",
                            connectedSystemObject.Id, partitionIdToRecord, connectedSystemObject.PartitionId);
                        connectedSystemObject.PartitionId = partitionIdToRecord;
                        _partitionRestampedCount++;
                    }

                    // Pre-load a dictionary of referenced CSO external IDs via direct SQL.
                    // This provides a reliable fallback when EF's AsSplitQuery() fails to materialise
                    // ReferenceValue navigations (dotnet/efcore#33826), preventing spurious
                    // removal and re-addition of resolved reference attribute values.
                    // Served from the page-level batch fetch above; only CSOs matched outside the
                    // hydrated page (e.g. per-object cache-miss lookups) query individually.
                    // #2986: an attribute left out of the page's lookup was found settled for this imported object against
                    // the instance the page loaded; compared with anything else (an earlier page's instance, #2074), it is
                    // looked up whole, as before.
                    if (!pageReferenceExternalIds.TryGetValue(connectedSystemObject.Id, out var refExternalIds)
                        || (settledReferenceAttributes.TryGetValue(connectedSystemObject.Id, out var settled)
                            && (!ReferenceEquals(settled.ImportObject, importObject) || !ReferenceEquals(settled.Instance, connectedSystemObject))))
                        refExternalIds = await _syncRepo.GetReferenceExternalIdsAsync(connectedSystemObject.Id);

                    // Calculate attribute changes before processing
                    using (Diagnostics.Sync.StartSpan("CompareWithImportObject"))
                        UpdateConnectedSystemObjectFromImportObject(importObject, connectedSystemObject, csObjectType, activityRunProfileExecutionItem, refExternalIds);

                    // Check if there are any actual attribute changes
                    var hasAttributeChanges = connectedSystemObject.PendingAttributeValueAdditions.Count > 0 ||
                                              connectedSystemObject.PendingAttributeValueRemovals.Count > 0;

                    // #2153: rows that held nothing, swept by the diff, for the end-of-import summary.
                    if (connectedSystemObject.PendingAttributeValueRemovals.Count > 0)
                        _valuelessRowsSweptCount += connectedSystemObject.PendingAttributeValueRemovals.Count(r => r.HeldDataType() == null);

                    // SPEC-1082 D7: request a stamp for this matched object, written by the save
                    // phase after this batch's attribute-value writes commit (D6 stamp-ordering
                    // invariant). Full Import stamps changed and unchanged objects alike with the
                    // real incoming hash, since the honest diff just ran and made the stored values
                    // match it exactly. Delta Import only nulls the hash for objects it actually
                    // changed (conservative v1: a delta payload is not trusted to be full-state);
                    // Delta no-ops leave the stored hash untouched, since it still accurately
                    // describes the object's unchanged content.
                    if (_connectedSystemRunProfile.RunType == ConnectedSystemRunType.FullImport && importObject.AttributeValueErrors is { Count: > 0 })
                    {
                        // An unreadable value was left as JIM held it (#2066), so the stored values no longer match what the
                        // Connector sent and no hash of the payload describes them. Clear the stamp, as a Delta Import does,
                        // so the next Full Import diffs the object honestly: a stamp of the readable content would make a
                        // source that has since genuinely cleared the value look unchanged, and keep the old value for good.
                        connectedSystemObject.PendingImportStateHash = null;
                        connectedSystemObject.PendingImportStateFingerprint = null;
                        connectedSystemObject.PendingImportStateStampRequested = true;
                    }
                    else if (_connectedSystemRunProfile.RunType == ConnectedSystemRunType.FullImport)
                    {
                        if (hydrationResult.IncomingHashes.TryGetValue(importObject, out var incomingHashForStamp))
                        {
                            connectedSystemObject.PendingImportStateHash = incomingHashForStamp;
                            connectedSystemObject.PendingImportStateFingerprint = GetTypeFingerprint(csObjectType);
                            connectedSystemObject.PendingImportStateStampRequested = true;
                        }
                        // else: matched via a fallback path outside the pre-fetch (e.g. secondary
                        // external ID for a PendingProvisioning CSO); no incoming hash was computed
                        // for it here, so it is left unstamped - the next Full Import re-diffs it
                        // honestly (via the primary external ID, now that it exists) and stamps it then.
                    }
                    else if (_connectedSystemRunProfile.RunType == ConnectedSystemRunType.DeltaImport && hasAttributeChanges)
                    {
                        connectedSystemObject.PendingImportStateHash = null;
                        connectedSystemObject.PendingImportStateFingerprint = null;
                        connectedSystemObject.PendingImportStateStampRequested = true;
                    }

                    // #3224, #3247: which attributes the run left as JIM held them, for reconciliation, which must not
                    // take such a value for one the import read: after an export it is the value the export wrote.
                    RecordUnreadableAttributes(connectedSystemObject.Id, importObject, csObjectType);

                    // SPEC-1082 D10: Verification Mode never skips (enforced in HydrateCsoPageAsync),
                    // so every matched object reaches this honest diff. Compare the stored hash and
                    // fingerprint against the freshly computed incoming hash and the diff's own findings.
                    if (_connectedSystemRunProfile.VerifyImportContentHashes
                        && _connectedSystemRunProfile.RunType == ConnectedSystemRunType.FullImport
                        && importObject.AttributeValueErrors is not { Count: > 0 }
                        && hydrationResult.MatchedImportState.TryGetValue(importObject, out var storedImportState)
                        && hydrationResult.IncomingHashes.TryGetValue(importObject, out var incomingHashForVerification)
                        && storedImportState.ImportStateHash.HasValue
                        && storedImportState.ImportStateFingerprint.HasValue
                        && storedImportState.ImportStateFingerprint.Value == GetTypeFingerprint(csObjectType))
                    {
                        if (storedImportState.ImportStateHash.Value == incomingHashForVerification && hasAttributeChanges)
                        {
                            // Dangerous disagreement: a content-hash skip would have silently missed this change.
                            _verificationDangerousDisagreementCount++;
                            var changedAttrCount = connectedSystemObject.PendingAttributeValueAdditions.Count + connectedSystemObject.PendingAttributeValueRemovals.Count;
                            activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ImportHashVerificationFailed;
                            ActivityMessage.SetError(activityRunProfileExecutionItem, ActivityMessage.Create(nameof(ActivityMessages.ImportHashVerificationFailed), connectedSystemObject.Id.ToString(), ActivityMessage.Plain(changedAttrCount)));
                            Log.Error("ProcessImportObjectsAsync: Verification Mode DANGEROUS DISAGREEMENT for CSO {CsoId}: stored hash matched incoming hash but the diff found {ChangedAttrCount} changed attribute value(s).",
                                connectedSystemObject.Id, changedAttrCount);
                        }
                        else if (storedImportState.ImportStateHash.Value != incomingHashForVerification && !hasAttributeChanges)
                        {
                            // Benign false-positive (D4): safe by construction, one wasted diff.
                            _verificationBenignMismatchCount++;
                            Log.Debug("ProcessImportObjectsAsync: Verification Mode benign mismatch for CSO {CsoId}: hash differed but the honest diff found no changes.",
                                connectedSystemObject.Id);
                        }
                    }

                    // Always add to update list - needed for reference resolution even if no attribute changes
                    // The update list is used by ResolveReferencesAsync to resolve references between objects
                    if (_csoIdsQueuedForUpdate.Add(connectedSystemObject.Id))
                    {
                        connectedSystemObjectsToBeUpdated.Add(connectedSystemObject);

                        // #2908: the instance this page's batch hydration loaded whole, compared here and in no other way,
                        // is one Pending Export reconciliation can judge from memory once saved. An earlier page's copy put
                        // back (#2074), or an object found by another route, is reloaded instead.
                        if (supersededHeldCso == null && !connectedSystemObject.IsPartiallyLoaded &&
                            hydratedCsoPage.TryGetValue(connectedSystemObject.Id, out var hydrated) &&
                            ReferenceEquals(hydrated, connectedSystemObject))
                            _connectedSystemObjectsLoadedWhole.Add(connectedSystemObject);
                    }
                    else
                    {
                        Log.Warning("ProcessImportObjectsAsync: CSO {CsoId} was already matched by a previous import object. Skipping duplicate addition to update list.",
                            connectedSystemObject.Id);
                    }

                    if (laterPagesSupersede && duplicateKey != null)
                        _earlierPageCopies[duplicateKey] = new EarlierPageCopy(activityRunProfileExecutionItem, connectedSystemObject, statusBeforeImport, CreatedCso: null,
                            hasAttributeChanges || statusTransitioned ? EarlierPageCopyCount.Update : EarlierPageCopyCount.Unchanged);

                    // Only create RPEI if there are actual changes (attributes or status transition)
                    if (hasAttributeChanges || statusTransitioned)
                    {
                        activityRunProfileExecutionItem.ObjectChangeType = ObjectChangeType.Updated;
                        activityRunProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
                        activityRunProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
                        // Snapshot CSO display fields so they're preserved even if CSO is later deleted
                        activityRunProfileExecutionItem.SnapshotCsoDisplayFields(connectedSystemObject);
                        connectedSystemObject.LastUpdated = DateTime.UtcNow;

                        // Build sync outcome — only record CsoUpdated when attributes actually changed,
                        // NOT for status-only transitions (e.g. PendingProvisioning → Normal).
                        // Status transitions still create the RPEI as a slot for reconciliation
                        // to merge ExportConfirmed outcomes onto.
                        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None
                            && hasAttributeChanges)
                        {
                            var attrChangeCount = connectedSystemObject.PendingAttributeValueAdditions.Count
                                + connectedSystemObject.PendingAttributeValueRemovals.Count;
                            SyncOutcomeBuilder.AddRootOutcome(activityRunProfileExecutionItem,
                                ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated,
                                detailCount: attrChangeCount > 0 ? attrChangeCount : null);
                        }

                        _updatedObjectCount++;
                    }
                    else if (activityRunProfileExecutionItem.ErrorType is not null and not ActivityRunProfileExecutionItemErrorType.NotSet)
                    {
                        // Nothing changed, but the Connector flagged the object (#2066): an unreadable value is left as
                        // JIM held it, so the object often looks unchanged. The item stays, carrying the error and the
                        // object it concerns, or the error would go unreported. No change type, because none was made.
                        activityRunProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
                        activityRunProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
                        activityRunProfileExecutionItem.SnapshotCsoDisplayFields(connectedSystemObject);
                        _unchangedObjectCount++;
                    }
                    else
                    {
                        // No changes - remove the RPEI from the list (it was added at the start of the loop)
                        _activityRunProfileExecutionItems.Remove(activityRunProfileExecutionItem);
                        Log.Debug("ProcessImportObjectsAsync: No attribute changes for CSO {CsoId}. Skipping RPEI creation.",
                            connectedSystemObject.Id);
                        _unchangedObjectCount++;
                    }
                }
            }
            catch (Exception e)
            {
                // log the unhandled exception to the Run Profile execution item, so admins can see the error via a client.
                activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.UnhandledError;
                ActivityMessage.SetError(activityRunProfileExecutionItem, e);
                activityRunProfileExecutionItem.ErrorStackTrace = e.StackTrace;

                // still perform system logging.
                Log.Error(e, $"ProcessImportObjectsAsync: Unhandled {_connectedSystemRunProfile} sync error whilst processing import object {importObject}.");
            }
            }
            finally
            {
                // The object's item, if it is still held (an object that changed nothing has its item withdrawn), is
                // counted for this page's summary below. It was added last, and nothing adds another while one object is
                // processed, so it is held exactly when it is still the last item.
                if (_activityRunProfileExecutionItems.Count > 0 && ReferenceEquals(_activityRunProfileExecutionItems[^1], activityRunProfileExecutionItem))
                {
                    if (activityRunProfileExecutionItem.ErrorType is null or ActivityRunProfileExecutionItemErrorType.NotSet)
                    {
                        pageSuccessCount++;
                    }
                    else
                    {
                        pageErrorCount++;
                        if (activityRunProfileExecutionItem.ErrorType == ActivityRunProfileExecutionItemErrorType.DuplicateObject)
                            pageDuplicateCount++;

                        if (RecordRejectedObjectSnapshot(importObject, activityRunProfileExecutionItem))
                            pageSnapshotCount++;
                    }
                }

                // Update progress for every object (including errored/skipped via continue).
                // In-memory assignment is free; DB write only every N objects.
                _activity.ObjectsProcessed = importIndex + 1;
                if ((importIndex + 1) % progressUpdateInterval == 0)
                {
                    await ReportProgressAsync(ActivityMessage.Create(nameof(ActivityMessages.ProgressProcessingImported)));

                    // Periodic memory diagnostics (#917): the import processing phase accumulates
                    // hydrated CSOs until the save phase, so at scale this is where peak memory
                    // builds. Debug level to keep Information logs clean on routine runs.
                    Log.Debug("ProcessImportObjectsAsync: Memory at {Processed:N0}/{Total:N0}: GC heap {HeapMb:N0} MB, working set {WorkingSetMb:N0} MB, tracker entries {TrackerEntries:N0}, pending updates {PendingUpdates:N0}",
                        importIndex + 1, totalObjectsInBatch,
                        GC.GetTotalMemory(false) / 1024 / 1024,
                        Environment.WorkingSet / 1024 / 1024,
                        _syncRepo.GetChangeTrackerEntityCount(),
                        connectedSystemObjectsToBeUpdated.Count);
                }

                // No periodic ClearChangeTracker needed: HydrateCsoAsync loads without tracking
                // (AsNoTrackingWithIdentityResolution, #917), so hydrated CSOs and their
                // navigation entities do not enter the change tracker.
            }
        }

        // Final progress update so the counters land on the batch total rather than stopping at
        // the last interval boundary. The run is still in flight, so this reports no timings; the
        // Activity's counters carry what is left to say.
        if (totalObjectsInBatch > 0 && totalObjectsInBatch % progressUpdateInterval != 0)
        {
            await ReportProgressAsync(ActivityMessage.Create(nameof(ActivityMessages.ProgressProcessingImported)));
        }

        // Summary statistics for this page (#2521): counting every item held so far, on every page, made each page's
        // summary cost as much as the whole run so far. The run's totals are the Activity's.
        Log.Information("ProcessImportObjectsAsync: SUMMARY - Total objects: {Total}, Processed successfully: {Success}, Errors: {Errors}, Duplicates detected: {Duplicates}, Rejected object snapshots recorded: {Snapshots}. External IDs repeated on this page: {RepeatedCount}",
            connectedSystemImportResult.ImportObjects.Count, pageSuccessCount, pageErrorCount, pageDuplicateCount, pageSnapshotCount, repeatedOnThisPage.Count);
    }

    /// <summary>
    /// Releases each CSO's hydrated AttributeValues after its update-save batch has been
    /// persisted and any code that still needs them (cache eviction/refresh) has run. Import runs
    /// at scale otherwise retain every attribute value touched by the update path in memory for
    /// the rest of the run (through reconciliation), which caused an OOM kill in production on
    /// 2026-07-21 with 524,997 updated CSOs holding ~9.8M attribute value objects (#1079
    /// Regression B). Nothing downstream needs the in-memory values: Pending Export reconciliation
    /// has read them by then, as each batch is saved (see ReconcileSavedBatchAsync), deletion detection
    /// queries the database directly, and reference resolution reads
    /// PendingAttributeValueAdditions, which is already applied and cleared by
    /// ProcessConnectedSystemObjectAttributeValueChanges before this runs.
    /// Reassigns the collection rather than clearing it in place: PendingAttributeValueRemovals
    /// keeps its own references to removed value instances for change-history records, and those
    /// must not be disturbed.
    /// Internal (not private) so it can be unit-tested directly - see
    /// JIM.Worker.Tests.Synchronisation.ImportUpdatePathAttributeValueReleaseTests.
    /// </summary>
    internal static void ReleaseHydratedAttributeValues(IEnumerable<ConnectedSystemObject> csoBatch)
    {
        foreach (var cso in csoBatch)
        {
            cso.AttributeValues = new();
            cso.PartiallyLoadedAttributes = null;
        }
    }

    /// <summary>
    /// SPEC-1082 D7/D6: collects this batch's requested stamps (<see cref="ConnectedSystemObject.PendingImportStateStampRequested"/>,
    /// set during <see cref="ProcessImportObjectsAsync"/>) and writes them via
    /// <see cref="ISyncRepository.StampImportStateAsync"/>. MUST be called only after this batch's
    /// attribute-value writes have committed (D6 stamp-ordering invariant); the create- and
    /// update-batch call sites in <see cref="PerformImportAsync"/> both satisfy this by construction.
    /// Excludes any CSO whose RPEI carries an error, EXCEPT the Verification Mode diagnostic-only
    /// <see cref="ActivityRunProfileExecutionItemErrorType.ImportHashVerificationFailed"/> (D10:
    /// verification still stamps truthfully, since the honest diff ran and the object was persisted
    /// normally; only genuine processing failures - duplicate external IDs, unhandled exceptions -
    /// leave an object unstamped). A requested clear (a null hash) is written whatever the item carries:
    /// clearing a stamp only ever costs the next Full Import one honest diff, and an object with an
    /// unreadable value (#2066) needs it, since what JIM stored for it matches no payload's hash.
    /// </summary>
    private async Task StampBatchImportStateAsync(IEnumerable<ConnectedSystemObject> csoBatch, List<ActivityRunProfileExecutionItem> batchRpeis)
    {
        var erroredCsoIds = batchRpeis
            .Where(r => r.ConnectedSystemObjectId.HasValue
                && r.ErrorType != null
                && r.ErrorType != ActivityRunProfileExecutionItemErrorType.NotSet
                && r.ErrorType != ActivityRunProfileExecutionItemErrorType.ImportHashVerificationFailed)
            .Select(r => r.ConnectedSystemObjectId!.Value)
            .ToHashSet();

        var stamps = csoBatch
            .Where(cso => cso.PendingImportStateStampRequested && (cso.PendingImportStateHash == null || !erroredCsoIds.Contains(cso.Id)))
            .Select(cso => (CsoId: cso.Id, Hash: cso.PendingImportStateHash, Fingerprint: cso.PendingImportStateFingerprint))
            .ToList();

        if (stamps.Count > 0)
            await _syncRepo.StampImportStateAsync(stamps);
    }

    /// <summary>
    /// The names of the attributes the Connector found a value on that it could not read (#2066), which are left as JIM
    /// already held them. Empty for an object with none, which is nearly every object.
    /// </summary>
    private static HashSet<string> UnreadableAttributeNames(ConnectedSystemImportObject importObject) =>
        importObject.AttributeValueErrors is { Count: > 0 } unreadableValues
            ? unreadableValues.Select(v => v.AttributeName).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];

    /// <summary>
    /// Records which of an object's attributes this run could not read (#3224), replacing what an earlier page's copy of
    /// the same object recorded. Nothing is kept for an object whose attributes were all read, which is nearly every one,
    /// and such an object costs one check and nothing allocated, since every object an import compares comes here (#3247).
    /// </summary>
    private void RecordUnreadableAttributes(Guid connectedSystemObjectId, ConnectedSystemImportObject importObject, ConnectedSystemObjectType objectType)
    {
        if (importObject.AttributeValueErrors is not { Count: > 0 })
        {
            if (!_unreadableAttributeIdsByCsoId.IsEmpty)
                _unreadableAttributeIdsByCsoId.TryRemove(connectedSystemObjectId, out _);
            return;
        }

        var unreadableAttributeNames = UnreadableAttributeNames(importObject);
        _unreadableAttributeIdsByCsoId[connectedSystemObjectId] = objectType.Attributes
            .Where(attribute => unreadableAttributeNames.Contains(attribute.Name))
            .Select(attribute => attribute.Id)
            .ToHashSet();
    }

    /// <summary>
    /// Drops what the Connector read of each attribute it also found an unreadable value on (#2066). Part of a set read
    /// as though it were the whole of it would present a partial object as a complete one: on a new object the
    /// attribute is left out, and on an existing one <see cref="UpdateConnectedSystemObjectFromImportObject"/> leaves
    /// it as it was.
    /// </summary>
    private static void RemoveUnreadableAttributes(ConnectedSystemImportObject importObject)
    {
        var unreadableAttributeNames = UnreadableAttributeNames(importObject);
        if (unreadableAttributeNames.Count > 0)
            importObject.Attributes.RemoveAll(a => unreadableAttributeNames.Contains(a.Name));
    }

    /// <summary>
    /// Whether the Connector could not read the External ID of an object (#2066), which leaves nothing to match the
    /// object by and so nothing to protect from deletion detection.
    /// </summary>
    private bool HasUnreadableExternalId(ConnectedSystemImportObject importObject)
    {
        if (importObject.AttributeValueErrors is not { Count: > 0 } || string.IsNullOrEmpty(importObject.ObjectType))
            return false;

        var externalIdAttribute = _connectedSystem.ObjectTypes?
            .SingleOrDefault(ot => ot.Name.Equals(importObject.ObjectType, StringComparison.OrdinalIgnoreCase))?
            .Attributes.FirstOrDefault(a => a.IsExternalId);

        return externalIdAttribute != null && UnreadableAttributeNames(importObject).Contains(externalIdAttribute.Name);
    }

    /// <summary>
    /// #3013: whether an imported External ID attribute holds a value JIM can identify the object by. Read through the
    /// Has properties, so it allocates no list the attribute does not hold (#2521).
    /// </summary>
    private static bool HasExternalIdValue(ConnectedSystemImportObjectAttribute externalIdAttribute) =>
        (externalIdAttribute.HasStringValues && externalIdAttribute.StringValues.Any(v => !string.IsNullOrEmpty(v)))
        || externalIdAttribute.HasIntValues
        || externalIdAttribute.HasLongValues
        || externalIdAttribute.HasDecimalValues
        || (externalIdAttribute.HasGuidValues && externalIdAttribute.GuidValues.Any(g => g != Guid.Empty));

    /// <summary>
    /// It's possible the Connector has supplied some attributes with null values. These shouldn't be passed to JIM,
    /// so as a precaution let's ensure we have only populated attributes.
    /// </summary>
    private static void RemoveNullImportObjectAttributes(ConnectedSystemImportObject connectedSystemImportObject)
    {
        var nullConnectedSystemImportObjectAttributes = new List<ConnectedSystemImportObjectAttribute>();
        foreach (var attribute in connectedSystemImportObject.Attributes)
        {
            // first remove any null attribute values. this might mean we'll be left with no values at all.
            // the Guid/int/long/decimal collections hold non-nullable value types, so they cannot
            // contain nulls and need no sweep; only the reference-typed collections can. Each list is read only when it
            // holds something, and every probe below reads its Has property: reading a list allocates it, and this runs
            // for every attribute of every object (#2521).
            if (attribute.HasStringValues)
                attribute.StringValues.RemoveAll(string.IsNullOrEmpty);
            if (attribute.HasByteValues)
                attribute.ByteValues.RemoveAll(q => q == null);
            if (attribute.HasReferenceValues)
                attribute.ReferenceValues.RemoveAll(string.IsNullOrEmpty);

            // now work out if we're left with any values at all
            var noGuids = !attribute.HasGuidValues;
            var noIntegers = !attribute.HasIntValues;
            var noLongs = !attribute.HasLongValues;
            var noDecimals = !attribute.HasDecimalValues;
            var noStrings = !attribute.HasStringValues;
            var noBool = !attribute.HasBoolValues;
            var noDateTime = !attribute.HasDateTimeValues;
            var noBytes = !attribute.HasByteValues;
            var noReferences = !attribute.HasReferenceValues;

            // if all types of values are empty, we'll add this attribute to a list for removal
            if (noGuids && noIntegers && noLongs && noDecimals && noStrings && noBool && noDateTime && noBytes && noReferences)
                nullConnectedSystemImportObjectAttributes.Add(attribute);
        }

        foreach (var nullAttribute in nullConnectedSystemImportObjectAttributes)
            connectedSystemImportObject.Attributes.Remove(nullAttribute);
    }

    /// <summary>
    /// Lookup phase: Uses the pre-fetched dictionary to check whether a CSO with this external ID
    /// already exists, returning just the CSO GUID. O(1) dictionary lookup, no DB query.
    /// Returns null if no match found (new object) or if this is a first-ever import (_csIsEmpty).
    /// </summary>
    private Guid? LookupCsoByExternalId(ConnectedSystemImportObject connectedSystemImportObject, ConnectedSystemObjectType connectedSystemObjectType)
        => LookupCsoImportStateByExternalId(connectedSystemImportObject, connectedSystemObjectType)?.CsoId;

    /// <summary>
    /// SPEC-1082 D8: same lookup as <see cref="LookupCsoByExternalId"/> but returns the full
    /// <see cref="CsoImportStateLookupEntry"/> (stored hash, fingerprint, status, partition) so
    /// callers can evaluate the skip predicate without a second dictionary lookup.
    /// </summary>
    private CsoImportStateLookupEntry? LookupCsoImportStateByExternalId(ConnectedSystemImportObject connectedSystemImportObject, ConnectedSystemObjectType connectedSystemObjectType)
    {
        if (_csIsEmpty || _csoExternalIdLookup == null)
            return null;

        var externalIdAttribute = connectedSystemObjectType.Attributes.First(a => a.IsExternalId);
        var lookupKey = LookupKey(ExternalIdProbe(connectedSystemImportObject, externalIdAttribute, externalIdAttribute));

        // #2835: an Object Type that held nothing when the run started holds nothing the lookup knows, so it is not asked.
        if (!HeldObjectsAtStart(connectedSystemObjectType))
            return null;

        return _csoExternalIdLookup.TryGetValue(lookupKey, out var entry) ? entry : null;
    }

    /// <summary>
    /// #2705: what the External ID lookup is asked for an import object: the value read from <paramref name="readFrom"/>
    /// (the External ID attribute of the Object Type the object arrived as), keyed as <paramref name="anchor"/>'s values
    /// are, folded by its case-exact declaration and held under its id. The anchor is <paramref name="readFrom"/> itself
    /// except when probing the object under another Object Type (#2049). Every consumer of the lookup and the per-page
    /// collection build their keys here, so what is looked up is what is asked for.
    /// </summary>
    /// <exception cref="MissingExternalIdAttributeException">The import object carries no External ID.</exception>
    /// <exception cref="ExternalIdAttributeNotSingleValuedException">It carries more than one.</exception>
    /// <exception cref="ExternalIdAttributeValueMissingException">It carries an empty one.</exception>
    private static CsoExternalIdProbe ExternalIdProbe(ConnectedSystemImportObject importObject, ConnectedSystemObjectTypeAttribute readFrom, ConnectedSystemObjectTypeAttribute anchor) =>
        new(anchor.Id, anchor.CaseExact, GetExternalIdLookupValue(importObject, readFrom, anchor.CaseExact));

    /// <summary>
    /// #2705: <see cref="ExternalIdProbe"/>, or null where the import object's External ID cannot be read, which the
    /// per-object loop reports against the object's own item. Never throws: it runs before anything validates the page.
    /// </summary>
    private static CsoExternalIdProbe? TryExternalIdProbe(ConnectedSystemImportObject importObject, ConnectedSystemObjectTypeAttribute readFrom, ConnectedSystemObjectTypeAttribute anchor)
    {
        try
        {
            return ExternalIdProbe(importObject, readFrom, anchor);
        }
        catch (Exception ex) when (ex is MissingExternalIdAttributeException or ExternalIdAttributeNotSingleValuedException
                                       or ExternalIdAttributeValueMissingException or InvalidDataException or InvalidOperationException)
        {
            // InvalidOperationException: the object repeats the attribute's name, which the per-object loop rejects. Nothing
            // asks the lookup about an object whose External ID cannot be read, so nothing is lost by not looking it up.
            return null;
        }
    }

    /// <summary>
    /// #2705: the External ID lookup's key for a probe.
    /// </summary>
    private string LookupKey(CsoExternalIdProbe probe) => CsoLookupKey.For(_connectedSystem.Id, probe.AttributeId, probe.ValueKey);

    /// <summary>
    /// Loads the import state of every object the Connected System holds into the External ID lookup, once, and keeps it
    /// for the rest of the run: a key it does not hold names a new object.
    /// </summary>
    /// <param name="reason">Why, for the log and the span.</param>
    private async Task LoadEveryCsoExternalIdAsync(string reason)
    {
        Dictionary<string, CsoImportStateLookupEntry> entries;
        using (Diagnostics.Sync.StartSpan("PreFetchCsoExternalIdLookup").SetTag("csoCount", _csoCountAtStart).SetTag("reason", reason))
        {
            entries = await _syncRepo.GetAllCsoImportStateLookupAsync(_connectedSystem.Id);
        }

        _csoExternalIdLookup = CsoImportStateLookup.ForEveryObject(entries);
        Log.Information("PerformImportAsync: Loaded the External IDs of all {Count} CSOs of Connected System {ConnectedSystemId}, because {Reason}.",
            entries.Count, _connectedSystem.Id, reason);
    }

    /// <summary>
    /// #2705: on a Delta Import, looks up the External IDs this page returns, before anything asks whether JIM holds an
    /// object for one, and makes the result the lookup for the page. Asks for exactly what the lookup's consumers ask for,
    /// through the same keys (<see cref="ExternalIdProbe"/>), in two passes either side of typing the page's untyped
    /// deletions (<see cref="TypeUntypedDeletions"/>, #1066), which this runs on every path: first each object's External
    /// ID under its own Object Type (<see cref="LookupCsoImportStateByExternalId"/>), and a deletion reported without one
    /// under each Object Type holding objects (<see cref="NamesKnownObject"/>); then, where External IDs name one object
    /// across every Object Type, for each object now typed and not found under its own, under the other Object Types
    /// holding objects (<see cref="FindHeldUnderAnotherObjectType"/>), leaving out any key the first pass looked up. Should
    /// a consumer ever ask for something else, the lookup throws rather than answer "no such object"
    /// (<see cref="CsoImportStateLookup"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nothing the run creates is saved before its last page, so the database answers each page as the whole lookup,
    /// loaded before the first page, would have. Loads every object instead, once and for the rest of the run, when the
    /// page shows that is cheaper or the only exact answer (<see cref="ReasonToLoadEveryCsoExternalIdAsync"/>), or when the
    /// Connector read every object in scope, which returns every object JIM holds to be looked up.
    /// </para>
    /// <para>
    /// #2835: the cross-type pass once ran before the deletions were typed, so for each untyped deletion it collected
    /// every other Object Type's key for every Object Type the deletion was not found under: the same keys as the first
    /// pass, sent to the database a second time, and never asked for, since a deletion found under one Object Type is
    /// matched there. With OpenLDAP's schema that was 2 x 94 keys for each deletion.
    /// </para>
    /// </remarks>
    private async Task PrepareCsoExternalIdLookupForPageAsync(ConnectedSystemImportResult page, HashSet<string>? earlierPageKeys)
    {
        if (_csIsEmpty || _connectedSystem.ObjectTypes == null || _csoExternalIdLookup is { HoldsEveryObject: true })
        {
            TypeUntypedDeletions(page, earlierPageKeys);
            RetypeDeletionsOfObjectsHeldUnderAnotherObjectType(page, earlierPageKeys);
            return;
        }

        if (_connectorReadEveryObject == true)
        {
            await LoadEveryCsoExternalIdAsync("the Connector read every object in scope, so every object is looked up");
            TypeUntypedDeletions(page, earlierPageKeys);
            RetypeDeletionsOfObjectsHeldUnderAnotherObjectType(page, earlierPageKeys);
            return;
        }

        using var span = Diagnostics.Sync.StartSpan("LookUpCsoExternalIds").SetTag("pageObjectCount", page.ImportObjects.Count);
        var lookup = CsoImportStateLookup.ForLookedUpKeys(CsoLookupKey.Comparer);
        _csoExternalIdLookup = lookup;
        _objectsLookedUpThisRun += page.ImportObjects.Count;

        try
        {
            var pageLookupInUse = await LookUpCsoExternalIdsAsync(lookup, CollectOwnTypeExternalIdProbes(page), span);
            TypeUntypedDeletions(page, earlierPageKeys);

            if (pageLookupInUse && _connectedSystem.ConnectorDefinition.ExternalIdsUniqueAcrossObjectTypes)
                await LookUpCsoExternalIdsAsync(lookup, CollectCrossTypeExternalIdProbes(page, lookup), span);

            // #2911: after the cross-type pass, which looked up the keys this asks about.
            RetypeDeletionsOfObjectsHeldUnderAnotherObjectType(page, earlierPageKeys);
        }
        finally
        {
            span.SetTag("externalIdCount", lookup.LookedUpKeyCount)
                .SetTag("foundCount", lookup.Count)
                .SetTag("loadedEveryExternalId", _csoExternalIdLookup is { HoldsEveryObject: true });
        }
    }

    /// <summary>
    /// #2705: asks the database for a set of External IDs and records the answer in <paramref name="lookup"/>, or, where
    /// <see cref="ReasonToLoadEveryCsoExternalIdAsync"/> gives a reason, loads every External ID instead.
    /// </summary>
    /// <returns>False when every External ID was loaded instead, so the page's lookup is no longer the one in use.</returns>
    private async Task<bool> LookUpCsoExternalIdsAsync(CsoImportStateLookup lookup, Dictionary<string, CsoExternalIdProbe> probes, OperationSpan span)
    {
        if (probes.Count == 0)
            return true;

        if (await ReasonToLoadEveryCsoExternalIdAsync(probes.Values, span) is { } reason)
        {
            span.SetTag("switchReason", reason);
            await LoadEveryCsoExternalIdAsync(reason);
            return false;
        }

        var found = await _syncRepo.GetCsoImportStateLookupByExternalIdsAsync(_connectedSystem.Id, probes.Values.ToList());
        lookup.Add(probes.Keys, found);
        _externalIdsLookedUpThisRun += probes.Count;
        return true;
    }

    /// <summary>
    /// #2705: why a set of External IDs should be answered by loading every object JIM holds rather than by asking the
    /// database for them, or null when asking is exact and cheaper.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Exactness: ignoring case, the database compares through <c>lower()</c>, which agrees with JIM's own folding only on
    /// keys in ASCII, and on those holding a letter that a character outside ASCII folds to only where the database folds
    /// that character as JIM does (<see cref="CsoLookupKey.CanBeLookedUpInDatabase"/>,
    /// <see cref="CsoLookupKey.DependsOnDatabaseFolding"/>). Anything else would risk reading an object JIM holds as new.
    /// </para>
    /// <para>
    /// Cost (#2835): one load of every object costs about <see cref="MicrosecondsPerObjectLoaded"/> per object JIM held
    /// when the run started, and each External ID looked up page by page about <see cref="MicrosecondsPerExternalIdLookedUp"/>,
    /// so page lookups for more than 30% of the objects held cost more than the load. The run's page lookups are projected:
    /// where the Connector said how many objects it would hand over, from the External IDs per object so far, which
    /// decides on the first page; otherwise as what has been looked up so far, this set included. Once the projection costs
    /// more than one load, the run loads every object for the rest of its pages, so page lookups never cost more than
    /// that one load would. #2705's rule (more than half the objects held) let the 500,000-object leaver spend 5.9 s on
    /// page lookups before its 3.0 s load. Below <see cref="ExternalIdsLookedUpBeforeLoadingEveryOneIsConsidered"/>
    /// projected either way costs a few tens of milliseconds, so the page lookup is kept: a delta of a handful of objects
    /// never loads a large Connected System.
    /// </para>
    /// </remarks>
    private async Task<string?> ReasonToLoadEveryCsoExternalIdAsync(IReadOnlyCollection<CsoExternalIdProbe> probes, OperationSpan span)
    {
        if (probes.Any(probe => !CsoLookupKey.CanBeLookedUpInDatabase(probe.CaseExact, probe.ValueKey)))
            return "an External ID compared ignoring case has characters outside ASCII, which only JIM's own comparison matches exactly";

        if (probes.Any(probe => CsoLookupKey.DependsOnDatabaseFolding(probe.CaseExact, probe.ValueKey)))
        {
            _databaseFoldsCaseLikeIdentifierKey ??= await _syncRepo.DoesDatabaseFoldCaseLikeIdentifierKeyAsync();
            if (_databaseFoldsCaseLikeIdentifierKey == false)
                return "the database does not compare text ignoring case as JIM does, so it cannot be asked for every External ID compared ignoring case";
        }

        var lookedUp = _externalIdsLookedUpThisRun + probes.Count;
        var expected = _connectorExpectedObjectCount is { } stated && stated > _objectsLookedUpThisRun && _objectsLookedUpThisRun > 0 ? stated : (int?)null;
        var projected = expected is { } objects ? (long)Math.Ceiling((double)lookedUp / _objectsLookedUpThisRun * objects) : lookedUp;
        var projectedMs = projected * MicrosecondsPerExternalIdLookedUp / 1_000;
        var wholeLoadMs = _csoCountAtStart * MicrosecondsPerObjectLoaded / 1_000;
        span.SetTag("projectedExternalIdCount", projected)
            .SetTag("projectedLookupCostMs", Math.Round(projectedMs))
            .SetTag("wholeLoadCostMs", Math.Round(wholeLoadMs));

        if (projected <= ExternalIdsLookedUpBeforeLoadingEveryOneIsConsidered || projectedMs <= wholeLoadMs)
            return null;

        return expected is { } expectedObjects
            ? $"the Connector expects {expectedObjects:N0} objects, so this run would look up about {projected:N0} External IDs page by page (about {projectedMs:N0} ms), more than one load of the {_csoCountAtStart:N0} objects JIM holds (about {wholeLoadMs:N0} ms)"
            : $"this run would have looked up {lookedUp:N0} External IDs page by page (about {projectedMs:N0} ms), more than one load of the {_csoCountAtStart:N0} objects JIM holds (about {wholeLoadMs:N0} ms)";
    }

    /// <summary>
    /// #2705: the Object Types whose External ID an import object's could be: the one it arrived as, or, for a deletion the
    /// Connector reported without one where External IDs name one object across every Object Type, each Object Type
    /// holding objects that <see cref="TypeUntypedDeletions"/> could find it under (#2835). Empty for anything the lookup
    /// is never asked about.
    /// </summary>
    private IEnumerable<ConnectedSystemObjectType> ObjectTypesToLookUpUnder(ConnectedSystemImportObject importObject)
    {
        if (!string.IsNullOrEmpty(importObject.ObjectType))
            return ObjectTypesArrivedAs(importObject).Where(HeldObjectsAtStart);

        return importObject.ChangeType == ObjectChangeType.Deleted && _connectedSystem.ConnectorDefinition.ExternalIdsUniqueAcrossObjectTypes
            ? ObjectTypesWithExternalId().Where(HeldObjectsAtStart)
            : [];
    }

    private IEnumerable<ConnectedSystemObjectType> ObjectTypesWithExternalId() =>
        _connectedSystem.ObjectTypes!.Where(t => t.Attributes.Any(a => a.IsExternalId));

    /// <summary>#2705: the Object Type with an External ID that an import object arrived as, if any.</summary>
    private IEnumerable<ConnectedSystemObjectType> ObjectTypesArrivedAs(ConnectedSystemImportObject importObject) =>
        string.IsNullOrEmpty(importObject.ObjectType)
            ? []
            : ObjectTypesWithExternalId().Where(t => t.Name.Equals(importObject.ObjectType, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// #2835: whether an Object Type could hold an object the External ID lookup knows: it held at least one when the run
    /// started (<see cref="_objectTypeIdsHeldAtStart"/>), or the run did not ask. One of no such type is never looked up,
    /// and never asked about, since the answer is already known to be none.
    /// </summary>
    private bool HeldObjectsAtStart(ConnectedSystemObjectType objectType) =>
        _objectTypeIdsHeldAtStart?.Contains(objectType.Id) ?? true;

    /// <summary>
    /// #2705: every External ID the page's objects name under the Object Types they could be
    /// (<see cref="ObjectTypesToLookUpUnder"/>), keyed as the lookup keys them.
    /// </summary>
    private Dictionary<string, CsoExternalIdProbe> CollectOwnTypeExternalIdProbes(ConnectedSystemImportResult page)
    {
        var probes = new Dictionary<string, CsoExternalIdProbe>(CsoLookupKey.Comparer);
        foreach (var importObject in page.ImportObjects)
        {
            foreach (var externalIdAttribute in ObjectTypesToLookUpUnder(importObject).Select(t => t.Attributes.First(a => a.IsExternalId)))
            {
                if (TryExternalIdProbe(importObject, externalIdAttribute, externalIdAttribute) is { } probe)
                    probes.TryAdd(LookupKey(probe), probe);
            }
        }

        return probes;
    }

    /// <summary>
    /// #2705: for each of the page's objects with an Object Type and not found under it, its External ID under every other
    /// Object Type holding objects, as <see cref="FindHeldUnderAnotherObjectType"/> asks for it, leaving out keys the page
    /// has already looked up. In ordinary running that is only the page's new objects. Runs once the page's untyped
    /// deletions are typed (#2835): a deletion still without one is never asked about under another Object Type.
    /// </summary>
    private Dictionary<string, CsoExternalIdProbe> CollectCrossTypeExternalIdProbes(ConnectedSystemImportResult page, CsoImportStateLookup lookup)
    {
        var probes = new Dictionary<string, CsoExternalIdProbe>(CsoLookupKey.Comparer);
        foreach (var importObject in page.ImportObjects)
        {
            foreach (var objectType in ObjectTypesArrivedAs(importObject))
            {
                // Found under its own Object Type exactly as LookupCsoImportStateByExternalId answers: never, for one that
                // held nothing when the run started.
                var externalIdAttribute = objectType.Attributes.First(a => a.IsExternalId);
                if (TryExternalIdProbe(importObject, externalIdAttribute, externalIdAttribute) is not { } own ||
                    (HeldObjectsAtStart(objectType) && lookup.ContainsKey(LookupKey(own))))
                    continue;

                var targetProbes = GetCrossTypeProbeTargets(objectType, externalIdAttribute)
                    .Select(target => TryExternalIdProbe(importObject, externalIdAttribute, target.ExternalIdAttribute))
                    .OfType<CsoExternalIdProbe>()
                    .Select(probe => (Key: LookupKey(probe), Probe: probe))
                    .Where(keyed => !lookup.WasLookedUp(keyed.Key));
                foreach (var (key, probe) in targetProbes)
                    probes.TryAdd(key, probe);
            }
        }

        return probes;
    }

    /// <summary>
    /// #2074: what an object's copy on an earlier page of a Delta Import did, kept until a later page's copy takes its
    /// place. <paramref name="HeldCso"/> is the object JIM holds that it changed, with its status before the change;
    /// <paramref name="CreatedCso"/> is the object it is to create, which a later page cannot otherwise find, because
    /// objects created during an import are saved only after the last page.
    /// </summary>
    private sealed record EarlierPageCopy(
        ActivityRunProfileExecutionItem ExecutionItem,
        ConnectedSystemObject? HeldCso,
        ConnectedSystemObjectStatus HeldStatusBefore,
        ConnectedSystemObject? CreatedCso,
        EarlierPageCopyCount CountedAs);

    /// <summary>#2074: which of the run's figures an earlier page's copy was counted in.</summary>
    private enum EarlierPageCopyCount { Creation, Update, Unchanged, Deletion }

    /// <summary>
    /// #2089: a delete the Connector reported that this run marked <paramref name="Cso"/> deleted for, with its status and
    /// last-updated time before, so the delete can be withheld after the last page as though it had never been applied.
    /// </summary>
    private sealed record ConnectorReportedDelete(
        ActivityRunProfileExecutionItem ExecutionItem,
        ConnectedSystemObject Cso,
        ConnectedSystemObjectStatus StatusBefore,
        DateTime? LastUpdatedBefore);

    /// <summary>
    /// Run Profile Safeguards on a Delta Import (#2089): once every page has been read, and before anything is saved,
    /// decides whether the deletes the Connector reported are within the Run Profile's
    /// <see cref="ConnectedSystemRunProfile.MaxDetectedDeletions"/> and
    /// <see cref="ConnectedSystemRunProfile.MaxDetectedDeletionsPercent"/> limits. The count is the Connected System
    /// Objects those deletes newly mark as deleted, across every page; replays for objects already deleted, deletes of
    /// objects JIM does not hold, and deletes a later page superseded are never among them. Within the limits every
    /// delete stands; over either, none does, as a Full Import's deletion detection decides (#1618). Creates and
    /// updates are unaffected either way.
    /// </summary>
    /// <returns>True when the deletes were withheld, so the run must keep the watermark it started with.</returns>
    private async Task<bool> WithholdConnectorReportedDeletesOverTheLimitsAsync(ICollection<ConnectedSystemObject> connectedSystemObjectsToBeUpdated)
    {
        var count = _connectorReportedDeletes.Count;
        var maxCount = _connectedSystemRunProfile.MaxDetectedDeletions;
        var maxPercent = _connectedSystemRunProfile.MaxDetectedDeletionsPercent;

        _activity.DetectedDeletionsWithheld = 0;
        if (count == 0 || (maxCount == null && maxPercent == null))
            return false;

        // The base is the one a Full Import's percentage uses: the Connected System Objects in the Run Profile's scope
        // that are not already Obsolete, counted as the run started, before it saved anything.
        var existingCsoCount = await GetDeletionLimitBaseAsync(_connectedSystemRunProfile.Partition?.Id);

        var countLimitExceeded = maxCount.HasValue && count > maxCount.Value;
        var percentLimitExceeded = maxPercent.HasValue && ShareThreshold.Exceeds(count, existingCsoCount, maxPercent.Value);
        if (!countLimitExceeded && !percentLimitExceeded)
            return false;

        // Withheld: each object is put back exactly as JIM held it, with no execution item and so no DeletionDetected
        // outcome. Nothing has been saved yet, so nothing else needs undoing.
        foreach (var delete in _connectorReportedDeletes)
        {
            delete.Cso.Status = delete.StatusBefore;
            delete.Cso.LastUpdated = delete.LastUpdatedBefore;
            connectedSystemObjectsToBeUpdated.Remove(delete.Cso);
            _csoIdsQueuedForUpdate.Remove(delete.Cso.Id);
            _activityRunProfileExecutionItems.Remove(delete.ExecutionItem);
        }

        _connectorReportedDeletes.Clear();
        _connectorReportedDeletionCount -= count;
        _withheldDeletionCount = count;
        _activity.DetectedDeletionsWithheld = count;

        ActivityMessage.AddWarning(_activity, ActivityMessage.WithheldConnectorReportedDeletes(count, existingCsoCount, maxCount, maxPercent));

        Log.Warning("WithholdConnectorReportedDeletesOverTheLimitsAsync: Delta Import deletes withheld. The Connector reported {Count} deletes of the {ExistingCsoCount} Connected System Objects in scope, above the Run Profile's limit(s) (MaxDetectedDeletions={MaxCount}, MaxDetectedDeletionsPercent={MaxPercent}). None were marked as deleted, and the watermark is kept so the next Delta Import reads them again.",
            count, existingCsoCount, maxCount, maxPercent);
        return true;
    }

    /// <summary>
    /// #2074: undoes what an object's copy on an earlier page of this Delta Import did, so the later copy now being
    /// processed takes its place as though the earlier one had never been read. A change log returns an object's changes
    /// in order, so the later copy is the object as it now stands: a re-insert after a delete, a further update, or a
    /// delete after an insert. The earlier copy's item is withdrawn and it is counted as unchanged; the object JIM holds
    /// is put back as it was, and returned so the later copy is applied to it; an object the earlier copy was to create
    /// is not created.
    /// </summary>
    /// <returns>The object JIM holds that the later copy applies to, or null when the earlier copy changed nothing JIM
    /// holds and the later copy is matched in the ordinary way.</returns>
    private ConnectedSystemObject? SupersedeEarlierPageCopy(string duplicateKey, string externalId,
        ICollection<ConnectedSystemObject> connectedSystemObjectsToBeCreated, ICollection<ConnectedSystemObject> connectedSystemObjectsToBeUpdated)
    {
        // Rejected, or a delete of something JIM does not hold: there is nothing to undo.
        if (!_earlierPageCopies.Remove(duplicateKey, out var earlier))
            return null;

        _activityRunProfileExecutionItems.Remove(earlier.ExecutionItem);
        switch (earlier.CountedAs)
        {
            case EarlierPageCopyCount.Update:
                _updatedObjectCount--;
                _unchangedObjectCount++;
                break;
            case EarlierPageCopyCount.Deletion:
                _connectorReportedDeletionCount--;
                _unchangedObjectCount++;
                _connectorReportedDeletes.RemoveAll(delete => ReferenceEquals(delete.ExecutionItem, earlier.ExecutionItem));
                break;
            case EarlierPageCopyCount.Creation:
                // The created figure is the number of objects left to create, which the removal below lowers.
                _unchangedObjectCount++;
                break;
        }

        if (earlier.CreatedCso != null)
        {
            connectedSystemObjectsToBeCreated.Remove(earlier.CreatedCso);
            _objectTypeChangesCarriedOut.RemoveAll(change => ReferenceEquals(change.Replacement, earlier.CreatedCso));
            Log.Information("ProcessImportObjectsAsync: External ID '{ExternalId}' was returned by an earlier page of this Delta Import as a new object, and again by a later one. " +
                "The later change takes its place; the object is not created from the earlier one.", LogSanitiser.Sanitise(externalId));
            return null;
        }

        var held = earlier.HeldCso!;
        held.Status = earlier.HeldStatusBefore;
        held.PendingAttributeValueAdditions.Clear();
        held.PendingAttributeValueRemovals.Clear();
        connectedSystemObjectsToBeUpdated.Remove(held);
        _csoIdsQueuedForUpdate.Remove(held.Id);
        Log.Information("ProcessImportObjectsAsync: CSO {CsoId} was changed by an earlier page of this Delta Import ({EarlierChange}), and is changed again by a later one. " +
            "The later change takes its place.", held.Id, earlier.CountedAs);
        return held;
    }

    /// <summary>
    /// #2063: the duplicate detection keys this page returns more than once, and those an earlier page already returned,
    /// then adds this page's keys to <paramref name="earlierPageKeys"/> for the pages after it. File-based imports are a
    /// single page and pass no set.
    /// </summary>
    /// <param name="sweepNullValues">False to leave each object's empty values in place, as a page classified ahead of its
    /// processing must (#2521): the keys are the same either way.</param>
    private (HashSet<string> RepeatedOnThisPage, HashSet<string> ReturnedOnAnEarlierPage) FindDuplicateExternalIds(
        IEnumerable<ConnectedSystemImportObject> importObjects, HashSet<string>? earlierPageKeys, bool sweepNullValues = true)
    {
        var pageKeys = importObjects.Select(importObject => GetDuplicateDetectionKey(importObject, sweepNullValues)).OfType<string>().ToList();
        var repeatedOnThisPage = pageKeys
            .GroupBy(key => key, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        if (earlierPageKeys == null)
            return (repeatedOnThisPage, new HashSet<string>(StringComparer.Ordinal));

        var returnedOnAnEarlierPage = pageKeys.Where(earlierPageKeys.Contains).ToHashSet(StringComparer.Ordinal);
        earlierPageKeys.UnionWith(pageKeys);
        return (repeatedOnThisPage, returnedOnAnEarlierPage);
    }

    /// <summary>
    /// #2063: the key duplicate detection files an import object under, worked out as the per-object loop works it out,
    /// or null for an object that loop rejects before duplicate detection (one the Connector could not read, one with a
    /// repeated attribute, one of an unknown Object Type) or that carries no External ID value.
    /// </summary>
    private string? GetDuplicateDetectionKey(ConnectedSystemImportObject importObject) => GetDuplicateDetectionKey(importObject, sweepNullValues: true);

    /// <summary>
    /// As <see cref="GetDuplicateDetectionKey(ConnectedSystemImportObject)"/>; with <paramref name="sweepNullValues"/>
    /// false, the key is worked out as it would be once the object's empty values were swept, leaving them in place.
    /// </summary>
    private string? GetDuplicateDetectionKey(ConnectedSystemImportObject importObject, bool sweepNullValues)
    {
        if (importObject.ErrorType is not null and not ConnectedSystemImportObjectError.NotSet and not ConnectedSystemImportObjectError.AttributeValueError)
            return null;

        if (importObject.Attributes.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            return null;

        var csObjectType = _connectedSystem.ObjectTypes?.SingleOrDefault(q => q.Name.Equals(importObject.ObjectType, StringComparison.OrdinalIgnoreCase));
        var externalIdAttribute = csObjectType?.Attributes.FirstOrDefault(a => a.IsExternalId);
        if (csObjectType == null || externalIdAttribute == null)
            return null;

        if (sweepNullValues)
            RemoveNullImportObjectAttributes(importObject);
        var externalIdImportAttr = importObject.Attributes.SingleOrDefault(a => a.Name.Equals(externalIdAttribute.Name, StringComparison.OrdinalIgnoreCase));
        string? externalIdValue;
        if (externalIdImportAttr == null)
            externalIdValue = null;
        else if (sweepNullValues)
            externalIdValue = GetDuplicateDetectionExternalIdValue(externalIdImportAttr, externalIdAttribute.Type);
        else
            externalIdValue = GetSweptDuplicateDetectionExternalIdValue(externalIdImportAttr, externalIdAttribute.Type);
        return string.IsNullOrEmpty(externalIdValue) ? null : GetDuplicateDetectionKey(csObjectType, externalIdAttribute, externalIdValue);
    }

    /// <summary>
    /// The composite key duplicate detection uses: the same External ID under two Object Types is two keys. Text folds
    /// case unless the External ID attribute is case-exact (#2051), so the sets holding these keys compare ordinally.
    /// </summary>
    private static string GetDuplicateDetectionKey(ConnectedSystemObjectType objectType, ConnectedSystemObjectTypeAttribute externalIdAttribute, string externalIdValue) =>
        $"{objectType.Id}:{(externalIdAttribute.Type == AttributeDataType.Text ? IdentifierKey.For(externalIdValue, externalIdAttribute.CaseExact) : externalIdValue)}";

    /// <summary>
    /// The value <see cref="GetDuplicateDetectionExternalIdValue"/> gives once the attribute's empty values are swept
    /// (<see cref="RemoveNullImportObjectAttributes"/>), worked out without sweeping them: the first text value that is not
    /// empty, and nothing for an attribute the sweep would remove for holding no value at all (#2521).
    /// </summary>
    private static string? GetSweptDuplicateDetectionExternalIdValue(ConnectedSystemImportObjectAttribute attribute, AttributeDataType type)
    {
        var holdsAValue = attribute.HasGuidValues || attribute.HasIntValues || attribute.HasLongValues || attribute.HasDecimalValues ||
                          attribute.HasBoolValues || attribute.HasDateTimeValues ||
                          (attribute.HasStringValues && attribute.StringValues.Any(value => !string.IsNullOrEmpty(value))) ||
                          (attribute.HasByteValues && attribute.ByteValues.Any(value => value != null)) ||
                          (attribute.HasReferenceValues && attribute.ReferenceValues.Any(value => !string.IsNullOrEmpty(value)));
        if (!holdsAValue)
            return null;

        return type == AttributeDataType.Text
            ? (attribute.HasStringValues ? attribute.StringValues.FirstOrDefault(value => !string.IsNullOrEmpty(value)) : null)
            : GetDuplicateDetectionExternalIdValue(attribute, type);
    }

    /// <summary>
    /// The External ID value duplicate detection compares and execution items record, as text for every data type.
    /// </summary>
    private static string? GetDuplicateDetectionExternalIdValue(ConnectedSystemImportObjectAttribute externalIdImportAttribute, AttributeDataType type) =>
        type switch
        {
            AttributeDataType.Text => externalIdImportAttribute.StringValues.FirstOrDefault(),
            AttributeDataType.Number => externalIdImportAttribute.IntValues.FirstOrDefault().ToString(),
            AttributeDataType.LongNumber => externalIdImportAttribute.LongValues.FirstOrDefault().ToString(),
            AttributeDataType.Decimal => ExternalIdValue.ToCanonicalString(externalIdImportAttribute.DecimalValues.FirstOrDefault()),
            AttributeDataType.Guid => externalIdImportAttribute.GuidValues.FirstOrDefault().ToString(),
            _ => null
        };

    /// <summary>
    /// The import object's External ID value in the form the pre-fetched lookup keys carry it (the same form
    /// <c>GetAllCsoImportStateLookupAsync</c> builds for stored values). Throws for an import object whose External
    /// ID attribute is missing, multi-valued or empty, which the per-object loop reports against its own item.
    /// </summary>
    /// <param name="caseExact">Whose case-exact declaration folds a Text value: the External ID attribute's own unless the
    /// caller probes under another Object Type's anchor, which may declare otherwise.</param>
    private static string GetExternalIdLookupValue(ConnectedSystemImportObject connectedSystemImportObject, ConnectedSystemObjectTypeAttribute externalIdAttribute, bool? caseExact = null)
    {
        var importObjectAttribute = connectedSystemImportObject.Attributes.SingleOrDefault(csioa => csioa.Name.Equals(externalIdAttribute.Name, StringComparison.OrdinalIgnoreCase)) ??
                                    throw new MissingExternalIdAttributeException($"The imported object is missing the External Id attribute '{externalIdAttribute.Name}'. It cannot be processed as we will not be able to determine if it's an existing object or not.");

        // Each list is read only when it holds something: reading a list allocates it (#2521).
        if ((importObjectAttribute.HasIntValues && importObjectAttribute.IntValues.Count > 1) ||
            (importObjectAttribute.HasLongValues && importObjectAttribute.LongValues.Count > 1) ||
            (importObjectAttribute.HasDecimalValues && importObjectAttribute.DecimalValues.Count > 1) ||
            (importObjectAttribute.HasStringValues && importObjectAttribute.StringValues.Count > 1) ||
            (importObjectAttribute.HasGuidValues && importObjectAttribute.GuidValues.Count > 1))
            throw new ExternalIdAttributeNotSingleValuedException($"External Id attribute ({externalIdAttribute.Name}) on the imported object has multiple values! The External Id attribute must be single-valued.");

        return externalIdAttribute.Type switch
        {
            AttributeDataType.Text when !importObjectAttribute.HasStringValues =>
                throw new ExternalIdAttributeValueMissingException($"External Id string attribute ({externalIdAttribute.Name}) on the imported object has no value."),
            AttributeDataType.Text => IdentifierKey.For(importObjectAttribute.StringValues[0], caseExact ?? externalIdAttribute.CaseExact),
            AttributeDataType.Number when !importObjectAttribute.HasIntValues =>
                throw new ExternalIdAttributeValueMissingException($"External Id number attribute({externalIdAttribute.Name}) on the imported object has no value."),
            AttributeDataType.Number => importObjectAttribute.IntValues[0].ToString(),
            AttributeDataType.LongNumber when !importObjectAttribute.HasLongValues =>
                throw new ExternalIdAttributeValueMissingException($"External Id long number attribute({externalIdAttribute.Name}) on the imported object has no value."),
            AttributeDataType.LongNumber => importObjectAttribute.LongValues[0].ToString(),
            AttributeDataType.Decimal when !importObjectAttribute.HasDecimalValues =>
                throw new ExternalIdAttributeValueMissingException($"External Id decimal attribute ({externalIdAttribute.Name}) on the imported object has no value."),
            // Canonical, so the key matches the one the repository built for the stored value (#1283).
            AttributeDataType.Decimal => ExternalIdValue.ToCanonicalString(importObjectAttribute.DecimalValues[0]),
            AttributeDataType.Guid when !importObjectAttribute.HasGuidValues =>
                throw new ExternalIdAttributeValueMissingException($"External Id guid attribute ({externalIdAttribute.Name}) on the imported object has no value."),
            AttributeDataType.Guid => importObjectAttribute.GuidValues[0].ToString().ToLowerInvariant(),
            _ => throw new InvalidDataException($"LookupCsoByExternalId: Unsupported Connected System Object Type External Id attribute type: {externalIdAttribute.Type}")
        };
    }

    /// <summary>
    /// #1066: gives each deletion on the page that the Connector reported without an Object Type the type of the object
    /// its External ID names, so that every rule below treats it exactly as a deletion the Connector had typed. The
    /// object is found among those JIM holds, those an earlier page of this run returned, and the page's own typed
    /// objects. A deletion naming no object JIM knows has nothing to retire and leaves the page, as a typed deletion of
    /// an object JIM does not hold is ignored. A Connector whose External IDs can name different objects in different
    /// Object Types cannot have its deletions typed this way, since the value alone does not say which object went;
    /// those, and a deletion whose External ID somehow names objects of more than one type, stay untyped, and the
    /// per-object loop reports them without deleting anything.
    /// </summary>
    private void TypeUntypedDeletions(ConnectedSystemImportResult importResult, HashSet<string>? earlierPageKeys)
    {
        var untyped = importResult.ImportObjects
            .Where(o => o.ChangeType == ObjectChangeType.Deleted && string.IsNullOrEmpty(o.ObjectType))
            .ToList();
        if (untyped.Count == 0 || !_connectedSystem.ConnectorDefinition.ExternalIdsUniqueAcrossObjectTypes || _connectedSystem.ObjectTypes == null)
            return;

        var objectTypes = _connectedSystem.ObjectTypes.Where(t => t.Attributes.Any(a => a.IsExternalId)).ToList();
        var pageKeys = importResult.ImportObjects
            .Where(o => !string.IsNullOrEmpty(o.ObjectType))
            .Select(GetDuplicateDetectionKey)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        foreach (var deletion in untyped)
        {
            var namedTypes = objectTypes.Where(t => NamesKnownObject(deletion, t, earlierPageKeys, pageKeys)).ToList();
            if (namedTypes.Count == 1)
            {
                deletion.ObjectType = namedTypes[0].Name;
            }
            else if (namedTypes.Count == 0)
            {
                importResult.ImportObjects.Remove(deletion);
                _unchangedObjectCount++;
                Log.Debug("TypeUntypedDeletions: The Connector reported a deletion without its Object Type, and JIM knows no object with its External ID. Ignoring.");
            }
        }
    }

    /// <summary>
    /// #2911: gives each deletion on the page whose Object Type names no object JIM knows, but whose External ID names one
    /// it knows under exactly one other Object Type, that other type. A Connector types a deletion from what it last knew
    /// of the object and the current Object Type selection, which can differ from the type JIM holds it under (#2049).
    /// Typed as JIM knows the object, the deletion is that object's under every rule below: a page that also returns the
    /// object under its own type returns it twice, and every copy is rejected (#2063); a later page's deletion takes the
    /// place of an earlier page's change to it (#2074). Kept apart, the two were matched to the one object separately and
    /// queued it for update twice, which failed the run. Only where External IDs name one object across every Object
    /// Type, as for <see cref="TypeUntypedDeletions"/>; the object is found among those JIM holds, those an earlier page of
    /// this run returned, and the page's own objects.
    /// </summary>
    /// <remarks>
    /// Runs once the page's External IDs have been looked up under the other Object Types
    /// (<see cref="CollectCrossTypeExternalIdProbes"/>), which asks for exactly the keys this reads.
    /// </remarks>
    private void RetypeDeletionsOfObjectsHeldUnderAnotherObjectType(ConnectedSystemImportResult page, HashSet<string>? earlierPageKeys)
    {
        if (!_connectedSystem.ConnectorDefinition.ExternalIdsUniqueAcrossObjectTypes || _connectedSystem.ObjectTypes == null)
            return;

        var deletions = page.ImportObjects
            .Where(o => o.ChangeType == ObjectChangeType.Deleted && !string.IsNullOrEmpty(o.ObjectType))
            .ToList();
        if (deletions.Count == 0)
            return;

        var pageKeyCounts = page.ImportObjects
            .Select(GetDuplicateDetectionKey)
            .OfType<string>()
            .GroupBy(key => key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var retypes = deletions
            .Select(deletion => FindObjectTypeDeletionIsKnownUnder(deletion, earlierPageKeys, pageKeyCounts))
            .OfType<DeletionRetype>()
            .ToList();
        foreach (var retype in retypes)
        {
            Log.Information("RetypeDeletionsOfObjectsHeldUnderAnotherObjectType: The Connector reported a deletion of type '{ObjectType}' for an object JIM knows as type '{HeldObjectType}'. The deletion is applied to it.",
                LogSanitiser.Sanitise(retype.Deletion.ObjectType), LogSanitiser.Sanitise(retype.ObjectType.Name));
            retype.Deletion.ObjectType = retype.ObjectType.Name;
            retype.ExternalIdImportAttribute.Name = retype.ExternalIdAttribute.Name;
        }
    }

    /// <summary>#2911: a deletion to give another Object Type, and the External ID attribute it is read by there.</summary>
    private sealed record DeletionRetype(
        ConnectedSystemImportObject Deletion,
        ConnectedSystemImportObjectAttribute ExternalIdImportAttribute,
        ConnectedSystemObjectType ObjectType,
        ConnectedSystemObjectTypeAttribute ExternalIdAttribute);

    /// <summary>
    /// #2911: the one other Object Type a deletion's External ID names a known object under, where its own names none;
    /// null where its own names one, or none or more than one other does.
    /// </summary>
    private DeletionRetype? FindObjectTypeDeletionIsKnownUnder(ConnectedSystemImportObject deletion, HashSet<string>? earlierPageKeys,
        Dictionary<string, int> pageKeyCounts)
    {
        if (ObjectTypesArrivedAs(deletion).FirstOrDefault() is not { } declaredType)
            return null;

        var declaredExternalIdAttribute = declaredType.Attributes.First(a => a.IsExternalId);
        var externalIdImportAttribute = deletion.Attributes.SingleOrDefault(a => a.Name.Equals(declaredExternalIdAttribute.Name, StringComparison.OrdinalIgnoreCase));
        if (externalIdImportAttribute == null)
            return null;

        // Itself counts once among the page's keys under its own type; another object there is a second.
        if (NamesKnownObjectUnder(deletion, declaredType, declaredExternalIdAttribute, declaredExternalIdAttribute, externalIdImportAttribute,
                earlierPageKeys, key => pageKeyCounts.GetValueOrDefault(key) > 1))
            return null;

        var namedTargets = GetCrossTypeProbeTargets(declaredType, declaredExternalIdAttribute)
            .Where(target => NamesKnownObjectUnder(deletion, target.ObjectType, declaredExternalIdAttribute, target.ExternalIdAttribute,
                externalIdImportAttribute, earlierPageKeys, pageKeyCounts.ContainsKey))
            .ToList();
        return namedTargets.Count == 1
            ? new DeletionRetype(deletion, externalIdImportAttribute, namedTargets[0].ObjectType, namedTargets[0].ExternalIdAttribute)
            : null;
    }

    /// <summary>
    /// #2911: whether a deletion's External ID, read through <paramref name="sourceExternalIdAttribute"/> and folded by
    /// <paramref name="targetExternalIdAttribute"/> as the lookup keys it, names an object of <paramref name="objectType"/>
    /// that JIM holds, that an earlier page returned, or that <paramref name="namedOnThisPage"/> says this page returns.
    /// </summary>
    private bool NamesKnownObjectUnder(ConnectedSystemImportObject deletion, ConnectedSystemObjectType objectType,
        ConnectedSystemObjectTypeAttribute sourceExternalIdAttribute, ConnectedSystemObjectTypeAttribute targetExternalIdAttribute,
        ConnectedSystemImportObjectAttribute externalIdImportAttribute, HashSet<string>? earlierPageKeys, Func<string, bool> namedOnThisPage)
    {
        if (!_csIsEmpty && _csoExternalIdLookup != null && HeldObjectsAtStart(objectType) &&
            TryExternalIdProbe(deletion, sourceExternalIdAttribute, targetExternalIdAttribute) is { } probe &&
            _csoExternalIdLookup.ContainsKey(LookupKey(probe)))
            return true;

        var value = GetDuplicateDetectionExternalIdValue(externalIdImportAttribute, targetExternalIdAttribute.Type);
        if (string.IsNullOrEmpty(value))
            return false;

        var key = GetDuplicateDetectionKey(objectType, targetExternalIdAttribute, value);
        return namedOnThisPage(key) || earlierPageKeys?.Contains(key) == true;
    }

    /// <summary>
    /// #1066: whether a deletion's External ID, read as <paramref name="objectType"/>'s, names an object JIM holds of
    /// that type, or one an earlier page or this page returned as that type.
    /// </summary>
    private bool NamesKnownObject(ConnectedSystemImportObject deletion, ConnectedSystemObjectType objectType, HashSet<string>? earlierPageKeys, HashSet<string> pageKeys)
    {
        var externalIdAttribute = objectType.Attributes.First(a => a.IsExternalId);
        var externalIdImportAttribute = deletion.Attributes.SingleOrDefault(a => a.Name.Equals(externalIdAttribute.Name, StringComparison.OrdinalIgnoreCase));
        if (externalIdImportAttribute == null)
            return false;

        try
        {
            if (!_csIsEmpty && _csoExternalIdLookup != null)
            {
                // The key is built whatever the Object Type, so a value that cannot be an External ID names nothing of it
                // (below). #2835: one of an Object Type that held nothing when the run started was never looked up, and
                // names nothing JIM holds.
                var lookupKey = LookupKey(ExternalIdProbe(deletion, externalIdAttribute, externalIdAttribute));
                if (HeldObjectsAtStart(objectType) && _csoExternalIdLookup.ContainsKey(lookupKey))
                    return true;
            }
        }
        catch (Exception ex) when (ex is ExternalIdAttributeNotSingleValuedException or ExternalIdAttributeValueMissingException or InvalidDataException)
        {
            // A value that cannot be an External ID of this type names nothing of it.
            return false;
        }

        var value = GetDuplicateDetectionExternalIdValue(externalIdImportAttribute, externalIdAttribute.Type);
        if (string.IsNullOrEmpty(value))
            return false;

        var key = GetDuplicateDetectionKey(objectType, externalIdAttribute, value);
        return pageKeys.Contains(key) || earlierPageKeys?.Contains(key) == true;
    }

    /// <summary>
    /// #2049: the Connected System Object JIM holds under another Object Type with this import object's External ID,
    /// or null when there is none, or when the Connector does not vouch that an External ID names one object across
    /// every Object Type.
    /// </summary>
    /// <remarks>
    /// JIM recognises an object by its External ID within one Object Type, so an object whose type changed in the
    /// Connected System arrives looking like a new object of its new type. Where External IDs are unique across the
    /// whole Connected System (a directory's objectGUID or entryUUID) the same value under another type can only be
    /// the same object. Where they are not (a SQL view sharing its table's keys) it is a different object, which is
    /// why the Connector has to say so. Only called for an object with no match under its own type, which in
    /// ordinary running is only a genuinely new object, so the probe costs nothing on the objects JIM already knows.
    /// </remarks>
    private HeldUnderAnotherObjectType? FindHeldUnderAnotherObjectType(ConnectedSystemImportObject importObject, ConnectedSystemObjectType objectType)
    {
        if (_csIsEmpty || _csoExternalIdLookup == null || !_connectedSystem.ConnectorDefinition.ExternalIdsUniqueAcrossObjectTypes)
            return null;

        var lookup = _csoExternalIdLookup;
        var externalIdAttribute = objectType.Attributes.First(a => a.IsExternalId);
        // Folded by each target's own anchor, which is the declaration the held object's key was built under.
        var matches = GetCrossTypeProbeTargets(objectType, externalIdAttribute)
            .Select(target => lookup.TryGetValue(LookupKey(ExternalIdProbe(importObject, externalIdAttribute, target.ExternalIdAttribute)), out var entry)
                ? new HeldObject(entry, target.ObjectType)
                : null)
            .OfType<HeldObject>()
            .ToList();

        return matches.Count > 0 ? new HeldUnderAnotherObjectType(matches) : null;
    }

    /// <summary>
    /// #2049: whether this run carries out an Object Type change rather than refusing it. Only a Full Import can: it
    /// is the run that returns every object, so it is the run whose deletion detection retires the held object.
    /// </summary>
    private bool ObjectTypeChangesAllowed =>
        _connectedSystemRunProfile.RunType == ConnectedSystemRunType.FullImport && _connectedSystemRunProfile.AllowObjectTypeChanges;

    /// <summary>
    /// #2049: records an Object Type change this run will not carry out, and protects the held object from deletion
    /// detection: the import did return it, just not under the type JIM holds it as.
    /// </summary>
    private void RefuseObjectTypeChange(ActivityRunProfileExecutionItem activityRunProfileExecutionItem, HeldUnderAnotherObjectType held, ConnectedSystemObjectType arrivingObjectType)
    {
        _csoIdsHeldUnderAnotherObjectType.UnionWith(held.CsoIds);
        _objectTypeChangesRefusedCount++;

        var primary = held.Primary;
        var heldTypeName = primary.ObjectType.Name;
        var arrivingTypeName = arrivingObjectType.Name;

        // An object an earlier import already marked obsolete is disconnected by the next synchronisation whatever this
        // run does, so saying nothing is deprovisioned would be untrue for it.

        activityRunProfileExecutionItem.ObjectTypeSnapshot = arrivingTypeName;
        activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ObjectTypeChanged;
        activityRunProfileExecutionItem.ErrorMessageDetail = ActivityMessage.ImportObjectTypeChangeRefused(
            heldTypeName, arrivingTypeName, activityRunProfileExecutionItem.ExternalIdSnapshot, primary.Entry.Status == ConnectedSystemObjectStatus.Obsolete);

        Log.Warning("ProcessImportObjectsAsync: Object with External ID '{ExternalId}' is held as CSO {CsoId} of type '{HeldObjectType}' but arrived as type '{ObjectType}'. Refusing the Object Type change and keeping the held object.",
            LogSanitiser.Sanitise(activityRunProfileExecutionItem.ExternalIdSnapshot), primary.Entry.CsoId,
            LogSanitiser.Sanitise(heldTypeName), LogSanitiser.Sanitise(arrivingTypeName));
    }

    /// <summary>
    /// #2049: every other Object Type's External ID attribute of the same data type, which is what an External ID
    /// value unique across the Connected System is held under. Deselected types are included: their objects stay in
    /// JIM until deletion detection retires them, and a type change is exactly what can bring one back.
    /// </summary>
    private List<(ConnectedSystemObjectType ObjectType, ConnectedSystemObjectTypeAttribute ExternalIdAttribute)> GetCrossTypeProbeTargets(
        ConnectedSystemObjectType objectType, ConnectedSystemObjectTypeAttribute externalIdAttribute)
    {
        if (_crossTypeProbeTargets.TryGetValue(objectType.Id, out var targets))
            return targets;

        // #2835: on a Delta Import, only the Object Types holding objects when the run started (HeldObjectsAtStart): no
        // other can be holding this one.
        targets = (_connectedSystem.ObjectTypes ?? [])
            .Where(other => other.Id != objectType.Id && HeldObjectsAtStart(other))
            .SelectMany(other => other.Attributes
                .Where(attribute => attribute.IsExternalId && attribute.Type == externalIdAttribute.Type)
                .Select(attribute => (ObjectType: other, ExternalIdAttribute: attribute)))
            .ToList();

        _crossTypeProbeTargets[objectType.Id] = targets;
        return targets;
    }

    /// <summary>
    /// Hydration phase: Looks up the full CSO entity graph from the page's pre-fetched hydration
    /// dictionary (see <see cref="HydrateCsoPageAsync"/>), which was populated with all includes needed
    /// for attribute diffing during import processing via a small number of batch queries (#988).
    /// Falls back to secondary external ID lookup for PendingProvisioning CSOs not found in the dictionary.
    /// </summary>
    private async Task<ConnectedSystemObject?> HydrateCsoAsync(
        Guid? csoId,
        ConnectedSystemImportObject connectedSystemImportObject,
        ConnectedSystemObjectType connectedSystemObjectType,
        IReadOnlyDictionary<Guid, ConnectedSystemObject> hydratedCsoPage,
        CsoHydrationPageResult hydrationResult)
    {
        // A first-ever import (_csIsEmpty) has no existing CSO at all, so no Pending Provisioning
        // CSO can exist for the secondary lookup below to confirm: every CSO this run creates starts
        // life as Normal, and the fallback only ever returns a Pending Provisioning match. Skip it
        // entirely rather than issuing a per-object database round trip that can only ever come back
        // empty (measured: 100,050 such queries, all returning nothing, on a 100,000-object first import).
        if (_csIsEmpty)
            return null;

        // If lookup found a match, retrieve the full entity from the page's pre-fetched hydration dictionary
        if (csoId.HasValue)
        {
            if (hydratedCsoPage.TryGetValue(csoId.Value, out var cso))
                return cso;

            // Cache had the ID but the CSO no longer exists (deleted between pre-fetch and hydrate).
            // Fall through to secondary external ID check.
            Log.Warning("HydrateCsoAsync: Pre-fetch dictionary contained CSO {CsoId} but it was not found in the database. Possible concurrent deletion. Falling through to secondary lookup.",
                csoId.Value);
        }

        // No match by primary external ID (or CSO was deleted). The page's batch prefetch
        // (HydrateCsoPageAsync) already resolved the secondary lookup for every Text-secondary-id
        // candidate with no primary match, one query per object type per page instead of one query
        // per object; consult it before falling back to the single-object query below.
        if (hydrationResult.SecondaryMatches.TryGetValue(connectedSystemImportObject, out var secondaryMatchCsoId))
        {
            if (!secondaryMatchCsoId.HasValue)
                return null;

            if (hydratedCsoPage.TryGetValue(secondaryMatchCsoId.Value, out var secondaryCsoFromPage))
                return secondaryCsoFromPage;

            // Batch-resolved but concurrently deleted before hydration. Fall through to the
            // per-object query below for up-to-date state, mirroring the primary-match fallthrough above.
            Log.Warning("HydrateCsoAsync: Batch secondary lookup matched CSO {CsoId} but it was not found in the database. Possible concurrent deletion. Falling through to the per-object secondary lookup.",
                secondaryMatchCsoId.Value);
        }

        // Reached only when the page batch could not resolve this value itself (no secondary
        // external id attribute, a non-Text secondary id, or more than one CSO sharing the value -
        // left for SingleOrDefaultAsync to throw on, as before). This is a per-object query but
        // PendingProvisioning CSOs are rare (only exist during the narrow window between
        // provisioning evaluation and confirming import).
        var secondaryExternalIdAttribute = connectedSystemObjectType.Attributes.FirstOrDefault(a => a.IsSecondaryExternalId);
        if (secondaryExternalIdAttribute == null)
            return null;

        var secondaryIdImportAttr = connectedSystemImportObject.Attributes.SingleOrDefault(
            csioa => csioa.Name.Equals(secondaryExternalIdAttribute.Name, StringComparison.OrdinalIgnoreCase));
        if (secondaryIdImportAttr == null)
            return null;

        var secondaryCso = secondaryExternalIdAttribute.Type switch
        {
            AttributeDataType.Text when secondaryIdImportAttr.StringValues.Count > 0 =>
                await _syncRepo.GetConnectedSystemObjectBySecondaryExternalIdAsync(
                    _connectedSystem.Id, connectedSystemObjectType.Id, secondaryIdImportAttr.StringValues[0]),
            _ => null
        };

        // Only return PendingProvisioning CSOs - if it's already Normal, the primary ID lookup should have found it
        if (secondaryCso != null && secondaryCso.Status == ConnectedSystemObjectStatus.PendingProvisioning)
        {
            Log.Information("HydrateCsoAsync: Found PendingProvisioning CSO {CsoId} by secondary external ID '{SecondaryId}'. This confirms a provisioned object.",
                secondaryCso.Id, LogSanitiser.Sanitise(secondaryIdImportAttr.StringValues[0]));
            return secondaryCso;
        }

        return null;
    }

    /// <summary>
    /// Combined Lookup + Hydrate: finds a matching CSO for an imported object.
    /// Phase 1 (Lookup): O(1) dictionary lookup using the pre-fetched external ID mappings.
    /// Phase 2 (Hydrate): Looks up the full CSO entity graph from the page's pre-fetched hydration
    /// dictionary (batch-loaded once per page, see <see cref="HydrateCsoPageAsync"/>) for attribute diffing.
    /// This replaces the previous per-object attribute-value-based search queries (#440) and,
    /// subsequently, the per-object hydration query that remained after that fix (#988).
    /// </summary>
    private async Task<ConnectedSystemObject?> TryAndFindMatchingConnectedSystemObjectAsync(
        ConnectedSystemImportObject connectedSystemImportObject,
        ConnectedSystemObjectType connectedSystemObjectType,
        IReadOnlyDictionary<Guid, ConnectedSystemObject> hydratedCsoPage,
        CsoHydrationPageResult hydrationResult)
    {
        var csoId = LookupCsoByExternalId(connectedSystemImportObject, connectedSystemObjectType);
        return await HydrateCsoAsync(csoId, connectedSystemImportObject, connectedSystemObjectType, hydratedCsoPage, hydrationResult);
    }

    // partitionId is the Partition to record for the new object (#2723): see PartitionIdToRecord.
    private ConnectedSystemObject? CreateConnectedSystemObjectFromImportObject(ConnectedSystemImportObject connectedSystemImportObject, ConnectedSystemObjectType connectedSystemObjectType, ActivityRunProfileExecutionItem activityRunProfileExecutionItem, int? partitionId)
    {
        var stopwatch = Stopwatch.StartNew();

        // Defensively deduplicate imported attribute values before processing
        // This prevents corrupt source data from creating CSOs with duplicate values
        // Use a temporary identifier for logging since we haven't created the CSO yet
        // Read through the Has properties, so naming the object allocates no list it does not hold (#2521).
        var externalIdImportAttribute = connectedSystemImportObject.Attributes
            .FirstOrDefault(a => connectedSystemObjectType.Attributes.Any(csa => csa.IsExternalId && csa.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase)));
        var tempExternalId = externalIdImportAttribute == null
            ? null
            : (externalIdImportAttribute.HasStringValues ? externalIdImportAttribute.StringValues[0] : null)
              ?? (externalIdImportAttribute.HasGuidValues ? externalIdImportAttribute.GuidValues[0] : Guid.Empty).ToString();
        DeduplicateImportObjectAttributes(connectedSystemImportObject, tempExternalId);

        // new object - create Connected System Object using data from an import object
        var connectedSystemObject = new ConnectedSystemObject
        {
            ConnectedSystem = _connectedSystem,
            ConnectedSystemId = _connectedSystem.Id,
            ExternalIdAttributeId = connectedSystemObjectType.Attributes.First(a => a.IsExternalId).Id,
            Type = connectedSystemObjectType,
            TypeId = connectedSystemObjectType.Id,
            PartitionId = partitionId
        };

        // not every system uses a secondary external id attribute, but some do, i.e. LDAP
        var secondaryExternalIdAttribute = connectedSystemObjectType.Attributes.FirstOrDefault(a => a.IsSecondaryExternalId);
        if (secondaryExternalIdAttribute != null)
            connectedSystemObject.SecondaryExternalIdAttributeId = secondaryExternalIdAttribute.Id;

        var csoIsInvalid = false;
        foreach (var importObjectAttribute in connectedSystemImportObject.Attributes)
        {
            // find the Connected System schema attribute that has the same name
            var csAttribute = connectedSystemObjectType.Attributes.SingleOrDefault(q => q.Name.Equals(importObjectAttribute.Name, StringComparison.OrdinalIgnoreCase));
            if (csAttribute == null)
            {
                // unexpected import attribute!
                Log.Error("CreateConnectedSystemObjectFromImportObject: UnexpectedAttribute error - attribute '{AttributeName}' not found in schema for object type '{ObjectType}'. Available schema attributes: {AvailableAttributes}. RPEI ID: {RpeiId}",
                    importObjectAttribute.Name,
                    connectedSystemObjectType.Name,
                    string.Join(", ", connectedSystemObjectType.Attributes.Select(a => a.Name)),
                    activityRunProfileExecutionItem.Id);

                activityRunProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.UnexpectedAttribute;
                ActivityMessage.SetError(activityRunProfileExecutionItem, ActivityMessage.Create(nameof(ActivityMessages.ImportUnexpectedAttribute), importObjectAttribute.Name));
                csoIsInvalid = true;

                Log.Error("CreateConnectedSystemObjectFromImportObject: Set ErrorType={ErrorType}, ErrorMessage={ErrorMessage} on RPEI {RpeiId}",
                    activityRunProfileExecutionItem.ErrorType,
                    activityRunProfileExecutionItem.ErrorMessage,
                    activityRunProfileExecutionItem.Id);
                break;
            }

            // assign the attribute value(s)
            // remember, JIM requires an attribute value object for each Connected System attribute value, i.e. everything's multi-valued capable
            switch (csAttribute.Type)
            {
                case AttributeDataType.Text:
                    foreach (var importObjectAttributeStringValue in importObjectAttribute.StringValues)
                    {
                        connectedSystemObject.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                        {
                            Attribute = csAttribute,
                            AttributeId = csAttribute.Id,
                            StringValue = importObjectAttributeStringValue,
                            ConnectedSystemObject = connectedSystemObject
                        });
                    }
                    break;
                case AttributeDataType.Number:
                    foreach (var importObjectAttributeIntValue in importObjectAttribute.IntValues)
                    {
                        connectedSystemObject.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                        {
                            Attribute = csAttribute,
                            AttributeId = csAttribute.Id,
                            IntValue = importObjectAttributeIntValue,
                            ConnectedSystemObject = connectedSystemObject
                        });
                    }
                    break;
                case AttributeDataType.LongNumber:
                    foreach (var importObjectAttributeLongValue in importObjectAttribute.LongValues)
                    {
                        connectedSystemObject.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                        {
                            Attribute = csAttribute,
                            AttributeId = csAttribute.Id,
                            LongValue = importObjectAttributeLongValue,
                            ConnectedSystemObject = connectedSystemObject
                        });
                    }
                    break;
                case AttributeDataType.Decimal:
                    foreach (var importObjectAttributeDecimalValue in importObjectAttribute.DecimalValues)
                    {
                        connectedSystemObject.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                        {
                            Attribute = csAttribute,
                            AttributeId = csAttribute.Id,
                            DecimalValue = importObjectAttributeDecimalValue,
                            ConnectedSystemObject = connectedSystemObject
                        });
                    }
                    break;
                case AttributeDataType.Binary:
                    foreach (var importObjectAttributeByteValue in importObjectAttribute.ByteValues)
                    {
                        connectedSystemObject.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                        {
                            Attribute = csAttribute,
                            AttributeId = csAttribute.Id,
                            ByteValue = importObjectAttributeByteValue,
                            ConnectedSystemObject = connectedSystemObject
                        });
                    }
                    break;
                case AttributeDataType.Guid:
                    foreach (var importObjectAttributeGuidValue in importObjectAttribute.GuidValues)
                    {
                        connectedSystemObject.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                        {
                            Attribute = csAttribute,
                            AttributeId = csAttribute.Id,
                            GuidValue = importObjectAttributeGuidValue,
                            ConnectedSystemObject = connectedSystemObject
                        });
                    }
                    break;
                case AttributeDataType.DateTime:
                    // One row per value (#2153), never a row that holds nothing. The values are canonical and distinct:
                    // the import normaliser saw to both before the page was hydrated.
                    if (importObjectAttribute.HasDateTimeValues)
                    {
                        foreach (var importObjectAttributeDateTimeValue in importObjectAttribute.DateTimeValues)
                        {
                            connectedSystemObject.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                            {
                                Attribute = csAttribute,
                                AttributeId = csAttribute.Id,
                                DateTimeValue = importObjectAttributeDateTimeValue,
                                ConnectedSystemObject = connectedSystemObject
                            });
                        }
                    }
                    break;
                case AttributeDataType.Boolean:
                    if (importObjectAttribute.HasBoolValues)
                    {
                        foreach (var importObjectAttributeBoolValue in importObjectAttribute.BoolValues)
                        {
                            connectedSystemObject.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                            {
                                Attribute = csAttribute,
                                AttributeId = csAttribute.Id,
                                BoolValue = importObjectAttributeBoolValue,
                                ConnectedSystemObject = connectedSystemObject
                            });
                        }
                    }
                    break;
                case AttributeDataType.Reference:
                    foreach (var importObjectAttributeReferenceValue in importObjectAttribute.ReferenceValues)
                    {
                        connectedSystemObject.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                        {
                            Attribute = csAttribute,
                            AttributeId = csAttribute.Id,
                            UnresolvedReferenceValue = importObjectAttributeReferenceValue,
                            ConnectedSystemObject = connectedSystemObject
                        });
                    }
                    break;
                case AttributeDataType.NotSet:
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        if (csoIsInvalid)
        {
            Log.Error("CreateConnectedSystemObjectFromImportObject: Returning null because csoIsInvalid=true. RPEI {RpeiId} has ErrorType={ErrorType}, ErrorMessage={ErrorMessage}",
                activityRunProfileExecutionItem.Id,
                activityRunProfileExecutionItem.ErrorType,
                activityRunProfileExecutionItem.ErrorMessage);
            return null;
        }

        // now associate the cso with the activityRunProfileExecutionItem
        activityRunProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;

        stopwatch.Stop();
        Log.Debug($"CreateConnectedSystemObjectFromImportObject: completed for {connectedSystemObject.Type.Name} ExtId: '{LogSanitiser.Sanitise(connectedSystemObject.ExternalIdAttributeValue?.ToString())}', SecExtId: '{LogSanitiser.Sanitise(connectedSystemObject.SecondaryExternalIdAttributeValue?.ToString())}' in {stopwatch.Elapsed}");

        return connectedSystemObject;
    }

    private static void UpdateConnectedSystemObjectFromImportObject(ConnectedSystemImportObject connectedSystemImportObject, ConnectedSystemObject connectedSystemObject, ConnectedSystemObjectType connectedSystemObjectType, ActivityRunProfileExecutionItem activityRunProfileExecutionItem, IReadOnlyDictionary<Guid, string>? referenceExternalIdLookup = null)
    {
        // Defensively deduplicate imported attribute values before processing
        // This prevents corrupt source data from propagating duplicates to the CSO
        var csoExternalId = connectedSystemObject.ExternalIdAttributeValue?.StringValue
                         ?? connectedSystemObject.ExternalIdAttributeValue?.GuidValue?.ToString();
        DeduplicateImportObjectAttributes(connectedSystemImportObject, csoExternalId);

        // #2817: an attribute loaded in part is compared only with the answer it was loaded by, and only for the values that
        // answer was given about; anything else would read a value not loaded as one the object does not hold. Checked before
        // anything is staged, so a refusal stages nothing.
        var partiallyLoaded = ImportAnswersOf(connectedSystemObject);
        if (partiallyLoaded is { Count: > 0 })
            EnsureAnswersStandForThisComparison(connectedSystemImportObject, connectedSystemObject, connectedSystemObjectType, partiallyLoaded);

        // process known attributes (potential updates)
        // need to work with the fact that we have individual objects for multivalued attribute values.
        // An attribute the Connector found an unreadable value on is passed over (#2066): the source holds a value JIM
        // could not read, which is not the same as holding none, so the stored values stay exactly as they were.
        var unreadableAttributeNames = UnreadableAttributeNames(connectedSystemImportObject);
        RemoveValuesHeldUnderAnotherDataType(connectedSystemImportObject, connectedSystemObject, connectedSystemObjectType, unreadableAttributeNames);
        foreach (var csoAttributeName in connectedSystemObjectType.Attributes.Select(a => a.Name).Where(name => !unreadableAttributeNames.Contains(name)))
        {
            // is there a matching attribute in the import object?
            var importedAttribute = connectedSystemImportObject.Attributes.SingleOrDefault(q => q.Name.Equals(csoAttributeName, StringComparison.OrdinalIgnoreCase));
            if (importedAttribute != null)
            {
                // work out what data type this attribute is and get the matching imported object attribute
                var csoAttribute = connectedSystemObject.Type.Attributes.Single(a => a.Name.Equals(csoAttributeName, StringComparison.OrdinalIgnoreCase));
                var importedObjectAttributeList = connectedSystemImportObject.Attributes.Where(a => a.Name.Equals(csoAttributeName, StringComparison.OrdinalIgnoreCase)).ToList();
                var importedObjectAttribute = importedObjectAttributeList[0];

                // process attribute additions and removals...
                switch (csoAttribute.Type)
                {
                    case AttributeDataType.Text:
                    {
                        // Value sets built once per attribute (#988): replaces nested O(cso*import)
                        // List.Any() scans with O(1) average-case set membership tests. Comparison
                        // stays case-SENSITIVE Ordinal, exactly matching the original string.Equals(sv).
                        var csoStringAttrValues = connectedSystemObject.AttributeValues
                            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == csoAttribute.Id && av.StringValue != null)
                            .ToList();
                        var importStringSet = new HashSet<string>(importedObjectAttribute.StringValues, StringComparer.Ordinal);

                        // find values on the cso of type string that aren't on the imported object and remove them first
                        var missingStringAttributeValues = csoStringAttrValues.Where(av => !importStringSet.Contains(av.StringValue!)).ToList();
                        connectedSystemObject.PendingAttributeValueRemovals.AddRange(missingStringAttributeValues);

                        // find imported values of type string that aren't on the cso and add them
                        var csoStringSet = csoStringAttrValues.Select(av => av.StringValue!).ToHashSet(StringComparer.Ordinal);
                        var newStringValues = importedObjectAttribute.StringValues.Where(sv => !csoStringSet.Contains(sv)).ToList();
                        foreach (var newStringValue in newStringValues)
                            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, StringValue = newStringValue });
                        break;
                    }

                    case AttributeDataType.Number:
                    {
                        var csoIntAttrValues = connectedSystemObject.AttributeValues
                            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == csoAttribute.Id && av.IntValue != null)
                            .ToList();
                        var importIntSet = new HashSet<int>(importedObjectAttribute.IntValues);

                        // find values on the cso of type int that aren't on the imported object and remove them first
                        var missingIntAttributeValues = csoIntAttrValues.Where(av => !importIntSet.Contains(av.IntValue!.Value)).ToList();
                        connectedSystemObject.PendingAttributeValueRemovals.AddRange(missingIntAttributeValues);

                        // find imported values of type int that aren't on the cso and add them
                        var csoIntSet = csoIntAttrValues.Select(av => av.IntValue!.Value).ToHashSet();
                        var newIntValues = importedObjectAttribute.IntValues.Where(sv => !csoIntSet.Contains(sv)).ToList();
                        foreach (var newIntValue in newIntValues)
                            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, IntValue = newIntValue });
                        break;
                    }

                    case AttributeDataType.LongNumber:
                    {
                        var csoLongAttrValues = connectedSystemObject.AttributeValues
                            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == csoAttribute.Id && av.LongValue != null)
                            .ToList();
                        var importLongSet = new HashSet<long>(importedObjectAttribute.LongValues);

                        // find values on the cso of type long that aren't on the imported object and remove them first
                        var missingLongAttributeValues = csoLongAttrValues.Where(av => !importLongSet.Contains(av.LongValue!.Value)).ToList();
                        connectedSystemObject.PendingAttributeValueRemovals.AddRange(missingLongAttributeValues);

                        // find imported values of type long that aren't on the cso and add them
                        var csoLongSet = csoLongAttrValues.Select(av => av.LongValue!.Value).ToHashSet();
                        var newLongValues = importedObjectAttribute.LongValues.Where(sv => !csoLongSet.Contains(sv)).ToList();
                        foreach (var newLongValue in newLongValues)
                            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, LongValue = newLongValue });
                        break;
                    }

                    case AttributeDataType.Decimal:
                    {
                        // HashSet<decimal> hashing and equality are scale-insensitive, so the diff is numeric:
                        // a CSO value of 5.00 against an imported 5.0 is NOT a change.
                        var csoDecimalAttrValues = connectedSystemObject.AttributeValues
                            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == csoAttribute.Id && av.DecimalValue != null)
                            .ToList();
                        var importDecimalSet = new HashSet<decimal>(importedObjectAttribute.DecimalValues);

                        // find values on the cso of type decimal that aren't on the imported object and remove them first
                        var missingDecimalAttributeValues = csoDecimalAttrValues.Where(av => !importDecimalSet.Contains(av.DecimalValue!.Value)).ToList();
                        connectedSystemObject.PendingAttributeValueRemovals.AddRange(missingDecimalAttributeValues);

                        // find imported values of type decimal that aren't on the cso and add them
                        var csoDecimalSet = csoDecimalAttrValues.Select(av => av.DecimalValue!.Value).ToHashSet();
                        var newDecimalValues = importedObjectAttribute.DecimalValues.Where(sv => !csoDecimalSet.Contains(sv)).ToList();
                        foreach (var newDecimalValue in newDecimalValues)
                            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, DecimalValue = newDecimalValue });
                        break;
                    }

                    case AttributeDataType.DateTime:
                    {
                        // A set diff keyed canonically (#2153), over the rows that hold a date. The stored value is the
                        // database's microsecond, read as Kind Local, and the import is canonical, so a value and its
                        // re-imported self are equal, and order is never a change.
                        var importedDateTimes = importedObjectAttribute.DateTimeValues;
                        if (importedDateTimes.Count == 1)
                        {
                            // The single-valued fast path allocates nothing beyond what it stages: one pass keeps the
                            // row holding the imported date and removes every other.
                            var importedKey = DateTimeAttributeValue.Key(importedDateTimes[0]);
                            var held = connectedSystemObject.AttributeValues;
                            var matched = false;
                            for (var v = 0; v < held.Count; v++)
                            {
                                var heldValue = held[v];
                                if ((heldValue.AttributeId != 0 ? heldValue.AttributeId : heldValue.Attribute?.Id) != csoAttribute.Id || heldValue.DateTimeValue is not { } heldDate)
                                    continue;

                                if (!matched && DateTimeAttributeValue.Key(heldDate) == importedKey)
                                    matched = true;
                                else
                                    connectedSystemObject.PendingAttributeValueRemovals.Add(heldValue);
                            }

                            if (!matched)
                                connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, DateTimeValue = importedDateTimes[0] });
                            break;
                        }

                        var csoDateTimeAttrValues = connectedSystemObject.AttributeValues
                            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == csoAttribute.Id && av.DateTimeValue != null)
                            .ToList();
                        var importDateTimeKeys = new HashSet<long>(importedObjectAttribute.DateTimeValues.Count);
                        foreach (var importedDateTime in importedObjectAttribute.DateTimeValues)
                            importDateTimeKeys.Add(DateTimeAttributeValue.Key(importedDateTime));

                        // find values on the cso of type date that aren't on the imported object and remove them first
                        var missingDateTimeAttributeValues = csoDateTimeAttrValues.Where(av => !importDateTimeKeys.Contains(DateTimeAttributeValue.Key(av.DateTimeValue!.Value))).ToList();
                        connectedSystemObject.PendingAttributeValueRemovals.AddRange(missingDateTimeAttributeValues);

                        // find imported dates that aren't on the cso and add them
                        var csoDateTimeKeys = csoDateTimeAttrValues.Select(av => DateTimeAttributeValue.Key(av.DateTimeValue!.Value)).ToHashSet();
                        var newDateTimeValues = importedObjectAttribute.DateTimeValues.Where(dv => csoDateTimeKeys.Add(DateTimeAttributeValue.Key(dv))).ToList();
                        foreach (var newDateTimeValue in newDateTimeValues)
                            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, DateTimeValue = newDateTimeValue });
                        break;
                    }

                    case AttributeDataType.Binary:
                        StageBinaryValueChanges(connectedSystemObject, csoAttribute, importedObjectAttribute.ByteValues);
                        break;

                    case AttributeDataType.Reference:
                        // Reference attribute comparison must handle BOTH:
                        // 1. Unresolved references: UnresolvedReferenceValue contains the raw reference string (e.g., DN)
                        // 2. Resolved references: ReferenceValue points to the resolved CSO, whose secondary/primary
                        //    external ID should be compared against the import string
                        //
                        // Note: Reference values are compared case-sensitively for unresolved refs (to preserve data fidelity)
                        // and case-insensitively for resolved refs (since DNs may have case variations)

                        // Get all existing CSO attribute values for this reference attribute
                        var csoRefAttrValues = connectedSystemObject.AttributeValues
                            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == csoAttribute.Id)
                            .ToList();

                        // Debug logging to diagnose reference comparison
                        Log.Debug("UpdateConnectedSystemObjectFromImportObject: Reference attribute '{AttrName}' for CSO {CsoId}. " +
                            "Existing CSO values: {ExistingCount}, Import values: {ImportCount}",
                            csoAttribute.Name, connectedSystemObject.Id, csoRefAttrValues.Count, importedObjectAttribute.ReferenceValues.Count);

                        // #2817: loaded in part, the attribute holds only the values its answer left undecided; the answer
                        // carries their objects' External IDs, and settles every other value by an exact match.
                        HeldReferenceValueAnswer? heldAnswer = null;
                        partiallyLoaded?.TryGetValue(csoAttribute.Id, out heldAnswer);
                        var lookupForAttribute = heldAnswer == null
                            ? referenceExternalIdLookup
                            : WithAnsweredExternalIds(referenceExternalIdLookup, heldAnswer, csoRefAttrValues);

                        foreach (var existingRef in csoRefAttrValues.Take(3)) // Log first 3 for brevity
                        {
                            var refCsoId = existingRef.ReferenceValueId?.ToString() ?? "(null)";
                            var unresolved = LogSanitiser.Sanitise(existingRef.UnresolvedReferenceValue) ?? "(null)";
                            Log.Debug("  Existing ref: ReferenceValueId={RefCsoId}, UnresolvedRef={Unresolved}",
                                refCsoId, unresolved);
                        }

                        // Helper: Check if an import reference string matches an existing CSO attribute value,
                        // against pre-built sets of the import's reference values (#988) rather than scanning
                        // the import list per CSO value. This handles both unresolved references and resolved
                        // references. Persisted resolved references match via refExtIdLookup (built by
                        // GetReferenceExternalIdsAsync): hydration deliberately does not materialise
                        // ReferenceValue navigations (#917), so the navigation branch below only fires for
                        // values resolved in-memory earlier in this run.
                        static bool CsoValueMatchesAnyImportRef(
                            ConnectedSystemObjectAttributeValue av,
                            IReadOnlyDictionary<Guid, string>? refExtIdLookup,
                            HashSet<string> importRefsOrdinal,
                            HashSet<string> importRefsIgnoreCase)
                        {
                            // Check unresolved reference (case-sensitive to preserve data fidelity)
                            if (av.UnresolvedReferenceValue != null &&
                                importRefsOrdinal.Contains(av.UnresolvedReferenceValue))
                                return true;

                            // Check resolved reference - compare against the referenced CSO's external ID
                            // For LDAP, the secondary external ID is the DN which should match the import string
                            if (av.ReferenceValue != null)
                            {
                                // Prefer secondary external ID (e.g., DN for LDAP) over primary (e.g., objectGUID)
                                var refExternalId = av.ReferenceValue.SecondaryExternalIdAttributeValue?.StringValue
                                                 ?? av.ReferenceValue.ExternalIdAttributeValue?.StringValue;
                                // Use case-insensitive comparison for DNs since case may vary
                                if (refExternalId != null && importRefsIgnoreCase.Contains(refExternalId))
                                    return true;
                            }

                            // Persisted resolved references: match by the referenced CSO's external id
                            // via the pre-loaded SQL dictionary (hydration does not load the navigation)
                            if (av.ReferenceValueId.HasValue &&
                                refExtIdLookup != null &&
                                refExtIdLookup.TryGetValue(av.ReferenceValueId.Value, out var fallbackExternalId) &&
                                importRefsIgnoreCase.Contains(fallbackExternalId))
                                return true;

                            return false;
                        }

                        // Value sets built once per attribute (#988): two comparers mirror the original dual
                        // case-sensitivity exactly (Ordinal for unresolved refs, OrdinalIgnoreCase for resolved
                        // refs via either the in-memory navigation or the persisted lookup dictionary).
                        var importRefsOrdinalSet = new HashSet<string>(importedObjectAttribute.ReferenceValues, StringComparer.Ordinal);
                        var importRefsIgnoreCaseSet = new HashSet<string>(importedObjectAttribute.ReferenceValues, StringComparer.OrdinalIgnoreCase);

                        // Find CSO reference values that aren't in the import - mark for removal
                        var missingReferenceValues = csoRefAttrValues
                            .Where(av => (av.UnresolvedReferenceValue != null || av.ReferenceValue != null || av.ReferenceValueId.HasValue) &&
                                        !CsoValueMatchesAnyImportRef(av, lookupForAttribute, importRefsOrdinalSet, importRefsIgnoreCaseSet))
                            .ToList();
                        connectedSystemObject.PendingAttributeValueRemovals.AddRange(missingReferenceValues);

                        // CSO-side sets built once per attribute, for the reverse (addition) direction:
                        // does any CSO value match a given import reference? Both resolution paths (in-memory
                        // navigation and persisted lookup dictionary) feed the SAME case-insensitive set,
                        // since either one matching is sufficient - exactly as the original || chain allowed.
                        var csoUnresolvedRefSet = csoRefAttrValues
                            .Where(av => av.UnresolvedReferenceValue != null)
                            .Select(av => av.UnresolvedReferenceValue!)
                            .ToHashSet(StringComparer.Ordinal);
                        var csoResolvedRefExternalIdSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var av in csoRefAttrValues)
                        {
                            if (av.ReferenceValue != null)
                            {
                                var navExternalId = av.ReferenceValue.SecondaryExternalIdAttributeValue?.StringValue
                                                 ?? av.ReferenceValue.ExternalIdAttributeValue?.StringValue;
                                if (navExternalId != null)
                                    csoResolvedRefExternalIdSet.Add(navExternalId);
                            }

                            if (av.ReferenceValueId.HasValue &&
                                lookupForAttribute != null &&
                                lookupForAttribute.TryGetValue(av.ReferenceValueId.Value, out var fallbackExternalId))
                                csoResolvedRefExternalIdSet.Add(fallbackExternalId);
                        }

                        // #2817: of the values not loaded, those the database related to an imported value no held value
                        // matched exactly: the only ones that could match it ignoring case through their objects.
                        foreach (var related in heldAnswer?.RelatedValues ?? [])
                        {
                            if (related.UnresolvedReferenceValue != null)
                                csoUnresolvedRefSet.Add(related.UnresolvedReferenceValue);
                            if (related.ReferenceValueId.HasValue && heldAnswer!.ReferencedExternalIds.TryGetValue(related.ReferenceValueId.Value, out var relatedExternalId))
                                csoResolvedRefExternalIdSet.Add(relatedExternalId);
                        }

                        // Find imported reference values that aren't on the CSO - mark for addition
                        // (#2817: an imported value a held value matched exactly is held, loaded or not, so is never added.)
                        var newReferenceValues = importedObjectAttribute.ReferenceValues
                            .Where(importRef => (heldAnswer == null || heldAnswer.UnmatchedIncomingValues.Contains(importRef))
                                                && !csoUnresolvedRefSet.Contains(importRef) && !csoResolvedRefExternalIdSet.Contains(importRef))
                            .ToList();

                        // Resolved references are matched via the SQL dictionary by design (#917):
                        // hydration no longer materialises ReferenceValue navigations, so a null
                        // navigation with a populated ReferenceValueId is the expected shape, not a
                        // materialisation failure. The problem case is a resolved reference the
                        // dictionary has no entry for; that would cause a spurious removal/re-add.
                        // A value whose kept DN matches an imported value exactly is kept without its
                        // External ID, so is no such case (#2986: an attribute its kept DNs settle is left
                        // out of the lookup altogether).
                        if (lookupForAttribute != null)
                        {
                            var unmatchableCount = csoRefAttrValues.Count(av =>
                                av.ReferenceValueId.HasValue &&
                                av.ReferenceValue == null &&
                                !lookupForAttribute.ContainsKey(av.ReferenceValueId.Value) &&
                                (av.UnresolvedReferenceValue == null || !importRefsOrdinalSet.Contains(av.UnresolvedReferenceValue)));
                            if (unmatchableCount > 0)
                            {
                                Log.Warning("UpdateConnectedSystemObjectFromImportObject: {UnmatchableCount} of {TotalCount} resolved reference values " +
                                    "for attribute '{AttrName}' on CSO {CsoId} have no entry in the reference external id dictionary; " +
                                    "they cannot be matched against the import and may be spuriously removed and re-added.",
                                    unmatchableCount, csoRefAttrValues.Count, csoAttribute.Name, connectedSystemObject.Id);
                            }
                        }

                        Log.Debug("UpdateConnectedSystemObjectFromImportObject: Reference comparison result for '{AttrName}': " +
                            "Removals={Removals}, Additions={Additions}",
                            csoAttribute.Name, missingReferenceValues.Count, newReferenceValues.Count);

                        foreach (var newRefValue in newReferenceValues)
                            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, UnresolvedReferenceValue = newRefValue });
                        break;

                    case AttributeDataType.Guid:
                    {
                        var csoGuidAttrValues = connectedSystemObject.AttributeValues
                            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == csoAttribute.Id && av.GuidValue != null)
                            .ToList();
                        var importGuidSet = new HashSet<Guid>(importedObjectAttribute.GuidValues);

                        // find values on the cso of type Guid that aren't on the imported object and remove them first
                        var missingGuidAttributeValues = csoGuidAttrValues.Where(av => !importGuidSet.Contains(av.GuidValue!.Value)).ToList();
                        connectedSystemObject.PendingAttributeValueRemovals.AddRange(missingGuidAttributeValues);

                        // find imported values of type Guid that aren't on the cso and add them
                        var csoGuidSet = csoGuidAttrValues.Select(av => av.GuidValue!.Value).ToHashSet();
                        var newGuidValues = importedObjectAttribute.GuidValues.Where(sv => !csoGuidSet.Contains(sv)).ToList();
                        foreach (var newGuidValue in newGuidValues)
                            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, GuidValue = newGuidValue });
                        break;
                    }

                    case AttributeDataType.Boolean:
                    {
                        // The same set shape as the other types (#2153), over the rows that hold a true or false value,
                        // and no SingleOrDefault: an object holding both from before the Boolean rule converges on what
                        // the import carries, which the normaliser has seen is one value.
                        // todo (#872): consider having the ability to update values instead of replacing.
                        // One pass, allocating nothing beyond what it stages.
                        var importHasTrue = importedObjectAttribute.BoolValues.Contains(true);
                        var importHasFalse = importedObjectAttribute.BoolValues.Contains(false);
                        var csoHasTrue = false;
                        var csoHasFalse = false;
                        var heldValues = connectedSystemObject.AttributeValues;
                        for (var v = 0; v < heldValues.Count; v++)
                        {
                            var heldValue = heldValues[v];
                            if ((heldValue.AttributeId != 0 ? heldValue.AttributeId : heldValue.Attribute?.Id) != csoAttribute.Id || heldValue.BoolValue is not { } heldBool)
                                continue;

                            if (heldBool)
                                csoHasTrue = true;
                            else
                                csoHasFalse = true;

                            if (heldBool ? !importHasTrue : !importHasFalse)
                                connectedSystemObject.PendingAttributeValueRemovals.Add(heldValue);
                        }

                        if (importHasTrue && !csoHasTrue)
                            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, BoolValue = true });
                        if (importHasFalse && !csoHasFalse)
                            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, BoolValue = false });
                        break;
                    }

                    case AttributeDataType.NotSet:
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }
            else
            {
                // no values were imported for this attribute. delete all the cso attribute values for this attribute
                var attributeToDelete = connectedSystemObjectType.Attributes.Single(a => a.Name.Equals(csoAttributeName, StringComparison.OrdinalIgnoreCase));
                var attributeValuesToDelete = connectedSystemObject.AttributeValues.Where(q => (q.AttributeId != 0 ? q.AttributeId : q.Attribute?.Id) == attributeToDelete.Id).ToList();
                connectedSystemObject.PendingAttributeValueRemovals.AddRange(attributeValuesToDelete);
            }
        }
    }

    /// <summary>
    /// #2817: refuses a comparison an answer cannot stand in for. Every attribute loaded in part must be a reference
    /// attribute the imported object carries, with an answer given about this object and about exactly the values the
    /// comparison reads (distinct ignoring case, in the Connector's order, as deduplication leaves them). Otherwise a value
    /// never loaded would read as one the object does not hold: an imported value it holds would be added again, or, for an
    /// attribute the import does not carry, only the loaded values would be removed and the rest left behind.
    /// </summary>
    /// <exception cref="InvalidOperationException">An attribute loaded in part cannot be compared with this imported object.</exception>
    private static void EnsureAnswersStandForThisComparison(ConnectedSystemImportObject importObject, ConnectedSystemObject cso,
        ConnectedSystemObjectType objectType, IReadOnlyDictionary<int, HeldReferenceValueAnswer> partiallyLoaded)
    {
        foreach (var (attributeId, answer) in partiallyLoaded)
        {
            var attribute = objectType.Attributes.SingleOrDefault(a => a.Id == attributeId);
            var imported = attribute == null
                ? null
                : importObject.Attributes.SingleOrDefault(a => a.Name.Equals(attribute.Name, StringComparison.OrdinalIgnoreCase));
            var reason =
                attribute is not { Type: AttributeDataType.Reference } ? "it is not a reference attribute of the object's type"
                : answer.Question.ConnectedSystemObjectId != cso.Id ? $"its answer was given about Connected System Object {answer.Question.ConnectedSystemObjectId}"
                : answer.Question.AttributeId != attributeId ? $"its answer was given about attribute {answer.Question.AttributeId}"
                : imported == null ? "the imported object does not carry it"
                : UnreadableAttributeNames(importObject).Contains(attribute.Name) ? "the Connector could not read one of its imported values"
                : !imported.ReferenceValues.SequenceEqual(answer.Question.Values, StringComparer.Ordinal) ? "its answer was given about other imported values"
                : null;
            if (reason != null)
                throw new InvalidOperationException(
                    $"Connected System Object {cso.Id} was loaded without most of the values of attribute {attributeId}, and cannot be compared with this " +
                    $"imported object because {reason}. The import stops rather than read a value it did not load as one the object does not hold.");
        }
    }

    /// <summary>
    /// #2817: the External IDs a partly loaded reference attribute is compared through: its answer's, for the values it
    /// loaded and those the database related to an imported value, and otherwise the page's.
    /// </summary>
    private static Dictionary<Guid, string> WithAnsweredExternalIds(IReadOnlyDictionary<Guid, string>? pageLookup, HeldReferenceValueAnswer answer,
        IEnumerable<ConnectedSystemObjectAttributeValue> loadedValues)
    {
        var lookup = new Dictionary<Guid, string>(answer.ReferencedExternalIds);
        if (pageLookup == null)
            return lookup;

        foreach (var referenceId in loadedValues.Select(av => av.ReferenceValueId).OfType<Guid>())
        {
            if (pageLookup.TryGetValue(referenceId, out var externalId))
                lookup.TryAdd(referenceId, externalId);
        }

        return lookup;
    }

    /// <summary>
    /// Stages the changes that make a Binary attribute of a Connected System Object hold what the import holds: a removal
    /// for each held row of the attribute whose bytes no imported value has, then an addition for each imported value
    /// whose bytes no such row has. Values are compared by content; equal bytes in distinct arrays are one value.
    /// </summary>
    /// <remarks>
    /// Each side is looked up in a set of the other's values keyed by their bytes, which equates exactly the arrays
    /// <c>AreByteArraysTheSame</c> does, rather than scanned for each of its values: Binary was the one data type #988
    /// left diffing pairwise, so a large multi-valued attribute cost its size times the import's (#2666). Duplicates and
    /// order are each side's own: a held row is removed once per occurrence, and an imported value added once per
    /// occurrence the object does not hold, a null one included, as no held row's bytes equal it.
    /// </remarks>
    internal static void StageBinaryValueChanges(
        ConnectedSystemObject connectedSystemObject,
        ConnectedSystemObjectTypeAttribute csoAttribute,
        List<byte[]> importedByteValues)
    {
        var csoByteAttrValues = connectedSystemObject.AttributeValues
            .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == csoAttribute.Id && av.ByteValue != null)
            .ToList();
        var importByteSet = new HashSet<byte[]>(importedByteValues, ByteArrayContentComparer.Instance);

        // find values on the cso of type byte array that aren't on the imported object and remove them first
        var missingByteArrayAttributeValues = csoByteAttrValues.Where(av => !importByteSet.Contains(av.ByteValue!)).ToList();
        connectedSystemObject.PendingAttributeValueRemovals.AddRange(missingByteArrayAttributeValues);

        // find imported values of type byte array that aren't on the cso and add them
        var csoByteSet = csoByteAttrValues.Select(av => av.ByteValue!).ToHashSet(ByteArrayContentComparer.Instance);
        var newByteArrayValues = importedByteValues.Where(bv => !csoByteSet.Contains(bv)).ToList();
        foreach (var newByteArrayValue in newByteArrayValues)
            connectedSystemObject.PendingAttributeValueAdditions.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = connectedSystemObject, Attribute = csoAttribute, ByteValue = newByteArrayValue });
    }

    /// <summary>
    /// Removes what an attribute holds under a data type it no longer has (#2128). A schema refresh can redefine an
    /// attribute whose Connected System Objects already hold values (Active Directory's Enumeration attributes were
    /// discovered as Boolean, and are Number), and it keeps the attribute, so those values stay in the column the old type
    /// used. <see cref="UpdateConnectedSystemObjectFromImportObject"/> compares only the column of the attribute's current
    /// type, so without this the value read under the new type is added beside the old one instead of replacing it, and a
    /// single-valued attribute holds two values for good: every single-valued Attribute Flow from it then fails. An
    /// import that carries the attribute says what it holds, so anything held in another type's column goes. One it could
    /// not read says nothing (#2066), and one it does not carry has all its values removed already.
    /// </summary>
    private static void RemoveValuesHeldUnderAnotherDataType(
        ConnectedSystemImportObject importObject,
        ConnectedSystemObject connectedSystemObject,
        ConnectedSystemObjectType objectType,
        HashSet<string> unreadableAttributeNames)
    {
        var importedAttributeNames = importObject.Attributes.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var importedAttributeTypes = new Dictionary<int, AttributeDataType>();
        foreach (var attribute in objectType.Attributes.Where(a => importedAttributeNames.Contains(a.Name) && !unreadableAttributeNames.Contains(a.Name)))
            importedAttributeTypes.TryAdd(attribute.Id, attribute.Type);

        if (importedAttributeTypes.Count == 0)
            return;

        // A row that holds nothing at all goes too (#2153): the import says what the attribute holds, and a row with no
        // value is no part of it. Such a row is stored only by a fault, and left in place it would be staged onwards.
        connectedSystemObject.PendingAttributeValueRemovals.AddRange(connectedSystemObject.AttributeValues.Where(av =>
            (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) is { } attributeId &&
            importedAttributeTypes.TryGetValue(attributeId, out var type) &&
            (av.IsHeldUnderAnotherDataType(type) || av.HeldDataType() == null)));
    }

    /// <summary>
    /// Deduplicates multi-valued attribute values on an import object before processing.
    /// This is a defensive measure to prevent duplicate values from corrupted source data
    /// propagating through the sync process. Logs a warning when duplicates are detected.
    /// Note: We check all value collections regardless of the Type property since import
    /// objects may not have Type set - the actual type is determined from schema later.
    /// </summary>
    /// <param name="importObject">The import object to deduplicate</param>
    /// <param name="csoExternalId">External ID for logging context</param>
    private static void DeduplicateImportObjectAttributes(ConnectedSystemImportObject importObject, string? csoExternalId)
    {
        foreach (var attr in importObject.Attributes)
        {
            // Each count is read through the list's Has property first: reading a list allocates it, and this runs for
            // every attribute of every object the import creates or updates (#2521).

            // Check StringValues collection
            var originalStringCount = attr.HasStringValues ? attr.StringValues.Count : 0;
            if (originalStringCount > 1)
            {
                var uniqueStrings = attr.StringValues.Distinct(StringComparer.Ordinal).ToList();
                if (uniqueStrings.Count < originalStringCount)
                {
                    Log.Warning("DeduplicateImportObjectAttributes: Detected and removed {DuplicateCount} duplicate string value(s) from attribute '{AttributeName}' on import object '{ExternalId}'. " +
                        "Original count: {OriginalCount}, Unique count: {UniqueCount}",
                        originalStringCount - uniqueStrings.Count, attr.Name, LogSanitiser.Sanitise(csoExternalId) ?? "(unknown)", originalStringCount, uniqueStrings.Count);
                    attr.StringValues.Clear();
                    attr.StringValues.AddRange(uniqueStrings);
                }
            }

            // Check IntValues collection
            var originalIntCount = attr.HasIntValues ? attr.IntValues.Count : 0;
            if (originalIntCount > 1)
            {
                var uniqueInts = attr.IntValues.Distinct().ToList();
                if (uniqueInts.Count < originalIntCount)
                {
                    Log.Warning("DeduplicateImportObjectAttributes: Detected and removed {DuplicateCount} duplicate int value(s) from attribute '{AttributeName}' on import object '{ExternalId}'. " +
                        "Original count: {OriginalCount}, Unique count: {UniqueCount}",
                        originalIntCount - uniqueInts.Count, attr.Name, LogSanitiser.Sanitise(csoExternalId) ?? "(unknown)", originalIntCount, uniqueInts.Count);
                    attr.IntValues.Clear();
                    attr.IntValues.AddRange(uniqueInts);
                }
            }

            // Check LongValues collection
            var originalLongCount = attr.HasLongValues ? attr.LongValues.Count : 0;
            if (originalLongCount > 1)
            {
                var uniqueLongs = attr.LongValues.Distinct().ToList();
                if (uniqueLongs.Count < originalLongCount)
                {
                    Log.Warning("DeduplicateImportObjectAttributes: Detected and removed {DuplicateCount} duplicate long value(s) from attribute '{AttributeName}' on import object '{ExternalId}'. " +
                        "Original count: {OriginalCount}, Unique count: {UniqueCount}",
                        originalLongCount - uniqueLongs.Count, attr.Name, LogSanitiser.Sanitise(csoExternalId) ?? "(unknown)", originalLongCount, uniqueLongs.Count);
                    attr.LongValues.Clear();
                    attr.LongValues.AddRange(uniqueLongs);
                }
            }

            // Check DecimalValues collection (decimal equality is scale-insensitive, so 5.0 and 5.00 dedupe to one value)
            var originalDecimalCount = attr.HasDecimalValues ? attr.DecimalValues.Count : 0;
            if (originalDecimalCount > 1)
            {
                var uniqueDecimals = attr.DecimalValues.Distinct().ToList();
                if (uniqueDecimals.Count < originalDecimalCount)
                {
                    Log.Warning("DeduplicateImportObjectAttributes: Detected and removed {DuplicateCount} duplicate decimal value(s) from attribute '{AttributeName}' on import object '{ExternalId}'. " +
                        "Original count: {OriginalCount}, Unique count: {UniqueCount}",
                        originalDecimalCount - uniqueDecimals.Count, attr.Name, LogSanitiser.Sanitise(csoExternalId) ?? "(unknown)", originalDecimalCount, uniqueDecimals.Count);
                    attr.DecimalValues.Clear();
                    attr.DecimalValues.AddRange(uniqueDecimals);
                }
            }

            // Check GuidValues collection
            var originalGuidCount = attr.HasGuidValues ? attr.GuidValues.Count : 0;
            if (originalGuidCount > 1)
            {
                var uniqueGuids = attr.GuidValues.Distinct().ToList();
                if (uniqueGuids.Count < originalGuidCount)
                {
                    Log.Warning("DeduplicateImportObjectAttributes: Detected and removed {DuplicateCount} duplicate GUID value(s) from attribute '{AttributeName}' on import object '{ExternalId}'. " +
                        "Original count: {OriginalCount}, Unique count: {UniqueCount}",
                        originalGuidCount - uniqueGuids.Count, attr.Name, LogSanitiser.Sanitise(csoExternalId) ?? "(unknown)", originalGuidCount, uniqueGuids.Count);
                    attr.GuidValues.Clear();
                    attr.GuidValues.AddRange(uniqueGuids);
                }
            }

            // Check ReferenceValues collection (use case-insensitive comparison for DNs)
            var originalRefCount = attr.HasReferenceValues ? attr.ReferenceValues.Count : 0;
            if (originalRefCount > 1)
            {
                var uniqueRefs = attr.ReferenceValues.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (uniqueRefs.Count < originalRefCount)
                {
                    Log.Warning("DeduplicateImportObjectAttributes: Detected and removed {DuplicateCount} duplicate reference value(s) from attribute '{AttributeName}' on import object '{ExternalId}'. " +
                        "Original count: {OriginalCount}, Unique count: {UniqueCount}",
                        originalRefCount - uniqueRefs.Count, attr.Name, LogSanitiser.Sanitise(csoExternalId) ?? "(unknown)", originalRefCount, uniqueRefs.Count);
                    attr.ReferenceValues.Clear();
                    attr.ReferenceValues.AddRange(uniqueRefs);
                }
            }

            // Check ByteValues collection
            var originalBinaryCount = attr.HasByteValues ? attr.ByteValues.Count : 0;
            if (originalBinaryCount > 1)
            {
                // Keyed by every byte (#2666): the comparer this replaced hashed only the length and the first and last
                // bytes, so values of one encoding sharing those (a Security Identifier's last byte is almost always
                // zero) all collided, and de-duplicating them compared every pair.
                var uniqueBinaries = attr.ByteValues.Distinct(ByteArrayContentComparer.Instance).ToList();
                if (uniqueBinaries.Count < originalBinaryCount)
                {
                    Log.Warning("DeduplicateImportObjectAttributes: Detected and removed {DuplicateCount} duplicate binary value(s) from attribute '{AttributeName}' on import object '{ExternalId}'. " +
                        "Original count: {OriginalCount}, Unique count: {UniqueCount}",
                        originalBinaryCount - uniqueBinaries.Count, attr.Name, LogSanitiser.Sanitise(csoExternalId) ?? "(unknown)", originalBinaryCount, uniqueBinaries.Count);
                    attr.ByteValues.Clear();
                    attr.ByteValues.AddRange(uniqueBinaries);
                }
            }

            // Note: DateTime and Boolean are single-valued by nature, no deduplication needed
        }
    }

    /// <summary>
    /// Enumerate each Connected System Object with an unresolved reference string value and attempts to convert it to a resolved reference to another Connected System Object.
    /// </summary>
    /// <param name="stagingUnit">True when resolving one unit of a Full Import that saves each unit as it goes (#2521): a
    /// value found neither in the unit nor in the database may name an object a later unit saves, so it is noted for the
    /// end-of-run sweep rather than reported; the database is asked for ids alone; and nothing is reported on the
    /// Activity until the sweep is over.</param>
    private async Task ResolveReferencesAsync(IReadOnlyCollection<ConnectedSystemObject> connectedSystemObjectsToBeCreated, IReadOnlyCollection<ConnectedSystemObject> connectedSystemObjectsToBeUpdated,
        bool stagingUnit = false)
    {
        // get all csos with attributes that have unresolved reference values
        // see if we can find a cso that has an external id or secondary external id attribute value matching the string value
        // add the cso id as the reference value
        // remove the unresolved reference value
        // update the cso
        // create a Connected System Object change for this

        // Use sync page size for consistent progress persistence across all sync operations
        _referenceLookupPageSize ??= await _syncServer.GetSyncPageSizeAsync();
        var pageSize = _referenceLookupPageSize.Value;
        var processedCount = 0;

        // Read once, not per item: how this Connected System wants unresolved references reported.
        var unresolvedReferenceHandling = _connectedSystem.UnresolvedReferenceHandling;
        var unresolvedReferenceCount = 0;

        // Build RPEI lookup dictionary for O(1) error reporting instead of O(N) linear scans
        var rpeiLookup = new Dictionary<ConnectedSystemObject, ActivityRunProfileExecutionItem>();
        foreach (var rpei in _activityRunProfileExecutionItems)
        {
            if (rpei.ConnectedSystemObject != null)
                rpeiLookup.TryAdd(rpei.ConnectedSystemObject, rpei);
        }

        // Build external ID lookup dictionaries for O(1) in-memory resolution instead of O(N) linear scans per reference
        var externalIdLookups = BuildExternalIdLookups(connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated);

        // The Object Types a reference could point at, each with its primary anchor attribute; built once
        // per run (#1285). A Reference attribute that declares its target resolves against that type alone;
        // an undeclared reference is tried against every type and must be unambiguous.
        var (candidatesByTypeId, primaryAnchorCandidates) = ReferenceTargetCandidates();

        // Ambiguous references (a value matching objects of more than one Object Type, with no declared
        // target to arbitrate) are collected for reporting after resolution; they are a per-object condition
        // reported like unresolved references, never a run failure.
        var ambiguousItems = new System.Collections.Concurrent.ConcurrentBag<(ConnectedSystemObject Cso, ConnectedSystemObjectAttributeValue AttrValue, List<string> CandidateTypeNames)>();

        // Every value each object is left with, unresolved or ambiguous, gathered before anything is reported (#959),
        // so the object's item records all of them rather than whichever one reached it first. Only the sequential
        // phases below call it; the parallel Phase 1 never does.
        var unresolvedByCso = new Dictionary<ConnectedSystemObject, List<(string AttributeName, string Value, IReadOnlyList<string>? AmbiguousWith)>>();
        void RecordUnresolved(ConnectedSystemObject cso, ConnectedSystemObjectAttributeValue attrValue, IReadOnlyList<string>? ambiguousWith)
        {
            if (!unresolvedByCso.TryGetValue(cso, out var references))
            {
                references = [];
                unresolvedByCso[cso] = references;
            }

            references.Add((attrValue.Attribute?.Name ?? $"attribute {attrValue.AttributeId}", attrValue.UnresolvedReferenceValue!, ambiguousWith));
        }

        // Phase 1: Resolve from in-memory dictionaries in parallel and collect still-unresolved references for batch DB query.
        // After Commits 1-4, the loop body is purely CPU-bound dictionary lookups with no DB calls,
        // so parallel execution is safe. All shared data structures are read-only after construction;
        // writes are per-CSO (no contention on the same attribute values from multiple threads).
        var unresolvedItems = new System.Collections.Concurrent.ConcurrentBag<(ConnectedSystemObject Cso, ConnectedSystemObjectAttributeValue AttrValue, ConnectedSystemObjectTypeAttribute ExternalIdAttribute)>();

        var createdCsosWithRefs = connectedSystemObjectsToBeCreated
            .Where(cso => cso.AttributeValues.Any(av => !string.IsNullOrEmpty(av.UnresolvedReferenceValue)))
            .ToList();
        var updatedCsosWithRefs = connectedSystemObjectsToBeUpdated
            .Where(cso => cso.PendingAttributeValueAdditions.Any(av => !string.IsNullOrEmpty(av.UnresolvedReferenceValue)))
            .ToList();

        // Process created CSOs in batches with progress reporting.
        // Each batch uses Parallel.ForEach for CPU-bound dictionary lookups, then reports progress.
        var allCsosWithRefs = createdCsosWithRefs
            .Select(cso => (Cso: cso, IsCreated: true))
            .Concat(updatedCsosWithRefs.Select(cso => (Cso: cso, IsCreated: false)))
            .ToList();

        var totalToResolve = allCsosWithRefs.Count;
        for (var batchStart = 0; batchStart < totalToResolve; batchStart += ImportBatchSize)
        {
            var batchSize = Math.Min(ImportBatchSize, totalToResolve - batchStart);
            var batch = allCsosWithRefs.GetRange(batchStart, batchSize);

            Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, item =>
            {
                var csoToProcess = item.Cso;
                var externalIdAttribute = csoToProcess.Type.Attributes.Single(a => a.IsExternalId);
                var secondaryExternalIdAttribute = csoToProcess.Type.Attributes.SingleOrDefault(a => a.IsSecondaryExternalId);
                var externalIdAttributeToUse = secondaryExternalIdAttribute ?? externalIdAttribute;

                var attributeValues = item.IsCreated
                    ? csoToProcess.AttributeValues.Where(av => !string.IsNullOrEmpty(av.UnresolvedReferenceValue))
                    : csoToProcess.PendingAttributeValueAdditions.Where(av => !string.IsNullOrEmpty(av.UnresolvedReferenceValue));

                foreach (var referenceAttributeValue in attributeValues)
                {
                    var outcome = ResolveAttributeValueFromLookups(referenceAttributeValue, externalIdAttributeToUse, externalIdLookups, candidatesByTypeId, primaryAnchorCandidates, out var candidateTypeNames);
                    if (outcome == InMemoryReferenceOutcome.NotFound)
                        unresolvedItems.Add((csoToProcess, referenceAttributeValue, externalIdAttributeToUse));
                    else if (outcome == InMemoryReferenceOutcome.Ambiguous)
                        ambiguousItems.Add((csoToProcess, referenceAttributeValue, candidateTypeNames));
                }

                Interlocked.Increment(ref processedCount);
            });

            // A unit's resolution is part of reading the pages, whose counters it leaves alone.
            if (!stagingUnit)
            {
                _activity.ObjectsProcessed = processedCount;
                await _syncRepo.UpdateActivityProgressOutOfBandAsync(_activity);
            }
        }

        // #2521: a unit's values found nowhere yet, by object; the sweep resolves or reports them once the last unit is saved.
        var outstandingHolders = new Dictionary<ConnectedSystemObject, OutstandingReferenceHolder>(ReferenceEqualityComparer.Instance);

        // #2049: where an Object Type change carried out by a later unit could retire what the database resolved a value to.
        var resolvedThroughDatabase = stagingUnit && ObjectTypeChangesAllowed ? new List<(ConnectedSystemObject Cso, Guid TargetId)>() : null;

        if (stagingUnit && !unresolvedItems.IsEmpty)
        {
            // A value naming an Object Type change replacement held apart (#2049) is left for the sweep, which resolves it to
            // the replacement if it stands: the database still holds the object the replacement may retire, under the same
            // identifier.
            var forLookUp = new List<(ConnectedSystemObject Owner, ConnectedSystemObjectAttributeValue AttrValue, ConnectedSystemObjectTypeAttribute ExternalIdAttribute)>();
            foreach (var (cso, attrValue, externalIdAttribute) in unresolvedItems)
            {
                if (NamesAHeldReplacement(attrValue, externalIdAttribute, candidatesByTypeId, primaryAnchorCandidates))
                    outstandingHolders.TryAdd(cso, NoteOutstandingReference(cso, rpeiLookup));
                else
                    forLookUp.Add((cso, attrValue, externalIdAttribute));
            }

            // What earlier units saved is in the database; it is asked for ids alone, so nothing it holds is loaded (#2521).
            foreach (var (cso, attrValue, referencedId, ambiguousWith) in await ResolveReferenceIdsFromDatabaseAsync(forLookUp, candidatesByTypeId, primaryAnchorCandidates))
            {
                if (referencedId is { } id)
                {
                    Log.Debug("ResolveReferencesAsync: Matched an unresolved reference ({UnresolvedRef}) to CSO: {CsoId} (from database batch query)",
                        LogSanitiser.Sanitise(attrValue.UnresolvedReferenceValue), id);
                    attrValue.ReferenceValueId = id;
                    resolvedThroughDatabase?.Add((cso, id));
                }
                else if (ambiguousWith != null)
                {
                    ambiguousItems.Add((cso, attrValue, ambiguousWith));
                }
                else
                {
                    // Not saved yet, or not in the Connected System at all: which, only the sweep can say.
                    outstandingHolders.TryAdd(cso, NoteOutstandingReference(cso, rpeiLookup));
                }
            }

            unresolvedItems.Clear();
        }

        // Phase 2: Batch DB query for remaining unresolved references (eliminates N+1 individual queries)
        if (unresolvedItems.Count > 0)
        {
            // Values grouped by the anchor attribute they must be looked up against (#1285): a declared
            // target names exactly one; an undeclared primary reference could match any Object Type's
            // anchor, so its value goes into every type's group and a value found under more than one is
            // ambiguous. This replaces a single-attribute batch that collapsed mixed-type runs onto
            // whichever attribute the first unresolved item happened to carry.
            // Values are kept as the reference holds them (ordinal) or compared as their anchor compares its values
            // (#2051); the repositories answer each by the value asked for.
            var unresolvedSecondaryValues = new HashSet<string>(StringComparer.Ordinal);
            var primaryValueGroups = new Dictionary<int, HashSet<string>>();
            var anchorCaseExactById = new Dictionary<int, bool>();

            foreach (var (_, attrValue, externalIdAttribute) in unresolvedItems)
            {
                if (UsesSecondaryReferenceResolution(attrValue, externalIdAttribute))
                {
                    unresolvedSecondaryValues.Add(attrValue.UnresolvedReferenceValue!);
                }
                else
                {
                    foreach (var candidate in FallbackCandidatesFor(attrValue, candidatesByTypeId, primaryAnchorCandidates))
                    {
                        if (!primaryValueGroups.TryGetValue(candidate.AnchorAttribute.Id, out var values))
                        {
                            values = new HashSet<string>(IdentifierKey.Comparer(candidate.AnchorAttribute.CaseExact));
                            primaryValueGroups[candidate.AnchorAttribute.Id] = values;
                            anchorCaseExactById[candidate.AnchorAttribute.Id] = candidate.AnchorAttribute.CaseExact;
                        }

                        values.Add(attrValue.UnresolvedReferenceValue!);
                    }
                }
            }

            // Batch query the database in pages using the configurable sync page size
            var dbPrimaryResultsByAttribute = new Dictionary<int, Dictionary<string, ConnectedSystemObject>>();
            var dbSecondaryResults = new Dictionary<string, ConnectedSystemObject>(StringComparer.Ordinal);

            foreach (var (anchorAttributeId, values) in primaryValueGroups)
            {
                var groupResults = new Dictionary<string, ConnectedSystemObject>(IdentifierKey.Comparer(anchorCaseExactById[anchorAttributeId]));
                dbPrimaryResultsByAttribute[anchorAttributeId] = groupResults;
                var valuesList = values.ToList();
                for (var i = 0; i < valuesList.Count; i += pageSize)
                {
                    var batch = valuesList.Skip(i).Take(pageSize);
                    var batchResults = await _syncRepo.GetConnectedSystemObjectsByAttributeValuesAsync(
                        _connectedSystem.Id, anchorAttributeId, batch);
                    foreach (var kvp in batchResults)
                        groupResults.TryAdd(kvp.Key, kvp.Value);
                }
            }

            if (unresolvedSecondaryValues.Count > 0)
            {
                var secondaryValuesList = unresolvedSecondaryValues.ToList();
                for (var i = 0; i < secondaryValuesList.Count; i += pageSize)
                {
                    var batch = secondaryValuesList.Skip(i).Take(pageSize);
                    var batchResults = await _syncRepo.GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(
                        _connectedSystem.Id, batch);
                    foreach (var kvp in batchResults)
                        dbSecondaryResults.TryAdd(kvp.Key, kvp.Value);
                }
            }

            // Phase 3: Apply DB results and report errors for truly unresolvable references
            foreach (var (cso, attrValue, externalIdAttribute) in unresolvedItems)
            {
                ConnectedSystemObject? referencedCso = null;
                if (UsesSecondaryReferenceResolution(attrValue, externalIdAttribute))
                {
                    dbSecondaryResults.TryGetValue(attrValue.UnresolvedReferenceValue!, out referencedCso);
                }
                else
                {
                    // Probe each candidate Object Type's results; more than one hit is an ambiguity, handled
                    // alongside the in-memory ambiguities below rather than resolved by guessing.
                    var hits = FallbackCandidatesFor(attrValue, candidatesByTypeId, primaryAnchorCandidates)
                        .Select(candidate => (
                            Cso: dbPrimaryResultsByAttribute.TryGetValue(candidate.AnchorAttribute.Id, out var groupResults) &&
                                 groupResults.TryGetValue(attrValue.UnresolvedReferenceValue!, out var hit)
                                ? hit
                                : null,
                            TypeName: candidate.ObjectType.Name))
                        .Where(pair => pair.Cso != null)
                        .Select(pair => (Cso: pair.Cso!, pair.TypeName))
                        .ToList();

                    if (hits.Count > 1)
                    {
                        ambiguousItems.Add((cso, attrValue, hits.Select(h => h.TypeName).ToList()));
                        continue;
                    }

                    if (hits.Count == 1)
                        referencedCso = hits[0].Cso;
                }

                if (referencedCso != null)
                {
                    Log.Debug("ResolveReferencesAsync: Matched an unresolved reference ({UnresolvedRef}) to CSO: {CsoId} (from database batch query)",
                        LogSanitiser.Sanitise(attrValue.UnresolvedReferenceValue), referencedCso.Id);
                    attrValue.ReferenceValue = referencedCso;
                    // Also set the FK explicitly — the referencedCso was loaded from a separate DB query context
                    // and may not be tracked by the same DbContext instance that will save this attribute value,
                    // so EF Core cannot auto-resolve the FK from the navigation property alone.
                    attrValue.ReferenceValueId = referencedCso.Id;
                }
                else
                {
                    // reference not found. referenced object probably out of container scope!
                    // Recorded against the object here and reported once per object below; how it is reported
                    // (error, warning or silently logged) is a per-Connected System setting.
                    unresolvedReferenceCount++;
                    RecordUnresolved(cso, attrValue, null);

                    if (unresolvedReferenceHandling == UnresolvedReferenceHandling.Warn)
                        Log.Warning("ResolveReferencesAsync: Couldn't resolve a CSO reference ({UnresolvedRef}) for CSO {CsoId}. The referenced object may be outside the configured Container Scope, or inside a Container it excludes.",
                            LogSanitiser.Sanitise(attrValue.UnresolvedReferenceValue), cso.Id);
                    else
                        Log.Debug("ResolveReferencesAsync: Couldn't resolve a CSO reference ({UnresolvedRef}) for CSO {CsoId} (handling: {UnresolvedReferenceHandling}).",
                            LogSanitiser.Sanitise(attrValue.UnresolvedReferenceValue), cso.Id, unresolvedReferenceHandling);
                }
            }
        }

        // Ambiguous references: a value matching objects of more than one Object Type, with no declared target
        // to arbitrate (#1285). A per-object condition reported through the same per-system handling as
        // unresolved references; resolving one by guessing is never an option.
        var ambiguousReferenceCount = 0;
        foreach (var (cso, attrValue, candidateTypeNames) in ambiguousItems)
        {
            var distinctCandidateNames = candidateTypeNames.Distinct().OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();

            // #2521: an object the sweep reports is reported once, with everything it is left with (#959).
            if (outstandingHolders.TryGetValue(cso, out var holder))
            {
                holder.LeftUnresolved.Add((attrValue.Attribute?.Name ?? $"attribute {attrValue.AttributeId}", attrValue.UnresolvedReferenceValue!, distinctCandidateNames));
                continue;
            }

            ambiguousReferenceCount++;
            RecordUnresolved(cso, attrValue, distinctCandidateNames);

            var candidateNames = string.Join(", ", distinctCandidateNames);
            if (unresolvedReferenceHandling == UnresolvedReferenceHandling.Warn)
                Log.Warning("ResolveReferencesAsync: A reference value ({AmbiguousRef}) on CSO {CsoId} matches objects of more than one Object Type ({CandidateNames}) and cannot be resolved.",
                    LogSanitiser.Sanitise(attrValue.UnresolvedReferenceValue), cso.Id, candidateNames);
            else
                Log.Debug("ResolveReferencesAsync: A reference value ({AmbiguousRef}) on CSO {CsoId} matches objects of more than one Object Type ({CandidateNames}) (handling: {UnresolvedReferenceHandling}).",
                    LogSanitiser.Sanitise(attrValue.UnresolvedReferenceValue), cso.Id, candidateNames, unresolvedReferenceHandling);
        }

        // One report per object, whatever the handling (#959). The count always goes on the object's item, so no
        // unresolved reference is ever lost from the Activity; Warn and Ignore leave the item un-errored as #873
        // intends. Under Error the item takes the unresolved reference error only when nothing else already holds
        // the slot: that error came first and keeps it, and the count still says what else the object was left with.
        var objectsMissingAnItem = 0;
        foreach (var (cso, references) in unresolvedByCso)
        {
            if (rpeiLookup.TryGetValue(cso, out var activityRunProfileExecutionItem))
                RecordUnresolvedReferencesOnItem(activityRunProfileExecutionItem, references, unresolvedReferenceHandling);
            else
                objectsMissingAnItem++;
        }

        // An object this run created, or updated with new reference values, has an item, so a miss is not expected:
        // say so rather than lose those counts silently.
        if (objectsMissingAnItem > 0)
            Log.Warning("ResolveReferencesAsync: {Count} Connected System Object(s) with unresolved references had no Run Profile Execution Item; their unresolved values are recorded on the objects only.",
                objectsMissingAnItem);

        _ambiguousReferenceTotal += ambiguousReferenceCount;
        _unresolvedReferenceTotal += unresolvedReferenceCount;

        // A unit's resolution says nothing on the Activity: the sweep reports the run's totals once it is over (#2521).
        if (stagingUnit)
        {
            if (resolvedThroughDatabase is { Count: > 0 })
                KeepReferencesForObjectTypeChangeRecheck(resolvedThroughDatabase, rpeiLookup);
            return;
        }

        // Summary statistics, logged and (under Warn) added to the Activity's warning.
        ReportReferenceResolutionSummary();

        // persist final progress so the UI reflects completion before moving to the next phase
        await _syncRepo.UpdateActivityAsync(_activity);
    }

    /// <summary>
    /// Records what reference resolution left unresolved on one object's Run Profile Execution Item (#959): the count
    /// under every handling mode, and under Error the unresolved reference error itself, provided no other error
    /// already holds the item's single error slot.
    /// </summary>
    private static void RecordUnresolvedReferencesOnItem(
        ActivityRunProfileExecutionItem item,
        IReadOnlyList<(string AttributeName, string Value, IReadOnlyList<string>? AmbiguousWith)> references,
        UnresolvedReferenceHandling handling)
    {
        item.UnresolvedReferenceCount = references.Count;

        if (handling != UnresolvedReferenceHandling.Error ||
            item.ErrorType is not (null or ActivityRunProfileExecutionItemErrorType.NotSet))
            return;

        item.ErrorType = ActivityRunProfileExecutionItemErrorType.UnresolvedReference;
        item.ErrorMessageDetail = ActivityMessage.UnresolvedReferences(references);
    }

    /// <summary>
    /// #2720: records what the Connector said on the run's first page about whether it read every object in the Run
    /// Profile's scope, and holds every later page of a Delta Import to it. The first page decides, as it does the
    /// watermark, because the answer governs how a Delta Import treats what it reads: whether an object JIM holds and the
    /// run did not return is gone. A later page that contradicts it leaves JIM unable to say, so the run fails before
    /// anything is staged and the watermark it started with stays in place.
    /// <para>
    /// Two runs are not held to it. A Full Import reads every object whatever its Connector says, so the answer cannot
    /// change what it does, and a Connector need not give one there. A run being cancelled is abandoned before anything
    /// uses the answer, and a Connector that notices the cancellation can hand back an empty page that says nothing
    /// about how it reads; failing that run as a fault in the Connector would misreport it.
    /// </para>
    /// </summary>
    /// <param name="result">The page the Connector has just returned.</param>
    /// <param name="pageNumber">The page's number in the run, counting from 1.</param>
    /// <exception cref="InvalidDataException">A later page of a Delta Import says otherwise than the first.</exception>
    private void RecordWhetherTheConnectorReadEveryObject(ConnectedSystemImportResult result, int pageNumber)
    {
        if (_connectorReadEveryObject is not { } firstPageSaid)
        {
            _connectorReadEveryObject = result.CompleteRead;
            if (IsDeltaImportThatReadEveryObject)
            {
                Log.Information("PerformImportAsync: The Connector read every object in scope instead of its changes, so this Delta Import detects deletions " +
                    "by absence, as a Full Import does. Connected System {ConnectedSystemId}, Run Profile {RunProfileId}.",
                    _connectedSystem.Id, _connectedSystemRunProfile.Id);
            }

            return;
        }

        if (result.CompleteRead == firstPageSaid
            || _connectedSystemRunProfile.RunType != ConnectedSystemRunType.DeltaImport
            || _cancellationTokenSource.IsCancellationRequested)
            return;

        Log.Error("PerformImportAsync: The Connector said on page 1 that it {FirstPage} every object in scope, and on page {PageNumber} that it {LaterPage}. " +
            "Stopping the import before anything is staged. Connected System {ConnectedSystemId}, Run Profile {RunProfileId}.",
            firstPageSaid ? "read" : "did not read", pageNumber, result.CompleteRead ? "did" : "did not", _connectedSystem.Id, _connectedSystemRunProfile.Id);

        throw new InvalidDataException(
            $"The Connector said on page 1 of this import that it {(firstPageSaid ? "read" : "did not read")} every object in the Run Profile's scope, " +
            $"and on page {pageNumber:N0} that it {(result.CompleteRead ? "did" : "did not")}. Whether an object missing from the import has been deleted " +
            "depends on that answer, so the import stopped before saving anything, and the next import starts from the same point. " +
            "This is a fault in the Connector.");
    }

    /// <summary>
    /// #2521 decision 7: hands a Connector that reads its Object Types one search at a time the order to read the selected
    /// ones in, the order a Full Synchronisation pages them (#2492): each type after the types its mapped reference
    /// attributes point at, as declared by the schema or, where it declares nothing (LDAP's <c>member</c> and
    /// <c>manager</c>), as the values JIM holds point. The order only makes references more likely to find their targets
    /// already read; JIM resolves a reference whichever page its target arrives on.
    /// </summary>
    private async Task HandTheConnectorTheObjectTypeReadOrderAsync(IConnectorObjectTypeReadOrder connector)
    {
        var selectedTypes = (_connectedSystem.ObjectTypes ?? []).Where(type => type.Selected).ToList();
        var syncRules = await _syncRepo.GetSyncRulesAsync(_connectedSystem.Id, includeDisabled: false);

        // An attribute JIM holds no values of yet (every one, on a Connected System's first import) is left out, so it is
        // taken to point at any type, as an unobserved one is, rather than at none: "none" would order the types by id
        // alone, which can read groups before the people they name. Its types are read together instead.
        Dictionary<int, IReadOnlySet<int>>? observedTargetTypeIds = null;
        var undeclaredAttributeIds = SyncObjectTypeOrdering.GetUndeclaredMappedReferenceAttributeIds(selectedTypes, syncRules);
        if (undeclaredAttributeIds.Count > 0)
        {
            observedTargetTypeIds = (await _syncRepo.GetReferencedObjectTypeIdsAsync(undeclaredAttributeIds.ToList()))
                .Where(observed => observed.Value.Count > 0)
                .ToDictionary(observed => observed.Key, observed => observed.Value);
        }

        var order = SyncObjectTypeOrdering.Compute(selectedTypes, syncRules, observedTargetTypeIds);
        connector.SetObjectTypeReadOrder(order.Groups);

        var namesById = selectedTypes.ToDictionary(type => type.Id, type => type.Name);
        Log.Information("PerformImportAsync: Handed the Connector the order to read the {Count} selected Object Type(s) in: {TypeOrder}. Connected System {ConnectedSystemId}, Run Profile {RunProfileId}.",
            selectedTypes.Count, LogSanitiser.Sanitise(order.Describe(id => namesById.GetValueOrDefault(id, id.ToString(CultureInfo.InvariantCulture)))),
            _connectedSystem.Id, _connectedSystemRunProfile.Id);
    }

    /// <summary>
    /// #3224: hands a Connector for an eventually consistent Connected System the objects with an exported change awaiting
    /// confirmation, by Object Type, for the Delta Import about to run to read as well as those the Connected System
    /// reports as changed. Handed on every such Delta Import, with nothing in it when nothing awaits confirmation, so the
    /// Connector never reads from an earlier run's objects. Only selected Object Types are named, and only objects that
    /// have an External ID to be read by: one JIM created that has none yet cannot be asked for.
    /// </summary>
    private void HandTheConnectorTheObjectsAwaitingConfirmation(IConnectorObjectsToReadAgain connector)
    {
        var selectedTypeNamesById = (_connectedSystem.ObjectTypes ?? []).Where(type => type.Selected).ToDictionary(type => type.Id, type => type.Name);
        var externalIdsByObjectType = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var handed = 0;
        foreach (var ofType in (_exportAwaitingConfirmationSummaries ?? []).GroupBy(awaiting => awaiting.ObjectTypeId))
        {
            if (!selectedTypeNamesById.TryGetValue(ofType.Key, out var objectTypeName))
                continue;

            var externalIds = ofType.Select(awaiting => awaiting.ExternalIdAsText()).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            if (externalIds.Count == 0)
                continue;

            externalIdsByObjectType[objectTypeName] = externalIds;
            handed += externalIds.Count;
        }

        connector.SetObjectsToReadAgain(externalIdsByObjectType);
        if (handed > 0)
            Log.Information("PerformImportAsync: Handed the Connector {Count} object(s) with an export awaiting confirmation to read in this Delta " +
                "Import, whether or not the Connected System reports them as changed. Connected System {ConnectedSystemId}, Run Profile {RunProfileId}.",
                handed, _connectedSystem.Id, _connectedSystemRunProfile.Id);
    }

    /// <summary>
    /// #2715: hands a Connector that keeps a Delta Import watermark per Partition the watermark JIM holds for each
    /// Partition the run targets, null where it holds none, and records those values on the Activity as where each
    /// Partition's read started. The values are fixed for the run from here: the Connector is handed a read-only map,
    /// and what the run may record and what the Activity shows are judged against the same one.
    /// </summary>
    private async Task HandTheConnectorItsPartitionWatermarksAsync(IConnectorPartitionWatermarks connector)
    {
        _partitionWatermarkTargets = _connectedSystem.GetTargetPartitions(_connectedSystemRunProfile).ToDictionary(partition => partition.Id);
        var recorded = (await _syncServer.GetConnectedSystemPartitionWatermarksAsync(_connectedSystem.Id))
            .ToDictionary(watermark => watermark.PartitionId, watermark => watermark.Value);
        var handed = _partitionWatermarkTargets.Keys.ToDictionary<int, int, string?>(
            partitionId => partitionId,
            partitionId => recorded.TryGetValue(partitionId, out var value) ? value : null);

        _partitionWatermarksHanded = new ReadOnlyDictionary<int, string?>(handed);
        connector.SetPartitionWatermarks(_partitionWatermarksHanded);
        _activity.ImportPartitionWatermarksFrom = DescribePartitionWatermarksForTheActivity(_partitionWatermarksHanded);

        Log.Information("PerformImportAsync: Handed the Connector the Delta Import watermarks of the {Count} Partition(s) this run reads, {WithoutCount} of them with none recorded. Connected System {ConnectedSystemId}, Run Profile {RunProfileId}.",
            handed.Count, handed.Count(watermark => watermark.Value == null), _connectedSystem.Id, _connectedSystemRunProfile.Id);
    }

    /// <summary>
    /// #2715: holds what a page returned in <see cref="ConnectedSystemImportResult.PartitionWatermarks"/> to the
    /// watermarks JIM handed the Connector. Called for every page, before any of its objects is processed. A Connector
    /// that was handed none (one that does not keep a watermark per Partition) may return none, and one that was handed
    /// some may return a watermark only for a Partition among them: recording any other would move the starting point
    /// of a Partition this run did not read past changes no import of it has read, which is #2715 itself. Either fault
    /// fails the run before anything is staged, and every watermark stays where the run found it.
    /// </summary>
    /// <param name="result">The page the Connector has just returned.</param>
    /// <param name="pageNumber">The page's number in the run, counting from 1.</param>
    /// <exception cref="InvalidDataException">The page carries a Partition watermark JIM did not hand the Connector.</exception>
    private void CheckThePartitionWatermarksTheConnectorReturned(ConnectedSystemImportResult result, int pageNumber)
    {
        if (result.PartitionWatermarks == null)
            return;

        if (_partitionWatermarksHanded == null)
        {
            Log.Error("PerformImportAsync: The Connector returned watermarks for {Count} Partition(s) on page {PageNumber}, but it does not keep a watermark per Partition, so JIM handed it none. " +
                "Stopping the import before anything is staged. Connected System {ConnectedSystemId}, Run Profile {RunProfileId}.",
                result.PartitionWatermarks.Count, pageNumber, _connectedSystem.Id, _connectedSystemRunProfile.Id);

            throw new InvalidDataException(
                $"The Connector returned Delta Import watermarks for Partitions on page {pageNumber:N0} of this import, but it does not keep a watermark " +
                "for each Partition, so JIM handed it none to continue from. The import stopped before saving anything, and the next import starts " +
                "from the same point. This is a fault in the Connector.");
        }

        var handed = _partitionWatermarksHanded;
        var unexpected = result.PartitionWatermarks.Keys.Where(partitionId => !handed.ContainsKey(partitionId)).Order().ToList();
        if (unexpected.Count == 0)
            return;

        var named = string.Join(", ", unexpected.Select(DescribePartitionForAMessage));
        Log.Error("PerformImportAsync: The Connector returned a watermark on page {PageNumber} for {Partitions}, which this run does not read. " +
            "Stopping the import before anything is staged. Connected System {ConnectedSystemId}, Run Profile {RunProfileId}.",
            pageNumber, LogSanitiser.Sanitise(named), _connectedSystem.Id, _connectedSystemRunProfile.Id);

        throw new InvalidDataException(
            $"The Connector returned a Delta Import watermark on page {pageNumber:N0} of this import for {named}, which this import does not read. " +
            "Recording it would move a Partition's starting point past changes no import of that Partition has read, so the import stopped before " +
            "saving anything, and the next import starts from the same point. This is a fault in the Connector.");
    }

    /// <summary>
    /// Names a Partition, by id, in a message an administrator reads.
    /// </summary>
    private string DescribePartitionForAMessage(int partitionId)
    {
        var name = _connectedSystem.Partitions?.Where(partition => partition.Id == partitionId).Select(partition => partition.Name).FirstOrDefault();
        return name != null
            ? $"the Partition '{name}'"
            : $"a Partition (id {partitionId:D}) this Connected System does not have";
    }

    /// <summary>
    /// #2715: the end-of-run write for a Connector that keeps a watermark per Partition, once the run has staged
    /// everything it read. One write records the Connected System's persisted connector data (when the run reached new
    /// data), each Partition watermark the Connector returned (a null clearing that Partition's), and removes the
    /// watermarks of Partitions no longer selected; a Partition the Connector left out keeps its watermark. Nothing at
    /// all is written when the run must keep every watermark it started with. Ends with the run's summary of what
    /// became of each target Partition's watermark.
    /// </summary>
    /// <param name="persistedConnectorData">The persisted connector data to record, or null to leave it as it is.</param>
    /// <param name="reached">What the Connector returned for each Partition, or null when it returned nothing.</param>
    /// <param name="reasonToRecordNone">Why the run must keep every watermark it started with, or null when it may record.</param>
    private async Task RecordPartitionWatermarksAsync(string? persistedConnectorData, IReadOnlyDictionary<int, string?>? reached, string? reasonToRecordNone)
    {
        if (reasonToRecordNone != null)
        {
            Log.Information("PerformImportAsync: Partition watermark summary for Connected System {ConnectedSystemId}: none recorded, because {Reason}. " +
                "Each Partition the run read keeps the watermark it started from: {Partitions}.",
                _connectedSystem.Id, reasonToRecordNone, SummarisePartitionWatermarks(_ => "kept"));
            return;
        }

        if (persistedConnectorData != null)
        {
            Log.Debug("PerformImportAsync: Recording the Connector's new persisted connector data for Connected System {ConnectedSystemId}, with its Partition watermarks, now that the run has staged everything it read. Old value: '{OldValue}', new value: '{NewValue}'",
                _connectedSystem.Id, LogSanitiser.Sanitise(_connectedSystem.PersistedConnectorData), LogSanitiser.Sanitise(persistedConnectorData));
        }

        var toRecord = reached ?? new Dictionary<int, string?>();
        var recording = await _syncServer.RecordImportWatermarksAsync(_connectedSystem, persistedConnectorData, toRecord);
        if (toRecord.Count > 0)
            _activity.ImportPartitionWatermarksTo = DescribePartitionWatermarksForTheActivity(toRecord);

        Log.Information("PerformImportAsync: Partition watermark summary for Connected System {ConnectedSystemId}: {Partitions}. Watermarks written: {Recorded}, cleared: {Cleared}, removed for Partitions no longer selected: {Removed}.",
            _connectedSystem.Id,
            SummarisePartitionWatermarks(partitionId => !toRecord.TryGetValue(partitionId, out var value)
                ? "kept"
                : value == null ? "cleared" : $"recorded '{LogSanitiser.Sanitise(value)}'"),
            recording.PartitionWatermarksRecorded, recording.PartitionWatermarksCleared, recording.DeselectedPartitionWatermarksRemoved);
    }

    /// <summary>
    /// One line naming each Partition the run targets and what became of its watermark, for the run's summary.
    /// </summary>
    private string SummarisePartitionWatermarks(Func<int, string> outcome) =>
        _partitionWatermarkTargets.Count == 0
            ? "the run read no Partition"
            : string.Join("; ", _partitionWatermarkTargets.Values
                .OrderBy(partition => partition.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(partition => partition.Id)
                .Select(partition => $"'{LogSanitiser.Sanitise(partition.Name)}' ({partition.Id}) {outcome(partition.Id)}"));

    /// <summary>
    /// #2715: the Partition watermarks as the Activity records them, one entry per Partition, each named as the Partition
    /// was named when the run started, so the record still reads correctly once the Partition is renamed or removed.
    /// </summary>
    private List<ImportPartitionWatermark> DescribePartitionWatermarksForTheActivity(IReadOnlyDictionary<int, string?> watermarks) =>
        watermarks
            .Select(watermark => new ImportPartitionWatermark
            {
                PartitionId = watermark.Key,
                PartitionName = _partitionWatermarkTargets[watermark.Key].Name,
                Value = watermark.Value
            })
            .OrderBy(watermark => watermark.PartitionName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(watermark => watermark.PartitionId)
            .ToList();

    /// <summary>
    /// Adds what one import call discarded through exclusions to the run's running totals.
    /// </summary>
    private static void AccumulateExclusionDiscards(ConnectedSystemImportResult result, Dictionary<int, long> runningTotals)
    {
        foreach (var discarded in result.EntriesDiscardedByExclusion)
            runningTotals[discarded.ContainerId] = runningTotals.GetValueOrDefault(discarded.ContainerId) + discarded.EntriesDiscarded;
    }

    /// <summary>
    /// Records what the run's exclusions cost onto the Activity, so the transfer an exclusion causes is visible
    /// where the administrator who configured it will look (#1255).
    /// </summary>
    /// <remarks>
    /// Deliberately not a warning: an exclusion discarding entries is it doing exactly what it was configured to
    /// do, and flagging every exclusion-configured import as warned would train administrators to ignore the
    /// field. Deliberately not fatal either; reporting how a run was performed must never fail the run, so a
    /// failure here is logged and swallowed, as it is for the run's steps.
    /// </remarks>
    private async Task RecordExclusionDiscardsAsync(IReadOnlyDictionary<int, long> entriesDiscardedByExclusion)
    {
        if (entriesDiscardedByExclusion.Count == 0)
            return;

        try
        {
            await _syncRepo.RecordExclusionDiscardCountsAsync(_activity.Id, entriesDiscardedByExclusion);
            Log.Information("PerformImportAsync: {DiscardedCount} entries were read and discarded across {ContainerCount} excluded Container(s)",
                entriesDiscardedByExclusion.Values.Sum(), entriesDiscardedByExclusion.Count);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            Log.Warning(ex, "PerformImportAsync: Could not record what this run's exclusions discarded. The import itself is unaffected.");
        }
    }

    /// <summary>
    /// How an in-memory reference resolution attempt concluded (#1285).
    /// </summary>
    internal enum InMemoryReferenceOutcome
    {
        /// <summary>The reference was resolved (or there was nothing to resolve).</summary>
        Resolved,

        /// <summary>No object in this run holds the value; the database fallback should look for it.</summary>
        NotFound,

        /// <summary>
        /// Objects of more than one Object Type hold the value and no declared target arbitrates.
        /// Reported per the Connected System's unresolved-reference handling; never resolved by guessing.
        /// </summary>
        Ambiguous
    }

    /// <summary>
    /// An Object Type a reference could point at, paired with its primary anchor (External ID) attribute.
    /// </summary>
    private sealed record ReferenceTargetCandidate(ConnectedSystemObjectType ObjectType, ConnectedSystemObjectTypeAttribute AnchorAttribute);

    /// <summary>
    /// Whether a reference is resolved through Secondary External IDs (how LDAP resolves DN references),
    /// which is deliberately type-agnostic: a DN is unique across the whole directory, and directory schemas
    /// do not constrain which object class a DN attribute points at. A declared target always wins, because
    /// only a connector whose schema states reference targets declares one (#1285).
    /// </summary>
    private static bool UsesSecondaryReferenceResolution(ConnectedSystemObjectAttributeValue attrValue, ConnectedSystemObjectTypeAttribute externalIdAttribute) =>
        attrValue.Attribute?.ReferencedObjectTypeId == null &&
        externalIdAttribute.IsSecondaryExternalId &&
        externalIdAttribute.Type == AttributeDataType.Text;

    /// <summary>
    /// The Object Types whose anchors the database fallback must try for a reference: the declared target
    /// alone when the attribute states one, otherwise every Object Type in the Connected System (#1285).
    /// </summary>
    private static IReadOnlyList<ReferenceTargetCandidate> FallbackCandidatesFor(
        ConnectedSystemObjectAttributeValue attrValue,
        IReadOnlyDictionary<int, ReferenceTargetCandidate> candidatesByTypeId,
        IReadOnlyList<ReferenceTargetCandidate> allCandidates)
    {
        var declaredTargetTypeId = attrValue.Attribute?.ReferencedObjectTypeId;
        if (declaredTargetTypeId.HasValue)
            return candidatesByTypeId.TryGetValue(declaredTargetTypeId.Value, out var declaredCandidate) ? [declaredCandidate] : [];

        return allCandidates;
    }

    /// <summary>
    /// Attempts to resolve an attribute value's unresolved reference using the pre-built in-memory lookup
    /// dictionaries, which are partitioned by Object Type (#1285). When the Reference attribute declares its
    /// target Object Type (stated by the connector's schema, i.e. the SQL Connector's referencesObjectType),
    /// only that type's partition is consulted, read through its own anchor attribute's data type. When it
    /// does not, every partition is tried and the value must be unambiguous: one hit resolves, none falls
    /// through to the database fallback, and several is reported as ambiguous.
    /// </summary>
    private static InMemoryReferenceOutcome ResolveAttributeValueFromLookups(
        ConnectedSystemObjectAttributeValue referenceAttributeValue,
        ConnectedSystemObjectTypeAttribute externalIdAttribute,
        ExternalIdLookups lookups,
        IReadOnlyDictionary<int, ReferenceTargetCandidate> candidatesByTypeId,
        IReadOnlyList<ReferenceTargetCandidate> allCandidates,
        out List<string> ambiguousObjectTypeNames)
    {
        ambiguousObjectTypeNames = [];
        if (string.IsNullOrEmpty(referenceAttributeValue.UnresolvedReferenceValue))
            return InMemoryReferenceOutcome.Resolved; // nothing to resolve

        var matches = FindInLookups(referenceAttributeValue, externalIdAttribute, lookups, candidatesByTypeId, allCandidates);
        switch (matches.Count)
        {
            case 0:
                return InMemoryReferenceOutcome.NotFound;
            case 1:
                ApplyResolvedReference(referenceAttributeValue, matches[0].Match);
                return InMemoryReferenceOutcome.Resolved;
            default:
                ambiguousObjectTypeNames = matches.Select(m => m.TypeName).ToList();
                return InMemoryReferenceOutcome.Ambiguous;
        }
    }

    /// <summary>
    /// The objects in the in-memory lookups an unresolved reference value names, by the rules of
    /// <see cref="ResolveAttributeValueFromLookups"/>, without resolving it: none, one, or (for an undeclared reference, or a
    /// Secondary External ID) one per Object Type it matches. A declared target is probed alone, so it gives at most one.
    /// </summary>
    private static List<(ConnectedSystemObject Match, string TypeName)> FindInLookups(
        ConnectedSystemObjectAttributeValue referenceAttributeValue,
        ConnectedSystemObjectTypeAttribute externalIdAttribute,
        ExternalIdLookups lookups,
        IReadOnlyDictionary<int, ReferenceTargetCandidate> candidatesByTypeId,
        IReadOnlyList<ReferenceTargetCandidate> allCandidates)
    {
        var unresolvedValue = referenceAttributeValue.UnresolvedReferenceValue;
        if (string.IsNullOrEmpty(unresolvedValue))
            return [];

        var declaredTargetTypeId = referenceAttributeValue.Attribute?.ReferencedObjectTypeId;
        if (declaredTargetTypeId.HasValue)
        {
            // The declared target's partition alone; where it does not hold the value (or holds nothing this run), the
            // database fallback will look it up against the declared target's anchor alone.
            if (candidatesByTypeId.TryGetValue(declaredTargetTypeId.Value, out var declaredCandidate) &&
                lookups.Partitions.TryGetValue(declaredTargetTypeId.Value, out var declaredPartition) &&
                ProbePrimaryLookup(declaredPartition, declaredCandidate.AnchorAttribute, unresolvedValue) is { } declaredMatch)
                return [(declaredMatch, declaredCandidate.ObjectType.Name)];

            return [];
        }

        // Secondary External ID resolution (LDAP DN semantics) stays type-agnostic by design: a DN is unique across the
        // directory, so every partition is probed and more than one hit means the system's own data contradicts that.
        return externalIdAttribute.IsSecondaryExternalId
            ? lookups.Partitions
                .Select(partition => (
                    Match: ProbeSecondaryLookup(partition.Value, externalIdAttribute, unresolvedValue),
                    TypeName: candidatesByTypeId.TryGetValue(partition.Key, out var candidate) ? candidate.ObjectType.Name : partition.Key.ToString()))
                .Where(pair => pair.Match != null)
                .Select(pair => (Match: pair.Match!, pair.TypeName))
                .ToList()
            : allCandidates
                .Select(candidate => (
                    Match: lookups.Partitions.TryGetValue(candidate.ObjectType.Id, out var partition)
                        ? ProbePrimaryLookup(partition, candidate.AnchorAttribute, unresolvedValue)
                        : null,
                    TypeName: candidate.ObjectType.Name))
                .Where(pair => pair.Match != null)
                .Select(pair => (Match: pair.Match!, pair.TypeName))
                .ToList();
    }

    /// <summary>
    /// Probes one Object Type's primary external ID dictionaries for a reference value, reading the value
    /// through that type's anchor data type. A value that cannot be read as the anchor's type (text where an
    /// int is keyed, say) is simply not in that partition; with several candidate types a value legitimately
    /// parses for some and not others, so an unreadable value is never an error here. What remains unresolved
    /// is reported through the per-system unresolved-reference handling, never silently.
    /// </summary>
    private static ConnectedSystemObject? ProbePrimaryLookup(ExternalIdLookups.TypePartition partition, ConnectedSystemObjectTypeAttribute anchorAttribute, string value)
    {
        ConnectedSystemObject? match = null;
        switch (anchorAttribute.Type)
        {
            case AttributeDataType.Text:
                partition.PrimaryTextLookup?.TryGetValue(value, out match);
                break;
            case AttributeDataType.Number:
                if (int.TryParse(value, out var intValue))
                    partition.PrimaryIntLookup?.TryGetValue(intValue, out match);
                break;
            case AttributeDataType.LongNumber:
                if (long.TryParse(value, out var longValue))
                    partition.PrimaryLongLookup?.TryGetValue(longValue, out match);
                break;
            case AttributeDataType.Decimal:
                // Invariant culture: the unresolved value was written by whichever thread built it, and a
                // comma decimal separator would otherwise fail to parse here (#1283).
                if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var decimalValue))
                    partition.PrimaryDecimalLookup?.TryGetValue(decimalValue, out match);
                break;
            case AttributeDataType.Guid:
                if (Guid.TryParse(value, out var guidValue))
                    partition.PrimaryGuidLookup?.TryGetValue(guidValue, out match);
                break;
            case AttributeDataType.DateTime:
            case AttributeDataType.Binary:
            case AttributeDataType.Reference:
            case AttributeDataType.Boolean:
            case AttributeDataType.NotSet:
            default:
                throw new ArgumentOutOfRangeException(nameof(anchorAttribute), $"Attribute '{anchorAttribute.Name}' of type {anchorAttribute.Type} cannot be used for external ids.");
        }

        return match;
    }

    /// <summary>
    /// As <see cref="ProbePrimaryLookup"/>, for the secondary external ID dictionaries.
    /// </summary>
    private static ConnectedSystemObject? ProbeSecondaryLookup(ExternalIdLookups.TypePartition partition, ConnectedSystemObjectTypeAttribute secondaryAnchorAttribute, string value)
    {
        ConnectedSystemObject? match = null;
        switch (secondaryAnchorAttribute.Type)
        {
            case AttributeDataType.Text:
                partition.SecondaryTextLookup?.TryGetValue(value, out match);
                break;
            case AttributeDataType.Number:
                if (int.TryParse(value, out var intValue))
                    partition.SecondaryIntLookup?.TryGetValue(intValue, out match);
                break;
            case AttributeDataType.LongNumber:
                if (long.TryParse(value, out var longValue))
                    partition.SecondaryLongLookup?.TryGetValue(longValue, out match);
                break;
            case AttributeDataType.Decimal:
                // Invariant culture, for the same reason as the primary probe above (#1283).
                if (decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var decimalValue))
                    partition.SecondaryDecimalLookup?.TryGetValue(decimalValue, out match);
                break;
            case AttributeDataType.Guid:
                if (Guid.TryParse(value, out var guidValue))
                    partition.SecondaryGuidLookup?.TryGetValue(guidValue, out match);
                break;
            case AttributeDataType.DateTime:
            case AttributeDataType.Binary:
            case AttributeDataType.Reference:
            case AttributeDataType.Boolean:
            case AttributeDataType.NotSet:
            default:
                throw new ArgumentOutOfRangeException(nameof(secondaryAnchorAttribute), $"Attribute '{secondaryAnchorAttribute.Name}' of type {secondaryAnchorAttribute.Type} cannot be used for secondary external ids.");
        }

        return match;
    }

    /// <summary>
    /// Records a resolved reference on the attribute value.
    /// </summary>
    private static void ApplyResolvedReference(ConnectedSystemObjectAttributeValue referenceAttributeValue, ConnectedSystemObject referencedConnectedSystemObject)
    {
        var csoIdentifier = referencedConnectedSystemObject.Id != Guid.Empty
            ? referencedConnectedSystemObject.Id.ToString()
            : referencedConnectedSystemObject.ExternalIdAttributeValue?.ToString() ?? "(unknown)";
        Log.Debug("ResolveReferencesAsync: Matched an unresolved reference ({UnresolvedRef}) to CSO: {CsoIdentifier}",
            LogSanitiser.Sanitise(referenceAttributeValue.UnresolvedReferenceValue), LogSanitiser.Sanitise(csoIdentifier));
        referenceAttributeValue.ReferenceValue = referencedConnectedSystemObject;
        // Also set the FK when the referenced CSO already has a real ID (existing/updated CSOs).
        // For newly-created CSOs (Id == Guid.Empty), the FK is fixed up later in
        // CreateConnectedSystemObjectsAsync after ID pre-generation.
        if (referencedConnectedSystemObject.Id != Guid.Empty)
            referenceAttributeValue.ReferenceValueId = referencedConnectedSystemObject.Id;
    }

    /// <summary>
    /// Builds lookup dictionaries from both CSO lists for O(1) in-memory reference resolution, partitioned
    /// by Object Type (#1285). Extracts external ID attribute values once per CSO (avoiding repeated
    /// computed property access) and indexes them by value within their Object Type's partition. A duplicate
    /// anchor value within one Object Type is a genuine data error and fails fast, naming what collided; the
    /// same value on two Object Types is normal (a view over a table has the table's keys by construction).
    /// </summary>
    internal static ExternalIdLookups BuildExternalIdLookups(IReadOnlyCollection<ConnectedSystemObject> connectedSystemObjectsToBeCreated, IReadOnlyCollection<ConnectedSystemObject> connectedSystemObjectsToBeUpdated)
    {
        var lookups = new ExternalIdLookups();

        // Process both lists into the same partitions
        foreach (var csoList in new[] { connectedSystemObjectsToBeCreated, connectedSystemObjectsToBeUpdated })
        {
            foreach (var cso in csoList)
            {
                if (cso.AttributeValues.Count == 0)
                    continue;

                var partition = lookups.GetOrAddPartition(cso.Type?.Id ?? cso.TypeId);

                // Extract primary external ID value once (replicating ConnectedSystemObject.ExternalIdAttributeValue computed property logic)
                var primaryIdAttrValue = cso.AttributeValues.SingleOrDefault(q => (q.AttributeId != 0 ? q.AttributeId : q.Attribute?.Id) == cso.ExternalIdAttributeId);
                if (primaryIdAttrValue != null)
                {
                    // Determine data type from the attribute definition
                    var attrType = primaryIdAttrValue.Attribute?.Type;
                    if (attrType != null)
                    {
                        // The attrType guard above proves Attribute is not null; Name is required by the model.
                        var attributeName = primaryIdAttrValue.Attribute!.Name;
                        switch (attrType)
                        {
                            case AttributeDataType.Text when !string.IsNullOrEmpty(primaryIdAttrValue.StringValue):
                                // Same thing? Ignoring case unless the anchor is case-exact (#2051), as the database fallback.
                                partition.PrimaryTextLookup ??= new Dictionary<string, ConnectedSystemObject>(IdentifierKey.Comparer(primaryIdAttrValue.Attribute.CaseExact));
                                if (!partition.PrimaryTextLookup.TryAdd(primaryIdAttrValue.StringValue, cso))
                                    throw DuplicateAnchorValueError(cso, attributeName, primaryIdAttrValue.StringValue, secondary: false);
                                break;
                            case AttributeDataType.Number when primaryIdAttrValue.IntValue.HasValue:
                                partition.PrimaryIntLookup ??= new Dictionary<int, ConnectedSystemObject>();
                                if (!partition.PrimaryIntLookup.TryAdd(primaryIdAttrValue.IntValue.Value, cso))
                                    throw DuplicateAnchorValueError(cso, attributeName, primaryIdAttrValue.IntValue.Value.ToString(), secondary: false);
                                break;
                            case AttributeDataType.LongNumber when primaryIdAttrValue.LongValue.HasValue:
                                partition.PrimaryLongLookup ??= new Dictionary<long, ConnectedSystemObject>();
                                if (!partition.PrimaryLongLookup.TryAdd(primaryIdAttrValue.LongValue.Value, cso))
                                    throw DuplicateAnchorValueError(cso, attributeName, primaryIdAttrValue.LongValue.Value.ToString(), secondary: false);
                                break;
                            case AttributeDataType.Decimal when primaryIdAttrValue.DecimalValue.HasValue:
                                partition.PrimaryDecimalLookup ??= new Dictionary<decimal, ConnectedSystemObject>();
                                if (!partition.PrimaryDecimalLookup.TryAdd(primaryIdAttrValue.DecimalValue.Value, cso))
                                    throw DuplicateAnchorValueError(cso, attributeName, ExternalIdValue.ToCanonicalString(primaryIdAttrValue.DecimalValue.Value), secondary: false);
                                break;
                            case AttributeDataType.Guid when primaryIdAttrValue.GuidValue.HasValue:
                                partition.PrimaryGuidLookup ??= new Dictionary<Guid, ConnectedSystemObject>();
                                if (!partition.PrimaryGuidLookup.TryAdd(primaryIdAttrValue.GuidValue.Value, cso))
                                    throw DuplicateAnchorValueError(cso, attributeName, primaryIdAttrValue.GuidValue.Value.ToString(), secondary: false);
                                break;
                        }
                    }
                }

                // Extract secondary external ID value once (replicating ConnectedSystemObject.SecondaryExternalIdAttributeValue computed property logic)
                if (cso.SecondaryExternalIdAttributeId.HasValue)
                {
                    var secondaryIdAttrValue = cso.AttributeValues.SingleOrDefault(q => (q.AttributeId != 0 ? q.AttributeId : q.Attribute?.Id) == cso.SecondaryExternalIdAttributeId);
                    if (secondaryIdAttrValue != null)
                    {
                        var attrType2 = secondaryIdAttrValue.Attribute?.Type;
                        if (attrType2 != null)
                        {
                            // The attrType2 guard above proves Attribute is not null; Name is required by the model.
                            var attributeName = secondaryIdAttrValue.Attribute!.Name;
                            switch (attrType2)
                            {
                                case AttributeDataType.Text when !string.IsNullOrEmpty(secondaryIdAttrValue.StringValue):
                                    // Same thing? Ignoring case unless the anchor is case-exact (#2051): LDAP Distinguished
                                    // Names are case-insensitive per RFC 4514. The SQL fixup (FixupCrossBatchReferenceIdsAsync)
                                    // follows the same declaration, so in-memory resolution succeeds wherever it would, avoiding
                                    // the expensive post-import SQL fixup.
                                    partition.SecondaryTextLookup ??= new Dictionary<string, ConnectedSystemObject>(IdentifierKey.Comparer(secondaryIdAttrValue.Attribute.CaseExact));
                                    if (!partition.SecondaryTextLookup.TryAdd(secondaryIdAttrValue.StringValue, cso))
                                        throw DuplicateAnchorValueError(cso, attributeName, secondaryIdAttrValue.StringValue, secondary: true);
                                    break;
                                case AttributeDataType.Number when secondaryIdAttrValue.IntValue.HasValue:
                                    partition.SecondaryIntLookup ??= new Dictionary<int, ConnectedSystemObject>();
                                    if (!partition.SecondaryIntLookup.TryAdd(secondaryIdAttrValue.IntValue.Value, cso))
                                        throw DuplicateAnchorValueError(cso, attributeName, secondaryIdAttrValue.IntValue.Value.ToString(), secondary: true);
                                    break;
                                case AttributeDataType.LongNumber when secondaryIdAttrValue.LongValue.HasValue:
                                    partition.SecondaryLongLookup ??= new Dictionary<long, ConnectedSystemObject>();
                                    if (!partition.SecondaryLongLookup.TryAdd(secondaryIdAttrValue.LongValue.Value, cso))
                                        throw DuplicateAnchorValueError(cso, attributeName, secondaryIdAttrValue.LongValue.Value.ToString(), secondary: true);
                                    break;
                                case AttributeDataType.Decimal when secondaryIdAttrValue.DecimalValue.HasValue:
                                    partition.SecondaryDecimalLookup ??= new Dictionary<decimal, ConnectedSystemObject>();
                                    if (!partition.SecondaryDecimalLookup.TryAdd(secondaryIdAttrValue.DecimalValue.Value, cso))
                                        throw DuplicateAnchorValueError(cso, attributeName, ExternalIdValue.ToCanonicalString(secondaryIdAttrValue.DecimalValue.Value), secondary: true);
                                    break;
                                case AttributeDataType.Guid when secondaryIdAttrValue.GuidValue.HasValue:
                                    partition.SecondaryGuidLookup ??= new Dictionary<Guid, ConnectedSystemObject>();
                                    if (!partition.SecondaryGuidLookup.TryAdd(secondaryIdAttrValue.GuidValue.Value, cso))
                                        throw DuplicateAnchorValueError(cso, attributeName, secondaryIdAttrValue.GuidValue.Value.ToString(), secondary: true);
                                    break;
                            }
                        }
                    }
                }
            }
        }

        return lookups;
    }

    /// <summary>
    /// A duplicate anchor value within one Object Type is a genuine data error: synchronisation integrity
    /// demands a fast, hard failure, and the message names the Object Type, the anchor attribute and the
    /// value so an administrator can act on it (#1285).
    /// </summary>
    private static InvalidOperationException DuplicateAnchorValueError(ConnectedSystemObject cso, string attributeName, string value, bool secondary) =>
        new($"Duplicate {(secondary ? "Secondary External ID" : "External ID")} value '{value}' within Object Type '{cso.Type?.Name ?? cso.TypeId.ToString()}' (attribute '{attributeName}'). External ID values must be unique within an Object Type; another object of this type already carries this value.");

    /// <summary>
    /// Holds pre-built lookup dictionaries for O(1) in-memory reference resolution, partitioned by Object
    /// Type (#1285): two Object Types in one Connected System may legitimately share an anchor value space
    /// (a view over a table has the table's keys by construction), so a value is only unique within its type.
    /// </summary>
    internal sealed class ExternalIdLookups
    {
        /// <summary>Per-Object-Type partitions, keyed by Object Type id.</summary>
        public Dictionary<int, TypePartition> Partitions { get; } = [];

        public TypePartition GetOrAddPartition(int objectTypeId)
        {
            if (!Partitions.TryGetValue(objectTypeId, out var partition))
            {
                partition = new TypePartition();
                Partitions[objectTypeId] = partition;
            }

            return partition;
        }

        /// <summary>
        /// One Object Type's external ID dictionaries. The text dictionaries ignore case unless their anchor
        /// attribute is case-exact, per the case sensitivity policy (#2051). Decimal
        /// dictionaries key on the decimal itself, not its canonical string: equal decimals hash equally
        /// regardless of scale, so 4200.00m and 4200m are the same key without normalising (#1283).
        /// Only the dictionaries needed for the data types present in the import are initialised.
        /// </summary>
        internal sealed class TypePartition
        {
            public Dictionary<string, ConnectedSystemObject>? PrimaryTextLookup { get; set; }
            public Dictionary<int, ConnectedSystemObject>? PrimaryIntLookup { get; set; }
            public Dictionary<long, ConnectedSystemObject>? PrimaryLongLookup { get; set; }
            public Dictionary<decimal, ConnectedSystemObject>? PrimaryDecimalLookup { get; set; }
            public Dictionary<Guid, ConnectedSystemObject>? PrimaryGuidLookup { get; set; }
            public Dictionary<string, ConnectedSystemObject>? SecondaryTextLookup { get; set; }
            public Dictionary<int, ConnectedSystemObject>? SecondaryIntLookup { get; set; }
            public Dictionary<long, ConnectedSystemObject>? SecondaryLongLookup { get; set; }
            public Dictionary<decimal, ConnectedSystemObject>? SecondaryDecimalLookup { get; set; }
            public Dictionary<Guid, ConnectedSystemObject>? SecondaryGuidLookup { get; set; }
        }
    }

    /// <summary>
    /// Judges every change on this Connected System held until an Initial Password is delivered whose Connected System
    /// Object this import did not reconcile (#2039), after ordinary reconciliation has judged the ones it did. Without
    /// this a hold is judged only by an import that returns its account, and an unchanged account is returned by
    /// neither import type: a Full Import skips it by its content hash (the confirming import stamped the disabled
    /// state it holds through the hold), and a Delta Import never returns it. A password that then expires or is
    /// cancelled (a change to the password, not the account), or is delivered without enabling the account, would
    /// leave the change held for ever: the account disabled, nothing reported, and Drift Detection never correcting
    /// its enabled state.
    /// <para>
    /// Each such change is held while a password is still owed to the object's Metaverse Object and released otherwise,
    /// silently and exactly as reconciliation releases it (<see cref="ISyncEngine.JudgeChangesAwaitingInitialPasswordNotReconciled"/>),
    /// and nothing else on those objects is confirmed or retried: their values may predate the export. One set-based
    /// query per run, answered from the partial index on the flag, so a Connected System with nothing held pays only
    /// that; then one owed-password lookup for all of them, and a Pending Export load only for the objects to release.
    /// </para>
    /// </summary>
    /// <param name="reconciledIds">The ids of the objects this import updated, which reconciliation has judged.</param>
    private async Task JudgeUnreconciledInitialPasswordHoldsAsync(IReadOnlySet<Guid> reconciledIds)
    {
        var holds = await _syncRepo.GetInitialPasswordHoldSummariesAsync(_connectedSystem.Id);
        if (holds.Count == 0)
            return;

        var unreconciled = holds.Where(hold => !reconciledIds.Contains(hold.ConnectedSystemObjectId)).ToList();
        if (unreconciled.Count == 0)
            return;

        // An object joined to no Metaverse Object is owed nothing, and is released without a lookup.
        var metaverseObjectIds = unreconciled
            .Where(hold => hold.MetaverseObjectId.HasValue)
            .Select(hold => hold.MetaverseObjectId!.Value)
            .Distinct()
            .ToList();
        var owed = metaverseObjectIds.Count == 0
            ? new HashSet<Guid>()
            : await _syncRepo.GetMetaverseObjectIdsOwedPasswordAsync(_connectedSystem.Id, metaverseObjectIds);

        // Still owed when the import began reading: delivered since, so the values JIM holds may predate it. The next
        // import judges it.
        owed.UnionWith(_metaverseObjectsOwedPasswordAtImportStart);

        // Only the objects with nothing owed are loaded and judged; a change still owed a password stays exactly as it is,
        // which is what judging it would do, so the ordinary case loads nothing more.
        var metaverseObjectIdByConnectedSystemObjectId = unreconciled
            .GroupBy(hold => hold.ConnectedSystemObjectId)
            .ToDictionary(group => group.Key, group => group.First().MetaverseObjectId);
        var toRelease = metaverseObjectIdByConnectedSystemObjectId
            .Where(entry => entry.Value is not { } metaverseObjectId || !owed.Contains(metaverseObjectId))
            .Select(entry => entry.Key)
            .ToHashSet();
        var stillOwedCount = unreconciled.Count(hold => !toRelease.Contains(hold.ConnectedSystemObjectId));

        var releasedCount = 0;
        if (toRelease.Count > 0)
        {
            var pendingExportsByConnectedSystemObjectId = await _syncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(toRelease);
            var pendingExportsToUpdate = new List<PendingExport>();
            foreach (var (connectedSystemObjectId, pendingExport) in pendingExportsByConnectedSystemObjectId)
            {
                var result = new PendingExportReconciliationResult();
                _syncEngine.JudgeChangesAwaitingInitialPasswordNotReconciled(connectedSystemObjectId,
                    metaverseObjectIdByConnectedSystemObjectId.GetValueOrDefault(connectedSystemObjectId), pendingExport, result, owed);

                releasedCount += result.ReleasedChanges.Count;
                if (result.PendingExportToUpdate != null)
                    pendingExportsToUpdate.Add(result.PendingExportToUpdate);
            }

            // Persisted exactly as reconciliation persists a release. No item is raised: the interim value was written on
            // purpose, so this is not an unconfirmed export.
            await _syncRepo.UpdateUntrackedPendingExportsAsync(pendingExportsToUpdate);
        }

        // Anything neither still owed nor released sits on a Pending Export reconciliation leaves alone (Parked or
        // Executing), and is left alone here too.
        Log.Information("JudgeUnreconciledInitialPasswordHoldsAsync: Judged {Count} change(s) held until an Initial Password is delivered on " +
            "Connected System Object(s) this import did not return. Still held (Initial Password owed): {Held}, " +
            "Released (no Initial Password owed): {Released}, Left on a Parked or Executing export: {Left}",
            unreconciled.Count, stillOwedCount, releasedCount, unreconciled.Count - stillOwedCount - releasedCount);
    }

    /// <summary>
    /// Judges every connector-defined change on this Connected System awaiting Exchange (#2021) whose object no longer has
    /// a change on the Exchange queue and which this import did not reconcile, after ordinary reconciliation has judged
    /// the ones it did. A queued change withdrawn or deleted without Exchange touching the object changes nothing a
    /// Delta Import would report, and a Full Import skips the unchanged object by its hash, so without this the hold
    /// would wait for ever on a queued change that no longer exists.
    /// <para>
    /// Each is confirmed if the object's last imported value shows it, and otherwise released to be sent again
    /// (<see cref="ISyncEngine.JudgeChangesAwaitingExchangeNotReconciled"/>); nothing else on those objects is touched.
    /// One set-based query per run, answered from the partial index on the flag, so a Connected System with nothing
    /// held pays only that; the objects and their Pending Exports are read only for the holds it names. A release is
    /// not reported as an item, since the import did not read the object: the next export sends it again and records it.
    /// </para>
    /// </summary>
    /// <param name="reconciledIds">The ids of the objects this import updated, which reconciliation has judged.</param>
    private async Task JudgeUnreconciledExchangeHoldsAsync(IReadOnlySet<Guid> reconciledIds)
    {
        var released = await _syncRepo.GetConnectedSystemObjectIdsWithReleasedExchangeHoldsAsync(_connectedSystem.Id);
        if (released.Count == 0)
            return;

        released.ExceptWith(reconciledIds);

        // Still queued when the import began reading: delivered since, so the values JIM holds may predate it. The next
        // import judges it.
        released.ExceptWith(_exchangeHoldsQueuedAtImportStart);
        if (released.Count == 0)
            return;

        var connectedSystemObjects = (await _syncRepo.GetConnectedSystemObjectsByIdsNoTrackingAsync(_connectedSystem.Id, released))
            .ToDictionary(cso => cso.Id);
        var pendingExportsByConnectedSystemObjectId = await _syncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(released);

        var pendingExportsToDelete = new List<PendingExport>();
        var pendingExportsToUpdate = new List<PendingExport>();
        var confirmedChangesToDelete = new List<PendingExportAttributeValueChange>();
        var confirmed = 0;
        var retried = 0;
        foreach (var (connectedSystemObjectId, pendingExport) in pendingExportsByConnectedSystemObjectId)
        {
            if (!connectedSystemObjects.TryGetValue(connectedSystemObjectId, out var cso))
                continue;

            var result = new PendingExportReconciliationResult();
            _syncEngine.JudgeChangesAwaitingExchangeNotReconciled(cso, pendingExport, result);
            confirmed += result.ConfirmedChanges.Count;
            retried += result.RetryChanges.Count;

            if (result.PendingExportToDelete != null)
            {
                pendingExportsToDelete.Add(result.PendingExportToDelete);
            }
            else if (result.PendingExportToUpdate != null)
            {
                pendingExportsToUpdate.Add(result.PendingExportToUpdate);
                confirmedChangesToDelete.AddRange(result.ConfirmedChanges);
            }
        }

        // Persisted exactly as reconciliation persists its outcomes.
        if (pendingExportsToDelete.Count > 0)
            await _syncRepo.DeleteUntrackedPendingExportsAsync(pendingExportsToDelete);
        if (confirmedChangesToDelete.Count > 0)
            await _syncRepo.DeleteUntrackedPendingExportAttributeValueChangesAsync(confirmedChangesToDelete);
        if (pendingExportsToUpdate.Count > 0)
            await _syncRepo.UpdateUntrackedPendingExportsAsync(pendingExportsToUpdate);

        // Anything neither confirmed nor retried sits on a Pending Export reconciliation leaves alone (a Create no import
        // has confirmed, or a Parked or Executing export), or on an object that has gone, and is left alone here too.
        Log.Information("JudgeUnreconciledExchangeHoldsAsync: Judged change(s) awaiting Exchange on {Count} Connected System Object(s) this import " +
            "did not return and which have no change left on the Exchange queue. Confirmed: {Confirmed}, Not confirmed and sent again at the next " +
            "export: {Retried}, Pending Exports completed: {Deleted}", released.Count, confirmed, retried, pendingExportsToDelete.Count);
        if (retried > 0)
        {
            Log.Warning("JudgeUnreconciledExchangeHoldsAsync: {Retried} change(s) awaiting Exchange on Connected System {ConnectedSystemId} are no longer " +
                "queued for Exchange and the last import does not show them; they will be exported again. Connected System Objects: {ConnectedSystemObjectIds}",
                retried, _connectedSystem.Id, string.Join(", ", pendingExportsToUpdate.Select(pe => pe.ConnectedSystemObjectId)));
        }
    }

    /// <summary>
    /// Records the holds standing before the Connector reads anything (#2021, #2039): which objects have a change awaiting
    /// Exchange still on the Exchange queue, and which Metaverse Objects are still owed an Initial Password. The lanes run
    /// alongside the import, so a delivery can land after the import has read an object and before reconciliation asks
    /// whether it is still owed; judging the change then would compare it with values read before the delivery (the AD
    /// lab saw a shared mailbox reported unconfirmed this way). Reconciliation and the after-import judges keep holding
    /// anything held at this point, and the next import judges it against what the delivery wrote. Two set-based reads,
    /// each answered from a partial index on its flag, so a Connected System with nothing held pays only those.
    /// </summary>
    private async Task RecordHoldsStandingAtImportStartAsync()
    {
        // Likewise which exports the import is too early to judge, for an eventually consistent Connected System (#3210).
        RecordExportSettlingCutoffAtImportStart();

        // And which objects have an exported change this import must judge whether or not it returns the object: for every
        // Connected System, each with a change an earlier import found not confirmed, which every import reports again
        // until one shows it (#3247); for an eventually consistent one, also each with a change no import has judged since
        // it was sent (#3224). One read, answered from a partial index on the first kind, so an import with nothing
        // outstanding pays next to nothing.
        var awaitingConfirmation = await _syncRepo.GetExportAwaitingConfirmationSummariesAsync(
            _connectedSystem.Id, includeChangesAwaitingFirstJudgement: _exportSettlingCutoff != null, _connectedSystemRunProfile.Partition?.Id);
        _exportsAwaitingConfirmationAtImportStart = awaitingConfirmation.Select(awaiting => awaiting.ConnectedSystemObjectId).ToHashSet();
        // Only the objects awaiting their first judgement are handed to a Connector to read again (#3224): one an import
        // has already found not confirmed is reported again from what JIM holds, and sent again at the next export.
        _exportAwaitingConfirmationSummaries = awaitingConfirmation.Where(awaiting => awaiting.AwaitsFirstJudgement).ToList();
        if (_exportsAwaitingConfirmationAtImportStart.Count > 0)
            Log.Debug("RecordHoldsStandingAtImportStartAsync: Connected System {ConnectedSystemId} starts its import with {Count} object(s) holding " +
                "an exported change still to be confirmed ({AwaitingFirstJudgement} not judged since sent); each is judged by this import whether " +
                "or not it returns the object", _connectedSystem.Id, _exportsAwaitingConfirmationAtImportStart.Count, _exportAwaitingConfirmationSummaries.Count);

        _exchangeHoldsQueuedAtImportStart = await _syncRepo.GetConnectedSystemObjectIdsWithQueuedExchangeHoldsAsync(_connectedSystem.Id);

        var passwordHolds = await _syncRepo.GetInitialPasswordHoldSummariesAsync(_connectedSystem.Id);
        var heldMetaverseObjectIds = passwordHolds
            .Where(hold => hold.MetaverseObjectId.HasValue)
            .Select(hold => hold.MetaverseObjectId!.Value)
            .Distinct()
            .ToList();
        _metaverseObjectsOwedPasswordAtImportStart = heldMetaverseObjectIds.Count == 0
            ? new HashSet<Guid>()
            : await _syncRepo.GetMetaverseObjectIdsOwedPasswordAsync(_connectedSystem.Id, heldMetaverseObjectIds);

        if (_exchangeHoldsQueuedAtImportStart.Count > 0 || _metaverseObjectsOwedPasswordAtImportStart.Count > 0)
            Log.Debug("RecordHoldsStandingAtImportStartAsync: Connected System {ConnectedSystemId} starts its import with {ExchangeHolds} object(s) " +
                "holding a change Exchange still owes and {PasswordHolds} Metaverse Object(s) still owed an Initial Password; they stay held this import",
                _connectedSystem.Id, _exchangeHoldsQueuedAtImportStart.Count, _metaverseObjectsOwedPasswordAtImportStart.Count);
    }

    /// <summary>
    /// The objects among this page's that still have a change on the Exchange queue (#2021), for the engine to hold or
    /// judge a connector-defined change awaiting Exchange. Queries only when the page holds such a change, so a page
    /// (and a Connected System) with none never pays for the lookup; returns null then, which the engine never reads
    /// because nothing is flagged.
    /// </summary>
    private async Task<IReadOnlySet<Guid>?> GetConnectedSystemObjectIdsWithExchangeChangeForPageAsync(
        IReadOnlyCollection<ConnectedSystemObject> pageCsos,
        IReadOnlyDictionary<Guid, PendingExport> pendingExportsByCsoId)
    {
        var csoIdsWithAFlaggedChange = pageCsos
            .Where(cso => pendingExportsByCsoId.TryGetValue(cso.Id, out var pendingExport) &&
                pendingExport.AttributeValueChanges.Any(SyncEngine.IsAwaitingExchange))
            .Select(cso => cso.Id)
            .ToList();
        if (csoIdsWithAFlaggedChange.Count == 0)
            return null;

        // Queued now, or queued when the import began reading: a change delivered since may postdate what was read.
        var queued = await _syncRepo.GetConnectedSystemObjectIdsWithExchangeChangeAsync(_connectedSystem.Id, csoIdsWithAFlaggedChange);
        queued.UnionWith(_exchangeHoldsQueuedAtImportStart);
        return queued;
    }

    /// <summary>
    /// The Metaverse Objects among this page's accounts still owed a password on this Connected System (#2039), for the
    /// engine to hold or release a change written with an interim value until an Initial Password is delivered. Queries
    /// only when the page holds such a change, so a page (and a deployment) with none never pays for the lookup; returns
    /// null then, which the engine never reads because nothing is flagged.
    /// </summary>
    private async Task<IReadOnlySet<Guid>?> GetMetaverseObjectIdsOwedPasswordForPageAsync(
        IReadOnlyCollection<ConnectedSystemObject> pageCsos,
        IReadOnlyDictionary<Guid, PendingExport> pendingExportsByCsoId)
    {
        var csosWithAFlaggedChange = pageCsos
            .Where(cso => pendingExportsByCsoId.TryGetValue(cso.Id, out var pendingExport) &&
                pendingExport.AttributeValueChanges.Any(SyncEngine.IsAwaitingInitialPassword))
            .ToList();
        if (csosWithAFlaggedChange.Count == 0)
            return null;

        // A flagged change on an object with no Metaverse Object is owed nothing and is released without a lookup.
        var metaverseObjectIds = csosWithAFlaggedChange
            .Where(cso => cso.MetaverseObjectId.HasValue)
            .Select(cso => cso.MetaverseObjectId!.Value)
            .Distinct()
            .ToList();
        if (metaverseObjectIds.Count == 0)
            return new HashSet<Guid>();

        // Owed now, or owed when the import began reading: a password delivered since may postdate what was read.
        var owed = await _syncRepo.GetMetaverseObjectIdsOwedPasswordAsync(_connectedSystem.Id, metaverseObjectIds);
        owed.UnionWith(_metaverseObjectsOwedPasswordAtImportStart);
        return owed;
    }
}
