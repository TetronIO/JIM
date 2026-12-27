// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Resources;
using JIM.Application.Localisation;
using System.Data.Common;
using System.Globalization;
using JIM.Application;
using JIM.Application.Diagnostics;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Application.Staging;
using JIM.Application.UniqueValues;
using JIM.Application.Utilities;
using JIM.Models.Expressions;
using JIM.Models.Interfaces;
using JIM.Application.Servers;
using JIM.Application.Services;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.Logic;
using JIM.Models.Localisation;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.Models.Sync;
using JIM.Utilities;
using JIM.Data.Repositories;
using JIM.Worker.Models;
using JIM.Worker.UniqueValues;
using Serilog;

namespace JIM.Worker.Processors;

/// <summary>
/// Abstract base class containing shared logic for Full Sync and Delta Sync processors.
/// Both sync types perform the same core operations (join, project, Attribute Flow, export evaluation)
/// but differ in which CSOs they process:
/// - Full Sync: processes ALL CSOs in the Connected System
/// - Delta Sync: processes only CSOs modified since the last sync (based on LastUpdated timestamp)
/// </summary>
public abstract class SyncTaskProcessorBase
{
    protected readonly ISyncEngine _syncEngine;
    protected readonly ISyncServer _syncServer;
    protected readonly ISyncRepository _syncRepo;
    protected readonly ConnectedSystem _connectedSystem;
    protected readonly ConnectedSystemRunProfile _connectedSystemRunProfile;
    protected readonly Activity _activity;
    protected readonly CancellationTokenSource _cancellationTokenSource;
    protected List<ConnectedSystemObjectType>? _objectTypes;
    protected ExportEvaluationCache? _exportEvaluationCache;

    // Run-scoped export evaluation cache for reference recall staging (#1003), built once per run.
    // A separate instance from _exportEvaluationCache because each cache's per-page refresh loads a
    // different Metaverse Object set, and sharing one would let each refresh clobber the other's
    // lookups. Eliminates the per-flush Synchronisation Rule reload inside StageReferenceRecallExportsAsync.
    protected ExportEvaluationCache? _recallExportEvaluationCache;

    // Cache for drift detection: maps (ConnectedSystemId, MvoAttributeId) to import mappings
    // Used to check if a Connected System is a legitimate contributor for an attribute
    protected Dictionary<(int ConnectedSystemId, int MvoAttributeId), List<SyncRuleMapping>>? _importMappingCache;

    // Cache of export rules for drift detection (filtered to EnforceState = true)
    protected List<SyncRule>? _driftDetectionExportRules;
    protected List<SyncRule>? _driftCoveringExportRules;

    // Per-run attribute priority context (#91): contributors per (Metaverse Object Type, Metaverse Attribute) across
    // all Connected Systems, backing the inline incumbent-comparison gate in the attribute-flow engine. Null until
    // built. Built with null assertions disabled until the NullValue read-query filter lands, so the gate (priority
    // resolution among value contributors) is live but no asserted-null markers are written yet.
    protected AttributePriorityContext? _attributePriorityContext;

    // Per-run recall gate (#1570): whether any remaining joined system is still a contributing source for a
    // disconnecting Metaverse Object's type. Created lazily at first disconnection; caches the rule map for the run.
    protected RemainingImportSourceEvaluator? _remainingImportSourceEvaluator;

    // Aggregate no-net-change counts for the entire sync run
    // Note: Target CSO attribute values for no-net-change detection are now pre-loaded in ExportEvaluationCache
    // (built at sync start) rather than per-page, since we need target system CSO attributes not source CSO attributes.
    protected int _totalCsoAlreadyCurrentCount;

    // Page-wide Metaverse Object identity map (#1612): resolves every load of a given MVO row, within one
    // sync page, onto a single canonical CLR instance. See MetaverseObjectPageIdentityMap's own remarks for
    // why this is needed (Pass 1's obsoletion-driven deletion markers and Pass 2's separate matching-rule
    // load can otherwise return distinct instances of the same row) and ClearPageTrackingState below for
    // its lifetime, which must track the EF change tracker's exactly.
    protected readonly MetaverseObjectPageIdentityMap _mvoIdentityMap = new();

    // Contributor re-election's read of a Metaverse Object's joined Connected System Objects, batched a page at a time
    // once a page has several to re-elect (#3059). Started per page by BeginReElectionPage, alongside the change
    // tracker's lifetime, since the objects it holds are tracked.
    private readonly ReElectionSurvivorLookup _reElectionSurvivors;

    // Batch collections for deferred MVO persistence and export evaluation
    protected readonly List<MetaverseObject> _pendingMvoCreates = [];

    // The Metaverse Objects this page created ahead of its transaction and has not yet published (#2848): what the page
    // publishes as it commits, or removes if it fails. See FlushPageStateAsync.
    private readonly List<Guid> _pageUnpublishedMvoIds = [];
    protected readonly List<MetaverseObject> _pendingMvoUpdates = [];

    // Side index for QueueMvoForUpdate's Id membership check: a page can hold thousands of Metaverse
    // Objects, and FindIndex over _pendingMvoUpdates on every queue call would make queueing O(n) per call
    // (O(n^2)) over a page. Kept in lockstep with _pendingMvoUpdates: every Add goes through
    // QueueMvoForUpdate, and both are cleared together in PersistPendingMetaverseObjectsAsync.
    private readonly HashSet<Guid> _pendingMvoUpdateIds = [];
    protected readonly List<(MetaverseObject Mvo, List<MetaverseObjectAttributeValue> ChangedAttributes, HashSet<MetaverseObjectAttributeValue>? RemovedAttributes)> _pendingExportEvaluations = [];

    // Batch collections for deferred Pending Export operations (avoid per-CSO database calls)
    protected readonly List<JIM.Models.Transactional.PendingExport> _pendingExportsToCreate = [];
    protected readonly List<JIM.Models.Transactional.PendingExport> _pendingExportsToDelete = [];
    protected readonly List<JIM.Models.Transactional.PendingExport> _pendingExportsToUpdate = [];

    // Page-scoped set of joined, non-PendingProvisioning target CSO ids whose (Metaverse Object,
    // export rule) pair passed the scope gate during this page's export evaluation (#1018).
    // A full desired-state evaluation asserts the target object should exist even when it stages no
    // attribute changes, so any Pending-status Delete Pending Export surviving for one of these CSOs
    // is a stale deprovision from an earlier scope-out and is cancelled at the page flush.
    private readonly HashSet<Guid> _inScopeEvaluatedCsoIds = [];

    // Page-scoped set of target CSO ids deprovisioned during this page (a Delete Pending Export was
    // staged or reused by out-of-scope evaluation). Excluded from stale Delete Pending Export
    // cancellation so a same-page scope-out, including multi-rule same-system conflicts where another
    // export rule still has the Metaverse Object in scope, keeps its Delete (#1018).
    private readonly HashSet<Guid> _deprovisionedCsoIdsThisPage = [];

    // Batch collection for deferred CSO join-state updates (MetaverseObjectId, JoinType, DateJoined and the join
    // record): a projection, a join, and a join released by an out-of-scope Disconnect all queue the CSO here.
    // CSO scalar property changes are NOT detected by EF during sync because AutoDetectChangesEnabled is
    // disabled at page boundaries for performance. Without explicit persistence, JoinType stays as NotJoined
    // and DateJoined stays null in the database after projection or join, and a released join keeps its
    // Metaverse Object and join record.
    protected readonly List<ConnectedSystemObject> _pendingCsoJoinUpdates = [];

    // Objects waiting to be provisioned that an import join took the place of this page (#3318), keyed by the id of the
    // object joined in their place: removed, with their Create, at page flush, before the joins are written, so the
    // join lands in the slot they leave; and read by the joined object's outcome, which records the replacement.
    protected readonly Dictionary<Guid, (ConnectedSystemObject Waiting, MetaverseObject Mvo)> _replacedPendingProvisionings = [];

    // What each expression-sourced Object Matching Rule computes for the unjoined objects of a type, built the first time
    // a join's check for a shared match needs it (#3327) and kept for the run, as export matching keeps its own. Objects
    // joined since it was built are passed over when loaded, as no longer unjoined.
    private readonly Dictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExpressionMatchValueIndex> _sharedMatchExpressionIndexes = [];

    // Batch collection of CSO ids that carried the Temporal Scope Reconciler flag (ScopeReviewPending, #892) and
    // have now been re-evaluated in Pass 2. The flag is cleared for these at page flush so the reconciler does not
    // keep re-flagging an object that is back in agreement.
    protected readonly List<Guid> _pendingScopeReviewClears = [];

    // Metaverse-Derived Attribute Flows (#1750, "Position 2"): for each Metaverse Object whose attributes changed this
    // page, the OTHER Connected Systems hosting a derived flow that reads a changed attribute. Held against the object
    // instance rather than its id, because an object projected on this page has no id until the page flush persists
    // it; resolved and applied there as one bulk mark (MarkConnectedSystemObjectsDerivedInputChangePendingAsync).
    private readonly List<(MetaverseObject Mvo, int ConnectedSystemId)> _pendingDerivedInputMarks = [];

    // This system's Connected System Objects that carried the derived-input mark and whose Pass 2 processing
    // completed without error; cleared in bulk at page flush (the ScopeReviewPending fail-safe pattern), and only
    // while the row version is unchanged since the page load (_markedSeenRowVersions).
    private readonly HashSet<Guid> _pendingDerivedInputClears = [];

    // This system's Connected System Objects that carried the synchronisation-pending mark (#2092) and that this run
    // processed (errored objects included: the run has passed them, as the watermark always did). Cleared at page
    // flush under the same row-version guard, folded into the join-state write for objects that have one, so that
    // write's own move of the row version cannot defeat the guard.
    private readonly HashSet<Guid> _pendingSynchronisationPendingClears = [];

    // This system's Connected System Objects held back this page because a surviving contributor's scope could not be
    // decided (#2336): an obsoletion, a scope exit or a value withdrawal left undone, keyed by object id, with the
    // Metaverse Object the object stays joined to. What would let it finish is a Full Import of the OTHER system, which
    // writes only that system's objects, so nothing would otherwise select it for this system's next Delta
    // Synchronisation (#2343). It keeps the synchronisation-pending mark (#2092) instead: never cleared by this run, and
    // set at page flush when it was not already carried. Addressed by join, which the unique join index makes exact.
    private readonly Dictionary<Guid, MetaverseObject> _pendingHeldBackMarks = [];

    // The shared-match record (#3334) of each Connected System Object this page changes it for: the Metaverse Object an
    // ambiguous import match (#3327) left it unjoined beside another object for, on that object and on every object the
    // match named, or null where an object carrying a record was processed without that refusal. Last write wins, so an
    // object a later ambiguity names keeps the record although its own processing cleared it. Written at page flush after
    // the guarded mark clears; a Delta Synchronisation reads it to process an object's partners with it.
    private readonly Dictionary<Guid, Guid?> _pendingSharedMatchRecords = [];

    // The row version (xmin) of each marked Connected System Object on the current page (either mark), as the page
    // load read it. Captured by CaptureMarkedRowVersions straight after the load, before this run writes anything,
    // because an EF save of a tracked object refreshes its xmin to this run's own write, which would defeat the guard.
    private readonly Dictionary<Guid, uint> _markedSeenRowVersions = [];

    // Connected System Objects on the current page whose derived pass returned an Attribute Flow error (for example
    // Missing Input Behaviour "Fail the mapping" on an mv input). Decision 10: a derived-flow error fails the object,
    // so its mark is kept and the next run re-evaluates it and reports the error again, rather than leaving a stale
    // derived value that nothing revisits.
    private readonly HashSet<Guid> _derivedFlowErroredCsoIds = [];

    // Run totals for the end-of-run summary (Synchronisation Integrity: summary statistics for every batch operation).
    private int _derivedInputMarksSet;
    private int _derivedInputMarksCleared;
    private int _derivedInputMarksKept;
    private int _synchronisationPendingMarksCleared;
    private int _synchronisationPendingMarksKept;
    private int _heldBackObjectsMarked;

    // Batch collection for deferred provisioning CSO creation (avoid per-CSO database calls)
    protected readonly List<ConnectedSystemObject> _provisioningCsosToCreate = [];

    // The page's changes to the export rule coverage record (#2826), written by the page flush. Coverage of an account the
    // page is creating is held apart until the flush creates it: a creation cancelled in between takes its coverage with it.
    private readonly List<ExportRuleCoverage> _exportRuleCoverageStarted = [];
    private readonly List<ExportRuleCoverage> _provisionedAccountCoverageStarted = [];
    private readonly List<(Guid ConnectedSystemObjectId, int SyncRuleId)> _exportRuleCoverageEnded = [];

    // The accounts each export rule left alone this run because it never covered them and no export rule manages them
    // (#3170), by rule: summarised once per rule at the end of the run, never per object.
    private readonly Dictionary<int, (string Name, HashSet<Guid> AccountIds)> _neverCoveredAccountsByRule = [];

    // The export rules met this run whose coverage JIM has not finished recording (#3170): warned about once per rule per run.
    private readonly Dictionary<int, string> _rulesWithUnrecordedCoverage = [];

    // Batch collection for deferred CSO deletions (avoid per-CSO database calls)
    protected readonly List<(ConnectedSystemObject Cso, ActivityRunProfileExecutionItem ExecutionItem)> _obsoleteCsosToDelete = [];

    // The execution items whose own rows (and Deleted change records) the obsolete CSO deletion wrote in its transaction
    // (#2807). They stay on the Activity until the page's FlushHistoryAsync, which writes the rest of each (the Metaverse
    // Object deletion flush hangs outcomes on them in between) without inserting the rows or the records a second time.
    private readonly HashSet<Guid> _rpeiIdsWrittenWithDeletion = [];

    // Tracks MVO IDs that have had CSOs disconnected in-memory during this batch but not yet flushed to the database.
    // Used by AttemptJoinAsync to avoid false CouldNotJoinDueToExistingJoin errors when an obsolete CSO
    // is disconnected and a new CSO tries to join the same MVO within the same page.
    protected readonly List<Guid> _pendingDisconnectedMvoIds = [];

    // What the page's import joins will ask the database, looked up for the whole page before Pass 2 (#2020); null until
    // then, and between pages. Every read falls back to the per-object query for what it does not cover.
    private JoinMatchCandidates? _joinMatchCandidates;

    // Metaverse Objects this page disconnected from a system an export rule provisions to (#2318), flagged for the
    // export scope review once the page's writes persist, so the review re-provisions them after the departed objects
    // are deleted.
    private readonly HashSet<Guid> _pendingReProvisioningReviewMvoIds = [];

    // Batch collection for quiet CSO deletions (pre-disconnected CSOs that don't need RPEIs)
    // These are CSOs that were already disconnected during synchronous MVO deletion and just need cleanup
    protected readonly List<ConnectedSystemObject> _quietCsosToDelete = [];

    // Batch collection for deferred MVO deletions (for immediate 0-grace-period deletions)
    // Stores: (MVO, FinalAttributeValues) - attribute values are snapshotted before attribute recall
    // because recall removes them from the MVO before FlushPendingMvoDeletionsAsync runs.
    protected readonly List<(MetaverseObject Mvo, List<MetaverseObjectAttributeValue> FinalAttributeValues)> _pendingMvoDeletions = [];

    // Pre-recall attribute value snapshots for MVOs that may be deleted.
    // Captured in ProcessObsoleteConnectedSystemObjectAsync before attribute recall runs,
    // then consumed by MarkMvoForDeletionAsync when the MVO is queued for deletion.
    // This is needed because recall removes attributes from the MVO before the deletion
    // rule evaluation determines whether the MVO should actually be deleted.
    private readonly Dictionary<Guid, List<MetaverseObjectAttributeValue>> _preRecallAttributeSnapshots = new();

    // Deferred reference-recall RPEIs, keyed by the referencing (group) target CSO id (#1003 dedup).
    // Reference recall stages a membership-removal Pending Export for a referencing group on EVERY page
    // that deletes one of its members, and the delete-then-create persistence merges each page's removals
    // into a single coalesced Pending Export. Emitting one RPEI per page-flush therefore reported a single
    // Pending Export as many RPEIs (a ~4x, and for hub groups >100x, over-count on large-scale runs, e.g.
    // 21,824 RPEIs for 5,421 real Pending Exports on Scale500k25kGroups). Collect the final staged Pending
    // Export per CSO here (last write wins: the latest flush's Pending Export already carries every prior
    // page's removals) and emit exactly one RPEI per CSO at end of run via FlushDeferredRecallRpeisAsync.
    private readonly Dictionary<Guid, (PendingExport PendingExport, string? DisplayName)> _deferredRecallRpeisByCsoId = new();

    // The deleted Metaverse Objects whose removal each deferred recall RPEI records, keyed by the same
    // referencing target CSO id and then by deleted Metaverse Object id (#1223). Unlike the Pending Export
    // above, these ACCUMULATE across pages: the coalesced Pending Export carries every page's removals, so
    // every page's deleted members are causes of the one RPEI emitted for the group. The inner dictionary
    // is keyed by object AND attribute: a Group referencing the same deleted User through two attributes
    // loses two distinct references, and the chain names the attribute each removal happened on.
    private readonly Dictionary<Guid, Dictionary<(Guid MetaverseObjectId, string? AttributeName), CausalCause>> _deferredRecallCausesByCsoId = new();

    // Why each Metaverse Object queued for deletion this run is being deleted, as the machine-readable code the
    // attribution tuple groups on (#1223), keyed by Metaverse Object id. Captured at decision time because that
    // is the only moment it exists: the decision is not persisted on the object, only its human-readable
    // rendering on the outcome's detail message, and cohorts must never group on prose.
    private readonly Dictionary<Guid, CausalReasonCode> _mvoDeletionReasonCodes = new();

    // Batch collection for MVO change object creation (deferred to page boundary for performance)
    // Stores: (MVO, Additions, Removals, ChangeType, RPEI) - captured BEFORE applying pending changes
    // ChangeType indicates how the MVO was created/modified (Projected, Joined, AttributeFlow, Updated)
    // RPEI links MVO changes to the Activity for initiator context (User, ApiKey, etc.)
    // ExistingMvoChangeId is set only for entries produced by cross-page reference resolution
    // where the RPEI already has a persisted MetaverseObjectChange parent from an earlier page
    // flush. Those entries must not INSERT a second parent row (the unique constraint
    // IX_MetaverseObjectChanges_ActivityRunProfileExecutionItemId forbids it) — they are
    // persisted via PersistPendingMvoChangeAttributesAsync (children only) instead.
    // SyncRuleId/SyncRuleName record the projecting Synchronisation Rule (#399) for a Projected
    // change, so the resulting MetaverseObjectChange records which rule caused the projection.
    // Null for every other ChangeType; only the scalar id/name are carried here, never the
    // SyncRule navigation itself, since this context must not attach a rule graph.
    protected readonly List<(MetaverseObject Mvo, List<MetaverseObjectAttributeValue> Additions, List<MetaverseObjectAttributeValue> Removals, ObjectChangeType ChangeType, ActivityRunProfileExecutionItem Rpei, Guid? ExistingMvoChangeId, int? SyncRuleId, string? SyncRuleName)> _pendingMvoChanges = [];

    // MVO change records created by CreatePendingMvoChangeObjectsAsync, awaiting explicit persistence
    // via FlushHistoryAsync before ClearChangeTracker discards them.
    private readonly List<MetaverseObjectChange> _pendingMvoChangesToPersist = [];

    // Separate queue for cross-page-merge MvoChange attribute deltas, which reuse an
    // already-persisted parent MvoChange (their Id is set to the existing parent's id).
    // Flushed via PersistPendingMvoChangeAttributesAsync (children only, skipping the
    // parent INSERT that would violate the unique-per-RPEI constraint).
    private readonly List<MetaverseObjectChange> _pendingMvoChangeAttributesToPersist = [];

    // Batch collection for deferred reference attribute processing.
    // Reference attributes must be processed AFTER all CSOs in the page have been processed (joined/projected)
    // because group member references may point to user CSOs that come later in the processing order.
    // By deferring reference attributes, we ensure all MVOs exist before resolving references.
    protected readonly List<(ConnectedSystemObject Cso, List<SyncRule> SyncRules)> _pendingReferenceAttributeProcessing = [];

    // Tracks CSOs with unresolved cross-page reference attributes.
    // During page processing, if ProcessDeferredReferenceAttributes finds references where
    // ReferenceValue.MetaverseObject is null (the referenced CSO is on a different page and hasn't
    // been joined/projected yet), the CSO ID and applicable Synchronisation Rule IDs are recorded here.
    // After all pages, these CSOs are reloaded from the DB (where all MVOs now exist)
    // and reference attributes are re-processed in ResolveCrossPageReferencesAsync.
    // ReferenceValueCount is the object's mapped reference values, all of which the step re-flows: it is what the
    // step's progress counts and its batches are budgeted by (#2492), since one object can hold 750,000 of them.
    protected readonly List<(Guid CsoId, List<int> SyncRuleIds, int ReferenceValueCount)> _unresolvedCrossPageReferences = [];

    /// <summary>
    /// How many objects this run sent to the cross-page reference step: those with a reference that could still resolve
    /// later in the run.
    /// </summary>
    internal int CrossPageReferenceObjectCount { get; private set; }

    /// <summary>
    /// How many reference values this run could not flow because the object they reference is not joined to a Metaverse
    /// Object and nothing later in the run could join it: out of scope, or of a type no Synchronisation Rule projects or
    /// joins. Reported once at the end of the run rather than per value.
    /// </summary>
    internal int UnresolvableReferenceValueCount { get; private set; }

    /// <summary>The objects holding <see cref="UnresolvableReferenceValueCount"/>'s values, for the run's summary.</summary>
    private readonly HashSet<Guid> _unresolvableReferenceObjectIds = [];

    /// <summary>
    /// The run's page source, once created: it knows which Object Types have been walked, which decides whether an
    /// unjoined referenced object could still be joined later in the run.
    /// </summary>
    protected TypeOrderedCsoPager? _csoPager;

    /// <summary>
    /// The configuration changes awaiting synchronisation that this run claimed as it started (#2615): saved changes to
    /// an import Synchronisation Rule or an Object Matching Rule that this run must apply by processing every object of
    /// the Object Type each names. Empty until <see cref="ClaimConfigurationChangesAwaitingSynchronisationAsync"/> runs,
    /// and when nothing was awaiting synchronisation.
    /// </summary>
    private IReadOnlyList<ClaimedConfigurationChangeSynchronisation> _claimedConfigurationChanges = [];

    /// <summary>
    /// The only configuration changes awaiting synchronisation this run may claim: the ids the worker read before it
    /// loaded anything the run uses (#2615). Empty for a processor constructed without them, which claims nothing.
    /// </summary>
    private readonly IReadOnlyCollection<long> _configurationChangeIdsEligibleToClaim;

    /// <summary>
    /// The Object Types whose every object this run processes because configuration changes awaiting synchronisation
    /// were claimed for them (#2615). A Full Synchronisation processes everything anyway; a Delta Synchronisation uses
    /// this to page these types in full and the others by modification.
    /// </summary>
    protected IReadOnlySet<int> _objectTypeIdsToProcessInFull = new HashSet<int>();

    // Summary stats are accumulated incrementally during each FlushHistoryAsync call via
    // Worker.AccumulateActivitySummaryStats, so RPEIs can be released immediately without
    // keeping them in memory for a final calculation.

    // Set to true when raw SQL is available (production with real database).
    // Used to conditionally apply ClearChangeTracker after MVO deletions — only needed in
    // production where raw SQL operations create stale change tracker entries.
    protected bool _hasRawSqlSupport;

    // Writes the run's history on a repository of its own (#2874); set for the length of a run by RunWithHistoryWriterAsync.
    private SynchronisationHistoryWriter? _historyWriter;

    // Controls how much detail is recorded for sync outcome graphs on each RPEI.
    // Loaded once at sync start by each processor subclass. Default: None (no overhead).
    protected ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel _syncOutcomeTrackingLevel =
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None;

    // Controls whether CSO change history records are created for PendingExportCreated outcomes.
    // Loaded once at sync start. When enabled, snapshots Pending Export attribute data so the
    // Causality Tree can render attribute detail even after the PendingExport is deleted.
    protected bool _csoChangeTrackingEnabled;

    // MVO ID → RPEI lookup for linking export evaluation results back to the originating RPEI.
    // Populated when RPEIs are created in ProcessMetaverseObjectChangesAsync.
    // Looked up in EvaluateOutboundExportsAsync to attach export outcomes as children.
    // Cleared per page alongside other batch collections.
    protected readonly Dictionary<Guid, ActivityRunProfileExecutionItem> _mvoIdToRpei = [];

    // Metaverse Objects whose export evaluation changed something this page: provisioned, staged a Pending
    // Export, deprovisioned (a Delete staged, or a join broken) or cancelled a never-exported provisioning.
    // Populated in EvaluateOutboundExportsAsync whatever the outcome tracking level, and cleared with
    // _mvoIdToRpei. The export scope review reads it to keep an item only for an object it actually changed.
    private readonly HashSet<Guid> _mvoIdsChangedByExportEvaluation = [];

    // Overlaps already given an ExportRuleOverlap item this run, per Metaverse Object and Connected System (#2820). Export
    // evaluation and drift detection can both find the same overlap; the administrator needs one item for it, not one per path.
    private readonly HashSet<(Guid MvoId, int ConnectedSystemId)> _exportRuleOverlapsReported = [];

    // Metaverse Objects last found, this run, to match only an account that one of another type holds (#3391), and each
    // (Metaverse Object, export Synchronisation Rule) already given an item for it.
    private readonly HashSet<Guid> _provisioningHeldMvoIds = [];
    private readonly HashSet<(Guid MvoId, int SyncRuleId)> _heldMatchesReported = [];

    // Joined objects this page left alone because an in-scope import rule is for another Metaverse Object Type (#3391), each
    // with every import rule for its Object Type. The page flush withdraws a deletion the same rules caused before this
    // check existed, and clears the list.
    private readonly List<(ConnectedSystemObject ConnectedSystemObject, List<SyncRule> ImportRules)> _metaverseObjectTypeConflicts = [];

    // Queueing provenance (#1223) for Delete Pending Exports a scope exit staged or reused. Those are persisted
    // as they are staged, ahead of the page flush, so their queueing item is written by a fix-up in
    // FlushPendingExportOperationsAsync rather than with the row.
    private readonly List<(Guid PendingExportId, Guid QueuedByRunProfileExecutionItemId)> _scopeExitQueueingStamps = [];

    // Connected System id → display name map for decision-time deletion policy snapshots (#119).
    // Lazily fetched at most ONCE per run profile execution (a tiny table); source system names must
    // never cost per-object queries on the hot path. Null until first needed.
    private Dictionary<int, string>? _connectedSystemNamesById;

    // Metaverse Attribute id to name, for the relationship noun a causal edge reads back (#1223). Fetched at
    // most once per run profile execution, like the Connected System names above; the table is tiny and a
    // per-object query on the deletion path would not be acceptable.
    private Dictionary<int, string>? _metaverseAttributeNamesById;

    // Deferred MVO→RPEI mappings for newly projected MVOs whose ID is Guid.Empty at registration time.
    // After PersistPendingMetaverseObjectsAsync assigns real IDs, these are re-keyed into _mvoIdToRpei.
    private readonly List<(MetaverseObject Mvo, ActivityRunProfileExecutionItem Rpei)> _deferredMvoRpeiMappings = [];

    /// <summary>
    /// Connected System Object / Metaverse Object pairs queued for drift evaluation at the page flush.
    /// Drift evaluation must run after PersistPendingMetaverseObjectsAsync so that Metaverse Objects
    /// projected on the page have persisted ids before corrective Pending Exports capture them.
    /// </summary>
    private readonly List<(ConnectedSystemObject Cso, MetaverseObject Mvo)> _pendingDriftEvaluations = [];

    // Expression evaluator for expression-based Synchronisation Rule mappings
    protected readonly IExpressionEvaluator _expressionEvaluator = new DynamicExpressoEvaluator();

    /// <summary>
    /// Test hook (#2818): the threshold a Delta Synchronisation's page load leaves a group's member attribute out at, in
    /// place of <see cref="SynchronisationValueLoadPlan.DefaultMinimumHeldValueCount"/>; <see cref="int.MaxValue"/> leaves
    /// nothing out. Null in production.
    /// </summary>
    internal int? SynchronisationValueLoadThresholdForTests { get; set; }

    /// <summary>
    /// Test hook (#2934): the attribute values a page may hold, in place of
    /// <see cref="ValueBudgetedBatchPlanner.DefaultValueBudget"/>; <see cref="int.MaxValue"/> pages by object count alone.
    /// Null in production.
    /// </summary>
    internal int? PageValueBudgetForTests { get; set; }

    /// <summary>
    /// The attribute values a synchronisation page may hold, unless a single object holds more (#2934).
    /// </summary>
    protected int PageValueBudget => PageValueBudgetForTests ?? ValueBudgetedBatchPlanner.DefaultValueBudget;

    /// <summary>
    /// Test hook (#2818): how many objects this run's page loads left an attribute out of, and how many questions Drift
    /// Detection asked the database about them.
    /// </summary>
    internal (int LeftOutObjects, int DriftQuestions) SynchronisationValueLoadCountsForTests => (_leftOutObjectCount, _driftHeldReferenceQuestionCount);

    private int _leftOutObjectCount;
    private int _driftHeldReferenceQuestionCount;

    /// <summary>
    /// Test hook: invoked after each CSO is processed in Pass 2.
    /// Tests can set this to trigger cancellation after N objects.
    /// No-op in production (null by default).
    /// </summary>
    internal Action? OnCsoProcessedInPass2 { get; set; }

    /// <summary>
    /// Test hook: invoked after each CSO is processed in Pass 2, with the object, so a test can act at an exact point
    /// in the run (for example commit an import's change to an object the run has already processed, #2092).
    /// No-op in production (null by default).
    /// </summary>
    internal Action<ConnectedSystemObject>? OnConnectedSystemObjectProcessedInPass2 { get; set; }

    /// <summary>
    /// Test hook: how the run writes its history (#2874), in place of the mode the run's repository decides
    /// (<see cref="ISyncRepository.SupportsConcurrentHistoryWrites"/>), so a test can compare the two on one database.
    /// Null in production.
    /// </summary>
    internal SynchronisationHistoryWriteMode? HistoryWriteModeForTests { get; set; }

    /// <summary>
    /// Test hook: invoked with each history batch as it is handed to the writer (#2874), after the run has released what
    /// it held of it, so a test can inspect exactly what the writer is given. No-op in production (null by default).
    /// </summary>
    internal Action<SynchronisationHistoryBatch>? OnHistoryHandedOffForTests { get; set; }

    /// <summary>
    /// Test hook: the page identity map's cumulative absorption count (#1612). Production code never reads
    /// this directly; tests use it to assert that a same-page identity split was actually absorbed by the
    /// map rather than reaching <see cref="QueueMvoForUpdate"/> as a second instance.
    /// </summary>
    internal int MvoIdentityMapAbsorbedCountForTests => _mvoIdentityMap.AbsorbedCount;

    /// <summary>
    /// Test hook: whether each page's import joins are looked up in one batch before Pass 2 (#2020). Production never
    /// turns it off; the equivalence tests do, to run the same page through the per-object lookups and compare.
    /// </summary>
    internal bool PrefetchJoinMatchesForTests { get; set; } = true;

    /// <summary>
    /// Test hook: exercises <see cref="QueueMvoForUpdate"/> directly, bypassing the page identity map, so
    /// tests can drive its tripwire consolidation path without needing a load site that genuinely bypasses
    /// the map (which the map's own coverage is designed to prevent from occurring in practice). Production
    /// code never calls this.
    /// </summary>
    internal void QueueMvoForUpdateForTests(MetaverseObject mvo) => QueueMvoForUpdate(mvo);

    /// <summary>
    /// Test hook: a read-only view of the page-flush MVO update batch. Pairs with
    /// <see cref="QueueMvoForUpdateForTests"/> so tests can assert on the batch's contents after driving it
    /// directly. Production code never reads this; the real consumer is
    /// <see cref="PersistPendingMetaverseObjectsAsync"/>.
    /// </summary>
    internal IReadOnlyList<MetaverseObject> PendingMvoUpdatesForTests => _pendingMvoUpdates;

    /// <summary>
    /// Test hook: queues <paramref name="pendingExport"/> directly into the page-flush export batch,
    /// bypassing export evaluation entirely, so a test can exercise <see cref="FlushPendingExportOperationsAsync"/>'s
    /// integrity guard (Unique Value Generation, #242, Phase 2 work package H) with a change carrying a marker
    /// that was never resolved - a state real evaluation never leaves standing on its own. Production code
    /// never calls this.
    /// </summary>
    internal void QueuePendingExportForTests(PendingExport pendingExport) => _pendingExportsToCreate.Add(pendingExport);

    /// <summary>
    /// Test hook: exercises <see cref="FlushPendingExportOperationsAsync"/> directly (it is otherwise
    /// <c>protected</c>), pairing with <see cref="QueuePendingExportForTests"/>. Production code never calls
    /// this.
    /// </summary>
    internal Task FlushPendingExportOperationsForTestsAsync() => FlushPendingExportOperationsAsync();

    /// <summary>
    /// Narrates the run as steps an administrator can follow (#454). Never null; callers that do
    /// not track phases get a reporter that records nothing.
    /// </summary>
    protected readonly ActivityPhaseReporter _phases;

    // ---- Unique Value Generation (#242, Phase 2 work package G) ----

    /// <summary>
    /// Process-wide (or, in tests, run-scoped) reservation set; see the constructor's remarks. Released for
    /// this run's owner id in a <c>finally</c> at the end of <c>PerformFullSyncAsync</c> / <c>PerformDeltaSyncAsync</c>.
    /// </summary>
    protected readonly UniqueValueReservationSet _uniqueValueReservations;

    /// <summary>
    /// Built once per run by <see cref="PrepareUniqueValueGenerationAsync"/>, only when the run's active import
    /// rules carry at least one enabled generated mapping. Null for the remainder of a run with none, so every
    /// later Unique Value Generation step is a single null check and costs nothing (task requirement: a run
    /// with no generated mappings makes no generated-value repository calls).
    /// </summary>
    protected UniqueValueGenerationServer? _uniqueValueGenerationServer;

    /// <summary>
    /// This run's resolve options (the reservation set, this run's owner id, and the run-scoped caches):
    /// non-null exactly when <see cref="_uniqueValueGenerationServer"/> is.
    /// </summary>
    protected UniqueValueResolveOptions? _uniqueValueResolveOptions;

    /// <summary>
    /// The (Connected System, object type) pairs this run's Drift Detection export rules carry an enforcing generated
    /// mapping for, computed once on first need by <see cref="PrefetchGeneratedExportAssignmentsForDriftAsync"/>.
    /// </summary>
    private HashSet<(int ConnectedSystemId, int ConnectedSystemObjectTypeId)>? _driftGeneratedObjectTypes;

    /// <summary>
    /// Per generated mapping (keyed on <c>SyncRuleMappingGeneration.Id</c>, since two generation rows may
    /// target the same attribute with different exclusions, plan decision 3), the participating export
    /// targets: every enabled export mapping in the run's export evaluation cache whose only source is this
    /// generated Metaverse attribute, minus the systems in the generation's own exclusions. Populated lazily by
    /// <see cref="GetOrComputeGenerationParticipatingTargets"/>: eagerly, for this run's own generated mappings,
    /// by <see cref="PrepareUniqueValueGenerationAsync"/>; on demand, for any other mapping a pending generation
    /// carries (review fix for work package G: withdrawal re-election can flow a DIFFERENT Connected System's
    /// generated mapping into this run), the first time <see cref="ResolvePendingGeneratedValuesAsync"/> needs it.
    /// </summary>
    private Dictionary<int, List<(int ConnectedSystemId, int ConnectedSystemObjectTypeAttributeId)>>? _generationParticipatingTargets;

    /// <summary>
    /// Per generated mapping (keyed the same way as <see cref="_generationParticipatingTargets"/>), the owning
    /// <see cref="SyncRuleMapping"/>: read by the page-flush lifecycle reconciliation to find the generating
    /// mapping's Synchronisation Rule id. A generation row absent here (its mapping is disabled, its rule is
    /// disabled, or it fell out of this run's active rule set) is exactly the "mapping disabled ... keeps its
    /// assignment" case (plan: Assignment lifecycle): reconciliation leaves an unmatched assignment alone
    /// rather than guessing at a rule it cannot see.
    /// <para>
    /// Deliberately scoped to THIS run's own active rules only, even after
    /// <see cref="EnsureUniqueValueGenerationServiceBuilt"/> has lazily built the service for a pending
    /// generation re-elected from another Connected System's rule (review fix for work package G): lifecycle
    /// reconciliation and page-start prefetch stay keyed to this run's own generated mappings, never widening to
    /// a mapping this run only resolved in passing, which is what keeps a run with none of its own free to make
    /// no assignment queries at page start regardless of what a mid-page re-election later hands it.
    /// </para>
    /// </summary>
    private Dictionary<int, SyncRuleMapping>? _generationMappingsByGenerationId;

    /// <summary>
    /// Page-scoped <see cref="GenerationOutcome"/>s (<c>Generated</c> only) awaiting
    /// <see cref="UniqueValueGenerationServer.CommitAssignmentsAsync"/> once the page's Metaverse Objects have
    /// real ids. Cleared by <see cref="CommitGeneratedValueAssignmentsAsync"/> at every page flush.
    /// </summary>
    private readonly List<GenerationOutcome> _pendingGeneratedValueAssignmentsToCommit = [];

    /// <summary>
    /// Page-scoped assignment ids the lifecycle reconciliation step decided no longer belong to their object
    /// (page-flush lifecycle reconciliation, plan: Assignment lifecycle row 3). Deleted, and dropped from the
    /// run cache, by <see cref="FlushGeneratedValueAssignmentDeletionsAsync"/> after the page persists.
    /// </summary>
    private readonly List<Guid> _pendingGeneratedValueAssignmentDeletions = [];

    /// <summary>
    /// Page-scoped: the Connected System Object each object queued in <see cref="_pendingGeneratedValueAssignmentDeletions"/>
    /// was reconciled through, keyed by Metaverse Object id, so a retirement on an object that changed nothing else this
    /// pass (and so has no execution item yet) can still be reported on the Activity (#242, Phase 6).
    /// </summary>
    private readonly Dictionary<Guid, ConnectedSystemObject> _pendingGeneratedValueAssignmentDeletionCsos = [];

    /// <summary>
    /// Page-scoped export-mode <see cref="GenerationOutcome"/>s (<c>Generated</c> only,
    /// Unique Value Generation, #242, Phase 2 work package H) awaiting
    /// <see cref="UniqueValueGenerationServer.CommitAssignmentsAsync"/> once <see cref="FlushPendingExportOperationsAsync"/>
    /// has persisted this page's provisioning Connected System Objects (export-mode assignments key on the
    /// Connected System Object, whose id must already be a row in the database before the assignment's foreign
    /// key can be written). Kept separate from <see cref="_pendingGeneratedValueAssignmentsToCommit"/>, whose
    /// import-mode commit point is earlier in the page flush (right after the Metaverse Objects persist), not
    /// after the export flush. Cleared by <see cref="CommitExportGeneratedValueAssignmentsAsync"/>.
    /// </summary>
    private readonly List<GenerationOutcome> _pendingExportGeneratedValueAssignmentsToCommit = [];

    /// <summary>
    /// What a live uniqueness probe session (Unique Value Generation, #242, release 3) is built over: null for every
    /// caller that does not probe (tests that do not opt in, and any run constructed without one), in which case
    /// generation checks against JIM's own records only, exactly as before release 3. Owned by this run: handed to
    /// the session when one is created, and disposed by <see cref="CloseUniquenessProbeSessionAsync"/> either way.
    /// </summary>
    private IUniquenessProbeSessionHost? _uniquenessProbeSessionHost;

    /// <summary>
    /// The run's probe session, created lazily by <see cref="EnsureUniquenessProbeSession"/> the first time the run
    /// resolves a generation that has probe targets, and closed by <see cref="CloseUniquenessProbeSessionAsync"/> when
    /// the run ends. Null until then, so a run that never generates a probed value opens nothing.
    /// </summary>
    private UniquenessProbeSession? _uniquenessProbeSession;

    protected SyncTaskProcessorBase(
        ISyncEngine syncEngine,
        ISyncServer syncServer,
        ISyncRepository syncRepository,
        ConnectedSystem connectedSystem,
        ConnectedSystemRunProfile connectedSystemRunProfile,
        Activity activity,
        CancellationTokenSource cancellationTokenSource,
        ActivityPhaseReporter? phaseReporter = null,
        UniqueValueReservationSet? uniqueValueReservations = null,
        IUniquenessProbeSessionHost? uniquenessProbeSessionHost = null,
        IReadOnlyCollection<long>? configurationChangeIdsEligibleToClaim = null)
    {
        _syncEngine = syncEngine;
        _syncServer = syncServer;
        _syncRepo = syncRepository;
        // The bulk read leaves out this system's own objects, which re-election never takes a survivor from (the leaver's
        // whole system is excluded), and any object whose others hold more than the value budget, which is read singly.
        _reElectionSurvivors = new ReElectionSurvivorLookup(
            syncRepository.GetConnectedSystemObjectsByMetaverseObjectIdAsync,
            metaverseObjectIds => syncRepository.GetConnectedSystemObjectsByMetaverseObjectIdsAsync(
                metaverseObjectIds, connectedSystem.Id, ReElectionSurvivorLookup.MaxValuesPerObjectInBatch));
        _connectedSystem = connectedSystem;
        _connectedSystemRunProfile = connectedSystemRunProfile;
        _activity = activity;
        _cancellationTokenSource = cancellationTokenSource;
        _phases = phaseReporter ?? ActivityPhaseReporter.None;

        // Unique Value Generation (#242, Phase 2 work package G): the worker owns one reservation set for its
        // whole process lifetime and passes it to every processor it constructs, so two schedule steps racing
        // in parallel can never both claim the same generated candidate (plan decision 13). A caller that
        // passes none (every test, and any future caller with no cross-run concurrency to guard) gets a fresh,
        // run-scoped set of its own, which is exactly as safe: nothing else shares it.
        _uniqueValueReservations = uniqueValueReservations ?? new UniqueValueReservationSet();
        _uniquenessProbeSessionHost = uniquenessProbeSessionHost;
        _configurationChangeIdsEligibleToClaim = configurationChangeIdsEligibleToClaim ?? [];
    }

    /// <summary>
    /// Creates the run's probe session the first time the run resolves a generation that has probe targets (release 3),
    /// and hands it to the resolve options so the ProbeGate consults it. A no-op without a host, once the session
    /// exists, and for requests with nothing to probe. Creating the session opens nothing: it connects to each target
    /// system only when it first has a candidate to search for.
    /// </summary>
    private void EnsureUniquenessProbeSession(IReadOnlyList<GenerationRequest> requests, bool formsProbe = false)
    {
        if (_uniquenessProbeSessionHost == null || _uniquenessProbeSession != null || _uniqueValueResolveOptions == null)
            return;

        if (!formsProbe && !requests.Any(r => r.ProbeTargets.Count > 0))
            return;

        _uniquenessProbeSession = new UniquenessProbeSession(_uniquenessProbeSessionHost, _cancellationTokenSource.Token);
        _uniqueValueResolveOptions.ProbeSession = _uniquenessProbeSession;
    }

    /// <summary>
    /// Hands the sequence numbers this run reserved and never drew back to their counters (#2044), so consecutive runs
    /// that each issue a few numbers issue consecutive numbers. Call once the run has drawn every number it will; a run
    /// that never generated a value has nothing to hand back. Each hand-back only applies when nothing else has moved
    /// the counter since this run reserved from it, so it can never return a number another run may issue.
    /// </summary>
    protected async Task ReturnUnusedSequenceNumbersAsync()
    {
        if (_uniqueValueGenerationServer == null || _uniqueValueResolveOptions == null)
            return;

        var returned = await _uniqueValueGenerationServer.ReturnUnusedSequenceNumbersAsync(_uniqueValueResolveOptions);
        if (returned > 0)
            Log.Information("ReturnUnusedSequenceNumbersAsync: Handed {Count} unused sequence numbers back to their counters for Activity {ActivityId}", returned, _activity.Id);
    }

    /// <summary>
    /// Generated values the run held back because values built from them could not be worked out yet (Generated Value
    /// Forms, #2023), by generated attribute, with each distinct reason, for the run's warning.
    /// </summary>
    private readonly Dictionary<string, (int Count, HashSet<string> Reasons)> _generatedValuesWaiting = new(StringComparer.Ordinal);

    private void RecordGeneratedValueWaiting(string attributeName, string waitingFor)
    {
        if (!_generatedValuesWaiting.TryGetValue(attributeName, out var waiting))
            waiting = (0, new HashSet<string>(StringComparer.Ordinal));

        waiting.Reasons.Add(waitingFor);
        _generatedValuesWaiting[attributeName] = (waiting.Count + 1, waiting.Reasons);
    }

    /// <summary>
    /// Appends one Activity warning per generated attribute the run held back because values built from it could not be
    /// worked out yet (Generated Value Forms, #2023), naming what they wait for, and logs the same. Call from the
    /// <c>finally</c> of <c>PerformFullSyncAsync</c> and <c>PerformDeltaSyncAsync</c>: an object that waits may have no
    /// other change, and so no item of its own, to say it on.
    /// </summary>
    protected void ReportGeneratedValuesWaiting()
    {
        foreach (var (attributeName, (count, reasons)) in _generatedValuesWaiting)
        {
            ActivityMessage.AddWarning(_activity, ActivityMessage.Counted(nameof(ActivityMessages.GeneratedValuesHeldBackOne), count,
                ActivityMessage.Plain(count), attributeName, string.Join("; ", reasons.Take(5)),
                reasons.Count > 5 ? ActivityMessage.Create(nameof(ActivityMessages.GeneratedValuesAndMore)) : string.Empty));
            Log.Information("ReportGeneratedValuesWaiting: {Count} {Attribute} value(s) held back for Activity {ActivityId} until values built from them can be worked out.",
                count, LogSanitiser.Sanitise(attributeName), _activity.Id);
        }

        _generatedValuesWaiting.Clear();
    }

    /// <summary>
    /// Ends the run's probe session (release 3): call from the <c>finally</c> of <c>PerformFullSyncAsync</c> and
    /// <c>PerformDeltaSyncAsync</c>. Appends one Activity warning per Connected System that could not be probed for a
    /// value the run went on to issue, so the Activity completes with a warning rather than in silence, then closes
    /// every probe connection the run opened. A run that never created a session still releases its host.
    /// </summary>
    protected async Task CloseUniquenessProbeSessionAsync()
    {
        var session = _uniquenessProbeSession;
        var host = _uniquenessProbeSessionHost;
        _uniquenessProbeSession = null;
        _uniquenessProbeSessionHost = null;

        if (_uniqueValueResolveOptions != null)
            _uniqueValueResolveOptions.ProbeSession = null;

        if (session == null)
        {
            if (host != null)
                await host.DisposeAsync();
            return;
        }

        foreach (var warning in session.GetRunWarningMessages())
            ActivityMessage.AddWarning(_activity, warning);

        // Disposes the host as well: the session owns it once created.
        await session.DisposeAsync();
    }

    /// <summary>
    /// The values an import-mode request's own accounts already hold for its probed attributes (release 3): the same
    /// person, not a collision, so the ProbeGate accepts them without asking a directory that would find that very
    /// account. Covers the account being synchronised when it belongs to the object this pass, any join held in
    /// memory, and the object's saved joins in the target systems; never the account leaving the object. Only worth
    /// its two queries for an object that is about to generate: one whose assignment the run already knows resolves
    /// as sticky and probes nothing.
    /// </summary>
    private async Task<IReadOnlyCollection<string>> GetImportProbeExemptValuesAsync(
        MetaverseObject mvo, ConnectedSystemObject cso, bool csoIsJoinedToObject, IReadOnlyList<UniquenessProbeTarget> probeTargets)
    {
        var attributeIds = probeTargets.Select(t => t.ConnectedSystemObjectTypeAttributeId).ToHashSet();
        var leavingCsoId = csoIsJoinedToObject ? (Guid?)null : cso.Id;
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddHeldValues(IEnumerable<ConnectedSystemObjectAttributeValue> attributeValues) =>
            values.UnionWith(attributeValues
                .Where(av => attributeIds.Contains(av.AttributeId) && !string.IsNullOrEmpty(av.StringValue))
                .Select(av => av.StringValue!));

        if (csoIsJoinedToObject)
            AddHeldValues(cso.AttributeValues);

        foreach (var joined in mvo.ConnectedSystemObjects.Where(c => c.Id != leavingCsoId))
            AddHeldValues(joined.AttributeValues);

        if (mvo.Id != Guid.Empty)
        {
            var systemIds = probeTargets.Select(t => t.ConnectedSystemId).Distinct().ToList();
            var joinedCsoIds = (await _syncRepo.GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync([mvo.Id], systemIds))
                .Values
                .Select(c => c.Id)
                .Where(id => id != leavingCsoId)
                .ToList();

            if (joinedCsoIds.Count > 0)
                AddHeldValues(await _syncRepo.GetCsoAttributeValuesByCsoIdsAsync(joinedCsoIds));
        }

        return values;
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package G) per-run setup: call once, after
    /// <c>_exportEvaluationCache</c> is built and before the page loop starts. Finds this run's enabled
    /// generated import mappings; when there are none, this call itself costs nothing extra (no repository
    /// call, no service, no options) and builds neither <see cref="_generationMappingsByGenerationId"/> nor the
    /// page-start prefetch's precondition, so reconciliation and prefetch both stay no-ops for the rest of the
    /// run, keyed to this run's own generated mappings only (review fix for work package G: a run whose rules
    /// have none never queries or reconciles assignments, even after
    /// <see cref="EnsureUniqueValueGenerationServiceBuilt"/> below has lazily built the service for an unrelated,
    /// re-elected pending generation). Otherwise eagerly builds the run's <see cref="UniqueValueGenerationServer"/>
    /// and <see cref="UniqueValueResolveOptions"/> and precomputes each of this run's own generated mappings'
    /// participating export targets.
    /// </summary>
    protected Task PrepareUniqueValueGenerationAsync(List<SyncRule> activeSyncRules)
    {
        var generatedImportMappings = activeSyncRules
            .Where(sr => sr.Direction == SyncRuleDirection.Import)
            .SelectMany(sr => sr.AttributeFlowRules.Where(m => m.Enabled && m.Generation != null))
            .ToList();

        if (generatedImportMappings.Count == 0)
            return Task.CompletedTask;

        EnsureUniqueValueGenerationServiceBuilt();
        _generationMappingsByGenerationId = new Dictionary<int, SyncRuleMapping>();

        foreach (var mapping in generatedImportMappings)
        {
            _generationMappingsByGenerationId[mapping.Generation!.Id] = mapping;

            // Pre-warms the on-demand participating-targets cache for this run's own mappings; a mapping
            // reached later only via re-election (never one of activeSyncRules) computes and caches its own
            // entry lazily instead, the first time GetOrComputeGenerationParticipatingTargets sees it.
            GetOrComputeGenerationParticipatingTargets(mapping);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Lazily builds <see cref="_uniqueValueGenerationServer"/> and <see cref="_uniqueValueResolveOptions"/> on
    /// first need, idempotently (review fix for work package G). <see cref="PrepareUniqueValueGenerationAsync"/>
    /// calls this eagerly when the run's own rules carry a generated mapping; <see cref="ResolvePendingGeneratedValuesAsync"/>
    /// also calls it, unconditionally, the moment it is handed a pending generation to resolve, because
    /// withdrawal re-election (<see cref="ContributorReElectionService.ReElectSurvivingContributorsAsync"/>) can
    /// flow a surviving generated mapping from a DIFFERENT Connected System into a run whose own rules have
    /// none, and that pending generation must still be resolved, not dropped. A run that never sees a pending
    /// generation, from either source, never calls this, so the zero-cost path is unchanged.
    /// </summary>
    private void EnsureUniqueValueGenerationServiceBuilt()
    {
        if (_uniqueValueGenerationServer != null)
            return;

        _uniqueValueGenerationServer = new UniqueValueGenerationServer(_syncRepo);
        _uniqueValueResolveOptions = new UniqueValueResolveOptions
        {
            Reservations = _uniqueValueReservations,
            ReservationOwnerId = _activity.Id
        };
    }

    /// <summary>
    /// Returns <paramref name="mapping"/>'s generation's participating export targets, computing and caching
    /// them on first request (review fix for work package G): every enabled export mapping this run knows about
    /// whose only source is <paramref name="mapping"/>'s target Metaverse attribute, minus the generation's own
    /// exclusions. Computed on demand rather than only for this run's own generated mappings, because a pending
    /// generation reaching <see cref="ResolvePendingGeneratedValuesAsync"/> via withdrawal re-election can carry
    /// a DIFFERENT Connected System's generated mapping, which <see cref="PrepareUniqueValueGenerationAsync"/>
    /// never precomputed for. <paramref name="mapping"/> is the caller's own reference (the engine's
    /// <see cref="PendingGeneratedValue.Mapping"/>, or this run's own active rule), so no lookup through
    /// <see cref="_generationMappingsByGenerationId"/> (which stays scoped to this run's own rules; see its own
    /// remarks) is needed to find it.
    /// </summary>
    private List<(int ConnectedSystemId, int ConnectedSystemObjectTypeAttributeId)> GetOrComputeGenerationParticipatingTargets(SyncRuleMapping mapping)
    {
        var generation = mapping.Generation!;
        _generationParticipatingTargets ??= new Dictionary<int, List<(int ConnectedSystemId, int ConnectedSystemObjectTypeAttributeId)>>();

        if (_generationParticipatingTargets.TryGetValue(generation.Id, out var cached))
            return cached;

        // Every enabled export mapping this run knows about, whatever Metaverse Object Type it targets: the
        // shared helper's participation test is keyed on which single Metaverse attribute a mapping reads, not
        // on the generated mapping's own object type, so there is no benefit to pre-filtering by type here.
        // Computation itself (single-source export mappings only, exclusions removed, per plan decision 3)
        // lives in JIM.Application/UniqueValues/GeneratedValueParticipation, so Sync Preview shares the exact
        // same semantics rather than reimplementing (or omitting) them (#242, Phase 2 work package J).
        var exportRules = _exportEvaluationCache != null
            ? _exportEvaluationCache.ExportRulesByMvoTypeId.Values.SelectMany(rules => rules)
            : Enumerable.Empty<SyncRule>();

        var targets = GeneratedValueParticipation.ComputeParticipatingTargets(mapping, exportRules);
        _generationParticipatingTargets[generation.Id] = targets;
        return targets;
    }

    /// <summary>
    /// Per generated mapping (keyed on <c>SyncRuleMappingGeneration.Id</c>), its probe targets (release 3): the
    /// participating targets the value flows to directly and a system-wide search can answer for. Computed once per
    /// run, on first need, from the same export rules as <see cref="GetOrComputeGenerationParticipatingTargets"/>.
    /// </summary>
    private Dictionary<int, List<UniquenessProbeTarget>>? _generationProbeTargets;

    /// <summary>
    /// The values built from each generated value (Generated Value Forms, #2023), over every rule the run knows; null
    /// until <see cref="BuildDriftDetectionCache"/> builds it.
    /// </summary>
    private GeneratedValueBuiltValues? _generatedValueBuiltValues;

    /// <summary>
    /// Per generated mapping (keyed on <c>SyncRuleMappingGeneration.Id</c>), the values built from it that are checked
    /// before it is issued, and where (<see cref="GeneratedValueParticipation.DescribeForms"/>). Computed once per run,
    /// on first need.
    /// </summary>
    private Dictionary<int, List<GeneratedValueForm>>? _generationForms;

    /// <summary>
    /// Every enabled import Synchronisation Rule the run knows, for working out the forms of a generated value re-elected
    /// from another system's rule.
    /// </summary>
    private List<SyncRule> _allImportRules = [];

    /// <summary>
    /// For each Metaverse attribute an export expression built from a generated value reads, the systems whose generated
    /// values it is built from (<see cref="GeneratedValueParticipation.DescribeExportFormInputReaders"/>): marked, as a
    /// derived flow's host is, when another system changes it, so a generated value waiting on it is retried.
    /// </summary>
    private Dictionary<(int MetaverseObjectTypeId, int MetaverseAttributeId), List<int>> _exportFormInputReaders = [];

    private List<GeneratedValueForm> GetOrComputeGenerationForms(SyncRuleMapping mapping)
    {
        var generation = mapping.Generation!;
        _generationForms ??= new Dictionary<int, List<GeneratedValueForm>>();

        if (_generationForms.TryGetValue(generation.Id, out var cached))
            return cached;

        var exportRules = _exportEvaluationCache != null
            ? _exportEvaluationCache.ExportRulesByMvoTypeId.Values.SelectMany(rules => rules)
            : Enumerable.Empty<SyncRule>();

        var forms = _generatedValueBuiltValues == null ? [] : GeneratedValueParticipation.DescribeForms(mapping, _generatedValueBuiltValues, exportRules);
        _generationForms[generation.Id] = forms;
        return forms;
    }

    /// <summary>
    /// The form source for a generated value the object being synchronised is about to generate (Generated Value Forms,
    /// #2023): the values built from it on its own Synchronisation Rule, worked out for each candidate by replaying the
    /// derived pass over <paramref name="inScopeRules"/>, and checked where each is written. Null when there are none to
    /// check, when the request came from another object's rule, or when the run already knows the object's value is
    /// sticky, so no candidate will be drawn. A form's probe targets are kept only when the run probes, with the values
    /// the object's own accounts hold exempted, exactly as for the generated value.
    /// </summary>
    /// <param name="cso">The object being synchronised: the generated value's own account on the main path, the account
    /// leaving the object on the re-election paths.</param>
    /// <param name="inScopeRules">The rules whose derived flows run for the generated value's own account; null on the
    /// re-election paths, where they are the enabled import rules of that account's own system.</param>
    private async Task<IGeneratedValueFormSource?> BuildGeneratedValueFormSourceAsync(
        ConnectedSystemObject cso,
        MetaverseObject mvo,
        PendingGeneratedValue pending,
        IReadOnlyList<SyncRule>? inScopeRules,
        bool probing,
        bool csoIsJoinedToObject)
    {
        if (_attributePriorityContext == null || _objectTypes == null || pending.BaseUnavailable)
            return null;

        // The account the values built from the generated value read: the one being synchronised on the main path; on a
        // re-election path, the surviving contributor's own account, as it recorded the request.
        var source = inScopeRules != null ? cso : pending.SourceConnectedSystemObject;
        if (source == null || pending.SourceConnectedSystemObjectId != source.Id || !ReferenceEquals(source.MetaverseObject, mvo))
            return null;

        inScopeRules ??= _allImportRules
            .Where(rule => rule.ConnectedSystemId == source.ConnectedSystemId && rule.MetaverseObjectTypeId == mvo.Type?.Id)
            .ToList();

        if (mvo.Id != Guid.Empty && _uniqueValueResolveOptions!.HasKnownMetaverseAssignment(mvo.Id, pending.AttributeId))
            return null;

        var forms = GetOrComputeGenerationForms(pending.Mapping);
        if (forms.Count == 0)
            return null;

        var prepared = new List<GeneratedValueForm>(forms.Count);
        foreach (var form in forms)
        {
            if (!probing)
                prepared.Add(form with { ProbeTargets = [] });
            else if (form.ProbeTargets.Count == 0)
                prepared.Add(form);
            else
                prepared.Add(form with { ProbeExemptValues = await GetImportProbeExemptValuesAsync(mvo, cso, csoIsJoinedToObject, form.ProbeTargets) });
        }

        // Another system's account is of a type this run does not otherwise load; it carries its own.
        IReadOnlyList<ConnectedSystemObjectType> objectTypes = source.Type != null && _objectTypes.All(t => t.Id != source.TypeId)
            ? [.. _objectTypes, source.Type]
            : _objectTypes;

        return GeneratedValueFormSource.Create(_syncEngine, source, pending, prepared, inScopeRules, objectTypes, _expressionEvaluator, _attributePriorityContext);
    }

    private List<UniquenessProbeTarget> GetOrComputeGenerationProbeTargets(SyncRuleMapping mapping)
    {
        var generation = mapping.Generation!;
        _generationProbeTargets ??= new Dictionary<int, List<UniquenessProbeTarget>>();

        if (_generationProbeTargets.TryGetValue(generation.Id, out var cached))
            return cached;

        var exportRules = _exportEvaluationCache != null
            ? _exportEvaluationCache.ExportRulesByMvoTypeId.Values.SelectMany(rules => rules)
            : Enumerable.Empty<SyncRule>();

        var targets = GeneratedValueParticipation.ComputeProbeTargets(mapping, exportRules);
        _generationProbeTargets[generation.Id] = targets;
        return targets;
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package G) page-start step: prefetches the live assignments
    /// for every already-joined Metaverse Object this page's Connected System Objects load brought in, so the
    /// per-object resolve calls below answer their sticky check from the run-scoped cache rather than one
    /// query per object. A no-op when this run has no generated mappings, or when the page joins nothing yet
    /// persisted (a brand new object has no assignment to prefetch).
    /// </summary>
    protected async Task PrefetchGeneratedValueAssignmentsForPageAsync(IReadOnlyList<ConnectedSystemObject> pageConnectedSystemObjects)
    {
        if (_uniqueValueGenerationServer == null || _uniqueValueResolveOptions == null)
            return;

        var metaverseObjectIds = pageConnectedSystemObjects
            .Where(cso => cso.MetaverseObject != null && cso.MetaverseObject.Id != Guid.Empty)
            .Select(cso => cso.MetaverseObject!.Id)
            .Distinct()
            .ToList();

        if (metaverseObjectIds.Count == 0)
            return;

        await _uniqueValueGenerationServer.PrefetchAssignmentsAsync(metaverseObjectIds, [], _uniqueValueResolveOptions);
    }

    /// <summary>
    /// Logs memory diagnostics at page boundaries to track memory usage across the sync run.
    /// Helps diagnose memory accumulation issues and verify bounded memory behaviour.
    /// </summary>
    /// <param name="pageNumber">The page just completed.</param>
    /// <param name="totalPages">The pages the run expects.</param>
    /// <param name="trackerCountBeforeClear">The change tracker's entry count just before the page's clear: what the page
    /// accumulated, where the count logged after the clear only shows that the clear happened (#2669). Rows a flush
    /// deleted have already left the tracker, so a page's peak can be higher.</param>
    protected void LogPageMemoryDiagnostics(int pageNumber, int totalPages, int trackerCountBeforeClear)
    {
        var memoryBytes = GC.GetTotalMemory(forceFullCollection: false);
        var memoryMb = memoryBytes / (1024.0 * 1024.0);

        // Log change tracker entity count and key collection sizes to diagnose accumulation
        var trackerCount = _syncRepo.GetChangeTrackerEntityCount();
        var crossPageRefCount = _unresolvedCrossPageReferences.Count;
        var rpeiCount = _activity.RunProfileExecutionItems.Count;

        // The values the page loaded, and whether its plan ended it at the value budget (#2934): what bounds its memory.
        var pageValueCount = _csoPager?.LastPageValueCount ?? 0;
        var endedAtValueBudget = _csoPager?.LastPageEndedAtValueBudget ?? false;

        Log.Information("Page {Page}/{TotalPages} complete. Memory: {MemoryMb:F1} MB, Gen0: {Gen0}, Gen1: {Gen1}, Gen2: {Gen2} | " +
            "Tracker: {TrackerCount}, TrackerBeforeClear: {TrackerCountBeforeClear}, CrossPageRefs: {CrossPageRefCount}, RPEIs: {RpeiCount} | " +
            "Values: {PageValueCount}, EndedAtValueBudget: {EndedAtValueBudget}",
            pageNumber, totalPages, memoryMb,
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            trackerCount, trackerCountBeforeClear, crossPageRefCount, rpeiCount, pageValueCount, endedAtValueBudget);
    }


    /// <summary>
    /// Runs the synchronisation with a history writer of its own (#2874): one per run, writing on a repository of its own,
    /// drained and disposed as the run ends however it ends.
    /// </summary>
    /// <remarks>
    /// The run overlaps each page's history write with the next page's load, processing and saved changes (#2924) when
    /// its repository can write history on a connection of its own (PostgreSQL), and writes every flush before going on
    /// otherwise (the in-memory store, whose collections are not safe to use from two threads). As the run ends, whatever
    /// is in flight is waited for: a history failure then fails a run that was completing or cancelling, and is recorded
    /// beside any other failure already ending it (<see cref="SynchronisationHistoryWriter.DrainOnExitAsync"/>).
    /// </remarks>
    protected async Task RunWithHistoryWriterAsync(Func<Task> run)
    {
        var mode = HistoryWriteModeForTests
            ?? (_syncRepo.SupportsConcurrentHistoryWrites ? SynchronisationHistoryWriteMode.Overlapped : SynchronisationHistoryWriteMode.Inline);
        var writer = new SynchronisationHistoryWriter(_syncRepo, mode, _activity, _connectedSystem.Name);
        _historyWriter = writer;

        // The exception ending the run, observed by the filter below as it passes and never caught, so it propagates with
        // its own stack and detail.
        Exception? primary = null;
        bool Observe(Exception exception)
        {
            primary = exception;
            return false;
        }

        try
        {
            try
            {
                await run();
            }
            catch (Exception exception) when (Observe(exception))
            {
                // Never reached: the filter returns false.
                throw;
            }
            finally
            {
                // A page's history still in flight was written while the run ended (a failure elsewhere), so its totals
                // count; a history failure surfaces here unless another failure is already ending the run.
                var drained = await writer.DrainOnExitAsync(primary);
                if (drained != null)
                    CountWrittenHistory(drained);
            }
        }
        finally
        {
            writer.LogRunTotals(_connectedSystem.Name);

            await writer.DisposeAsync();
            _historyWriter = null;
        }
    }

    /// <summary>
    /// Writes everything a page changed (its Metaverse Objects, their joins, generated values, Pending Exports, provisioned
    /// and departed Connected System Objects, and deleted Metaverse Objects) so that a run that stops part-way leaves none of
    /// the page behind, and the next run synchronises its objects whole (#2848), the page loop of Full and Delta
    /// Synchronisation alike. While each step committed on its own, a stop after the page's projections left Metaverse
    /// Objects nothing was joined to, which the next run projected again, and a stop after its joins (whose write clears the
    /// synchronisation-pending mark) left provisioned accounts with no Pending Export, which a Delta Synchronisation never
    /// revisited.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The page's new Metaverse Objects are written first, before the transaction opens, so a large page can write them
    /// across parallel connections, which cannot join a transaction: written inside it, on one connection, they cost a
    /// third more on the 500k Source Full Synchronisation. Each is recorded as unpublished with its own row, and the
    /// transaction publishes them as it commits. A page that fails removes them once its transaction has rolled back
    /// (<see cref="RemovePageUnpublishedMetaverseObjectsAsync"/>), and the Worker removes any a stopped Worker left when it
    /// next starts. Everything else the page writes is in the transaction.
    /// </para>
    /// <para>
    /// The transaction commits before the page's history is handed to the history writer, which refuses to run while the
    /// run's repository holds one, and before progress is written, which must not wait on the page. While it is open, the
    /// bulk writers stay on the run's connection (<c>ConnectionsForWrite</c>). A step that falls back from a failed
    /// set-based write to one object at a time does so through savepoints (<see cref="FlushPendingMvoDeletionsAsync"/>),
    /// since a failed statement aborts the transaction. On the in-memory test store there is no transaction, and each
    /// step's writes land as they are made, as before.
    /// </para>
    /// <para>
    /// Progress is written only at page boundaries: persisting it mid-page would make EF walk the tracked page's
    /// navigations (relationship fix-up links each joined Connected System Object into its Metaverse Object's collection)
    /// and attach entities the page loaded untracked, failing with "another instance with the same key is already
    /// tracked". Finer-grained progress would need a context of its own.
    /// </para>
    /// </remarks>
    /// <param name="activeSyncRules">The run's active Synchronisation Rules, for the Metaverse Object change records.</param>
    protected async Task FlushPageStateAsync(List<SyncRule> activeSyncRules)
    {
        await CreatePageMetaverseObjectsAsync();

        var committed = false;
        try
        {
            await using (var transaction = await _syncRepo.BeginTransactionAsync())
            {
                await PersistPendingMetaverseObjectsAsync();

                // Unique Value Generation (#242, Phase 2 work package G): delete whatever the page's lifecycle reconciliation
                // (or a stale Sticky match, #242 Scenario 023 bug fix) decided no longer belongs, THEN commit this page's
                // generated assignments now the objects have real ids. Deletion must run first because a stale assignment
                // being removed can share its (object, attribute) key with the fresh one about to be inserted for the same
                // request; see FlushGeneratedValueAssignmentDeletionsAsync. Both are no-ops for a run with no generated
                // mappings, or a page with nothing to commit or delete.
                using (Diagnostics.Sync.StartSpan("FlushGeneratedValueAssignmentDeletions"))
                    await FlushGeneratedValueAssignmentDeletionsAsync();
                using (Diagnostics.Sync.StartSpan("CommitGeneratedValueAssignments"))
                    await CommitGeneratedValueAssignmentsAsync();

                // Metaverse Object change records, once the objects are persisted and have their ids.
                await CreatePendingMvoChangeObjectsAsync(activeSyncRules);

                // Queued drift detection: after the objects are persisted, so corrective Pending Exports capture real
                // Metaverse Object ids, and before the export flush persists them.
                await EvaluateQueuedDriftAsync();

                // Export evaluation for every Metaverse Object the page changed, then the Pending Export writes it decided.
                await EvaluatePendingExportsAsync();
                await FindDeletionsCausedByMetaverseObjectTypeConflictsAsync();
                await FlushPendingExportOperationsAsync();

                // Pending Export reference snapshots that per-object processing could not resolve (a group processed before
                // its member users on this page, say): after the export flush has written the Connected System Objects, and
                // before the page's history records the items that carry the snapshots.
                using (Diagnostics.Sync.StartSpan("ResolvePendingExportReferenceSnapshots"))
                    await ResolvePendingExportReferenceSnapshotsAsync();

                using (Diagnostics.Sync.StartSpan("FlushObsoleteCsoOperations"))
                    await FlushObsoleteCsoOperationsAsync();

                // Metaverse Objects marked for immediate deletion (no grace period).
                await FlushPendingMvoDeletionsAsync();

                // The page's projections, published with the joins that make them whole.
                await _syncRepo.PublishMetaverseObjectsAsync(_pageUnpublishedMvoIds);

                if (transaction != null)
                {
                    using (Diagnostics.Sync.StartSpan("PageStateCommit"))
                        await transaction.CommitAsync();
                }
            }

            committed = true;
        }
        finally
        {
            // The transaction has rolled back by now (it is disposed above), so nothing of the page holds a lock on what
            // the removal deletes.
            if (!committed)
                await RemovePageUnpublishedMetaverseObjectsAsync();
            _pageUnpublishedMvoIds.Clear();
            await RemovePageStagedPendingExportsAsync();
        }
    }

    /// <summary>
    /// Removes the Pending Exports the page staged across parallel connections that its transaction did not make live
    /// (#2848): all of them when it rolled back, and only any whose staging failed when it committed. They are Incomplete,
    /// so no reader sees them meanwhile. A removal that fails is logged and left to the Worker's next start, which removes
    /// every Incomplete export, so it never hides the failure that stopped the page.
    /// </summary>
    private async Task RemovePageStagedPendingExportsAsync()
    {
        try
        {
            var removed = await _syncRepo.RemovePendingExportsStagedForTransactionAsync();
            if (removed > 0)
                Log.Information("RemovePageStagedPendingExportsAsync: Removed {Count} Pending Export(s) the page staged and never made live", removed);
        }
        catch (DbException ex)
        {
            Log.Error(ex, "RemovePageStagedPendingExportsAsync: Could not remove the Pending Exports the page staged and never made live; " +
                "the Worker removes them when it next starts");
        }
    }

    /// <summary>
    /// Runs <paramref name="writes"/> in one transaction, so they land together or not at all: one batch's state in the
    /// passes after the page loop (#3085), as <see cref="FlushPageStateAsync"/> writes a page's. Commit before handing the
    /// batch's history off, which the history writer refuses while a transaction is open; then removes any Pending Export
    /// the batch staged across parallel connections and did not make live. On the in-memory test store there is no
    /// transaction, and each write lands as it is made.
    /// </summary>
    private async Task WriteInOneTransactionAsync(Func<Task> writes)
    {
        try
        {
            await using var transaction = await _syncRepo.BeginTransactionAsync();
            await writes();
            if (transaction != null)
                await transaction.CommitAsync();
        }
        finally
        {
            await RemovePageStagedPendingExportsAsync();
        }
    }

    /// <summary>
    /// Creates the page's projected Metaverse Objects ahead of its transaction, recorded as unpublished (#2848); see
    /// <see cref="FlushPageStateAsync"/>. Leaves <see cref="PersistPendingMetaverseObjectsAsync"/> nothing to create.
    /// </summary>
    private async Task CreatePageMetaverseObjectsAsync()
    {
        if (_pendingMvoCreates.Count == 0)
            return;

        ThrowIfAnyPendingGenerationUnresolved(_pendingMvoCreates);

        using (Diagnostics.Sync.StartSpan("CreateMetaverseObjects").SetTag("count", _pendingMvoCreates.Count))
        {
            await _syncRepo.CreateUnpublishedMetaverseObjectsAsync(_pendingMvoCreates, _activity.Id);
        }
        Log.Verbose("CreatePageMetaverseObjectsAsync: Created {Count} MVOs in batch", _pendingMvoCreates.Count);

        // Register each newly-Id'd MVO with the page identity map (#1612) so a later same-page load of the same row (a
        // rejoin further down the page, or cross-page reference resolution) resolves onto this instance rather than
        // treating it as unseen.
        foreach (var created in _pendingMvoCreates)
            _mvoIdentityMap.Register(created);

        _pageUnpublishedMvoIds.AddRange(_pendingMvoCreates.Select(mvo => mvo.Id));
        _pendingMvoCreates.Clear();
    }

    /// <summary>
    /// Removes the Metaverse Objects a failed page projected and never published (#2848), once its transaction has rolled
    /// back. An object something has joined since (another Connected System's synchronisation, running at the same time) is
    /// kept, and named in a warning: its source is projected again by the next run. A removal that fails is logged and
    /// left to the Worker's next start, so it never hides the failure that stopped the page.
    /// </summary>
    private async Task RemovePageUnpublishedMetaverseObjectsAsync()
    {
        if (_pageUnpublishedMvoIds.Count == 0)
            return;

        try
        {
            var removal = await _syncRepo.RemoveUnpublishedMetaverseObjectsAsync(_pageUnpublishedMvoIds);
            Log.Information("RemovePageUnpublishedMetaverseObjectsAsync: The page failed; removed {Removed} Metaverse Object(s) it projected and never published",
                removal.RemovedIds.Count);
            if (removal.KeptJoinedIds.Count > 0)
                Log.Warning("RemovePageUnpublishedMetaverseObjectsAsync: Kept {Count} Metaverse Object(s) the failed page projected, because another " +
                    "synchronisation joined them meanwhile; their sources will be projected again: {MvoIds}",
                    removal.KeptJoinedIds.Count, removal.KeptJoinedIds.Take(20));
        }
        catch (DbException ex)
        {
            LogUnpublishedRemovalFailure(ex);
        }
        catch (InvalidOperationException ex)
        {
            LogUnpublishedRemovalFailure(ex);
        }
    }

    private void LogUnpublishedRemovalFailure(Exception ex) =>
        Log.Error(ex, "RemovePageUnpublishedMetaverseObjectsAsync: Could not remove the {Count} Metaverse Object(s) the failed page projected; " +
            "the Worker removes them when it next starts", _pageUnpublishedMvoIds.Count);

    /// <summary>
    /// Records a page's history at the end of its page loop iteration (#2874). Overlapped, the history is prepared and
    /// released here, then written while the next page loads, is processed and saves its changes (#2924); the next page
    /// waits for it only as it hands its own history off, here (<see cref="SynchronisationHistoryWriter.HandOffPageAsync"/>),
    /// and the page loop's end waits for the last (<see cref="WaitForPageLoopHistoryAsync"/>). Inline, it is written
    /// before this returns, as any other flush is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Released means the run holds none of it: the Activity's items are cleared and detached, the page lookups cleared,
    /// and the batch's references into the objects the run is still working on cut, ids having been copied into scalars
    /// by the preparation. The batch's totals are counted only once its write has succeeded.
    /// </para>
    /// <para>
    /// The batch is prepared, and the Connected System Objects its change values refer to looked up, before the wait, so
    /// the wait comes last and the history written is the page's as it ended, whatever the next page saves meanwhile. When
    /// the wait finds the previous page's write failed, this page's history is still written and the run fails naming
    /// the previous page (see the writer).
    /// </para>
    /// </remarks>
    /// <param name="page">The 1-based page the flush records.</param>
    /// <param name="totalPages">The pages the run expects.</param>
    protected async Task FlushPageHistoryAsync(int page, int totalPages)
    {
        var writer = RequireHistoryWriter();
        // #2895: the page flush's time on the run's own thread, for the writer's end-of-run line.
        var flushStopwatch = System.Diagnostics.Stopwatch.StartNew();
        if (writer.Mode == SynchronisationHistoryWriteMode.Inline)
        {
            using (Diagnostics.Sync.StartSpan("FlushHistory"))
                await FlushHistoryAsync(page, totalPages);
            writer.RecordFlush(flushStopwatch.Elapsed);
            return;
        }

        SynchronisationHistoryBatch? batch = null;
        using (Diagnostics.Sync.StartSpan("FlushHistory"))
        {
            var prepared = PrepareHistory(page, totalPages);
            if (prepared != null)
            {
                (batch, var pageRpeis) = prepared.Value;
                if (pageRpeis.Count > 0)
                {
                    ReleaseWrittenItems(pageRpeis, batch);
                    ClearPageExecutionItemLookups();
                }

                batch.ReleaseRunObjects();
                using (Diagnostics.Sync.StartSpan("FindHistoryReferenceTargets"))
                    await _syncRepo.FindSynchronisationHistoryReferenceTargetsAsync(batch);
                OnHistoryHandedOffForTests?.Invoke(batch);
            }
        }
        writer.RecordFlush(flushStopwatch.Elapsed);

        if (batch == null)
        {
            // A page with nothing to record still waits here for the previous page's write, as a page with history does
            // as it hands its own off: otherwise a run of unchanged pages would carry on past a failing write, and a later
            // page could save its changes before the failure was found, beyond the one page the overlap allows (#2924).
            await WaitForHistoryAsync(SynchronisationHistoryBarrier.PageHandOff);
            return;
        }

        // Handed off once the flush's span has ended, so the write, which outlives it, is timed under the run's page loop
        // rather than under a flush that has already finished. The previous page's write is waited for here, so it ran
        // alongside this page's own writes, and is counted once it has succeeded.
        await writer.HandOffPageAsync(batch, CountWrittenHistory);
    }

    /// <summary>
    /// Records the run's history so far (#2874) and waits for it: the execution items on the Activity, with their
    /// outcomes, change records, causal edges and match candidates, and the Metaverse Object change records queued since
    /// the last flush, all in one transaction. Then accumulates the items' summary stats and releases them from memory.
    /// For every flush outside the page loops, which go on only once their history is written.
    ///
    /// IMPORTANT: This method MUST be called BEFORE any SaveChangesAsync that might trigger
    /// DetectChanges() while RPEIs are in Activity.RunProfileExecutionItems. DetectChanges()
    /// scans the tracked Activity's collection, discovers RPEIs as new items, marks them as
    /// Added, and inserts them prematurely. If this method later attempts raw SQL insert of
    /// the same RPEIs, it causes duplicate key violations.
    ///
    /// In production (raw SQL): clears RPEIs from Activity.RunProfileExecutionItems and detaches
    /// from change tracker to prevent re-insertion by subsequent SaveChangesAsync calls.
    ///
    /// In tests (the in-memory store): leaves RPEIs in Activity.RunProfileExecutionItems for test
    /// assertions, unless the store simulates the production path.
    /// </summary>
    /// <param name="page">The 1-based page the flush records, or 0 for a flush outside the page loop.</param>
    /// <param name="totalPages">The pages the run expects, or 0.</param>
    protected async Task FlushHistoryAsync(int page = 0, int totalPages = 0)
    {
        var writer = RequireHistoryWriter();
        var prepared = PrepareHistory(page, totalPages);
        if (prepared == null)
            return;

        var (batch, pageRpeis) = prepared.Value;

        // Handed off and waited for at once: a failure propagates here, as it is, where the flush's caller attributes it.
        // The references are looked up as for a page's batch (#2924), so both write the same history; nothing runs
        // alongside this write, so the answer is the one the write would have found.
        await _syncRepo.FindSynchronisationHistoryReferenceTargetsAsync(batch);
        OnHistoryHandedOffForTests?.Invoke(batch);
        await writer.HandOffAsync(batch);
        var written = await writer.WaitAsync(SynchronisationHistoryBarrier.AwaitedFlush);

        if (pageRpeis.Count == 0)
            return;

        if (written!.ItemsWrittenOutsideTracking)
        {
            // Production: accumulate summary stats from this batch before clearing RPEIs.
            // Stats are computed incrementally per-flush, eliminating the need to keep all RPEIs
            // in memory for a final calculation (which caused OOM at 100K+ objects).
            Worker.AccumulateActivitySummaryStats(_activity, pageRpeis);
            ReleaseWrittenItems(pageRpeis, batch);
        }
        // Tests (the in-memory store): RPEIs stay in Activity.RunProfileExecutionItems for test
        // assertions. Stats are computed at activity completion by CalculateActivitySummaryStats
        // in CompleteActivityBasedOnExecutionResultsAsync (assignment, not accumulation).

        ClearPageExecutionItemLookups();
    }

    /// <summary>
    /// Waits, as the page loop ends however it ends, for the last page's history (#2874), before the steps that follow read
    /// what the pages recorded. The written page's totals are counted here.
    /// </summary>
    /// <exception cref="SynchronisationHistoryPersistenceException">A page's history was not written.</exception>
    protected Task WaitForPageLoopHistoryAsync() => WaitForHistoryAsync(SynchronisationHistoryBarrier.PageLoopExit);

    /// <summary>
    /// Throws if a page's history write has already failed, without waiting for one in flight (#2874): for the page loop
    /// to check before it loads another page, so a run whose history is failing loads nothing more.
    /// </summary>
    /// <exception cref="SynchronisationHistoryPersistenceException">A page's history was not written.</exception>
    protected void ThrowIfHistoryWriteFailed() => RequireHistoryWriter().ThrowIfFaulted();

    private async Task WaitForHistoryAsync(SynchronisationHistoryBarrier barrier)
    {
        var written = await RequireHistoryWriter().WaitAsync(barrier);
        if (written != null)
            CountWrittenHistory(written);
    }

    /// <summary>
    /// Counts an overlapped batch's items in the Activity's totals once its write has succeeded, so a page whose history
    /// was not written is never counted.
    /// </summary>
    private void CountWrittenHistory(SynchronisationHistoryWriteResult written)
    {
        if (written.Batch.Items.Count == 0)
            return;

        // The items were released when the batch was handed off, which only a store writing them outside its change
        // tracking allows; only such a store is ever written to concurrently (SupportsConcurrentHistoryWrites).
        if (!written.ItemsWrittenOutsideTracking)
            throw new InvalidOperationException(
                "Overlapped synchronisation history writes need a store that writes execution items outside its change tracking, " +
                "since the run releases them as it hands them off; this store kept them.");

        Worker.AccumulateActivitySummaryStats(_activity, written.Batch.Items);
    }

    private SynchronisationHistoryWriter RequireHistoryWriter() => _historyWriter
        ?? throw new InvalidOperationException("Synchronisation history is recorded only within a run (RunWithHistoryWriterAsync).");

    /// <summary>
    /// Prepares the history recorded since the last flush, on the run's thread: every id assigned, the Metaverse Object
    /// change queues taken. Null when there is nothing to record.
    /// </summary>
    private (SynchronisationHistoryBatch Batch, List<ActivityRunProfileExecutionItem> PageRpeis)? PrepareHistory(int page, int totalPages)
    {
        var pageRpeis = _activity.RunProfileExecutionItems.ToList();
        if (pageRpeis.Count == 0 && _pendingMvoChangesToPersist.Count == 0 && _pendingMvoChangeAttributesToPersist.Count == 0)
            return null;

        SynchronisationHistoryBatch batch;
        var prepareStopwatch = System.Diagnostics.Stopwatch.StartNew();
        using (var prepareSpan = Diagnostics.Sync.StartSpan("SyncHistoryPrepare"))
        {
            // Items the obsolete CSO deletion wrote with their Deleted change records (#2807): their rows and records exist,
            // so the write brings the rows up to date and writes everything else of theirs, but not those again.
            HashSet<Guid>? rowsWrittenWithDeletion = null;
            if (pageRpeis.Count > 0)
            {
                PrepareRpeisForPersistence(pageRpeis);
                if (_rpeiIdsWrittenWithDeletion.Count > 0)
                    rowsWrittenWithDeletion = pageRpeis.Where(r => _rpeiIdsWrittenWithDeletion.Contains(r.Id)).Select(r => r.Id).ToHashSet();
            }

            // Every id assigned here, on the run's thread; the write assigns none. The item change records (e.g. a
            // provisioned CSO's "Added" record, created before its item had an id) are written only when Connected System
            // Object change tracking is on.
            batch = _syncRepo.PrepareSynchronisationHistory(pageRpeis, rowsWrittenWithDeletion, _csoChangeTrackingEnabled,
                _pendingMvoChangesToPersist, _pendingMvoChangeAttributesToPersist, page, totalPages);
            prepareSpan.SetTag("page", page)
                .SetTag("rpeiCount", batch.Items.Count)
                .SetTag("outcomeCount", batch.Outcomes.Count)
                .SetTag("csoChangeValueCount", batch.OutcomeChangeRecords.Concat(batch.ItemChangeRecords)
                    .Sum(c => c.AttributeChanges.Sum(a => a.ValueChanges.Count)))
                .SetTag("mvoChangeValueCount", batch.MetaverseObjectChanges.Concat(batch.MetaverseObjectChangeAppends)
                    .Sum(c => c.AttributeChanges.Sum(a => a.ValueChanges.Count)));
        }
        RequireHistoryWriter().RecordPreparation(prepareStopwatch.Elapsed);

        // The batch holds copies of the queues, so they start afresh for whatever the run records next.
        _pendingMvoChangesToPersist.Clear();
        _pendingMvoChangeAttributesToPersist.Clear();
        return (batch, pageRpeis);
    }

    /// <summary>
    /// Releases a batch's items from the run: cleared from the Activity's collection and detached from the change tracker
    /// so no later SaveChangesAsync inserts them again, and no later flush passes them again.
    /// </summary>
    private void ReleaseWrittenItems(List<ActivityRunProfileExecutionItem> pageRpeis, SynchronisationHistoryBatch batch)
    {
        _activity.RunProfileExecutionItems.Clear();
        _syncRepo.DetachRpeisFromChangeTracker(pageRpeis);
        _hasRawSqlSupport = true;

        // Released from the Activity, so no later flush passes them again. With the in-memory store they stay on the
        // Activity, and so in the set, for every later flush to skip as this one did.
        if (batch.ItemIdsWrittenWithDeletion.Count > 0)
            _rpeiIdsWrittenWithDeletion.ExceptWith(batch.ItemIdsWrittenWithDeletion);
    }

    /// <summary>
    /// Clears the per-page Metaverse Object to execution item lookups, used only within one page's processing.
    /// </summary>
    private void ClearPageExecutionItemLookups()
    {
        _mvoIdToRpei.Clear();
        _mvoIdsChangedByExportEvaluation.Clear();
        _deferredMvoRpeiMappings.Clear();
    }

    /// <summary>
    /// Readies execution items for writing: the Activity's id, an id of their own (time-ordered, #2807), the display
    /// snapshots of the Connected System Objects they name, the outcome fields only knowable once the page's Metaverse
    /// Objects are persisted, and their outcome summaries. Idempotent: an item readied once, then given further outcomes,
    /// is readied again before its outcomes are written.
    /// </summary>
    private void PrepareRpeisForPersistence(List<ActivityRunProfileExecutionItem> rpeis)
    {
        // Ensure all RPEIs have ActivityId set, IDs pre-generated, and CSO display snapshots populated
        foreach (var rpei in rpeis)
        {
            rpei.ActivityId = _activity.Id;
            if (rpei.Id == Guid.Empty)
                rpei.Id = TimeOrderedIds.New();

            // Snapshot CSO display fields (ExternalId, DisplayName, ObjectType) for historical preservation.
            // This centralised call ensures every sync RPEI gets snapshots regardless of creation path.
            if (rpei.ConnectedSystemObject != null)
                rpei.SnapshotCsoDisplayFields(rpei.ConnectedSystemObject);
        }

        // Retroactively update outcome descriptions and target entity IDs.
        // Sync outcome nodes are created before ApplyPendingMetaverseObjectAttributeChanges (which
        // sets DisplayName) and before PersistPendingMetaverseObjectsAsync (which assigns real IDs).
        // By this point both have run, so we can fill in any blanks.
        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
        {
            foreach (var rpei in rpeis)
            {
                var mvo = rpei.ConnectedSystemObject?.MetaverseObject;
                if (mvo == null) continue;

                foreach (var outcome in rpei.SyncOutcomes)
                {
                    if (outcome.OutcomeType is ActivityRunProfileExecutionItemSyncOutcomeType.Projected
                            or ActivityRunProfileExecutionItemSyncOutcomeType.Joined
                            or ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow)
                    {
                        // Fill in the MVO's description if it was blank at creation time. An all-zero
                        // GUID counts as blank: it is what NameOrId yields before the MVO is persisted,
                        // so treating it as a real description would leave it on display forever. The
                        // creation sites write the name only and so no longer produce it, but this is
                        // the last point at which a description can still be corrected, and it costs a
                        // string comparison to make the whole class of mistake self-healing.
                        if (IsBlankOrEmptyGuid(outcome.TargetEntityDescription)
                            && !string.IsNullOrWhiteSpace(mvo.NameOrId))
                        {
                            outcome.TargetEntityDescription = mvo.NameOrId;
                        }

                        // Fill in MVO ID if it was null at creation time (newly projected MVOs)
                        if (!outcome.TargetEntityId.HasValue && mvo.Id != Guid.Empty)
                        {
                            outcome.TargetEntityId = mvo.Id;
                        }
                    }
                }
            }
        }

        // Build OutcomeSummary strings from outcome trees before bulk insert.
        // This runs after all outcome nodes have been attached (including export evaluation).
        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
        {
            foreach (var rpei in rpeis)
                SyncOutcomeBuilder.BuildOutcomeSummary(rpei);
        }
    }

    /// <summary>
    /// Claims the configuration changes awaiting synchronisation that the worker offered this run (#2615), and records
    /// which Object Types the run must therefore process in full. Call it first, as the run starts: before the progress
    /// count and before any Synchronisation Rule is loaded.
    /// <para>
    /// The guarantee: the worker read the ids it offers before it loaded the Connected System with its Object Types and
    /// their Simple Mode Object Matching Rules, and this run loads the Synchronisation Rules after the claim. A change's
    /// row is written only after the change is saved, so every change claimed here is already in all of those. A change
    /// saved after the worker's read is not offered, however soon after it commits, and waits for the next run (see
    /// <see cref="ISyncRepository.ClaimConfigurationChangeSynchronisationsAsync"/>).
    /// </para>
    /// </summary>
    /// <param name="runKind">The run kind, for the log line.</param>
    protected async Task ClaimConfigurationChangesAwaitingSynchronisationAsync(string runKind)
    {
        _claimedConfigurationChanges = await _syncRepo.ClaimConfigurationChangeSynchronisationsAsync(_connectedSystem.Id, _configurationChangeIdsEligibleToClaim, _activity.Id);
        _objectTypeIdsToProcessInFull = _claimedConfigurationChanges.Select(c => c.ConnectedSystemObjectTypeId).ToHashSet();

        if (_claimedConfigurationChanges.Count == 0)
            return;

        // Which types, and how many changes are behind each, so the run's log explains why it processed a type in full.
        var summary = string.Join(", ", _claimedConfigurationChanges
            .GroupBy(c => c.ConnectedSystemObjectTypeId)
            .OrderBy(g => g.Key)
            .Select(g => $"{LogSanitiser.Sanitise(_connectedSystem.ObjectTypes?.FirstOrDefault(t => t.Id == g.Key)?.Name ?? g.Key.ToString(CultureInfo.InvariantCulture))} ({g.Count()})"));
        Log.Information("{RunKind}: {Count} configuration change(s) awaiting synchronisation claimed; processing every object of {ObjectTypeCount} Object Type(s) in full, with the changes behind each in brackets: {ObjectTypes}",
            runKind, _claimedConfigurationChanges.Count, _objectTypeIdsToProcessInFull.Count, summary);
    }

    /// <summary>
    /// Marks the configuration changes this run claimed as applied (#2615). Call it only where the run has completed and
    /// advanced the Delta Synchronisation watermark: a cancelled run, or one that failed, never gets here and so applies
    /// nothing, leaving the changes for the next run to claim again.
    /// <para>
    /// A run that completes with errors on individual objects still applies them, consistently with the watermark
    /// advancing: both record that the run completed, and the errors are reported on the objects' own execution items.
    /// </para>
    /// </summary>
    /// <param name="runKind">The run kind, for the log line.</param>
    protected async Task ApplyClaimedConfigurationChangesAsync(string runKind)
    {
        if (_claimedConfigurationChanges.Count == 0)
            return;

        var applied = await _syncRepo.ApplyClaimedConfigurationChangeSynchronisationsAsync(_activity.Id);
        if (applied == _claimedConfigurationChanges.Count)
        {
            Log.Information("{RunKind}: applied {Count} configuration change(s) that were awaiting synchronisation", runKind, applied);
            return;
        }

        // Only reachable when another synchronisation of this Connected System claimed some of them after this run did,
        // which overwrote this run's claim. That run applies them. Safe, since this run processed the types in full too.
        Log.Warning("{RunKind}: applied {Applied} of the {Claimed} configuration change(s) it claimed; a synchronisation of the same Connected System that overlapped this one holds the claim on the rest and applies them",
            runKind, applied, _claimedConfigurationChanges.Count);
    }

    /// <summary>
    /// Updates the Connected System's LastSyncCompletedAt timestamp to mark the sync as complete.
    /// This becomes the watermark for the next delta sync.
    /// Full sync also sets this to establish a baseline for subsequent delta syncs.
    /// </summary>
    protected async Task UpdateDeltaSyncWatermarkAsync()
    {
        using var span = Diagnostics.Sync.StartSpan("UpdateDeltaSyncWatermark");

        // Runtime state, written by its own statement (#2950): a save of the whole Connected System would put back
        // whatever this run loaded at its start, such as a Delta Import watermark an import has advanced since.
        var completedAt = DateTime.UtcNow;
        await _syncRepo.SetLastSyncCompletedAtAsync(_connectedSystem.Id, completedAt);
        _connectedSystem.LastSyncCompletedAt = completedAt;

        Log.Information("UpdateDeltaSyncWatermarkAsync: Updated delta sync watermark to {Timestamp}",
            _connectedSystem.LastSyncCompletedAt);

        span.SetSuccess();
    }

    /// <summary>
    /// Pass 1: Processes obsolete CSO teardown for a single Connected System Object. Pending Export
    /// confirmation is not part of synchronisation: every change to a CSO's values arrives through an
    /// import, which confirms Pending Exports against them (<c>SyncImportTaskProcessor.ReconcileSavedBatchAsync</c>).
    /// This must run for ALL CSOs in the page BEFORE Pass 2 (ProcessActiveConnectedSystemObjectAsync) runs,
    /// so that all disconnections are recorded in _pendingDisconnectedMvoIds before any join attempts.
    /// Without this ordering guarantee, a new CSO processed before an obsolete CSO (due to GUID ordering)
    /// would see a stale join count and incorrectly throw CouldNotJoinDueToExistingJoin.
    /// </summary>
    protected async Task ProcessObsoleteConnectedSystemObjectTeardownAsync(List<SyncRule> activeSyncRules, ConnectedSystemObject connectedSystemObject)
    {
        Log.Verbose($"ProcessObsoleteConnectedSystemObjectTeardownAsync: Pass 1 for CSO: {connectedSystemObject.Id}.");

        try
        {
            List<ActivityRunProfileExecutionItem> obsoleteExecutionItems;
            using (Diagnostics.Sync.StartSpan("ProcessObsoleteConnectedSystemObject"))
            {
                obsoleteExecutionItems = await ProcessObsoleteConnectedSystemObjectAsync(activeSyncRules, connectedSystemObject);
            }

            // Add execution items for obsolete CSO (created by ProcessObsoleteConnectedSystemObjectAsync)
            // Returns a single RPEI per CSO with Disconnected + CsoDeleted outcomes when a joined CSO is obsoleted
            if (obsoleteExecutionItems.Count > 0)
            {
                foreach (var item in obsoleteExecutionItems)
                    _activity.RunProfileExecutionItems.Add(item);
            }
        }
        catch (Exception e)
        {
            // Create execution item for unhandled error tracking
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
            runProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
            runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.UnhandledError;
            ActivityMessage.SetError(runProfileExecutionItem, e);
            runProfileExecutionItem.ErrorStackTrace = e.StackTrace;
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            Log.Error(e, "ProcessObsoleteConnectedSystemObjectTeardownAsync: Unhandled error during pass 1 for {CsoId}.",
                connectedSystemObject.Id);
        }
    }

    /// <summary>
    /// Pass 2: Processes joins, projections, and Attribute Flow for a single non-obsolete Connected System Object.
    /// This must run AFTER Pass 1 (ProcessObsoleteConnectedSystemObjectTeardownAsync) has completed for ALL CSOs in the page,
    /// ensuring _pendingDisconnectedMvoIds is fully populated before any join attempts.
    /// Skips obsolete CSOs (already handled in Pass 1).
    /// </summary>
    protected async Task ProcessActiveConnectedSystemObjectAsync(List<SyncRule> activeSyncRules, ConnectedSystemObject connectedSystemObject)
    {
        // The run has reached this object, so its synchronisation-pending mark (#2092) is cleared at page flush, whatever
        // the outcome below: obsolete (handled in Pass 1), skipped for want of rules, processed, or errored (an errored
        // object is reported on its own execution item, and the watermark has always passed it). Recorded before the
        // early returns for that reason; the clear itself applies only if the row is unchanged since the page load.
        // The one exception is an object Pass 1 held back (#2343), which keeps its mark for the next run to retry.
        if (connectedSystemObject.SynchronisationPending && _markedSeenRowVersions.ContainsKey(connectedSystemObject.Id) &&
            !_pendingHeldBackMarks.ContainsKey(connectedSystemObject.Id))
            _pendingSynchronisationPendingClears.Add(connectedSystemObject.Id);

        // Skip obsolete CSOs - already fully handled in Pass 1
        if (connectedSystemObject.Status == ConnectedSystemObjectStatus.Obsolete)
            return;

        // The object's shared-match record (#3334) is cleared unless this processing refuses its join as shared again
        // (ThrowIfSharedMatchAsync then sets it back), or a later object's ambiguity on this page names it.
        if (connectedSystemObject.SharedMatchMetaverseObjectId.HasValue || _pendingSharedMatchRecords.ContainsKey(connectedSystemObject.Id))
            _pendingSharedMatchRecords[connectedSystemObject.Id] = null;

        // Skip if no Synchronisation Rules defined AND not in simple mode — nothing to join/project/flow.
        // In simple mode, matching rules on the object type can drive joining even without Synchronisation Rules.
        if (activeSyncRules.Count == 0 && _connectedSystem.ObjectMatchingRuleMode != ObjectMatchingRuleMode.ConnectedSystem)
            return;

        Log.Verbose($"ProcessActiveConnectedSystemObjectAsync: Pass 2 for CSO: {connectedSystemObject.Id}.");

        try
        {
            MetaverseObjectChangeResult changeResult;
            using (Diagnostics.Sync.StartSpan("ProcessMetaverseObjectChanges"))
            {
                changeResult = await ProcessMetaverseObjectChangesAsync(activeSyncRules, connectedSystemObject);
            }

            // Handle execution item for successful changes (join, projection, Attribute Flow)
            if (changeResult.HasChanges)
            {
                // Check if an RPEI was already created for this CSO (in ProcessMetaverseObjectChangesAsync when MVO changes were captured)
                var existingRpei = _activity.RunProfileExecutionItems.FirstOrDefault(r => r.ConnectedSystemObject?.Id == connectedSystemObject.Id);
                if (existingRpei != null)
                {
                    // Update the existing RPEI with the ObjectChangeType
                    existingRpei.ObjectChangeType = changeResult.ChangeType;

                    // Propagate Attribute Flow count from change result (e.g., DisconnectedOutOfScope with attribute removals)
                    if (changeResult.AttributeFlowCount.HasValue)
                    {
                        existingRpei.AttributeFlowCount = changeResult.AttributeFlowCount;
                    }

                    // Attach the decision-time deletion policy snapshot (#119) when the out-of-scope
                    // disconnection's deletion rule evaluation recorded an outcome, so the decision stays
                    // explainable after the deletion configuration changes.
                    if (changeResult.MvoDeletionPolicySnapshotJson != null)
                    {
                        existingRpei.DeletionPolicySnapshotJson = changeResult.MvoDeletionPolicySnapshotJson;
                    }

                    // This item scheduled the deletion; the housekeeping deletion that follows names it (#1811).
                    if (changeResult.MvoScheduledForDeletion != null)
                        MetaverseObjectDeletionRuleApplier.RecordSchedulingItem(changeResult.MvoScheduledForDeletion, existingRpei);

                    // This item deleted the object; its Deleted change record names it (#2460).
                    if (changeResult.MvoDeletedImmediately != null)
                        MetaverseObjectDeletionRuleApplier.RecordDeletingItem(changeResult.MvoDeletedImmediately, existingRpei);

                    // Capture recalled (and any re-elected) attribute values for MVO change tracking (enables
                    // attribute change table in RPEI detail). Re-elected additions ride alongside the removals
                    // so the change record shows a handover to the surviving contributor, not just a blank.
                    if (changeResult.RecalledAttributeValues != null && changeResult.DisconnectedMvo != null)
                    {
                        _pendingMvoChanges.Add((changeResult.DisconnectedMvo, changeResult.RecalledAttributeAdditions ?? [],
                            changeResult.RecalledAttributeValues, changeResult.ChangeType, existingRpei, null, null, null));
                        CollectDerivedInputMarks(changeResult.DisconnectedMvo,
                            (changeResult.RecalledAttributeAdditions ?? []).Concat(changeResult.RecalledAttributeValues));

                        // Defensive parity with the new-RPEI branch below: surface genuine scope-exit clears as a
                        // NoContributor outcome when this RPEI already carries an outcome tree to attach to.
                        AddNoContributorOutcomeForScopeExit(existingRpei,
                            existingRpei.SyncOutcomes.FirstOrDefault(o => o.ParentSyncOutcome == null), changeResult);
                    }

                    // Defensive parity with the new-RPEI branch below (#242, Phase 2 work package J): record a
                    // re-elected generated mapping's outcome as a child of the existing root outcome, exactly as
                    // the ordinary Attribute Flow path records one. Not gated to Detailed mode: a generated value
                    // is as much an audit signal as the MvoDeletionScheduled case below.
                    if (changeResult.GeneratedValueOutcomes is { Count: > 0 })
                    {
                        var existingRootForGeneratedValues = existingRpei.SyncOutcomes.FirstOrDefault(o => o.ParentSyncOutcome == null);
                        if (existingRootForGeneratedValues != null)
                        {
                            foreach (var (generatedOutcomeType, attributeName, value) in changeResult.GeneratedValueOutcomes)
                            {
                                SyncOutcomeBuilder.AddChildOutcome(existingRpei, existingRootForGeneratedValues, generatedOutcomeType,
                                    targetEntityId: changeResult.DisconnectedMvoId,
                                    targetEntityDescription: changeResult.DisconnectedMvoDisplayName,
                                    detailMessage: $"{attributeName}: {value}");
                            }
                        }
                    }

                    // Defensive parity with the new-RPEI branch below (#1570): surface values preserved because no
                    // import source remains. Outside the recall guard above, because a wholly preserved
                    // disconnection stages no removals at all and would otherwise be silent.
                    if (changeResult.ChangeType is ObjectChangeType.DisconnectedOutOfScope or ObjectChangeType.OutOfScopeRetainJoin)
                        AddValuesPreservedOutcomeForScopeExit(existingRpei,
                            existingRpei.SyncOutcomes.FirstOrDefault(o => o.ParentSyncOutcome == null), changeResult);

                    // Defensive parity with the new-RPEI branch below (#1086): when the deletion rule was
                    // triggered by an out-of-scope disconnect whose RPEI already exists, record the MVO
                    // deletion fate outcome here too, so the deletion is never silently absent from the
                    // causality tree. Attached to the existing root outcome when one exists.
                    if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None
                        && changeResult.ChangeType == ObjectChangeType.DisconnectedOutOfScope
                        && changeResult.MvoDeletionFate != MvoDeletionFate.NotDeleted)
                    {
                        var deletionOutcomeType = changeResult.MvoDeletionFate == MvoDeletionFate.DeletedImmediately
                            ? ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted
                            : ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionScheduled;
                        var existingRoot = existingRpei.SyncOutcomes.FirstOrDefault(o => o.ParentSyncOutcome == null);
                        if (existingRoot != null && existingRpei.SyncOutcomes.All(o => o.OutcomeType != deletionOutcomeType))
                        {
                            SyncOutcomeBuilder.AddChildOutcome(existingRpei, existingRoot,
                                deletionOutcomeType,
                                targetEntityId: changeResult.DisconnectedMvoId,
                                targetEntityDescription: changeResult.DisconnectedMvoDisplayName,
                                detailMessage: ConnectedSystemObjectObsoletionService.BuildMvoDeletionDetailMessage(changeResult.MvoDeletionFate,
                                    changeResult.MvoDeletionReason, changeResult.MvoDeletionGracePeriod,
                                    changeResult.MvoDeletionEligibleDate));
                        }
                    }
                }
                else
                {
                    // Create a new RPEI (for cases like join/project without attribute changes)
                    var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
                    runProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
                    runProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
                    runProfileExecutionItem.ObjectChangeType = changeResult.ChangeType;

                    // Propagate Attribute Flow count from change result (e.g., DisconnectedOutOfScope with attribute removals)
                    if (changeResult.AttributeFlowCount.HasValue)
                    {
                        runProfileExecutionItem.AttributeFlowCount = changeResult.AttributeFlowCount;
                    }

                    // Attach the decision-time deletion policy snapshot (#119) when the out-of-scope
                    // disconnection's deletion rule evaluation recorded an outcome, so the decision stays
                    // explainable after the deletion configuration changes.
                    if (changeResult.MvoDeletionPolicySnapshotJson != null)
                    {
                        runProfileExecutionItem.DeletionPolicySnapshotJson = changeResult.MvoDeletionPolicySnapshotJson;
                    }

                    // This item scheduled the deletion; the housekeeping deletion that follows names it (#1811).
                    if (changeResult.MvoScheduledForDeletion != null)
                        MetaverseObjectDeletionRuleApplier.RecordSchedulingItem(changeResult.MvoScheduledForDeletion, runProfileExecutionItem);

                    // This item deleted the object; its Deleted change record names it (#2460).
                    if (changeResult.MvoDeletedImmediately != null)
                        MetaverseObjectDeletionRuleApplier.RecordDeletingItem(changeResult.MvoDeletedImmediately, runProfileExecutionItem);

                    // Capture recalled (and any re-elected) attribute values for MVO change tracking (enables
                    // attribute change table in RPEI detail). Re-elected additions ride alongside the removals
                    // so the change record shows a handover to the surviving contributor, not just a blank.
                    if (changeResult.RecalledAttributeValues != null && changeResult.DisconnectedMvo != null)
                    {
                        _pendingMvoChanges.Add((changeResult.DisconnectedMvo, changeResult.RecalledAttributeAdditions ?? [],
                            changeResult.RecalledAttributeValues, changeResult.ChangeType, runProfileExecutionItem, null, null, null));
                        CollectDerivedInputMarks(changeResult.DisconnectedMvo,
                            (changeResult.RecalledAttributeAdditions ?? []).Concat(changeResult.RecalledAttributeValues));
                    }

                    // Build sync outcome for RPEIs not already covered by ProcessMetaverseObjectChangesAsync
                    if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                    {
                        var outcomeType = changeResult.ChangeType switch
                        {
                            ObjectChangeType.Projected => ActivityRunProfileExecutionItemSyncOutcomeType.Projected,
                            ObjectChangeType.Joined => ActivityRunProfileExecutionItemSyncOutcomeType.Joined,
                            ObjectChangeType.DisconnectedOutOfScope => ActivityRunProfileExecutionItemSyncOutcomeType.DisconnectedOutOfScope,
                            // A retained join flowed nothing; recording it as AttributeFlow reported a flow that never
                            // happened and inflated the Activity's Attribute Flow count (#1649).
                            ObjectChangeType.OutOfScopeRetainJoin => ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin,
                            _ => ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow
                        };
                        // Include MVO info for outcomes (only store ID if already persisted). For
                        // DisconnectedOutOfScope the join has already been broken (and the MVO may
                        // already be queued for deletion), so the CSO's MetaverseObject navigation is
                        // null; fall back to the snapshot captured on the change result before the
                        // disconnection (#1086).
                        var mvoRef = connectedSystemObject.MetaverseObject;
                        Guid? mvoId = mvoRef != null && mvoRef.Id != Guid.Empty ? mvoRef.Id : changeResult.DisconnectedMvoId;
                        // Name, not NameOrId, for the same reason as the projection path below: on a
                        // projection the MVO is not persisted yet, so NameOrId's id fallback would write
                        // an all-zero GUID that the retroactive pass then treats as a real description.
                        string? mvoDescription = ObjectNaming.FirstPresent(mvoRef?.Name)
                                                 ?? changeResult.DisconnectedMvoDisplayName;

                        // Only put detailCount on AttributeFlow/DisconnectedOutOfScope root outcomes, not on Joined/Projected
                        int? rootDetailCount = outcomeType is ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow
                            or ActivityRunProfileExecutionItemSyncOutcomeType.DisconnectedOutOfScope
                            or ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin
                            ? changeResult.AttributeFlowCount : null;

                        // Attribute the Synchronisation Rule carried on the change result (#1085): the
                        // scoping rule for DisconnectedOutOfScope and OutOfScopeRetainJoin, the projecting
                        // rule for Projected.
                        var rootOutcome = SyncOutcomeBuilder.AddRootOutcome(runProfileExecutionItem, outcomeType,
                            targetEntityId: mvoId,
                            targetEntityDescription: mvoDescription,
                            detailCount: rootDetailCount,
                            syncRuleId: changeResult.SyncRuleId,
                            syncRuleName: changeResult.SyncRuleName,
                            joinMatch: changeResult.JoinMatch);

                        // Unique Value Generation (#242, Phase 2 work package J): one GeneratedValueAssigned
                        // child per resolved attribute from a re-elected survivor's own
                        // generated mapping, mirroring exactly where the ordinary Attribute Flow path records
                        // them: a child of the root, alongside (not nested inside) the AttributeFlow child
                        // below. Not gated to Detailed mode, since a generated value is as much an audit signal
                        // here as it is in the ordinary path.
                        if (changeResult.GeneratedValueOutcomes is { Count: > 0 })
                        {
                            foreach (var (generatedOutcomeType, attributeName, value) in changeResult.GeneratedValueOutcomes)
                            {
                                SyncOutcomeBuilder.AddChildOutcome(runProfileExecutionItem, rootOutcome, generatedOutcomeType,
                                    targetEntityId: mvoId,
                                    targetEntityDescription: mvoDescription,
                                    detailMessage: $"{attributeName}: {value}");
                            }
                        }

                        // A pure join (no accompanying Attribute Flow) that cancelled a previously scheduled
                        // deletion (#1620). Not gated to Detailed mode, matching MvoDeletionScheduled's own
                        // treatment: it is an audit signal in its own right, not incidental detail.
                        if (changeResult.ChangeType == ObjectChangeType.Joined
                            && changeResult.CancelledMvoDeletionDetailMessage != null)
                        {
                            SyncOutcomeBuilder.AddChildOutcome(runProfileExecutionItem, rootOutcome,
                                ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionCancelled,
                                targetEntityId: mvoId,
                                targetEntityDescription: mvoDescription,
                                detailMessage: changeResult.CancelledMvoDeletionDetailMessage);
                        }

                        // The object waiting to be provisioned the join took the place of (#3318).
                        if (changeResult.ChangeType == ObjectChangeType.Joined)
                            AddReplacedPendingProvisioningOutcome(runProfileExecutionItem, rootOutcome, connectedSystemObject);

                        // In Detailed mode, add AttributeFlow child under DisconnectedOutOfScope when attributes were recalled.
                        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed
                            && changeResult.ChangeType is ObjectChangeType.DisconnectedOutOfScope or ObjectChangeType.OutOfScopeRetainJoin
                            && changeResult.AttributeFlowCount is > 0)
                        {
                            SyncOutcomeBuilder.AddChildOutcome(runProfileExecutionItem, rootOutcome,
                                ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow,
                                detailCount: changeResult.AttributeFlowCount);
                        }

                        // In Detailed mode, surface scope-exit clears with no surviving contributor (#91), mirroring
                        // the NoContributor emission on the obsoletion path's Disconnected RPEI.
                        if (changeResult.ChangeType is ObjectChangeType.DisconnectedOutOfScope or ObjectChangeType.OutOfScopeRetainJoin)
                            AddNoContributorOutcomeForScopeExit(runProfileExecutionItem, rootOutcome, changeResult);

                        // In Detailed mode, surface values preserved because no import source remains (#1570),
                        // mirroring the ValuesPreserved emission on the obsoletion path's Disconnected RPEI.
                        if (changeResult.ChangeType is ObjectChangeType.DisconnectedOutOfScope or ObjectChangeType.OutOfScopeRetainJoin)
                            AddValuesPreservedOutcomeForScopeExit(runProfileExecutionItem, rootOutcome, changeResult);

                        // Add MVO deletion fate outcome for DisconnectedOutOfScope when the deletion rule
                        // was triggered. The outcome carries the deleted Metaverse Object's id and display
                        // name snapshot plus the Deletion Rule reason and any grace period (#1086).
                        if (changeResult.ChangeType == ObjectChangeType.DisconnectedOutOfScope
                            && changeResult.MvoDeletionFate != MvoDeletionFate.NotDeleted)
                        {
                            var deletionOutcomeType = changeResult.MvoDeletionFate == MvoDeletionFate.DeletedImmediately
                                ? ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted
                                : ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionScheduled;

                            SyncOutcomeBuilder.AddChildOutcome(runProfileExecutionItem, rootOutcome,
                                deletionOutcomeType,
                                targetEntityId: mvoId,
                                targetEntityDescription: mvoDescription,
                                detailMessage: ConnectedSystemObjectObsoletionService.BuildMvoDeletionDetailMessage(changeResult.MvoDeletionFate,
                                    changeResult.MvoDeletionReason, changeResult.MvoDeletionGracePeriod,
                                    changeResult.MvoDeletionEligibleDate));
                        }
                    }

                    _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

                    // A join or projection with nothing flowing can still stage exports when it moves a connection
                    // criterion's scope (#2021), so the item is registered for them as the Attribute Flow path registers
                    // its own; an item another object already registered for this Metaverse Object keeps them.
                    if (changeResult.ChangeType is ObjectChangeType.Joined or ObjectChangeType.Projected &&
                        connectedSystemObject.MetaverseObject is { } joinedMvo)
                    {
                        if (joinedMvo.Id != Guid.Empty)
                            _mvoIdToRpei.TryAdd(joinedMvo.Id, runProfileExecutionItem);
                        else
                            _deferredMvoRpeiMappings.Add((joinedMvo, runProfileExecutionItem));
                    }
                }
            }

            // Pass 2 completed without error, so the object has been re-evaluated: clear any Temporal Scope
            // Reconciler flag at page flush. Recorded here (not before the try) so a failed re-evaluation leaves
            // the flag set and the reconciler re-flags it next sweep (fail-safe).
            if (connectedSystemObject.ScopeReviewPending)
                _pendingScopeReviewClears.Add(connectedSystemObject.Id);

            // Same fail-safe for the derived-input mark (#1750): cleared only once the object's derived flows have been
            // re-evaluated without error. An object that errors keeps its mark and is selected again next run.
            // Kept, too, when the object's derived pass reported an Attribute Flow error (decision 10), unlike an
            // ordinary flow's mapping-level error, which follows the ScopeReviewPending behaviour above.
            if (connectedSystemObject.DerivedInputChangePending &&
                !_derivedFlowErroredCsoIds.Contains(connectedSystemObject.Id) &&
                _markedSeenRowVersions.ContainsKey(connectedSystemObject.Id))
            {
                _pendingDerivedInputClears.Add(connectedSystemObject.Id);
            }
        }
        catch (SyncJoinException joinEx)
        {
            // Create execution item for join-specific errors with proper error type
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
            runProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
            runProfileExecutionItem.ErrorType = joinEx.ErrorType;
            ActivityMessage.SetError(runProfileExecutionItem, joinEx);
            runProfileExecutionItem.MatchCandidates = [.. joinEx.MatchCandidates];
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            Log.Warning("ProcessActiveConnectedSystemObjectAsync: Join error for {CsoId}: {Message}",
                connectedSystemObject.Id, LogSanitiser.Sanitise(joinEx.Message));
        }
        catch (SyncExpressionEvaluationException expressionEx)
        {
            // An inbound attribute-flow expression threw while evaluating. This is a configuration/data
            // issue with the Synchronisation Rule's expression, not a JIM bug: error the object (so it is surfaced
            // loudly and never silently swallowed) but let the activity continue for other objects. The
            // CSO's pending attribute changes are discarded (never applied), so the MVO is left untouched.
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
            runProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
            runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ExpressionEvaluationError;
            ActivityMessage.SetError(runProfileExecutionItem, ActivityMessage.ExpressionEvaluationFailed(expressionEx));
            runProfileExecutionItem.ErrorStackTrace = expressionEx.StackTrace;
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            // The joined MVO (if any) is the page's one canonical instance (#1612): a later CSO in this same
            // page that joins the same MVO would otherwise inherit this CSO's stale, never-applied pending
            // values alongside its own when it calls ApplyPendingMetaverseObjectAttributeChanges. Clearing
            // here, not just discarding the reference, keeps "the MVO is left untouched" true for every CSO
            // that shares it for the rest of the page.
            ClearStalePendingAttributeChanges(connectedSystemObject);

            Log.Error(expressionEx, "ProcessActiveConnectedSystemObjectAsync: Expression evaluation error during pass 2 for {CsoId}. Target attribute '{Attribute}', expression '{Expression}'.",
                connectedSystemObject.Id, LogSanitiser.Sanitise(expressionEx.TargetAttributeName), LogSanitiser.Sanitise(expressionEx.Expression));
        }
        catch (SyncExpressionMissingInputException missingInputEx)
        {
            // An Expression read an attribute this object has no value for, and the mapping's Missing Input
            // Behaviour is Fail the object: the administrator has said a partially populated object is worse than
            // none here, so error it and leave the Metaverse Object untouched (the CSO's pending attribute changes
            // are discarded), while every other object in the run carries on. Nothing failed to evaluate, which is
            // why this is not an ExpressionEvaluationError.
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
            runProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
            runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ExpressionMissingInput;
            ActivityMessage.SetError(runProfileExecutionItem, missingInputEx.Describe());
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            // See the identical guard in the ExpressionEvaluationError catch above: the MVO is the page's
            // shared canonical instance, so a later same-page joiner must not inherit this CSO's leftovers.
            ClearStalePendingAttributeChanges(connectedSystemObject);

            Log.Warning("ProcessActiveConnectedSystemObjectAsync: Expression not evaluated for {CsoId}; no value for {MissingInputs}. Target attribute '{Attribute}', expression '{Expression}'.",
                connectedSystemObject.Id, LogSanitiser.Sanitise(string.Join(", ", missingInputEx.MissingInputs)),
                LogSanitiser.Sanitise(missingInputEx.TargetAttributeName), LogSanitiser.Sanitise(missingInputEx.Expression));
        }
        catch (ScopingCriterionFailedException scopingEx)
        {
            // A scoping criterion could not be evaluated for this object (#2053): whether it is in scope is unknown,
            // so it is neither brought into scope nor taken out, and keeps any join it has. Configuration for the
            // administrator to correct, named in the message; every other object in the run carries on.
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
            runProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
            runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed;
            ActivityMessage.SetError(runProfileExecutionItem, scopingEx);
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            // As for the expression errors above: anything staged on a shared Metaverse Object is never applied.
            ClearStalePendingAttributeChanges(connectedSystemObject);

            Log.Warning("ProcessActiveConnectedSystemObjectAsync: Scope of {CsoId} could not be decided: {Message}",
                connectedSystemObject.Id, LogSanitiser.Sanitise(scopingEx.Message));
        }
        catch (Exception e)
        {
            // Create execution item for unhandled error tracking
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = connectedSystemObject;
            runProfileExecutionItem.ConnectedSystemObjectId = connectedSystemObject.Id;
            runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.UnhandledError;
            ActivityMessage.SetError(runProfileExecutionItem, e);
            runProfileExecutionItem.ErrorStackTrace = e.StackTrace;
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            Log.Error(e, "ProcessActiveConnectedSystemObjectAsync: Unhandled error during pass 2 for {CsoId}.",
                connectedSystemObject.Id);
        }
    }

    /// <summary>
    /// Clears an errored CSO's never-applied pending attribute value lists from its joined Metaverse Object,
    /// if any. Attribute Flow stages additions/removals on the MVO's <c>PendingAttributeValueAdditions</c> /
    /// <c>PendingAttributeValueRemovals</c> before an expression throws; on the pre-#1612 assumption that
    /// every CSO in a page held its own distinct MVO instance, leaving those lists unapplied was harmless -
    /// the instance was simply discarded. With the page identity map (#1612), the MVO is the one shared
    /// canonical instance for its Id, so a LATER Connected System Object in the same page that joins the
    /// same MVO and calls <c>ApplyPendingMetaverseObjectAttributeChanges</c> would otherwise silently apply
    /// this failed CSO's stale pending values alongside its own.
    /// <para>
    /// It also withdraws the CSO from the page's deferred reference pass, which an error raised after the
    /// ordinary Attribute Flow (a withdrawal's re-election, a derived flow) would otherwise leave it queued for:
    /// that pass re-flows the object's mappings and applies what they stage, so the object the error says was
    /// left as it was would have its Metaverse Object changed anyway (#2336).
    /// </para>
    /// </summary>
    private void ClearStalePendingAttributeChanges(ConnectedSystemObject connectedSystemObject)
    {
        _pendingReferenceAttributeProcessing.RemoveAll(pending => pending.Cso == connectedSystemObject);

        var mvo = connectedSystemObject.MetaverseObject;
        if (mvo == null)
            return;

        mvo.PendingAttributeValueAdditions.Clear();
        mvo.PendingAttributeValueRemovals.Clear();
        mvo.PendingMergeSupplies.Clear();
    }

    /// <summary>
    /// Emits a NoContributor child outcome for a scope-exit disconnection when recalled attributes were genuinely
    /// cleared: not re-elected to a surviving contributor, no other value remaining, and not frozen under a grace
    /// period (frozen values are unmarked from the removals before capture, so they never reach this count).
    /// Mirrors <see cref="ProcessObsoleteConnectedSystemObjectAsync"/>'s NoContributor emission on the obsoletion
    /// Disconnected RPEI (#91). A no-op outside Detailed tracking, when no root outcome exists to attach to, when
    /// no recall occurred, or when nothing was genuinely cleared.
    /// </summary>
    private void AddNoContributorOutcomeForScopeExit(
        ActivityRunProfileExecutionItem rpei,
        ActivityRunProfileExecutionItemSyncOutcome? rootOutcome,
        MetaverseObjectChangeResult changeResult)
    {
        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed
            || rootOutcome == null
            || changeResult.RecalledAttributeValues == null
            || changeResult.DisconnectedMvo == null)
            return;

        var clearedAttributeCount = CountClearedAttributes(
            changeResult.DisconnectedMvo,
            changeResult.RecalledAttributeAdditions ?? [],
            changeResult.RecalledAttributeValues);
        if (clearedAttributeCount > 0)
        {
            SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome,
                ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor,
                targetEntityDescription: changeResult.DisconnectedMvo.NameOrId,
                detailCount: clearedAttributeCount);
        }
    }

    /// <summary>
    /// Emits a ValuesPreserved child outcome for a scope-exit disconnection whose sole-contributed values were
    /// preserved as last known state because no remaining joined system carries an enabled import Synchronisation
    /// Rule for the object's type (#1570). Without it the preservation is silent, and "why does this object still
    /// have values" has no answer in the causality view. Mirrors the emission on the obsoletion path's
    /// Disconnected RPEI. A no-op outside Detailed tracking, when no root outcome exists to attach to, or when
    /// nothing was preserved for this reason (a pending deletion's freeze explains itself via the deletion outcome).
    /// </summary>
    private void AddValuesPreservedOutcomeForScopeExit(
        ActivityRunProfileExecutionItem rpei,
        ActivityRunProfileExecutionItemSyncOutcome? rootOutcome,
        MetaverseObjectChangeResult changeResult)
    {
        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed
            || rootOutcome == null
            || changeResult.PreservedNoSourceAttributeCount <= 0
            || rpei.SyncOutcomes.Any(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ValuesPreserved))
            return;

        SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome,
            ActivityRunProfileExecutionItemSyncOutcomeType.ValuesPreserved,
            targetEntityDescription: changeResult.DisconnectedMvoDisplayName,
            detailCount: changeResult.PreservedNoSourceAttributeCount,
            detailMessage: "No remaining Connected System carries an enabled import Synchronisation Rule for this " +
                "Metaverse Object's type, so the disconnecting system's values were preserved as last known state.");
    }

    /// <summary>
    /// Builds the RPEI error message for a failed attribute-flow expression. The expression is sanitised
    /// (CWE-117) because it is administrator-authored but still untrusted; the inner exception message
    /// (from the expression evaluator) describes the concrete failure.
    /// </summary>
    /// <summary>
    /// Records an export rule's scoping criterion that could not be evaluated for a Metaverse Object as that object's
    /// error, naming the object, so the administrator can find it and the criterion.
    /// </summary>
    private void RecordExportScopingFailure(MetaverseObject mvo, ScopingCriterionFailedException scopingEx)
    {
        var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
        runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed;
        ActivityMessage.SetError(runProfileExecutionItem, ActivityMessage.Create(nameof(ActivityMessages.ExportScopingFailed), ActivityMessage.CauseOf(scopingEx), mvo.Id.ToString()));
        _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

        Log.Warning("EvaluateOutboundExportsAsync: Export scope of MVO {MvoId} could not be decided: {Message}",
            mvo.Id, LogSanitiser.Sanitise(scopingEx.Message));
    }

    /// <summary>
    /// Check if a CSO has been obsoleted and delete it, applying any joined Metaverse Object changes as necessary.
    /// Respects the InboundOutOfScopeAction setting on import Synchronisation Rules to determine whether to disconnect.
    /// Deleting a Metaverse Object can have downstream impacts on other Connected System Objects.
    /// CSO deletions are batched for performance - call FlushObsoleteCsoOperationsAsync() at page boundaries.
    /// When a joined CSO is obsoleted with Disconnect action, two RPEIs are produced:
    /// 1. Disconnected - records the CSO-MVO join being broken (with any attribute removals)
    /// 2. Deleted - records the CSO being removed from the connector space
    /// </summary>
    /// <returns>The execution items if CSO was obsoleted (for the caller to add to the activity), empty list otherwise.</returns>
    protected async Task<List<ActivityRunProfileExecutionItem>> ProcessObsoleteConnectedSystemObjectAsync(
        List<SyncRule> activeSyncRules,
        ConnectedSystemObject connectedSystemObject)
    {
        // The per-object obsoletion semantics live in the reusable core in JIM.Application (#809 Phase 1
        // extraction), which returns its decisions as data; this adapter supplies the run's collaborators
        // and folds the staged output into the page-flush accumulators, so run-time behaviour is unchanged.
        // The Metaverse Object deletion rule is evaluated AND applied via ProcessMvoDeletionRuleAsync,
        // left in this processor because applying the decision is entangled with the flush machinery here
        // (immediate-deletion queueing with cross-object dedup, grace-period marker queueing onto the
        // page-flush MVO update batch with Activity initiator attribution) and is shared with the
        // withdrawal-recall path; the core drives when it runs and consumes its verdict.
        _remainingImportSourceEvaluator ??= new RemainingImportSourceEvaluator(_syncRepo);
        var joinedMvo = connectedSystemObject.MetaverseObject;
        var result = await ConnectedSystemObjectObsoletionService.ProcessObsoleteConnectedSystemObjectAsync(
            connectedSystemObject,
            activeSyncRules,
            ContributorRecallScope.ForObsoletingConnectedSystemObject(connectedSystemObject),
            _attributePriorityContext,
            _remainingImportSourceEvaluator,
            _syncEngine,
            _syncRepo,
            _syncServer.IsCsoInScopeForImportRule,
            _objectTypes,
            _expressionEvaluator,
            _activity.PrepareRunProfileExecutionItem,
            _syncOutcomeTrackingLevel,
            ProcessMvoDeletionRuleAsync,
            recordPreRecallAttributeSnapshot: mvo =>
            {
                // First snapshot wins: a second CSO of the same MVO obsoleting in the same page must not
                // overwrite the pre-recall state the first capture recorded.
                if (!_preRecallAttributeSnapshots.ContainsKey(mvo.Id))
                    _preRecallAttributeSnapshots[mvo.Id] = mvo.AttributeValues.ToList();
            },
            // Unique Value Generation (#242, Phase 2 work package H fix): a survivor re-elected during this
            // object's own obsoletion recall can carry a generated mapping; resolve it inline through this
            // run's own Unique Value Generation context (outcomes and errors attributed to the obsoleting
            // CSO), so the value lands in mvo.PendingAttributeValueAdditions before this method's caller
            // captures the additions/removals for change tracking and export evaluation below.
            resolvePendingGeneratedValues: resolvedMvo => ResolvePendingGeneratedValuesAsync(connectedSystemObject, resolvedMvo));

        // Fold the staged output into the page-flush accumulators, exactly as the in-processor
        // implementation populated them.
        _quietCsosToDelete.AddRange(result.QuietCsoDeletions);
        foreach (var (cso, executionItem) in result.CsoDeletions)
            _obsoleteCsosToDelete.Add((cso, executionItem));
        if (result.MvoAttributeChange is { } mvoChange)
        {
            _pendingMvoChanges.Add((mvoChange.Mvo, mvoChange.Additions, mvoChange.Removals, mvoChange.ChangeType, mvoChange.ExecutionItem, null, null, null));

            // A recall on obsoletion changes the Metaverse Object like any other flow, so a derived flow on another
            // system's rule reading a recalled attribute must be re-evaluated there (#1750).
            CollectDerivedInputMarks(mvoChange.Mvo, mvoChange.Additions.Concat(mvoChange.Removals));
        }
        // ProcessMvoDeletionRuleAsync (invoked earlier inside the core, via the
        // processMvoDeletionRuleAsync delegate) may already have queued this same MVO instance for its
        // grace-period deletion markers, ahead of the attribute-recall change staged here.
        // QueueMvoForUpdate dedupes by Id (not just by reference), consolidating deliberately if the
        // two ever turn out to be distinct instances of the same MVO.
        if (result.MvoToUpdate != null)
            QueueMvoForUpdate(result.MvoToUpdate);
        if (result.ExportEvaluation is { } exportEvaluation)
            _pendingExportEvaluations.Add((exportEvaluation.Mvo, exportEvaluation.ChangedAttributes, exportEvaluation.RemovedAttributes));
        if (result.DisconnectedMetaverseObjectId is { } disconnectedMvoId)
        {
            _pendingDisconnectedMvoIds.Add(disconnectedMvoId);

            // The obsoleted object's item is the item for the Metaverse Object it left, so the export evaluation queued
            // above (the recall's, or the connection scope's) records what it did on it: the rule's values recalled, its
            // queued changes withdrawn, the account handed to another rule, as it does for an ordinary scope exit. An item
            // another object of the page already registered for this Metaverse Object keeps it.
            if (result.ExecutionItems.Count > 0)
                _mvoIdToRpei.TryAdd(disconnectedMvoId, result.ExecutionItems[0]);
        }
        if (result.ScopeReviewMetaverseObjectId is { } reviewMvoId)
            _pendingReProvisioningReviewMvoIds.Add(reviewMvoId);

        // Held back (#2336): the object stays obsolete and joined, for this system's next Delta Synchronisation (#2343).
        if (result.UndecidableSurvivorScope != null && connectedSystemObject.MetaverseObject is { } heldBackMvo)
            HoldBackForRetry(connectedSystemObject, heldBackMvo);
        else if (joinedMvo != null && result.ExecutionItems.Count > 0)
            QueueConnectionScopeEvaluation(connectedSystemObject, joinedMvo);

        return result.ExecutionItems;
    }

    /// <summary>
    /// Keeps a Connected System Object that a surviving contributor's undecidable scope held back (#2336) selected for
    /// its Connected System's next synchronisation, Delta Synchronisation included (#2343): the run leaves its
    /// synchronisation-pending mark (#2092) in place, and the page flush sets the mark where the object did not already
    /// carry it. Until the survivor's scope can be decided, each run reports the same error for the object and changes
    /// nothing; the run after the Full Import that decides it finishes what was held back.
    /// </summary>
    private void HoldBackForRetry(ConnectedSystemObject connectedSystemObject, MetaverseObject metaverseObject)
    {
        _pendingHeldBackMarks[connectedSystemObject.Id] = metaverseObject;
        _pendingSynchronisationPendingClears.Remove(connectedSystemObject.Id);
    }

    /// <summary>
    /// Processes the MVO deletion rule when a connector is disconnected.
    /// Handles three deletion rules:
    /// - Manual: No automatic deletion
    /// - WhenLastConnectorDisconnected: Delete when ALL CSOs are disconnected
    /// - WhenAuthoritativeSourceDisconnected: Delete per the configured trigger mode (when any selected
    ///   source disconnects, or only once no selected source remains connected) (#119)
    /// Following industry-standard identity management practices, this method NEVER deletes the MVO directly.
    /// Instead, it sets LastConnectorDisconnectedDate and lets housekeeping handle actual deletion.
    /// </summary>
    /// <param name="mvo">The Metaverse Object to evaluate for deletion.</param>
    /// <param name="disconnectingSystemId">The ID of the Connected System whose CSO was disconnected.</param>
    /// <param name="remainingConnectedSystemIds">The Connected System ID of each CSO still joined to the
    /// MVO after disconnection: one entry per CSO, duplicates preserved when a system holds multiple
    /// joined CSOs.</param>
    /// <returns>
    /// The applied deletion decision, including the fate, the human-readable reason and any grace
    /// period, so callers can surface the reason on MvoDeleted/MvoDeletionScheduled outcomes (#1086).
    /// </returns>
    protected async Task<(MvoDeletionDecision Decision, string? PolicySnapshotJson)> ProcessMvoDeletionRuleAsync(MetaverseObject mvo, int disconnectingSystemId, IReadOnlyCollection<int> remainingConnectedSystemIds)
    {
        // Resolve the disconnecting system's name so the deletion reason names it rather than showing
        // a bare id. The disconnecting CSO always belongs to the system this task is processing, so its
        // name is to hand; leave null (id fallback) if that invariant ever fails to hold.
        var disconnectingSystemName = disconnectingSystemId == _connectedSystem.Id ? _connectedSystem.Name : null;
        var decision = _syncEngine.EvaluateMvoDeletionRule(mvo, disconnectingSystemId, remainingConnectedSystemIds, disconnectingSystemName);

        // Capture the decision-time policy snapshot (#119) BEFORE applying the decision, so it records
        // the facts the engine evaluated (mode, sources, remaining sources) rather than post-apply state.
        var policySnapshotJson = await BuildMvoDeletionPolicySnapshotJsonAsync(mvo, disconnectingSystemId, remainingConnectedSystemIds, decision);
        var appliedFate = await ApplyMvoDeletionDecisionAsync(mvo, decision, disconnectingSystemId, policySnapshotJson);

        // The applied fate should always match the engine's decision (both derive from the same grace
        // period configuration); rebuild the decision defensively if they ever diverge so callers see
        // what actually happened.
        if (appliedFate == decision.Fate)
            return (decision, policySnapshotJson);

        return (new MvoDeletionDecision
        {
            Fate = appliedFate,
            GracePeriod = decision.GracePeriod,
            Reason = decision.Reason
        }, policySnapshotJson);
    }

    /// <summary>
    /// Resolves a Connected System's display name for decision-time snapshots (#119). The current run's
    /// system resolves without I/O; other systems resolve from the run-scoped id-to-name map, fetched at
    /// most once per run profile execution (the map is a tiny table; per-MVO queries are not acceptable
    /// on the hot path).
    /// </summary>
    private async Task<string> ResolveConnectedSystemNameAsync(int connectedSystemId)
    {
        if (connectedSystemId == _connectedSystem.Id)
            return _connectedSystem.Name;

        _connectedSystemNamesById ??= await _syncRepo.GetConnectedSystemNamesAsync();
        return _connectedSystemNamesById.TryGetValue(connectedSystemId, out var name)
            ? name
            : $"Connected System {connectedSystemId}";
    }

    /// <summary>
    /// Builds the decision-time deletion policy snapshot (#119) for a deletion rule evaluation, serialised
    /// for storage on the outcome-bearing execution item and, for scheduled deletions, on the MVO itself.
    /// A snapshot is produced whenever the evaluation records an outcome: the deletion was triggered
    /// (scheduled or immediate), or a WhenAuthoritativeSourceDisconnected rule evaluated a listed source
    /// but mode semantics decided not to trigger (the evaluated-but-not-triggered case). A plain non-event
    /// (rule not applicable, disconnecting system not a listed source) produces no snapshot.
    /// </summary>
    /// <returns>The serialised snapshot, or null when the evaluation was a non-event.</returns>
    private async Task<string?> BuildMvoDeletionPolicySnapshotJsonAsync(
        MetaverseObject mvo,
        int disconnectingSystemId,
        IReadOnlyCollection<int> remainingConnectedSystemIds,
        MvoDeletionDecision decision)
    {
        var type = mvo.Type;
        if (type == null)
            return null;

        var triggerIds = type.DeletionTriggerConnectedSystemIds ?? [];
        var evaluatedAgainstSourceList = type.DeletionRule == MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected
            && triggerIds.Contains(disconnectingSystemId);
        if (decision.Fate == MvoDeletionFate.NotDeleted && !evaluatedAgainstSourceList)
            return null;

        var snapshot = new MvoDeletionPolicySnapshot
        {
            DeletionRule = type.DeletionRule,
            TriggerMode = type.DeletionTriggerMode,
            GracePeriod = type.DeletionGracePeriod,
            TriggeringSystemId = disconnectingSystemId,
            TriggeringSystemName = await ResolveConnectedSystemNameAsync(disconnectingSystemId),
            // Carried so a grace-period deletion, executed by housekeeping in a later Activity, can still
            // attribute the cascade it causes to the reason this run decided on (#1223).
            ReasonCode = decision.ReasonCode,
            // Record when the deletion becomes due, so surfaces can answer "when?" without deriving it
            // from the disconnection time and a grace period that may since have been reconfigured (#119).
            DeletionEligibleDate = decision.Fate == MvoDeletionFate.DeletionScheduled && decision.GracePeriod.HasValue
                ? DateTime.UtcNow.Add(decision.GracePeriod.Value)
                : null
        };

        foreach (var sourceSystemId in triggerIds)
        {
            snapshot.SelectedSourceSystemIds.Add(sourceSystemId);
            snapshot.SelectedSourceSystemNames.Add(await ResolveConnectedSystemNameAsync(sourceSystemId));
        }

        // The listed sources still holding a joined CSO at decision time, distinct (a source with two
        // joined CSOs is one remaining source).
        foreach (var remainingSourceSystemId in remainingConnectedSystemIds.Where(triggerIds.Contains).Distinct())
        {
            snapshot.RemainingConnectedSourceSystemIds.Add(remainingSourceSystemId);
            snapshot.RemainingConnectedSourceSystemNames.Add(await ResolveConnectedSystemNameAsync(remainingSourceSystemId));
        }

        return snapshot.ToJson();
    }

    /// <summary>
    /// Applies an MVO deletion decision from the engine — handles I/O (queuing immediate deletion or
    /// queueing the grace-period markers onto the page-flush MVO update batch).
    /// </summary>
    private async Task<MvoDeletionFate> ApplyMvoDeletionDecisionAsync(MetaverseObject mvo, MvoDeletionDecision decision, int disconnectingSystemId, string? policySnapshotJson)
    {
        switch (decision.Fate)
        {
            case MvoDeletionFate.NotDeleted:
                return MvoDeletionFate.NotDeleted;

            case MvoDeletionFate.DeletedImmediately:
            case MvoDeletionFate.DeletionScheduled:
                // Remember why, before the decision goes out of scope: the cascade this deletion goes on to
                // cause is attributed to this code, and nothing else records it (#1223).
                _mvoDeletionReasonCodes[mvo.Id] = decision.ReasonCode;
                return await MarkMvoForDeletionAsync(mvo, decision.Reason ?? "deletion rule triggered", disconnectingSystemId, policySnapshotJson);

            default:
                return MvoDeletionFate.NotDeleted;
        }
    }

    /// <summary>
    /// Processes MVO deletion based on grace period configuration.
    /// For 0-grace-period: queues for immediate synchronous deletion at page flush.
    /// For grace period > 0: marks for deferred deletion by housekeeping, queueing the marker fields onto
    /// the ordinary page-flush MVO update batch rather than persisting them immediately (see the grace
    /// branch below for why).
    /// </summary>
    /// <param name="mvo">The Metaverse Object to process for deletion.</param>
    /// <param name="reason">A description of why the MVO is being deleted (for logging).</param>
    /// <param name="triggeringSystemId">The Connected System whose disconnection triggered the deletion (#119).</param>
    /// <param name="policySnapshotJson">The decision-time policy snapshot to queue at mark-time so housekeeping can carry it onto the final deletion record (#119).</param>
    private async Task<MvoDeletionFate> MarkMvoForDeletionAsync(MetaverseObject mvo, string reason, int triggeringSystemId, string? policySnapshotJson)
    {
        var gracePeriod = mvo.Type!.DeletionGracePeriod;

        // Record which system's disconnection triggered the deletion (#119), on both paths: the grace
        // period path persists it for mode-aware cancellation and the Pending Deletions page; the
        // immediate path sets it in memory so the same-page reconnect check in
        // FlushPendingMvoDeletionsAsync can apply the same mode-aware predicate before the row goes.
        mvo.DeletionTriggeredBySystemId = triggeringSystemId;
        mvo.DeletionTriggeredBySystemName = await ResolveConnectedSystemNameAsync(triggeringSystemId);

        if (!gracePeriod.HasValue || gracePeriod.Value == TimeSpan.Zero)
        {
            // No grace period - delete synchronously during this sync page flush
            // Check if already queued (multiple CSOs from same MVO may disconnect in same page)
            if (!_pendingMvoDeletions.Any(m => m.Mvo.Id == mvo.Id))
            {
                Log.Information(
                    "MarkMvoForDeletionAsync: MVO {MvoId} queued for immediate deletion ({Reason}). No grace period configured.",
                    mvo.Id, reason);
                // Use the pre-recall attribute snapshot if available (captured before attribute
                // recall removed them), otherwise fall back to the MVO's current values.
                var finalAttributeValues = _preRecallAttributeSnapshots.TryGetValue(mvo.Id, out var snapshot)
                    ? snapshot
                    : mvo.AttributeValues.ToList();
                _preRecallAttributeSnapshots.Remove(mvo.Id);
                _pendingMvoDeletions.Add((mvo, finalAttributeValues));
            }
            return MvoDeletionFate.DeletedImmediately;
        }
        else
        {
            // Grace period configured - mark for deferred deletion by housekeeping
            // Capture initiator info NOW so housekeeping can preserve the audit trail
            mvo.LastConnectorDisconnectedDate = DateTime.UtcNow;
            mvo.DeletionInitiatedByType = _activity.InitiatedByType;
            mvo.DeletionInitiatedById = _activity.InitiatedById;
            mvo.DeletionInitiatedByName = _activity.InitiatedByName;

            // Persist the decision-time policy snapshot at mark-time (#119) so housekeeping can copy it
            // onto the final deletion record after the grace period, keeping the record reflecting the
            // policy that scheduled the deletion rather than the configuration at execution time.
            mvo.DeletionPolicySnapshotJson = policySnapshotJson;
            Log.Information(
                "MarkMvoForDeletionAsync: MVO {MvoId} marked for deletion ({Reason}). Eligible after {GracePeriod}. Initiator: {Initiator}. Triggered by system {TriggeringSystemId}.",
                mvo.Id, reason, gracePeriod.Value, _activity.InitiatedByName ?? "Unknown", triggeringSystemId);

            // Queue the LastConnectorDisconnectedDate, initiator info, triggering system and snapshot for
            // the page-flush batch update rather than persisting immediately here. This method runs during
            // Pass 1; were change detection on for it (it once was, until the flush), an immediate SaveChangesAsync
            // on the shared sync DbContext would walk every tracked entity's navigation properties -
            // including the tracked Activity's RunProfileExecutionItems collection, which holds this page's
            // RPEIs (created moments earlier for this CSO's disconnection). DetectChanges finds them as new
            // and inserts them early; the page flush's own raw-SQL RPEI insert then collides on the same Id
            // ("duplicate key value violates unique constraint"), failing the whole Activity. The marker
            // fields are plain scalar columns, so the ordinary batch MVO update
            // (PersistPendingMetaverseObjectsAsync -> UpdateMetaverseObjectsAsync) persists them correctly:
            // it uses UpdateDetachedSafe (Entry().State = Modified on the MVO alone), which never triggers a
            // context-wide DetectChanges. This method is reached via ProcessMvoDeletionRuleAsync, called both
            // from the CSO obsoletion path (whose caller, ProcessObsoleteConnectedSystemObjectAsync,
            // separately queues the same MVO for any attribute-recall changes once this call returns) and
            // from HandleCsoOutOfScopeAsync, either of which may already have queued this same MVO instance.
            // A later Pass 2 load of the same MVO (e.g. a same-page join) is resolved onto THIS instance by
            // the page identity map (#1612) before it ever reaches EstablishJoinAsync or QueueMvoForUpdate,
            // so the markers set here are visible to the rejoin's cancellation check and no consolidation is
            // needed for the ordinary case; QueueMvoForUpdate's own dedupe is a tripwire for a load site
            // that bypasses the map, not the mechanism this depends on.
            QueueMvoForUpdate(mvo);
            return MvoDeletionFate.DeletionScheduled;
        }
    }

    /// <summary>
    /// Clears every deletion marker from an MVO whose scheduled or queued deletion has been cancelled by a
    /// rejoin (#119): the disconnection date, the deletion initiator audit fields, the triggering system
    /// fields, the decision-time policy snapshot and the scheduling item (#1811). The markers travel together;
    /// clearing a subset would leave a cancelled deletion half-described.
    /// </summary>
    private static void ClearMvoDeletionMarkers(MetaverseObject mvo)
    {
        mvo.LastConnectorDisconnectedDate = null;
        mvo.DeletionInitiatedByType = ActivityInitiatorType.NotSet;
        mvo.DeletionInitiatedById = null;
        mvo.DeletionInitiatedByName = null;
        mvo.DeletionTriggeredBySystemId = null;
        mvo.DeletionTriggeredBySystemName = null;
        mvo.DeletionPolicySnapshotJson = null;
        mvo.DeletionScheduledByRunProfileExecutionItemId = null;
    }

    /// <summary>
    /// Clears both the EF change tracker and the page identity map (#1612) together. Every existing
    /// <c>_syncRepo.ClearChangeTracker()</c> call site in the sync processors must go through this method
    /// instead of calling the repository directly: the identity map's lifetime is "while the change tracker
    /// holds this page's Metaverse Object instances", so the two must always be cleared in lockstep. Leaving
    /// the map stale past a tracker clear would resolve a later load onto an instance the tracker (and
    /// therefore the database) no longer agrees with.
    /// </summary>
    protected void ClearPageTrackingState()
    {
        _syncRepo.ClearChangeTracker();
        _mvoIdentityMap.Clear();
        _joinMatchCandidates = null;
        _replacedPendingProvisionings.Clear();
        _snapshotReferenceNames.ForgetMisses();
    }

    /// <summary>
    /// The display identifier of the target Connected System Object each referenced Metaverse Object resolved to in this
    /// run's export change snapshots. Every report of one manager, and every group sharing a member, used to query the
    /// same object again (#2492: about 6 ms of each object's export evaluation on Scenario 032), and the groups of a large
    /// directory share members across pages too (#2939: 2.94 million references to 500,000 objects in one run).
    /// <list type="bullet">
    /// <item>A name found lives for the whole run: this processor serves one Run Profile execution, so it can never
    /// outlive it. It is filled from lookups and from the provisioning objects each page writes, and bounded by
    /// <see cref="SnapshotReferenceNameCache.DefaultCapacity"/>; why a name cannot go stale within the run is on the
    /// class.</item>
    /// <item>A lookup that found none lives only until the page boundary (<see cref="ClearPageTrackingState"/>) or until
    /// the page's provisioning objects are written (<see cref="FlushPendingExportOperationsAsync"/>), whichever is first,
    /// because the object may have been provisioned since.</item>
    /// </list>
    /// </summary>
    private readonly SnapshotReferenceNameCache _snapshotReferenceNames = new();

    /// <summary>
    /// Queues a Metaverse Object for the page-flush batch update (<see cref="_pendingMvoUpdates"/>), keyed
    /// by Id via <see cref="_pendingMvoUpdateIds"/> so a page holding thousands of objects does not pay an
    /// O(n) scan on the common (first-sight) path. Every <c>_pendingMvoUpdates.Add</c> in this class must go
    /// through this helper rather than adding directly.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each page is processed in two ordered passes (see PerformFullSyncAsync/PerformDeltaSyncAsync):
    /// Pass 1 tears down obsolete CSOs (and, via <see cref="MarkMvoForDeletionAsync"/>, schedules
    /// grace-period MVO deletions), then Pass 2 processes joins, projections and Attribute Flow for every
    /// other CSO in the page. Every load of a Metaverse Object anywhere in the page - Pass 1's CSO
    /// navigation, Pass 2's matching-rule join, a newly persisted projection - is resolved through
    /// <see cref="_mvoIdentityMap"/> onto one canonical CLR instance per Id (#1612). The identity map is now
    /// the PRIMARY mechanism that prevents a same-page Id from ever being queued under two distinct
    /// instances; the consolidation below is a tripwire for a load site that bypasses it, not the fix
    /// itself. Its Warning log firing at all, on a real page, would mean the map missed a load site; it
    /// staying silent across full integration sweeps is what confirms the map's coverage is complete.
    /// </para>
    /// <para>
    /// On a collision this keeps the newest (this call's) instance: an earlier-queued deletion-only instance
    /// never carries flowed attribute changes (<see cref="MarkMvoForDeletionAsync"/> only sets scalar marker
    /// fields), whereas every other queueing site in this class - this one included - has already applied
    /// its Attribute Flow to the instance it queues. What the older instance CAN carry that a newer one does
    /// not is the deletion-marker scalars, so those are copied across before the older instance is dropped
    /// (<see cref="CopyMvoDeletionMarkersIfMissing"/>). A matching defensive collapse in
    /// <c>SyncRepository.UpdateMetaverseObjectsBulkAsync</c> is the last-line backstop should this tripwire
    /// itself somehow be reached with state it cannot reconcile.
    /// </para>
    /// </remarks>
    private void QueueMvoForUpdate(MetaverseObject mvo)
    {
        if (_pendingMvoUpdateIds.Add(mvo.Id))
        {
            _pendingMvoUpdates.Add(mvo);
            return;
        }

        var existingIndex = _pendingMvoUpdates.FindIndex(m => m.Id == mvo.Id);
        var existing = _pendingMvoUpdates[existingIndex];
        if (ReferenceEquals(existing, mvo))
            return;

        Log.Warning(
            "QueueMvoForUpdate: MVO {MvoId} was queued twice in this page flush with distinct object " +
            "instances (a load site bypassed the page identity map, #1612). Consolidating onto one instance " +
            "before the batch update.",
            mvo.Id);

        CopyMvoDeletionMarkersIfMissing(from: existing, to: mvo);
        _pendingMvoUpdates[existingIndex] = mvo;
    }

    /// <summary>
    /// Whether a joined Metaverse Object must still be written by the page flush although this pass staged no value
    /// addition or removal for it (#2831): a value whose provenance Attribute Flow took over in place (#1292), which only
    /// the batch update stores, or a generation still unresolved, which must reach the page flush's integrity guard (it
    /// fails the page) rather than be dropped silently by skipping the write.
    /// </summary>
    private static bool RequiresWriteWithoutStagedChanges(MetaverseObject mvo) =>
        mvo.HasPendingProvenanceChanges || mvo.PendingGeneratedValues.Count > 0;

    /// <summary>
    /// Copies deletion-marker scalars (see <see cref="ClearMvoDeletionMarkers"/>) from one Metaverse Object
    /// instance to another, only when the source carries them and the destination does not. Used by
    /// <see cref="QueueMvoForUpdate"/>'s tripwire consolidation to preserve a grace-period deletion recorded
    /// on an instance that is about to be dropped in favour of a newer instance queued for the same MVO Id.
    /// </summary>
    private static void CopyMvoDeletionMarkersIfMissing(MetaverseObject from, MetaverseObject to)
    {
        if (!from.LastConnectorDisconnectedDate.HasValue || to.LastConnectorDisconnectedDate.HasValue)
            return;

        to.LastConnectorDisconnectedDate = from.LastConnectorDisconnectedDate;
        to.DeletionInitiatedByType = from.DeletionInitiatedByType;
        to.DeletionInitiatedById = from.DeletionInitiatedById;
        to.DeletionInitiatedByName = from.DeletionInitiatedByName;
        to.DeletionTriggeredBySystemId = from.DeletionTriggeredBySystemId;
        to.DeletionTriggeredBySystemName = from.DeletionTriggeredBySystemName;
        to.DeletionPolicySnapshotJson = from.DeletionPolicySnapshotJson;
        to.DeletionScheduledByRunProfileExecutionItemId = from.DeletionScheduledByRunProfileExecutionItemId;
    }

    /// <summary>
    /// Whether an outcome description carries no real information: blank, or the all-zero GUID that
    /// <see cref="MetaverseObject.NameOrId"/> produces when asked for a label before the object has
    /// been persisted and given an id. Both mean "not described yet" and are safe to overwrite.
    /// </summary>
    private static bool IsBlankOrEmptyGuid(string? description)
    {
        return string.IsNullOrWhiteSpace(description)
               || string.Equals(description.Trim(), EmptyGuidText, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string EmptyGuidText = Guid.Empty.ToString();

    /// <summary>
    /// Checks if the not-Obsolete CSO is joined to a Metaverse Object and updates it per any Synchronisation Rules,
    /// or checks to see if a Metaverse Object needs creating (projecting the CSO) according to any Synchronisation Rules.
    /// Changes to Metaverse Objects can have downstream impacts on other Connected System Objects.
    /// </summary>
    /// <returns>A result indicating what MVO changes occurred (projection, join, Attribute Flow).</returns>
    protected async Task<MetaverseObjectChangeResult> ProcessMetaverseObjectChangesAsync(List<SyncRule> activeSyncRules, ConnectedSystemObject connectedSystemObject)
    {
        Log.Verbose($"ProcessMetaverseObjectChangesAsync: Executing for: {connectedSystemObject.Id}.");
        if (connectedSystemObject.Status == ConnectedSystemObjectStatus.Obsolete)
            return MetaverseObjectChangeResult.NoChanges();

        // Skip if no Synchronisation Rules AND not in simple mode — nothing to join/project/flow.
        // In simple mode, matching rules on the object type can drive joining even without Synchronisation Rules.
        if (activeSyncRules.Count == 0 && _connectedSystem.ObjectMatchingRuleMode != ObjectMatchingRuleMode.ConnectedSystem)
            return MetaverseObjectChangeResult.NoChanges();

        // Track what kind of change occurred
        var wasJoined = false;
        var wasProjected = false;
        SyncRule? projectionSyncRule = null;

        // Populated by AttemptJoinAsync/EstablishJoinAsync when the join cancels a previously scheduled
        // grace-period deletion (#1620); threaded onto the returned MetaverseObjectChangeResult.Joined()
        // so whichever site ends up building the Joined root outcome (below, or the caller when this join
        // is the sole change) can attach the MvoDeletionCancelled child.
        string? cancelledMvoDeletionDetailMessage = null;
        string? cancelledMvoDeletionPolicySnapshotJson = null;

        // The match a join was made on (#2052), threaded the same way so the Joined root outcome records which Object
        // Matching Rule found the Metaverse Object and on what value.
        ImportMatch? joinMatch = null;

        // Get import Synchronisation Rules for this CSO type
        var importSyncRules = activeSyncRules
            .Where(sr => sr.Direction == SyncRuleDirection.Import && sr.ConnectedSystemObjectTypeId == connectedSystemObject.TypeId)
            .ToList();

        // Check if CSO is in scope for any import Synchronisation Rule before attempting join/projection
        List<SyncRule> inScopeImportRules;
        using (Diagnostics.Sync.StartSpan("GetInScopeImportRules"))
        {
            inScopeImportRules = await GetInScopeImportRulesAsync(connectedSystemObject, importSyncRules);
        }

        if (inScopeImportRules.Count == 0 && importSyncRules.Any(sr => sr.ObjectScopingCriteriaGroups.Count > 0))
        {
            // CSO is out of scope for all import Synchronisation Rules that have scoping criteria
            Log.Debug("ProcessMetaverseObjectChangesAsync: CSO {CsoId} is out of scope for all import Synchronisation Rules", connectedSystemObject.Id);

            // Handle out of scope based on InboundOutOfScopeAction
            using (Diagnostics.Sync.StartSpan("HandleCsoOutOfScope"))
            {
                var outOfScopeResult = await HandleCsoOutOfScopeAsync(connectedSystemObject, importSyncRules);
                // Return the result directly - it will be DisconnectedOutOfScope, OutOfScopeRetainJoin, or NoChanges
                return outOfScopeResult;
            }
        }

        // An import rule never writes to a Metaverse Object of another type (#3391). Checked before anything is staged, so
        // the object, its values and its accounts are left exactly as they are.
        if (connectedSystemObject.MetaverseObject is { } alreadyJoined)
        {
            var conflicts = SyncEngine.GetMetaverseObjectTypeConflicts(inScopeImportRules, importSyncRules, alreadyJoined.Type);
            if (conflicts.Count > 0)
            {
                _metaverseObjectTypeConflicts.Add((connectedSystemObject, importSyncRules));
                throw new SyncJoinException(ActivityRunProfileExecutionItemErrorType.MetaverseObjectTypeConflict,
                    SyncEngine.DescribeMetaverseObjectTypeConflict(conflicts, alreadyJoined, joined: true));
            }
        }

        // do we need to join, or project the CSO to the Metaverse?
        if (connectedSystemObject.MetaverseObject == null)
        {
            // CSO is not joined to a Metaverse Object.
            // inspect Synchronisation Rules to determine if we have any join or projection requirements.
            // try to join first, then project. the aim is to ensure we don't end up with duplicate Identities in the Metaverse.
            // Only use in-scope Synchronisation Rules for join/projection
            var scopedSyncRules = inScopeImportRules.Count > 0 ? inScopeImportRules : activeSyncRules;

            using (Diagnostics.Sync.StartSpan("AttemptJoin"))
            {
                (wasJoined, cancelledMvoDeletionDetailMessage, cancelledMvoDeletionPolicySnapshotJson, joinMatch) =
                    await AttemptJoinAsync(scopedSyncRules, connectedSystemObject, importSyncRules);
            }

            // were we able to join to an existing MVO?
            if (!wasJoined && connectedSystemObject.MetaverseObject == null)
            {
                // try and project the CSO to the Metaverse.
                // this may cause onward sync operations, so may take time.
                // Only use in-scope Synchronisation Rules for projection
                using (Diagnostics.Sync.StartSpan("AttemptProjection"))
                {
                    wasProjected = AttemptProjection(scopedSyncRules, connectedSystemObject, out projectionSyncRule);
                    if (wasProjected)
                        _pendingCsoJoinUpdates.Add(connectedSystemObject);
                }
            }
        }

        // are we joined yet?
        if (connectedSystemObject.MetaverseObject != null)
        {
            // Get the inbound Synchronisation Rules for this CSO type that this CSO is in scope for (#1199).
            // Scope is per rule, not per Connected System: a system may hold several import rules over the same
            // object type with different Scoping Criteria, which is the mechanism behind fine-grained authority
            // (a narrowly scoped rule taking authority for a subset of objects; see the worked example in
            // engineering/plans/done/ATTRIBUTE_PRIORITY.md). Flowing every rule regardless of its own scope
            // would let a rule the object is explicitly excluded from contribute anyway, which both corrupts the
            // Attribute Priority resolution for that attribute and silently ignores the administrator's scope.
            // inScopeImportRules is already filtered to this CSO's type and direction (it derives from
            // importSyncRules above) and treats an unscoped rule as in scope, so the common single-rule
            // topology is unaffected.
            var inboundSyncRules = inScopeImportRules;

            // process Synchronisation Rules to see if we need to flow any attribute updates from the CSO to the MVO.
            // IMPORTANT: Skip reference attributes in the first pass. Reference attributes (e.g., group members)
            // may point to CSOs that haven't been processed yet (processed later in this page).
            // Reference attributes will be processed in a second pass after all CSOs have MVOs.
            // Rules the object has left while another still covers it (#2821): each rule's own Out-of-Scope Action applies
            // when the object leaves that rule, so a Disconnect rule's values are withdrawn and the join stays. A join or
            // projection made in this pass has nothing of this system's to withdraw yet.
            var departedRules = wasJoined || wasProjected
                ? []
                : SyncEngine.GetDepartedImportRules(connectedSystemObject, importSyncRules, inScopeImportRules);
            if (departedRules.Count > 0 && await IsAnotherObjectFromThisSystemJoinedAsync(connectedSystemObject.MetaverseObject))
            {
                // A value records the rule and system that contributed it, not the object: with another object from this
                // system joined to the same Metaverse Object, the departed rule's values may be that object's, so they
                // are left alone, as the out-of-every-rule path leaves them (#2021).
                Log.Debug("ProcessMetaverseObjectChangesAsync: CSO {CsoId} left the scope of {Count} import rule(s), but another object from " +
                    "this Connected System is joined to MVO {MvoId}, so their values cannot be told apart and are left as they are.",
                    connectedSystemObject.Id, departedRules.Count, connectedSystemObject.MetaverseObject.Id);
                departedRules = [];
            }

            var attributeFlowErrors = new List<AttributeFlowError>();
            using (Diagnostics.Sync.StartSpan("ProcessInboundAttributeFlow"))
            {
                // While the covering rules flow, the departed rules' values hold no attribute against them, so a different
                // value replaces the departed one and the same value takes its provenance over.
                if (departedRules.Count > 0)
                    _attributePriorityContext?.BeginDisregardingIncumbents(departedRules.Select(rule => rule.SyncRuleId));
                try
                {
                    foreach (var inboundSyncRule in inboundSyncRules)
                    {
                        // evaluate inbound Attribute Flow Rules, skipping reference attributes
                        attributeFlowErrors.AddRange(
                            ProcessInboundAttributeFlow(connectedSystemObject, inboundSyncRule, skipReferenceAttributes: true));
                    }
                }
                finally
                {
                    if (departedRules.Count > 0)
                        _attributePriorityContext?.EndDisregardingIncumbents();
                }
            }

            // What the departed rules still hold once the covering rules have flowed is withdrawn here, before the
            // withdrawal re-election below hands each emptied attribute to the next contributor or lets it clear.
            _syncEngine.WithdrawDepartedRuleContributions(connectedSystemObject, departedRules.Select(rule => rule.SyncRuleId).ToList());

            // Create error RPEIs for MVA->SVA violations (#435): a multi-valued source with more than one value
            // targeting a single-valued attribute. The attribute does not flow; the object's other attributes do.
            RecordInboundAttributeFlowErrors(connectedSystemObject, attributeFlowErrors);

            // Queue this CSO for deferred reference attribute processing
            // This ensures reference attributes are processed after all CSOs in the page have MVOs
            _pendingReferenceAttributeProcessing.Add((connectedSystemObject, inboundSyncRules));

            // Orphaned-contribution recall (#1533): a value this system contributed via an Attribute Flow
            // mapping that no longer exists (deleted) has nothing asserting it any more, so stage its removal
            // here. A disabled mapping or rule is dormant, not gone, and its sole contributions are kept
            // (#1537; see RecallOrphanedContributions). Staged AFTER the live mappings have flowed (so a mapping
            // that re-flowed or took over the attribute is seen as its owner), and BEFORE the withdrawal
            // re-election below, which then hands the attribute to the next surviving contributor or lets it
            // clear as a NoContributor outcome.
            if (_attributePriorityContext != null)
                _syncEngine.RecallOrphanedContributions(connectedSystemObject, _attributePriorityContext);

            // A Merge value (#3059) one of this object's rules withdrew while another of its rules supplies it passes to
            // that rule now, whichever order they flowed in; the withdrawal re-election below cannot, since it looks only
            // beyond this object's Connected System.
            SyncEngine.CollapseMergeRetags(connectedSystemObject.MetaverseObject);

            // Withdrawal re-election (#91): an authoritative source withdrawing a value in place hands the
            // attribute to the next contributor in the same run, rather than leaving it blank until the survivor's
            // system next synchronises. Explicit "Null is a value" assertions write a marker into the additions, so
            // they are never treated as cleared here; the priority gate means only a winning rule's no-value
            // contribution can produce a clear.
            List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>? generatedValueOutcomesForRpei = null;
            if (_attributePriorityContext != null && connectedSystemObject.MetaverseObject.PendingAttributeValueRemovals.Count > 0)
            {
                var clearedAttributeIds = GetClearedAttributeIds(
                    connectedSystemObject.MetaverseObject,
                    connectedSystemObject.MetaverseObject.PendingAttributeValueAdditions,
                    connectedSystemObject.MetaverseObject.PendingAttributeValueRemovals);

                // A Merge attribute (#3059) is re-elected on any withdrawal, not only a clear: a value this object stopped
                // supplying stays, credited to its survivor, while another Connected System still supplies it.
                var withdrawnValues = connectedSystemObject.MetaverseObject.PendingAttributeValueRemovals
                    .Where(av => clearedAttributeIds.Contains(av.AttributeId) ||
                                 av.Attribute?.ContributionMode == AttributeContributionMode.Merge)
                    .ToList();

                if (withdrawnValues.Count > 0)
                {
                    try
                    {
                        using (Diagnostics.Sync.StartSpan("WithdrawalReElection"))
                            generatedValueOutcomesForRpei = await ReElectSurvivingContributorsAsync(connectedSystemObject.MetaverseObject, withdrawnValues, connectedSystemObject);
                    }
                    catch (ScopingCriterionFailedException)
                    {
                        // A survivor's scope could not be decided (#2336): the caller's catch errors the object and leaves
                        // the withdrawal undone. Re-election evaluates only survivors' scopes, so this is never this
                        // object's own scope; keep it marked so this system's next Delta Synchronisation retries (#2343).
                        HoldBackForRetry(connectedSystemObject, connectedSystemObject.MetaverseObject);
                        throw;
                    }
                }
            }

            // Unique Value Generation (#242, Phase 2 work package G) and Metaverse-Derived Attribute Flows (#1750,
            // FR 10): resolve this object's pending generated values inline, right here, so change tracking, outcomes,
            // export evaluation and drift detection below see the result exactly as they see any other Attribute
            // Flow contribution, interleaved level by level with the derived pass. Must run before "Count actual
            // attribute changes" (immediately below), since both stage their results the same way an ordinary
            // Attribute Flow writer does. Any outcome already resolved above, by a re-elected survivor's own
            // generated mapping (work package H fix), is merged in rather than lost.
            using (Diagnostics.Sync.StartSpan("ResolveGenerationsAndDerivedLevels"))
            {
                generatedValueOutcomesForRpei = await ResolveGenerationsAndDerivedLevelsAsync(
                    connectedSystemObject, inboundSyncRules, generatedValueOutcomesForRpei);
            }

            // Count actual attribute changes that were queued
            var attributesAdded = connectedSystemObject.MetaverseObject.PendingAttributeValueAdditions.Count;
            var attributesRemoved = connectedSystemObject.MetaverseObject.PendingAttributeValueRemovals.Count;

            // Collect changed attributes BEFORE applying pending changes (we need them for export evaluation)
            // Also capture removals separately so export can create Remove changes for multi-valued attributes
            var changedAttributes = connectedSystemObject.MetaverseObject.PendingAttributeValueAdditions
                .Concat(connectedSystemObject.MetaverseObject.PendingAttributeValueRemovals)
                .ToList();
            var removedAttributes = connectedSystemObject.MetaverseObject.PendingAttributeValueRemovals.Count > 0
                ? connectedSystemObject.MetaverseObject.PendingAttributeValueRemovals.ToHashSet()
                : null;

            // Metaverse-Derived Attribute Flows (#1750, "Position 2"): every attribute changed this pass (ordinary,
            // derived, generated and re-elected values alike; a provenance-only takeover stages nothing) marks the
            // other systems whose rules host a derived flow reading it, applied in bulk at page flush.
            CollectDerivedInputMarks(connectedSystemObject.MetaverseObject, changedAttributes);

            using (Diagnostics.Sync.StartSpan("CaptureMvoChanges"))
            {
                // Capture MVO changes for change tracking (before applying, so we have the pending lists)
                // Change objects will be created in batch at page boundary for performance
                // Create RPEI here so MVO changes can link to it for initiator context (User, ApiKey)
                if (attributesAdded > 0 || attributesRemoved > 0)
                {
                    var additions = connectedSystemObject.MetaverseObject.PendingAttributeValueAdditions.ToList();
                    var removals = connectedSystemObject.MetaverseObject.PendingAttributeValueRemovals.ToList();
                    // Determine the correct ObjectChangeType based on how the MVO was created/modified
                    var changeType = wasProjected ? ObjectChangeType.Projected
                        : wasJoined ? ObjectChangeType.Joined
                        : ObjectChangeType.AttributeFlow;
                    // Create RPEI for this CSO change - will be used to link MVO change to Activity for initiator context
                    var rpei = _activity.PrepareRunProfileExecutionItem();
                    rpei.ConnectedSystemObject = connectedSystemObject;
                    rpei.ConnectedSystemObjectId = connectedSystemObject.Id;
                    _activity.RunProfileExecutionItems.Add(rpei);

                    // Track Attribute Flow count when the primary change type is Join or Projection
                    // This prevents Attribute Flows from being "absorbed" into joins/projections
                    if (changeType is ObjectChangeType.Joined or ObjectChangeType.Projected)
                    {
                        rpei.AttributeFlowCount = attributesAdded + attributesRemoved;
                    }

                    // Record the projecting Synchronisation Rule (#399) on a Projected change only; every
                    // other change type has no single attributable rule at this point.
                    var projectingSyncRuleId = changeType == ObjectChangeType.Projected ? projectionSyncRule?.Id : null;
                    var projectingSyncRuleName = changeType == ObjectChangeType.Projected ? projectionSyncRule?.Name : null;
                    _pendingMvoChanges.Add((connectedSystemObject.MetaverseObject, additions, removals, changeType, rpei, null,
                        projectingSyncRuleId, projectingSyncRuleName));

                    // Build sync outcome tree on the RPEI
                    if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                    {
                        var outcomeType = changeType switch
                        {
                            ObjectChangeType.Projected => ActivityRunProfileExecutionItemSyncOutcomeType.Projected,
                            ObjectChangeType.Joined => ActivityRunProfileExecutionItemSyncOutcomeType.Joined,
                            _ => ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow
                        };
                        var mvo = connectedSystemObject.MetaverseObject;
                        // Only store the MVO ID if it's already persisted (non-empty).
                        // For newly projected MVOs, the ID is Guid.Empty until batch persistence.
                        var mvoId = mvo.Id != Guid.Empty ? mvo.Id : (Guid?)null;
                        // Name, not NameOrId. NameOrId falls back to the id, and for a newly projected MVO
                        // that id is still Guid.Empty here, so the fallback bakes an all-zero GUID into the
                        // description. Leaving it null lets the retroactive pass above fill it once the name
                        // has flowed and the real id exists; that pass only fills blanks, so a zero GUID
                        // written here would survive it and reach the causality view as the Identity's name.
                        var mvoDescription = ObjectNaming.FirstPresent(mvo.Name);

                        // Attribute the projecting Synchronisation Rule on Projected outcomes (#1085);
                        // Joined/AttributeFlow roots have no single attributable rule here.
                        var rootOutcome = SyncOutcomeBuilder.AddRootOutcome(rpei, outcomeType,
                            targetEntityId: mvoId,
                            targetEntityDescription: mvoDescription,
                            syncRuleId: changeType == ObjectChangeType.Projected ? projectionSyncRule?.Id : null,
                            syncRuleName: changeType == ObjectChangeType.Projected ? projectionSyncRule?.Name : null,
                            joinMatch: changeType == ObjectChangeType.Joined ? joinMatch : null);

                        // A rule the object left while another still covers it (#2821): the scope exit explains why its
                        // values changed, so it is recorded at every tracking level, naming the rule, with the count of
                        // values it had contributed. The join stays, so the outcome is the retained-join one.
                        foreach (var departed in departedRules)
                        {
                            SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome,
                                ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin,
                                targetEntityId: mvoId,
                                targetEntityDescription: mvoDescription,
                                detailCount: departed.ContributedValueCount,
                                syncRuleId: departed.SyncRuleId,
                                syncRuleName: departed.SyncRuleName);
                        }

                        // Unique Value Generation (#242, Phase 2 work package G): one GeneratedValueAssigned
                        // child per resolved attribute. Not gated to Detailed mode: a
                        // generated value is as much an audit signal as the MvoDeletionCancelled case below.
                        if (generatedValueOutcomesForRpei is { Count: > 0 })
                        {
                            foreach (var (generatedOutcomeType, attributeName, value) in generatedValueOutcomesForRpei)
                            {
                                SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome, generatedOutcomeType,
                                    targetEntityId: mvoId,
                                    targetEntityDescription: mvoDescription,
                                    detailMessage: $"{attributeName}: {value}");
                            }
                        }

                        // Not gated to Detailed mode: like the MvoDeletionScheduled outcome it counterparts, this
                        // is an audit signal in its own right, not incidental detail (#1620).
                        if (changeType == ObjectChangeType.Joined && cancelledMvoDeletionDetailMessage != null)
                        {
                            SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome,
                                ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionCancelled,
                                targetEntityId: mvoId,
                                targetEntityDescription: mvoDescription,
                                detailMessage: cancelledMvoDeletionDetailMessage);
                        }

                        // The object waiting to be provisioned the join took the place of (#3318).
                        if (changeType == ObjectChangeType.Joined)
                            AddReplacedPendingProvisioningOutcome(rpei, rootOutcome, connectedSystemObject);

                        // In Detailed mode, add a separate AttributeFlow child under Projected/Joined
                        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed
                            && changeType is ObjectChangeType.Projected or ObjectChangeType.Joined
                            && (attributesAdded + attributesRemoved) > 0)
                        {
                            SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome,
                                ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow,
                                targetEntityDescription: mvoDescription,
                                detailCount: attributesAdded + attributesRemoved);
                        }

                        // In Detailed mode, surface asserted-null contributions (#91) as a distinct outcome so an admin can
                        // see which blanks were positively asserted by a "Null is a value" contributor, rather than merely
                        // uncontributed. Asserted nulls are the NullValue marker rows written into the additions this run.
                        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed)
                        {
                            var assertedNullCount = additions.Count(av => av.NullValue);
                            if (assertedNullCount > 0)
                                SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome,
                                    ActivityRunProfileExecutionItemSyncOutcomeType.AssertedNull,
                                    targetEntityDescription: mvoDescription,
                                    detailCount: assertedNullCount);

                            // Also surface attributes cleared with no contributor (#91): a value was removed and no rule
                            // supplied a replacement (nor asserted the blank), so the attribute became blank by absence.
                            var clearedAttributeCount = CountClearedAttributes(mvo, additions, removals);
                            if (clearedAttributeCount > 0)
                                SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome,
                                    ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor,
                                    targetEntityDescription: mvoDescription,
                                    detailCount: clearedAttributeCount);
                        }

                        // Register MVO→RPEI mapping for export evaluation outcome linking.
                        // Newly projected MVOs have Guid.Empty as their ID until PersistPendingMetaverseObjectsAsync
                        // assigns real IDs. Defer these mappings and re-key after persistence.
                        if (connectedSystemObject.MetaverseObject.Id != Guid.Empty)
                            _mvoIdToRpei[connectedSystemObject.MetaverseObject.Id] = rpei;
                        else
                            _deferredMvoRpeiMappings.Add((connectedSystemObject.MetaverseObject, rpei));
                    }
                }
                else if (departedRules.Count > 0)
                {
                    // The object left a rule while another still covers it, and the covering rules wrote the very values
                    // the departed rule held (#2821): only who contributed them moved, so nothing above was staged. The
                    // scope exit is still an outcome and is never silent, so it gets an item of its own, as a scope exit
                    // that keeps its join does.
                    RecordDepartedImportRulesWithoutValueChanges(connectedSystemObject, departedRules);
                }
            }

            // Apply pending attribute value changes to the MVO
            using (Diagnostics.Sync.StartSpan("ApplyPendingMvoAttributeChanges"))
            {
                ApplyPendingMetaverseObjectAttributeChanges(connectedSystemObject.MetaverseObject);
            }

            // Unique Value Generation (#242, Phase 2 work package G): once this pass's changes are staged on
            // the object, reconcile the lifecycle of any generated attribute it holds a live assignment for
            // (plan: Assignment lifecycle row 3). Must run after ApplyPendingMetaverseObjectAttributeChanges,
            // which is what settles the object's final AttributeValues for this pass.
            ReconcileGeneratedValueAssignmentLifecycle(connectedSystemObject.MetaverseObject, connectedSystemObject);

            // Queue MVO for batch persistence at end of page (reduces database round trips)
            if (connectedSystemObject.MetaverseObject.Id == Guid.Empty)
            {
                // New MVO - queue for batch create
                _pendingMvoCreates.Add(connectedSystemObject.MetaverseObject);
            }
            else if (attributesAdded > 0 || attributesRemoved > 0 || wasJoined
                     || RequiresWriteWithoutStagedChanges(connectedSystemObject.MetaverseObject))
            {
                // Existing MVO this pass changed - queue for batch update. QueueMvoForUpdate dedupes by Id: a CSO
                // obsoleted earlier in this page (Pass 1) may already have queued a distinct CLR instance of this
                // same MVO for a grace-period deletion marker (SamePageJoinConflict).
                //
                // An object this pass left as it was is not queued (#2831): the batch update re-reads every value it
                // holds (every member of a large group) and rewrites its row to the values it already has. A join is
                // queued even with no value staged, because cancelling a scheduled deletion (EstablishJoinAsync) clears
                // the deletion markers on the row and nothing else writes them. A reference value that changes later
                // in the page queues the object from the deferred reference pass.
                QueueMvoForUpdate(connectedSystemObject.MetaverseObject);
            }

            // Queue for export evaluation after MVOs are persisted (need valid IDs for Pending Export FKs)
            // Merge with existing entry if the same MVO is already queued (e.g., multiple CSOs joined
            // to the same MVO, or scalar + reference changes processed in separate passes).
            using (Diagnostics.Sync.StartSpan("QueuePendingExportEvaluation"))
            {
                if (changedAttributes.Count > 0)
                {
                    MergeOrAddPendingExportEvaluation(connectedSystemObject.MetaverseObject, changedAttributes, removedAttributes);
                }

                if (wasProjected || wasJoined)
                {
                    QueueConnectionScopeEvaluation(connectedSystemObject, connectedSystemObject.MetaverseObject);
                    QueueJoinCoverageEvaluation(connectedSystemObject, connectedSystemObject.MetaverseObject);
                }
            }

            // Queue drift detection for the page flush, AFTER Metaverse Objects are persisted.
            // Corrective Pending Exports capture the Metaverse Object's id by value; a Metaverse Object
            // projected on this page has no id until PersistPendingMetaverseObjectsAsync assigns one, so
            // evaluating drift inline would stage a Pending Export with Guid.Empty in SourceMetaverseObjectId
            // and violate the foreign key to MetaverseObjects at flush time.
            _pendingDriftEvaluations.Add((connectedSystemObject, connectedSystemObject.MetaverseObject));

            // Return appropriate result based on what happened
            if (wasProjected)
            {
                return MetaverseObjectChangeResult.Projected(attributesAdded, projectionSyncRule);
            }
            if (wasJoined)
            {
                return MetaverseObjectChangeResult.Joined(attributesAdded, attributesRemoved,
                    cancelledMvoDeletionDetailMessage, cancelledMvoDeletionPolicySnapshotJson, joinMatch);
            }
            if (attributesAdded > 0 || attributesRemoved > 0)
            {
                return MetaverseObjectChangeResult.AttributeFlow(attributesAdded, attributesRemoved);
            }
            if (departedRules.Count > 0)
            {
                // The item recorded above for a scope exit that moved provenance only (#2821).
                return MetaverseObjectChangeResult.OutOfScopeRetainJoin();
            }
        }

        return MetaverseObjectChangeResult.NoChanges();
    }

    /// <summary>
    /// The per-object level loop (Metaverse-Derived Attribute Flows, #1750, plan Phase 3; FR 10). Level 0 resolves the
    /// generation requests the ordinary pass recorded, exactly as before the feature. Then, for each level 1 to the
    /// deepest level of the in-scope rules' Metaverse Object Types, the engine evaluates that level's derived flows
    /// hosted on <paramref name="inScopeRules"/> (this Connected System's rules only: a derived flow runs in its
    /// hosting system's own synchronisation), and any generation requests they recorded are resolved in one batch
    /// before the next level reads them. Each level is evaluated exactly once per object per pass: running a mapping
    /// twice would stage a duplicate pending addition. With no derived flow graph only level 0 runs, which is exactly
    /// the single generation resolve this replaced.
    /// </summary>
    /// <returns>The generated-value outcomes for the object's RPEI, <paramref name="outcomesSoFar"/> included; null
    /// when there are none, as before.</returns>
    private async Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>?> ResolveGenerationsAndDerivedLevelsAsync(
        ConnectedSystemObject cso,
        List<SyncRule> inScopeRules,
        List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>? outcomesSoFar)
    {
        var mvo = cso.MetaverseObject!;
        var outcomes = await ResolveAndMergePendingGenerationsAsync(cso, mvo, inScopeRules, outcomesSoFar);

        var graph = _attributePriorityContext?.DerivedFlowGraph;
        if (graph == null || inScopeRules.Count == 0)
            return outcomes;

        var maxLevel = inScopeRules
            .Select(rule => rule.MetaverseObjectTypeId)
            .Distinct()
            .Select(graph.MaxLevel)
            .Max();

        for (var level = 1; level <= maxLevel; level++)
        {
            List<AttributeFlowError> levelErrors;
            using (Diagnostics.Sync.StartSpan("EvaluateDerivedLevel").SetTag("level", level))
            {
                levelErrors = _syncEngine.EvaluateDerivedLevel(cso, level, inScopeRules, _objectTypes!, _expressionEvaluator, _attributePriorityContext!);
            }

            // Surfaced exactly as the ordinary pass's mapping-level errors are (decision 10); a thrown derived
            // expression error propagates to ProcessActiveConnectedSystemObjectAsync and fails the object, as an
            // ordinary one does. Each names its hosting Synchronisation Rule.
            RecordInboundAttributeFlowErrors(cso, levelErrors);
            if (levelErrors.Count > 0)
                _derivedFlowErroredCsoIds.Add(cso.Id);

            outcomes = await ResolveAndMergePendingGenerationsAsync(cso, mvo, inScopeRules, outcomes);
        }

        return outcomes;
    }

    /// <summary>
    /// Resolves <paramref name="mvo"/>'s pending generation requests, if it has any (one <c>ResolveAsync</c> batch),
    /// and merges their outcomes into <paramref name="outcomesSoFar"/>. Costs nothing when there are none.
    /// </summary>
    private async Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>?> ResolveAndMergePendingGenerationsAsync(
        ConnectedSystemObject cso,
        MetaverseObject mvo,
        IReadOnlyList<SyncRule> inScopeRules,
        List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>? outcomesSoFar)
    {
        if (mvo.PendingGeneratedValues.Count == 0)
            return outcomesSoFar;

        var resolvedHere = await ResolvePendingGeneratedValuesAsync(cso, mvo, csoIsJoinedToObject: true, inScopeRules: inScopeRules);
        return outcomesSoFar == null ? resolvedHere : [.. outcomesSoFar, .. resolvedHere];
    }

    /// <summary>
    /// Records one error execution item per inbound Attribute Flow error: a separate error RPEI, not a failure on the
    /// object's change RPEI, so the object's other attributes still synchronise and both are individually visible.
    /// Shared by the ordinary pass and the derived pass so the two can never surface the same fault differently.
    /// </summary>
    private void RecordInboundAttributeFlowErrors(ConnectedSystemObject cso, List<AttributeFlowError> errors)
    {
        foreach (var attributeFlowError in errors)
        {
            var errorRpei = _activity.PrepareRunProfileExecutionItem();
            errorRpei.ConnectedSystemObject = cso;
            errorRpei.ConnectedSystemObjectId = cso.Id;
            var (errorType, errorMessage) = DescribeAttributeFlowError(attributeFlowError, exporting: false, targetSystemName: null);
            errorRpei.ErrorType = errorType;
            ActivityMessage.SetError(errorRpei, errorMessage);
            _activity.RunProfileExecutionItems.Add(errorRpei);
        }
    }

    /// <summary>
    /// Metaverse-Derived Attribute Flows (#1750, "Position 2"): records, for the page flush, which OTHER Connected
    /// Systems must re-evaluate <paramref name="mvo"/> because a derived flow on their rules reads one of the attributes
    /// in <paramref name="changedValues"/>. The system being synchronised is excluded: its own derived pass has already
    /// run on this pass's values. In memory only; the marks are applied in one bulk update per page. A no-op when the
    /// run has no derived flow graph or nothing changed.
    /// </summary>
    private void CollectDerivedInputMarks(MetaverseObject mvo, IEnumerable<MetaverseObjectAttributeValue> changedValues)
    {
        var graph = _attributePriorityContext?.DerivedFlowGraph;
        if (graph == null && _exportFormInputReaders.Count == 0)
            return;

        if (mvo.Type == null)
        {
            // Every sync load includes the Metaverse Object's type; without it the graph cannot be consulted, and a
            // silent skip would leave a derived value stale indefinitely, so say so.
            Log.Warning("CollectDerivedInputMarks: Metaverse Object {MvoId} has no Metaverse Object Type loaded; cannot determine which " +
                "Connected Systems' derived Attribute Flows read its changed attributes, so none are marked.", mvo.Id);
            return;
        }

        var changed = changedValues.ToList();
        foreach (var connectedSystemId in DerivedInputMarking.GetConnectedSystemsToMark(graph, mvo.Type.Id, changed, _connectedSystem.Id))
            _pendingDerivedInputMarks.Add((mvo, connectedSystemId));

        // Generated Value Forms (#2023): an export expression built from a generated value is not a derived flow, so the
        // graph does not know its inputs; the generated value's own system is marked for them here.
        var exportFormReaders = changed
            .Select(value => value.AttributeId != 0 ? value.AttributeId : value.Attribute?.Id ?? 0)
            .Distinct()
            .SelectMany(attributeId => _exportFormInputReaders.GetValueOrDefault((mvo.Type.Id, attributeId)) ?? [])
            .Where(connectedSystemId => connectedSystemId != _connectedSystem.Id)
            .Distinct();
        foreach (var connectedSystemId in exportFormReaders)
            _pendingDerivedInputMarks.Add((mvo, connectedSystemId));
    }

    /// <summary>
    /// Page flush for the Connected System Object marks: applies the page's collected derived-input marks (#1750) as one
    /// bulk update, then clears, in one guarded statement, the derived-input mark on this system's objects whose
    /// re-evaluation succeeded and the synchronisation-pending mark (#2092) on those the page processed and whose
    /// join-state write did not already clear it; none makes a per-object call. Runs after the page's Metaverse Objects
    /// are persisted, so a Metaverse Object projected on this page has its id.
    /// </summary>
    private async Task FlushMarksAsync()
    {
        if (_pendingDerivedInputMarks.Count > 0)
        {
            var marks = _pendingDerivedInputMarks
                .Where(pending => pending.Mvo.Id != Guid.Empty)
                .Select(pending => new DerivedInputChangeMark(pending.Mvo.Id, pending.ConnectedSystemId))
                .Distinct()
                .ToList();

            var unresolved = _pendingDerivedInputMarks.Count(pending => pending.Mvo.Id == Guid.Empty);
            if (unresolved > 0)
            {
                // Cannot happen once the page's Metaverse Objects are persisted; report rather than drop silently.
                Log.Warning("FlushDerivedInputMarksAsync: {Count} derived-input mark(s) name a Metaverse Object with no id after persistence; they cannot be applied.",
                    unresolved);
            }

            if (marks.Count > 0)
            {
                var marked = await _syncRepo.MarkConnectedSystemObjectsDerivedInputChangePendingAsync(marks);
                _derivedInputMarksSet += marked;
                Log.Debug("FlushDerivedInputMarksAsync: marked {Marked} Connected System Object(s) for derived Attribute Flow re-evaluation " +
                    "from {Requested} distinct (Metaverse Object, Connected System) mark(s).", marked, marks.Count);
            }

            _pendingDerivedInputMarks.Clear();
        }

        if (_pendingDerivedInputClears.Count > 0 || _pendingSynchronisationPendingClears.Count > 0)
        {
            // One guarded statement for both marks (#2092, #1750): clearing them separately would have the first
            // statement move the row version the second's guard compares against.
            var clears = _pendingSynchronisationPendingClears.Union(_pendingDerivedInputClears)
                .Select(id => new ConnectedSystemObjectMarkClear(id, _markedSeenRowVersions[id],
                    SynchronisationPending: _pendingSynchronisationPendingClears.Contains(id),
                    DerivedInputChangePending: _pendingDerivedInputClears.Contains(id)))
                .ToList();
            var result = await _syncRepo.ClearConnectedSystemObjectMarksAsync(clears);

            _derivedInputMarksCleared += result.DerivedInputChangePendingCleared;
            _derivedInputMarksKept += _pendingDerivedInputClears.Count - result.DerivedInputChangePendingCleared;
            _synchronisationPendingMarksCleared += result.SynchronisationPendingCleared;
            _synchronisationPendingMarksKept += _pendingSynchronisationPendingClears.Count - result.SynchronisationPendingCleared;
            Log.Debug("FlushMarksAsync: cleared the synchronisation-pending mark on {SyncCleared} of {SyncRequested} processed Connected System " +
                "Object(s) and the derived-input mark on {DerivedCleared} of {DerivedRequested} re-evaluated one(s); the rest were written since " +
                "their page load (an import's further change, or another run's re-mark) and stay marked for the next run.",
                result.SynchronisationPendingCleared, _pendingSynchronisationPendingClears.Count,
                result.DerivedInputChangePendingCleared, _pendingDerivedInputClears.Count);
            _pendingDerivedInputClears.Clear();
            _pendingSynchronisationPendingClears.Clear();
        }

        // Held-back objects (#2343): marked after the guarded clears, which never name them, so this write cannot move a
        // row version a clear compares against. Every held-back object is written, already-marked ones included, rather
        // than trusting a loaded flag: one small statement, only on a page that held something back, which the usual page
        // does not. An object still joined is what a hold-back leaves, so its Metaverse Object always has an id here.
        if (_pendingHeldBackMarks.Count > 0)
        {
            var heldBackMarks = _pendingHeldBackMarks.Values
                .Where(mvo => mvo.Id != Guid.Empty)
                .Select(mvo => new SynchronisationPendingMark(mvo.Id, _connectedSystem.Id))
                .Distinct()
                .ToList();
            if (heldBackMarks.Count < _pendingHeldBackMarks.Count)
            {
                // Cannot happen: a held-back object keeps its join to a persisted Metaverse Object. Report rather than drop silently.
                Log.Warning("FlushMarksAsync: {Count} held-back Connected System Object(s) name a Metaverse Object with no id; they cannot be marked for retry.",
                    _pendingHeldBackMarks.Count - heldBackMarks.Count);
            }

            var newlyMarked = await _syncRepo.MarkConnectedSystemObjectsSynchronisationPendingAsync(heldBackMarks);
            _heldBackObjectsMarked += heldBackMarks.Count;
            Log.Debug("FlushMarksAsync: kept {HeldBack} held-back Connected System Object(s) marked for the next synchronisation " +
                "({NewlyMarked} newly marked).", heldBackMarks.Count, newlyMarked);
            _pendingHeldBackMarks.Clear();
        }

        // Shared-match records (#3334): written after the guarded clears for the reason the held-back marks are, since the
        // write moves the rows' version.
        if (_pendingSharedMatchRecords.Count > 0)
        {
            await _syncRepo.UpdateConnectedSystemObjectSharedMatchesAsync(_pendingSharedMatchRecords);
            Log.Debug("FlushMarksAsync: recorded {Recorded} shared match(es) and cleared {Cleared} (#3334).",
                _pendingSharedMatchRecords.Count(record => record.Value.HasValue), _pendingSharedMatchRecords.Count(record => !record.Value.HasValue));
            _pendingSharedMatchRecords.Clear();
        }

        _markedSeenRowVersions.Clear();
        _derivedFlowErroredCsoIds.Clear();
    }

    /// <summary>
    /// Records the row version (<c>xmin</c>) of each marked Connected System Object on a freshly loaded page (either
    /// mark: derived-input, #1750; synchronisation-pending, #2092), so a mark can later be cleared only if nobody wrote
    /// the row after this run read it: another run's re-mark, or an import committing a change this run's processing
    /// never saw. Call straight after the page load, before anything on the page is written.
    /// <para>
    /// Why this version is early enough: the clear must be guarded by a row version read NO LATER than the Metaverse
    /// values the derived flows evaluate. Both page loaders (<c>GetConnectedSystemObjectsModifiedSinceAsync</c> for
    /// delta, <c>GetConnectedSystemObjectsAsync</c> for full) read the Connected System Object rows, xmin included,
    /// in their first statement (a single query, not split; for full synchronisation the scalar partition query), and
    /// only afterwards load the joined Metaverse Objects and their attribute values in a separate statement
    /// (<c>LoadMetaverseObjectsForCsosAsync</c>). Under READ COMMITTED each statement sees everything committed before
    /// it started, so the Metaverse values are at least as new as the xmin. Another system's run persists its
    /// Metaverse changes before it marks, so either this load saw the mark's xmin, in which case the later Metaverse
    /// read sees the change it signals, or the mark lands later and moves the xmin, and the clear leaves it in place.
    /// A Metaverse Object this run already held from an earlier read would be older than the xmin, but the tracker and
    /// the page identity map are cleared at every page boundary, and nothing before the first page loads Metaverse
    /// Objects tracked; a Connected System Object already tracked from before the load keeps its older xmin, which
    /// can only make the clear skip (fail-safe), never succeed wrongly.
    /// </para>
    /// </summary>
    protected void CaptureMarkedRowVersions(IEnumerable<ConnectedSystemObject> loadedPage)
    {
        _markedSeenRowVersions.Clear();
        foreach (var cso in loadedPage.Where(cso => cso.DerivedInputChangePending || cso.SynchronisationPending))
            _markedSeenRowVersions[cso.Id] = cso.xmin;
    }

    /// <summary>
    /// End-of-run summary for the Connected System Object marks: how many synchronisation-pending marks (#2092) this run
    /// cleared and kept; and, when the run has a derived flow graph, how many other systems' objects it marked for
    /// derived-input re-evaluation (#1750) and how many of this system's marked objects it re-evaluated and cleared.
    /// </summary>
    protected void LogMarkSummary()
    {
        // Synchronisation-pending marks (#2092): always reported, since every run that processes anything clears them.
        // A kept mark is not an error: the object was written after this run loaded it, and the next run processes it.
        Log.Information("Synchronisation-pending marks for {ConnectedSystemName}: {Cleared} cleared on processed Connected System Object(s); " +
            "{Kept} kept because the object was written after this run loaded it, so the next synchronisation processes it.",
            _connectedSystem.Name, _synchronisationPendingMarksCleared, _synchronisationPendingMarksKept);

        // Held back because a surviving contributor's scope could not be decided (#2336, #2343): each is also an error on
        // this run's Activity; reported here so the retry the next synchronisation makes is visible in the log.
        if (_heldBackObjectsMarked > 0)
            Log.Information("Synchronisation-pending marks for {ConnectedSystemName}: {HeldBack} Connected System Object(s) held back because " +
                "a surviving contributor's scope could not be decided are kept marked, so the next synchronisation retries them.",
                _connectedSystem.Name, _heldBackObjectsMarked);

        if (_attributePriorityContext?.DerivedFlowGraph == null)
            return;

        Log.Information("Derived Attribute Flow marks for {ConnectedSystemName}: {Marked} Connected System Object(s) in other systems marked for " +
            "re-evaluation; {Cleared} of this system's marked object(s) re-evaluated and cleared; {Kept} re-evaluated but kept marked because " +
            "the row was written after it was loaded.",
            _connectedSystem.Name, _derivedInputMarksSet, _derivedInputMarksCleared, _derivedInputMarksKept);
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package G): resolves <paramref name="mvo"/>'s pending
    /// generated values (recorded by the engine's inbound Attribute Flow pass) into real values, applies each
    /// one through <see cref="ISyncEngine.ApplyGeneratedValue"/>, and records an error execution item for a
    /// failure kind. Always clears <see cref="MetaverseObject.PendingGeneratedValues"/> in a <c>finally</c>, so
    /// a resolved (or explicitly failed) request never survives to the persistence integrity guard in
    /// <see cref="PersistPendingMetaverseObjectsAsync"/>.
    /// <para>
    /// Builds the Unique Value Generation service lazily, via <see cref="EnsureUniqueValueGenerationServiceBuilt"/>,
    /// rather than assuming <see cref="PrepareUniqueValueGenerationAsync"/> already built it (review fix for
    /// work package G): a pending generation reaching this method does not always come from this run's own
    /// rules. Withdrawal re-election (<see cref="ContributorReElectionService.ReElectSurvivingContributorsAsync"/>)
    /// can flow a surviving generated mapping from a DIFFERENT Connected System's rule into this run, and a run
    /// whose own rules have none built no service at all for it to use. Before this fix, that case logged an
    /// error and silently cleared the pending request, leaving the attribute blank.
    /// </para>
    /// </summary>
    /// <returns>
    /// One (outcome type, attribute name, value) tuple per <c>Generated</c> result, for the caller to record
    /// as a <c>GeneratedValueAssigned</c> child outcome once it has built the object's root sync outcome (which
    /// happens later in the calling method); empty when nothing was generated this pass.
    /// </returns>
    /// <param name="inScopeRules">The Synchronisation Rules in scope for <paramref name="cso"/>, whose derived flows the
    /// synchronisation runs, for checking each request's forms with it (Generated Value Forms, #2023). Null on the
    /// re-election paths, where the generated value comes from another system's rule and its forms are worked out from
    /// that system's own account.</param>
    private async Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>> ResolvePendingGeneratedValuesAsync(
        ConnectedSystemObject cso, MetaverseObject mvo, bool csoIsJoinedToObject = false, IReadOnlyList<SyncRule>? inScopeRules = null)
    {
        var forRpei = new List<(ActivityRunProfileExecutionItemSyncOutcomeType, string, string)>();

        EnsureUniqueValueGenerationServiceBuilt();
        var generationServer = _uniqueValueGenerationServer!;
        var resolveOptions = _uniqueValueResolveOptions!;

        var pendingValues = mvo.PendingGeneratedValues.ToList();
        try
        {
            var requests = new List<GenerationRequest>(pendingValues.Count);
            var formsProbe = false;
            foreach (var pending in pendingValues)
            {
                var generation = pending.Mapping.Generation!;
                var targetAttribute = pending.Mapping.TargetMetaverseAttribute!;

                var participatingTargets = GetOrComputeGenerationParticipatingTargets(pending.Mapping);

                var connectorSpaceAttributeIds = participatingTargets
                    .Select(t => t.ConnectedSystemObjectTypeAttributeId)
                    .Distinct()
                    .ToList();

                // Release 3: the targets this value flows to directly are probed, when this run probes at all. The own
                // accounts' values are only worth reading for an object about to generate, never a sticky one.
                var probeTargets = _uniquenessProbeSessionHost != null && !pending.BaseUnavailable
                    ? GetOrComputeGenerationProbeTargets(pending.Mapping)
                    : [];
                var probeExemptValues = probeTargets.Count > 0 && !(mvo.Id != Guid.Empty && resolveOptions.HasKnownMetaverseAssignment(mvo.Id, pending.AttributeId))
                    ? await GetImportProbeExemptValuesAsync(mvo, cso, csoIsJoinedToObject, probeTargets)
                    : [];

                var formSource = await BuildGeneratedValueFormSourceAsync(cso, mvo, pending, inScopeRules, probing: _uniquenessProbeSessionHost != null, csoIsJoinedToObject);
                formsProbe |= formSource != null && GetOrComputeGenerationForms(pending.Mapping).Any(f => f.ProbeTargets.Count > 0);

                requests.Add(new GenerationRequest
                {
                    Mode = GeneratedValueMode.Import,
                    MetaverseObjectId = mvo.Id == Guid.Empty ? null : mvo.Id,
                    MetaverseAttributeId = pending.AttributeId,
                    Generation = generation,
                    TargetType = targetAttribute.Type,
                    AttributeName = targetAttribute.Name,
                    BaseValue = pending.BaseValue,
                    ConnectorSpaceAttributeIds = connectorSpaceAttributeIds,
                    // The object being synchronised is the person's own account when it is joined to (or has just
                    // projected) this Metaverse Object, even though that join is not saved until the page flush;
                    // on the re-election paths it is the object LEAVING, so it is never the person's own account.
                    OwnConnectedSystemObjectIds = csoIsJoinedToObject ? [cso.Id] : [],
                    DisconnectingConnectedSystemObjectId = csoIsJoinedToObject ? null : cso.Id,
                    StickyOnly = pending.BaseUnavailable,
                    ProbeTargets = probeTargets,
                    ProbeExemptValues = probeExemptValues,
                    FormSource = formSource,
                    CallerState = mvo
                });
            }

            EnsureUniquenessProbeSession(requests, formsProbe);
            IReadOnlyList<GenerationOutcome> outcomes;
            // Generation time, including the values built from each candidate (Generated Value Forms, #2023): the PRD
            // asks for it in the run's performance diagnostics.
            using (Diagnostics.Sync.StartSpan("ResolveGeneratedValues")
                       .SetTag("requests", requests.Count)
                       .SetTag("withForms", requests.Count(r => r.FormSource != null)))
                outcomes = await generationServer.ResolveAsync(requests, resolveOptions);

            for (var i = 0; i < outcomes.Count; i++)
            {
                var outcome = outcomes[i];
                var pending = pendingValues[i];
                var attributeName = pending.Mapping.TargetMetaverseAttribute!.Name;

                // Generated Value Forms (#2023): candidates passed over because a value built from them was already
                // held, whatever came of the request, a bounded number of them per object.
                forRpei.AddRange(GeneratedValueFormReporting.DescribeSkippedCandidates(outcome.SkippedCandidates)
                    .Select(skipped => (ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueCandidatesSkipped, attributeName, skipped)));

                switch (outcome.Kind)
                {
                    case GenerationOutcomeKind.Generated:
                        _syncEngine.ApplyGeneratedValue(mvo, pending, outcome.Value, outcome.NumericValue);
                        _pendingGeneratedValueAssignmentsToCommit.Add(outcome);
                        forRpei.Add((ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAssigned, pending.Mapping.TargetMetaverseAttribute!.Name, outcome.Value!));
                        break;

                    case GenerationOutcomeKind.Sticky:
                        // Re-apply the sticky value unconditionally (generate once): it is a no-op when the object
                        // already holds it (the overwhelmingly common case); otherwise the generated mapping, as
                        // the winning contributor, overwrites whatever another rule left on the object, or a value
                        // cleared this pass, exactly as an ordinary Attribute Flow winning priority would.
                        _syncEngine.ApplyGeneratedValue(mvo, pending, outcome.Value, outcome.NumericValue);
                        break;

                    case GenerationOutcomeKind.Waiting:
                        // Nothing to apply: any existing value stays. A value held back because a value built from it
                        // cannot be worked out yet is reported, on the object's item and on the run, since the object
                        // may have nothing else to record (Generated Value Forms, #2023).
                        if (outcome.FormWaits.Count > 0)
                        {
                            var waitingFor = GeneratedValueFormReporting.DescribeWaits(outcome.FormWaits);
                            forRpei.Add((ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueWaiting, attributeName, waitingFor));
                            RecordGeneratedValueWaiting(attributeName, waitingFor);
                        }
                        break;

                    case GenerationOutcomeKind.Exhausted:
                    case GenerationOutcomeKind.NoBaseValue:
                        AddGeneratedValueErrorRpei(cso, ActivityRunProfileExecutionItemErrorType.GeneratedValueExhausted, outcome.FailureMessage, outcome.FailureDetail);
                        break;

                    case GenerationOutcomeKind.WidthExceeded:
                        AddGeneratedValueErrorRpei(cso, ActivityRunProfileExecutionItemErrorType.GeneratedValueWidthExceeded, outcome.FailureMessage, outcome.FailureDetail);
                        break;

                }
            }
        }
        finally
        {
            // Always clear: a leftover here is exactly what PersistPendingMetaverseObjectsAsync's integrity
            // guard exists to catch, so this method must never leave one behind, on any exit path.
            mvo.PendingGeneratedValues.Clear();
        }

        return forRpei;
    }

    /// <summary>
    /// Builds and queues a generated-value error execution item exactly as the adjacent
    /// <c>attributeFlowErrors</c> loop in <see cref="ProcessMetaverseObjectChangesAsync"/> does: a separate
    /// error RPEI, not a failure on the object's change RPEI, so the object's other attributes still
    /// synchronise and both the change and the error are individually visible.
    /// </summary>
    private void AddGeneratedValueErrorRpei(ConnectedSystemObject cso, ActivityRunProfileExecutionItemErrorType errorType, string? message, JimMessage? detail = null)
    {
        var errorRpei = _activity.PrepareRunProfileExecutionItem();
        errorRpei.ConnectedSystemObject = cso;
        errorRpei.ConnectedSystemObjectId = cso.Id;
        errorRpei.ErrorType = errorType;
        errorRpei.ErrorMessage = message;
        errorRpei.ErrorMessageDetailJson = DetailThatSays(detail, message);
        _activity.RunProfileExecutionItems.Add(errorRpei);
    }

    /// <summary>
    /// Serialises <paramref name="detail"/> for an error stored beside <paramref name="english"/>, only where it says exactly that.
    /// </summary>
    private static string? DetailThatSays(JimMessage? detail, string? english) =>
        detail != null && detail.ToEnglish() == english ? MessageJson.Serialise(detail) : null;

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package G) page-flush lifecycle reconciliation (plan:
    /// Assignment lifecycle row 3): for every generated attribute <paramref name="mvo"/> has a live assignment
    /// for in the run cache, if the object's post-pass effective value for it no longer equals the assignment's
    /// value, or its contributing Synchronisation Rule is no longer the generating mapping's rule, the
    /// assignment no longer belongs to the object and its id is queued for deletion (flushed by
    /// <see cref="FlushGeneratedValueAssignmentDeletionsAsync"/> after the page persists).
    /// <para>
    /// Examines every known assignment on every call, not only ones whose attribute this pass touched (review
    /// fix for work package G): the page prefetch already holds them in memory, so this costs no query, and it
    /// is what closes the cross-system case, where a DIFFERENT Connected System's run supersedes the value.
    /// That other system's own run cannot reconcile the superseded assignment (its rule is outside this method's
    /// generation-mapping cache, so it is exempted below), but the GENERATING system's next synchronisation of
    /// the object sees the value is now contributed by another rule and deletes it, even though this pass never
    /// touched the attribute at all (the generating mapping lost the priority gate and wrote nothing).
    /// </para>
    /// A generation row not found in <see cref="_generationMappingsByGenerationId"/> (its mapping is disabled,
    /// its rule is disabled, or it is outside this run's active rule set) has no live generation context to
    /// compare against, so its assignment is left untouched ("mapping disabled ... keeps its assignment").
    /// An object awaiting deletion under a grace period likewise keeps every assignment: nothing it still
    /// holds is being superseded, it is only waiting to be recalled or removed as a whole.
    /// </summary>
    private void ReconcileGeneratedValueAssignmentLifecycle(MetaverseObject mvo, ConnectedSystemObject connectedSystemObject)
    {
        if (_uniqueValueResolveOptions == null || mvo.Id == Guid.Empty || mvo.IsPendingDeletion)
            return;

        var assignments = _uniqueValueResolveOptions.GetKnownMetaverseAssignments(mvo.Id);
        if (assignments.Count == 0)
            return;

        // Every known assignment whose generating mapping is still live in this run's active rule set is a
        // candidate for reconciliation (a generation absent here is exactly the "mapping disabled ... keeps its
        // assignment" case, handled by never becoming a candidate at all).
        var candidates = assignments
            .Select(a => (Assignment: a, Mapping: _generationMappingsByGenerationId?.GetValueOrDefault(a.SyncRuleMappingGenerationId)))
            .Where(x => x.Mapping != null);

        foreach (var (assignment, mapping) in candidates)
        {
            var currentValue = mvo.AttributeValues.SingleOrDefault(av => av.AttributeId == assignment.MetaverseAttributeId && !av.NullValue);
            var currentText = currentValue == null ? null : RenderComparableValue(currentValue);

            var stillMatches = currentValue != null
                && string.Equals(currentText, assignment.Value, StringComparison.Ordinal)
                && currentValue.ContributedBySyncRuleId == mapping!.SyncRuleId;

            if (!stillMatches)
            {
                _pendingGeneratedValueAssignmentDeletions.Add(assignment.Id);
                _pendingGeneratedValueAssignmentDeletionCsos[mvo.Id] = connectedSystemObject;
            }
        }
    }

    /// <summary>
    /// Renders a Metaverse Object attribute value's stored scalar as the text form a
    /// <see cref="GeneratedValueAssignment.Value"/> would carry for it (the only three target types a
    /// generated mapping supports: Text, Number, LongNumber), for the lifecycle reconciliation's value
    /// comparison. Null when the value is none of those (never reachable for a generated attribute in
    /// practice, since <see cref="ISyncEngine.ApplyGeneratedValue"/> only ever writes one of the three).
    /// </summary>
    private static string? RenderComparableValue(MetaverseObjectAttributeValue value)
    {
        if (value.StringValue != null)
            return value.StringValue;
        if (value.IntValue.HasValue)
            return value.IntValue.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (value.LongValue.HasValue)
            return value.LongValue.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package G) page-flush commit: call immediately after
    /// <see cref="PersistPendingMetaverseObjectsAsync"/>, once the page's Metaverse Objects have real ids, AND
    /// after <see cref="FlushGeneratedValueAssignmentDeletionsAsync"/> (defensive ordering: an assignment being
    /// deleted this page and a fresh one inserted for the same (object, attribute) would share a key; the real
    /// database's partial unique index over that pair rejects the INSERT if the deleted row has not been removed
    /// first, and the in-memory test double does not reproduce that constraint, so a wrong call order would pass
    /// every unit test and fail only against Postgres). Persists this page's <c>Generated</c> assignments and
    /// clears the page-scoped list.
    /// <para>
    /// A loser (the cross-assignment unique index caught a losing-run collision, plan decision 13: another
    /// object was issued the identical value at the same moment) is self-healing, not a fault this page must
    /// stop for: the value stays on the object without an assignment, so the next synchronisation's gates see
    /// the other object's copy already held (the Metaverse/connector-space/other-assignment gates), reject it,
    /// and move this object on to the next candidate. Logged at Error and recorded as a
    /// <c>GeneratedValueCollisionUnresolved</c> error execution item so an administrator sees it happened, even
    /// though nothing further is required of them.
    /// </para>
    /// </summary>
    protected async Task CommitGeneratedValueAssignmentsAsync()
    {
        if (_uniqueValueGenerationServer == null || _uniqueValueResolveOptions == null || _pendingGeneratedValueAssignmentsToCommit.Count == 0)
            return;

        var losers = await _uniqueValueGenerationServer.CommitAssignmentsAsync(
            _pendingGeneratedValueAssignmentsToCommit,
            r => ((MetaverseObject)r.CallerState!).Id,
            _uniqueValueResolveOptions);

        foreach (var loser in losers)
        {
            var mvoId = ((MetaverseObject)loser.Request.CallerState!).Id;
            var lostRace = ActivityMessage.GeneratedValueLostRace(loser.Request.AttributeName, loser.Value);
            var message = lostRace.ToEnglish();

            Log.Error("CommitGeneratedValueAssignmentsAsync: {Message} Metaverse Object {MvoId}.", message, mvoId);

            var errorRpei = _activity.PrepareRunProfileExecutionItem();
            if (_mvoIdToRpei.TryGetValue(mvoId, out var sourceRpei) && sourceRpei.ConnectedSystemObject != null)
            {
                errorRpei.ConnectedSystemObject = sourceRpei.ConnectedSystemObject;
                errorRpei.ConnectedSystemObjectId = sourceRpei.ConnectedSystemObject.Id;
            }

            errorRpei.ErrorType = ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved;
            errorRpei.ErrorMessage = message;
            errorRpei.ErrorMessageDetailJson = DetailThatSays(lostRace, message);
            _activity.RunProfileExecutionItems.Add(errorRpei);
        }

        // Keep the message's promise (#2309): nothing about the loser's own data changed, so without a mark no Delta
        // Synchronisation would process it again, and two objects would keep the same value until a Full Synchronisation. This page's join-state write and guarded clears have already run (inside
        // PersistPendingMetaverseObjectsAsync), so the mark survives to the next run.
        var loserMarks = losers
            .Select(loser => new SynchronisationPendingMark(((MetaverseObject)loser.Request.CallerState!).Id, _connectedSystem.Id))
            .Distinct()
            .ToList();
        if (loserMarks.Count > 0)
        {
            var marked = await _syncRepo.MarkConnectedSystemObjectsSynchronisationPendingAsync(loserMarks);
            Log.Information("CommitGeneratedValueAssignmentsAsync: marked {Marked} of {Losers} commit loser(s) for synchronisation again, " +
                "so each moves to its next candidate.", marked, loserMarks.Count);
        }

        _pendingGeneratedValueAssignmentsToCommit.Clear();
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package G) page-flush deletion: deletes every assignment id
    /// <see cref="ReconcileGeneratedValueAssignmentLifecycle"/> queued this page, retiring each value whose flow never
    /// reuses into the retired values register in the same statement (#242, Phase 6), and drops them
    /// from the run cache in the same call, then clears the page-scoped list. Call after
    /// <see cref="PersistPendingMetaverseObjectsAsync"/> but BEFORE <see cref="CommitGeneratedValueAssignmentsAsync"/>:
    /// an assignment being deleted here could share its (object, attribute) key with a fresh one that call is
    /// about to insert, and the database's partial unique index over that pair only allows one live row at a time.
    /// </summary>
    protected async Task FlushGeneratedValueAssignmentDeletionsAsync()
    {
        if (_uniqueValueGenerationServer == null || _uniqueValueResolveOptions == null || _pendingGeneratedValueAssignmentDeletions.Count == 0)
            return;

        // Retired values register (#242, Phase 6): a value that stopped being generated while its object lives on is
        // retired in the same statement that deletes its assignment, when its flow never reuses values. The run's
        // Activity is recorded on the register entry, which is what lets the object's history name the cause.
        var retirements = await _uniqueValueGenerationServer.RetireAndDeleteAssignmentsAsync(
            _pendingGeneratedValueAssignmentDeletions, RetiredGeneratedValueReason.Superseded, _activity.Id, _uniqueValueResolveOptions);

        if (retirements.Count > 0)
        {
            RecordSupersededRetirementOutcomes(retirements);
            Log.Information("FlushGeneratedValueAssignmentDeletionsAsync: Retired {RetiredCount} generated value(s) of {DeletedCount} assignment(s) no longer generated",
                retirements.Count, _pendingGeneratedValueAssignmentDeletions.Count);
        }

        _pendingGeneratedValueAssignmentDeletions.Clear();
        _pendingGeneratedValueAssignmentDeletionCsos.Clear();
    }

    /// <summary>
    /// Records a <c>GeneratedValueRetired</c> outcome for each value the supersession path retired (#242, Phase 6),
    /// under the object's own execution item for this pass when it has one; otherwise on an execution item of its
    /// own for the Connected System Object it was reconciled through, so the Activity shows a retirement even on an
    /// object nothing else changed for (the cross-system case, where another system's run supplied the new value).
    /// Not recorded when outcome tracking is off, matching every other outcome.
    /// </summary>
    private void RecordSupersededRetirementOutcomes(IReadOnlyList<GeneratedValueRetirement> retirements)
    {
        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        foreach (var retirement in retirements.Where(r => r.FromObjectId.HasValue))
        {
            var mvoId = retirement.FromObjectId!.Value;
            var detailMessage = $"{retirement.AttributeName}: {retirement.Value}";

            if (_mvoIdToRpei.TryGetValue(mvoId, out var rpei)
                && rpei.SyncOutcomes.FirstOrDefault(o => o.ParentSyncOutcome == null) is { } root)
            {
                SyncOutcomeBuilder.AddChildOutcome(rpei, root, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRetired,
                    targetEntityId: mvoId, targetEntityDescription: root.TargetEntityDescription, detailMessage: detailMessage);
                continue;
            }

            if (!_pendingGeneratedValueAssignmentDeletionCsos.TryGetValue(mvoId, out var cso))
                continue;

            var retirementRpei = _activity.PrepareRunProfileExecutionItem();
            retirementRpei.ConnectedSystemObject = cso;
            retirementRpei.ConnectedSystemObjectId = cso.Id;
            _activity.RunProfileExecutionItems.Add(retirementRpei);
            SyncOutcomeBuilder.AddRootOutcome(retirementRpei, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRetired,
                targetEntityId: mvoId, targetEntityDescription: ObjectNaming.FirstPresent(cso.MetaverseObject?.Name), detailMessage: detailMessage);
            _mvoIdToRpei[mvoId] = retirementRpei;
        }
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package H): resolves every marked, unresolved change
    /// <paramref name="result"/>'s Pending Exports carry (staged by a generated export mapping's evaluation in
    /// <see cref="ISyncEngine.ComputeAttributeValueChanges"/>) into a real value, mutating <paramref name="result"/>
    /// in place. Builds the Unique Value Generation service lazily, via
    /// <see cref="EnsureUniqueValueGenerationServiceBuilt"/>, exactly as the import side's
    /// <see cref="ResolvePendingGeneratedValuesAsync"/> does, so a run whose own rules carry no generated export
    /// mapping never builds the service or queries an assignment for one.
    /// <para>
    /// Scans <see cref="ExportEvaluationResult.MergedExistingPendingExports"/> as well as
    /// <see cref="ExportEvaluationResult.PendingExports"/> (bug found by Scenario 023 at runtime, not part of
    /// #242's original scope): when this evaluation merged its changes into a Pending Export already staged
    /// earlier in the page (typically drift detection's own corrective export for the same Connected System
    /// Object), the merged-into row is reported there, not in <c>PendingExports</c> - it already belongs to
    /// <see cref="_pendingExportsToCreate"/> and must never be queued a second time. Before this fix, a
    /// generated export mapping's change that landed there via a merge was invisible to this method, so its
    /// marker survived into <see cref="FlushPendingExportOperationsAsync"/>'s integrity guard and threw.
    /// </para>
    /// </summary>
    private async Task ResolveExportGeneratedValuesAsync(MetaverseObject mvo, ExportEvaluationResult result)
    {
        var marked = result.PendingExports
            .Concat(result.MergedExistingPendingExports)
            .SelectMany(pe => pe.AttributeValueChanges, (pe, change) => (PendingExport: pe, Change: change))
            .Where(x => x.Change.PendingGeneration != null)
            .ToList();

        if (marked.Count == 0)
            return;

        EnsureUniqueValueGenerationServiceBuilt();
        var generationServer = _uniqueValueGenerationServer!;
        var resolveOptions = _uniqueValueResolveOptions!;

        var requests = new List<GenerationRequest>(marked.Count);
        foreach (var (pendingExport, change) in marked)
        {
            // Release 3: the generated attribute is itself the target, probed when this run probes and the attribute is
            // one a system-wide search can answer for. The object's current value is its own, never a collision.
            var probeTargets = _uniquenessProbeSessionHost != null
                && !change.PendingGeneration!.BaseUnavailable
                && GeneratedValueParticipation.IsDirectProbeTarget(change.Attribute)
                    ? new List<UniquenessProbeTarget> { new(pendingExport.ConnectedSystemId, change.AttributeId) }
                    : [];
            var probeExemptValues = probeTargets.Count > 0 && pendingExport.ConnectedSystemObjectId.HasValue && _exportEvaluationCache != null
                ? _exportEvaluationCache.CsoAttributeValues[(pendingExport.ConnectedSystemObjectId.Value, change.AttributeId)]
                    .Where(av => !string.IsNullOrEmpty(av.StringValue))
                    .Select(av => av.StringValue!)
                    .ToList()
                : [];

            // A joined Connected System Object's existing value is never taken over (product-owner decision):
            // with no assignment, JIM generates and exports, exactly like any export Attribute Flow overwriting
            // a target value.
            requests.Add(new GenerationRequest
            {
                Mode = GeneratedValueMode.Export,
                ConnectedSystemObjectId = pendingExport.ConnectedSystemObjectId,
                ConnectedSystemObjectTypeAttributeId = change.AttributeId,
                Generation = change.PendingGeneration!.Mapping.Generation!,
                TargetType = change.Attribute.Type,
                AttributeName = change.Attribute.Name,
                BaseValue = change.PendingGeneration.BaseValue,
                StickyOnly = change.PendingGeneration.BaseUnavailable,
                ProbeTargets = probeTargets,
                ProbeExemptValues = probeExemptValues,
                // The Pending Export itself: its Connected System Object id is already known at resolve time
                // (unlike a Metaverse Object's, since a Connected System Object's id is a client-generated GUID
                // assigned the moment it is created, whether or not it has been persisted yet), so the commit
                // step's object id resolver and loser handling both read it straight from here.
                CallerState = pendingExport
            });
        }

        EnsureUniquenessProbeSession(requests);
        IReadOnlyList<GenerationOutcome> outcomes;
        using (Diagnostics.Sync.StartSpan("ResolveGeneratedValues").SetTag("requests", requests.Count))
            outcomes = await generationServer.ResolveAsync(requests, resolveOptions);

        for (var i = 0; i < outcomes.Count; i++)
        {
            var outcome = outcomes[i];
            var (pendingExport, change) = marked[i];

            switch (outcome.Kind)
            {
                case GenerationOutcomeKind.Generated:
                    GeneratedExportValueWriter.Apply(change, outcome.Value, outcome.NumericValue);
                    _pendingExportGeneratedValueAssignmentsToCommit.Add(outcome);
                    RecordExportGeneratedValueOutcome(mvo.Id, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAssigned, change.Attribute.Name, outcome.Value!);
                    break;

                case GenerationOutcomeKind.Sticky:
                {
                    // The value is JIM-owned; the only question is whether the Connected System Object already
                    // holds it. The candidate is the existing assignment's value, which can legitimately differ
                    // from what the target currently holds if something changed the target directly since the
                    // assignment was made - in which case the export must reassert it (FR 10), not treat it as
                    // a no-op. With no assignment, JIM generates and exports instead, exactly like any export
                    // Attribute Flow overwriting a target value, so this case never runs for a request with no
                    // prior assignment.
                    string? currentText = null;
                    if (pendingExport.ConnectedSystemObjectId.HasValue && _exportEvaluationCache != null)
                    {
                        var existingValue = _exportEvaluationCache.CsoAttributeValues[(pendingExport.ConnectedSystemObjectId.Value, change.AttributeId)]
                            .FirstOrDefault();
                        if (existingValue != null)
                            currentText = RenderComparableExportValue(change.Attribute.Type, existingValue);
                    }

                    if (currentText != null && string.Equals(currentText, outcome.Value, StringComparison.Ordinal))
                        pendingExport.AttributeValueChanges.Remove(change);
                    else
                        GeneratedExportValueWriter.Apply(change, outcome.Value, outcome.NumericValue);
                    break;
                }

                case GenerationOutcomeKind.Waiting:
                    pendingExport.AttributeValueChanges.Remove(change);
                    break;

                case GenerationOutcomeKind.Exhausted:
                case GenerationOutcomeKind.NoBaseValue:
                    pendingExport.AttributeValueChanges.Remove(change);
                    AddExportGeneratedValueErrorRpei(pendingExport, ActivityRunProfileExecutionItemErrorType.GeneratedValueExhausted, outcome.FailureMessage, outcome.FailureDetail);
                    break;

                case GenerationOutcomeKind.WidthExceeded:
                    pendingExport.AttributeValueChanges.Remove(change);
                    AddExportGeneratedValueErrorRpei(pendingExport, ActivityRunProfileExecutionItemErrorType.GeneratedValueWidthExceeded, outcome.FailureMessage, outcome.FailureDetail);
                    break;

            }
        }

        // A Pending Export left with no attribute changes after resolution must not be persisted, except a
        // Create: provisioning always goes ahead, and the generated attribute is simply absent from it, which
        // is the correct outcome for a failure (mirrors the empty-Update discard CreateOrUpdatePendingExportAsync
        // already applies before batching; this is the flush-time equivalent for changes emptied by resolution).
        result.PendingExports.RemoveAll(pe => pe.AttributeValueChanges.Count == 0 && pe.ChangeType != PendingExportChangeType.Create && !pe.ReEnablesAccount);

        // The merged-into case's equivalent (only reachable when a merge's entire content was the generated
        // change and it failed to resolve, leaving the already-staged Pending Export with nothing at all): it
        // was never added to result.PendingExports (it already belongs to _pendingExportsToCreate), so it must
        // be removed from there directly instead.
        foreach (var mergedPendingExport in result.MergedExistingPendingExports
            .Where(pe => pe.AttributeValueChanges.Count == 0 && pe.ChangeType != PendingExportChangeType.Create && !pe.ReEnablesAccount))
        {
            _pendingExportsToCreate.Remove(mergedPendingExport);
        }
    }

    /// <summary>
    /// Renders a Connected System Object attribute value as the text an export-mode generation candidate
    /// compares against (the Sticky reassertion check): a Number or
    /// LongNumber target holds its value in <see cref="ConnectedSystemObjectAttributeValue.IntValue"/> /
    /// <see cref="ConnectedSystemObjectAttributeValue.LongValue"/>, never <see cref="ConnectedSystemObjectAttributeValue.StringValue"/>.
    /// Rendered with <see cref="System.Globalization.CultureInfo.InvariantCulture"/>, matching
    /// <see cref="GenerationOutcome.Value"/>'s own rendering.
    /// </summary>
    private static string? RenderComparableExportValue(AttributeDataType targetType, ConnectedSystemObjectAttributeValue value)
    {
        return targetType switch
        {
            AttributeDataType.Number => value.IntValue?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            AttributeDataType.LongNumber => value.LongValue?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => value.StringValue
        };
    }

    /// <summary>
    /// Records a <c>GeneratedValueAssigned</c> sync outcome under the Metaverse
    /// Object's own execution item, where one exists and outcome tracking is enabled - mirroring how a
    /// <c>Provisioned</c>/<c>PendingExportCreated</c> outcome is attached in <see cref="EvaluateOutboundExportsAsync"/>.
    /// Not gated to Detailed mode: a generated value is as much an audit signal as its import-mode counterpart.
    /// </summary>
    private void RecordExportGeneratedValueOutcome(Guid mvoId, ActivityRunProfileExecutionItemSyncOutcomeType outcomeType, string attributeName, string value)
    {
        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        if (!_mvoIdToRpei.TryGetValue(mvoId, out var rpei))
            return;

        var rootOutcome = rpei.SyncOutcomes.FirstOrDefault(o => !o.IsChildOutcome);
        var detailMessage = $"{attributeName}: {value}";

        if (rootOutcome != null)
            SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome, outcomeType, detailMessage: detailMessage);
        else
            SyncOutcomeBuilder.AddRootOutcome(rpei, outcomeType, detailMessage: detailMessage);
    }

    /// <summary>
    /// Builds and queues an export-mode generated-value error execution item exactly as the import side's
    /// <see cref="AddGeneratedValueErrorRpei"/> does: a separate error RPEI, not a failure on the object's
    /// change RPEI, so the object's other attributes still export and both the change and the error are
    /// individually visible. Attaches the Pending Export's own Connected System Object id, already known at
    /// resolve time (unlike the import side, which resolves it from the source Connected System Object).
    /// </summary>
    private void AddExportGeneratedValueErrorRpei(PendingExport pendingExport, ActivityRunProfileExecutionItemErrorType errorType, string? message, JimMessage? detail = null)
    {
        var errorRpei = _activity.PrepareRunProfileExecutionItem();
        if (pendingExport.ConnectedSystemObjectId.HasValue)
            errorRpei.ConnectedSystemObjectId = pendingExport.ConnectedSystemObjectId;
        errorRpei.ErrorType = errorType;
        errorRpei.ErrorMessage = message;
        errorRpei.ErrorMessageDetailJson = DetailThatSays(detail, message);
        _activity.RunProfileExecutionItems.Add(errorRpei);
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package H) export-mode page-flush commit: call from
    /// <see cref="FlushPendingExportOperationsAsync"/>, immediately after it persists this page's provisioning
    /// Connected System Objects. Persists this page's export-mode <c>Generated</c> assignments
    /// and clears the page-scoped list; a loser is handled exactly as the import side's
    /// <see cref="CommitGeneratedValueAssignmentsAsync"/> handles one (plan decision 13: self-healing, not a
    /// fault this page must stop for).
    /// </summary>
    protected async Task CommitExportGeneratedValueAssignmentsAsync()
    {
        if (_uniqueValueGenerationServer == null || _uniqueValueResolveOptions == null || _pendingExportGeneratedValueAssignmentsToCommit.Count == 0)
            return;

        var losers = await _uniqueValueGenerationServer.CommitAssignmentsAsync(
            _pendingExportGeneratedValueAssignmentsToCommit,
            r => ((PendingExport)r.CallerState!).ConnectedSystemObjectId!.Value,
            _uniqueValueResolveOptions);

        foreach (var loser in losers)
        {
            var pendingExport = (PendingExport)loser.Request.CallerState!;
            var lostRace = ActivityMessage.GeneratedValueLostRace(loser.Request.AttributeName, loser.Value);
            var message = lostRace.ToEnglish();

            Log.Error("CommitExportGeneratedValueAssignmentsAsync: {Message} Connected System Object {CsoId}.", message, pendingExport.ConnectedSystemObjectId);
            AddExportGeneratedValueErrorRpei(pendingExport, ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved, message, lostRace);
        }

        _pendingExportGeneratedValueAssignmentsToCommit.Clear();
    }

    /// <summary>
    /// Evaluates export rules for an MVO that has changed during inbound sync.
    /// Creates PendingExports for any Connected Systems that need to be updated.
    /// Also evaluates if MVO has fallen out of scope for any export rules (deprovisioning).
    /// Implements Q1 decision: evaluate exports immediately when MVO changes.
    /// Uses pre-cached export rules and CSO lookups for O(1) access instead of O(N×M) database queries.
    /// Includes no-net-change detection to skip creating Pending Exports when CSO already has current values.
    /// Pending Exports are deferred for batch saving to reduce database round trips.
    /// </summary>
    /// <param name="mvo">The Metaverse Object that changed (must have a valid Id assigned).</param>
    /// <param name="changedAttributes">The list of attribute values that changed.</param>
    /// <param name="removedAttributes">Optional set of attribute values that were removed (for multi-valued attr handling).</param>
    protected async Task EvaluateOutboundExportsAsync(
        MetaverseObject mvo,
        List<MetaverseObjectAttributeValue> changedAttributes,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes = null)
    {
        if (_exportEvaluationCache == null)
        {
            Log.Warning("EvaluateOutboundExportsAsync: Export evaluation cache not initialised, skipping export evaluation for MVO {MvoId}", mvo.Id);
            return;
        }

        // Where a scope exit's Delete nests in Detailed mode, read before this evaluation adds any outcome of its own:
        // a Provisioned root added below for one system must not become the parent of a Delete staged for another.
        var exportOutcomeParent = _mvoIdToRpei.TryGetValue(mvo.Id, out var objectItem) ? FindExportOutcomeParent(objectItem) : null;

        // Evaluate export rules for MVOs that are IN scope, using cached data for O(1) lookups
        // Uses no-net-change detection (against target CSO attributes in cache) to skip Pending Exports when CSO already has current values
        // Pending Exports and provisioning CSOs are deferred (deferSave=true) and collected for batch saving
        using (Diagnostics.Sync.StartSpan("EvaluateExportRules"))
        {
            ExportEvaluationResult result;
            try
            {
                result = await _syncServer.EvaluateExportRulesWithNoNetChangeDetectionAsync(
                    mvo,
                    changedAttributes,
                    _exportEvaluationCache,
                    deferSave: true,
                    removedAttributes: removedAttributes,
                    existingPendingExports: _pendingExportsToCreate);
            }
            catch (SyncExpressionEvaluationException expressionEx)
            {
                // An outbound export expression threw while evaluating. Error the Metaverse Object loudly
                // (never silently swallowed) but let the activity continue. The export evaluation aborted
                // before any pending exports were collected, so no partial export state is persisted.
                var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
                runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ExpressionEvaluationError;
                ActivityMessage.SetError(runProfileExecutionItem, ActivityMessage.ExpressionEvaluationFailed(expressionEx, mvo.Id));
                runProfileExecutionItem.ErrorStackTrace = expressionEx.StackTrace;
                _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

                Log.Error(expressionEx, "EvaluateOutboundExportsAsync: Expression evaluation error evaluating exports for MVO {MvoId}. Target attribute '{Attribute}', expression '{Expression}'.",
                    mvo.Id, LogSanitiser.Sanitise(expressionEx.TargetAttributeName), LogSanitiser.Sanitise(expressionEx.Expression));
                return;
            }
            catch (ScopingCriterionFailedException scopingEx)
            {
                // An export rule's scoping criterion could not be evaluated for this object (a pattern ran past its
                // time limit), so whether it is in scope is unknown: nothing is provisioned, updated or deprovisioned
                // for it, and its accounts stay as they are. Before this catch the exception escaped the page's export
                // evaluation and failed the whole Activity; now it is one object's error and every other object exports.
                RecordExportScopingFailure(mvo, scopingEx);
                return;
            }
            catch (SyncExpressionMissingInputException missingInputEx)
            {
                // An export Expression read an attribute this Metaverse Object has no value for, and the mapping's
                // Missing Input Behaviour is Fail the object. Export evaluation aborted before any Pending Export
                // was collected, so nothing partial is staged for this object; every other object still exports.
                var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
                runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ExpressionMissingInput;
                ActivityMessage.SetError(runProfileExecutionItem, ActivityMessage.ExportMissingInput(missingInputEx, mvo.Id, _connectedSystem.Name));
                _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

                Log.Warning("EvaluateOutboundExportsAsync: Expression not evaluated for MVO {MvoId}; no value for {MissingInputs}. Target attribute '{Attribute}', expression '{Expression}'.",
                    mvo.Id, LogSanitiser.Sanitise(string.Join(", ", missingInputEx.MissingInputs)),
                    LogSanitiser.Sanitise(missingInputEx.TargetAttributeName), LogSanitiser.Sanitise(missingInputEx.Expression));
                return;
            }

            // Unique Value Generation (#242, Phase 2 work package H): resolve every marked change this
            // evaluation staged before anything downstream (the outcome tree, the causality snapshot, and
            // ultimately FlushPendingExportOperationsAsync's persistence) sees it. This is the single choke
            // point for the worker's own export evaluation: the page flush, the #892 scope-review drain
            // (ProcessScopeReviewPendingMetaverseObjectsAsync) and cross-page reference resolution
            // (ResolveCrossPageReferences) all reach Pending Exports through EvaluatePendingExportsAsync, which
            // calls this method once per changed Metaverse Object.
            using (Diagnostics.Sync.StartSpan("ResolveExportGeneratedValues"))
                await ResolveExportGeneratedValuesAsync(mvo, result);

            // Aggregate no-net-change counts for statistics
            _totalCsoAlreadyCurrentCount += result.CsoAlreadyCurrentCount;

            // Create error RPEIs for MVA->SVA export violations (#435): a multi-valued Metaverse source with more
            // than one value targeting a single-valued Connected System attribute. No Pending Export is generated
            // for that attribute; the object's other attributes still export.
            foreach (var attributeFlowError in result.AttributeFlowErrors)
            {
                var errorRpei = _activity.PrepareRunProfileExecutionItem();
                var (errorType, errorMessage) = DescribeAttributeFlowError(attributeFlowError, exporting: true, targetSystemName: _connectedSystem.Name);
                errorRpei.ErrorType = errorType;
                ActivityMessage.SetError(errorRpei, errorMessage);
                _activity.RunProfileExecutionItems.Add(errorRpei);
            }

            // Create error RPEIs where an outbound Synchronisation Rule could not export because the Metaverse
            // Object's one Connected System Object in this system is of a different Object Type (#1331). No
            // Pending Export was staged for that Rule; the object's other export Rules are unaffected. Reported
            // rather than thrown, because it is a configuration fault for the administrator to resolve and the
            // rest of the run still carries useful work.
            foreach (var conflict in result.ObjectTypeConflicts)
                _activity.RunProfileExecutionItems.Add(BuildObjectTypeConflictRpei(conflict));

            // Create error RPEIs where two or more export Synchronisation Rules cover the object in one Connected System
            // and Object Type (#2820). Nothing was staged for any of them on this object; reported per object rather than
            // failing the page, so every other object on it still synchronises.
            foreach (var overlap in result.RuleOverlaps.Where(overlap => _exportRuleOverlapsReported.Add((mvo.Id, overlap.ConnectedSystemId))))
                _activity.RunProfileExecutionItems.Add(BuildExportRuleOverlapRpei(mvo, overlap));

            // Create error RPEIs where export matching could not settle on an existing Connected System Object before
            // provisioning (#2052): several matched, or a rule could not be worked out. Nothing was joined, provisioned
            // or staged for that Rule, since either would risk handing the identity the wrong account or a duplicate;
            // the object's other export Rules are unaffected.
            //
            // One whose account a Metaverse Object of another type holds (#3391) is evaluated again by every synchronisation
            // until it is resolved, since nothing need change on it for that to happen: flagged for the export scope review
            // here, and again once this run's own review is done. That review meets it a second time, so it is reported once.
            var heldElsewhere = result.ProvisioningMatchErrors.Exists(IsHeldByAnotherType);
            if (heldElsewhere)
            {
                _provisioningHeldMvoIds.Add(mvo.Id);
                _pendingReProvisioningReviewMvoIds.Add(mvo.Id);
            }
            else
                _provisioningHeldMvoIds.Remove(mvo.Id);

            foreach (var matchError in result.ProvisioningMatchErrors.Where(error =>
                         !IsHeldByAnotherType(error) || _heldMatchesReported.Add((mvo.Id, error.SyncRuleId))))
                _activity.RunProfileExecutionItems.Add(BuildProvisioningMatchErrorRpei(mvo, matchError));

            // Collect provisioning CSOs for batch creation at end of page (must be created before Pending Exports)
            if (result.ProvisioningCsosToCreate.Count > 0)
            {
                _provisioningCsosToCreate.AddRange(result.ProvisioningCsosToCreate);
            }

            // Collect the coverage record's changes for the page flush (#2826)
            if (result.CoverageStarted.Count > 0)
            {
                var provisioningCsoIds = result.ProvisioningCsosToCreate.Select(cso => cso.Id).ToHashSet();
                foreach (var coverage in result.CoverageStarted)
                    (provisioningCsoIds.Contains(coverage.ConnectedSystemObjectId) ? _provisionedAccountCoverageStarted : _exportRuleCoverageStarted).Add(coverage);
            }
            _exportRuleCoverageEnded.AddRange(result.CoverageEnded);

            // Collect Pending Exports for batch saving at end of page
            if (result.PendingExports.Count > 0)
            {
                // Name this synchronisation as the reason each export exists, before the export run that
                // carries it out (a different Activity, minutes or days later) is left holding a queued change
                // it cannot explain (#1223). Deliberately outside the outcome-tracking guard below: why a
                // change happened is not a level of detail an administrator can turn off.
                StampQueueingItemOnPendingExports(mvo.Id, result.PendingExports);
                _pendingExportsToCreate.AddRange(result.PendingExports);
            }

            // Track joined CSOs evaluated in scope this page, whether or not attribute changes were
            // staged, so the page flush can cancel stale Delete Pending Exports (#1018).
            _inScopeEvaluatedCsoIds.UnionWith(result.InScopeJoinedCsoIds);

            if (result.ProvisioningCsosToCreate.Count > 0 || result.PendingExports.Count > 0 || result.MergedExistingPendingExports.Count > 0)
                _mvoIdsChangedByExportEvaluation.Add(mvo.Id);

            // Attach export evaluation outcomes to the originating RPEI (Detailed mode only).
            // Causal tree structure:
            //   Root (Projected/Joined/AttributeFlow)
            //     └── AttributeFlow (if present — MVO fully formed)
            //           ├── Provisioned → CS A (new CSO created)
            //           │     └── Pending Export → CS A
            //           ├── Provisioned → CS B (new CSO created)
            //           │     └── Pending Export → CS B
            //           └── Pending Export → CS C (update to existing CSO, no Provisioned parent)
            if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed
                && _mvoIdToRpei.TryGetValue(mvo.Id, out var originatingRpei))
            {
                // Nest under the AttributeFlow child, else the root, else create outcomes at root level
                // (see FindExportOutcomeParent).
                var exportParent = FindExportOutcomeParent(originatingRpei);

                // Track Provisioned outcomes by CS ID so we can nest Pending Exports under them
                var provisionedByCs = new Dictionary<int, ActivityRunProfileExecutionItemSyncOutcome>();

                // Build CS ID → name lookup from the export evaluation cache (the provisioning CSO
                // intentionally does not have the ConnectedSystem nav property loaded).
                var csNameLookup = _exportEvaluationCache.ExportRulesByMvoTypeId.Values
                    .SelectMany(rules => rules)
                    .Where(sr => sr.ConnectedSystem != null)
                    .GroupBy(sr => sr.ConnectedSystemId)
                    .ToDictionary(g => g.Key, g => g.First().ConnectedSystem.Name)
                    ?? new Dictionary<int, string>();

                // Type names from the export rules (the provisioning CSO doesn't have the Type nav property loaded)
                var typeNames = ExportTargetTypeNames.From(_exportEvaluationCache);

                foreach (var provisioningCso in result.ProvisioningCsosToCreate)
                {
                    // Store CS integer ID and CSO type name in DetailMessage for hyperlinking in the UI
                    // Format: "csId|csoTypeName" (e.g. "4|person")
                    var csoTypeName = typeNames.ForObjectType(provisioningCso.TypeId);
                    var detailMessage = provisioningCso.ConnectedSystemId > 0
                        ? SyncOutcomeBuilder.FormatCsoLinkDetailMessage(provisioningCso.ConnectedSystemId, csoTypeName)
                        : null;

                    csNameLookup.TryGetValue(provisioningCso.ConnectedSystemId, out var csName);

                    // Attribute the export Synchronisation Rule that provisioned this CSO (#1085);
                    // the export evaluation records it per provisioning CSO id.
                    result.ProvisioningSyncRulesByCsoId.TryGetValue(provisioningCso.Id, out var provisioningSyncRule);

                    ActivityRunProfileExecutionItemSyncOutcome provisionedOutcome;
                    if (exportParent != null)
                    {
                        provisionedOutcome = SyncOutcomeBuilder.AddChildOutcome(originatingRpei, exportParent,
                            ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned,
                            targetEntityId: provisioningCso.Id,
                            targetEntityDescription: csName,
                            detailMessage: detailMessage,
                            syncRuleId: provisioningSyncRule?.Id,
                            syncRuleName: provisioningSyncRule?.Name);
                    }
                    else
                    {
                        provisionedOutcome = SyncOutcomeBuilder.AddRootOutcome(originatingRpei,
                            ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned,
                            targetEntityId: provisioningCso.Id,
                            targetEntityDescription: csName,
                            detailMessage: detailMessage,
                            syncRuleId: provisioningSyncRule?.Id,
                            syncRuleName: provisioningSyncRule?.Name);
                    }

                    provisionedByCs[provisioningCso.ConnectedSystemId] = provisionedOutcome;
                }

                foreach (var pendingExport in result.PendingExports)
                {
                    // Use ConnectedSystemId directly (nav property may not be set for deferred provisioning CSOs)
                    var peCsId = pendingExport.ConnectedSystemId;
                    // The target CSO's own type, where known, so the causality panel can name it "type: name"
                    // exactly as a Provisioned outcome's target already does.
                    var peCsoTypeName = typeNames.ForPendingExport(pendingExport, metaverseObjectTypeId: mvo.Type?.Id);
                    var peDetailMessage = SyncOutcomeBuilder.FormatCsoLinkDetailMessage(peCsId, peCsoTypeName);

                    ActivityRunProfileExecutionItemSyncOutcome peOutcome;

                    // If this PE matches a Provisioned CSO, nest it under the Provisioned node
                    if (peCsId > 0 && provisionedByCs.TryGetValue(peCsId, out var provisionedParent))
                    {
                        peOutcome = SyncOutcomeBuilder.AddChildOutcome(originatingRpei, provisionedParent,
                            SyncOutcomeTypes.ForPendingExport(pendingExport),
                            targetEntityId: pendingExport.Id,
                            targetEntityDescription: provisionedParent.TargetEntityDescription,
                            detailCount: pendingExport.AttributeValueChanges.Count,
                            detailMessage: peDetailMessage,
                            stagedChangeType: pendingExport.ChangeType);
                    }
                    else if (exportParent != null)
                    {
                        // Update to existing CSO — attach under AttributeFlow or root
                        csNameLookup.TryGetValue(peCsId, out var peCsName);
                        peCsName ??= pendingExport.ConnectedSystemObject?.ConnectedSystem?.Name;
                        peOutcome = SyncOutcomeBuilder.AddChildOutcome(originatingRpei, exportParent,
                            SyncOutcomeTypes.ForPendingExport(pendingExport),
                            targetEntityId: pendingExport.Id,
                            targetEntityDescription: peCsName,
                            detailCount: pendingExport.AttributeValueChanges.Count,
                            detailMessage: peDetailMessage,
                            stagedChangeType: pendingExport.ChangeType);
                    }
                    else
                    {
                        csNameLookup.TryGetValue(peCsId, out var peCsName);
                        peCsName ??= pendingExport.ConnectedSystemObject?.ConnectedSystem?.Name;
                        peOutcome = SyncOutcomeBuilder.AddRootOutcome(originatingRpei,
                            SyncOutcomeTypes.ForPendingExport(pendingExport),
                            targetEntityId: pendingExport.Id,
                            targetEntityDescription: peCsName,
                            detailCount: pendingExport.AttributeValueChanges.Count,
                            detailMessage: peDetailMessage,
                            stagedChangeType: pendingExport.ChangeType);
                    }

                    // Snapshot PE attribute changes so the Causality Tree can render detail
                    // even after the PendingExport is deleted during export confirmation
                    await SnapshotPendingExportChangesAsync(peOutcome, pendingExport);
                    if (pendingExport.ReEnablesAccount)
                        SyncOutcomeBuilder.AddChildOutcome(originatingRpei, peOutcome, ActivityRunProfileExecutionItemSyncOutcomeType.AccountReEnableQueued,
                            targetEntityId: pendingExport.Id, targetEntityDescription: peOutcome.TargetEntityDescription, detailMessage: peDetailMessage);
                }
            }
            else if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Standard
                && _mvoIdToRpei.TryGetValue(mvo.Id, out var standardRpei))
            {
                // Standard mode: add root-level outcomes only (no children). Still attribute the
                // export Synchronisation Rule that provisioned each CSO (#1085).
                foreach (var provisioningSyncRule in result.ProvisioningCsosToCreate
                    .Select(cso => result.ProvisioningSyncRulesByCsoId.GetValueOrDefault(cso.Id)))
                {
                    SyncOutcomeBuilder.AddRootOutcome(standardRpei,
                        ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned,
                        syncRuleId: provisioningSyncRule?.Id,
                        syncRuleName: provisioningSyncRule?.Name);
                }

                // The Detailed-mode type names above are scoped to that branch, so Standard mode builds its own
                // from the same export evaluation cache.
                var standardTypeNames = ExportTargetTypeNames.From(_exportEvaluationCache);

                foreach (var pe in result.PendingExports)
                {
                    var peCsoTypeName = standardTypeNames.ForPendingExport(pe, metaverseObjectTypeId: mvo.Type?.Id);
                    var peOutcome = SyncOutcomeBuilder.AddRootOutcome(standardRpei,
                        SyncOutcomeTypes.ForPendingExport(pe),
                        targetEntityId: pe.Id,
                        targetEntityDescription: pe.ConnectedSystemObject?.ConnectedSystem?.Name,
                        detailCount: pe.AttributeValueChanges.Count,
                        detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(pe.ConnectedSystemId, peCsoTypeName),
                        stagedChangeType: pe.ChangeType);

                    await SnapshotPendingExportChangesAsync(peOutcome, pe);
                    if (pe.ReEnablesAccount)
                        SyncOutcomeBuilder.AddRootOutcome(standardRpei, ActivityRunProfileExecutionItemSyncOutcomeType.AccountReEnableQueued,
                            targetEntityId: pe.Id, targetEntityDescription: peOutcome.TargetEntityDescription, detailMessage: peOutcome.DetailMessage);
                }
            }

            // Changes appended onto the Create of an account whose Create may already have been sent (#3213) are staged exports
            // like any other, and are reported where the Update to an account that exists would be: before the withdrawals.
            if (result.AppendedChanges.Count > 0)
            {
                _mvoIdsChangedByExportEvaluation.Add(mvo.Id);
                await ReportPendingExportChangesAppendedAsync(mvo.Id, objectItem, exportOutcomeParent, result.AppendedChanges);
            }

            // Changes queued on the object's Pending Exports that the targets no longer need were withdrawn (#2001).
            // That changes what the next export does, so it is a change made by this evaluation, and is recorded.
            if (result.Withdrawals.Count > 0)
            {
                _mvoIdsChangedByExportEvaluation.Add(mvo.Id);
                await ReportPendingExportChangeWithdrawalsAsync(mvo.Id, objectItem, exportOutcomeParent, result.Withdrawals);
            }

            // A covering export rule took an account over when the object left the scope of the rule that managed it (#2822):
            // the join now names the covering rule, which is a change this evaluation made, and is recorded.
            if (result.HandOvers.Count > 0)
            {
                _mvoIdsChangedByExportEvaluation.Add(mvo.Id);
                ReportExportRuleHandOvers(mvo.Id, objectItem, exportOutcomeParent, result.HandOvers);
            }

            // The rule that was creating an account left the object's scope before the account existed, and another provisioning
            // rule still covers it (#3197): the queued Create was withdrawn and that rule provisions afresh, reported above as
            // Provisioned. The cancellation is a change this evaluation made, and is recorded beside it.
            if (result.CancelledProvisionings.Count > 0)
            {
                _mvoIdsChangedByExportEvaluation.Add(mvo.Id);
                ReportProvisioningCancellations(mvo, result.CancelledProvisionings);
            }

            // A rule set to Recall its values stopped covering an account that stays (#2826): what it wrote is cleared, and
            // the object's item says so, naming the rule, beside the Update that carries the clears.
            if (result.Recalls.Count > 0)
                ReportExportRuleRecalls(mvo.Id, objectItem, exportOutcomeParent, result.Recalls);
        }

        // Evaluate if MVO has fallen OUT of scope for any export rules (deprovisioning), using cached data.
        // A Connected System Object of a different Object Type than a Rule targets is skipped quietly inside
        // the evaluation (#1331, #1399): its own type's Rule owns its lifecycle, so there is nothing to report
        // here, and reporting it raised a warning per correctly provisioned object on every synchronisation
        // of a system whose Rules split their Object Types across disjoint scopes.
        using (Diagnostics.Sync.StartSpan("EvaluateOutOfScopeExports"))
        {
            var outOfScopeWorkingSet = new ExportEvaluationWorkingSet();
            List<PendingExport> deprovisionPendingExports;
            try
            {
                deprovisionPendingExports = await _syncServer.EvaluateOutOfScopeExportsAsync(
                    mvo,
                    _exportEvaluationCache!,
                    outOfScopeWorkingSet,
                    existingPendingExports: _pendingExportsToCreate);
            }
            catch (ScopingCriterionFailedException scopingEx)
            {
                // As above: a scope that cannot be decided never deprovisions. The in-scope evaluation reads the same
                // criteria and normally fails first, so this guards a rule only the out-of-scope pass evaluates.
                RecordExportScopingFailure(mvo, scopingEx);
                return;
            }

            CountNeverCoveredAccounts(outOfScopeWorkingSet);
            _exportRuleCoverageEnded.AddRange(outOfScopeWorkingSet.CoverageEnds.Where(end => end.SyncRuleId.HasValue)
                .Select(end => (end.ConnectedSystemObjectId, end.SyncRuleId!.Value)));

            // Track CSOs deprovisioned this page (newly staged or reused Delete Pending Exports; they
            // always reference a CSO) so the stale Delete Pending Export cancellation at the page flush
            // does not cancel a same-page scope-out (#1018).
            foreach (var deprovisionPendingExport in deprovisionPendingExports)
            {
                _deprovisionedCsoIdsThisPage.Add(deprovisionPendingExport.ConnectedSystemObjectId!.Value);
            }

            if (deprovisionPendingExports.Count > 0 || outOfScopeWorkingSet.Disconnections.Count > 0 ||
                outOfScopeWorkingSet.CancelledProvisionings.Count > 0)
            {
                _mvoIdsChangedByExportEvaluation.Add(mvo.Id);
            }

            if ((deprovisionPendingExports.Count > 0 || outOfScopeWorkingSet.Disconnections.Count > 0 || outOfScopeWorkingSet.JoinsKept.Count > 0) && objectItem != null)
                await ReportScopeExitDeprovisioningAsync(objectItem, exportOutcomeParent, deprovisionPendingExports, outOfScopeWorkingSet);

            // A kept join exports nothing, so what the departing rule had queued for the account was withdrawn (#3170).
            if (outOfScopeWorkingSet.Withdrawals.Count > 0)
            {
                _mvoIdsChangedByExportEvaluation.Add(mvo.Id);
                await ReportPendingExportChangeWithdrawalsAsync(mvo.Id, objectItem, exportOutcomeParent, outOfScopeWorkingSet.Withdrawals);
            }

            // Provisioning cancellations: a never-exported Pending Provisioning CSO this
            // object fell out of scope for. There is no deletion outcome to nest under here (the Metaverse
            // Object itself is not being deleted), so each is a root outcome on the object's own item,
            // alongside the Pending Export outcomes above.
            ReportProvisioningCancellations(mvo, outOfScopeWorkingSet.CancelledProvisionings);
        }
    }

    /// <summary>
    /// Reports each cancelled provisioning (a never-exported Pending Provisioning Connected System Object withdrawn, whether
    /// because the object fell out of scope or because another provisioning rule took over before the account existed) as a
    /// root ProvisioningCancelled outcome on the object's own item. There is no deletion outcome to nest under (the
    /// Metaverse Object itself is not being deleted), so they sit beside the Pending Export outcomes.
    /// </summary>
    private void ReportProvisioningCancellations(MetaverseObject mvo, IReadOnlyList<CancelledProvisioning> cancellations)
    {
        if (cancellations.Count == 0
            || _syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None
            || !_mvoIdToRpei.TryGetValue(mvo.Id, out var rpei))
            return;

        var csNameLookup = _exportEvaluationCache!.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .Where(sr => sr.ConnectedSystem != null)
            .GroupBy(sr => sr.ConnectedSystemId)
            .ToDictionary(g => g.Key, g => g.First().ConnectedSystem.Name);
        var typeNames = ExportTargetTypeNames.From(_exportEvaluationCache);

        foreach (var cancellation in cancellations)
        {
            csNameLookup.TryGetValue(cancellation.ConnectedSystemId, out var targetSystemName);
            var cancelledCsoTypeName = typeNames.Resolve(cancellation.ConnectedSystemId,
                objectTypeId: cancellation.ConnectedSystemObjectTypeId, metaverseObjectTypeId: mvo.Type?.Id);
            SyncOutcomeBuilder.AddRootOutcome(rpei,
                ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
                targetEntityDescription: targetSystemName,
                detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(cancellation.ConnectedSystemId, cancelledCsoTypeName));
        }
    }

    /// <summary>
    /// The outcome an object's export consequences nest under in Detailed mode: its AttributeFlow child (the
    /// Metaverse Object is fully formed after Attribute Flow), else its root outcome, else none, in which case they
    /// are recorded at root level. The outcomes were built in memory earlier in the page, so their parent link is the
    /// navigation property and not yet the foreign key; IsChildOutcome reads whichever is set.
    /// </summary>
    private static ActivityRunProfileExecutionItemSyncOutcome? FindExportOutcomeParent(ActivityRunProfileExecutionItem item)
    {
        var rootOutcome = item.SyncOutcomes.FirstOrDefault(o => !o.IsChildOutcome);
        var attributeFlowChild = item.SyncOutcomes.FirstOrDefault(o =>
            o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow && o.IsChildOutcome);
        return attributeFlowChild ?? rootOutcome;
    }

    /// <summary>
    /// Reports a scope exit's deprovisioning on the execution item of the object that left scope, beside the
    /// Provisioned and Pending Export outcomes its evaluation records: each Delete Pending Export it staged (or
    /// reused) as a Deprovision Queued outcome, naming the item as what queued it (#1223), and each object it
    /// disconnected under a Disconnect Deprovisioning Action as a Target Disconnected outcome (#1966). Deprovisioning
    /// is the most consequential thing a run does to a target system, so it must never be visible only in the service
    /// log; the Sync Preview and the recall executors report a scope exit the same way, and the deletion cascade
    /// reports its Deletes likewise.
    /// </summary>
    /// <param name="item">The execution item of the object that left scope.</param>
    /// <param name="detailedParent">The outcome to nest under in Detailed mode, read before the object's evaluation
    /// added outcomes of its own; null records the outcomes at root level.</param>
    /// <param name="deletes">The Delete Pending Exports the scope exit staged or reused, already persisted.</param>
    /// <param name="workingSet">The scope exit's working set: the objects it disconnected (the broken joins already
    /// persisted), and the export Synchronisation Rule whose Deprovisioning Action decided each Delete or disconnection,
    /// which every outcome names so the Activity says why the account is going or staying (#1811).</param>
    private async Task ReportScopeExitDeprovisioningAsync(
        ActivityRunProfileExecutionItem item,
        ActivityRunProfileExecutionItemSyncOutcome? detailedParent,
        List<PendingExport> deletes,
        ExportEvaluationWorkingSet workingSet)
    {
        var disconnections = workingSet.Disconnections;
        // Why an export exists is not a level of detail an administrator can turn off (#1223), so the queueing item
        // is recorded whatever the tracking level. The rows are already persisted, so the page flush writes the stamp.
        if (item.Id == Guid.Empty)
            item.Id = TimeOrderedIds.New();
        foreach (var delete in deletes)
        {
            delete.RecordStager(item.Id);
            _scopeExitQueueingStamps.Add((delete.Id, item.Id));
        }

        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        // The first export rule per target system names the system, as the provisioning outcomes do. The object's type
        // is named by the rule that acted on it: a system can export more than one type.
        var exportRuleBySystem = _exportEvaluationCache!.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .GroupBy(rule => rule.ConnectedSystemId)
            .ToDictionary(group => group.Key, group => group.First());
        var typeNames = ExportTargetTypeNames.From(_exportEvaluationCache);

        foreach (var delete in deletes)
        {
            exportRuleBySystem.TryGetValue(delete.ConnectedSystemId, out var exportRule);
            var targetSystemName = exportRule?.ConnectedSystem?.Name;
            // The rule whose Deprovisioning Action queued the Delete, which the system-naming rule above need not be.
            workingSet.TryGetDeprovisioningRule(delete.ConnectedSystemObjectId!.Value, out var deprovisioningRule);
            var detailMessage = SyncOutcomeBuilder.FormatCsoLinkDetailMessage(delete.ConnectedSystemId,
                typeNames.ForPendingExport(delete, syncRuleId: deprovisioningRule?.Id));

            var outcome = _syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed && detailedParent != null
                ? SyncOutcomeBuilder.AddChildOutcome(item, detailedParent, SyncOutcomeTypes.ForPendingExport(delete),
                    targetEntityId: delete.Id,
                    targetEntityDescription: targetSystemName,
                    detailCount: delete.AttributeValueChanges.Count,
                    detailMessage: detailMessage,
                    syncRuleId: deprovisioningRule?.Id,
                    syncRuleName: deprovisioningRule?.Name,
                    stagedChangeType: delete.ChangeType)
                : SyncOutcomeBuilder.AddRootOutcome(item, SyncOutcomeTypes.ForPendingExport(delete),
                    targetEntityId: delete.Id,
                    targetEntityDescription: targetSystemName,
                    detailCount: delete.AttributeValueChanges.Count,
                    detailMessage: detailMessage,
                    syncRuleId: deprovisioningRule?.Id,
                    syncRuleName: deprovisioningRule?.Name,
                    stagedChangeType: delete.ChangeType);

            await SnapshotPendingExportChangesAsync(outcome, delete);
        }

        foreach (var joinKept in workingSet.JoinsKept)
        {
            exportRuleBySystem.TryGetValue(joinKept.ConnectedSystemId, out var keptExportRule);
            var keptSystemName = keptExportRule?.ConnectedSystem?.Name;
            var keptMessage = joinKept.DescribeForAdministrator();
            if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed && detailedParent != null)
                SyncOutcomeBuilder.AddChildOutcome(item, detailedParent, ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept,
                    targetEntityId: joinKept.ConnectedSystemObjectId,
                    targetEntityDescription: keptSystemName,
                    detailMessage: keptMessage,
                    syncRuleId: joinKept.ExportSyncRuleId ?? joinKept.HoldingImportSyncRuleId,
                    syncRuleName: joinKept.ExportSyncRuleName ?? joinKept.HoldingImportSyncRuleName);
            else
                SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept,
                    targetEntityId: joinKept.ConnectedSystemObjectId,
                    targetEntityDescription: keptSystemName,
                    detailMessage: keptMessage,
                    syncRuleId: joinKept.ExportSyncRuleId ?? joinKept.HoldingImportSyncRuleId,
                    syncRuleName: joinKept.ExportSyncRuleName ?? joinKept.HoldingImportSyncRuleName);
        }

        foreach (var disconnection in disconnections)
        {
            exportRuleBySystem.TryGetValue(disconnection.ConnectedSystemId, out var exportRule);
            var targetSystemName = exportRule?.ConnectedSystem?.Name;
            var detailMessage = SyncOutcomeBuilder.FormatCsoLinkDetailMessage(disconnection.ConnectedSystemId,
                typeNames.Resolve(disconnection.ConnectedSystemId, syncRuleId: disconnection.SyncRuleId));

            if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed && detailedParent != null)
            {
                SyncOutcomeBuilder.AddChildOutcome(item, detailedParent, ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected,
                    targetEntityId: disconnection.ConnectedSystemObjectId,
                    targetEntityDescription: targetSystemName,
                    detailMessage: detailMessage,
                    syncRuleId: disconnection.SyncRuleId,
                    syncRuleName: disconnection.SyncRuleName);
            }
            else
            {
                SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected,
                    targetEntityId: disconnection.ConnectedSystemObjectId,
                    targetEntityDescription: targetSystemName,
                    detailMessage: detailMessage,
                    syncRuleId: disconnection.SyncRuleId,
                    syncRuleName: disconnection.SyncRuleName);
            }
        }
    }

    /// <summary>
    /// Records each export rule hand-over (#2822) on the object's execution item: the account stayed, and the rule that
    /// still covers the object now manages it.
    /// </summary>
    private void ReportExportRuleHandOvers(
        Guid mvoId,
        ActivityRunProfileExecutionItem? item,
        ActivityRunProfileExecutionItemSyncOutcome? detailedParent,
        IReadOnlyList<ExportRuleHandOver> handOvers)
    {
        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        if (item == null)
        {
            // A hand-over follows a scope change, which registers the object's item; say so rather than lose the record.
            Log.Warning("ReportExportRuleHandOvers: No execution item registered for Metaverse Object {MvoId}; {Count} hand-over(s) " +
                "to another export rule were made but cannot be recorded on the Activity", mvoId, handOvers.Count);
            return;
        }

        foreach (var handOver in handOvers)
        {
            var systemName = _exportEvaluationCache!.ExportRulesByMvoTypeId.Values
                .SelectMany(rules => rules)
                .FirstOrDefault(rule => rule.Id == handOver.CoveringSyncRuleId)?.ConnectedSystem?.Name;
            if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed && detailedParent != null)
                SyncOutcomeBuilder.AddChildOutcome(item, detailedParent, ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule,
                    targetEntityId: handOver.ConnectedSystemObjectId,
                    targetEntityDescription: systemName,
                    detailMessage: handOver.DescribeForAdministrator(),
                    syncRuleId: handOver.CoveringSyncRuleId,
                    syncRuleName: handOver.CoveringSyncRuleName);
            else
                SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule,
                    targetEntityId: handOver.ConnectedSystemObjectId,
                    targetEntityDescription: systemName,
                    detailMessage: handOver.DescribeForAdministrator(),
                    syncRuleId: handOver.CoveringSyncRuleId,
                    syncRuleName: handOver.CoveringSyncRuleName);
        }
    }

    /// <summary>
    /// Records each export rule recall (#2826) on the object's execution item: the rule no longer covers the account, which
    /// stays, so the values it wrote are cleared.
    /// </summary>
    private void ReportExportRuleRecalls(
        Guid mvoId,
        ActivityRunProfileExecutionItem? item,
        ActivityRunProfileExecutionItemSyncOutcome? detailedParent,
        IReadOnlyList<ExportRuleRecall> recalls)
    {
        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        if (item == null)
        {
            // A recall follows a scope change, which registers the object's item; say so rather than lose the record.
            Log.Warning("ReportExportRuleRecalls: No execution item registered for Metaverse Object {MvoId}; {Count} recall(s) of an " +
                "export rule's values were staged but cannot be recorded on the Activity", mvoId, recalls.Count);
            return;
        }

        foreach (var recall in recalls)
        {
            var systemName = _exportEvaluationCache!.ExportRulesByMvoTypeId.Values
                .SelectMany(rules => rules)
                .FirstOrDefault(rule => rule.Id == recall.SyncRuleId)?.ConnectedSystem?.Name;
            if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed && detailedParent != null)
                SyncOutcomeBuilder.AddChildOutcome(item, detailedParent, ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
                    targetEntityId: recall.ConnectedSystemObjectId,
                    targetEntityDescription: systemName,
                    detailMessage: recall.DescribeForAdministrator(),
                    syncRuleId: recall.SyncRuleId,
                    syncRuleName: recall.SyncRuleName);
            else
                SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
                    targetEntityId: recall.ConnectedSystemObjectId,
                    targetEntityDescription: systemName,
                    detailMessage: recall.DescribeForAdministrator(),
                    syncRuleId: recall.SyncRuleId,
                    syncRuleName: recall.SyncRuleName);
        }
    }

    /// <summary>
    /// Reports the changes an object's export evaluation withdrew from its Pending Exports, because the targets already
    /// hold the values the Metaverse now wants (#2001) or because a kept join exports nothing (#3170), as one Pending Export Changes Withdrawn outcome per target
    /// object on the object's execution item. Placed where the evaluation's staged exports go (nested under the
    /// object's export parent in Detailed mode, else at root level), and carrying a snapshot of the withdrawn values so
    /// the Activity shows what will no longer be exported. The Sync Preview and the Full Synchronisation preview
    /// report the same outcome in the same place.
    /// </summary>
    /// <param name="mvoId">The Metaverse Object whose evaluation withdrew the changes.</param>
    /// <param name="item">The object's execution item; null when none was registered for it.</param>
    /// <param name="detailedParent">The outcome to nest under in Detailed mode, read before the object's evaluation
    /// added outcomes of its own; null records the outcomes at root level.</param>
    /// <param name="withdrawals">The withdrawals the evaluation made, one per target object.</param>
    private async Task ReportPendingExportChangeWithdrawalsAsync(
        Guid mvoId,
        ActivityRunProfileExecutionItem? item,
        ActivityRunProfileExecutionItemSyncOutcome? detailedParent,
        IReadOnlyList<PendingExportChangesWithdrawal> withdrawals)
    {
        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        if (item == null)
        {
            // A withdrawal follows an Attribute Flow change, which always registers the object's item, so this
            // should not happen; say so rather than lose the record silently.
            Log.Warning("ReportPendingExportChangeWithdrawalsAsync: No execution item registered for Metaverse Object {MvoId}; " +
                "{Count} Pending Export change withdrawal(s) were made but cannot be recorded on the Activity",
                mvoId, withdrawals.Count);
            return;
        }

        var exportRulesById = _exportEvaluationCache!.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .GroupBy(rule => rule.Id)
            .ToDictionary(group => group.Key, group => group.First());

        foreach (var withdrawal in withdrawals)
        {
            exportRulesById.TryGetValue(withdrawal.SyncRuleId, out var exportRule);
            var targetSystemName = exportRule?.ConnectedSystem?.Name;
            var detailMessage = SyncOutcomeBuilder.FormatCsoLinkDetailMessage(withdrawal.ConnectedSystemId, exportRule?.ConnectedSystemObjectType?.Name);

            var outcome = _syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed && detailedParent != null
                ? SyncOutcomeBuilder.AddChildOutcome(item, detailedParent, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn,
                    targetEntityId: withdrawal.ConnectedSystemObjectId,
                    targetEntityDescription: targetSystemName,
                    detailCount: withdrawal.Changes.Count,
                    detailMessage: detailMessage,
                    syncRuleId: withdrawal.SyncRuleId,
                    syncRuleName: withdrawal.SyncRuleName)
                : SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn,
                    targetEntityId: withdrawal.ConnectedSystemObjectId,
                    targetEntityDescription: targetSystemName,
                    detailCount: withdrawal.Changes.Count,
                    detailMessage: detailMessage,
                    syncRuleId: withdrawal.SyncRuleId,
                    syncRuleName: withdrawal.SyncRuleName);

            // The withdrawn values, through the same snapshot a staged export's outcome carries. A shell, never the
            // Pending Export itself: the withdrawn rows may already be deleted and detached.
            await SnapshotPendingExportChangesAsync(outcome, new PendingExport
            {
                ConnectedSystemId = withdrawal.ConnectedSystemId,
                ConnectedSystemObjectId = withdrawal.ConnectedSystemObjectId,
                ChangeType = PendingExportChangeType.Update,
                AttributeValueChanges = [.. withdrawal.Changes]
            });
        }
    }

    /// <summary>
    /// Reports the changes an object's export evaluation appended onto the Create Pending Export of an account whose Create
    /// may already have been sent (#3213), as one Pending Export Created outcome per Pending Export staging an Update: the
    /// changes travel as an Update once the Create is confirmed, so the run records what it would for an account that exists.
    /// Appends from several rules onto one Create in one evaluation are combined into the one outcome, since the run records
    /// one node per Pending Export. Placed where the evaluation's staged exports go (nested under the object's export parent in
    /// Detailed mode, else at root level), carrying a snapshot of the appended changes.
    /// </summary>
    /// <param name="mvoId">The Metaverse Object whose evaluation appended the changes.</param>
    /// <param name="item">The object's execution item; null when none was registered for it.</param>
    /// <param name="detailedParent">The outcome to nest under in Detailed mode; null records the outcomes at root level.</param>
    /// <param name="appended">The appends the evaluation made, one per rule and Pending Export.</param>
    private async Task ReportPendingExportChangesAppendedAsync(
        Guid mvoId,
        ActivityRunProfileExecutionItem? item,
        ActivityRunProfileExecutionItemSyncOutcome? detailedParent,
        IReadOnlyList<PendingExportChangesAppended> appended)
    {
        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        if (item == null)
        {
            Log.Warning("ReportPendingExportChangesAppendedAsync: No execution item registered for Metaverse Object {MvoId}; " +
                "{Count} Pending Export append(s) were made but cannot be recorded on the Activity",
                mvoId, appended.Count);
            return;
        }

        var exportRulesById = _exportEvaluationCache!.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .GroupBy(rule => rule.Id)
            .ToDictionary(group => group.Key, group => group.First());

        foreach (var forPendingExport in appended.GroupBy(entry => entry.PendingExportId))
        {
            var first = forPendingExport.First();
            var changes = forPendingExport.SelectMany(entry => entry.Changes).ToList();
            exportRulesById.TryGetValue(first.SyncRuleId, out var exportRule);
            var targetSystemName = exportRule?.ConnectedSystem?.Name;
            var detailMessage = SyncOutcomeBuilder.FormatCsoLinkDetailMessage(first.ConnectedSystemId, exportRule?.ConnectedSystemObjectType?.Name);

            var outcome = _syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed && detailedParent != null
                ? SyncOutcomeBuilder.AddChildOutcome(item, detailedParent, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated,
                    targetEntityId: first.PendingExportId,
                    targetEntityDescription: targetSystemName,
                    detailCount: changes.Count,
                    detailMessage: detailMessage,
                    stagedChangeType: PendingExportChangeType.Update)
                : SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated,
                    targetEntityId: first.PendingExportId,
                    targetEntityDescription: targetSystemName,
                    detailCount: changes.Count,
                    detailMessage: detailMessage,
                    stagedChangeType: PendingExportChangeType.Update);

            // A shell, never the tracked Pending Export, as the withdrawal reporter does.
            await SnapshotPendingExportChangesAsync(outcome, new PendingExport
            {
                ConnectedSystemId = first.ConnectedSystemId,
                ConnectedSystemObjectId = first.ConnectedSystemObjectId,
                ChangeType = PendingExportChangeType.Update,
                AttributeValueChanges = [.. changes]
            });
        }
    }

    /// <summary>
    /// Batch persists all pending MVO creates and updates collected during the current page,
    /// then persists CSO join/projection updates (JoinType, DateJoined, MetaverseObjectId).
    /// CSO updates are flushed AFTER MVO creates so that projected CSOs can pick up the
    /// newly assigned MVO IDs. This is necessary because AutoDetectChangesEnabled is disabled
    /// during page flush, so EF does not detect CSO scalar property changes automatically.
    /// </summary>
    /// <summary>
    /// Builds the Run Profile Execution Item reporting that an outbound Synchronisation Rule could not act,
    /// because the Metaverse Object's one Connected System Object in this system is of a different Connected
    /// System Object Type than the Rule targets (#1331). Shared by export evaluation and out-of-scope
    /// deprovisioning so both read identically on the Activity.
    /// </summary>
    private ActivityRunProfileExecutionItem BuildObjectTypeConflictRpei(ExportObjectTypeConflict conflict)
    {
        var rpei = _activity.PrepareRunProfileExecutionItem();
        rpei.ErrorType = ActivityRunProfileExecutionItemErrorType.CouldNotExportDueToExistingConnectedSystemObject;
        rpei.ConnectedSystemObjectId = conflict.ExistingConnectedSystemObjectId;
        ActivityMessage.SetError(rpei, conflict.Describe(_connectedSystem.Name));
        return rpei;
    }

    /// <summary>
    /// Builds the Run Profile Execution Item reporting that two or more export Synchronisation Rules cover a Metaverse
    /// Object in one Connected System and Object Type (#2820), on the Metaverse Object, naming the rules and the fix.
    /// </summary>
    private ActivityRunProfileExecutionItem BuildExportRuleOverlapRpei(MetaverseObject mvo, ExportRuleOverlap overlap)
    {
        var rpei = _activity.PrepareRunProfileExecutionItem();
        rpei.ErrorType = ActivityRunProfileExecutionItemErrorType.ExportRuleOverlap;
        rpei.MetaverseObjectId = mvo.Id;
        rpei.DisplayNameSnapshot = mvo.NameOrId;
        rpei.ObjectTypeSnapshot = mvo.Type?.Name;
        rpei.ConnectedSystemObjectId = overlap.ExistingConnectedSystemObjectId;
        ActivityMessage.SetError(rpei, overlap.Describe());
        return rpei;
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package G) integrity guard: every pending generation must already be
    /// resolved (ResolvePendingGeneratedValuesAsync clears it, on every exit path, in a finally) before an object reaches a
    /// write. A leftover here means a code path flowed a generated mapping without resolving it, and persisting the object
    /// now would silently drop the value: fail fast and hard rather than corrupt data (Synchronisation Integrity).
    /// </summary>
    private static void ThrowIfAnyPendingGenerationUnresolved(IEnumerable<MetaverseObject> metaverseObjects)
    {
        var leftoverGeneration = metaverseObjects.FirstOrDefault(mvo => mvo.PendingGeneratedValues.Count > 0);
        if (leftoverGeneration == null)
            return;

        var attributeId = leftoverGeneration.PendingGeneratedValues[0].AttributeId;
        throw new InvalidOperationException(
            $"Metaverse Object {leftoverGeneration.Id} still has an unresolved pending generated value for attribute {attributeId}. " +
            "A code path flowed a generated mapping without resolving it before persistence; persisting now would silently drop the value.");
    }

    /// <summary>Whether export matching stopped on an account a Metaverse Object of another type holds (#3391).</summary>
    private static bool IsHeldByAnotherType(ProvisioningMatchError error) =>
        error.ErrorType == ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin;

    /// <summary>
    /// The item recording that export matching stopped a Metaverse Object before provisioning (#2052), on the Metaverse
    /// Object itself (there is no Connected System Object: none was joined or provisioned), listing the objects an
    /// ambiguous match found.
    /// </summary>
    private ActivityRunProfileExecutionItem BuildProvisioningMatchErrorRpei(MetaverseObject mvo, ProvisioningMatchError error)
    {
        var rpei = _activity.PrepareRunProfileExecutionItem();
        rpei.ErrorType = error.ErrorType;
        if (error.MessageDetail is { } errorDetail)
            rpei.ErrorMessageDetail = errorDetail;
        else
            rpei.ErrorMessage = error.Message;
        rpei.MetaverseObjectId = mvo.Id;
        rpei.DisplayNameSnapshot = mvo.NameOrId;
        rpei.ObjectTypeSnapshot = mvo.Type?.Name;
        rpei.MatchCandidates = [.. error.Candidates];
        return rpei;
    }

    /// <summary>
    /// Records, beneath a join's root outcome, the object waiting to be provisioned the join took the place of (#3318), as a
    /// ProvisioningCancelled outcome naming this Connected System and the waiting object's type. Not gated to Detailed mode:
    /// the removal of an object and its Create is an audit signal in its own right, as a cancelled provisioning is anywhere.
    /// </summary>
    private void AddReplacedPendingProvisioningOutcome(ActivityRunProfileExecutionItem rpei,
        ActivityRunProfileExecutionItemSyncOutcome joinedOutcome, ConnectedSystemObject joined)
    {
        if (!_replacedPendingProvisionings.TryGetValue(joined.Id, out var replaced))
            return;

        var waitingTypeName = _objectTypes?.FirstOrDefault(objectType => objectType.Id == replaced.Waiting.TypeId)?.Name;
        SyncOutcomeBuilder.AddChildOutcome(rpei, joinedOutcome,
            ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
            targetEntityDescription: _connectedSystem.Name,
            detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(_connectedSystem.Id, waitingTypeName));
    }

    /// <summary>
    /// Removes each object waiting to be provisioned that an import join took the place of this page (#3318): its Create
    /// Pending Export, its place on the Metaverse Object, and the object itself, as a cancelled provisioning is removed
    /// (<c>ExportEvaluationServer.DeleteNeverExportedProvisioningAsync</c>). Runs inside the page's transaction, before the
    /// joins are written, so a failed page leaves both in place.
    /// </summary>
    private async Task RemoveReplacedPendingProvisioningsAsync()
    {
        if (_replacedPendingProvisionings.Count == 0)
            return;

        var waiting = _replacedPendingProvisionings.Values.Select(replaced => replaced.Waiting).ToList();
        var removedCreates = await _syncRepo.DeletePendingExportsByConnectedSystemObjectIdsAsync(waiting.Select(cso => cso.Id).ToList());
        foreach (var (waitingCso, mvo) in _replacedPendingProvisionings.Values)
        {
            mvo.ConnectedSystemObjects.Remove(waitingCso);
            waitingCso.MetaverseObject = null;
        }
        await _syncRepo.DeleteConnectedSystemObjectsAsync(waiting);

        Log.Information("PersistPendingMetaverseObjectsAsync: Removed {CsoCount} CSO(s) waiting to be provisioned, and {PeCount} Create Pending Export(s), " +
            "that import joins took the place of (#3318)", waiting.Count, removedCreates);
        _replacedPendingProvisionings.Clear();
    }

    protected async Task PersistPendingMetaverseObjectsAsync()
    {
        if (_pendingMvoCreates.Count == 0 && _pendingMvoUpdates.Count == 0 && _pendingCsoJoinUpdates.Count == 0 && _pendingScopeReviewClears.Count == 0 &&
            _pendingDerivedInputMarks.Count == 0 && _pendingDerivedInputClears.Count == 0 && _pendingSynchronisationPendingClears.Count == 0 &&
            _pendingHeldBackMarks.Count == 0 && _pendingSharedMatchRecords.Count == 0)
            return;

        ThrowIfAnyPendingGenerationUnresolved(_pendingMvoCreates.Concat(_pendingMvoUpdates));

        using var span = Diagnostics.Sync.StartSpan("PersistPendingMetaverseObjects");
        span.SetTag("createCount", _pendingMvoCreates.Count);
        span.SetTag("updateCount", _pendingMvoUpdates.Count);
        span.SetTag("csoJoinUpdateCount", _pendingCsoJoinUpdates.Count);

        // Batch create new MVOs
        if (_pendingMvoCreates.Count > 0)
        {
            using (Diagnostics.Sync.StartSpan("CreateMetaverseObjects").SetTag("count", _pendingMvoCreates.Count))
            {
                await _syncRepo.CreateMetaverseObjectsAsync(_pendingMvoCreates);
            }
            Log.Verbose("PersistPendingMetaverseObjectsAsync: Created {Count} MVOs in batch", _pendingMvoCreates.Count);

            // Register each newly-Id'd MVO with the page identity map (#1612) so a later same-page load of
            // the same row (a rejoin further down the page, or cross-page reference resolution) resolves
            // onto this instance rather than treating it as unseen.
            foreach (var created in _pendingMvoCreates)
                _mvoIdentityMap.Register(created);

            _pendingMvoCreates.Clear();
        }

        // Batch update existing MVOs
        if (_pendingMvoUpdates.Count > 0)
        {
            // Tactical fixup: capture reference FK data from in-memory navigations BEFORE
            // persistence, because EF clears navigations during SaveChangesAsync when using
            // explicit Entry().State management. After persist, issue a targeted SQL UPDATE
            // for any attribute values where EF failed to infer the FK.
            // We capture (MvoId, AttributeId, TargetMvoId) since av.Id may be Guid.Empty
            // (assigned by EF during SaveChangesAsync).
            // RETIRE: when MVO persistence is converted to direct SQL.
            var refFixups = new List<(Guid MvoId, int AttributeId, Guid TargetMvoId)>();
            foreach (var mvo in _pendingMvoUpdates)
            {
                foreach (var av in mvo.AttributeValues)
                {
                    if (!av.ReferenceValueId.HasValue && av.ReferenceValue != null && av.ReferenceValue.Id != Guid.Empty)
                        refFixups.Add((mvo.Id, av.AttributeId, av.ReferenceValue.Id));
                }
            }

            using (Diagnostics.Sync.StartSpan("UpdateMetaverseObjects").SetTag("count", _pendingMvoUpdates.Count))
            {
                await _syncRepo.UpdateMetaverseObjectsAsync(_pendingMvoUpdates);
            }
            Log.Verbose("PersistPendingMetaverseObjectsAsync: Updated {Count} MVOs in batch", _pendingMvoUpdates.Count);

            // The taken-over provenance is stored now; a later pass over the same instance must not write it again.
            foreach (var mvo in _pendingMvoUpdates)
                mvo.HasPendingProvenanceChanges = false;

            if (refFixups.Count > 0)
                using (Diagnostics.Sync.StartSpan("FixupMvoReferenceValueIds"))
                {
                    await _syncRepo.FixupMvoReferenceValueIdsAsync(refFixups);
                }

            _pendingMvoUpdates.Clear();
            _pendingMvoUpdateIds.Clear();
        }

        // Batch update CSOs whose join state (JoinType/DateJoined/MetaverseObjectId and the join record) changed
        // during projection, join or an out-of-scope Disconnect. This must run AFTER MVO creates so that projected
        // CSOs can pick up the newly assigned MVO IDs (set via EF relationship fixup during AddRange), and it runs
        // BEFORE FlushPendingMvoDeletionsAsync, so a CSO released from a Metaverse Object that is deleted in the
        // same flush no longer references it when the delete runs.
        if (_pendingCsoJoinUpdates.Count > 0)
        {
            // Release-before-claim: obsolete CSOs that were disconnected in-memory this page (their
            // MetaverseObjectId set to null during Pass 1) still hold their old MetaverseObjectId in the
            // database until FlushObsoleteCsoOperationsAsync deletes them later in the flush sequence. The
            // filtered unique index IX_ConnectedSystemObjects_ConnectedSystemId_MetaverseObjectId_Unique
            // rejects the new join written below if an obsolete CSO still occupies the same
            // (Connected System, Metaverse Object) slot when that join is written. The page's writes share one
            // transaction (#2848), but the index is not deferrable, so it is checked as each statement runs
            // and a duplicate is refused even though the deletion would follow in the same transaction. Persist the null join state the engine already holds in
            // memory for those CSOs first, vacating the slot so a re-matching join has somewhere to land.
            // Only CSOs whose in-memory FK is already null are released here, so a CSO kept joined under
            // "once managed, always managed" (InboundOutOfScopeAction=RemainJoined) is left untouched.
            var obsoleteSlotsToRelease = _obsoleteCsosToDelete
                .Select(x => x.Cso)
                .Where(cso => cso.MetaverseObjectId == null)
                .ToList();
            if (obsoleteSlotsToRelease.Count > 0)
            {
                await UpdateJoinStatesClearingSynchronisationPendingAsync(obsoleteSlotsToRelease);
                Log.Verbose("PersistPendingMetaverseObjectsAsync: Released {Count} obsolete CSO join slot(s) before writing new joins", obsoleteSlotsToRelease.Count);
            }

            // Release-before-claim for the objects waiting to be provisioned that a join took the place of (#3318): each
            // still holds its Metaverse Object's slot in this Connected System, so it and its Create go first. Nothing was
            // ever created in the target for it, so nothing is staged to remove it there.
            await RemoveReplacedPendingProvisioningsAsync();

            // For projected CSOs, MetaverseObjectId was not set at projection time, only the navigation.
            // CreateMetaverseObjectsAsync leaves the new objects untracked (#2598), so no relationship
            // fix-up fills the FK in: set it from the navigation for any CSO where it is still null.
            foreach (var cso in _pendingCsoJoinUpdates)
            {
                if (cso.MetaverseObjectId == null && cso.MetaverseObject != null)
                    cso.MetaverseObjectId = cso.MetaverseObject.Id;
            }

            using (Diagnostics.Sync.StartSpan("UpdateCsoJoinStates").SetTag("count", _pendingCsoJoinUpdates.Count))
            {
                await UpdateJoinStatesClearingSynchronisationPendingAsync(_pendingCsoJoinUpdates);
            }
            Log.Verbose("PersistPendingMetaverseObjectsAsync: Updated {Count} CSO join states in batch", _pendingCsoJoinUpdates.Count);
            _pendingCsoJoinUpdates.Clear();
        }

        // Metaverse-Derived Attribute Flows (#1750): mark other hosting systems' objects whose derived inputs changed
        // this page; then clear, under the row versions the page load read, the derived-input mark on this system's
        // objects re-evaluated without error and the synchronisation-pending mark (#2092) on the rest of what the page
        // processed. After the substantive MVO/CSO writes, so a mark is only cleared once its object's outcome is safely
        // stored; after the creates, so an object projected on this page has the id its marks need.
        using (Diagnostics.Sync.StartSpan("FlushMarks"))
        {
            await FlushMarksAsync();
        }

        // Clear the Temporal Scope Reconciler flag for CSOs re-evaluated this page (#892). Done last, after the
        // page's substantive MVO/CSO writes have persisted, so a flag is only cleared once its object's outcome
        // is safely stored; if an earlier write throws, the flag stays set and the object is reconsidered next sweep.
        // After the guarded mark clears above too: this unguarded write moves the row version they compare against.
        if (_pendingScopeReviewClears.Count > 0)
        {
            await _syncRepo.ClearConnectedSystemObjectScopeReviewPendingAsync(_pendingScopeReviewClears);
            Log.Verbose("PersistPendingMetaverseObjectsAsync: Cleared ScopeReviewPending on {Count} CSO(s) in batch", _pendingScopeReviewClears.Count);
            _pendingScopeReviewClears.Clear();
        }

        // Re-key deferred MVO→RPEI mappings now that newly projected MVOs have real IDs.
        // This enables EvaluateOutboundExportsAsync to find the originating RPEI for outcome linking.
        if (_deferredMvoRpeiMappings.Count > 0)
        {
            foreach (var (mvo, rpei) in _deferredMvoRpeiMappings)
            {
                if (mvo.Id != Guid.Empty)
                    _mvoIdToRpei[mvo.Id] = rpei;
            }
            _deferredMvoRpeiMappings.Clear();
        }

        span.SetSuccess();
    }

    /// <summary>
    /// Writes join states and, in the same statement, clears the synchronisation-pending mark (#2092) on those of the
    /// objects this page processed whose row is unchanged since the page load. The join-state write moves the row
    /// version, so a guarded clear issued after it could never apply and every newly joined object would be processed
    /// again by the next run. The objects handed over are taken out of the page's pending clears whether or not their
    /// clear applied: one that did not was written after the load (an import's further change) and keeps its mark.
    /// </summary>
    private async Task UpdateJoinStatesClearingSynchronisationPendingAsync(List<ConnectedSystemObject> connectedSystemObjects)
    {
        var seenRowVersions = connectedSystemObjects
            .Where(cso => _pendingSynchronisationPendingClears.Contains(cso.Id))
            .DistinctBy(cso => cso.Id)
            .ToDictionary(cso => cso.Id, cso => _markedSeenRowVersions[cso.Id]);

        var cleared = await _syncRepo.UpdateConnectedSystemObjectJoinStatesAsync(connectedSystemObjects, seenRowVersions);

        _synchronisationPendingMarksCleared += cleared;
        _synchronisationPendingMarksKept += seenRowVersions.Count - cleared;
        _pendingSynchronisationPendingClears.ExceptWith(seenRowVersions.Keys);
    }

    /// <summary>
    /// Wraps a page's persistence failure in a <see cref="SyncPersistenceException"/> that carries structured
    /// context (page, Connected System, a sample of the affected Metaverse Object ids) and logs it, so the failure
    /// is attributable on the Activity and in the logs rather than surfacing as an anonymous unhandled exception.
    /// A persistence failure is a hard failure: the caller rethrows so the activity fails rather than continuing
    /// with unknown state (Synchronisation Integrity). The sample is drawn from the still-pending Metaverse Object
    /// collections, which the persist sequence clears phase by phase, so it names the objects of the failed phase.
    /// </summary>
    protected SyncPersistenceException CreatePagePersistenceException(int page, int totalPages, Exception innerException)
    {
        var affectedIdSample = _pendingMvoUpdates
            .Concat(_pendingMvoCreates)
            .Select(mvo => mvo.Id)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Take(10)
            .ToList();

        var message = SyncPersistenceException.BuildMessage(page, totalPages, _connectedSystem.Name, affectedIdSample);
        Log.Error(innerException, "PersistSynchronisationPage: {Message}", message);
        return new SyncPersistenceException(message, innerException, page, totalPages, _connectedSystem.Name);
    }

    /// <summary>
    /// Processes deferred reference attributes for all CSOs queued during the current page.
    /// This is the second pass of Attribute Flow processing - reference attributes are deferred
    /// because they may reference CSOs that are processed later in the same page.
    /// By processing references after all CSOs have MVOs, we ensure all referenced MVOs exist.
    /// </summary>
    /// <returns>The total number of reference attribute changes (additions + removals).</returns>
    protected int ProcessDeferredReferenceAttributes()
    {
        if (_pendingReferenceAttributeProcessing.Count == 0)
            return 0;

        using var span = Diagnostics.Sync.StartSpan("ProcessDeferredReferenceAttributes");
        span.SetTag("count", _pendingReferenceAttributeProcessing.Count);

        var totalChanges = 0;

        foreach (var (cso, syncRules) in _pendingReferenceAttributeProcessing)
        {
            if (cso.MetaverseObject == null)
                continue;

            var mvo = cso.MetaverseObject;
            var beforeAdditions = mvo.PendingAttributeValueAdditions.Count;
            var beforeRemovals = mvo.PendingAttributeValueRemovals.Count;

            // Process ONLY reference attributes (onlyReferenceAttributes = true)
            // This is more efficient than re-processing all attributes
            // Note: reference attributes are inherently multi-valued and out of scope for the MVA->SVA guard
            foreach (var syncRule in syncRules)
            {
                // Errors already captured in the first pass; reference-only pass does not repeat them
                ProcessInboundAttributeFlow(cso, syncRule, skipReferenceAttributes: false, onlyReferenceAttributes: true,
                    cannotResolveThisRun: CannotResolveThisRun);
            }

            // Check for unresolved cross-page references after processing this CSO.
            // Only check CSO attribute values that are actually mapped by reference-type sync
            // rule mappings. Checking ALL CSO attributes would incorrectly flag users with
            // unmapped reference attributes (e.g. managedBy), causing thousands of unnecessary
            // CSOs to be re-processed in the cross-page resolution pass.
            var mappedRefAttributeIds = GetMappedReferenceAttributeIds(syncRules);
            var unresolvedReferences = mappedRefAttributeIds.Count == 0
                ? []
                : cso.AttributeValues.Where(av => mappedRefAttributeIds.Contains(av.AttributeId) && IsUnresolvedReference(av)).ToList();

            // Only a reference that could still resolve later in the run sends the object to the cross-page step. One to
            // an object this run has already processed and left unjoined (out of scope, or of a type nothing projects or
            // joins) is final: the cross-page step would redo every reference the object holds and still not resolve it.
            if (unresolvedReferences.Exists(av => !CannotResolveThisRun(av)))
            {
                var syncRuleIds = syncRules.Select(sr => sr.Id).ToList();
                var referenceValueCount = cso.AttributeValues.Count(av =>
                    mappedRefAttributeIds.Contains(av.AttributeId) && av.ReferenceValueId.HasValue);
                _unresolvedCrossPageReferences.Add((cso.Id, syncRuleIds, referenceValueCount));
            }
            else if (unresolvedReferences.Count > 0)
            {
                // Counted here only when the object is not deferred; the cross-page step counts those it handles.
                RecordUnresolvableReferences(cso.Id, unresolvedReferences.Count);
            }

            // Count changes from reference attribute processing
            var additionsFromReferences = mvo.PendingAttributeValueAdditions.Count - beforeAdditions;
            var removalsFromReferences = mvo.PendingAttributeValueRemovals.Count - beforeRemovals;

            if (additionsFromReferences > 0 || removalsFromReferences > 0)
            {
                totalChanges += additionsFromReferences + removalsFromReferences;
                Log.Verbose("ProcessDeferredReferenceAttributes: CSO {CsoId} had {Adds} reference additions, {Removes} removals",
                    cso.Id, additionsFromReferences, removalsFromReferences);

                // Check if an RPEI already exists for this CSO (from projection/join/non-reference Attribute Flow).
                // If no RPEI exists, we need to create one because reference attribute changes are still
                // real changes that should be visible to operators. This handles the case where ONLY
                // reference attributes changed (e.g., group membership updated during delta sync).
                // Note: Check both ConnectedSystemObjectId (FK) and ConnectedSystemObject (navigation property)
                // because the FK may not be set yet for newly created RPEIs that haven't been saved.
                var existingRpei = _activity.RunProfileExecutionItems
                    .FirstOrDefault(r => r.ConnectedSystemObjectId == cso.Id ||
                                        (r.ConnectedSystemObject != null && r.ConnectedSystemObject.Id == cso.Id));

                // Capture additions and removals BEFORE applying changes (they get cleared by ApplyPendingMetaverseObjectAttributeChanges)
                // This is needed for both export (Remove changes for MVAs) and MVO change tracking.
                // Check both ReferenceValue (navigation, set for in-memory resolved refs) and
                // ReferenceValueId (scalar FK, always set for persisted refs). The navigation may
                // be null when the ReferenceValue ThenInclude is omitted from MVO loading queries.
                var refAddedAttributes = mvo.PendingAttributeValueAdditions
                    .Where(av => av.ReferenceValue != null || av.ReferenceValueId.HasValue)
                    .ToList();
                var refRemovedAttributesList = mvo.PendingAttributeValueRemovals
                    .Where(av => av.ReferenceValue != null || av.ReferenceValueId.HasValue)
                    .ToList();
                // Also keep as HashSet for export evaluation (existing code expects HashSet)
                var refRemovedAttributes = refRemovedAttributesList.Count > 0
                    ? refRemovedAttributesList.ToHashSet()
                    : null;

                // Ensure we have an RPEI for this CSO (needed for MVO change tracking and activity visibility)
                var rpei = existingRpei;
                if (rpei == null)
                {
                    // No RPEI exists for this CSO - create one for the reference Attribute Flow
                    rpei = _activity.PrepareRunProfileExecutionItem();
                    rpei.ConnectedSystemObject = cso;
                    rpei.ConnectedSystemObjectId = cso.Id;
                    rpei.ObjectChangeType = ObjectChangeType.AttributeFlow;
                    _activity.RunProfileExecutionItems.Add(rpei);
                    Log.Debug("ProcessDeferredReferenceAttributes: Created RPEI for CSO {CsoId} with reference-only changes",
                        cso.Id);

                    // Build outcome for the new reference-only RPEI
                    if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                    {
                        SyncOutcomeBuilder.AddRootOutcome(rpei,
                            ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow,
                            detailCount: additionsFromReferences + removalsFromReferences);

                        // Register in MVO→RPEI lookup for export evaluation
                        _mvoIdToRpei[mvo.Id] = rpei;
                    }
                }

                // Capture MVO changes for change tracking (reference attributes processed separately from scalar attributes)
                // Try to find an existing pending change entry for this MVO (from scalar attribute processing)
                // and merge reference changes into it, rather than creating duplicate entries
                if (refAddedAttributes.Count > 0 || refRemovedAttributesList.Count > 0)
                {
                    var existingChangeEntry = _pendingMvoChanges.FirstOrDefault(p => p.Mvo == mvo);
                    if (existingChangeEntry.Mvo != null)
                    {
                        // Merge reference changes into existing entry (keeps existing ChangeType)
                        existingChangeEntry.Additions.AddRange(refAddedAttributes);
                        existingChangeEntry.Removals.AddRange(refRemovedAttributesList);

                        // If the existing entry is a Join or Projection, increment AttributeFlowCount
                        // so reference Attribute Flows aren't absorbed into the primary change type
                        if (existingChangeEntry.ChangeType is ObjectChangeType.Joined or ObjectChangeType.Projected
                            && existingChangeEntry.Rpei != null)
                        {
                            existingChangeEntry.Rpei.AttributeFlowCount =
                                (existingChangeEntry.Rpei.AttributeFlowCount ?? 0)
                                + refAddedAttributes.Count + refRemovedAttributesList.Count;

                            // Update the existing outcome tree to reflect merged reference attribute changes
                            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                            {
                                // Note: Do NOT set DetailCount on the root Projected/Joined outcome — the attribute
                                // count is only meaningful on the AttributeFlow child node (Detailed mode below).

                                // In Detailed mode, also update the AttributeFlow child node
                                if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed)
                                {
                                    var attrFlowChild = existingChangeEntry.Rpei.SyncOutcomes.FirstOrDefault(o =>
                                        o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow
                                        && o.IsChildOutcome);
                                    if (attrFlowChild != null)
                                        attrFlowChild.DetailCount = existingChangeEntry.Rpei.AttributeFlowCount;
                                }
                            }
                        }
                    }
                    else
                    {
                        // No existing entry - create new one (reference-only change scenario)
                        // Use AttributeFlow since this is just attribute changes on an existing MVO
                        _pendingMvoChanges.Add((mvo, refAddedAttributes, refRemovedAttributesList, ObjectChangeType.AttributeFlow, rpei, null, null, null));
                    }
                }

                // Apply the reference attribute changes to the MVO
                ApplyPendingMetaverseObjectAttributeChanges(mvo);

                // Queue MVO for update if not already pending creation (new MVOs will be created with all attributes)
                if (mvo.Id != Guid.Empty)
                {
                    QueueMvoForUpdate(mvo);
                }

                // Queue for export evaluation: the references this pass added, then those it removed, exactly as the
                // first pass queues its other changes. Only the members that changed are staged (#2832); a Create
                // still provisions the whole set (SyncEngine.ComputeAttributeValueChanges), and a member missing from
                // the target is repaired by drift detection, not re-asserted as a side effect of another change.
                var changedRefAttributes = ChangedReferenceValues(refAddedAttributes, refRemovedAttributesList);
                if (changedRefAttributes.Count > 0)
                {
                    MergeOrAddPendingExportEvaluation(mvo, changedRefAttributes, refRemovedAttributes);
                }
            }
            else if (mvo.Id != Guid.Empty && RequiresWriteWithoutStagedChanges(mvo))
            {
                // A reference this pass re-flowed unchanged but took the provenance of (#1292). The scalar pass has
                // already decided whether to write the object, without knowing about it (#2831).
                QueueMvoForUpdate(mvo);
            }
        }

        Log.Verbose("ProcessDeferredReferenceAttributes: Processed {Count} CSOs, {Changes} total reference changes, " +
            "{UnresolvedCount} CSOs have unresolved cross-page references",
            _pendingReferenceAttributeProcessing.Count, totalChanges, _unresolvedCrossPageReferences.Count);

        _pendingReferenceAttributeProcessing.Clear();
        span.SetSuccess();

        return totalChanges;
    }

    /// <summary>
    /// The reference values a reference pass queues for export evaluation: those it added, then those it removed, each
    /// naming an object (the navigation, or the scalar foreign key where the navigation is not loaded). Only what changed
    /// (#2832): queuing every reference the Metaverse Object holds made export staging re-assert a group's whole
    /// membership whenever one member changed, re-adding a member removed from the target by hand even with Enforce
    /// State off, and loading the target group whole to filter that re-assertion.
    /// </summary>
    private static List<MetaverseObjectAttributeValue> ChangedReferenceValues(
        IEnumerable<MetaverseObjectAttributeValue> added,
        IEnumerable<MetaverseObjectAttributeValue> removed) =>
        added.Concat(removed)
            .Where(av => av.ReferenceValue != null || av.ReferenceValueId.HasValue)
            .ToList();

    /// <summary>
    /// Resolves cross-page reference attributes after all pages have been processed.
    /// During page processing, some CSO reference attributes cannot be resolved because the
    /// referenced CSO is on a different page and its MVO either doesn't exist yet (future page)
    /// or has been discarded from the working set (previous page).
    /// After all pages, all MVOs exist in the database. This method reloads the CSOs with
    /// unresolved references and re-processes their reference attributes.
    /// </summary>
    /// <param name="activeSyncRules">The active Synchronisation Rules for this Connected System (already loaded by the caller).</param>
    protected async Task ResolveCrossPageReferencesAsync(List<SyncRule> activeSyncRules)
    {
        if (_unresolvedCrossPageReferences.Count == 0)
        {
            LogUnresolvableReferenceSummary();
            return;
        }

        using var span = Diagnostics.Sync.StartSpan("ResolveCrossPageReferences");
        span.SetTag("csoCount", _unresolvedCrossPageReferences.Count);

        var totalCrossPagesToResolve = _unresolvedCrossPageReferences.Count;
        CrossPageReferenceObjectCount = totalCrossPagesToResolve;

        // The step counts its own work in reference values while it runs (below); the run's figures are objects, so they
        // are put back when it finishes and the run's completion message counts objects, not reference values.
        var runObjectsToProcess = _activity.ObjectsToProcess;
        var runObjectsProcessed = _activity.ObjectsProcessed;
        var totalReferenceValuesToResolve = _unresolvedCrossPageReferences.Sum(x => (long)x.ReferenceValueCount);
        span.SetTag("referenceValueCount", totalReferenceValuesToResolve);
        Log.Information("ResolveCrossPageReferences: Resolving cross-page references for {Count} CSOs holding {ReferenceValueCount} reference values",
            totalCrossPagesToResolve, totalReferenceValuesToResolve);

        // Memory snapshot at phase entry — cross-page resolution reloads CSO graphs with deep
        // includes, rebuilds outcome trees, and re-evaluates exports, so its memory footprint
        // is distinctive from the main sync loop. The matching snapshot at phase exit lets us
        // size the headroom it takes at a glance; combined with docker stats externally this
        // short-circuits future memory investigations into this phase.
        var managedBytesAtStart = GC.GetTotalMemory(forceFullCollection: false);
        var workingSetBytesAtStart = Environment.WorkingSet;
        Log.Information("ResolveCrossPageReferences: Memory at phase entry — Managed: {ManagedMb:F1} MB, WorkingSet: {WorkingSetMb:F1} MB",
            managedBytesAtStart / (1024.0 * 1024.0),
            workingSetBytesAtStart / (1024.0 * 1024.0));

        // The counting window moves to this step's own work. It follows the page loop, whose totals
        // would otherwise still be showing: the step would report itself complete the moment it
        // started, for however long it actually took.
        //
        // The step's work is its reference values, not its objects (#2492): it re-flows every mapped reference value
        // of each object, so a 750,000-member group is 750,000 units and a 3-member group is 3. Counting objects
        // made each count as one, and the time remaining read a fraction of the truth. An object whose references
        // were all withdrawn since it was deferred still costs a reload, so it counts as one.
        var progressUnits = _unresolvedCrossPageReferences.Select(x => Math.Max(x.ReferenceValueCount, 1)).ToList();
        _activity.ObjectsToProcess = (int)Math.Min(progressUnits.Sum(u => (long)u), int.MaxValue);
        _activity.ObjectsProcessed = 0;

        await _phases.EnterAsync(RunPhaseKeys.SyncResolveCrossPageReferences);

        // Build a lookup of CSO ID → existing RPEI for CSOs that need cross-page resolution.
        // These RPEIs were created during initial page processing (e.g., Projected, Joined) and
        // were persisted to the database *and* cleared from _activity.RunProfileExecutionItems by
        // each per-page FlushHistoryAsync, so the lookup has to come from the database — reading
        // from the in-memory collection would produce an empty lookup and cause cross-page
        // resolution to create duplicate AttributeFlow RPEIs instead of merging into existing ones.
        // Single-round-trip fetch: RPEIs + SyncOutcomes + RPEI→MvoChange ids via NpgsqlBatch.
        // The MvoChange ids let cross-page Attribute Flows be persisted as children of the
        // already-existing parent MvoChange (enforced by the unique-per-RPEI index on
        // MetaverseObjectChanges).
        var unresolvedCsoIds = _unresolvedCrossPageReferences.Select(x => x.CsoId).ToHashSet();
        var rpeiLoadStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var crossPageMergeRpeis = await _syncRepo.GetRpeisWithMvoChangeIdsForCrossPageMergeAsync(
            _activity.Id, unresolvedCsoIds);
        rpeiLoadStopwatch.Stop();
        var existingRpeisByCsoId = crossPageMergeRpeis.ToDictionary(x => x.Rpei.ConnectedSystemObjectId!.Value);
        var mvoChangeIdCount = crossPageMergeRpeis.Count(x => x.ExistingMvoChangeId.HasValue);
        Log.Information(
            "ResolveCrossPageReferences: Loaded {RpeiCount} existing RPEIs ({MvoChangeCount} with MvoChange ids) for {CsoCount} cross-page CSOs from database in {ElapsedMs} ms (lookup hit rate {HitRate:P0})",
            crossPageMergeRpeis.Count, mvoChangeIdCount, unresolvedCsoIds.Count, rpeiLoadStopwatch.ElapsedMilliseconds,
            unresolvedCsoIds.Count > 0 ? (double)crossPageMergeRpeis.Count / unresolvedCsoIds.Count : 1.0);

        // Clear the change tracker to prevent performance degradation.
        // After processing all pages, the change tracker accumulates thousands of tracked entities
        // (MVOs, CSOs, attribute values, etc.). This causes EF Core's identity resolution to become
        // extremely slow when loading the cross-page reference CSOs with deep Include chains.
        //
        // The Activity's in-memory RPEI collection is also defensively cleared. In production it's
        // already empty (per-page raw-SQL flushes clear it); in test environments using the EF
        // fallback path it may still hold stragglers.
        var rpeiCountBeforeClear = _activity.RunProfileExecutionItems.Count;
        _activity.RunProfileExecutionItems.Clear();
        ClearPageTrackingState();
        Log.Debug("ResolveCrossPageReferences: Cleared change tracker, page identity map and {RpeiCount} in-memory RPEIs from activity",
            rpeiCountBeforeClear);

        // Change detection stays off for the whole resolution, restored after its final tracker clear (#2598). Each
        // batch reloads Connected System Objects tracked with their Metaverse Objects untracked, so a detection pass
        // would attach those objects as Modified through cso.MetaverseObject; and with detection on, a save walks every
        // tracked navigation and collides on the shared Metaverse Attribute and Type instances the reload brings in.
        // An EF save in the resolution therefore writes only what is explicitly marked (Entry().State).
        _syncRepo.SetAutoDetectChangesEnabled(false);

        try
        {
            // Build Synchronisation Rule lookup (keyed by ID) for O(1) access
            var requiredSyncRuleIds = _unresolvedCrossPageReferences
                .SelectMany(x => x.SyncRuleIds)
                .Distinct()
                .ToHashSet();
            var syncRulesById = activeSyncRules
                .Where(sr => requiredSyncRuleIds.Contains(sr.Id))
                .ToDictionary(sr => sr.Id);

            // Process in batches to avoid loading too many CSOs at once: at most a page of objects, and at most the value
            // budget's worth of reference values (#2492), so a batch holding several very large groups does not hold all
            // of them in memory together. A group larger than the budget gets a batch of its own.
            var pageSize = await _syncServer.GetSyncPageSizeAsync();
            var batchPlan = ValueBudgetedBatchPlanner.Plan(
                _unresolvedCrossPageReferences.Select(x => x.ReferenceValueCount).ToList(),
                pageSize, ValueBudgetedBatchPlanner.DefaultValueBudget);
            var totalBatches = batchPlan.Count;

            var resolvedCount = 0;
            var updatedExistingRpeis = new List<ActivityRunProfileExecutionItem>();

            // Collect IDs of removed MVO attribute values for explicit raw SQL deletion, each batch's in its own
            // transaction (#3085). When ClearChangeTracker() runs between batches, EF loses knowledge of attribute values
            // removed from MVO.AttributeValues collections (ApplyPendingAttributeChanges). Without this,
            // the removed rows persist in the database and member removals are never exported.
            var removedMvoAttributeValueIds = new List<Guid>();
            var removedMvoAttributeValueCount = 0;

            for (var batchIndex = 0; batchIndex < totalBatches; batchIndex++)
            {
                var (batchStart, batchCount) = batchPlan[batchIndex];
                var batch = _unresolvedCrossPageReferences.GetRange(batchStart, batchCount);

                // The counters carry the reference values; the message names the objects, which the counters no longer do.
                _activity.ObjectsProcessed = resolvedCount;
                await _syncRepo.UpdateActivityMessageAsync(_activity,
                    ActivityMessage.Create(nameof(ActivityMessages.ProgressLoadingBatch), ActivityMessage.Plain(batchIndex + 1), ActivityMessage.Plain(totalBatches), totalCrossPagesToResolve));

                // Reload CSOs from DB — now all MVOs exist, so ReferenceValue.MetaverseObject will be populated
                var csoIds = batch.Select(x => x.CsoId).ToList();
                List<ConnectedSystemObject> reloadedCsos;
                using (Diagnostics.Sync.StartSpan("ReloadCsosForCrossPageReferences").SetTag("count", csoIds.Count))
                {
                    reloadedCsos = await _syncRepo.GetConnectedSystemObjectsForReferenceResolutionAsync(csoIds);
                }

                // Resolve every reloaded CSO's MetaverseObject navigation through the page identity map (#1612):
                // this batch's own reload is itself a fresh database round trip, so a CSO whose MVO this batch
                // also touches elsewhere (or a later batch after ClearChangeTracker) must land on one canonical
                // instance, not a distinct one per reload.
                _mvoIdentityMap.Seed(reloadedCsos);

                // Index reloaded CSOs by ID for O(1) lookup
                var csosById = reloadedCsos.ToDictionary(c => c.Id);

                foreach (var (csoId, syncRuleIds, _) in batch)
                {
                    if (!csosById.TryGetValue(csoId, out var cso) || cso.MetaverseObject == null)
                    {
                        Log.Warning("ResolveCrossPageReferences: CSO {CsoId} not found or not joined after reload, skipping",
                            csoId);
                        continue;
                    }

                    var mvo = cso.MetaverseObject;

                    // Resolve the Synchronisation Rules for this CSO
                    var applicableSyncRules = syncRuleIds
                        .Where(id => syncRulesById.ContainsKey(id))
                        .Select(id => syncRulesById[id])
                        .ToList();

                    var beforeAdditions = mvo.PendingAttributeValueAdditions.Count;
                    var beforeRemovals = mvo.PendingAttributeValueRemovals.Count;

                    // Process ONLY reference attributes. Nothing later in the run can resolve a reference still unresolved here,
                    // so isFinalReferencePass: true lets the object's removals and provenance proceed without it.
                    foreach (var syncRule in applicableSyncRules)
                    {
                        ProcessInboundAttributeFlow(cso, syncRule, skipReferenceAttributes: false, onlyReferenceAttributes: true, isFinalReferencePass: true);
                    }

                    var mappedRefAttributeIds = GetMappedReferenceAttributeIds(applicableSyncRules);
                    var stillUnresolvedCount = cso.AttributeValues.Count(av => mappedRefAttributeIds.Contains(av.AttributeId) && IsUnresolvedReference(av));
                    if (stillUnresolvedCount > 0)
                        RecordUnresolvableReferences(cso.Id, stillUnresolvedCount);

                    var additionsCount = mvo.PendingAttributeValueAdditions.Count - beforeAdditions;
                    var removalsCount = mvo.PendingAttributeValueRemovals.Count - beforeRemovals;

                    if (additionsCount > 0 || removalsCount > 0)
                    {
                        Log.Debug("ResolveCrossPageReferences: CSO {CsoId} resolved {Adds} reference additions, {Removes} removals",
                            csoId, additionsCount, removalsCount);

                        // Capture changes before applying (they get cleared by ApplyPendingMetaverseObjectAttributeChanges)
                        var refAddedAttributes = mvo.PendingAttributeValueAdditions.ToList();
                        var refRemovedAttributesList = mvo.PendingAttributeValueRemovals.ToList();
                        var refRemovedAttributes = refRemovedAttributesList.Count > 0
                            ? refRemovedAttributesList.ToHashSet()
                            : (HashSet<MetaverseObjectAttributeValue>?)null;

                        // Collect IDs of removed attribute values for explicit deletion after
                        // ClearChangeTracker (which loses EF's collection-removal knowledge).
                        foreach (var removed in refRemovedAttributesList)
                        {
                            if (removed.Id != Guid.Empty)
                                removedMvoAttributeValueIds.Add(removed.Id);
                        }

                        // Merge into existing RPEI if one was created during initial page processing
                        // (e.g., Projected or Joined). This prevents duplicate RPEIs for the same CSO
                        // which would inflate TotalAttributeFlows counts and show duplicate rows in the UI.
                        // existingMvoChangeId is set only on the merge branch — it's the id of the
                        // already-persisted MetaverseObjectChange for this RPEI, needed so the cross-page
                        // attribute additions are written as children of that row rather than a new one.
                        ActivityRunProfileExecutionItem rpei;
                        Guid? existingMvoChangeId = null;
                        if (existingRpeisByCsoId.TryGetValue(csoId, out var existingMergeRpei))
                        {
                            rpei = existingMergeRpei.Rpei;
                            existingMvoChangeId = existingMergeRpei.ExistingMvoChangeId;
                            rpei.AttributeFlowCount = (rpei.AttributeFlowCount ?? 0) + additionsCount + removalsCount;

                            // Update outcome tree: add or update the AttributeFlow child node
                            if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed
                                && rpei.ObjectChangeType is ObjectChangeType.Projected or ObjectChangeType.Joined)
                            {
                                // This RPEI was read back from the database, so its outcomes carry the FK and
                                // not the navigation property (AsNoTracking + Include(SyncOutcomes) loads the
                                // list but not the per-node parent navigation). IsChildOutcome reads whichever
                                // link is populated, so the same lookup is correct on either shape.
                                var attrFlowChild = rpei.SyncOutcomes.FirstOrDefault(o =>
                                    o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow
                                    && o.IsChildOutcome);
                                if (attrFlowChild != null)
                                    attrFlowChild.DetailCount = rpei.AttributeFlowCount;
                                else
                                {
                                    // No child yet (e.g., initial projection had no scalar attribute changes).
                                    // Add an AttributeFlow child under the root Projected/Joined outcome.
                                    var rootOutcome = rpei.SyncOutcomes.FirstOrDefault(o => !o.IsChildOutcome);
                                    if (rootOutcome != null)
                                    {
                                        SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome,
                                            ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow,
                                            targetEntityDescription: mvo.NameOrId,
                                            detailCount: rpei.AttributeFlowCount);
                                    }
                                }
                            }

                            // Rebuild OutcomeSummary to reflect the updated Attribute Flow count
                            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                            {
                                SyncOutcomeBuilder.BuildOutcomeSummary(rpei);
                                _mvoIdToRpei[mvo.Id] = rpei;
                            }

                            // Track for batch database update (already persisted, needs AttributeFlowCount
                            // and OutcomeSummary updated). Do NOT re-add to _activity.RunProfileExecutionItems
                            // as that would cause FlushHistoryAsync to INSERT a duplicate row.
                            updatedExistingRpeis.Add(rpei);

                            // Re-add to the activity's in-memory collection for test environments where
                            // RPEIs are not persisted to a real database (EF fallback path keeps RPEIs
                            // in memory for assertions). In production, FlushHistoryAsync will skip these
                            // because they are handled by the separate bulk update below.
                            if (!_hasRawSqlSupport)
                                _activity.RunProfileExecutionItems.Add(rpei);

                            Log.Debug("ResolveCrossPageReferences: Merged reference Attribute Flow into existing {ChangeType} RPEI for CSO {CsoId}",
                                rpei.ObjectChangeType, csoId);
                        }
                        else
                        {
                            // No existing RPEI (uncommon — only if the CSO had no scalar attribute changes
                            // during initial page processing). Create a new reference-only RPEI.
                            rpei = _activity.PrepareRunProfileExecutionItem();
                            rpei.ConnectedSystemObject = cso;
                            rpei.ConnectedSystemObjectId = cso.Id;
                            rpei.ObjectChangeType = ObjectChangeType.AttributeFlow;
                            rpei.AttributeFlowCount = additionsCount + removalsCount;
                            _activity.RunProfileExecutionItems.Add(rpei);

                            // Build outcome for the new reference-only RPEI
                            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                            {
                                SyncOutcomeBuilder.AddRootOutcome(rpei,
                                    ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow,
                                    detailCount: additionsCount + removalsCount);

                                _mvoIdToRpei[mvo.Id] = rpei;
                            }
                        }

                        // Track MVO changes for change tracking. When merging into an existing
                        // RPEI, carry the existing MvoChange id so the flush writes attribute
                        // children under the existing parent rather than attempting to create a
                        // new parent row (which would violate the unique-per-RPEI constraint).
                        _pendingMvoChanges.Add((mvo, refAddedAttributes, refRemovedAttributesList,
                            ObjectChangeType.AttributeFlow, rpei, existingMvoChangeId, null, null));

                        // Apply changes to MVO
                        ApplyPendingMetaverseObjectAttributeChanges(mvo);

                        // Queue for persistence and export evaluation
                        QueueMvoForUpdate(mvo);

                        // Only the references this step changed (#2832), as on the page; see ProcessDeferredReferenceAttributes.
                        var changedRefAttributes = ChangedReferenceValues(refAddedAttributes, refRemovedAttributesList);

                        if (changedRefAttributes.Count > 0)
                        {
                            MergeOrAddPendingExportEvaluation(mvo, changedRefAttributes, refRemovedAttributes);
                        }
                    }
                    else if (RequiresWriteWithoutStagedChanges(mvo))
                    {
                        // A reference that resolved here to the object already named, whose provenance this pass took over
                        // (#1292). Nothing was staged, and the page this object came from was written before the reference
                        // could resolve, so only this write stores the stamp (#2831).
                        QueueMvoForUpdate(mvo);
                    }
                }

                // The target objects' existing Pending Exports are deliberately left in place for the
                // re-evaluation below. The per-object staging path finds each one itself (a lean lookup
                // since #986) and decides what it means: an unsent Create is rebuilt as a Create carrying
                // the resolved references, an exported one has the changes appended, a pending Update is
                // merged. This pass once batch-deleted them first, to dodge that lookup, which made every
                // Pending Provisioning object look like one whose Create had already been sent: the
                // re-evaluation then staged an Update for an object that did not exist yet (Scenario 008).

                for (var unitIndex = batchStart; unitIndex < batchStart + batchCount; unitIndex++)
                    resolvedCount += progressUnits[unitIndex];

                _activity.ObjectsProcessed = resolvedCount;
                await _syncRepo.UpdateActivityMessageAsync(_activity, ActivityMessage.Create(nameof(ActivityMessages.ProgressSavingChanges)));

                // Flush RPEIs FIRST to prevent DetectChanges() from discovering them during
                // subsequent SaveChangesAsync calls (same pattern as per-page processing).
                // NOTE: This only inserts NEW RPEIs. Existing RPEIs (merged from initial page
                // processing) are updated separately below. Nothing is queued for the MVO change records yet: this batch's
                // are created below, and the last flush wrote every earlier one.
                await FlushHistoryAsync();

                // Batch-update existing RPEIs whose AttributeFlowCount and OutcomeSummary changed
                // due to cross-page reference resolution merging. These RPEIs were already persisted
                // during initial page processing; we update them in-place rather than inserting duplicates.
                if (updatedExistingRpeis.Count > 0)
                {
                    // Collect any new sync outcome nodes added during merge (e.g., AttributeFlow child)
                    var newOutcomes = updatedExistingRpeis
                        .SelectMany(r => r.SyncOutcomes)
                        .Where(o => o.Id == Guid.Empty)
                        .ToList();
                    foreach (var outcome in newOutcomes)
                    {
                        if (outcome.Id == Guid.Empty)
                            outcome.Id = TimeOrderedIds.New();
                    }

                    await _syncRepo.BulkUpdateRpeiOutcomesAsync(updatedExistingRpeis, newOutcomes);

                    // Accumulate stats ONLY for newly added outcome nodes (not the full RPEIs, which
                    // were already counted during initial page flush). New outcomes can occur when the
                    // initial RPEI had no AttributeFlow child (Detailed mode) and cross-page resolution
                    // adds one. In the common case, no new outcomes are added (just DetailCount updated).
                    if (_hasRawSqlSupport && newOutcomes.Count > 0)
                    {
                        _activity.TotalAttributeFlows += newOutcomes.Count(o =>
                            o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow);
                    }

                    Log.Debug("ResolveCrossPageReferences: Updated {Count} existing RPEIs with merged reference Attribute Flows",
                        updatedExistingRpeis.Count);
                    updatedExistingRpeis.Clear();
                }

                // The batch's state in one transaction (#3085), so a run that stops part-way leaves none of it behind. The
                // Metaverse Objects are written before the Pending Exports that carry their references, and the
                // re-evaluation replaces each object's queued export (deleting the old row, writing the new one): while each
                // step committed on its own, a stop between them left a provisioned object with no export, or with one
                // missing the references, and the next run found the references already flowed and staged nothing.
                await WriteInOneTransactionAsync(async () =>
                {
                    await PersistPendingMetaverseObjectsAsync();

                    // The reference values this batch removed, now its objects are written (see the collection above).
                    if (removedMvoAttributeValueIds.Count > 0)
                    {
                        await _syncRepo.DeleteMetaverseObjectAttributeValuesByIdsAsync(removedMvoAttributeValueIds);
                        Log.Debug("ResolveCrossPageReferences: Explicitly deleted {Count} removed MVO attribute values via raw SQL",
                            removedMvoAttributeValueIds.Count);
                        removedMvoAttributeValueCount += removedMvoAttributeValueIds.Count;
                        removedMvoAttributeValueIds.Clear();
                    }

                    // Unique Value Generation (#242, Phase 2 work package G): defensive, matching the per-page
                    // flush sequence, deletions before commit (#242 Scenario 023 bug fix). In practice always a
                    // no-op here: this pass is reference-attributes-only (onlyReferenceAttributes: true), and a
                    // generated mapping never targets a Reference attribute, so nothing this pass resolves or
                    // reconciles ever has anything queued to commit or delete.
                    await FlushGeneratedValueAssignmentDeletionsAsync();
                    await CommitGeneratedValueAssignmentsAsync();

                    await CreatePendingMvoChangeObjectsAsync(activeSyncRules);
                    await EvaluateQueuedDriftAsync();

                    // Every object this batch re-evaluates replaces the Pending Export the page loop staged for it. Inside
                    // a Pending Export batch those replaced rows are deleted in one statement rather than one round trip
                    // and two change-tracker passes each, which was about half the step's time (#2492). The flush runs
                    // before FlushPendingExportOperationsAsync inserts the replacements; a failed evaluation abandons the
                    // batch instead, since deleting rows whose replacements were never staged would lose their changes.
                    var pendingExportBatchFlushed = false;
                    _syncRepo.BeginPendingExportBatch();
                    try
                    {
                        await EvaluatePendingExportsAsync(prefetchPendingExports: true);
                        await _syncRepo.FlushPendingExportBatchAsync();
                        pendingExportBatchFlushed = true;
                    }
                    finally
                    {
                        if (!pendingExportBatchFlushed)
                            _syncRepo.AbandonPendingExportBatch();
                    }

                    await FlushPendingExportOperationsAsync();
                });

                // Record any RPEIs generated during the flush sequence, and the batch's MVO change records, once the batch's
                // state has committed (the history writer refuses to run while the run's repository holds a transaction),
                // before clearing the change tracker
                await FlushHistoryAsync();

                // Update activity progress
                await _syncRepo.UpdateActivityAsync(_activity);

                // Clear the change tracker (and the page identity map, #1612) between batches to prevent entity
                // tracking conflicts. Each batch loads CSOs, MVOs, MetaverseObjectType, MetaverseAttribute, and
                // other entities into the tracker. Without clearing, subsequent batches encounter identity
                // conflicts when the same shared entities (e.g., MetaverseObjectType) are loaded again.
                // All batch data has been fully persisted above, so clearing is safe.
                // The Activity entity will be re-attached by UpdateActivityAsync's detached handling.
                if (batchIndex < totalBatches - 1)
                    ClearPageTrackingState();
            }

            if (removedMvoAttributeValueCount > 0)
                Log.Information("ResolveCrossPageReferences: Explicitly deleted {Count} removed MVO attribute values via raw SQL",
                    removedMvoAttributeValueCount);

            Log.Information("ResolveCrossPageReferences: Completed cross-page reference resolution for {Count} CSOs",
                totalCrossPagesToResolve);

            // Memory snapshot at phase exit, with deltas against the entry snapshot.
            var managedBytesAtEnd = GC.GetTotalMemory(forceFullCollection: false);
            var workingSetBytesAtEnd = Environment.WorkingSet;
            Log.Information("ResolveCrossPageReferences: Memory at phase exit — Managed: {ManagedMb:F1} MB (Δ {ManagedDeltaMb:+0.0;-0.0;0.0} MB), WorkingSet: {WorkingSetMb:F1} MB (Δ {WorkingSetDeltaMb:+0.0;-0.0;0.0} MB)",
                managedBytesAtEnd / (1024.0 * 1024.0),
                (managedBytesAtEnd - managedBytesAtStart) / (1024.0 * 1024.0),
                workingSetBytesAtEnd / (1024.0 * 1024.0),
                (workingSetBytesAtEnd - workingSetBytesAtStart) / (1024.0 * 1024.0));

            _unresolvedCrossPageReferences.Clear();
            _activity.ObjectsToProcess = runObjectsToProcess;
            _activity.ObjectsProcessed = runObjectsProcessed;
        }
        finally
        {
            // Clear the change tracker (and the page identity map, #1612) after cross-page resolution completes.
            // The tracker contains entities loaded by the cross-page CSO query with deep Include chains
            // that bring in MetaverseAttribute and MetaverseObjectType instances. Multiple MVOs sharing
            // the same type/attributes create separate in-memory instances that conflict when any
            // subsequent SaveChangesAsync triggers DetectChanges. Clearing removes all tracked entities
            // so the caller's next SaveChangesAsync starts with a clean tracker.
            // The Activity entity will be re-attached by UpdateActivityAsync's detached entity handling. In a finally
            // (#2598): a failed batch also leaves Connected System Objects tracked over untracked Metaverse Objects, which
            // must be gone before change detection comes back on.
            ClearPageTrackingState();
            _syncRepo.SetAutoDetectChangesEnabled(true);
        }

        LogUnresolvableReferenceSummary();

        span.SetSuccess();
    }

    /// <summary>
    /// The Connected System attributes the Synchronisation Rules map to a reference-type Metaverse attribute: the only
    /// reference values whose resolution matters to the run.
    /// </summary>
    private static HashSet<int> GetMappedReferenceAttributeIds(IEnumerable<SyncRule> syncRules) => syncRules
        .SelectMany(sr => sr.AttributeFlowRules)
        .Where(afr => afr.TargetMetaverseAttribute?.Type == AttributeDataType.Reference)
        .SelectMany(afr => afr.Sources)
        .Where(s => s.ConnectedSystemAttributeId.HasValue)
        .Select(s => s.ConnectedSystemAttributeId!.Value)
        .ToHashSet();

    /// <summary>
    /// Whether a reference value points at an object not joined to a Metaverse Object. The referenced object's join state
    /// comes from <see cref="ConnectedSystemObjectAttributeValue.ResolvedReferenceMetaverseObjectId"/> (direct SQL), falling
    /// back to the navigation for in-memory tests.
    /// </summary>
    private static bool IsUnresolvedReference(ConnectedSystemObjectAttributeValue av) =>
        av.ReferenceValueId.HasValue &&
        !av.ResolvedReferenceMetaverseObjectId.HasValue &&
        (av.ReferenceValue == null || av.ReferenceValue.MetaverseObject == null);

    /// <summary>
    /// Whether an unresolved reference is final for this run: the referenced object's type has been walked to the end and
    /// the object existed before the run began, so it has already been processed (or was not due) and nothing later in
    /// the run can join it. Such a reference flows nothing, and must neither hold back the referencing object's removals
    /// nor send it to the cross-page reference step. An object created around the run's start could still be handed out
    /// by the closing sweep, so it is not final.
    /// </summary>
    private bool CannotResolveThisRun(ConnectedSystemObjectAttributeValue av)
    {
        if (_csoPager == null)
            return false;

        var typeId = av.ResolvedReferenceTypeId ?? av.ReferenceValue?.TypeId;
        var created = av.ResolvedReferenceCreated ?? av.ReferenceValue?.Created;
        return typeId.HasValue && created.HasValue && created.Value < _csoPager.CreatedFloor && _csoPager.HasFinishedWalking(typeId.Value);
    }

    private void RecordUnresolvableReferences(Guid csoId, int referenceValueCount)
    {
        UnresolvableReferenceValueCount += referenceValueCount;
        _unresolvableReferenceObjectIds.Add(csoId);
    }

    /// <summary>
    /// One line per run for the references that could not flow, in place of a warning per reference: in a directory they
    /// are routine (a group's member out of every Synchronisation Rule's scope, or a contact no rule projects or joins).
    /// </summary>
    private void LogUnresolvableReferenceSummary()
    {
        if (UnresolvableReferenceValueCount == 0)
            return;

        Log.Information("Synchronisation: {ReferenceValueCount} reference values on {ObjectCount} objects point at objects not " +
            "joined to a Metaverse Object (out of scope, or of a type no Synchronisation Rule projects or joins), so they did not flow",
            UnresolvableReferenceValueCount, _unresolvableReferenceObjectIds.Count);
    }

    /// <summary>
    /// Batch evaluates export rules for all MVOs that changed during the current page.
    /// Must be called after PersistPendingMetaverseObjectsAsync so MVOs have valid IDs for Pending Export FKs.
    /// Skips MVOs that are queued for immediate deletion (0-grace-period) because
    /// FlushPendingMvoDeletionsAsync will create the correct Delete exports via EvaluateMvoDeletionAsync.
    /// Creating Update exports for recalled attributes on a doomed MVO is spurious and can produce
    /// invalid attribute values (e.g., empty DN from expression evaluation against recalled attributes).
    /// </summary>
    /// <param name="prefetchPendingExports">The caller has opened a Pending Export batch (the cross-page reference step,
    /// #2492): load the Pending Exports of every target object this evaluation will look up in one query, rather than
    /// one round trip per object (twice for an object still being provisioned).</param>
    protected async Task EvaluatePendingExportsAsync(bool prefetchPendingExports = false)
    {
        if (_pendingExportEvaluations.Count == 0)
            return;

        using var span = Diagnostics.Sync.StartSpan("EvaluatePendingExports");
        span.SetTag("count", _pendingExportEvaluations.Count);

        // Refresh the per-page portion of the export evaluation cache for only this page's MVOs.
        // This loads target CSOs and their attribute values for no-net-change detection, scoped to
        // just the MVOs being evaluated — avoiding the previous approach of loading ALL target CSOs
        // upfront which consumed multiple GB at 100K+ objects. A target group's member attribute is
        // loaded only for the members this page's changes add or remove (#2832).
        if (_exportEvaluationCache != null)
        {
            var evaluationsForCache = _pendingExportEvaluations
                .Select(x => (x.Mvo, (IReadOnlyCollection<MetaverseObjectAttributeValue>)x.ChangedAttributes))
                .ToList();
            await _syncServer.RefreshExportEvaluationCacheForEvaluationsAsync(_exportEvaluationCache, evaluationsForCache);

            if (prefetchPendingExports)
            {
                var targetCsoIds = _pendingExportEvaluations
                    .Select(x => x.Mvo.Id)
                    .Where(id => id != Guid.Empty)
                    .Distinct()
                    .SelectMany(mvoId => _exportEvaluationCache.TargetSystemIds
                        .Select(systemId => _exportEvaluationCache.CsoLookup.GetValueOrDefault((mvoId, systemId))))
                    .Where(cso => cso != null && cso.Id != Guid.Empty)
                    .Select(cso => cso!.Id)
                    .ToList();
                using (Diagnostics.Sync.StartSpan("PrefetchPendingExportsForBatch").SetTag("csoCount", targetCsoIds.Count))
                {
                    await _syncRepo.PrefetchPendingExportsForBatchAsync(targetCsoIds);
                }
            }
        }

        // Build a set of MVO IDs pending immediate deletion.
        // These MVOs will get Delete exports in FlushPendingMvoDeletionsAsync,
        // so creating Update exports here would be spurious.
        var pendingDeletionMvoIds = _pendingMvoDeletions.Count > 0
            ? _pendingMvoDeletions.Select(m => m.Mvo.Id).ToHashSet()
            : null;

        // Prefetch export-matching candidates for the page's eligible MVOs in one batch per Object
        // Matching Rule group, instead of the one-database-round-trip-per-object cost export matching
        // otherwise pays for every provisioning verdict below. A Metaverse Object pending immediate
        // deletion is excluded: FlushPendingMvoDeletionsAsync creates its Delete export separately, so it
        // is never evaluated here and would only waste prefetch effort.
        if (_exportEvaluationCache != null)
        {
            var mvosForPrefetch = _pendingExportEvaluations
                .Select(x => x.Mvo)
                .Where(mvo => mvo.Id != Guid.Empty)
                .Where(mvo => pendingDeletionMvoIds == null || !pendingDeletionMvoIds.Contains(mvo.Id))
                .DistinctBy(mvo => mvo.Id)
                .ToList();

            await _syncServer.PrefetchExportMatchCandidatesForPageAsync(_exportEvaluationCache, mvosForPrefetch);
        }

        // Metaverse Objects pending immediate deletion are logged and counted up front, in a loop with no
        // guard: FlushPendingMvoDeletionsAsync creates their Delete exports separately, so evaluating them
        // here would be spurious.
        var skippedEvaluations = _pendingExportEvaluations
            .Where(x => pendingDeletionMvoIds != null && pendingDeletionMvoIds.Contains(x.Mvo.Id))
            .ToList();

        foreach (var (mvo, _, _) in skippedEvaluations)
        {
            Log.Debug("EvaluatePendingExportsAsync: Skipping export evaluation for MVO {MvoId}; " +
                "queued for immediate deletion, Delete exports will be created by FlushPendingMvoDeletionsAsync",
                mvo.Id);
        }

        var skippedCount = skippedEvaluations.Count;

        // Page-scoped export-matching candidates must never leak into any other evaluation path (recall,
        // cross-page reference pass, drift, deprovisioning, preview all look their candidates up themselves), so the
        // cache is cleared however the loop below ends, including on an unhandled exception.
        try
        {
            foreach (var (mvo, changedAttributes, removedAttributes) in _pendingExportEvaluations
                .Where(x => pendingDeletionMvoIds == null || !pendingDeletionMvoIds.Contains(x.Mvo.Id)))
            {
                using (Diagnostics.Sync.StartSpan("EvaluateSingleMvoExports")
                    .SetTag("mvoId", mvo.Id)
                    .SetTag("changedAttributeCount", changedAttributes.Count))
                {
                    await EvaluateOutboundExportsAsync(mvo, changedAttributes, removedAttributes);
                }
            }
        }
        finally
        {
            if (_exportEvaluationCache != null)
                _exportEvaluationCache.ExportMatchCandidates = null;
        }

        if (skippedCount > 0)
        {
            Log.Information("EvaluatePendingExportsAsync: Skipped {SkippedCount} MVO(s) pending immediate deletion", skippedCount);
        }

        Log.Verbose("EvaluatePendingExportsAsync: Evaluated exports for {Count} MVOs ({SkippedCount} skipped due to pending deletion)",
            _pendingExportEvaluations.Count, skippedCount);
        _pendingExportEvaluations.Clear();

        span.SetSuccess();
    }

    /// <summary>
    /// Names this synchronisation's Run Profile Execution Item on each Pending Export it just staged, so the
    /// export run that carries them out can say what caused it (#1223).
    /// </summary>
    /// <remarks>
    /// The two runs are separated by an Activity boundary and often by days, and nothing else spans it: the
    /// export's own item carries no <c>PendingExportId</c> (that column is populated only on a
    /// <see cref="ObjectChangeType.PendingExport"/>-type item), and the Pending Export row is deleted the moment
    /// the export succeeds, so a link derived afterwards could never resolve.
    ///
    /// The item's id is assigned here rather than read, because the page flush writes Pending Exports before it
    /// persists Run Profile Execution Items and it is the persistence that would otherwise assign one. Reading
    /// the id as it stands would store <see cref="Guid.Empty"/> on every export. Assigning early is safe: the
    /// flush only fills an id in where one is missing.
    /// </remarks>
    /// <param name="metaverseObjectId">The object being synchronised, which keys the per-object item map.</param>
    /// <param name="pendingExports">The exports staged for that object during this evaluation.</param>
    protected void StampQueueingItemOnPendingExports(Guid metaverseObjectId, List<PendingExport> pendingExports)
    {
        // Not every run records an item per object; those exports simply carry no queueing item, and the
        // causality chain ends at the Metaverse Object rather than walking on to the run that staged them.
        if (!_mvoIdToRpei.TryGetValue(metaverseObjectId, out var queueingItem))
            return;

        if (queueingItem.Id == Guid.Empty)
            queueingItem.Id = TimeOrderedIds.New();

        foreach (var pendingExport in pendingExports)
            pendingExport.RecordStager(queueingItem.Id);
    }

    /// <summary>
    /// Batch persists all provisioning CSOs and Pending Export creates, deletes, and updates collected during the current page.
    /// CSOs must be created before Pending Exports since Pending Exports reference CSOs by ID.
    /// This reduces database round trips from n writes to 4 writes (CSOs, creates, deletes, updates).
    /// Also cancels stale Delete Pending Exports for CSOs evaluated back in scope this page (#1018);
    /// that path can have work to do even when no Pending Export operations were staged, which is why
    /// the early return also considers the page-scoped scope-evaluation sets.
    /// </summary>
    protected async Task FlushPendingExportOperationsAsync()
    {
        if (_provisioningCsosToCreate.Count == 0 && _pendingExportsToCreate.Count == 0 &&
            _pendingExportsToDelete.Count == 0 && _pendingExportsToUpdate.Count == 0 &&
            _inScopeEvaluatedCsoIds.Count == 0 && _deprovisionedCsoIdsThisPage.Count == 0 &&
            _scopeExitQueueingStamps.Count == 0 && _exportRuleCoverageStarted.Count == 0 &&
            _provisionedAccountCoverageStarted.Count == 0 && _exportRuleCoverageEnded.Count == 0)
            return;

        // Unique Value Generation (#242, Phase 2 work package H) integrity guard: every marked change
        // ResolveExportGeneratedValuesAsync staged must already be resolved (it clears the marker on every
        // change it keeps, and removes any change - and empty non-Create Pending Export - it drops) before a
        // Pending Export reaches this batch. A leftover here means a code path flowed a generated export
        // mapping without resolving it, and persisting now would silently write a blank value: fail fast and
        // hard rather than corrupt data (Synchronisation Integrity).
        var leftoverExportGeneration = _pendingExportsToCreate.Concat(_pendingExportsToUpdate)
            .SelectMany(pe => pe.AttributeValueChanges, (pe, change) => (PendingExport: pe, Change: change))
            .FirstOrDefault(x => x.Change.PendingGeneration != null);
        if (leftoverExportGeneration.Change != null)
        {
            throw new InvalidOperationException(
                $"Pending Export attribute change {leftoverExportGeneration.Change.Id} for Connected System Object " +
                $"{leftoverExportGeneration.PendingExport.ConnectedSystemObjectId} still has an unresolved generated value marker for attribute " +
                $"{leftoverExportGeneration.Change.AttributeId}. A code path flowed a generated export mapping without resolving it before " +
                "persistence; persisting now would silently drop the value.");
        }

        using var span = Diagnostics.Sync.StartSpan("FlushPendingExportOperations");
        span.SetTag("csoCreateCount", _provisioningCsosToCreate.Count);
        span.SetTag("createCount", _pendingExportsToCreate.Count);
        span.SetTag("deleteCount", _pendingExportsToDelete.Count);
        span.SetTag("updateCount", _pendingExportsToUpdate.Count);

        // The coverage of an account the page is creating is written only if the account still is: a Create cancelled against
        // a persisted Delete removed it from the list, and its coverage goes with it.
        if (_provisionedAccountCoverageStarted.Count > 0)
        {
            var creatingCsoIds = _provisioningCsosToCreate.Select(cso => cso.Id).ToHashSet();
            _exportRuleCoverageStarted.AddRange(_provisionedAccountCoverageStarted.Where(coverage => creatingCsoIds.Contains(coverage.ConnectedSystemObjectId)));
            _provisionedAccountCoverageStarted.Clear();
        }

        // Batch create provisioning CSOs first (Pending Exports reference CSOs by ID)
        if (_provisioningCsosToCreate.Count > 0)
        {
            await _syncRepo.CreateConnectedSystemObjectsAsync(_provisioningCsosToCreate);

            // Create "Added" change records for provisioned CSOs.
            // Provisioning CSOs don't have dedicated RPEIs; resolve via MVO ID lookup.
            await _syncServer.CreateProvisioningCsoChangeRecordsAsync(_provisioningCsosToCreate, _mvoIdToRpei);

            Log.Verbose("FlushPendingExportOperationsAsync: Created {Count} provisioning CSOs in batch", _provisioningCsosToCreate.Count);

            // The objects just written are named as a lookup would name them now (provisioning writes nothing else a name
            // comes from), so later snapshots in this run need not ask (#2939). A snapshot lookup that found no target
            // object may have been for one just written here; the snapshots the rest of the page flush takes (deletion
            // cascades, reference recall, the unresolved-reference pass) must see it.
            foreach (var cso in _provisioningCsosToCreate.Where(cso => cso.MetaverseObjectId.HasValue))
                _snapshotReferenceNames.RecordFound(cso.MetaverseObjectId!.Value, cso.ConnectedSystemId, ExportChangeHistoryBuilder.GetCsoDisplayIdentifier(cso));
            _snapshotReferenceNames.ForgetMisses();
            _provisioningCsosToCreate.Clear();
        }

        // The coverage record (#2826), once every account it names exists
        if (_exportRuleCoverageStarted.Count > 0 || _exportRuleCoverageEnded.Count > 0)
        {
            await _syncRepo.AddExportRuleCoveragesAsync(_exportRuleCoverageStarted);
            await _syncRepo.DeleteExportRuleCoveragesAsync(_exportRuleCoverageEnded);
            Log.Debug("FlushPendingExportOperationsAsync: Recorded {Started} export rule coverage starts and {Ended} ends",
                _exportRuleCoverageStarted.Count, _exportRuleCoverageEnded.Count);
            _exportRuleCoverageStarted.Clear();
            _exportRuleCoverageEnded.Clear();
        }

        // Unique Value Generation (#242, Phase 2 work package H): commit this page's export-mode
        // generated assignments now the provisioning Connected System Objects above have real,
        // persisted rows (an assignment's foreign key needs one), before the Pending Exports carrying their
        // resolved values are persisted below. A no-op for a page with nothing to commit.
        await CommitExportGeneratedValueAssignmentsAsync();

        // Cancel stale Delete Pending Exports for CSOs whose (Metaverse Object, export rule) pair was
        // evaluated in scope during this page (#1018). Runs before the reconcile below so a stale
        // Delete from an earlier scope-out cannot suppress a freshly staged export for a returned object.
        await CancelStalePendingDeleteExportsAsync();

        // Pre-export reconciliation: detect deferred CREATE/UPDATE PEs whose CSOs already have
        // a DELETE PE persisted to the DB (created immediately by HandleOutboundDeprovisioningAsync
        // or EvaluateMvoDeletionAsync during the same page). Cancel contradictory pairs to avoid
        // exporting objects that would be immediately deleted.
        if (_pendingExportsToCreate.Count > 0)
        {
            await ReconcileDeferredExportsAgainstPersistedDeletesAsync();
        }

        // Batch create new Pending Exports (evaluated during export evaluation phase)
        if (_pendingExportsToCreate.Count > 0)
        {
            // Delete any existing PEs for the same CSOs to prevent unique constraint violations.
            // This can happen when drift detection creates a corrective PE for a CSO that already
            // has a PE from a previous sync step (e.g., forward sync PE not yet exported).
            var csoIdsWithNewPes = _pendingExportsToCreate
                .Where(pe => pe.ConnectedSystemObjectId.HasValue)
                .Select(pe => pe.ConnectedSystemObjectId!.Value)
                .Distinct()
                .ToList();
            if (csoIdsWithNewPes.Count > 0)
            {
                var deletedCount = await _syncRepo.DeletePendingExportsByConnectedSystemObjectIdsAsync(csoIdsWithNewPes);
                if (deletedCount > 0)
                {
                    Log.Information("FlushPendingExportOperationsAsync: Deleted {Count} existing Pending Exports to prevent duplicates before batch create",
                        deletedCount);
                }
            }

            await _syncRepo.CreatePendingExportsAsync(_pendingExportsToCreate);
            Log.Verbose("FlushPendingExportOperationsAsync: Created {Count} Pending Exports in batch", _pendingExportsToCreate.Count);
            _pendingExportsToCreate.Clear();
        }

        // Batch delete confirmed Pending Exports
        if (_pendingExportsToDelete.Count > 0)
        {
            await _syncRepo.DeletePendingExportsAsync(_pendingExportsToDelete);
            Log.Verbose("FlushPendingExportOperationsAsync: Deleted {Count} confirmed Pending Exports in batch", _pendingExportsToDelete.Count);
            _pendingExportsToDelete.Clear();
        }

        // Batch update Pending Exports that need error tracking
        if (_pendingExportsToUpdate.Count > 0)
        {
            await _syncRepo.UpdatePendingExportsAsync(_pendingExportsToUpdate);
            Log.Verbose("FlushPendingExportOperationsAsync: Updated {Count} Pending Exports in batch", _pendingExportsToUpdate.Count);
            _pendingExportsToUpdate.Clear();
        }

        // Name the item that queued each Delete a scope exit staged (#1223); see ReportScopeExitDeprovisioningAsync.
        if (_scopeExitQueueingStamps.Count > 0)
        {
            await _syncRepo.SetPendingExportQueueingItemsAsync(_scopeExitQueueingStamps.ToList());
            _scopeExitQueueingStamps.Clear();
        }

        span.SetSuccess();
    }

    /// <summary>
    /// Export scope review (issues #892 and #1925). Re-evaluates export scope for Metaverse Objects flagged
    /// <c>ScopeReviewPending</c>, whose data stayed static while their export scope may have moved: the Temporal
    /// Scope Reconciler flags those a relative-date criterion's boundary crossed, and a configuration change to an
    /// export Synchronisation Rule (created, re-enabled, provisioning switched on, Scoping Criteria changed) flags
    /// every object of the rule's type. The change-driven export path never revisits such objects. Runs once after
    /// the CSO page loop, draining flagged Metaverse Objects in batches through the same export evaluation the
    /// per-page flow uses: provision when newly in scope, deprovision when out. Only meaningful in a sync run (the
    /// export evaluation cache is present); a no-op otherwise.
    ///
    /// An object flagged by a configuration change or the reconciler is evaluated with no changed attributes, which is
    /// intentional: <c>CreateAttributeValueChanges</c> falls back to the MVO's current values for a provision (Create)
    /// and produces no Pending Export for an unchanged in-scope object, and deprovision is scope-driven. An object
    /// flagged by a write outside synchronisation (#2615) also carries a record of the attribute values that write
    /// changed, and is evaluated with exactly those, so a changed value reaches the accounts the object already has,
    /// and a removed one is removed from them, as a synchronisation-driven change would. The export evaluation cache holds
    /// every export rule, whatever its target, so whichever system's synchronisation runs next reviews the objects for
    /// every target.
    ///
    /// The run evaluates against the rules it read at its start. When an export rule has been created or updated
    /// since, the clear keeps the batch's flags and the drain stops: the change flagged the objects for review
    /// against the configuration as it now stands, which the next run applies. It likewise keeps the flag and the record
    /// of any object written since the run loaded it, so the next run reviews that write too.
    /// </summary>
    protected async Task ProcessScopeReviewPendingMetaverseObjectsAsync()
    {
        // Export evaluation only happens in sync runs, where the cache is built at sync start.
        if (_exportEvaluationCache == null)
            return;

        // A review of an object no enabled export rule covers can neither provision nor deprovision anything, so the
        // flags (and the records of what changed outside synchronisation) of such objects are cleared in one statement
        // rather than by loading and evaluating each one (#2615). The cache holds enabled export rules only, which is
        // the right test: a disabled rule provisions and deprovisions nothing, and re-enabling it flags its whole type
        // again (#1925), so its type is not covered while it is off. Guarded like the clear below: kept whole when an
        // export rule has changed since this run read its rules.
        var coveredTypeIds = _exportEvaluationCache.ExportRulesByMvoTypeId.Where(covered => covered.Value.Count > 0).Select(covered => covered.Key).ToList();
        var clearedWithoutReview = await _syncRepo.ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync(
            coveredTypeIds, _exportEvaluationCache.ExportRulesReadWatermark);
        if (clearedWithoutReview > 0)
            Log.Information("ProcessScopeReviewPendingMetaverseObjectsAsync: cleared the export scope review flag on {Count} Metaverse Object(s) " +
                "of types no enabled export Synchronisation Rule covers, without reviewing them (#2615)", clearedWithoutReview);

        const int batchSize = 500;
        var totalProcessed = 0;
        var totalChanged = 0;
        var totalValuesDelivered = 0;
        var unreadableRecords = 0;
        List<Guid>? previousBatchIds = null;

        // The step counts the Metaverse Objects it reviews while it runs (below); the run's figures are the Connected
        // System Objects it processed, so they are put back when it finishes, as cross-page reference resolution does,
        // and the run's completion message counts those rather than the review (#2790).
        var runObjectsToProcess = _activity.ObjectsToProcess;
        var runObjectsProcessed = _activity.ObjectsProcessed;

        while (!_cancellationTokenSource.IsCancellationRequested)
        {
            var flaggedIds = await _syncRepo.GetMetaverseObjectIdsWithScopeReviewPendingAsync(batchSize);
            if (flaggedIds.Count == 0)
                break;

            // The clear keeps the flag of an object written since this drain loaded it (#2615), so the same batch coming
            // back means the clear kept every flag in it: the rows are being written as fast as they are reviewed, or
            // the review itself is writing the Metaverse Object, which it must never do. Either way, reviewing them
            // again would never finish; they stay flagged for the next synchronisation.
            if (previousBatchIds != null && flaggedIds.SequenceEqual(previousBatchIds))
            {
                Log.Warning("ProcessScopeReviewPendingMetaverseObjectsAsync: the {Count} Metaverse Object(s) just reviewed are still flagged, " +
                    "having been written since they were loaded, so they are left for the next synchronisation to review", flaggedIds.Count);
                break;
            }

            // Entered here rather than above the loop so a run with nothing flagged records the step
            // skipped instead of entered-and-instantly-finished. The flagged set drains rather than
            // being counted up front, so the counting window is left open-ended: the readout reports
            // how many objects have been reviewed and runs its bar indeterminate.
            if (totalProcessed == 0)
            {
                _activity.ObjectsToProcess = 0;
                _activity.ObjectsProcessed = 0;
                await _phases.EnterAsync(RunPhaseKeys.SyncReviewExportScope);
            }

            var mvos = await _syncRepo.GetMetaverseObjectsByIdsNoTrackingAsync(flaggedIds);
            var reviewItems = new List<(Guid MvoId, ActivityRunProfileExecutionItem Item)>(mvos.Count);
            foreach (var mvo in mvos)
            {
                // Give each flagged MVO an RPEI so the exports the review stages are recorded on the sync
                // Activity. The RPEI is linked to the MVO through _mvoIdToRpei (the same mechanism the per-page
                // flow uses); provisioning-CSO change records and export outcomes resolve the originating RPEI
                // via that map. The MVO is loaded no-tracking; provisioning CSOs reference it by FK scalar only.
                // It is named, classified and pointed at its Metaverse Object here because, unlike a page item, it
                // has no Connected System Object to take any of those from, and the item page would otherwise read
                // it as an unclassified operation on a deleted object (#1971).
                var rpei = _activity.PrepareRunProfileExecutionItem();
                rpei.ObjectChangeType = ObjectChangeType.ExportScopeReview;
                rpei.MetaverseObjectId = mvo.Id;
                rpei.DisplayNameSnapshot = mvo.NameOrId;
                rpei.ObjectTypeSnapshot = mvo.Type?.Name;
                _activity.RunProfileExecutionItems.Add(rpei);
                _mvoIdToRpei[mvo.Id] = rpei;
                reviewItems.Add((mvo.Id, rpei));

                // What changed outside synchronisation, when something did (#2615); otherwise only scope is reviewed.
                var (changedAttributes, removedAttributes, recordUnreadable) = await ReadUnsynchronisedChangesAsync(mvo);
                if (recordUnreadable)
                    unreadableRecords++;
                if (changedAttributes.Count > 0)
                    totalValuesDelivered++;
                _pendingExportEvaluations.Add((mvo, changedAttributes, removedAttributes));
            }

            // Reuse the per-page export flush sequence. EvaluatePendingExportsAsync refreshes the export cache for
            // these MVOs, evaluates in/out-of-scope, and clears _pendingExportEvaluations; the flush methods
            // persist provisioning CSOs, Pending Exports, reference snapshots and RPEIs (FlushHistoryAsync also
            // clears _mvoIdToRpei and the RPEI collection).
            //
            // With automatic change detection off, as the page flush runs it, and for the same reason: deprovisioning
            // saves through EF one object at a time (a Delete Pending Export, a disconnected CSO), and with detection
            // on that save would also insert every RPEI queued above on the tracked Activity, so FlushHistoryAsync's
            // bulk insert then failed the run on a duplicate key.
            _syncRepo.SetAutoDetectChangesEnabled(false);
            try
            {
                // The batch's state in one transaction (#3085): provisioning writes each object's Connected System Object,
                // then its Pending Export. While each committed on its own, a stop between them left an account with no
                // export, which the next review, finding it already provisioned and nothing changed, never staged.
                await WriteInOneTransactionAsync(async () =>
                {
                    await EvaluatePendingExportsAsync();
                    await FlushPendingExportOperationsAsync();
                    await ResolvePendingExportReferenceSnapshotsAsync();
                });

                // Keep an item only for an object the review changed (#1925). A configuration change flags every
                // object of the rule's type, and an item for each one the review found already right would bury
                // the few it provisioned or deprovisioned among the type's whole population. Decided by what
                // export evaluation did, not by the outcomes recorded, so it holds at every outcome tracking
                // level; an evaluation error is recorded on an item of its own and is unaffected.
                var unchangedItems = reviewItems
                    .Where(review => !_mvoIdsChangedByExportEvaluation.Contains(review.MvoId))
                    .Select(review => review.Item)
                    .ToHashSet();
                _activity.RunProfileExecutionItems.RemoveAll(unchangedItems.Contains);
                totalChanged += reviewItems.Count - unchangedItems.Count;

                await FlushHistoryAsync();
            }
            finally
            {
                _syncRepo.SetAutoDetectChangesEnabled(true);
            }

            // Clear the flag for every MVO evaluated this batch (whether or not it produced an export), only after
            // the batch's writes have persisted; if a write throws, the flag stays set and the object is
            // reconsidered next sweep (fail-safe). Kept, too, when an export rule changed since this run read its
            // rules (#1925), and for any object written since it was loaded (#2615): each is cleared only while its row
            // version is the one read here, which is why the version is taken from the object as the drain loaded it.
            // Reviewing an object writes nothing to its Metaverse Object row (provisioning writes Connected System
            // Objects, deprovisioning Pending Exports and Connected System Objects), or the version would always have
            // moved and no flag would ever clear.
            var cleared = await _syncRepo.ClearMetaverseObjectScopeReviewPendingAsync(
                mvos.ToDictionary(mvo => mvo.Id, mvo => mvo.xmin), _exportEvaluationCache.ExportRulesReadWatermark);

            ClearPageTrackingState();
            totalProcessed += mvos.Count;
            _activity.ObjectsProcessed = totalProcessed;
            previousBatchIds = flaggedIds;

            if (!cleared)
            {
                Log.Information("ProcessScopeReviewPendingMetaverseObjectsAsync: an export Synchronisation Rule was created or " +
                    "updated after this run read its rules, so the remaining flagged Metaverse Objects are left for the next " +
                    "synchronisation to review against the rules as they now stand (#1925)");
                break;
            }

            // Fewer than a full batch means the flagged set is drained.
            if (flaggedIds.Count < batchSize)
                break;
        }

        _activity.ObjectsToProcess = runObjectsToProcess;
        _activity.ObjectsProcessed = runObjectsProcessed;

        // Those still stopped by an account an object of another type holds (#3391) are flagged again now the review has
        // cleared them, so the next synchronisation tries them again. Not in the loop, which would never finish.
        _pendingReProvisioningReviewMvoIds.ExceptWith(_provisioningHeldMvoIds);
        if (_provisioningHeldMvoIds.Count > 0)
        {
            await _syncRepo.FlagMetaverseObjectsForScopeReviewAsync(_provisioningHeldMvoIds.ToList());
            Log.Warning("ProcessScopeReviewPendingMetaverseObjectsAsync: {Count} Metaverse Object(s) were not provisioned because the account each matches " +
                "is joined to an object of another type; they are tried again by the next synchronisation (#3391)", _provisioningHeldMvoIds.Count);
        }

        // An unreadable record means changes made outside synchronisation that this run could not deliver, and the record
        // is cleared with the flag, so nothing would ever say so: one warning on the Activity, which completes with it,
        // beside the per-object warning in the log that names each object (#2615). A record naming an attribute that no
        // longer exists is not counted: there is no value left to deliver.
        if (unreadableRecords > 0)
        {
            ActivityMessage.AddWarning(_activity, ActivityMessage.Counted(nameof(ActivityMessages.UnreadableRecordsOne), unreadableRecords,
                ActivityMessage.Plain(unreadableRecords)));
            Log.Warning("ProcessScopeReviewPendingMetaverseObjectsAsync: {Count} Metaverse Object(s) had recorded changes made outside " +
                "synchronisation that could not be read, so they were reviewed for export scope only (Activity {ActivityId})", unreadableRecords, _activity.Id);
        }

        if (totalProcessed > 0)
            Log.Information("ProcessScopeReviewPendingMetaverseObjectsAsync: re-evaluated export scope for {Count} flagged Metaverse Object(s), " +
                "{Changed} of which were provisioned, deprovisioned or had an export staged, and {Values} of which carried attribute value " +
                "changes made outside synchronisation to deliver (#892, #1925, #2615)", totalProcessed, totalChanged, totalValuesDelivered);
    }

    /// <summary>
    /// The attribute values a write outside synchronisation changed on a Metaverse Object (#2615), as the changed and
    /// removed values export evaluation takes; empty and null for an object that carries no record (flagged by an
    /// export Synchronisation Rule's configuration change or by the Temporal Scope Reconciler), which is reviewed for
    /// scope alone. A record that cannot be read, or that names an attribute which no longer exists, never fails the
    /// run: the unreadable record is reviewed for scope alone and the missing attribute is left out, each with a
    /// warning in the log naming the object. The caller counts the unreadable records, which it reports on the Activity.
    /// </summary>
    private async Task<(List<MetaverseObjectAttributeValue> ChangedAttributes, HashSet<MetaverseObjectAttributeValue>? RemovedAttributes, bool RecordUnreadable)> ReadUnsynchronisedChangesAsync(MetaverseObject mvo)
    {
        if (string.IsNullOrWhiteSpace(mvo.UnsynchronisedChangesJson))
            return ([], null, false);

        _metaverseAttributeNamesById ??= await _syncRepo.GetMetaverseAttributeNamesAsync();
        var input = UnsynchronisedChangeEvaluation.Read(mvo, _metaverseAttributeNamesById.Keys);
        if (input.SkippedAttributeIds.Count > 0)
        {
            // The names were read earlier in the run, and an attribute created and edited since would look deleted: ask
            // again before skipping anything (a rare path, so one more read of a tiny table).
            _metaverseAttributeNamesById = await _syncRepo.GetMetaverseAttributeNamesAsync();
            input = UnsynchronisedChangeEvaluation.Read(mvo, _metaverseAttributeNamesById.Keys);
        }

        if (input.RecordUnreadable)
            Log.Warning("ReadUnsynchronisedChangesAsync: the changes recorded on Metaverse Object {MvoId} cannot be read, so it is reviewed " +
                "for export scope alone and the changed values are not delivered to Connected Systems", mvo.Id);

        foreach (var attributeId in input.SkippedAttributeIds)
            Log.Warning("ReadUnsynchronisedChangesAsync: Metaverse Object {MvoId} records a change to Metaverse Attribute {AttributeId}, which no " +
                "longer exists, so that change is not delivered to Connected Systems", mvo.Id, attributeId);

        return (input.ChangedAttributes, input.RemovedAttributes, input.RecordUnreadable);
    }

    /// <summary>
    /// Collision Remediation's revision-pending drain (Unique Value Generation, #242, release 4; plan decision 8 as
    /// revised). An export run that corrected a generated value revised it on the Metaverse Object and left a record; the
    /// queued exports still carry the rejected value. Runs once after the page loop of every synchronisation, full or
    /// delta and whatever its Connected System, draining the records in batches through the same export evaluation the
    /// per-page flow uses, with the revised attribute as changed, so the queued Pending Export of every target (the
    /// rejecting system's included) is updated to the new value, merged into what is already queued rather than added
    /// beside it. Each object's item carries the causal edge from the export item that corrected the value; where the
    /// evaluation staged a new export it is also the item that queued it, so the next export run's causality reads
    /// rejection, correction, export. (A provisioning Create already attempted is appended to in place, keeping the item
    /// that first queued it.)
    /// <para>
    /// The scope review's flag (#892) could not carry this: it evaluates exports with no changed attributes, which stages
    /// nothing for an object already in scope. Values derived from the revised one (an email, a User Principal Name) are
    /// re-derived by their hosting systems' next synchronisation, which the export run marked.
    /// </para>
    /// <para>
    /// A record is deleted only once its batch's writes have persisted; should one throw, the record stays and the next
    /// synchronisation drains it again. Only meaningful in a sync run (the export evaluation cache is present).
    /// </para>
    /// </summary>
    protected async Task ProcessGeneratedValueRevisionsPendingAsync()
    {
        if (_exportEvaluationCache == null)
            return;

        const int batchSize = 500;
        var totalRecords = 0;
        var totalChanged = 0;

        while (!_cancellationTokenSource.IsCancellationRequested)
        {
            var records = await _syncRepo.GetGeneratedValueRevisionsPendingAsync(batchSize);
            if (records.Count == 0)
                break;

            var recordsByObject = records.GroupBy(r => r.MetaverseObjectId).ToDictionary(g => g.Key, g => g.ToList());
            var mvos = await _syncRepo.GetMetaverseObjectsByIdsNoTrackingAsync(recordsByObject.Keys);
            var revisionItems = new List<(Guid MvoId, ActivityRunProfileExecutionItem Item)>(mvos.Count);

            foreach (var mvo in mvos)
            {
                var objectRecords = recordsByObject[mvo.Id];
                var revisedAttributeIds = objectRecords.Select(r => r.MetaverseAttributeId).ToHashSet();
                var changedAttributes = mvo.AttributeValues.Where(av => revisedAttributeIds.Contains(av.AttributeId)).ToList();

                // An item per object, named from it, linked through _mvoIdToRpei exactly as the scope review links its
                // items, so the exports staged below record it as the item that queued them.
                var rpei = _activity.PrepareRunProfileExecutionItem();
                rpei.DisplayNameSnapshot = mvo.NameOrId;
                rpei.ObjectTypeSnapshot = mvo.Type?.Name;
                _activity.RunProfileExecutionItems.Add(rpei);
                _mvoIdToRpei[mvo.Id] = rpei;
                revisionItems.Add((mvo.Id, rpei));

                foreach (var record in objectRecords)
                {
                    rpei.CausalEdges.Add(new CausalCause
                    {
                        RunProfileExecutionItemId = record.RemediatingActivityRunProfileExecutionItemId,
                        MetaverseObjectId = mvo.Id,
                        DisplayName = mvo.NameOrId,
                        ObjectTypeName = mvo.Type?.Name,
                        ObjectTypePluralName = mvo.Type?.PluralName,
                        EffectAttributeName = changedAttributes.FirstOrDefault(av => av.AttributeId == record.MetaverseAttributeId)?.Attribute?.Name,
                        ReasonCode = record.ReasonCode,
                        ConnectedSystemId = record.RejectedByConnectedSystemId,
                        ConnectedSystemName = record.RejectedByConnectedSystemName
                    }.ToEdge(CausalEdgeType.ExportRejectionCausedGeneratedValueRevision, effectOutcome: null));
                }

                _pendingExportEvaluations.Add((mvo, changedAttributes, null));
            }

            // The per-page export flush sequence, with automatic change detection off for the same reason the scope
            // review turns it off (see ProcessScopeReviewPendingMetaverseObjectsAsync).
            _syncRepo.SetAutoDetectChangesEnabled(false);
            try
            {
                // The batch's state in one transaction (#3085): carrying the value replaces each object's queued Pending
                // Export, deleting the old row and writing the new. While each committed on its own, a stop between them
                // lost the queued export, and the next drain staged only the revised value in its place.
                await WriteInOneTransactionAsync(async () =>
                {
                    await EvaluatePendingExportsAsync();
                    await FlushPendingExportOperationsAsync();
                    await ResolvePendingExportReferenceSnapshotsAsync();
                });

                // Every revision's item is kept, unlike the scope review's: it carries the causal edge back to the
                // rejection, which must land even where the evaluation merged the value into an export already queued
                // (a provisioning Create already attempted is appended to in place, and so is not counted as changed).
                totalChanged += revisionItems.Count(revision => _mvoIdsChangedByExportEvaluation.Contains(revision.MvoId));

                await FlushHistoryAsync();
            }
            finally
            {
                _syncRepo.SetAutoDetectChangesEnabled(true);
            }

            // Deleted only now the batch's writes have persisted (fail-safe, as the scope review clears its flags). A
            // record whose object has gone was removed with it by the foreign key's cascade.
            await _syncRepo.DeleteGeneratedValueRevisionsPendingAsync(records.Select(r => r.Id).ToList());

            ClearPageTrackingState();
            totalRecords += records.Count;

            if (records.Count < batchSize)
                break;
        }

        if (totalRecords > 0)
            Log.Information("ProcessGeneratedValueRevisionsPendingAsync: carried {Count} corrected generated value(s) to the queued exports; " +
                "{Changed} object(s) had an export staged or replaced (#242 Collision Remediation)", totalRecords, totalChanged);
    }

    /// <summary>
    /// Checks deferred CREATE/UPDATE Pending Exports (in-memory) against DELETE Pending Exports
    /// already persisted to the DB during this page. Removes contradictory pairs:
    /// - CREATE(Pending) + DELETE(Pending) → cancel both (no net change)
    /// - UPDATE(Pending) + DELETE(Pending) → remove UPDATE (DELETE still needed)
    /// </summary>
    private async Task ReconcileDeferredExportsAgainstPersistedDeletesAsync()
    {
        // Collect CSO IDs from deferred exports that have a CSO reference
        var csoIds = _pendingExportsToCreate
            .Where(pe => pe.ConnectedSystemObjectId.HasValue)
            .Select(pe => pe.ConnectedSystemObjectId!.Value)
            .Distinct()
            .ToList();

        if (csoIds.Count == 0)
            return;

        // Batch lookup: find DELETE PEs already in the DB for these CSO IDs.
        // Use the lightweight (AsNoTracking, no CSO Include) variant to avoid loading
        // ConnectedSystemObject entities into the change tracker — tracked CSOs from this
        // query would conflict with CSOs loaded during cross-page reference resolution batches.
        var persistedPesByCsoId = await _syncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(csoIds);

        if (persistedPesByCsoId.Count == 0)
            return;

        var pairs = _syncEngine.ReconcileDeferredExportsAgainstPersistedDeletes(_pendingExportsToCreate, persistedPesByCsoId);

        foreach (var pair in pairs)
        {
            var csoId = pair.PersistedDelete.ConnectedSystemObjectId!.Value;

            if (pair.Outcome == DeferredDeleteReconciliationOutcome.CancelBoth)
            {
                // CREATE + DELETE → cancel both. Remove deferred CREATE and queue persisted DELETE for deletion.
                _pendingExportsToCreate.Remove(pair.Deferred);
                _pendingExportsToDelete.Add(pair.PersistedDelete);

                // Also remove the provisioning CSO — it was never exported, so no need to create it
                var provisioningCso = _provisioningCsosToCreate.FirstOrDefault(c => c.Id == csoId);
                if (provisioningCso != null)
                    _provisioningCsosToCreate.Remove(provisioningCso);

                Log.Information("ReconcileDeferredExportsAgainstPersistedDeletesAsync: Cancelled CREATE PE {CreateId} and DELETE PE {DeleteId} for CSO {CsoId} — no net change, object was never exported",
                    pair.Deferred.Id, pair.PersistedDelete.Id, csoId);
            }
            else
            {
                // UPDATE + DELETE → remove UPDATE only, DELETE still needed
                _pendingExportsToCreate.Remove(pair.Deferred);

                Log.Information("ReconcileDeferredExportsAgainstPersistedDeletesAsync: Removed redundant UPDATE PE {UpdateId} for CSO {CsoId} — DELETE PE {DeleteId} will proceed",
                    pair.Deferred.Id, csoId, pair.PersistedDelete.Id);
            }
        }

        var reconciledCount = pairs.Count;

        if (reconciledCount > 0)
        {
            Log.Information("ReconcileDeferredExportsAgainstPersistedDeletesAsync: Reconciled {Count} CREATE/UPDATE+DELETE pairs in this page",
                reconciledCount);
        }
    }

    /// <summary>
    /// Finds the queued deprovisioning exports that an import rule for another Metaverse Object Type caused before such a
    /// rule was refused (#3391), for <see cref="CancelStalePendingDeleteExportsAsync"/> to withdraw. That rule's cover once
    /// removed the values a rule for the object's own type had written, which could take the object out of an export
    /// rule's scope and queue its account's deletion. The object is now left alone, so nothing would put the values back
    /// and the deletion would stand.
    /// </summary>
    /// <remarks>
    /// A deletion is the conflict's doing when the object is out of the export rule's scope as it stands, and would be in it
    /// holding the values the import rules for its own type would supply where it now has none. One that would stand with
    /// those values back (a leaver's, say) has another reason and is kept, as is one that cannot be worked out.
    /// </remarks>
    private async Task FindDeletionsCausedByMetaverseObjectTypeConflictsAsync()
    {
        var conflicts = _metaverseObjectTypeConflicts.ToList();
        _metaverseObjectTypeConflicts.Clear();
        if (conflicts.Count == 0 || _exportEvaluationCache == null)
            return;

        var exportRules = conflicts
            .Select(conflict => conflict.ConnectedSystemObject.MetaverseObject!.Type.Id)
            .Distinct()
            .SelectMany(typeId => _exportEvaluationCache.ExportRulesByMvoTypeId.GetValueOrDefault(typeId) ?? [])
            .ToList();
        if (exportRules.Count == 0)
            return;

        var metaverseObjectIds = conflicts.Select(conflict => conflict.ConnectedSystemObject.MetaverseObject!.Id).Distinct().ToList();
        var accounts = await _syncRepo.GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(
            metaverseObjectIds, exportRules.Select(rule => rule.ConnectedSystemId).Distinct().ToList());
        if (accounts.Count == 0)
            return;

        var queued = await _syncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(accounts.Values.Select(account => account.Id).ToList());
        var leaving = accounts
            .Where(account => queued.TryGetValue(account.Value.Id, out var export) &&
                              export.ChangeType.IsDeprovisioning() && export.Status == PendingExportStatus.Pending)
            .ToList();
        if (leaving.Count == 0)
            return;

        var connections = await _syncServer.ReadExportConnectionsAsync(metaverseObjectIds, exportRules);
        var found = 0;
        foreach (var ((metaverseObjectId, connectedSystemId), account) in leaving)
        {
            var (connectedSystemObject, importRules) = conflicts.First(conflict => conflict.ConnectedSystemObject.MetaverseObject!.Id == metaverseObjectId);
            var metaverseObject = connectedSystemObject.MetaverseObject!;
            try
            {
                var restored = WithValuesOfItsOwnRules(connectedSystemObject, metaverseObject, importRules);
                if (!exportRules.Exists(rule => rule.ConnectedSystemId == connectedSystemId &&
                                                rule.ResolveMetaverseObjectTypeId() == metaverseObject.Type.Id &&
                                                !_syncServer.IsMvoInScopeForExportRule(metaverseObject, rule, connections) &&
                                                _syncServer.IsMvoInScopeForExportRule(restored, rule, connections)))
                    continue;
            }
            // Which values the rules would supply cannot be worked out for this object: its queued export is kept, as it would
            // have been without this, and the object's own conflict is already recorded.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "FindDeletionsCausedByMetaverseObjectTypeConflictsAsync: could not work out whether the export queued for CSO {CsoId} " +
                    "was caused by MVO {MvoId}'s Metaverse Object Type conflict, so it is kept", account.Id, metaverseObjectId);
                continue;
            }

            _inScopeEvaluatedCsoIds.Add(account.Id);
            found++;
        }

        if (found > 0)
            Log.Information("FindDeletionsCausedByMetaverseObjectTypeConflictsAsync: withdrawing {Count} queued deprovisioning export(s) caused by an import " +
                "Synchronisation Rule for another Metaverse Object Type (#3391)", found);
    }

    /// <summary>
    /// A copy of the Metaverse Object holding, for each attribute it has no value for, what the import rules for its own
    /// type would supply from the object, whether or not they have it in scope. Neither object is changed.
    /// </summary>
    private MetaverseObject WithValuesOfItsOwnRules(ConnectedSystemObject connectedSystemObject, MetaverseObject metaverseObject, List<SyncRule> importRules)
    {
        var restored = metaverseObject.CopyForEvaluation();
        var source = new ConnectedSystemObject
        {
            Id = connectedSystemObject.Id,
            TypeId = connectedSystemObject.TypeId,
            Type = connectedSystemObject.Type,
            ConnectedSystemId = connectedSystemObject.ConnectedSystemId,
            AttributeValues = connectedSystemObject.AttributeValues,
            MetaverseObject = restored,
            MetaverseObjectId = restored.Id
        };
        foreach (var rule in importRules.Where(rule => rule.ResolveMetaverseObjectTypeId() == metaverseObject.Type.Id))
            _syncEngine.FlowInboundAttributes(source, rule, _objectTypes!, _expressionEvaluator, priorityContext: _attributePriorityContext);

        var held = metaverseObject.AttributeValues.Select(value => value.AttributeId).ToHashSet();
        restored.PendingAttributeValueRemovals.Clear();
        restored.PendingAttributeValueAdditions.RemoveAll(value => held.Contains(value.AttributeId));
        _syncEngine.ApplyPendingAttributeChanges(restored);
        return restored;
    }

    /// <summary>
    /// Cancels stale Delete Pending Exports for CSOs evaluated in scope during this page (#1018).
    /// A full desired-state evaluation covering an in-scope, joined CSO asserts the target object
    /// should exist; a surviving Pending-status Delete Pending Export for it is a stale deprovision
    /// from an earlier scope-out and must not execute (it would delete a live, in-scope object's
    /// target account). CSOs deprovisioned THIS page are excluded so a same-page scope-out
    /// (including multi-rule same-system conflicts) keeps its Delete.
    /// </summary>
    private async Task CancelStalePendingDeleteExportsAsync()
    {
        var candidateCsoIds = _inScopeEvaluatedCsoIds.Except(_deprovisionedCsoIdsThisPage).ToList();

        // Both sets are page-scoped: clear them regardless of whether any candidates were found.
        _inScopeEvaluatedCsoIds.Clear();
        _deprovisionedCsoIdsThisPage.Clear();

        if (candidateCsoIds.Count == 0)
            return;

        using var span = Diagnostics.Sync.StartSpan("CancelStalePendingDeleteExports");
        span.SetTag("candidateCount", candidateCsoIds.Count);

        var persistedPesByCsoId = await _syncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(candidateCsoIds);
        var staleDeletes = persistedPesByCsoId.Values
            .Where(pe => pe.ChangeType.IsDeprovisioning() &&
                         pe.Status == PendingExportStatus.Pending)
            .ToList();

        span.SetTag("cancelledCount", staleDeletes.Count);

        if (staleDeletes.Count > 0)
        {
            await _syncRepo.DeletePendingExportsAsync(staleDeletes);

            Log.Information("CancelStalePendingDeleteExportsAsync: Cancelled {Count} stale Delete Pending Export(s) for CSO(s) evaluated back in scope this page (#1018)",
                staleDeletes.Count);
            Log.Debug("CancelStalePendingDeleteExportsAsync: Cancelled stale Delete Pending Exports for CSO ids {CsoIds}",
                staleDeletes.Select(pe => pe.ConnectedSystemObjectId));
        }

        span.SetSuccess();
    }

    /// <summary>
    /// Batch deletes all obsolete CSOs collected during the current page.
    /// This reduces database round trips from n deletes to 1 batch delete operation.
    /// Also handles quiet deletions (pre-disconnected CSOs that don't need RPEIs).
    /// </summary>
    protected async Task FlushObsoleteCsoOperationsAsync()
    {
        // First, handle quiet deletions (pre-disconnected CSOs from synchronous MVO deletion): no execution item, but a
        // deletion record where Connected System Object changes are tracked, as for every other deletion.
        if (_quietCsosToDelete.Count > 0)
        {
            // The objects a Metaverse Object deletion already disconnected, which the confirming import found gone: a
            // leaver cohort's whole deletion runs here, not in the execution-item path below (#2669).
            using (Diagnostics.Sync.StartSpan("CsoDeletionQuiet").SetTag("csoCount", _quietCsosToDelete.Count))
                await _syncServer.DeleteConnectedSystemObjectsQuietlyAsync(_quietCsosToDelete, _activity);
            Log.Debug("FlushObsoleteCsoOperationsAsync: Quietly deleted {Count} pre-disconnected CSOs", _quietCsosToDelete.Count);
            _quietCsosToDelete.Clear();
        }

        // Flag the disconnected Metaverse Objects an export rule provisions back (#2318) before their departed objects
        // are deleted, so a failure between the two leaves the flag set and the next synchronisation still reviews
        // them; a review that runs while the departed object remains simply finds it and stages nothing.
        if (_pendingReProvisioningReviewMvoIds.Count > 0)
        {
            int flagged;
            using (var flagSpan = Diagnostics.Sync.StartSpan("CsoDeletionFlagScopeReview")
                .SetTag("mvoCount", _pendingReProvisioningReviewMvoIds.Count))
            {
                flagged = await _syncRepo.FlagMetaverseObjectsForScopeReviewAsync(_pendingReProvisioningReviewMvoIds.ToList());
                flagSpan.SetTag("flaggedCount", flagged);
            }
            Log.Information("FlushObsoleteCsoOperationsAsync: Flagged {Flagged} of {Requested} Metaverse Object(s) for an export scope review, " +
                "having lost their object in a Connected System an export Synchronisation Rule provisions to (#2318), or having been " +
                "stopped by an account an object of another type holds (#3391); an object flagged " +
                "already is flagged again, so a review in progress cannot clear it",
                flagged, _pendingReProvisioningReviewMvoIds.Count);
            _pendingReProvisioningReviewMvoIds.Clear();
        }

        // Then handle normal obsolete CSO deletions (with RPEI tracking)
        if (_obsoleteCsosToDelete.Count == 0)
            return;

        // Named for what it covers rather than after the method: the processors wrap the whole flush in a
        // FlushObsoleteCsoOperations span, and a span inside its namesake made the breakdown ambiguous (#2669).
        using var span = Diagnostics.Sync.StartSpan("CsoDeletionWithExecutionItems");
        span.SetTag("deleteCount", _obsoleteCsosToDelete.Count);

        // Batch delete obsolete CSOs
        var csosToDelete = _obsoleteCsosToDelete.Select(x => x.Cso).ToList();
        var executionItems = _obsoleteCsosToDelete.Select(x => x.ExecutionItem).ToList();

        // The deletion writes these items' rows with their Deleted change records, in its own transaction (#2807), so
        // they are readied for writing now, as the page's execution item flush readies every item.
        PrepareRpeisForPersistence(executionItems);
        await _syncServer.DeleteConnectedSystemObjectsAsync(csosToDelete, executionItems);
        _rpeiIdsWrittenWithDeletion.UnionWith(executionItems.Select(i => i.Id));
        Log.Verbose("FlushObsoleteCsoOperationsAsync: Deleted {Count} obsolete CSOs in batch", _obsoleteCsosToDelete.Count);

        _obsoleteCsosToDelete.Clear();
        _pendingDisconnectedMvoIds.Clear();
        span.SetSuccess();
    }

    /// <summary>
    /// Batch deletes all MVOs collected for synchronous deletion during the current page.
    /// Creates delete Pending Exports for any remaining Provisioned CSOs before deletion.
    /// This handles 0-grace-period deletions inline during sync rather than deferring to housekeeping.
    /// </summary>
    protected async Task FlushPendingMvoDeletionsAsync()
    {
        if (_pendingMvoDeletions.Count == 0)
            return;

        using var span = Diagnostics.Sync.StartSpan("FlushPendingMvoDeletions");
        span.SetTag("deleteCount", _pendingMvoDeletions.Count);

        // Safeguard: If an MVO was re-joined by a new CSO during Pass 2 of the same page
        // (e.g., an obsolete CSO disconnected in Pass 1 triggered 0-grace-period deletion,
        // then a different CSO joined the same MVO in Pass 2), skip the deletion.
        // Check specifically for CSOs joined during THIS sync page, identified by JoinType=Joined
        // which is set by AttemptJoinAsync. Other join types (Provisioned, Projected) predate this page.
        // We must also verify the CSO belongs to the current Connected System being synced,
        // because CSOs from other systems (e.g., a Provisioned AD CSO) were not processed
        // in this sync run and should not prevent intentional deletion rules.
        var deletionsToProcess = new List<(MetaverseObject Mvo, List<MetaverseObjectAttributeValue> FinalAttributeValues)>();
        foreach (var (mvo, finalAttributeValues) in _pendingMvoDeletions)
        {
            // The reconnect only rescues the MVO when it would cancel the scheduled deletion under the
            // configured trigger mode semantics (#119): a rejoin that does not undo the triggering
            // disconnection must not stop the queued deletion.
            var reconnectedCso = mvo.ConnectedSystemObjects.FirstOrDefault(cso =>
                cso.JoinType == ConnectedSystemObjectJoinType.Joined &&
                cso.ConnectedSystemId == _connectedSystem.Id &&
                cso.Status != ConnectedSystemObjectStatus.Obsolete);
            if (reconnectedCso != null && _syncEngine.ShouldCancelScheduledDeletion(mvo, reconnectedCso.ConnectedSystemId))
            {
                Log.Information(
                    "FlushPendingMvoDeletionsAsync: Skipping deletion of MVO {MvoId} - it was reconnected during this page " +
                    "({ConnectorCount} active connector(s) from this system). Clearing deletion markers.",
                    mvo.Id, mvo.ConnectedSystemObjects.Count(cso =>
                        cso.JoinType == ConnectedSystemObjectJoinType.Joined &&
                        cso.ConnectedSystemId == _connectedSystem.Id));

                // Clear any deletion markers set during Pass 1
                ClearMvoDeletionMarkers(mvo);
                continue;
            }

            deletionsToProcess.Add((mvo, finalAttributeValues));
        }

        // Reference recall (#908): capture which other Metaverse Objects reference the deletion
        // candidates, and the candidates' per-system resolved reference values, BEFORE deletion
        // nulls the reference FKs and disconnects their CSOs. Staging happens after deletion, for
        // only the objects that actually got deleted.
        ReferenceRecallContext referenceRecallContext;
        using (Diagnostics.Sync.StartSpan("MvoDeletionCaptureRecallContext")
            .SetTag("candidateCount", deletionsToProcess.Count))
        {
            referenceRecallContext = await _syncServer.CaptureReferenceRecallContextAsync(
                deletionsToProcess.Select(d => d.Mvo.Id).ToList());
        }

        // Deletion cascade (#1044): the delete Pending Exports staged for the deleted objects' remaining
        // Connected System Objects, captured so each can be reported on the Activity below. Keyed by Pending
        // Export id because the bulk path and the per-object fallback can both contribute: the fallback
        // re-evaluates objects the failed bulk attempt already evaluated, and reuses the very same Delete
        // Pending Export rows, so keying by id reports each exactly once. The map from target CSO to its
        // owning Metaverse Object is built BEFORE deletion, while the join is still intact, so each execution
        // item can name the identity being deprovisioned.
        var deletePendingExports = new Dictionary<Guid, PendingExport>();
        var deletionCandidatesByCsoId = new Dictionary<Guid, MetaverseObject>();
        var deletionCandidatesByMvoId = new Dictionary<Guid, MetaverseObject>();
        foreach (var (mvo, _) in deletionsToProcess)
        {
            deletionCandidatesByMvoId[mvo.Id] = mvo;
            foreach (var cso in mvo.ConnectedSystemObjects)
                deletionCandidatesByCsoId[cso.Id] = mvo;
        }

        // One working set for the whole flush (#288 Phase 1a): the bulk evaluation records the Delete Pending
        // Exports it stages, so when the per-MVO fallback below re-evaluates the same objects it reuses them
        // from the working set instead of reading this flush's own writes back from the database.
        var exportEvaluationWorkingSet = new ExportEvaluationWorkingSet();

        var deletedMvoIds = new List<Guid>();
        var retirements = new List<GeneratedValueRetirement>();

        // Inside the page's transaction (#2848) a failed statement aborts every statement after it, so the set-based path
        // runs from a savepoint the fallback first rolls back to. Null on the in-memory store, whose writes land as they
        // are made. Taken outside the try: a savepoint that cannot be created leaves nothing to fall back from.
        var bulkSavepoint = deletionsToProcess.Count > 0 ? await _syncRepo.CreateSavepointAsync() : null;
        var bulkDeleted = false;
        try
        {
            // Set-based fast path (issue #993): one bulk deletion evaluation (delete Pending
            // Exports plus CSO disconnects) and one bulk MVO delete (FK cleanup, row removal,
            // change records) for the whole page, instead of many round trips per MVO.
            if (deletionsToProcess.Count > 0)
            {
                using (Diagnostics.Sync.StartSpan("MvoDeletionEvaluateBulk")
                    .SetTag("mvoCount", deletionsToProcess.Count))
                {
                    // The recall cache (source system 0) is the right one here: deletions must
                    // consider export Synchronisation Rules to every system, including this
                    // run's source (Q3 does not apply to deletions).
                    var deleteExports = await _syncServer.EvaluateMvoDeletionsAsync(
                        deletionsToProcess.Select(d => d.Mvo).ToList(), _recallExportEvaluationCache,
                        exportEvaluationWorkingSet);
                    if (deleteExports.Count > 0)
                    {
                        foreach (var deleteExport in deleteExports)
                            deletePendingExports[deleteExport.Id] = deleteExport;

                        Log.Information(
                            "FlushPendingMvoDeletionsAsync: Ensured {Count} delete Pending Exports across {MvoCount} MVOs",
                            deleteExports.Count, deletionsToProcess.Count);
                    }
                }

                using (Diagnostics.Sync.StartSpan("MvoDeletionDeleteBulk")
                    .SetTag("mvoCount", deletionsToProcess.Count))
                {
                    retirements.AddRange(await _syncServer.DeleteMetaverseObjectsAsync(deletionsToProcess, _activity));
                }

                deletedMvoIds.AddRange(deletionsToProcess.Select(d => d.Mvo.Id));
                Log.Information(
                    "FlushPendingMvoDeletionsAsync: Deleted {Count} MVO(s) in bulk", deletionsToProcess.Count);
                bulkDeleted = true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The set-based path failed for the batch as a whole; fall back to per-MVO processing
            // so one bad object cannot sink the entire page's deletions, and each failure can be
            // isolated, reported and marked for housekeeping retry. Cancellation is excluded: an
            // aborting run must propagate, not grind through a per-MVO fallback.
            Log.Warning(ex,
                "FlushPendingMvoDeletionsAsync: Bulk deletion of {Count} MVO(s) failed; falling back to per-MVO deletion for error isolation",
                deletionsToProcess.Count);

            if (bulkSavepoint != null)
            {
                // Inside the page's transaction (#2848): undo the bulk attempt, whose Delete Pending Exports and disconnects
                // are then gone from the database, and forget them here too, so the fallback stages each object's afresh
                // rather than reusing exports that no longer exist. The savepoint puts back the tracked join state the
                // attempt's raw-SQL writes fixed up.
                await bulkSavepoint.RollbackAsync();
                deletePendingExports.Clear();
                exportEvaluationWorkingSet = new ExportEvaluationWorkingSet();
            }

            // Without a transaction (the in-memory store) the bulk attempt's writes stand: its staged Pending Exports
            // are kept, and when only the delete failed its disconnects are already persisted, so the fallback's
            // re-evaluation finds no joined CSOs and returns nothing. Either way, anything the fallback stages is merged
            // over the top, deduplicated by Pending Export id; re-processing an object is idempotent (delete PE ensure
            // reuses existing Delete PEs; FK cleanup re-runs are no-ops).
            deletedMvoIds.AddRange(await ProcessMvoDeletionsIndividuallyAsync(
                deletionsToProcess, deletePendingExports, exportEvaluationWorkingSet, retirements));
        }

        if (bulkDeleted && bulkSavepoint != null)
            await bulkSavepoint.ReleaseAsync();

        // Retired values register (#242, Phase 6): each generated value the deletions retired is recorded under the
        // MvoDeleted outcome that caused it, so the Activity and the causality view show the value going.
        RecordDeletionRetirementOutcomes(retirements);

        // Deletion cascade (#1044): fold the staged delete Pending Exports into Activity reporting, so the
        // accounts a run is about to deprovision are countable and filterable on the Activity rather than
        // visible only in the service log. Emitted per flush (not deferred like the recall RPEIs): a target
        // Connected System Object belongs to exactly one Metaverse Object, which is deleted exactly once, so
        // the same Pending Export cannot be re-staged on a later page.
        await ReportDeletionCascadeExportsAsync(deletePendingExports, deletionCandidatesByCsoId, deletionCandidatesByMvoId,
            exportEvaluationWorkingSet);

        // Provisioning cancellations: every never-exported Pending Provisioning CSO this
        // flush's evaluation withdrew, reported as a child of the Metaverse Object deletion that caused it.
        // Runs unconditionally, unlike the delete-export reporting above: a page can cancel provisioning for
        // objects with zero delete exports staged.
        ReportCancelledProvisionings(exportEvaluationWorkingSet);

        // Accounts left in place: a Disconnect Deprovisioning Action broke the join and exported nothing, so this is
        // the only record that the deletion did anything to them (#1811).
        ReportDeletionDisconnections(exportEvaluationWorkingSet);
        CountNeverCoveredAccounts(exportEvaluationWorkingSet);

        // Reference recall (#908): stage membership-removal Pending Exports for Metaverse Objects
        // that referenced the deleted objects. Without this, referencing groups' target CSOs never
        // change, so no Delta Synchronisation re-evaluates them, and a target without referential
        // integrity keeps the deleted object as a member until a Full Synchronisation.
        if (deletedMvoIds.Count > 0)
        {
            using (Diagnostics.Sync.StartSpan("MvoDeletionStageRecallExports")
                .SetTag("deletedCount", deletedMvoIds.Count))
            {
                var recallResult = await _syncServer.StageReferenceRecallExportsAsync(
                    referenceRecallContext, deletedMvoIds, _recallExportEvaluationCache);
                Log.Information(
                    "FlushPendingMvoDeletionsAsync: Reference recall for {DeletedCount} deleted MVO(s): " +
                    "{ReferencingCount} referencing MVO(s) evaluated ({FastCount} fast path, {FallbackCount} fallback), " +
                    "{PeCount} Pending Export(s) staged with {ChangeCount} removal change(s), " +
                    "{DroppedCount} unresolvable change(s) dropped, {DeleteSkipCount} skipped for pending Delete exports",
                    deletedMvoIds.Count, recallResult.ReferencingObjectsEvaluated, recallResult.FastPathReferencingObjects,
                    recallResult.FallbackReferencingObjects, recallResult.PendingExportsStaged,
                    recallResult.RemovalChangesStaged, recallResult.UnresolvableChangesDropped,
                    recallResult.SkippedDueToExistingDeletePendingExport);

                // The Activity reporting of what recall staged (#2669: measured apart from the staging itself).
                using (var rpeiSpan = Diagnostics.Sync.StartSpan("MvoDeletionStageRecallRpeis")
                    .SetTag("scopingFailureCount", recallResult.ScopingFailures.Count)
                    .SetTag("stagedPendingExportCount", recallResult.StagedPendingExports.Count))
                {
                    // A referencing object whose export scope could not be decided received no recall: its error, never
                    // a silent skip.
                    foreach (var failure in recallResult.ScopingFailures)
                    {
                        var failureItem = _activity.PrepareRunProfileExecutionItem();
                        failureItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed;
                        ActivityMessage.SetError(failureItem, failure.Describe());
                        failureItem.DisplayNameSnapshot = recallResult.ReferencingObjectDisplayNames.GetValueOrDefault(failure.MetaverseObjectId);
                        _activity.RunProfileExecutionItems.Add(failureItem);
                        Log.Warning("FlushPendingMvoDeletionsAsync: Reference recall skipped MVO {MvoId}; its export scope could not be decided: {Message}",
                            failure.MetaverseObjectId, LogSanitiser.Sanitise(failure.Message));
                    }

                    // Fold the staged recall exports into Activity reporting (#1003): one RPEI per staged
                    // Pending Export with a PendingExportCreated outcome. Deduplicated per referencing target
                    // CSO and deferred to end of run (FlushDeferredRecallRpeisAsync): a group whose deleted
                    // members span N pages stages N times, but the delete-then-create merge means each flush's
                    // Pending Export already carries the prior removals, so only the final one matters. Last
                    // write wins; emitting per page-flush inflated TotalPendingExports on large-scale runs.
                    // Which deleted objects each referencing object lost, so the recall RPEI can say why it exists
                    // (#1223). Built from the recall context captured before deletion, which is the only record of
                    // the linkage: deletion nulls the reference FKs, after which nothing connects the group's
                    // removal to the members that caused it. Restricted to objects actually deleted, because the
                    // context was captured over deletion *candidates* and a candidate rescued by a same-page
                    // rejoin caused nothing.
                    var deletedMvoIdSet = deletedMvoIds.ToHashSet();
                    var mvoDeletedNodes = FindMvoDeletedOutcomeNodes();

                    // The relationship noun the chain reads back comes from the schema, so the attribute's name is
                    // resolved here and snapshotted onto each cause. Fetched at most once per run.
                    _metaverseAttributeNamesById ??= await _syncRepo.GetMetaverseAttributeNamesAsync();

                    // Keyed on the candidate rather than on the referenced object: one deleted object referenced
                    // through two attributes is two distinct removals, and each names its own attribute.
                    var causesByReferencingMvoId = referenceRecallContext.Candidates
                        .Where(c => deletedMvoIdSet.Contains(c.ReferencedMetaverseObjectId))
                        .GroupBy(c => c.ReferencingMetaverseObjectId)
                        .ToDictionary(
                            g => g.Key,
                            g => g.Select(c => (c.ReferencedMetaverseObjectId, c.MetaverseAttributeId)).Distinct()
                                .Select(pair =>
                                {
                                    deletionCandidatesByMvoId.TryGetValue(pair.ReferencedMetaverseObjectId, out var deletedMvo);
                                    mvoDeletedNodes.TryGetValue(pair.ReferencedMetaverseObjectId, out var node);
                                    return deletedMvo != null
                                        ? BuildDeletionCause(deletedMvo, node.Rpei, node.Outcome,
                                            _metaverseAttributeNamesById.GetValueOrDefault(pair.MetaverseAttributeId))
                                        : null;
                                })
                                .Where(cause => cause != null)
                                .Select(cause => cause!)
                                .ToList());

                    foreach (var stagedPendingExport in recallResult.StagedPendingExports.Where(pe => pe.ConnectedSystemObjectId.HasValue))
                    {
                        var displayName = stagedPendingExport.SourceMetaverseObjectId.HasValue
                            ? recallResult.ReferencingObjectDisplayNames
                                .GetValueOrDefault(stagedPendingExport.SourceMetaverseObjectId.Value)
                            : null;
                        var causes = stagedPendingExport.SourceMetaverseObjectId.HasValue
                            ? causesByReferencingMvoId.GetValueOrDefault(stagedPendingExport.SourceMetaverseObjectId.Value) ?? []
                            : [];
                        StageDeferredRecallRpei(stagedPendingExport, displayName, causes);
                    }

                    rpeiSpan.SetSuccess();
                }
            }
        }

        _pendingMvoDeletions.Clear();
        _preRecallAttributeSnapshots.Clear();
        span.SetSuccess();
    }

    /// <summary>
    /// Reports the deletion-cascade delete Pending Exports staged by <see cref="FlushPendingMvoDeletionsAsync"/>
    /// on the run's Activity (#1044), as consequences of the deletion that caused them: each staged (or reused)
    /// delete Pending Export becomes a PendingExportCreated child of the MvoDeleted outcome on the Run Profile
    /// Execution Item of the Connected System Object whose disconnection triggered the deletion. The Causality
    /// Tree then reads as the whole story of a leaver: Disconnected, CSO Deleted, MVO Deleted, and one Pending
    /// Export per downstream account being deprovisioned. Deprovisioning is the most consequential thing a run
    /// stages, so it must never be visible only in the service log (Synchronisation Integrity: all outcomes
    /// reported via RPEIs/Activities); an export with no MvoDeleted outcome to hang off (outcome tracking off,
    /// or a deletion path that recorded none) falls back to a standalone Pending Export item rather than going
    /// unreported.
    /// </summary>
    /// <param name="deletePendingExports">The delete Pending Exports ensured for the deleted objects' Connected
    /// System Objects.</param>
    /// <param name="deletionCandidatesByCsoId">Target Connected System Object id to the Metaverse Object it was
    /// joined to, captured before deletion broke the join.</param>
    /// <param name="deletionCandidatesByMvoId">Deleted Metaverse Objects by id, the fallback lookup for a Pending
    /// Export whose target Connected System Object was not in the in-memory join collection.</param>
    /// <param name="workingSet">The flush's working set, naming the export Synchronisation Rule whose Deprovisioning
    /// Action queued each Delete, so its outcome can say why the account is being removed (#1811).</param>
    private async Task ReportDeletionCascadeExportsAsync(
        Dictionary<Guid, PendingExport> deletePendingExports,
        Dictionary<Guid, MetaverseObject> deletionCandidatesByCsoId,
        Dictionary<Guid, MetaverseObject> deletionCandidatesByMvoId,
        ExportEvaluationWorkingSet workingSet)
    {
        // Pair each reportable Pending Export with its target Connected System Object id up front, so the
        // nullable id is dereferenced exactly once (null-state does not flow through Where).
        var reportableExports = deletePendingExports.Values
            .Where(pe => pe.ConnectedSystemObjectId.HasValue)
            .Select(pe => (PendingExport: pe, ConnectedSystemObjectId: pe.ConnectedSystemObjectId!.Value))
            .ToList();
        if (reportableExports.Count == 0)
            return;

        using var span = Diagnostics.Sync.StartSpan("MvoDeletionReportCascadeExports");
        span.SetTag("deleteExportCount", reportableExports.Count);

        var mvoDeletedNodes = FindMvoDeletedOutcomeNodes();

        // Connected System id to name, so each outcome names the system the account is being deleted from
        // (the convention for every PendingExportCreated outcome; the identity is named by the parent node).
        // Built from the recall cache, whose export rules span every target system.
        var csNameLookup = _recallExportEvaluationCache?.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .Where(sr => sr.ConnectedSystem != null)
            .GroupBy(sr => sr.ConnectedSystemId)
            .ToDictionary(g => g.Key, g => g.First().ConnectedSystem!.Name)
            ?? new Dictionary<int, string>();

        // The target object's type, named by the rule whose Deprovisioning Action queued the Delete; the standalone
        // branch below prefers the type off the CSO's own display snapshot where it has already paid for one.
        var typeNames = ExportTargetTypeNames.From(_recallExportEvaluationCache);

        // Only needed for the standalone fallback items, which must stay self-describing once the target
        // Connected System Object is obsoleted and cleaned up. One Summary-tier lookup covers them all.
        Dictionary<Guid, ConnectedSystemObjectDisplaySnapshot>? csoSnapshots = null;
        var nestedCount = 0;
        var standaloneCount = 0;

        // Queueing provenance (#1223): the item reporting a staged delete Pending Export is the item that
        // queued it, and the export must record that. Both cause identifiers a delete Pending Export could
        // otherwise offer are gone by export time (SourceMetaverseObjectId is nulled by the deletion's SET
        // NULL cascade), so without this stamp a deprovisioned account shows no cause whatsoever. The rows
        // are already persisted by the staging above, hence the set-once fix-up at the end.
        var queueingStamps = new List<(Guid PendingExportId, Guid QueuedByRunProfileExecutionItemId)>();

        foreach (var (pendingExport, csoId) in reportableExports)
        {
            // The Pending Export's own SourceMetaverseObjectId is not a reliable attribution here: a reused
            // Delete Pending Export from an earlier run carries the id it was created with, which the SET NULL
            // delete cascade already cleared. Resolve through the target Connected System Object first.
            if (!deletionCandidatesByCsoId.TryGetValue(csoId, out var deletedMvo)
                && pendingExport.SourceMetaverseObjectId.HasValue)
            {
                deletionCandidatesByMvoId.TryGetValue(pendingExport.SourceMetaverseObjectId.Value, out deletedMvo);
            }

            csNameLookup.TryGetValue(pendingExport.ConnectedSystemId, out var targetCsName);
            workingSet.TryGetDeprovisioningRule(csoId, out var deprovisioningRule);
            var cascadeCsoTypeName = typeNames.ForPendingExport(pendingExport,
                syncRuleId: deprovisioningRule?.Id, metaverseObjectTypeId: deletedMvo?.Type?.Id);

            if (deletedMvo != null && mvoDeletedNodes.TryGetValue(deletedMvo.Id, out var mvoDeletedNode))
            {
                var nestedOutcome = SyncOutcomeBuilder.AddChildOutcome(mvoDeletedNode.Rpei, mvoDeletedNode.Outcome,
                    SyncOutcomeTypes.ForPendingExport(pendingExport),
                    targetEntityId: pendingExport.Id,
                    targetEntityDescription: targetCsName,
                    detailCount: pendingExport.AttributeValueChanges.Count,
                    detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(pendingExport.ConnectedSystemId, cascadeCsoTypeName),
                    syncRuleId: deprovisioningRule?.Id,
                    syncRuleName: deprovisioningRule?.Name,
                    stagedChangeType: pendingExport.ChangeType);
                await SnapshotPendingExportChangesAsync(nestedOutcome, pendingExport);
                // The deletion item's id is assigned here where missing, because the RPEI flush that would
                // otherwise assign it runs after this method; the flush only fills ids in where absent.
                if (mvoDeletedNode.Rpei.Id == Guid.Empty)
                    mvoDeletedNode.Rpei.Id = TimeOrderedIds.New();
                pendingExport.RecordStager(mvoDeletedNode.Rpei.Id);
                queueingStamps.Add((pendingExport.Id, mvoDeletedNode.Rpei.Id));
                nestedCount++;
                continue;
            }

            csoSnapshots ??= await _syncRepo.GetConnectedSystemObjectDisplaySnapshotsAsync(
                reportableExports.Select(e => e.ConnectedSystemObjectId).ToList());
            csoSnapshots.TryGetValue(csoId, out var snapshot);

            var cascadeRpei = new ActivityRunProfileExecutionItem
            {
                Id = TimeOrderedIds.New(),
                ObjectChangeType = ObjectChangeType.PendingExport,
                ConnectedSystemObjectId = csoId,
                PendingExportId = pendingExport.Id,
                DisplayNameSnapshot = deletedMvo?.Name,
                ExternalIdSnapshot = snapshot?.ExternalId,
                ObjectTypeSnapshot = snapshot?.TypeName
            };

            ActivityRunProfileExecutionItemSyncOutcome? cascadeEffectOutcome = null;
            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            {
                var cascadeOutcome = SyncOutcomeBuilder.AddRootOutcome(cascadeRpei,
                    SyncOutcomeTypes.ForPendingExport(pendingExport),
                    targetEntityId: pendingExport.Id,
                    targetEntityDescription: targetCsName,
                    detailCount: pendingExport.AttributeValueChanges.Count,
                    detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(
                        pendingExport.ConnectedSystemId, snapshot?.TypeName ?? cascadeCsoTypeName),
                    syncRuleId: deprovisioningRule?.Id,
                    syncRuleName: deprovisioningRule?.Name,
                    stagedChangeType: pendingExport.ChangeType);
                await SnapshotPendingExportChangesAsync(cascadeOutcome, pendingExport);
                cascadeEffectOutcome = cascadeOutcome;
            }

            // This is the one deprovisioning case an outcome tree cannot explain, so it is the one that gets an
            // edge (#1223). The nested branch above needs none: the export is already a child of the deletion
            // outcome, so the tree states the cause, and an edge would duplicate a persisted link. This branch
            // exists precisely because no deletion outcome could be found to parent onto, leaving an item that
            // says an account is being deprovisioned and nothing about why.
            if (deletedMvo != null)
            {
                cascadeRpei.CausalEdges.Add(
                    BuildDeletionCause(deletedMvo, rpei: null, outcome: null)
                        .ToEdge(CausalEdgeType.MetaverseObjectDeletionCausedDeprovision, cascadeEffectOutcome));
            }

            pendingExport.RecordStager(cascadeRpei.Id);
            queueingStamps.Add((pendingExport.Id, cascadeRpei.Id));
            _activity.RunProfileExecutionItems.Add(cascadeRpei);
            standaloneCount++;
        }

        await _syncRepo.SetPendingExportQueueingItemsAsync(queueingStamps);

        Log.Information(
            "FlushPendingMvoDeletionsAsync: Reported {Count} deletion-cascade delete Pending Export(s) on the Activity " +
            "across {SystemCount} Connected System(s): {NestedCount} nested under their MVO deletion, " +
            "{StandaloneCount} as standalone execution items",
            reportableExports.Count, reportableExports.Select(e => e.PendingExport.ConnectedSystemId).Distinct().Count(),
            nestedCount, standaloneCount);
        span.SetSuccess();
    }

    /// <summary>
    /// Reports the provisioning cancellations <see cref="FlushPendingMvoDeletionsAsync"/>'s evaluation made:
    /// a Connected System Object still Pending Provisioning with an unsent Create had that
    /// Create and the Connected System Object itself removed, because nothing was ever exported. Each is
    /// reported as a ProvisioningCancelled child of the deleted Metaverse Object's MvoDeleted outcome, so the
    /// Causality Tree shows the deletion and every consequence of it in one place, exactly as the delete
    /// Pending Export cascade does.
    /// </summary>
    /// <param name="workingSet">The flush's working set, carrying every cancellation the bulk evaluation and
    /// (where it ran) the per-MVO fallback made.</param>
    private void ReportCancelledProvisionings(ExportEvaluationWorkingSet workingSet)
    {
        if (workingSet.CancelledProvisionings.Count == 0)
            return;
        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        var mvoDeletedNodes = FindMvoDeletedOutcomeNodes();

        // Connected System id to name, matching how ReportDeletionCascadeExportsAsync resolves the same thing.
        var csNameLookup = _recallExportEvaluationCache?.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .Where(sr => sr.ConnectedSystem != null)
            .GroupBy(sr => sr.ConnectedSystemId)
            .ToDictionary(g => g.Key, g => g.First().ConnectedSystem!.Name)
            ?? new Dictionary<int, string>();
        var typeNames = ExportTargetTypeNames.From(_recallExportEvaluationCache);

        var reportedCount = 0;
        foreach (var cancellation in workingSet.CancelledProvisionings)
        {
            if (!mvoDeletedNodes.TryGetValue(cancellation.MetaverseObjectId, out var mvoDeletedNode))
            {
                // No MvoDeleted node exists to hang this off (outcome tracking recorded none for this MVO, or
                // the deletion path that made it recorded none). Unlike a genuinely staged delete Pending
                // Export, there is nothing here that must be visible even standalone: nothing was exported and
                // nothing is queued, so a standalone item would only announce that a removal is not the case.
                Log.Warning(
                    "ReportCancelledProvisionings: No MvoDeleted outcome node found for MVO {MvoId}; the cancelled " +
                    "provisioning of CSO {CsoId} in system {SystemId} will not be reported on the Activity",
                    cancellation.MetaverseObjectId, cancellation.ConnectedSystemObjectId, cancellation.ConnectedSystemId);
                continue;
            }

            csNameLookup.TryGetValue(cancellation.ConnectedSystemId, out var targetSystemName);
            var cancelledCsoTypeName = typeNames.Resolve(cancellation.ConnectedSystemId,
                objectTypeId: cancellation.ConnectedSystemObjectTypeId);
            SyncOutcomeBuilder.AddChildOutcome(mvoDeletedNode.Rpei, mvoDeletedNode.Outcome,
                ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
                targetEntityDescription: targetSystemName,
                detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(cancellation.ConnectedSystemId, cancelledCsoTypeName));
            reportedCount++;
        }

        Log.Information(
            "FlushPendingMvoDeletionsAsync: Reported {Count} provisioning cancellation(s) on the Activity, nested under their MVO deletion",
            reportedCount);
    }

    /// <summary>
    /// Reports the accounts <see cref="FlushPendingMvoDeletionsAsync"/>'s evaluation left in place: a deleted Metaverse
    /// Object's Connected System Object in a target system whose export Synchronisation Rule's Deprovisioning Action is
    /// Disconnect had its join broken and nothing exported (#1811). Each is reported as a TargetDisconnected child of
    /// the MvoDeleted outcome, naming the rule that decided it, exactly as a scope exit reports one (#1966). Without it
    /// a deletion's tree said nothing at all about these accounts, so one now unmanaged read as untouched.
    /// </summary>
    /// <param name="workingSet">The flush's working set, carrying every disconnection the bulk evaluation and (where
    /// it ran) the per-MVO fallback made.</param>
    /// <summary>
    /// Adds the accounts an export rule left alone because it never covered them (#3170) to the run's tally, once per account
    /// and rule however many pages or evaluations reached it.
    /// </summary>
    private void CountNeverCoveredAccounts(ExportEvaluationWorkingSet workingSet)
    {
        foreach (var rule in workingSet.UnrecordedCoverageRules)
            _rulesWithUnrecordedCoverage[rule.SyncRuleId] = rule.SyncRuleName;

        foreach (var neverCovered in workingSet.NeverCoveredAccounts)
        {
            if (!_neverCoveredAccountsByRule.TryGetValue(neverCovered.SyncRuleId, out var tally))
                _neverCoveredAccountsByRule[neverCovered.SyncRuleId] = tally = (neverCovered.SyncRuleName, []);
            tally.AccountIds.Add(neverCovered.ConnectedSystemObjectId);
        }
    }

    /// <summary>
    /// One line per export rule that left accounts alone this run because it never covered them (#3170); nothing when there
    /// were none. The accounts are not reported individually: each is a Debug line when it is decided.
    /// </summary>
    protected void LogNeverCoveredSummary()
    {
        foreach (var (ruleId, name) in _rulesWithUnrecordedCoverage.OrderBy(entry => entry.Key))
            Log.Warning("Synchronisation: export Synchronisation Rule {SyncRuleName} ({SyncRuleId}) deprovisioned nothing in {ConnectedSystemName} " +
                "for accounts no export Synchronisation Rule manages, because JIM has not finished recording which accounts the rule covers",
                LogSanitiser.Sanitise(name), ruleId, _connectedSystem.Name);
        _rulesWithUnrecordedCoverage.Clear();

        foreach (var (ruleId, (name, accountIds)) in _neverCoveredAccountsByRule.OrderBy(entry => entry.Key))
            Log.Information("Synchronisation: export Synchronisation Rule {SyncRuleName} ({SyncRuleId}) left {Count} account(s) in " +
                "{ConnectedSystemName} alone, because it has never covered them and no export Synchronisation Rule manages them",
                LogSanitiser.Sanitise(name), ruleId, accountIds.Count, _connectedSystem.Name);
        _neverCoveredAccountsByRule.Clear();
    }

    private void ReportDeletionDisconnections(ExportEvaluationWorkingSet workingSet)
    {
        if (workingSet.Disconnections.Count == 0)
            return;
        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        var mvoDeletedNodes = FindMvoDeletedOutcomeNodes();

        // Connected System id to name, matching how ReportDeletionCascadeExportsAsync resolves the same thing.
        var csNameLookup = _recallExportEvaluationCache?.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .Where(sr => sr.ConnectedSystem != null)
            .GroupBy(sr => sr.ConnectedSystemId)
            .ToDictionary(g => g.Key, g => g.First().ConnectedSystem!.Name)
            ?? new Dictionary<int, string>();
        var typeNames = ExportTargetTypeNames.From(_recallExportEvaluationCache);

        var reportedCount = 0;
        foreach (var disconnection in workingSet.Disconnections)
        {
            if (!mvoDeletedNodes.TryGetValue(disconnection.MetaverseObjectId, out var mvoDeletedNode))
            {
                // As for a cancelled provisioning: nothing is queued, so there is nothing that must be visible
                // standalone, and an item of its own would only announce that an account was not removed.
                Log.Warning(
                    "ReportDeletionDisconnections: No MvoDeleted outcome node found for MVO {MvoId}; CSO {CsoId} in system " +
                    "{SystemId}, left in place by export Synchronisation Rule {SyncRuleId}, will not be reported on the Activity",
                    disconnection.MetaverseObjectId, disconnection.ConnectedSystemObjectId, disconnection.ConnectedSystemId,
                    disconnection.SyncRuleId);
                continue;
            }

            csNameLookup.TryGetValue(disconnection.ConnectedSystemId, out var targetSystemName);
            var disconnectedCsoTypeName = typeNames.Resolve(disconnection.ConnectedSystemId, syncRuleId: disconnection.SyncRuleId);
            SyncOutcomeBuilder.AddChildOutcome(mvoDeletedNode.Rpei, mvoDeletedNode.Outcome,
                ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected,
                targetEntityId: disconnection.ConnectedSystemObjectId,
                targetEntityDescription: targetSystemName,
                detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(disconnection.ConnectedSystemId, disconnectedCsoTypeName),
                syncRuleId: disconnection.SyncRuleId,
                syncRuleName: disconnection.SyncRuleName);
            reportedCount++;
        }

        Log.Information(
            "FlushPendingMvoDeletionsAsync: Reported {Count} account(s) left in place by a Disconnect Deprovisioning Action on the Activity, nested under their MVO deletion",
            reportedCount);
    }

    /// <summary>
    /// Records the final staged reference-recall Pending Export for a referencing target Connected System
    /// Object, to be emitted as a single RPEI at end of run by <see cref="FlushDeferredRecallRpeisAsync"/>.
    /// Last write wins per CSO: the latest flush's Pending Export already carries every prior page's
    /// removals (delete-then-create merge), so re-staging the same CSO across pages must not accumulate
    /// duplicate RPEIs. Called once per staged Pending Export from <see cref="FlushPendingMvoDeletionsAsync"/>.
    /// </summary>
    /// <summary>
    /// Describes a Metaverse Object deletion as the cause of whatever it goes on to trigger (#1223), so an
    /// effect recorded against a different object, or on an item with no deletion outcome to parent onto, can
    /// still name the object whose deletion caused it.
    /// </summary>
    /// <param name="deletedMvo">The object being deleted.</param>
    /// <param name="rpei">The execution item recording the deletion, where outcome tracking recorded one.</param>
    /// <param name="outcome">The <c>MvoDeleted</c> outcome node, where one was recorded.</param>
    /// <param name="effectAttributeName">The reference attribute the cause acted through, where the seam knows
    /// one. Null on the deprovisioning path, which removes an account rather than a reference.</param>
    private CausalCause BuildDeletionCause(
        MetaverseObject deletedMvo,
        ActivityRunProfileExecutionItem? rpei,
        ActivityRunProfileExecutionItemSyncOutcome? outcome,
        string? effectAttributeName = null)
    {
        return new CausalCause
        {
            RunProfileExecutionItem = rpei,
            SyncOutcome = outcome,
            MetaverseObjectId = deletedMvo.Id,
            // Name, not NameOrId: the id is carried above, and the fallback would render the chain as
            // "<guid> was deleted" for an unnamed object.
            DisplayName = deletedMvo.Name,
            // Both nouns, curated on the type rather than derived: the chain says "1 User" or "10 Users"
            // depending on a cohort size computed at read time, which this edge cannot know.
            ObjectTypeName = deletedMvo.Type?.Name,
            ObjectTypePluralName = deletedMvo.Type?.PluralName,
            EffectAttributeName = effectAttributeName,
            ReasonCode = _mvoDeletionReasonCodes.GetValueOrDefault(deletedMvo.Id, CausalReasonCode.NotSet),
            // The system whose disconnection triggered the Deletion Rule, set on both the immediate and
            // grace-period paths by MarkMvoForDeletionAsync. This is the attribution an administrator cohorts
            // on: "10 removed because Yellowstone APAC disconnected".
            ConnectedSystemId = deletedMvo.DeletionTriggeredBySystemId,
            ConnectedSystemName = deletedMvo.DeletionTriggeredBySystemName
        };
    }

    /// <summary>
    /// Records a <c>GeneratedValueRetired</c> outcome under the <c>MvoDeleted</c> node of each deleted object whose
    /// generated values the deletion retired (#242, Phase 6). Runs inside <see cref="FlushPendingMvoDeletionsAsync"/>,
    /// while the page's items are still in memory. An object with no deletion node (outcome tracking off) records
    /// nothing; the register entry stands either way.
    /// </summary>
    private void RecordDeletionRetirementOutcomes(IReadOnlyList<GeneratedValueRetirement> retirements)
    {
        if (retirements.Count == 0)
            return;

        Log.Information("FlushPendingMvoDeletionsAsync: Retired {Count} generated value(s) held by deleted Metaverse Objects", retirements.Count);

        var deletedNodes = FindMvoDeletedOutcomeNodes();
        foreach (var retirement in retirements.Where(r => r.FromObjectId.HasValue && deletedNodes.ContainsKey(r.FromObjectId.Value)))
        {
            var (rpei, deletedNode) = deletedNodes[retirement.FromObjectId!.Value];
            SyncOutcomeBuilder.AddChildOutcome(rpei, deletedNode, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRetired,
                targetEntityId: retirement.FromObjectId,
                targetEntityDescription: deletedNode.TargetEntityDescription,
                detailMessage: $"{retirement.AttributeName}: {retirement.Value}");
        }
    }

    /// <summary>
    /// The <c>MvoDeleted</c> outcome nodes recorded for this page's deletions, keyed by the Metaverse Object
    /// each one deleted. Both deletion-triggering paths (obsoletion and out-of-scope disconnection) record one.
    /// </summary>
    /// <remarks>
    /// Callable only while the page's items are still in memory, which is the case for everything running
    /// inside <see cref="FlushPendingMvoDeletionsAsync"/>: the raw-SQL flush clears
    /// <c>_activity.RunProfileExecutionItems</c> afterwards. Consumers that need these nodes later must hold
    /// the references (as <see cref="CausalCause"/> does), not re-scan.
    /// </remarks>
    private Dictionary<Guid, (ActivityRunProfileExecutionItem Rpei, ActivityRunProfileExecutionItemSyncOutcome Outcome)> FindMvoDeletedOutcomeNodes()
    {
        var nodes = new Dictionary<Guid, (ActivityRunProfileExecutionItem Rpei, ActivityRunProfileExecutionItemSyncOutcome Outcome)>();
        foreach (var rpei in _activity.RunProfileExecutionItems)
        {
            foreach (var outcome in rpei.SyncOutcomes.Where(o =>
                o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted && o.TargetEntityId.HasValue))
            {
                nodes[outcome.TargetEntityId!.Value] = (rpei, outcome);
            }
        }

        return nodes;
    }

    protected void StageDeferredRecallRpei(
        PendingExport stagedPendingExport,
        string? displayName,
        IReadOnlyCollection<CausalCause> causes)
    {
        if (!stagedPendingExport.ConnectedSystemObjectId.HasValue)
            return;

        var csoId = stagedPendingExport.ConnectedSystemObjectId.Value;
        _deferredRecallRpeisByCsoId[csoId] = (stagedPendingExport, displayName);

        if (causes.Count == 0)
            return;

        // Causes ACCUMULATE where the Pending Export above is overwritten (#1223). The two are staged by the
        // same call but have opposite merge rules, and getting this wrong is silent: the final page's Pending
        // Export already carries every earlier page's removals, so last-write-wins is right for it, whereas
        // each page contributes different deleted members and keeping only the last page's causes would
        // attribute a ten-member removal to whichever handful was processed last.
        //
        // Deduplicated by object AND attribute, not by object alone. A Group that references the same deleted
        // User through both Static Members and Owners loses two distinct references, and the chain names the
        // attribute each removal happened on, so collapsing them on object id would report one removal where
        // two happened and attribute it to whichever attribute was staged last.
        if (!_deferredRecallCausesByCsoId.TryGetValue(csoId, out var accumulated))
        {
            accumulated = [];
            _deferredRecallCausesByCsoId[csoId] = accumulated;
        }

        foreach (var cause in causes.Where(c => c.MetaverseObjectId.HasValue))
            accumulated[(cause.MetaverseObjectId!.Value, cause.EffectAttributeName)] = cause;
    }

    /// <summary>
    /// Emits the reference-recall Pending Export RPEIs accumulated across every page's
    /// <see cref="FlushPendingMvoDeletionsAsync"/>, exactly one per referencing target Connected System
    /// Object (deduplicated in <see cref="_deferredRecallRpeisByCsoId"/>), then persists them through the
    /// normal RPEI flush. Called once at end of run by each sync processor. Emitting here rather than per
    /// page-flush is what collapses a group whose deleted members spanned many pages from many Pending
    /// Export RPEIs to one; the retained Pending Export is the final flush's, which the delete-then-create
    /// merge guarantees already carries every page's removals. Also populates the external-ID and object
    /// type snapshots (one Summary-tier lookup for all referencing CSOs) so each RPEI stays self-describing
    /// if its group CSO is later deleted, and persists the Pending Export id (previously dropped).
    /// </summary>
    protected async Task FlushDeferredRecallRpeisAsync()
    {
        if (_deferredRecallRpeisByCsoId.Count == 0)
            return;

        using var span = Diagnostics.Sync.StartSpan("FlushDeferredRecallRpeis");
        span.SetTag("recallRpeiCount", _deferredRecallRpeisByCsoId.Count);

        // One Summary-tier lookup of the referencing CSOs' external id and object type (no attribute-value
        // collections materialised, so it is cheap even for large-membership group CSOs).
        var csoSnapshots = await _syncRepo.GetConnectedSystemObjectDisplaySnapshotsAsync(_deferredRecallRpeisByCsoId.Keys.ToList());

        // Build CS ID -> name lookup once for this flush (same in-memory pattern as the Detailed-mode
        // Pending Export outcomes above): no database round trip, since _recallExportEvaluationCache's
        // export rules are already loaded for the whole run and cover every target Connected System, not
        // just the currently-syncing _connectedSystem (a recall Pending Export can target ANY system that
        // has an export rule referencing the deleted object, not only the one this sync run is processing).
        var csNameLookup = _recallExportEvaluationCache?.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .Where(sr => sr.ConnectedSystem != null)
            .GroupBy(sr => sr.ConnectedSystemId)
            .ToDictionary(g => g.Key, g => g.First().ConnectedSystem.Name)
            ?? new Dictionary<int, string>();

        var recallQueueingStamps = new List<(Guid PendingExportId, Guid QueuedByRunProfileExecutionItemId)>();

        foreach (var (csoId, (stagedPendingExport, displayName)) in _deferredRecallRpeisByCsoId)
        {
            csoSnapshots.TryGetValue(csoId, out var snapshot);
            var recallRpei = new ActivityRunProfileExecutionItem
            {
                Id = TimeOrderedIds.New(),
                ObjectChangeType = ObjectChangeType.PendingExport,
                ConnectedSystemObjectId = csoId,
                PendingExportId = stagedPendingExport.Id,
                DisplayNameSnapshot = displayName,
                ExternalIdSnapshot = snapshot?.ExternalId,
                ObjectTypeSnapshot = snapshot?.TypeName
            };

            ActivityRunProfileExecutionItemSyncOutcome? effectOutcome = null;
            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            {
                // TargetEntityDescription on a PendingExportCreated outcome is contractually the TARGET
                // Connected System's name (matching every other PendingExportCreated call site), not the
                // referencing object's own display name (DisplayNameSnapshot is that; kept above for its
                // own, unrelated purpose of identifying the referencing CSO after it is later deleted).
                csNameLookup.TryGetValue(stagedPendingExport.ConnectedSystemId, out var targetSystemName);
                var recallOutcome = SyncOutcomeBuilder.AddRootOutcome(recallRpei,
                    SyncOutcomeTypes.ForPendingExport(stagedPendingExport),
                    targetEntityId: stagedPendingExport.Id,
                    targetEntityDescription: targetSystemName,
                    detailCount: stagedPendingExport.AttributeValueChanges.Count,
                    // snapshot.TypeName is the recalled object's own type, already loaded above for
                    // ObjectTypeSnapshot: an exact value rather than the approximate per-system lookup used
                    // where no snapshot of the specific CSO is already in hand.
                    detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(stagedPendingExport.ConnectedSystemId, snapshot?.TypeName),
                    stagedChangeType: stagedPendingExport.ChangeType);
                await SnapshotPendingExportChangesAsync(recallOutcome, stagedPendingExport);
                effectOutcome = recallOutcome;
            }

            // Record what caused this removal (#1223). Nothing else can: this item belongs to the referencing
            // group, while its cause is the deletion of a different object, recorded on a different item in a
            // different Connected System. The edges ride the item's own flush, so they cannot outlive it.
            if (_deferredRecallCausesByCsoId.TryGetValue(csoId, out var causes))
            {
                foreach (var cause in causes.Values)
                    recallRpei.CausalEdges.Add(cause.ToEdge(CausalEdgeType.MetaverseObjectDeletionCausedReferenceRemoval, effectOutcome));
            }

            // Queueing provenance (#1223): this item is what queued the removal export, and the export must
            // record that so the run carrying it out later can chain back here, where the edges above name
            // the deleted members. The Pending Export rows were persisted pages ago, hence the set-once
            // fix-up below rather than a pre-persist stamp.
            recallQueueingStamps.Add((stagedPendingExport.Id, recallRpei.Id));
            stagedPendingExport.RecordStager(recallRpei.Id);

            _activity.RunProfileExecutionItems.Add(recallRpei);
        }

        await _syncRepo.SetPendingExportQueueingItemsAsync(recallQueueingStamps);

        _deferredRecallRpeisByCsoId.Clear();
        _deferredRecallCausesByCsoId.Clear();
        await FlushHistoryAsync();
        span.SetSuccess();
    }

    /// <summary>
    /// Per-MVO fallback for <see cref="FlushPendingMvoDeletionsAsync"/>: processes each deletion
    /// individually so a failure on one object cannot sink the rest of the page, matching the
    /// pre-#993 behaviour. A failed object is marked with <c>LastConnectorDisconnectedDate</c> so
    /// housekeeping retries it. Returns the IDs of the MVOs that were actually deleted.
    /// </summary>
    /// <remarks>
    /// Inside the page's transaction (#2848) each object runs from savepoints of its own, so a failure undoes that
    /// object's writes alone and leaves the transaction usable for the rest: one before its deprovisioning is evaluated,
    /// and one before it is deleted, so an object whose deletion fails keeps the deprovisioning it staged, as it did when
    /// each write committed on its own. Its evaluation records into a working set of its own, merged into the flush's only
    /// once the evaluation stands, so a rolled-back evaluation leaves nothing behind it to report. Without a transaction
    /// (the in-memory store) there are no savepoints, every write lands as it is made, and the evaluation records into the
    /// flush's working set directly, as it always has.
    /// </remarks>
    /// <param name="deletionsToProcess">The deletion candidates and their pre-recall attribute value snapshots.</param>
    /// <param name="deletePendingExports">Collects the delete Pending Exports this path ensures, keyed by Pending
    /// Export id, so the caller can report them on the Activity (#1044). A Pending Export ensured for an object
    /// whose deletion then failed is still collected: the export is staged and pending, so an administrator must
    /// see it.</param>
    /// <param name="exportEvaluationWorkingSet">The flush's working set (#288 Phase 1a). Without a transaction it carries
    /// the Delete Pending Exports the failed bulk attempt already staged, so this fallback reuses them without re-reading
    /// the flush's own writes from the database; inside one the bulk attempt was rolled back, and it starts empty.</param>
    private async Task<List<Guid>> ProcessMvoDeletionsIndividuallyAsync(
        List<(MetaverseObject Mvo, List<MetaverseObjectAttributeValue> FinalAttributeValues)> deletionsToProcess,
        Dictionary<Guid, PendingExport> deletePendingExports,
        ExportEvaluationWorkingSet exportEvaluationWorkingSet,
        List<GeneratedValueRetirement> retirements)
    {
        var deletedMvoIds = new List<Guid>();
        foreach (var (mvo, finalAttributeValues) in deletionsToProcess)
        {
            var evaluationSavepoint = await _syncRepo.CreateSavepointAsync();
            var objectWorkingSet = evaluationSavepoint == null ? exportEvaluationWorkingSet : new ExportEvaluationWorkingSet();
            ISyncRepositorySavepoint? deletionSavepoint = null;
            var stagedExportIds = new List<Guid>();
            try
            {
                // Create delete Pending Exports for CSOs whose export Synchronisation Rule action
                // is Delete (issue #655). This handles WhenAuthoritativeSourceDisconnected where
                // target CSOs still exist. Recall cache: Q3 does not apply to deletions.
                var deleteExports = await _syncServer.EvaluateMvoDeletionAsync(
                    mvo, _recallExportEvaluationCache, objectWorkingSet);
                if (deleteExports.Count > 0)
                {
                    foreach (var deleteExport in deleteExports)
                    {
                        deletePendingExports[deleteExport.Id] = deleteExport;
                        stagedExportIds.Add(deleteExport.Id);
                    }

                    Log.Information(
                        "ProcessMvoDeletionsIndividuallyAsync: Created {Count} delete Pending Exports for MVO {MvoId}",
                        deleteExports.Count, mvo.Id);
                }

                if (evaluationSavepoint != null)
                {
                    // The evaluation stands: what it recorded joins the flush's working set, and the deletion gets a
                    // savepoint of its own, so its failure keeps the deprovisioning staged above.
                    exportEvaluationWorkingSet.MergeFrom(objectWorkingSet);
                    deletionSavepoint = await _syncRepo.CreateSavepointAsync();
                }

                // Delete the MVO, passing initiator info and the snapshotted final attribute values
                // (captured before attribute recall removed them from the MVO)
                retirements.AddRange(await _syncServer.DeleteMetaverseObjectAsync(mvo, _activity, finalAttributeValues));
                deletedMvoIds.Add(mvo.Id);
                Log.Information(
                    "ProcessMvoDeletionsIndividuallyAsync: Deleted MVO {MvoId}",
                    mvo.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Log error but continue with other deletions
                // Set LastConnectorDisconnectedDate as fallback so housekeeping can retry
                Log.Error(ex,
                    "ProcessMvoDeletionsIndividuallyAsync: Failed to delete MVO {MvoId}, marking for housekeeping retry",
                    mvo.Id);

                if (deletionSavepoint != null)
                {
                    await deletionSavepoint.RollbackAsync();
                }
                else if (evaluationSavepoint != null)
                {
                    // The evaluation itself failed: undo it, and with it any Delete Pending Export it staged before the
                    // failure, which no longer exists to report.
                    await evaluationSavepoint.RollbackAsync();
                    foreach (var stagedExportId in stagedExportIds)
                        deletePendingExports.Remove(stagedExportId);
                }

                mvo.LastConnectorDisconnectedDate = DateTime.UtcNow;
                await _syncRepo.SetMetaverseObjectLastConnectorDisconnectedDateAsync(mvo.Id, mvo.LastConnectorDisconnectedDate.Value);
            }
        }

        return deletedMvoIds;
    }

    /// <summary>
    /// Creates MetaverseObjectChange records for all pending MVO changes in the current page batch.
    /// Called at page boundary after MVOs are persisted (so IDs are available).
    /// Respects the MVO change tracking feature flag.
    /// </summary>
    /// <param name="activeSyncRules">The active Synchronisation Rules for this Connected System (already
    /// loaded by the caller). Seeds the contributor-name cache so resolving a value contributed by one of
    /// them never reaches the database; a surviving contributor from another Connected System (after a
    /// recall or re-election) falls back to one batched repository lookup instead (#1519 follow-up).</param>
    protected async Task CreatePendingMvoChangeObjectsAsync(List<SyncRule> activeSyncRules)
    {
        if (_pendingMvoChanges.Count == 0)
            return;

        // Check feature flag
        var changeTrackingEnabled = await _syncServer.GetMvoChangeTrackingEnabledAsync();
        if (!changeTrackingEnabled)
        {
            _pendingMvoChanges.Clear();
            return;
        }

        using var span = Diagnostics.Sync.StartSpan("CreatePendingMvoChangeObjects");
        span.SetTag("changeCount", _pendingMvoChanges.Count);

        // Newly-created MetaverseObjectAttributeValue rows carry only ContributedBySyncRuleId (#1519 defect:
        // the ContributedBySyncRule navigation is never populated for a value the engine just built), so
        // AddAttributeValueChange cannot read a name from it. Seed the cache from the rules this run already
        // holds in memory, then resolve whatever remains (typically nothing, occasionally a surviving
        // contributor from another Connected System) with a single batched query for the whole page.
        var syncRuleNameCache = new SyncRuleNameResolverCache(_syncRepo, activeSyncRules);
        await syncRuleNameCache.WarmAsync(_pendingMvoChanges
            .SelectMany(pending => pending.Additions.Concat(pending.Removals))
            .Where(av => av.ContributedBySyncRuleId.HasValue && av.ContributedBySyncRule == null)
            .Select(av => av.ContributedBySyncRuleId!.Value));

        foreach (var (mvo, additions, removals, changeType, rpei, existingMvoChangeId, syncRuleId, syncRuleName) in _pendingMvoChanges)
        {
            // For cross-page merges, reuse the existing parent MvoChange id so the
            // attribute children FK-link to it. The parent row already exists in the
            // database; we must not INSERT another one under the unique-per-RPEI index.
            var change = new MetaverseObjectChange
            {
                Id = existingMvoChangeId ?? Guid.Empty,
                MetaverseObjectId = mvo.Id, // persisted above, so the id is real
                ChangeType = changeType,
                ChangeTime = DateTime.UtcNow,
                ChangeInitiatorType = MetaverseObjectChangeInitiatorType.SynchronisationRule,
                // Copy initiator info directly from Activity for self-contained audit trail
                InitiatedByType = _activity.InitiatedByType,
                InitiatedById = _activity.InitiatedById,
                InitiatedByName = _activity.InitiatedByName,
                // Link to RPEI for additional context (optional - RPEI may be cleaned up)
                ActivityRunProfileExecutionItem = rpei,
                ActivityId = _activity.Id,
                // The projecting Synchronisation Rule (#399), scalar id/name only: never the SyncRule
                // navigation, so this tracking context does not attach a rule graph. Null for every
                // change type other than Projected.
                SyncRuleId = syncRuleId,
                SyncRuleName = syncRuleName
            };

            // Create attribute change records for additions
            foreach (var addition in additions)
            {
                change.AddAttributeValueChange(addition, ValueChangeType.Add, syncRuleNameCache.Resolve);
            }

            // Create attribute change records for removals
            foreach (var removal in removals)
            {
                change.AddAttributeValueChange(removal, ValueChangeType.Remove, syncRuleNameCache.Resolve);
            }

            // Route to the appropriate persistence queue based on whether the parent
            // MvoChange already exists in the database.
            if (existingMvoChangeId.HasValue)
                _pendingMvoChangeAttributesToPersist.Add(change);
            else
                _pendingMvoChangesToPersist.Add(change);
        }

        _pendingMvoChanges.Clear();
        span.SetSuccess();
    }

    /// <summary>
    /// Attempts to find a Metaverse Object that matches the CSO using Object Matching Rules on any applicable Synchronisation Rules for this system and object type.
    /// </summary>
    /// <param name="activeSyncRules">The active Synchronisation Rules that contain all possible join rules to be evaluated.</param>
    /// <param name="connectedSystemObject">The Connected System Object to try and find a matching Metaverse Object for.</param>
    /// <returns>
    /// Whether a join was established, plus (#1620) the MvoDeletionCancelled facts from
    /// <see cref="EstablishJoinAsync"/> when the join cancelled a previously scheduled deletion; both null
    /// when no join was found or no deletion was cancelled. Also the match the join was made on (#2052), so the
    /// Joined outcome can record the rule and value; null when no join was found.
    /// </returns>
    /// <exception cref="SyncJoinException">Thrown when a join cannot be established due to ambiguous match or existing join.</exception>
    /// <exception cref="InvalidDataException">Thrown if an unsupported join state is found preventing processing.</exception>
    protected async Task<(bool Joined, string? CancelledMvoDeletionDetailMessage, string? CancelledMvoDeletionPolicySnapshotJson, ImportMatch? JoinMatch)> AttemptJoinAsync(
        List<SyncRule> activeSyncRules, ConnectedSystemObject connectedSystemObject, IReadOnlyList<SyncRule>? allImportSyncRulesForType = null)
    {
        var isSimpleMode = _connectedSystem.ObjectMatchingRuleMode == ObjectMatchingRuleMode.ConnectedSystem;

        // Every in-scope import rule for this type is evaluated, in name order (#2823): rules load in no defined order, so
        // stopping at the first match would let the load order choose between identities the rules disagree on.
        var importSyncRules = SyncEngine.InNameOrder(activeSyncRules
                .Where(sr => sr.Direction == SyncRuleDirection.Import && sr.ConnectedSystemObjectTypeId == connectedSystemObject.TypeId))
            .ToList();

        // Whether another object would reach the join is decided by every import rule for the type, whatever this object's
        // own scope (#3327).
        var typeImportSyncRules = allImportSyncRulesForType ?? importSyncRules;

        // Simple mode: matching belongs to the Object Type, not the rule, so it is evaluated once. The join names the first
        // rule by name, or no rule when the type has none (joining needs no empty import rule).
        if (isSimpleMode)
        {
            // Only an Object Type an import rule covering the object is for is searched (#3391).
            var matchingRules = SyncEngine.SelectConnectedSystemModeMatchingRules(GetSimpleModeMatchingRules(connectedSystemObject.TypeId), importSyncRules);
            if (matchingRules.Count == 0)
                return (false, null, null, null);

            var match = await FindMatchingMvoForJoinAsync(connectedSystemObject, matchingRules);
            if (match == null)
                return (false, null, null, null);

            ThrowIfMetaverseObjectTypeConflict(importSyncRules, typeImportSyncRules, match.MetaverseObject);
            return await EstablishJoinAsync(connectedSystemObject, match.MetaverseObject,
                importSyncRules.FirstOrDefault(rule => rule.ResolveMetaverseObjectTypeId() == match.MetaverseObject.Type.Id), match,
                [(null, match)], typeImportSyncRules);
        }

        var matches = new List<ImportRuleMatch>();
        foreach (var importSyncRule in importSyncRules)
        {
            var matchingRules = importSyncRule.ObjectMatchingRules.ToList();
            if (matchingRules.Count == 0)
                continue;

            // Each rule's Object Matching Rules search the rule's own Metaverse Object Type.
            foreach (var rule in matchingRules)
                rule.MetaverseObjectType = importSyncRule.MetaverseObjectType;

            var match = await FindMatchingMvoForJoinAsync(connectedSystemObject, matchingRules);
            if (match != null)
                matches.Add(new ImportRuleMatch(importSyncRule, match));
        }

        if (matches.Count == 0)
            return (false, null, null, null);

        // Rules that find different Metaverse Objects: JIM never chooses between them, so nothing is joined or projected.
        var disagreement = ObjectMatchingServer.DescribeImportRuleDisagreement(matches);
        if (disagreement != null)
            throw new SyncJoinException(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch, disagreement.MessageDetail)
            {
                MatchCandidates = disagreement.Candidates
            };

        ThrowIfMetaverseObjectTypeConflict(importSyncRules, typeImportSyncRules, matches[0].Match.MetaverseObject);

        // They agree: the join names the first matching rule by name.
        return await EstablishJoinAsync(connectedSystemObject, matches[0].Match.MetaverseObject, matches[0].SyncRule, matches[0].Match,
            [.. matches.Select(m => ((SyncRule?)m.SyncRule, m.Match))], typeImportSyncRules);
    }

    /// <summary>
    /// Refuses a join to a Metaverse Object that an import rule for another type also covers the object for (#3391): the
    /// next synchronisation would refuse to write to it, so the object is left unjoined and unprojected for the
    /// administrator to correct the rules.
    /// </summary>
    private static void ThrowIfMetaverseObjectTypeConflict(IReadOnlyCollection<SyncRule> inScopeImportRules, IReadOnlyCollection<SyncRule> importRules,
        MetaverseObject matched)
    {
        var conflicts = SyncEngine.GetMetaverseObjectTypeConflicts(inScopeImportRules, importRules, matched.Type);
        if (conflicts.Count > 0)
            throw new SyncJoinException(ActivityRunProfileExecutionItemErrorType.MetaverseObjectTypeConflict,
                SyncEngine.DescribeMetaverseObjectTypeConflict(conflicts, matched, joined: false));
    }

    /// <summary>
    /// Looks up, for the whole page at once, what Pass 2's import joins will ask the database (#2020): what each unjoined
    /// object's Object Matching Rules find, the Metaverse Objects the joins settle on, and their existing join counts in
    /// this Connected System. Run after Pass 1 and before Pass 2. A join then reads the batch instead of making up to
    /// three round trips of its own, which cost about 90 s of a first Full Synchronisation at Scale500k25kGroups.
    /// <para>
    /// Equivalent to the per-object queries because nothing on the synchronisation path writes Metaverse Objects, their
    /// values or the join columns between the page's load and its flush: the per-object queries would read exactly what
    /// the batch read. Two consequences hold either way, unchanged: a Metaverse Object projected earlier in the page is
    /// not in the database yet, so a later object on the page cannot match it; and what the page changes in memory (a
    /// pending disconnection, a join queued earlier in the page) is applied on top in <see cref="EstablishJoinAsync"/>,
    /// as it is to a per-object answer.
    /// </para>
    /// <para>
    /// Covers each unjoined, non-obsolete object with every list of rules its join can try: the type's own in simple
    /// mode, or each import Synchronisation Rule's for the type, whether or not the object turns out to be in its scope.
    /// Covering more than the join tries costs only the extra lookups; a join the batch does not cover queries as before.
    /// </para>
    /// </summary>
    protected async Task PrefetchJoinMatchesForPageAsync(List<SyncRule> activeSyncRules, IReadOnlyList<ConnectedSystemObject> page)
    {
        _joinMatchCandidates = null;
        var isSimpleMode = _connectedSystem.ObjectMatchingRuleMode == ObjectMatchingRuleMode.ConnectedSystem;
        if (!PrefetchJoinMatchesForTests || (activeSyncRules.Count == 0 && !isSimpleMode))
            return;

        var unjoined = page.Where(cso => cso.MetaverseObject == null && cso.Status != ConnectedSystemObjectStatus.Obsolete);
        var joins = new List<(ConnectedSystemObject ConnectedSystemObject, IReadOnlyList<ObjectMatchingRule> MatchingRules)>();
        if (isSimpleMode)
        {
            joins.AddRange(unjoined
                .Select(cso => (ConnectedSystemObject: cso, MatchingRules: (IReadOnlyList<ObjectMatchingRule>)GetSimpleModeMatchingRules(cso.TypeId)))
                .Where(join => join.MatchingRules.Count > 0));
        }
        else
        {
            var importSyncRulesByType = activeSyncRules
                .Where(sr => sr.Direction == SyncRuleDirection.Import && sr.ObjectMatchingRules.Count > 0)
                .ToLookup(sr => sr.ConnectedSystemObjectTypeId);

            // Each rule's Object Matching Rules search the rule's own Metaverse Object Type, as AttemptJoinAsync sets.
            foreach (var importSyncRule in importSyncRulesByType.SelectMany(group => group))
            {
                foreach (var rule in importSyncRule.ObjectMatchingRules)
                    rule.MetaverseObjectType = importSyncRule.MetaverseObjectType;
            }

            joins.AddRange(unjoined.SelectMany(cso => importSyncRulesByType[cso.TypeId]
                .Select(importSyncRule => (ConnectedSystemObject: cso, MatchingRules: (IReadOnlyList<ObjectMatchingRule>)importSyncRule.ObjectMatchingRules.ToList()))));
        }

        if (joins.Count > 0)
            _joinMatchCandidates = await _syncServer.PrefetchJoinMatchesForPageAsync(joins, _connectedSystem.Id);
    }

    /// <summary>
    /// Gets simple mode matching rules from the object type loaded in _objectTypes.
    /// </summary>
    private List<ObjectMatchingRule> GetSimpleModeMatchingRules(int? csoTypeId)
    {
        if (csoTypeId == null || _objectTypes == null)
            return new List<ObjectMatchingRule>();

        var objectType = _objectTypes.FirstOrDefault(ot => ot.Id == csoTypeId);
        return objectType?.ObjectMatchingRules?.ToList() ?? new List<ObjectMatchingRule>();
    }

    /// <summary>
    /// Calls the matching engine and translates MultipleMatchesException into SyncJoinException. Resolves
    /// the match through the page identity map (#1612): a matching-rule lookup is a separate database load
    /// from whatever CSO navigation already brought a Metaverse Object into this page (an obsoleting CSO's
    /// own MVO in Pass 1, an earlier join in Pass 2), and a separate load is the shape that CAN return a
    /// distinct CLR instance of the same row. On real PostgreSQL, JIM's single tracking DbContext already
    /// resolves both loads to one instance via EF's own identity map, so this is hardening against a future
    /// change to how Metaverse Objects are loaded, not a fix for an observed production defect (see
    /// <c>engineering/developer/diagrams/MVO_DELETION_AND_GRACE_PERIOD.md</c> > Same-Page Disconnect-Then-Rejoin
    /// Hardening). Resolving here means every downstream use of the returned Metaverse Object (join
    /// establishment, deletion-marker checks, attribute flow) sees the one canonical instance the page is
    /// tracking state on, regardless of how it was loaded.
    /// </summary>
    private async Task<ImportMatch?> FindMatchingMvoForJoinAsync(ConnectedSystemObject connectedSystemObject, List<ObjectMatchingRule> matchingRules)
    {
        try
        {
            var match = await _syncServer.FindMatchingMetaverseObjectAsync(connectedSystemObject, matchingRules, _joinMatchCandidates);
            return match == null ? null : match with { MetaverseObject = _mvoIdentityMap.Resolve(match.MetaverseObject) };
        }
        catch (JIM.Models.Exceptions.ObjectMatchingRuleFailedException ex)
        {
            // A rule that cannot be worked out stops the object (#2052). The SyncJoinException leaves
            // ProcessMetaverseObjectChangesAsync before projection is considered, so a broken rule cannot project a
            // duplicate identity; the object is retried on the next synchronisation.
            throw new SyncJoinException(ActivityRunProfileExecutionItemErrorType.ObjectMatchingRuleFailed, ex.Message);
        }
        catch (JIM.Models.Exceptions.MultipleMatchesException ex)
        {
            // The candidates are recorded with the item, so the message describes the collision rather than listing ids.
            throw new SyncJoinException(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch, ObjectMatchingServer.DescribeAmbiguityMessage(ex))
            {
                MatchCandidates = ex.Candidates
            };
        }
    }

    /// <summary>
    /// Validates join constraints and establishes the join between a CSO and MVO.
    /// </summary>
    /// <returns>
    /// Whether the join was established, plus (#1620) the MvoDeletionCancelled detail message and the
    /// carried-through decision-time policy snapshot when the join cancelled a previously scheduled
    /// deletion; both null for an ordinary join. Returned rather than attached to an outcome directly
    /// because the Joined root outcome this must be a child of is not always built here: it is built
    /// in-line when Attribute Flow accompanies the join, and by the caller (<see cref="ProcessActiveConnectedSystemObjectAsync"/>)
    /// when the join is the sole change, so the facts travel back through <see cref="MetaverseObjectChangeResult"/>
    /// to whichever site builds the root.
    /// </returns>
    /// <param name="matchesToCheck">Every match the join rests on, each with the import rule whose Object Matching Rule made
    /// it (null in Connected System mode), checked for other objects that share it (#3327).</param>
    /// <param name="importSyncRules">The import Synchronisation Rules for the object's type, whatever its scope.</param>
    private async Task<(bool Joined, string? CancelledMvoDeletionDetailMessage, string? CancelledMvoDeletionPolicySnapshotJson, ImportMatch? JoinMatch)> EstablishJoinAsync(
        ConnectedSystemObject connectedSystemObject, MetaverseObject mvo, SyncRule? joiningSyncRule, ImportMatch match,
        IReadOnlyList<(SyncRule? SyncRule, ImportMatch Match)> matchesToCheck, IReadOnlyList<SyncRule> importSyncRules)
    {
        // Another object on this page already took the place of this Metaverse Object's object waiting to be provisioned
        // (#3318). Refused as a second claim on one identity, before the count below, which a live in-memory count would
        // otherwise read as two joins.
        if (_replacedPendingProvisionings.Values.Any(replaced => replaced.Mvo.Id == mvo.Id))
            throw new SyncJoinException(
                ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin,
                $"Cannot join this Connected System Object to Metaverse Object ({mvo}) - another Connected System Object from this Connected System has already matched it in the same synchronisation page. " +
                $"Check for duplicate data in your source system, or review your Object Matching Rules for uniqueness.");

        // MVO must not already be joined to a Connected System Object in this Connected System. Joins are 1:1.
        // The count as the database holds it: the page's batch read it before Pass 2 (#2020), and nothing writes the join
        // columns before the page flush, so it is the count this query would read here. Asked here only for a Metaverse
        // Object the batch did not settle on.
        int existingCsoJoinCount;
        if (_joinMatchCandidates == null || !_joinMatchCandidates.TryGetJoinCount(mvo.Id, out existingCsoJoinCount))
        {
            using (Diagnostics.Sync.StartSpan("Join.ExistingJoinCount"))
                existingCsoJoinCount = await _syncRepo.GetConnectedSystemObjectCountByMvoAsync(_connectedSystem.Id, mvo.Id);
        }

        // Account for CSOs that have been disconnected in-memory but not yet flushed to the database.
        if (existingCsoJoinCount > 0 && _pendingDisconnectedMvoIds.Contains(mvo.Id))
        {
            var pendingDisconnectCount = _pendingDisconnectedMvoIds.Count(id => id == mvo.Id);
            existingCsoJoinCount -= pendingDisconnectCount;
            Log.Debug("EstablishJoinAsync: Adjusted existing join count for MVO {MvoId} from {DbCount} to {AdjustedCount} " +
                "(accounting for {PendingCount} pending disconnection(s) not yet flushed to database)",
                mvo.Id, existingCsoJoinCount + pendingDisconnectCount, existingCsoJoinCount, pendingDisconnectCount);
        }

        if (existingCsoJoinCount > 1)
            throw new InvalidDataException($"More than one CSO is already joined to the MVO {mvo} we found that matches the matching rules. This is not good!");

        // The one object it has here blocks the join, unless it is still waiting to be provisioned and its Create was never
        // accepted (#3318): an account restored in the target after JIM staged its recreation, say. The object this import
        // brought in is what the target holds for the person, so it takes the waiting object's place. Decided by the one
        // check the Sync Preview and the Object Matching tester also make (#3325), so they predict this refusal alike.
        var existingJoin = await ObjectMatchingServer.DecideExistingJoinAsync(
            _syncRepo, _connectedSystem.Id, mvo.Id, connectedSystemObject.TypeId, existingCsoJoinCount);
        if (existingJoin.Refused)
            throw new SyncJoinException(
                ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin,
                $"Cannot join this Connected System Object to Metaverse Object ({mvo}) - it already has a connector from this Connected System. " +
                $"Check for duplicate data in your source system, or review your Object Matching Rules for uniqueness.");
        var replacedPendingProvisioning = existingJoin.ReplacedPendingProvisioning;

        // Also reject if another CSO has already been queued to join this MVO earlier in this same page
        // (same Connected System) but not yet flushed to the database. The count query above round-trips
        // to the database, which in production cannot see an in-memory pending join, so without this check
        // two brand-new same-system CSOs that both match one MVO in a single page each read a count of zero,
        // both pass, and their join writes then collide on the filtered unique index as a raw 23505 at the
        // batch flush. That input is genuinely ambiguous (two source records claim one identity) and must
        // fail cleanly here. It is kept as a separate check rather than folded into existingCsoJoinCount, because that count
        // is the database's (read by the page's batch before Pass 2, #2020, or by the query above) and so never includes
        // a join made earlier in the page; this guard is the one place such a join is seen. (Only the in-memory test
        // repository's per-object count is live, so a join it was asked about directly reaches the == 1 branch first; the
        // object is refused either way.) The current CSO is not added to _pendingCsoJoinUpdates until after this guard
        // passes, so no self-exclusion applies.
        if (_pendingCsoJoinUpdates.Any(cso => cso.MetaverseObjectId == mvo.Id))
        {
            throw new SyncJoinException(
                ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin,
                $"Cannot join this Connected System Object to Metaverse Object ({mvo}) - another Connected System Object from this Connected System has already matched it in the same synchronisation page. " +
                $"Check for duplicate data in your source system, or review your Object Matching Rules for uniqueness.");
        }

        // Another unjoined object of this Connected System that its import rules would join matches this Metaverse Object
        // on the same rule (#3327): the person's main account and an administrator account carrying their employee ID, say.
        // Export matching stops on such a pair as ambiguous, so the join does too, whichever of the two the synchronisation
        // reached first: neither is joined, and each is reported naming the others. Checked after the existing join, which
        // keeps its own refusal. The SyncJoinException leaves before projection is considered, so no duplicate is projected.
        await ThrowIfSharedMatchAsync(connectedSystemObject, matchesToCheck, importSyncRules);

        // Establish the join. Every in-scope rule that matched found this Metaverse Object (#2823).
        connectedSystemObject.MetaverseObject = mvo;
        connectedSystemObject.MetaverseObjectId = mvo.Id;
        // Which Object Matching Rule found the match, and on what value (#2052), so the join can be explained.
        connectedSystemObject.RecordJoin(ConnectedSystemObjectJoinMethod.InboundMatching, joiningSyncRule, DateTime.UtcNow,
            match.Rule, match.MatchedValue);
        _pendingCsoJoinUpdates.Add(connectedSystemObject);
        mvo.ConnectedSystemObjects.Add(connectedSystemObject);

        if (replacedPendingProvisioning != null)
        {
            _replacedPendingProvisionings[connectedSystemObject.Id] = (replacedPendingProvisioning, mvo);
            Log.Information("EstablishJoinAsync: CSO {CsoId} joined MVO {MvoId} in place of CSO {WaitingCsoId}, which was waiting to be provisioned " +
                "and whose Create the target never accepted; the waiting CSO and its Create are removed at page flush (#3318).",
                connectedSystemObject.Id, mvo.Id, replacedPendingProvisioning.Id);
        }

        // If the MVO was marked for deletion (reconnection scenario), cancel the scheduled deletion only
        // when the rejoin falsifies the trigger condition under the configured mode semantics (#119): a
        // system whose rejoin does not undo the triggering disconnection must not rescue the object.
        string? cancelledMvoDeletionDetailMessage = null;
        string? cancelledMvoDeletionPolicySnapshotJson = null;
        if (mvo.LastConnectorDisconnectedDate.HasValue)
        {
            if (_syncEngine.ShouldCancelScheduledDeletion(mvo, connectedSystemObject.ConnectedSystemId))
            {
                Log.Information("EstablishJoinAsync: Clearing deletion markers for MVO {MvoId} as system {SystemId} has reconnected and the trigger condition no longer holds.",
                    mvo.Id, connectedSystemObject.ConnectedSystemId);

                // Capture the marker facts BEFORE ClearMvoDeletionMarkers wipes them (#1620), so the
                // causality tree can state what was cancelled and why. The policy snapshot travels
                // through unchanged; DeletionEligibleDate is computed from LastConnectorDisconnectedDate
                // and must be read here, before it is cleared below.
                cancelledMvoDeletionPolicySnapshotJson = mvo.DeletionPolicySnapshotJson;
                cancelledMvoDeletionDetailMessage = ConnectedSystemObjectObsoletionService.BuildMvoDeletionCancelledDetailMessage(
                    rejoiningSystemName: _connectedSystem.Name,
                    triggeringSystemName: mvo.DeletionTriggeredBySystemName,
                    deletionEligibleDate: mvo.DeletionEligibleDate,
                    deletionRule: mvo.Type?.DeletionRule,
                    triggerMode: mvo.Type?.DeletionTriggerMode);

                ClearMvoDeletionMarkers(mvo);
            }
            else
            {
                Log.Information("EstablishJoinAsync: MVO {MvoId} remains scheduled for deletion; system {SystemId} reconnecting does not cancel it under the configured trigger mode (triggered by system {TriggeringSystemId}).",
                    mvo.Id, connectedSystemObject.ConnectedSystemId, mvo.DeletionTriggeredBySystemId);
            }
        }

        Log.Debug("EstablishJoinAsync: Established join between CSO {CsoId} and MVO {MvoId}", connectedSystemObject.Id, mvo.Id);
        return (true, cancelledMvoDeletionDetailMessage, cancelledMvoDeletionPolicySnapshotJson, match);
    }

    /// <summary>
    /// Refuses a join another unjoined object of this Connected System shares (#3327), with an AmbiguousMatch error naming
    /// the other objects: see <c>ObjectMatchingServer.FindSharedImportMatchAsync</c>. Objects joined earlier in the page are
    /// passed over: the database shows them unjoined until the page flush, but they are no longer the identity's to claim.
    /// </summary>
    private async Task ThrowIfSharedMatchAsync(ConnectedSystemObject connectedSystemObject,
        IReadOnlyList<(SyncRule? SyncRule, ImportMatch Match)> matchesToCheck, IReadOnlyList<SyncRule> importSyncRules)
    {
        var objectType = _objectTypes?.FirstOrDefault(type => type.Id == connectedSystemObject.TypeId) ?? connectedSystemObject.Type;
        if (objectType == null)
            return;

        HashSet<Guid>? joinedInPage = null;
        bool IsPassedOver(Guid id)
        {
            joinedInPage ??= [.. _pendingCsoJoinUpdates.Select(cso => cso.Id)];
            return joinedInPage.Contains(id);
        }

        foreach (var (syncRule, match) in matchesToCheck)
        {
            var shared = await _syncServer.FindSharedImportMatchAsync(connectedSystemObject, match, _connectedSystem, objectType, importSyncRules,
                syncRule, IsPassedOver, _joinMatchCandidates, _sharedMatchExpressionIndexes);
            if (shared != null)
            {
                RecordSharedMatch(connectedSystemObject, match.MetaverseObject, shared);
                throw new SyncJoinException(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch,
                    ObjectMatchingServer.DescribeSharedImportMatchMessage(shared, _connectedSystem.Name))
                {
                    MatchCandidates = shared.Candidates
                };
            }
        }
    }

    /// <summary>
    /// Records, for the page flush, that the object and every object its shared match named were left unjoined beside each
    /// other for the Metaverse Object (#3334), so a later Delta Synchronisation that selects any of them processes the
    /// rest with it. The named objects are those the Activity item lists (at most
    /// <see cref="ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded"/>); one beyond them records its own when it
    /// is processed. A Metaverse Object not yet persisted (projected on this page) has no id to record.
    /// </summary>
    private void RecordSharedMatch(ConnectedSystemObject connectedSystemObject, MetaverseObject metaverseObject, SharedImportMatch shared)
    {
        if (metaverseObject.Id == Guid.Empty)
            return;

        _pendingSharedMatchRecords[connectedSystemObject.Id] = metaverseObject.Id;
        foreach (var candidate in shared.Candidates.Where(candidate => candidate.CandidateKind == MatchCandidateKind.ConnectedSystemObject))
            _pendingSharedMatchRecords[candidate.CandidateId] = metaverseObject.Id;
    }

    /// <summary>
    /// Attempts to create a Metaverse Object from the Connected System Object when an in-scope Synchronisation Rule for the
    /// object type has Projection enabled. Every projecting rule takes part (#2823): see <see cref="ISyncEngine.EvaluateProjection"/>.
    /// </summary>
    /// <param name="activeSyncRules">The active Synchronisation Rules that contain projection and Attribute Flow information.</param>
    /// <param name="connectedSystemObject">The Connected System Object to attempt to project to the Metaverse.</param>
    /// <param name="projectionSyncRule">Set to the Synchronisation Rule that caused the projection when one occurred, for sync outcome attribution (#1085); null otherwise.</param>
    /// <returns>True if projection occurred, false otherwise.</returns>
    /// <exception cref="SyncJoinException">Thrown when projecting rules disagree on the Metaverse Object Type.</exception>
    protected bool AttemptProjection(List<SyncRule> activeSyncRules, ConnectedSystemObject connectedSystemObject, out SyncRule? projectionSyncRule)
    {
        var decision = _syncEngine.EvaluateProjection(connectedSystemObject, activeSyncRules);
        projectionSyncRule = decision.ShouldProject ? decision.ProjectionSyncRule : null;

        // In-scope rules disagree on what kind of object this is (#2823): JIM does not guess, so the object is reported
        // and nothing is projected. It is retried on the next synchronisation, once the rules agree.
        if (decision.IsConflict)
            throw new SyncJoinException(ActivityRunProfileExecutionItemErrorType.ProjectionTypeConflict,
                SyncEngine.DescribeProjectionTypeConflict(decision.ConflictingRules));

        if (!decision.ShouldProject)
            return false;

        // Apply the projection decision: create MVO and link to CSO.
        // Note: Do NOT assign Id here - let it remain Guid.Empty so that
        // ProcessMetaverseObjectChangesAsync knows to call CreateMetaverseObjectAsync.
        var mvo = new MetaverseObject();
        mvo.Type = decision.MetaverseObjectType!;
        connectedSystemObject.MetaverseObject = mvo;
        mvo.ConnectedSystemObjects.Add(connectedSystemObject);
        connectedSystemObject.RecordJoin(ConnectedSystemObjectJoinMethod.Projection, decision.ProjectionSyncRule, DateTime.UtcNow);

        return true;
    }

    /// <summary>
    /// Queues the Metaverse Object for export evaluation when it has just gained or lost a join to an Object Type that an
    /// export rule's connection criterion names (#2021): its scope for that rule may have moved although no attribute
    /// changed (a person leaving one forest loses their contact in the other). Merges into an evaluation already queued
    /// for the object, so it is evaluated once. A Metaverse Object queued for immediate deletion is skipped at evaluation,
    /// as any other is.
    /// </summary>
    private void QueueConnectionScopeEvaluation(ConnectedSystemObject connectedSystemObject, MetaverseObject? metaverseObject)
    {
        if (metaverseObject == null || _exportEvaluationCache == null ||
            !_exportEvaluationCache.ConnectionCriteriaObjectTypeIds.Contains(connectedSystemObject.TypeId))
            return;

        MergeOrAddPendingExportEvaluation(metaverseObject, [], null);
    }

    /// <summary>
    /// Queues the Metaverse Object for export evaluation when it has just gained a join to an Object Type an enabled export
    /// rule writes to (#3170), even though no attribute changed. The evaluation records coverage for the rule and makes the
    /// full send, so the rule can deprovision the account when the person later leaves its scope. See
    /// <see cref="SyncEngine.JoinNeedsExportEvaluation"/>.
    /// </summary>
    private void QueueJoinCoverageEvaluation(ConnectedSystemObject connectedSystemObject, MetaverseObject? metaverseObject)
    {
        if (metaverseObject == null || _exportEvaluationCache == null ||
            !SyncEngine.JoinNeedsExportEvaluation(connectedSystemObject.TypeId, _exportEvaluationCache.ExportTargetObjectTypeIds))
            return;

        MergeOrAddPendingExportEvaluation(metaverseObject, [], null);
    }

    /// <summary>
    /// Assigns values to a Metaverse Object, from a Connected System Object using a Synchronisation Rule.
    /// Merges changed attributes and removals into an existing Pending Export evaluation entry for the given MVO,
    /// or adds a new entry if none exists. This prevents silently dropping reference attribute changes when
    /// scalar changes have already been queued for the same MVO.
    /// </summary>
    protected void MergeOrAddPendingExportEvaluation(
        MetaverseObject mvo,
        List<MetaverseObjectAttributeValue> changedAttributes,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes)
    {
        var existingIndex = _pendingExportEvaluations.FindIndex(e => e.Mvo == mvo);
        if (existingIndex >= 0)
        {
            // Merge: ChangedAttributes is a List (reference type) so AddRange mutates the existing list
            _pendingExportEvaluations[existingIndex].ChangedAttributes.AddRange(changedAttributes);

            if (removedAttributes != null)
            {
                var existing = _pendingExportEvaluations[existingIndex];
                if (existing.RemovedAttributes != null)
                {
                    foreach (var removed in removedAttributes)
                        existing.RemovedAttributes.Add(removed);
                }
                else
                {
                    // Replace tuple entry to add the removedAttributes set
                    _pendingExportEvaluations[existingIndex] = (existing.Mvo, existing.ChangedAttributes, removedAttributes);
                }
            }
        }
        else
        {
            _pendingExportEvaluations.Add((mvo, changedAttributes, removedAttributes));
        }
    }

    /// <summary>
    /// Snapshots the Pending Export's attribute changes onto the outcome node as a
    /// <see cref="ConnectedSystemObjectChange"/> record. This enables the Causality Tree to
    /// render attribute detail for PendingExportCreated outcomes even after the PendingExport
    /// is deleted during export confirmation.
    /// </summary>
    /// <remarks>
    /// For reference attributes, resolves MVO GUIDs stored in <see cref="PendingExportAttributeValueChange.UnresolvedReferenceValue"/>
    /// to their corresponding stub CSOs in the target Connected System. This allows the Causality Tree
    /// to render meaningful identifiers (External ID / Secondary External ID / CSO ID) instead of
    /// raw MVO GUIDs with a misleading "unresolved reference" icon.
    /// </remarks>
    private async Task SnapshotPendingExportChangesAsync(
        ActivityRunProfileExecutionItemSyncOutcome outcome,
        PendingExport pendingExport)
    {
        if (!_csoChangeTrackingEnabled || pendingExport.AttributeValueChanges.Count == 0)
            return;

        using var snapshotSpan = Diagnostics.Sync.StartSpan("SnapshotPendingExportChanges")
            .SetTag("changeCount", pendingExport.AttributeValueChanges.Count);

        // Name each Metaverse Object a reference points at by its object in the target Connected System.
        Dictionary<Guid, string>? referenceDisplayIdentifiers = null;
        var mvoGuids = ExportChangeHistoryBuilder.GetUnresolvedReferenceMetaverseObjectIds(pendingExport.AttributeValueChanges);

        if (mvoGuids.Count > 0)
        {
            using var resolveSpan = Diagnostics.Sync.StartSpan("Snapshot.ResolveReferences").SetTag("referenceCount", mvoGuids.Count);
            // First, the provisioning objects this page has collected for batch creation (FlushPendingExportOperationsAsync),
            // which are not in the database yet. Only their names are taken, so nothing here can reach them. Each is tested
            // against a set (#2861): a list scan cost every provisioning object one comparison per member of the group,
            // about 0.9 billion comparisons across a 500,000-object initial load.
            referenceDisplayIdentifiers = new Dictionary<Guid, string>();
            if (_provisioningCsosToCreate.Count > 0)
            {
                var referencedMvoIds = mvoGuids.ToHashSet();
                foreach (var cso in _provisioningCsosToCreate.Where(cso => cso.MetaverseObjectId.HasValue
                             && cso.ConnectedSystemId == pendingExport.ConnectedSystemId
                             && referencedMvoIds.Contains(cso.MetaverseObjectId.Value)))
                {
                    referenceDisplayIdentifiers.TryAdd(cso.MetaverseObjectId!.Value, ExportChangeHistoryBuilder.GetCsoDisplayIdentifier(cso));
                }
            }

            // Then the names this run has already found, and this page's lookups that found none; only Metaverse Objects
            // not known either way reach the database (objects created in a previous run, or whose name this run has not
            // needed yet).
            var connectedSystemId = pendingExport.ConnectedSystemId;
            var notYetLookedUp = new List<Guid>();
            foreach (var mvoGuid in mvoGuids.Where(g => !referenceDisplayIdentifiers.ContainsKey(g)))
            {
                if (!_snapshotReferenceNames.TryGet(mvoGuid, connectedSystemId, out var known))
                    notYetLookedUp.Add(mvoGuid);
                else if (known != null)
                    referenceDisplayIdentifiers.TryAdd(mvoGuid, known);
            }

            if (notYetLookedUp.Count > 0)
            {
                // The identifiers alone, not the objects (#2598): loading a referenced group whole brought every member value.
                Dictionary<Guid, string> found;
                using (Diagnostics.Sync.StartSpan("Snapshot.LoadReferencedObjects").SetTag("count", notYetLookedUp.Count))
                    found = await _syncRepo.GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync(notYetLookedUp, connectedSystemId);
                foreach (var mvoGuid in notYetLookedUp)
                {
                    if (found.TryGetValue(mvoGuid, out var identifier))
                    {
                        _snapshotReferenceNames.RecordFound(mvoGuid, connectedSystemId, identifier);
                        referenceDisplayIdentifiers.TryAdd(mvoGuid, identifier);
                    }
                    else
                    {
                        _snapshotReferenceNames.RecordMiss(mvoGuid, connectedSystemId);
                    }
                }

                // Some references may remain unresolved if the referenced objects haven't been
                // processed yet on this page (e.g. a group is synced before its member users).
                // These will appear as raw MVO GUIDs in the Causality Tree — a cosmetic limitation
                // of snapshot-time resolution. The references themselves are correct and will be
                // resolved during export execution.
            }
        }

        using var buildSpan = Diagnostics.Sync.StartSpan("Snapshot.Build");
        var change = ExportChangeHistoryBuilder.BuildFromPendingExport(
            pendingExport,
            _activity.InitiatedByType,
            _activity.InitiatedById,
            _activity.InitiatedByName,
            referenceDisplayIdentifiers);

        // Deletion-cascade and reference-recall Pending Exports are created with the Connected System
        // Object FK only (never the navigation property), so the builder cannot infer the object the
        // change belongs to. Carry the FK across, matching the housekeeping Activity's folding, or the
        // Causality Tree's attribute detail would be orphaned from its object.
        change.ConnectedSystemObjectId ??= pendingExport.ConnectedSystemObjectId;

        outcome.ConnectedSystemObjectChange = change;
    }

    /// <summary>
    /// Post-page resolution pass for Pending Export reference snapshots.
    /// Called after <see cref="FlushPendingExportOperationsAsync"/> has persisted all provisioning CSOs
    /// but before <see cref="FlushHistoryAsync"/> persists RPEIs with their CSO change snapshots.
    /// </summary>
    /// <remarks>
    /// During per-object processing, <see cref="SnapshotPendingExportChangesAsync"/> may not be able to resolve
    /// all MVO GUID references because referenced objects haven't been processed yet on the page
    /// (e.g. a group is synced before its member users). At this point, all provisioning CSOs for the page
    /// have been created (either in-memory or persisted to the database), so we can resolve the remaining
    /// references by querying the database.
    /// </remarks>
    protected async Task ResolvePendingExportReferenceSnapshotsAsync()
    {
        if (!_csoChangeTrackingEnabled)
            return;

        // Collect all unresolved MVO GUIDs from Pending Export snapshots across all RPEIs on this page
        var unresolvedByCs = new Dictionary<int, HashSet<Guid>>();
        var unresolvedValueChanges = new List<(ConnectedSystemObjectChangeAttributeValue ValueChange, int ConnectedSystemId, Guid MvoGuid)>();

        foreach (var rpei in _activity.RunProfileExecutionItems)
        {
            foreach (var outcome in rpei.SyncOutcomes)
            {
                if (outcome.ConnectedSystemObjectChange == null)
                    continue;

                var change = outcome.ConnectedSystemObjectChange;
                foreach (var attrChange in change.AttributeChanges)
                {
                    if (attrChange.AttributeType != AttributeDataType.Reference)
                        continue;

                    foreach (var valueChange in attrChange.ValueChanges)
                    {
                        // Only process string values that look like MVO GUIDs and aren't already resolved
                        if (valueChange.IsPendingExportStub || valueChange.ReferenceValueId != null)
                            continue;

                        if (!string.IsNullOrEmpty(valueChange.StringValue)
                            && Guid.TryParse(valueChange.StringValue, out var mvoGuid))
                        {
                            if (!unresolvedByCs.TryGetValue(change.ConnectedSystemId, out var guidSet))
                            {
                                guidSet = new HashSet<Guid>();
                                unresolvedByCs[change.ConnectedSystemId] = guidSet;
                            }
                            guidSet.Add(mvoGuid);
                            unresolvedValueChanges.Add((valueChange, change.ConnectedSystemId, mvoGuid));
                        }
                    }
                }
            }
        }

        if (unresolvedValueChanges.Count == 0)
            return;

        // Resolve each Connected System's MVO GUIDs from the names this run has already found (the page's provisioning
        // objects among them, #2939), then batch-resolve the rest to the identifiers alone (#2598). A lookup that finds
        // none is not recorded: this pass runs once a page, after its objects are written.
        var resolvedLookup = new Dictionary<(int CsId, Guid MvoGuid), string>();
        foreach (var (csId, mvoGuids) in unresolvedByCs)
        {
            var notYetLookedUp = new List<Guid>();
            foreach (var mvoGuid in mvoGuids)
            {
                if (_snapshotReferenceNames.TryGet(mvoGuid, csId, out var known) && known != null)
                    resolvedLookup[(csId, mvoGuid)] = known;
                else
                    notYetLookedUp.Add(mvoGuid);
            }

            if (notYetLookedUp.Count == 0)
                continue;

            var resolved = await _syncRepo.GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync(notYetLookedUp, csId);
            foreach (var (mvoGuid, identifier) in resolved)
            {
                _snapshotReferenceNames.RecordFound(mvoGuid, csId, identifier);
                resolvedLookup[(csId, mvoGuid)] = identifier;
            }
        }

        if (resolvedLookup.Count == 0)
            return;

        // Update the unresolved value changes with resolved display identifiers
        var resolvedCount = 0;
        foreach (var (valueChange, csId, mvoGuid) in unresolvedValueChanges)
        {
            if (resolvedLookup.TryGetValue((csId, mvoGuid), out var identifier))
            {
                valueChange.StringValue = identifier;
                valueChange.IsPendingExportStub = true;
                resolvedCount++;
            }
        }

        Log.Debug("ResolvePendingExportReferenceSnapshotsAsync: Resolved {ResolvedCount} of {TotalCount} " +
            "previously unresolved Pending Export reference snapshots across {CsCount} Connected System(s)",
            resolvedCount, unresolvedValueChanges.Count, unresolvedByCs.Count);
    }

    /// <summary>
    /// Turns an Attribute Flow error into the execution item's error type and message. One place, so the two call
    /// sites (inbound flow and export evaluation) cannot describe the same fault differently, and so a new
    /// <see cref="AttributeFlowErrorKind"/> has exactly one place to be worded.
    /// </summary>
    /// <param name="error">The error the flow recorded.</param>
    /// <param name="exporting">True when describing an export, which generates no Pending Export rather than flowing no value.</param>
    /// <param name="targetSystemName">The Connected System being exported to, named in the message; null when importing.</param>
    private static (ActivityRunProfileExecutionItemErrorType ErrorType, JimMessage Message) DescribeAttributeFlowError(
        AttributeFlowError error, bool exporting, string? targetSystemName)
    {
        var errorType = error.Kind switch
        {
            AttributeFlowErrorKind.ExpressionMissingInput => ActivityRunProfileExecutionItemErrorType.ExpressionMissingInput,
            AttributeFlowErrorKind.GeneratedBaseNotSingleValue => ActivityRunProfileExecutionItemErrorType.ExpressionEvaluationError,
            AttributeFlowErrorKind.ExpressionResultNotConvertible => ActivityRunProfileExecutionItemErrorType.ExpressionEvaluationError,
            AttributeFlowErrorKind.DatesCollapseAtTargetResolution => ActivityRunProfileExecutionItemErrorType.DatesCollapseAtTargetResolution,
            AttributeFlowErrorKind.CredentialAttributeTarget => ActivityRunProfileExecutionItemErrorType.CredentialAttributeNotExported,
            _ => ActivityRunProfileExecutionItemErrorType.MultiValuedToSingleValued
        };

        return (errorType, ActivityMessage.DescribeAttributeFlowError(error, exporting, targetSystemName));
    }

    /// <summary>
    /// Does not perform any delta processing. This is for MVO create scenarios where there are not MVO attribute values already.
    /// </summary>
    /// <param name="connectedSystemObject">The source Connected System Object to map values from.</param>
    /// <param name="syncRule">The Synchronisation Rule to use to determine which attributes, and how should be assigned to the Metaverse Object.</param>
    /// <param name="skipReferenceAttributes">If true, skip reference attributes (they will be processed in a second pass after all MVOs exist).</param>
    /// <param name="onlyReferenceAttributes">If true, process ONLY reference attributes (for deferred second pass). Takes precedence over skipReferenceAttributes.</param>
    /// <exception cref="InvalidDataException">Can be thrown if a Synchronisation Rule Mapping Source is not properly formed.</exception>
    /// <exception cref="NotImplementedException">Will be thrown whilst Functions have not been implemented, but are being used in the Synchronisation Rule.</exception>
    protected List<AttributeFlowError> ProcessInboundAttributeFlow(ConnectedSystemObject connectedSystemObject, SyncRule syncRule, bool skipReferenceAttributes = false, bool onlyReferenceAttributes = false, bool isFinalReferencePass = false,
        Func<ConnectedSystemObjectAttributeValue, bool>? cannotResolveThisRun = null)
    {
        if (_objectTypes == null)
            throw new MissingMemberException("_objectTypes is null!");

        return _syncEngine.FlowInboundAttributes(connectedSystemObject, syncRule, _objectTypes, _expressionEvaluator, skipReferenceAttributes, onlyReferenceAttributes, isFinalReferencePass, _attributePriorityContext,
            cannotResolveThisRun);
    }

    /// <summary>
    /// Starts a synchronisation page for contributor re-election's joined-object reads (#3059): the objects of the page
    /// predicted to withdraw a Merge value (<see cref="SyncEngine.MayWithdrawMergeValues"/>) have their joined objects read
    /// in one query when the first of them is re-elected. Call it once the page and its Metaverse Objects are loaded.
    /// </summary>
    protected void BeginReElectionPage(IEnumerable<ConnectedSystemObject> page, IReadOnlyCollection<SyncRule> activeSyncRules)
    {
        var importRules = activeSyncRules.Where(rule => rule.Direction == SyncRuleDirection.Import && rule.ConnectedSystemId == _connectedSystem.Id).ToList();
        _reElectionSurvivors.BeginPage(page
            .Where(cso => cso.MetaverseObject != null
                          && SyncEngine.MayWithdrawMergeValues(cso, importRules.Where(rule => rule.ConnectedSystemObjectTypeId == cso.TypeId)))
            .Select(cso => cso.MetaverseObject!.Id));
    }

    /// <summary>
    /// Next-contributor recall fallback (#91, Phase 2c): when a winning contributor's Connected System Object is
    /// obsoleted, or a still-joined winner withdraws its value in place without asserting null, re-elect any
    /// still-joined lower-priority contributor for the affected attributes so the attribute is handed to the next
    /// source rather than blanked. Surviving Connected System Objects are re-flowed through the normal inbound
    /// attribute-flow gate; with the leaver's/withdrawer's values already marked for removal, the gate elects the
    /// highest-priority survivor (lower-priority survivors lose and write nothing). A no-op when attribute priority
    /// is inactive, the MVO type is unavailable, or a recalled attribute has no other contributor (it is then
    /// genuinely cleared by the caller).
    /// </summary>
    /// <param name="mvo">The Metaverse Object whose attributes are being recalled.</param>
    /// <param name="recalledValues">The attribute values contributed by the obsoleting or withdrawing system, marked for removal.</param>
    /// <param name="leaver">The obsoleting or withdrawing Connected System Object whose contribution is being recalled.</param>
    /// <returns>
    /// One (outcome type, attribute name, value) tuple per <c>Generated</c> result from a
    /// re-elected survivor's own generated mapping (Unique Value Generation, #242, Phase 2 work package H
    /// fix), for a caller that builds RPEI child outcomes to merge in; empty when re-election generated
    /// nothing (the overwhelmingly common case, since most re-elected mappings are ordinary Attribute
    /// Flow).
    /// </returns>
    protected async Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>> ReElectSurvivingContributorsAsync(
        MetaverseObject mvo, List<MetaverseObjectAttributeValue> recalledValues, ConnectedSystemObject leaver,
        IReadOnlyDictionary<(Guid CsoId, int SyncRuleId), bool>? survivorScopeAnswers = null)
    {
        var priorityContext = _attributePriorityContext;
        if (priorityContext == null || mvo.Type == null)
            return [];

        // The reusable core lives in JIM.Application (#1537 extraction) so the rule-deletion recall task can
        // share it; this scope reproduces the obsoletion semantics exactly (the leaver's whole system is
        // excluded, because its other enabled rules were already evaluated in this pass's ordinary flow).
        // Unique Value Generation (#242, Phase 2 work package H fix, plumbing simplified in work package J): a
        // re-elected survivor's own mapping can be a generated one; resolve it inline through this run's own
        // Unique Value Generation context (outcomes and errors attributed to the leaver) so it lands in
        // mvo.PendingAttributeValueAdditions before either caller of this wrapper captures the
        // additions/removals for change tracking and export evaluation. The core's own return value (work
        // package J) is exactly this method's return value, since a leaver's re-election has nothing else to
        // add to it.
        return await ContributorReElectionService.ReElectSurvivingContributorsAsync(
            mvo,
            recalledValues,
            ContributorRecallScope.ForObsoletingConnectedSystemObject(leaver),
            priorityContext,
            _syncEngine,
            _syncRepo,
            survivorScopeAnswers == null
                ? _syncServer.IsCsoInScopeForImportRule
                : ContributorReElectionService.AnsweringFrom(survivorScopeAnswers, _syncServer.IsCsoInScopeForImportRule),
            _objectTypes,
            _expressionEvaluator,
            resolvePendingGeneratedValues: resolvedMvo => ResolvePendingGeneratedValuesAsync(leaver, resolvedMvo),
            readJoinedObjects: _reElectionSurvivors.GetAsync);
    }

    /// <summary>
    /// Identifies the attributes genuinely cleared by a set of pending Metaverse Object changes: a value was
    /// removed, no replacement value (nor asserted-null marker) was added, and no other value remains for the
    /// attribute (a multi-valued attribute shrinking is not a clear). An attribute that was already blank is not
    /// included. Callable before or after the pending changes are applied.
    /// </summary>
    /// <param name="mvo">The Metaverse Object the changes apply to.</param>
    /// <param name="additions">The attribute values added this run.</param>
    /// <param name="removals">The attribute values removed this run.</param>
    protected static HashSet<int> GetClearedAttributeIds(
        MetaverseObject mvo,
        IReadOnlyCollection<MetaverseObjectAttributeValue> additions,
        IReadOnlyCollection<MetaverseObjectAttributeValue> removals)
        => ContributorReElectionService.GetClearedAttributeIds(mvo, additions, removals);

    /// <summary>
    /// Counts the attributes genuinely cleared by a set of pending Metaverse Object changes. These are the "no
    /// contributor" events (#91) surfaced as <see cref="ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor"/>
    /// outcomes. Delegates to <see cref="GetClearedAttributeIds"/> for the cleared-attribute determination.
    /// </summary>
    /// <param name="mvo">The Metaverse Object the changes apply to.</param>
    /// <param name="additions">The attribute values added this run.</param>
    /// <param name="removals">The attribute values removed this run.</param>
    protected static int CountClearedAttributes(
        MetaverseObject mvo,
        IReadOnlyCollection<MetaverseObjectAttributeValue> additions,
        IReadOnlyCollection<MetaverseObjectAttributeValue> removals)
        => GetClearedAttributeIds(mvo, additions, removals).Count;

    /// <summary>
    /// Applies pending attribute value changes to a Metaverse Object.
    /// This moves values from PendingAttributeValueAdditions to AttributeValues
    /// and removes values listed in PendingAttributeValueRemovals.
    /// </summary>
    /// <param name="mvo">The Metaverse Object to apply pending changes to.</param>
    protected void ApplyPendingMetaverseObjectAttributeChanges(MetaverseObject mvo)
        => _syncEngine.ApplyPendingAttributeChanges(mvo);

    /// <summary>
    /// Gets the list of import Synchronisation Rules for which the CSO is in scope.
    /// If a Synchronisation Rule has no scoping criteria, the CSO is considered in scope.
    /// </summary>
    protected async Task<List<SyncRule>> GetInScopeImportRulesAsync(ConnectedSystemObject connectedSystemObject, List<SyncRule> importSyncRules)
    {
        var inScopeRules = new List<SyncRule>();
        var csoWithAttributes = connectedSystemObject;

        foreach (var syncRule in importSyncRules)
        {
            // No scoping criteria means CSO is in scope
            if (syncRule.ObjectScopingCriteriaGroups.Count == 0)
            {
                inScopeRules.Add(syncRule);
                continue;
            }

            // Need to load CSO attributes for scoping evaluation if not already loaded. Not an object a Delta
            // Synchronisation left an attribute out of (#2818): its other values are all loaded, so none means it holds
            // none, and no Scoping Criterion reads the attribute left out (SynchronisationValueLoadPlanner). Reloading it
            // would replace its loaded values with untracked ones that include the values it was loaded without.
            if (csoWithAttributes.AttributeValues.Count == 0 && !connectedSystemObject.IsPartiallyLoaded)
            {
                var fullCso = await _syncRepo.GetConnectedSystemObjectWithAttributeValuesAsync(_connectedSystem.Id, connectedSystemObject.Id);
                if (fullCso != null)
                {
                    csoWithAttributes = fullCso;
                    // Copy attributes to original CSO so we have them for later
                    connectedSystemObject.AttributeValues = fullCso.AttributeValues;
                }
            }

            // Evaluate scoping criteria
            if (_syncServer.IsCsoInScopeForImportRule(csoWithAttributes, syncRule))
            {
                inScopeRules.Add(syncRule);
            }
        }

        return inScopeRules;
    }

    /// <summary>
    /// Handles a CSO that has fallen out of scope for all import Synchronisation Rules.
    /// If the CSO is currently joined to an MVO, applies the InboundOutOfScopeAction.
    /// Mirrors <see cref="ProcessObsoleteConnectedSystemObjectAsync"/>'s attribute recall semantics for the
    /// Disconnect action (#91): a scope exit is just another way a contributing CSO stops contributing, so it
    /// re-elects a still-joined lower-priority contributor for the recalled attributes rather than blanking them,
    /// a configured deletion grace period hands over re-elected attributes while freezing only those with no
    /// surviving contributor, and the recalled/re-elected values are queued for export evaluation so target
    /// systems receive Pending Exports for the handover or clear.
    /// </summary>
    /// <returns>A result indicating what happened (DisconnectedOutOfScope, OutOfScopeRetainJoin, or NoChanges).</returns>
    protected async Task<MetaverseObjectChangeResult> HandleCsoOutOfScopeAsync(
        ConnectedSystemObject connectedSystemObject,
        List<SyncRule> importSyncRules)
    {
        // If not joined, nothing special to do - just skip processing
        if (connectedSystemObject.MetaverseObject == null)
        {
            Log.Verbose("HandleCsoOutOfScopeAsync: CSO {CsoId} is not joined, skipping out-of-scope processing", connectedSystemObject.Id);
            return MetaverseObjectChangeResult.NoChanges();
        }

        // The object has left every import rule for its type (an unscoped rule never lets it go), so the rules that lost
        // it decide, and Remain Joined wins (#2823). The deciding rule is attributed on the outcome (#1085), and the
        // decision reads the same whichever order the rules load in.
        var decision = _syncEngine.DecideLastScopeExit(connectedSystemObject, importSyncRules);
        var scopingSyncRule = decision.DecidingRule;
        var inboundOutOfScopeAction = decision.Action;

        // Synchronisation Rules are isolated (#2021): a join an export rule made is that export rule's, and only its own
        // scope ends it. Leaving the import rules' scope withdraws only what they brought in.
        if (inboundOutOfScopeAction == InboundOutOfScopeAction.Disconnect && SyncEngine.IsJoinMadeByExportRule(connectedSystemObject))
            return await WithdrawImportContributionsKeepingJoinAsync(connectedSystemObject, scopingSyncRule);

        switch (inboundOutOfScopeAction)
        {
            case InboundOutOfScopeAction.RemainJoined:
                // Keep the join intact - CSO remains connected to MVO
                // No Attribute Flow will occur since CSO is out of scope
                Log.Information("HandleCsoOutOfScopeAsync: CSO {CsoId} is out of scope but InboundOutOfScopeAction=RemainJoined. " +
                    "Join preserved, no Attribute Flow.", connectedSystemObject.Id);
                return MetaverseObjectChangeResult.OutOfScopeRetainJoin(scopingSyncRule);

            case InboundOutOfScopeAction.Disconnect:
            default:
                // Break the join between CSO and MVO
                Log.Information("HandleCsoOutOfScopeAsync: CSO {CsoId} is out of scope. InboundOutOfScopeAction=Disconnect. Breaking join.",
                    connectedSystemObject.Id);

                var mvo = connectedSystemObject.MetaverseObject;
                var mvoId = mvo.Id;

                // Snapshot the MVO's display name BEFORE attribute recall and deletion, so the sync
                // outcome nodes built later (after the join is broken and possibly after the MVO is
                // deleted) can still describe the affected Metaverse Object (#1086).
                var mvoDisplayName = mvo.NameOrId;

                // Query the joined Connected System ids BEFORE breaking the join so the list includes all
                // current connectors, then exclude ONE occurrence of this CSO's system id (the CSO about
                // to be disconnected). A second CSO joined from the same system must remain in the list;
                // this mirrors the previous count-minus-one logic exactly.
                var remainingConnectedSystemIds = await _syncRepo.GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(mvoId);
                remainingConnectedSystemIds.Remove(_connectedSystem.Id);

                // Survivor-scope pre-flight (#2336), before the Deletion Rule or the recall changes anything: a surviving
                // contributor whose scope cannot be decided stops this object, as an undecidable scope of its own does. The
                // throw reaches ProcessActiveConnectedSystemObjectAsync's ScopingCriterionFailedException catch, which
                // records the error and leaves the object, its join and its Metaverse Object as they were. Marked first, so
                // this system's next Delta Synchronisation retries the scope exit (#2343).
                var survivorScopeAnswers = new Dictionary<(Guid CsoId, int SyncRuleId), bool>();
                if (connectedSystemObject.Type.RemoveContributedAttributesOnObsoletion && _attributePriorityContext != null && mvo.Type != null &&
                    await ContributorReElectionService.FindUndecidableSurvivorScopeAsync(
                        mvo,
                        mvo.AttributeValues.Where(av => av.ContributedBySystemId == _connectedSystem.Id && ContributedValueRecall.IsRecallable(av)).ToList(),
                        ContributorRecallScope.ForObsoletingConnectedSystemObject(connectedSystemObject),
                        _attributePriorityContext,
                        _syncRepo,
                        _syncServer.IsCsoInScopeForImportRule,
                        survivorScopeAnswers) is { } undecidable)
                {
                    HoldBackForRetry(connectedSystemObject, mvo);
                    throw undecidable;
                }

                // Evaluate the MVO deletion rule BEFORE attribute recall (#390 optimisation).
                // If the MVO will be deleted immediately, attribute recall is nugatory work —
                // the attributes, MVO update, and export evaluations would all be discarded
                // when the MVO is deleted moments later in FlushPendingMvoDeletionsAsync.
                var (mvoDeletionDecision, mvoDeletionPolicySnapshotJson) = await ProcessMvoDeletionRuleAsync(mvo, _connectedSystem.Id, remainingConnectedSystemIds);
                var mvoDeletionFate = mvoDeletionDecision.Fate;

                // Check if we should remove contributed attributes based on the object type setting.
                // An attribute with another contributor is handed to the survivor below (a safe change-of-value,
                // not a clear); an attribute with no other contributor is recalled only when a remaining joined
                // system is still a contributing source for the object's type (#1570), and is otherwise frozen
                // (preserved), either for a pending deletion's grace window or as the object's last known state
                // when only provisioned targets hold the join (mirrors ProcessObsoleteConnectedSystemObjectAsync,
                // where the rationale is spelt out in full). Recall is still skipped entirely when the MVO will
                // be deleted immediately, since the work would be discarded when the MVO is deleted moments later
                // (#390).
                var mvoDeletionPending = mvoDeletionFate == MvoDeletionFate.DeletionScheduled || mvo.DeletionEligibleDate != null;
                var skipRecallForImmediateDeletion = mvoDeletionFate == MvoDeletionFate.DeletedImmediately;
                var recall = ScopeExitRecall.None;
                if (connectedSystemObject.Type.RemoveContributedAttributesOnObsoletion && !skipRecallForImmediateDeletion)
                {
                    recall = await RecallScopeExitContributionsAsync(connectedSystemObject, mvo, remainingConnectedSystemIds,
                        mvoDeletionPending, survivorScopeAnswers);
                }
                else if (skipRecallForImmediateDeletion)
                {
                    Log.Debug("HandleCsoOutOfScopeAsync: Skipping attribute recall for CSO {CsoId} " +
                        "because MVO {MvoId} will be deleted immediately (#390 optimisation).",
                        connectedSystemObject.Id, mvo.Id);
                }

                // Break the CSO-MVO join
                mvo.ConnectedSystemObjects.Remove(connectedSystemObject);
                connectedSystemObject.MetaverseObject = null;
                connectedSystemObject.MetaverseObjectId = null;
                connectedSystemObject.ClearJoinRecord();
                Log.Verbose("HandleCsoOutOfScopeAsync: Broke join between CSO {CsoId} and MVO {MvoId}", connectedSystemObject.Id, mvoId);

                // The break above is in memory only: EF does not detect CSO scalar changes at page boundaries, and
                // the join-state batch is the only thing that writes them. Queue the CSO for it, whatever becomes of
                // the Metaverse Object, or the Activity reports the disconnection while the row keeps its Metaverse
                // Object and join record. An immediate deletion of the Metaverse Object does not stand in for this:
                // it happens to clear the row of a CSO still joined to it, but only after the page's export
                // evaluation has treated the departed CSO as a deprovisioning target of the object it just left.
                // The flush writes the batch before the Metaverse Object is deleted, so the row is already released
                // when the delete runs.
                _pendingCsoJoinUpdates.Add(connectedSystemObject);

                // Apply pending attribute changes and queue the MVO onto the page-flush batch update
                // (skip when MVO is about to be deleted immediately - the update would be a wasted
                // database round trip). QueueMvoForUpdate defers persistence to
                // PersistPendingMetaverseObjectsAsync -> UpdateMetaverseObjectsAsync rather than saving
                // mid-page: an immediate context-wide SaveChangesAsync here early-inserts this page's
                // freshly created RPEIs (still tracked on the shared Activity), which then collides with
                // the page flush's own raw-SQL RPEI insert (#1610; same mechanism as #1613's grace-period
                // fix). This is the SAME instance ProcessMvoDeletionRuleAsync (above) may already have
                // queued for a grace-period deletion marker: the page identity map (#1612) guarantees `mvo`
                // is the one canonical CLR instance for its Id, so QueueMvoForUpdate's own by-Id check is
                // what silently no-ops this second call rather than double-queueing. See QueueMvoForUpdate's
                // doc comment for the full mechanism.
                if (!skipRecallForImmediateDeletion)
                {
                    ApplyPendingMetaverseObjectAttributeChanges(mvo);
                    QueueMvoForUpdate(mvo);
                    QueueConnectionScopeEvaluation(connectedSystemObject, mvo);
                }

                return MetaverseObjectChangeResult.DisconnectedOutOfScope(
                    attributeFlowCount: recall.AttributeChangeCount > 0 ? recall.AttributeChangeCount : null,
                    mvoDeletionFate: mvoDeletionFate,
                    recalledAttributeValues: recall.RecalledAttributeValues,
                    recalledAttributeAdditions: recall.RecalledAttributeAdditions,
                    disconnectedMvo: recall.RecalledAttributeValues != null ? mvo : null,
                    scopingSyncRule: scopingSyncRule,
                    disconnectedMvoId: mvoId,
                    disconnectedMvoDisplayName: mvoDisplayName,
                    mvoDeletionReason: mvoDeletionFate != MvoDeletionFate.NotDeleted ? mvoDeletionDecision.Reason : null,
                    mvoDeletionGracePeriod: mvoDeletionDecision.GracePeriod,
                    mvoDeletionPolicySnapshotJson: mvoDeletionPolicySnapshotJson,
                    // The MVO has been marked by this point, so its computed due date is the
                    // decision-time value the outcome node should state (#119).
                    mvoDeletionEligibleDate: mvo.DeletionEligibleDate,
                    mvoScheduledForDeletion: mvoDeletionFate == MvoDeletionFate.DeletionScheduled ? mvo : null,
                    mvoDeletedImmediately: mvoDeletionFate == MvoDeletionFate.DeletedImmediately ? mvo : null,
                    preservedNoSourceAttributeCount: recall.PreservedNoSourceAttributeCount,
                    generatedValueOutcomes: recall.GeneratedValueOutcomes);
        }
    }

    /// <summary>
    /// Records an item for a Connected System Object that left one or more import Synchronisation Rules while another rule
    /// still covers it, where the covering rules wrote the very values the departed rules held, so only provenance moved
    /// and no attribute change was staged (#2821). The scope exit is an outcome in its own right: a retained-join root
    /// naming the first departed rule, with any further departed rule beneath it, each counting the values it had
    /// contributed. Recorded at every tracking level but None, as the retained-join outcome always is.
    /// </summary>
    private void RecordDepartedImportRulesWithoutValueChanges(ConnectedSystemObject connectedSystemObject, IReadOnlyList<DepartedImportRule> departedRules)
    {
        var rpei = _activity.PrepareRunProfileExecutionItem();
        rpei.ConnectedSystemObject = connectedSystemObject;
        rpei.ConnectedSystemObjectId = connectedSystemObject.Id;
        rpei.ObjectChangeType = ObjectChangeType.OutOfScopeRetainJoin;
        _activity.RunProfileExecutionItems.Add(rpei);

        if (_syncOutcomeTrackingLevel == ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            return;

        var mvo = connectedSystemObject.MetaverseObject!;
        var mvoId = mvo.Id != Guid.Empty ? mvo.Id : (Guid?)null;
        var mvoDescription = ObjectNaming.FirstPresent(mvo.Name);
        var first = departedRules[0];
        var rootOutcome = SyncOutcomeBuilder.AddRootOutcome(rpei, ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin,
            targetEntityId: mvoId,
            targetEntityDescription: mvoDescription,
            detailCount: first.ContributedValueCount,
            syncRuleId: first.SyncRuleId,
            syncRuleName: first.SyncRuleName);
        foreach (var departed in departedRules.Skip(1))
        {
            SyncOutcomeBuilder.AddChildOutcome(rpei, rootOutcome,
                ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin,
                targetEntityId: mvoId,
                targetEntityDescription: mvoDescription,
                detailCount: departed.ContributedValueCount,
                syncRuleId: departed.SyncRuleId,
                syncRuleName: departed.SyncRuleName);
        }
    }

    /// <summary>
    /// Whether more than one object from this Connected System is joined to the Metaverse Object. A contributed value
    /// records its rule and system, not the object, so with two such objects a value cannot be traced to the one leaving
    /// a rule's scope, and nothing is withdrawn on its account (#2021, #2821).
    /// </summary>
    private async Task<bool> IsAnotherObjectFromThisSystemJoinedAsync(MetaverseObject mvo)
    {
        var joinedConnectedSystemIds = await _syncRepo.GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(mvo.Id);
        return joinedConnectedSystemIds.Count(id => id == _connectedSystem.Id) > 1;
    }

    /// <summary>
    /// Handles a Connected System Object an export rule joined that has left every import Synchronisation Rule's scope
    /// under a Disconnect action (#2021). The join is the export rule's, so it is kept, and the export rule's own scope
    /// still decides the object's life. The import rules' values are withdrawn as a disconnection withdraws them, when
    /// the Object Type recalls them; with nothing to withdraw, nothing about the object changes, so nothing is reported.
    /// The Metaverse Object Deletion Rule is not evaluated, because no connector leaves.
    /// </summary>
    private async Task<MetaverseObjectChangeResult> WithdrawImportContributionsKeepingJoinAsync(
        ConnectedSystemObject connectedSystemObject,
        SyncRule? scopingSyncRule)
    {
        var mvo = connectedSystemObject.MetaverseObject!;
        // An Accumulate attribute's values are not withdrawn (#3059).
        var contributed = mvo.AttributeValues.Where(av => av.ContributedBySystemId == _connectedSystem.Id && ContributedValueRecall.IsRecallable(av)).ToList();
        if (!connectedSystemObject.Type.RemoveContributedAttributesOnObsoletion || contributed.Count == 0)
        {
            Log.Debug("HandleCsoOutOfScopeAsync: CSO {CsoId} is out of every import rule's scope, but an export rule made its join and " +
                "there is nothing to withdraw, so the join and the Metaverse Object are left as they are.", connectedSystemObject.Id);
            return MetaverseObjectChangeResult.NoChanges();
        }

        // A value records the Connected System that contributed it, not the object. With another object from this system
        // joined to the same Metaverse Object, the values may be that object's, still in scope and still flowing, so they
        // are left alone: withdrawing them would undo its flow on every run.
        var joinedConnectedSystemIds = await _syncRepo.GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(mvo.Id);
        if (joinedConnectedSystemIds.Count(id => id == _connectedSystem.Id) > 1)
        {
            Log.Debug("HandleCsoOutOfScopeAsync: CSO {CsoId} is out of every import rule's scope and an export rule made its join, but " +
                "another object from this Connected System is joined to MVO {MvoId}, so its values cannot be told apart and are left as they are.",
                connectedSystemObject.Id, mvo.Id);
            return MetaverseObjectChangeResult.NoChanges();
        }

        Log.Information("HandleCsoOutOfScopeAsync: CSO {CsoId} is out of every import rule's scope. An export rule made its join, " +
            "so the join is kept and the values this system contributed are withdrawn.", connectedSystemObject.Id);

        // This object no longer contributes, so the import sources left are the other joined systems.
        var remainingConnectedSystemIds = joinedConnectedSystemIds;
        remainingConnectedSystemIds.Remove(_connectedSystem.Id);

        // The same survivor-scope pre-flight as a disconnection (#2336): an undecidable survivor stops this object.
        var survivorScopeAnswers = new Dictionary<(Guid CsoId, int SyncRuleId), bool>();
        if (_attributePriorityContext != null && mvo.Type != null &&
            await ContributorReElectionService.FindUndecidableSurvivorScopeAsync(
                mvo,
                contributed,
                ContributorRecallScope.ForObsoletingConnectedSystemObject(connectedSystemObject),
                _attributePriorityContext,
                _syncRepo,
                _syncServer.IsCsoInScopeForImportRule,
                survivorScopeAnswers) is { } undecidable)
        {
            HoldBackForRetry(connectedSystemObject, mvo);
            throw undecidable;
        }

        var recall = await RecallScopeExitContributionsAsync(connectedSystemObject, mvo, remainingConnectedSystemIds,
            mvoDeletionPending: mvo.DeletionEligibleDate != null, survivorScopeAnswers);
        if (recall.AttributeChangeCount == 0 && recall.PreservedNoSourceAttributeCount == 0)
            return MetaverseObjectChangeResult.NoChanges();

        ApplyPendingMetaverseObjectAttributeChanges(mvo);
        QueueMvoForUpdate(mvo);

        return MetaverseObjectChangeResult.OutOfScopeRetainJoinWithRecall(
            scopingSyncRule,
            recall.AttributeChangeCount,
            recall.RecalledAttributeValues,
            recall.RecalledAttributeAdditions,
            mvo,
            recall.PreservedNoSourceAttributeCount,
            recall.GeneratedValueOutcomes);
    }

    /// <summary>
    /// Withdraws the values a Connected System Object contributed to its Metaverse Object when it leaves every import
    /// Synchronisation Rule's scope, as a disconnection or obsoletion does (#91): each value with a still-joined
    /// lower-priority contributor is handed to that contributor; a value with none is cleared, or kept as last known
    /// state while a deletion is pending or when no import source remains for the object's type (#1570). The changes
    /// are applied by the caller, and queued here for export evaluation so target systems receive the handover or
    /// clear.
    /// </summary>
    private async Task<ScopeExitRecall> RecallScopeExitContributionsAsync(
        ConnectedSystemObject connectedSystemObject,
        MetaverseObject mvo,
        List<int> remainingConnectedSystemIds,
        bool mvoDeletionPending,
        Dictionary<(Guid CsoId, int SyncRuleId), bool> survivorScopeAnswers)
    {
        var preservedNoSourceAttributeCount = 0;
        List<MetaverseObjectAttributeValue>? recalledAttributeValues = null;
        List<MetaverseObjectAttributeValue>? recalledAttributeAdditions = null;

        // An Accumulate attribute's values stay when the object leaves scope (#3059).
        var contributedAttributes = mvo.AttributeValues
            .Where(av => av.ContributedBySystemId == _connectedSystem.Id && ContributedValueRecall.IsRecallable(av))
            .ToList();

        foreach (var attributeValue in contributedAttributes)
        {
            mvo.PendingAttributeValueRemovals.Add(attributeValue);
            Log.Verbose("HandleCsoOutOfScopeAsync: Marking attribute '{AttrName}' for removal from MVO {MvoId}",
                attributeValue.Attribute?.Name, mvo.Id);
        }

        // Next-contributor recall fallback (#91): before clearing, re-elect any still-joined
        // lower-priority contributor for the recalled attributes so a source falling out of scope
        // hands the attribute to the next source rather than blanking it. See
        // ReElectSurvivingContributorsAsync for the election mechanics; an attribute with no other
        // contributor is still cleared (the survivor re-flow adds nothing for it). Its return value
        // (Unique Value Generation, #242, Phase 2 work package J) is carried back on the result so
        // the caller can record it as a GeneratedValueAssigned child outcome,
        // exactly as the ordinary Attribute Flow path does.
        var generatedValueOutcomes = await ReElectSurvivingContributorsAsync(mvo, contributedAttributes, connectedSystemObject, survivorScopeAnswers);

        _remainingImportSourceEvaluator ??= new RemainingImportSourceEvaluator(_syncRepo);
        var noImportSourceRemains = mvo.Type != null
            && !await _remainingImportSourceEvaluator.AnyImportSourceRemainsAsync(remainingConnectedSystemIds, mvo.Type.Id);
        if (mvoDeletionPending || noImportSourceRemains)
        {
            // Freeze: an attribute with no surviving contributor is preserved, not cleared, either
            // until the grace window resolves (pending deletion) or as the object's last known state
            // (no import source remains). Re-elected attributes are still replaced (their leaver
            // value stays marked for removal); only the leaver's non-re-elected values are unmarked.
            var reElectedDuringFreeze = mvo.PendingAttributeValueAdditions.Select(a => a.AttributeId).ToHashSet();
            var frozenValues = contributedAttributes.Where(av => !reElectedDuringFreeze.Contains(av.AttributeId)).ToList();
            mvo.PendingAttributeValueRemovals.RemoveEach(frozenValues);

            // A pending deletion explains itself via the deletion outcome; the no-source
            // preservation gets its own ValuesPreserved outcome downstream (#1570).
            if (!mvoDeletionPending)
                preservedNoSourceAttributeCount = frozenValues.Count;
        }

        var attributeChangeCount = mvo.PendingAttributeValueRemovals.Count + mvo.PendingAttributeValueAdditions.Count;

        // Capture recalled (and any re-elected) attribute values BEFORE applying (which clears the
        // pending lists). These are passed back in the result so the caller can add them to
        // _pendingMvoChanges for MVO change tracking, enabling the RPEI detail page to show both the
        // recalled and re-elected values in the causality tree. Mirrors
        // ProcessObsoleteConnectedSystemObjectAsync: the full removals list (genuinely-cleared and
        // re-elected alike) is recorded so the change record reflects the whole handover, not just
        // the blank.
        if (mvo.PendingAttributeValueRemovals.Count > 0 || mvo.PendingAttributeValueAdditions.Count > 0)
        {
            recalledAttributeValues = mvo.PendingAttributeValueRemovals.ToList();
            recalledAttributeAdditions = mvo.PendingAttributeValueAdditions.ToList();

            // Queue for export evaluation so target systems receive Pending Exports for the recalled
            // (and any re-elected) attribute values; without this, downstream Connected Systems keep
            // the departed source's stale values forever. Same construction as the obsoletion path
            // and the normal Attribute Flow path: additions FIRST, with every removal in
            // removedAttributes. Where the source or target is single-valued, export evaluation exports
            // the first changed value that was not removed (#2182), so the re-elected survivor's value
            // is exported rather than the leaver's, and a genuine clear, with no such value,
            // null-clears the target.
            var changedAttributes = recalledAttributeAdditions.Concat(recalledAttributeValues).ToList();
            var removedAttributes = recalledAttributeValues.ToHashSet();
            MergeOrAddPendingExportEvaluation(mvo, changedAttributes, removedAttributes);
        }

        return new ScopeExitRecall
        {
            AttributeChangeCount = attributeChangeCount,
            PreservedNoSourceAttributeCount = preservedNoSourceAttributeCount,
            RecalledAttributeValues = recalledAttributeValues,
            RecalledAttributeAdditions = recalledAttributeAdditions,
            GeneratedValueOutcomes = generatedValueOutcomes
        };
    }

    /// <summary>
    /// Builds the drift detection cache from Synchronisation Rules.
    /// This cache is used to efficiently determine if a Connected System is a legitimate
    /// contributor for an attribute (has import rules) vs. just a recipient (only export rules).
    /// Call this once at the start of sync, after loading Synchronisation Rules.
    /// </summary>
    /// <param name="allSyncRules">All Synchronisation Rules from ALL Connected Systems (needed to build complete import mapping cache).</param>
    /// <param name="currentSystemSyncRules">Synchronisation Rules for the current Connected System being synced.</param>
    /// <param name="derivedFlowGraph">The run's Metaverse-Derived Attribute Flow graph (#1750) from
    /// <see cref="ISyncServer.CreateDerivedFlowGraph"/>, attached to the priority context; null (only ever passed by
    /// tests) builds the context with no derived flows.</param>
    protected void BuildDriftDetectionCache(List<SyncRule> allSyncRules, List<SyncRule> currentSystemSyncRules, DerivedFlowGraph? derivedFlowGraph = null)
    {
        using var span = Diagnostics.Sync.StartSpan("BuildDriftDetectionCache");

        // Build import mapping cache from ALL Synchronisation Rules across ALL Connected Systems.
        // This is critical for drift detection: we need to know which systems contribute to which MVO attributes
        // so we can skip drift detection when the CSO's system is a legitimate contributor.
        // Without all import rules, export-only systems would have an empty cache and incorrectly detect
        // drift on attributes that are legitimately sourced from other systems.
        _importMappingCache = DriftDetectionService.BuildImportMappingCache(allSyncRules);

        // Build the attribute priority context (#91) from the same all-systems rule set: contributors per
        // (Metaverse Object Type, Metaverse Attribute), backing the inline incumbent-comparison gate. Null assertions
        // are honoured now the NullValue read-query filter is in place (markers are excluded from export/drift/scoping
        // value sourcing, so an asserted null clears downstream targets and cannot resurrect a lower-priority value).
        _attributePriorityContext = new AttributePriorityContext(allSyncRules, honourNullAssertions: true, derivedFlowGraph);

        // The values built from each generated value (Generated Value Forms, #2023), from the same rules and graph, so
        // a generated value's forms are checked with it before it is issued.
        _generatedValueBuiltValues = GeneratedValueBuiltValues.Create(allSyncRules, derivedFlowGraph);
        _generationForms = null;
        _allImportRules = allSyncRules.Where(rule => rule.Direction == SyncRuleDirection.Import && rule.Enabled).ToList();
        _exportFormInputReaders = GeneratedValueParticipation.DescribeExportFormInputReaders(_generatedValueBuiltValues, allSyncRules);

        // Cache export rules with EnforceState = true for THIS Connected System only
        _driftGeneratedObjectTypes = null; // recomputed from the rules below on first need
        _driftDetectionExportRules = currentSystemSyncRules
            .Where(sr => sr.Enabled &&
                        sr.Direction == SyncRuleDirection.Export &&
                        sr.EnforceState &&
                        sr.ConnectedSystemId == _connectedSystem.Id)
            .ToList();

        // Every enabled export rule into this system, enforcing or not: an attribute two rules covering an account write is
        // corrected by neither (#2826).
        _driftCoveringExportRules = currentSystemSyncRules
            .Where(sr => sr.Enabled && sr.Direction == SyncRuleDirection.Export && sr.ConnectedSystemId == _connectedSystem.Id)
            .ToList();

        Log.Debug("BuildDriftDetectionCache: Built import mapping cache with {ImportMappings} entries from all systems, " +
            "{ExportRules} export rules with EnforceState=true for system {SystemId}",
            _importMappingCache.Count, _driftDetectionExportRules.Count, _connectedSystem.Id);

        // Disabled mappings (#1485) are skipped by every stage of this run; one summary here keeps that
        // visible per run rather than silent, without a per-object report for a deliberate configuration choice.
        var disabledMappingCount = currentSystemSyncRules
            .Where(sr => sr.Enabled)
            .SelectMany(sr => sr.AttributeFlowRules)
            .Count(m => !m.Enabled);
        if (disabledMappingCount > 0)
            Log.Information("BuildDriftDetectionCache: {DisabledMappings} Attribute Flow mapping(s) on this run's enabled Synchronisation Rules are disabled and will be skipped.",
                disabledMappingCount);

        span.SetTag("importMappingCount", _importMappingCache.Count);
        span.SetTag("enforceStateExportRuleCount", _driftDetectionExportRules.Count);
        span.SetSuccess();
    }

    /// <summary>
    /// How far before the run's start the closing sweep of <see cref="TypeOrderedCsoPager"/> reaches, so an object a
    /// writer stamped with a clock a little behind this run's is still swept. Objects inside the margin that a type walk
    /// already handed out are not handed out or loaded again (#2861), so a generous margin costs only a larger read of the
    /// sweep's ids: after an initial Full Import, every id in the Connector Space.
    /// </summary>
    private static readonly TimeSpan TypeOrderedSweepClockSkewMargin = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Creates the page source for a synchronisation's main loop (#2492): the Connected System's Object Types in
    /// dependency order (referenced types first, from the run's mapped reference attributes), each walked with its own
    /// keyset cursor, then a sweep for objects created while the run was in flight. Each page ends at
    /// <paramref name="pageSize"/> objects or at <see cref="PageValueBudget"/> attribute values, whichever comes first
    /// (#2934). Logs the order, so a run's behaviour can be explained from its log.
    /// </summary>
    /// <param name="activeSyncRules">The run's Synchronisation Rules.</param>
    /// <param name="runStartedAt">When the run started; the sweep's creation floor is derived from it.</param>
    /// <param name="loadPage">The repository page load for this run kind.</param>
    /// <param name="loadValueCounts">The repository read of the objects <paramref name="loadPage"/> would load, ids with
    /// their value counts, which ends each page at the value budget (#2934).</param>
    /// <param name="loadSweepIds">The repository read of the closing sweep's selection for this run kind, ids only: the
    /// selection <paramref name="loadPage"/> makes for the sweep (#2861).</param>
    /// <param name="pageSize">The most objects a page holds (<c>Sync.PageSize</c>).</param>
    /// <param name="runKind">The run kind, for the log line.</param>
    /// <param name="revisePlannedPage">Checks a planned page before it loads where its load can leave values out of an object
    /// depending on the page it shares (#2818, #2934); null where the load brings every value.</param>
    /// <param name="observeUndeclaredReferenceTargets">Whether to ask the database which types the mapped reference
    /// attributes with no declared target actually point at (one aggregate over their values, about 2 seconds at
    /// 7 million values), rather than assume each reaches every type. Worth it for a Full Synchronisation: without it
    /// LDAP's <c>member</c> and <c>manager</c> collapse people and groups into one id-ordered group. A Delta
    /// Synchronisation defers only references to objects new in the same delta, too few to pay for the query.</param>
    protected async Task<TypeOrderedCsoPager> CreateTypeOrderedPagerAsync(
        List<SyncRule> activeSyncRules, DateTime runStartedAt, TypeOrderedCsoPager.PageLoader loadPage,
        TypeOrderedCsoPager.ValueCountLoader loadValueCounts, TypeOrderedCsoPager.SweepIdLoader loadSweepIds, int pageSize, string runKind,
        bool observeUndeclaredReferenceTargets, TypeOrderedCsoPager.PlannedPageReviser? revisePlannedPage = null)
    {
        // Only the types holding objects are paged: a schema can declare a hundred (OpenLDAP's does) while the objects
        // use two. A type the loaded schema does not carry still has its objects paged, ordered as one with no
        // reference mappings. A type that gains its first object mid-run is reached by the closing sweep.
        var typeIdsInUse = await _syncRepo.GetConnectedSystemObjectTypeIdsInUseAsync(_connectedSystem.Id);
        var loadedTypes = (_connectedSystem.ObjectTypes ?? []).Where(t => typeIdsInUse.Contains(t.Id)).ToList();
        var objectTypes = loadedTypes
            .Concat(typeIdsInUse
                .Where(id => loadedTypes.TrueForAll(t => t.Id != id))
                .Select(id => new ConnectedSystemObjectType { Id = id, Name = id.ToString(CultureInfo.InvariantCulture) }))
            .ToList();

        Dictionary<int, IReadOnlySet<int>>? observedTargetTypeIds = null;
        if (observeUndeclaredReferenceTargets)
        {
            var undeclaredAttributeIds = SyncObjectTypeOrdering.GetUndeclaredMappedReferenceAttributeIds(objectTypes, activeSyncRules);
            if (undeclaredAttributeIds.Count > 0)
            {
                using var observeSpan = Diagnostics.Sync.StartSpan("ObserveReferenceTargetTypes")
                    .SetTag("attributeCount", undeclaredAttributeIds.Count);
                observedTargetTypeIds = await _syncRepo.GetReferencedObjectTypeIdsAsync(undeclaredAttributeIds.ToList());
                observeSpan.SetSuccess();
            }
        }

        var order = SyncObjectTypeOrdering.Compute(objectTypes, activeSyncRules, observedTargetTypeIds);
        var namesById = objectTypes.ToDictionary(t => t.Id, t => t.Name);
        if (order.TypeIds.Count == 0)
        {
            Log.Information("{RunKind} type order: no objects to page; sweeping for any created during the run", runKind);
            _csoPager = new TypeOrderedCsoPager(loadPage, loadValueCounts, loadSweepIds, [], runStartedAt - TypeOrderedSweepClockSkewMargin,
                pageSize, PageValueBudget, revisePlannedPage);
            return _csoPager;
        }

        string NameOf(int id) => LogSanitiser.Sanitise(namesById.GetValueOrDefault(id, id.ToString(CultureInfo.InvariantCulture))) ?? string.Empty;

        Log.Information("{RunKind} type order: {TypeOrder}", runKind, order.Describe(NameOf));
        if (order.SelfReferencingTypeIds.Count > 0)
        {
            Log.Information("{RunKind} type order: references within {Types} can still need the cross-page reference step",
                runKind, string.Join(", ", order.SelfReferencingTypeIds.Order().Select(NameOf)));
        }

        _csoPager = new TypeOrderedCsoPager(loadPage, loadValueCounts, loadSweepIds, order.TypeIds, runStartedAt - TypeOrderedSweepClockSkewMargin,
            pageSize, PageValueBudget, revisePlannedPage);
        return _csoPager;
    }

    /// <summary>
    /// Evaluates drift for a CSO that has been imported/synced and stages corrective Pending Exports.
    /// Only evaluates if drift detection is enabled (export rules with EnforceState = true exist).
    /// </summary>
    /// <param name="cso">The Connected System Object that was just processed.</param>
    /// <param name="mvo">The Metaverse Object the CSO is joined to.</param>
    /// <summary>
    /// Evaluates drift for every Connected System Object queued during page processing. Runs at the page
    /// flush, after PersistPendingMetaverseObjectsAsync and before EvaluatePendingExportsAsync, so that
    /// Metaverse Objects projected on the page have persisted ids before corrective Pending Exports
    /// capture SourceMetaverseObjectId, and the corrective exports are staged in time for
    /// FlushPendingExportOperationsAsync to persist them.
    /// </summary>
    protected async Task EvaluateQueuedDriftAsync()
    {
        if (_pendingDriftEvaluations.Count == 0)
            return;

        using (Diagnostics.Sync.StartSpan("EvaluateDrift"))
        {
            // Each step its own span (#2669): EvaluateDrift took 10 s more in a 500,000-object confirming Full
            // Synchronisation from d2bbd123c on, outside the database and outside EvaluateDriftAndEnforceState.
            using (Diagnostics.Sync.StartSpan("Drift.PrefetchGeneratedAssignments"))
                await PrefetchGeneratedExportAssignmentsForDriftAsync();
            IReadOnlyDictionary<Guid, PendingExport> heldPendingExports;
            IReadOnlyDictionary<Guid, Guid>? heldReferenceMetaverseObjectIds;
            using (Diagnostics.Sync.StartSpan("Drift.HeldPendingExports"))
            {
                heldPendingExports = await GetPendingExportsHoldingChangesAsync();

                // A reference held for settling names the object it was resolved to, where a correction names the
                // Metaverse Object (#3210): one read for the page says which is which, and only when one is held.
                heldReferenceMetaverseObjectIds = await ExportEvaluationServer.ReadMetaverseObjectsOfReferencesHeldForSettlingAsync(
                    _syncRepo, heldPendingExports.Values.SelectMany(held => held.AttributeValueChanges), ExportSettlingCutoff);
            }
            IReadOnlyDictionary<Guid, IReadOnlyCollection<DriftHeldReferenceAnswer>> heldReferenceAnswers;
            using (Diagnostics.Sync.StartSpan("Drift.HeldReferenceQuestions"))
                heldReferenceAnswers = await AskDriftHeldReferenceQuestionsAsync();

            // Which enforcing rules cover an object can depend on its connections (#2021, #2820): read them once for the
            // batch, and only when a rule has a connection criterion.
            var driftMvoIds = _pendingDriftEvaluations
                .Select(pending => (pending.Mvo ?? pending.Cso.MetaverseObject)?.Id ?? Guid.Empty)
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList();
            MetaverseObjectConnections? connections;
            using (Diagnostics.Sync.StartSpan("Drift.ReadConnections").SetTag("metaverseObjectCount", driftMvoIds.Count))
            {
                connections = driftMvoIds.Count == 0 || _driftDetectionExportRules == null
                    ? null
                    : await _syncServer.ReadExportConnectionsAsync(driftMvoIds, _driftDetectionExportRules);
            }

            using (Diagnostics.Sync.StartSpan("Drift.EvaluateObjects").SetTag("count", _pendingDriftEvaluations.Count))
            {
                foreach (var (cso, mvo) in _pendingDriftEvaluations)
                    EvaluateDriftAndEnforceState(cso, mvo, heldPendingExports.GetValueOrDefault(cso.Id), heldReferenceAnswers.GetValueOrDefault(cso.Id), connections,
                        heldReferenceMetaverseObjectIds);
            }
        }

        _pendingDriftEvaluations.Clear();
    }

    /// <summary>
    /// #2818: asks the database Drift Detection's questions about the queued objects this page loaded with an attribute left
    /// out, in one round trip, and returns the answers by object. Asked here, after the page's Metaverse Objects and joins
    /// are saved and immediately before drift is evaluated, so the expected values are the Metaverse Object's as drift reads
    /// it, and the held values resolve through the joins as the page has left them (the page load left out only objects
    /// referencing none of the page's own objects, the only ones whose joins the page changes). No query when the page left
    /// nothing out.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyCollection<DriftHeldReferenceAnswer>>> AskDriftHeldReferenceQuestionsAsync()
    {
        if (_driftDetectionExportRules == null || _driftDetectionExportRules.Count == 0 || !_pendingDriftEvaluations.Exists(p => p.Cso.IsPartiallyLoaded))
            return new Dictionary<Guid, IReadOnlyCollection<DriftHeldReferenceAnswer>>();

        var questions = _pendingDriftEvaluations
            .Where(pending => pending.Cso.IsPartiallyLoaded)
            .SelectMany(pending => DriftDetectionService.PlanHeldReferenceQuestions(pending.Cso, pending.Mvo, _driftDetectionExportRules))
            .DistinctBy(question => (question.ConnectedSystemObjectId, question.AttributeId, question.SourceMetaverseAttributeId))
            .ToList();
        if (questions.Count == 0)
            return new Dictionary<Guid, IReadOnlyCollection<DriftHeldReferenceAnswer>>();

        using var span = Diagnostics.Sync.StartSpan("CompareHeldReferenceValues")
            .SetTag("questionCount", questions.Count)
            .SetTag("expectedValueCount", questions.Sum(q => q.ExpectedValues.Count));

        var answers = await _syncRepo.GetDriftHeldReferenceAnswersAsync(questions);
        _driftHeldReferenceQuestionCount += questions.Count;

        span.SetTag("heldValueCount", answers.Sum(a => a.HeldValueCount));
        span.SetTag("heldNotExpectedCount", answers.Sum(a => a.HeldNotExpected.Count));
        span.SetTag("expectedNotHeldCount", answers.Sum(a => a.ExpectedNotHeld.Count));
        span.SetTag("differingCount", answers.Count(a => a.Differs));
        span.SetSuccess();

        Log.Debug("AskDriftHeldReferenceQuestionsAsync: compared {QuestionCount} attribute(s) in the database: {HeldCount} value(s) held, " +
            "{NotExpected} held but not expected, {NotHeld} expected but not held",
            questions.Count, answers.Sum(a => a.HeldValueCount), answers.Sum(a => a.HeldNotExpected.Count), answers.Sum(a => a.ExpectedNotHeld.Count));

        return answers
            .GroupBy(answer => answer.Question.ConnectedSystemObjectId)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<DriftHeldReferenceAnswer>)g.ToList());
    }

    /// <summary>
    /// #2818: the run's plan for which attributes a Delta Synchronisation's page load may leave out of an object, where
    /// Drift Detection is their only reader (<see cref="SynchronisationValueLoadPlanner"/>). Logs what it leaves out and,
    /// for each attribute Drift Detection compares that it keeps whole, why.
    /// </summary>
    protected SynchronisationValueLoadPlan PlanSynchronisationValueLoad(List<SyncRule> activeSyncRules)
    {
        using var span = Diagnostics.Sync.StartSpan("PlanSynchronisationValueLoad");
        var threshold = SynchronisationValueLoadThresholdForTests ?? SynchronisationValueLoadPlan.DefaultMinimumHeldValueCount;
        if (threshold == int.MaxValue)
        {
            span.SetTag("plannedAttributeCount", 0);
            span.SetSuccess();
            return SynchronisationValueLoadPlan.None;
        }

        var objectTypes = _objectTypes ?? [];
        var (plan, fallbacks) = SynchronisationValueLoadPlanner.Plan(objectTypes, activeSyncRules, threshold);
        var typeNames = objectTypes.ToDictionary(t => t.Id, t => t.Name);
        string TypeName(int id) => LogSanitiser.Sanitise(typeNames.GetValueOrDefault(id, id.ToString(CultureInfo.InvariantCulture))) ?? string.Empty;

        foreach (var (typeId, attributes) in plan.AttributesByObjectTypeId)
        {
            Log.Information("PlanSynchronisationValueLoad: {ObjectType}'s {Attributes} are compared by Drift Detection alone, so an object holding at least " +
                "{Threshold} of their values is loaded without them and compared in the database",
                TypeName(typeId), string.Join(", ", attributes.Select(a => LogSanitiser.Sanitise(a.Name))), threshold);
        }

        foreach (var fallback in fallbacks)
        {
            Log.Information("PlanSynchronisationValueLoad: {ObjectType}'s {Attribute} is loaded whole: {Reason}",
                TypeName(fallback.ObjectTypeId), LogSanitiser.Sanitise(fallback.AttributeName), fallback.Reason);
        }

        span.SetTag("plannedAttributeCount", plan.AttributesByObjectTypeId.Values.Sum(a => a.Count));
        span.SetTag("configurationFallbackCount", fallbacks.Count);
        span.SetTag("configurationFallbackReasons", string.Join(",", fallbacks.Select(f => f.Reason).Distinct()));
        span.SetSuccess();
        return plan;
    }

    /// <summary>
    /// #2934: tags the page load's span with what the page holds and why it ended, so a run's log shows each page's values
    /// against the budget. Nothing for the load that found no further page.
    /// </summary>
    protected static void TagPageLoad(OperationSpan loadSpan, TypeOrderedCsoPager pager, PagedResultSet<ConnectedSystemObject>? page)
    {
        if (page == null)
            return;

        loadSpan.SetTag("csoCount", page.Results.Count);
        loadSpan.SetTag("valueCount", pager.LastPageValueCount);
        loadSpan.SetTag("endedAtValueBudget", pager.LastPageEndedAtValueBudget);
    }

    /// <summary>
    /// #2818: counts the page's objects loaded with an attribute left out, on the run and on the page load's span.
    /// </summary>
    protected void CountLeftOutObjects(IReadOnlyCollection<ConnectedSystemObject> page, OperationSpan loadSpan)
    {
        var leftOut = page.Count(cso => cso.IsPartiallyLoaded);
        _leftOutObjectCount += leftOut;
        loadSpan.SetTag("leftOutObjectCount", leftOut);
    }

    /// <summary>
    /// The instant settling is judged from for this run's Connected System (#3210): when the run built its export
    /// evaluation cache, less the window the Connected System's Connector declares. Null when the Connector declares no
    /// window, or the run evaluates no exports (and so detects no drift).
    /// </summary>
    private DateTime? ExportSettlingCutoff => _exportEvaluationCache?.GetExportSettlingCutoff(_connectedSystem.Id);

    /// <summary>
    /// The Pending Exports of the page's queued Connected System Objects that hold a change written with an interim
    /// value until an Initial Password is delivered (#2039), or a connector-defined change awaiting Exchange (#2021),
    /// keyed by object. Drift Detection still corrects such an
    /// object's other attributes at once (#2501), but its correction must neither restate the held change nor drop it:
    /// the page flush replaces the object's Pending Export with the correction (<see cref="FlushPendingExportOperationsAsync"/>),
    /// so the held change has to travel with it. The first query reads the partial index on the flag, so a page with
    /// nothing held costs one cheap query, and none at all when this run detects no drift; the Pending Exports are read
    /// only for the objects it names.
    /// <para>
    /// A change an eventually consistent Connected System has not caught up with is held the same way (#3210), inside
    /// the window its Connector declares: the import that held it wrote the value from before the export onto the
    /// object, which reads as drift, and the correction would send the value a second time. Asked only when this
    /// Connected System's Connector declares a window, in one more query per page, bounded by the page; a Connector
    /// that declares none adds nothing.
    /// </para>
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, PendingExport>> GetPendingExportsHoldingChangesAsync()
    {
        if (_driftDetectionExportRules == null || _driftDetectionExportRules.Count == 0)
            return new Dictionary<Guid, PendingExport>();

        var connectedSystemObjectIds = _pendingDriftEvaluations
            .Select(pending => pending.Cso.Id)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        if (connectedSystemObjectIds.Count == 0)
            return new Dictionary<Guid, PendingExport>();

        // A change awaiting Exchange is held the same way (#2021): until Exchange acts the object does not hold the
        // declared value, so a correction would restate it on every synchronisation.
        var heldConnectedSystemObjectIds = await _syncRepo.GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync(_connectedSystem.Id, connectedSystemObjectIds);
        heldConnectedSystemObjectIds.UnionWith(await _syncRepo.GetConnectedSystemObjectIdsAwaitingExchangeAsync(_connectedSystem.Id, connectedSystemObjectIds));
        if (ExportSettlingCutoff is { } exportSettlingCutoff)
        {
            heldConnectedSystemObjectIds.UnionWith(await _syncRepo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(
                _connectedSystem.Id, connectedSystemObjectIds, exportSettlingCutoff));
        }

        if (heldConnectedSystemObjectIds.Count == 0)
            return new Dictionary<Guid, PendingExport>();

        return await _syncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(heldConnectedSystemObjectIds);
    }

    /// <summary>
    /// Unique Value Generation (#242, product-owner decision 2026-10-01): Drift Detection checks a generated export
    /// Attribute Flow against the Connected System Object's export-mode assignment, so the page's assignments are
    /// prefetched here in one query before the per-object loop, and the loop reads them from the run-scoped cache
    /// (<see cref="UniqueValueResolveOptions.TryGetKnownConnectedSystemAssignment"/>) without querying. Only the
    /// queued Connected System Objects an enforcing generated mapping can apply to are prefetched; objects already
    /// known to the run (resolved or committed earlier) are not queried again. A run whose drift rules carry no
    /// enforcing generated mapping builds nothing and queries nothing.
    /// </summary>
    private async Task PrefetchGeneratedExportAssignmentsForDriftAsync()
    {
        if (_driftDetectionExportRules == null || _driftDetectionExportRules.Count == 0)
            return;

        // The (Connected System, object type) pairs an enforcing, enabled generated mapping that flows on Update can
        // apply to: exactly the mappings DriftDetectionService checks against an assignment.
        _driftGeneratedObjectTypes ??= _driftDetectionExportRules
            .Where(rule => rule.EnforceState && rule.AttributeFlowRules.Any(m => m.Enabled && m.Generation != null && m.FlowsOnUpdateExport()))
            .Select(rule => (rule.ConnectedSystemId, rule.ConnectedSystemObjectTypeId))
            .ToHashSet();

        if (_driftGeneratedObjectTypes.Count == 0)
            return;

        var connectedSystemObjectIds = _pendingDriftEvaluations
            .Select(pending => pending.Cso)
            .Where(cso => cso.Id != Guid.Empty
                && cso.Status != ConnectedSystemObjectStatus.PendingProvisioning
                && _driftGeneratedObjectTypes.Contains((cso.ConnectedSystemId, cso.TypeId)))
            .Select(cso => cso.Id)
            .Distinct()
            .ToList();

        if (connectedSystemObjectIds.Count == 0)
            return;

        EnsureUniqueValueGenerationServiceBuilt();
        await _uniqueValueGenerationServer!.PrefetchAssignmentsAsync([], connectedSystemObjectIds, _uniqueValueResolveOptions!);
    }

    /// <summary>
    /// Evaluates one object's drift and stages its corrections for the page flush.
    /// </summary>
    /// <param name="cso">The Connected System Object that was just processed.</param>
    /// <param name="mvo">The Metaverse Object the CSO is joined to.</param>
    /// <param name="heldPendingExport">The object's Pending Export when it holds a change until an Initial Password is
    /// delivered (#2039), until Exchange acts (#2021), or while an eventually consistent Connected System catches up,
    /// inside the window its Connector declares (#3210), whose held change the correction must neither restate nor drop
    /// (#2501); otherwise null.</param>
    /// <param name="heldReferenceAnswers">The database's answers for the attributes the page load left out of the object
    /// (#2818); null for an object loaded whole.</param>
    /// <param name="connections">The batch's connections, for an enforcing rule scoped by connection (#2021, #2820).</param>
    /// <param name="heldReferenceMetaverseObjectIds">For each object a reference held for settling names on the page, the
    /// Metaverse Object it is joined to (#3210); null when the page holds none.</param>
    protected void EvaluateDriftAndEnforceState(ConnectedSystemObject cso, MetaverseObject? mvo, PendingExport? heldPendingExport = null,
        IReadOnlyCollection<DriftHeldReferenceAnswer>? heldReferenceAnswers = null, MetaverseObjectConnections? connections = null,
        IReadOnlyDictionary<Guid, Guid>? heldReferenceMetaverseObjectIds = null)
    {
        // Skip if no drift detection export rules exist
        if (_driftDetectionExportRules == null || _driftDetectionExportRules.Count == 0)
        {
            return;
        }

        // Skip if CSO is not joined to an MVO
        if (mvo == null && cso.MetaverseObject == null)
        {
            return;
        }

        var targetMvo = mvo ?? cso.MetaverseObject!;

        using var span = Diagnostics.Sync.StartSpan("EvaluateDriftAndEnforceState");
        span.SetTag("csoId", cso.Id);
        span.SetTag("mvoId", targetMvo.Id);

        DriftDetectionResult result;
        try
        {
            result = _syncServer.EvaluateDrift(
                cso,
                targetMvo,
                _driftDetectionExportRules,
                _importMappingCache,
                _attributePriorityContext,
                _uniqueValueResolveOptions,
                heldReferenceAnswers,
                connections,
                _driftCoveringExportRules);
        }
        catch (ScopingCriterionFailedException scopingEx)
        {
            // Several enforcing rules apply and one's scope could not be decided for this object (#2820): which rule may
            // correct it is unknown, so nothing is corrected and the object is reported, as export staging reports it.
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = cso;
            runProfileExecutionItem.ConnectedSystemObjectId = cso.Id;
            runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed;
            ActivityMessage.SetError(runProfileExecutionItem, ActivityMessage.DriftNotChecked(ActivityMessage.CauseOf(scopingEx)));
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            Log.Warning("EvaluateDriftAndEnforceState: Enforcing rule scope for CSO {CsoId} could not be decided: {Message}",
                cso.Id, LogSanitiser.Sanitise(scopingEx.Message));
            span.SetSuccess();
            return;
        }
        catch (SyncExpressionEvaluationException expressionEx)
        {
            // An enforced export expression failed while working out what this object should hold (#2180). Reported
            // against the object exactly as export staging reports the same failure, never only logged, and nothing is
            // staged for it, so the Connected System keeps its values. One object's failure never fails the page.
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = cso;
            runProfileExecutionItem.ConnectedSystemObjectId = cso.Id;
            runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ExpressionEvaluationError;
            ActivityMessage.SetError(runProfileExecutionItem, ActivityMessage.DriftNotChecked(ActivityMessage.ExpressionEvaluationFailed(expressionEx, targetMvo.Id)));
            runProfileExecutionItem.ErrorStackTrace = expressionEx.StackTrace;
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            Log.Error(expressionEx, "EvaluateDriftAndEnforceState: Expression evaluation error checking CSO {CsoId} for drift. Target attribute '{Attribute}', expression '{Expression}'.",
                cso.Id, LogSanitiser.Sanitise(expressionEx.TargetAttributeName), LogSanitiser.Sanitise(expressionEx.Expression));
            span.SetSuccess();
            return;
        }
        catch (SyncExpressionMissingInputException missingInputEx)
        {
            // Missing Input Behaviour is Fail the object: as export staging does, nothing is staged for the object and
            // the fault is reported against it (#2180).
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = cso;
            runProfileExecutionItem.ConnectedSystemObjectId = cso.Id;
            runProfileExecutionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.ExpressionMissingInput;
            ActivityMessage.SetError(runProfileExecutionItem, ActivityMessage.DriftNotChecked(missingInputEx.Describe()));
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            Log.Warning("EvaluateDriftAndEnforceState: Expression not evaluated checking CSO {CsoId} for drift; no value for {MissingInputs}. Target attribute '{Attribute}', expression '{Expression}'.",
                cso.Id, LogSanitiser.Sanitise(string.Join(", ", missingInputEx.MissingInputs)),
                LogSanitiser.Sanitise(missingInputEx.TargetAttributeName), LogSanitiser.Sanitise(missingInputEx.Expression));
            span.SetSuccess();
            return;
        }

        // Mapping-level errors (#2180): the attribute is left as it is and the error is recorded against the object, in
        // the words export staging uses for the same fault; the object's other attributes are still corrected.
        foreach (var attributeFlowError in result.AttributeFlowErrors)
        {
            var errorRpei = _activity.PrepareRunProfileExecutionItem();
            errorRpei.ConnectedSystemObject = cso;
            errorRpei.ConnectedSystemObjectId = cso.Id;
            var (errorType, errorMessage) = DescribeAttributeFlowError(attributeFlowError, exporting: true, targetSystemName: _connectedSystem.Name);
            errorRpei.ErrorType = errorType;
            ActivityMessage.SetError(errorRpei, errorMessage);
            _activity.RunProfileExecutionItems.Add(errorRpei);
        }

        // An attribute several rules covering the object write (#2826): left uncorrected, the rest corrected. Reported once per
        // object and system per run, since export evaluation reports the same overlap when the object's exports are evaluated.
        if (result.RuleOverlap != null && _exportRuleOverlapsReported.Add((targetMvo.Id, result.RuleOverlap.ConnectedSystemId)))
            _activity.RunProfileExecutionItems.Add(BuildExportRuleOverlapRpei(targetMvo, result.RuleOverlap));

        if (heldPendingExport != null)
        {
            DriftDetectionService.DropCorrectionsRestatingHeldChanges(result, heldPendingExport, ExportSettlingCutoff, heldReferenceMetaverseObjectIds);
            DriftDetectionService.CarryOverReplacedPendingExport(result, heldPendingExport);
        }

        // A Drift Correction item is raised only where a correction was staged (#2180), never for a difference that
        // changes nothing.
        if (result.HasDrift && result.CorrectiveExports.Count > 0)
        {
            Log.Information("EvaluateDriftAndEnforceState: Detected {DriftCount} drifted attributes on CSO {CsoId}, " +
                "staged {ExportCount} corrective Pending Exports for batch save",
                result.DriftedAttributes.Count, cso.Id, result.CorrectiveExports.Count);

            span.SetTag("driftedAttributeCount", result.DriftedAttributes.Count);
            span.SetTag("correctiveExportCount", result.CorrectiveExports.Count);

            // Add corrective Pending Exports to the batch list for persistence during FlushPendingExportOperationsAsync.
            // These will be merged with any export evaluation PEs for the same CSO during export evaluation.
            _pendingExportsToCreate.AddRange(result.CorrectiveExports);

            // Create RPEI for drift correction to provide visibility in Activity UI
            // This shows that the delta sync detected unauthorised changes and staged corrective exports
            var runProfileExecutionItem = _activity.PrepareRunProfileExecutionItem();
            runProfileExecutionItem.ConnectedSystemObject = cso;
            runProfileExecutionItem.ConnectedSystemObjectId = cso.Id;
            runProfileExecutionItem.ObjectChangeType = ObjectChangeType.DriftCorrection;
            _activity.RunProfileExecutionItems.Add(runProfileExecutionItem);

            // Name this drift correction as the reason the corrective exports exist (#1223). Without it the
            // export run reads as an ordinary update, with nothing to say the values it is putting back were
            // changed behind JIM's back.
            if (runProfileExecutionItem.Id == Guid.Empty)
                runProfileExecutionItem.Id = TimeOrderedIds.New();
            foreach (var correctiveExport in result.CorrectiveExports)
                correctiveExport.RecordStager(runProfileExecutionItem.Id);

            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                SyncOutcomeBuilder.AddRootOutcome(runProfileExecutionItem,
                    ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection,
                    detailCount: result.DriftedAttributes.Count);
        }

        span.SetSuccess();
    }
}
