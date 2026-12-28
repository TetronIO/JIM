// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Localisation;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Activities.DTOs;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.Exchange;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;
using JIM.Utilities;
using Serilog;

namespace JIM.InMemoryData;

/// <summary>
/// Dictionary-based in-memory implementation of <see cref="ISyncRepository"/> for tests.
/// <para>
/// Provides deterministic behaviour without EF Core quirks (no auto-tracked navigation
/// properties, no change tracker identity conflicts, no try/catch fallback blocks).
/// Tests pre-populate data via public <c>Seed*</c> methods, then exercise sync processor
/// logic against the same <c>ISyncRepository</c> contract used in production.
/// </para>
/// </summary>
public partial class SyncRepository : ISyncRepository
{
    #region Storage

    private readonly Dictionary<Guid, ConnectedSystemObject> _csos = new();
    private readonly Dictionary<Guid, MetaverseObject> _mvos = new();
    private readonly Dictionary<Guid, PendingExport> _pendingExports = new();
    private readonly Dictionary<Guid, PendingPasswordChange> _pendingPasswordChanges = new();
    private readonly Dictionary<Guid, PendingExchangeChange> _pendingExchangeChanges = new();

    /// <summary>
    /// The queue rows a claim has handed out and not yet had back. Lets the attempt write honour the real
    /// repository's guard (only a row still Delivering takes an outcome) for rows that were claimed, while
    /// fixtures that arrange a row's state through the same write without ever claiming it are unaffected.
    /// </summary>
    private readonly HashSet<Guid> _claimedPasswordChangeIds = [];
    private readonly Dictionary<Guid, Activity> _activities = new();
    private readonly Dictionary<Guid, ActivityRunProfileExecutionItem> _rpeis = new();
    private readonly Dictionary<Guid, CausalEdge> _causalEdges = new();
    private readonly Dictionary<Guid, ActivityRunProfileExecutionItemMatchCandidate> _matchCandidates = new();

    /// <summary>
    /// When true, <see cref="BulkInsertRpeisAsync"/> returns true (simulating the production
    /// raw-SQL path) so the processor clears <c>_activity.RunProfileExecutionItems</c> after each
    /// page. Off by default because most existing tests assert against that in-memory collection.
    /// Tests exercising cross-page RPEI behaviour should opt in so the test exercises the code
    /// path used in production.
    /// </summary>
    public bool SimulateRawSqlPersistence { get; set; }

    /// <summary>
    /// When set, <see cref="UpdateActivityMessageAsync"/> throws for exactly this message. Lets tests
    /// prove that a failure to narrate progress (a database blip on a cosmetic write) does not fail the
    /// synchronisation operation itself.
    /// </summary>
    public string? FailActivityMessageUpdateFor { get; set; }

    /// <summary>
    /// When set, <see cref="StageProvisionedPasswordChangesAsync"/> throws it. Lets tests prove that failing to
    /// record that a newly provisioned account is owed a password leaves the export that created the account
    /// successful, which is the whole reason the password is staged rather than delivered inline.
    /// </summary>
    public Exception? FailProvisionedPasswordStagingWith { get; set; }

    /// <summary>
    /// When set, <see cref="StageExchangeChangesAsync"/> throws it, so a test can prove that failing to queue an
    /// account's Exchange change leaves the export that wrote the account successful, and is counted rather than silent.
    /// </summary>
    public Exception? FailExchangeChangeStagingWith { get; set; }

    /// <summary>
    /// When set, <see cref="UpdateConnectedSystemObjectsWithNewAttributeValuesAsync"/> throws it, so a test can prove
    /// that a batch failing after its exports succeeded still takes every one of them out of Executing (#2270).
    /// </summary>
    public Exception? FailConnectedSystemObjectUpdateWith { get; set; }

    /// <summary>
    /// When set, <see cref="GetAllSyncRulesAsync"/> throws it, so a test can make a step that reads the rules after a
    /// batch's exports came back (Collision Remediation) fail, and prove the batch's other results are not lost (#2197).
    /// </summary>
    public Exception? FailSyncRuleLoadWith { get; set; }

    /// <summary>
    /// When set, <see cref="MarkOwedInitialPasswordsAsSetByAttributeFlowAsync"/> throws it, so a test can prove that
    /// failing to record an export's write of the enabled state leaves the export successful and is counted (#2064).
    /// </summary>
    public Exception? FailInitialPasswordMarkingWith { get; set; }

    /// <summary>
    /// When set, <see cref="GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync"/> throws it, so a test can prove
    /// that a delivery which cannot read whether an enable is held keeps the change rather than guessing (#2064).
    /// </summary>
    public Exception? FailInitialPasswordHoldProbeWith { get; set; }

    /// <summary>
    /// When set, <see cref="CreateActivitiesAsync"/> throws it, so a test can prove that staging whose rows were written
    /// but whose Activities were not still counts the passwords as queued.
    /// </summary>
    public Exception? FailActivityCreationWith { get; set; }

    /// <summary>
    /// Called with the ids <see cref="UpdatePendingExportsAsync"/> writes, so a test can see when an export's status is
    /// written relative to the batch's other writes (#2173).
    /// </summary>
    public Action<IReadOnlyCollection<Guid>>? OnPendingExportsUpdated { get; set; }

    /// <summary>
    /// Called with what each <see cref="UpdatePendingExportResultsAsync"/> is handed, so a test can see which changes an
    /// export batch's results mark sent and which they revise (#2851).
    /// </summary>
    public Action<PendingExportResultWrite>? OnPendingExportResultsWritten { get; set; }

    private readonly Dictionary<int, ConnectedSystem> _connectedSystems = new();
    private readonly Dictionary<int, SyncRule> _syncRules = new();
    private readonly Dictionary<int, ConnectedSystemObjectType> _objectTypes = new();
    private readonly Dictionary<Guid, MetaverseObjectChange> _mvoChanges = new();
    private readonly Dictionary<Guid, ActivityPhase> _activityPhases = new();

    // Unique Value Generation (#242)
    private readonly Dictionary<Guid, GeneratedValueAssignment> _generatedValueAssignments = new();
    private readonly Dictionary<int, GeneratedValueSequence> _generatedValueSequences = new();
    private int _nextGeneratedValueSequenceId = 1;
    private readonly object _generatedValueSequenceLock = new();
    private readonly List<RetiredGeneratedValue> _retiredGeneratedValues = new();
    private long _nextRetiredGeneratedValueId = 1;
    private readonly Dictionary<int, SyncRuleMappingGeneration> _seededGenerations = new();

    // Secondary indexes
    private readonly Dictionary<int, HashSet<Guid>> _csosByConnectedSystem = new();
    private readonly Dictionary<int, HashSet<Guid>> _pendingExportsByCs = new();
    private readonly Dictionary<Guid, Guid> _pendingExportsByCsoId = new();
    private readonly Dictionary<Guid, HashSet<Guid>> _csosByMvo = new();

    // Configurable settings
    private int _syncPageSize = 100;
    private ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel _syncOutcomeTrackingLevel =
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None;
    private bool _csoChangeTrackingEnabled = true;
    private bool _mvoChangeTrackingEnabled = true;

    #endregion

    #region Test Inspection — Read-Only Access to Internal State

    /// <summary>All Connected System Objects, keyed by CSO ID.</summary>
    public IReadOnlyDictionary<Guid, ConnectedSystemObject> ConnectedSystemObjects => _csos;

    /// <summary>All Metaverse Objects, keyed by MVO ID.</summary>
    public IReadOnlyDictionary<Guid, MetaverseObject> MetaverseObjects => _mvos;

    /// <summary>
    /// The Connected System Object change records persisted without an execution item (quiet deletions), which the
    /// RPEIs therefore cannot carry.
    /// </summary>
    public IReadOnlyList<ConnectedSystemObjectChange> StandaloneCsoChanges => _standaloneCsoChanges;

    private readonly List<ConnectedSystemObjectChange> _standaloneCsoChanges = [];

    /// <summary>All Pending Exports, keyed by Pending Export ID.</summary>
    public IReadOnlyDictionary<Guid, PendingExport> PendingExports => _pendingExports;
    public IReadOnlyDictionary<Guid, PendingPasswordChange> PendingPasswordChanges => _pendingPasswordChanges;

    /// <summary>The Exchange queue (#2021), keyed by row ID.</summary>
    public IReadOnlyDictionary<Guid, PendingExchangeChange> PendingExchangeChanges => _pendingExchangeChanges;

    /// <summary>All activities, keyed by activity ID.</summary>
    public IReadOnlyDictionary<Guid, Activity> Activities => _activities;

    /// <summary>All Run Profile execution items, keyed by RPEI ID.</summary>
    public IReadOnlyDictionary<Guid, ActivityRunProfileExecutionItem> Rpeis => _rpeis;

    /// <summary>All Connected Systems, keyed by Connected System ID.</summary>
    public IReadOnlyDictionary<int, ConnectedSystem> ConnectedSystems => _connectedSystems;

    /// <summary>All Synchronisation Rules, keyed by Synchronisation Rule ID.</summary>
    public IReadOnlyDictionary<int, SyncRule> SyncRules => _syncRules;

    /// <summary>All Connected System Object Types, keyed by object type ID.</summary>
    public IReadOnlyDictionary<int, ConnectedSystemObjectType> ObjectTypes => _objectTypes;

    /// <summary>All Metaverse Object change records, keyed by change ID.</summary>
    public IReadOnlyDictionary<Guid, MetaverseObjectChange> MetaverseObjectChanges => _mvoChanges;

    /// <summary>All generated value assignments, keyed by assignment ID (#242).</summary>
    public IReadOnlyDictionary<Guid, GeneratedValueAssignment> GeneratedValueAssignments => _generatedValueAssignments;

    /// <summary>All generated value sequences, keyed by sequence ID (#242).</summary>
    public IReadOnlyDictionary<int, GeneratedValueSequence> GeneratedValueSequences => _generatedValueSequences;

    /// <summary>The retired values register (#242, Phase 6), in the order entries were written.</summary>
    public IReadOnlyList<RetiredGeneratedValue> RetiredGeneratedValues => _retiredGeneratedValues;

    #endregion

    #region Seeding API

    public void SeedConnectedSystem(ConnectedSystem cs)
    {
        _connectedSystems[cs.Id] = cs;
    }

    public void SeedObjectType(ConnectedSystemObjectType objectType)
    {
        _objectTypes[objectType.Id] = objectType;
    }

    /// <summary>
    /// An attribute's case-exact declaration (#2051), from the seeded Object Types and Connected System Objects; an
    /// attribute the repository has not seen ignores case, which is the declaration's default.
    /// </summary>
    private bool IsCaseExact(int attributeId) =>
        _objectTypes.Values.SelectMany(t => t.Attributes ?? []).FirstOrDefault(a => a.Id == attributeId)?.CaseExact
        ?? _csos.Values.SelectMany(c => c.AttributeValues).FirstOrDefault(av => av.AttributeId == attributeId && av.Attribute != null)?.Attribute?.CaseExact
        ?? false;

    public void SeedSyncRule(SyncRule syncRule)
    {
        _syncRules[syncRule.Id] = syncRule;
    }

    /// <summary>
    /// Test support: removes a previously seeded Synchronisation Rule, for scenarios where the configuration side
    /// deletes it. In production both sides read one database; here the rule deletion is written to the DbContext
    /// only, so a test mirrors it into this store.
    /// </summary>
    public void RemoveSyncRule(int syncRuleId)
    {
        _syncRules.Remove(syncRuleId);

        // The database nulls the join record's rule reference on delete and keeps the name (#348).
        foreach (var cso in _csos.Values.Where(c => c.JoinSyncRuleId == syncRuleId))
            cso.JoinSyncRuleId = null;
    }

    /// <summary>
    /// Test support: removes a previously seeded CSO, for scenarios that need the object gone again
    /// (for example previewing provisioning after removing the joined object).
    /// </summary>
    public void RemoveConnectedSystemObject(ConnectedSystemObject cso)
    {
        _csos.Remove(cso.Id);
        if (_csosByConnectedSystem.TryGetValue(cso.ConnectedSystemId, out var csSet))
            csSet.Remove(cso.Id);
        if (cso.MetaverseObjectId.HasValue && _csosByMvo.TryGetValue(cso.MetaverseObjectId.Value, out var mvoSet))
            mvoSet.Remove(cso.Id);
    }

    /// <summary>
    /// Test support: how many CSOs the repository holds, for zero-side-effect assertions.
    /// </summary>
    public int ConnectedSystemObjectCount => _csos.Count;

    public void SeedConnectedSystemObject(ConnectedSystemObject cso)
    {
        BumpRowVersion(cso);
        _csos[cso.Id] = cso;
        if (!_csosByConnectedSystem.TryGetValue(cso.ConnectedSystemId, out var csSet))
        {
            csSet = new HashSet<Guid>();
            _csosByConnectedSystem[cso.ConnectedSystemId] = csSet;
        }
        csSet.Add(cso.Id);

        if (cso.MetaverseObjectId.HasValue)
            AddToMvoIndex(cso.MetaverseObjectId.Value, cso.Id);
    }

    public void SeedMetaverseObject(MetaverseObject mvo)
    {
        _mvos[mvo.Id] = mvo;
    }

    public void SeedPendingExport(PendingExport pe)
    {
        _pendingExports[pe.Id] = pe;
        if (!_pendingExportsByCs.TryGetValue(pe.ConnectedSystemId, out var csSet))
        {
            csSet = new HashSet<Guid>();
            _pendingExportsByCs[pe.ConnectedSystemId] = csSet;
        }
        csSet.Add(pe.Id);

        if (pe.ConnectedSystemObjectId.HasValue)
            _pendingExportsByCsoId[pe.ConnectedSystemObjectId.Value] = pe.Id;
    }

    public void SeedActivity(Activity activity)
    {
        _activities[activity.Id] = activity;
    }

    /// <summary>
    /// Removes all Pending Exports from the store. Used by tests to reset state between sync cycles.
    /// </summary>
    public void ClearAllPendingExports()
    {
        _pendingExports.Clear();
        _pendingExportsByCs.Clear();
        _pendingExportsByCsoId.Clear();
    }

    public void SetSyncPageSize(int pageSize) => _syncPageSize = pageSize;

    public void SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel level)
        => _syncOutcomeTrackingLevel = level;

    public void SetCsoChangeTrackingEnabled(bool enabled) => _csoChangeTrackingEnabled = enabled;
    public void SetMvoChangeTrackingEnabled(bool enabled) => _mvoChangeTrackingEnabled = enabled;

    /// <summary>
    /// Seeds a generated value assignment directly, bypassing <see cref="CreateGeneratedValueAssignmentsAsync"/>'s
    /// conflict detection (#242). Tests that want to exercise the conflict path seed the colliding assignment
    /// this way, then call the real create method to observe <see cref="GeneratedValueConflictException"/>.
    /// </summary>
    public void SeedGeneratedValueAssignment(GeneratedValueAssignment assignment)
        => _generatedValueAssignments[assignment.Id] = assignment;

    /// <summary>
    /// Seeds a generated value sequence directly, assigning it an id if it does not already have one (#242).
    /// </summary>
    /// <summary>
    /// Seeds a retired values register entry directly (#242, Phase 6). A missing <see cref="RetiredGeneratedValue.Id"/>
    /// is numbered; a missing <see cref="RetiredGeneratedValue.NormalisedValue"/> is the lower-cased value.
    /// </summary>
    public void SeedRetiredGeneratedValue(RetiredGeneratedValue retired)
    {
        if (retired.Id == 0)
            retired.Id = _nextRetiredGeneratedValueId++;
        else if (retired.Id >= _nextRetiredGeneratedValueId)
            _nextRetiredGeneratedValueId = retired.Id + 1;

        retired.NormalisedValue ??= retired.Value.ToLowerInvariant();
        _retiredGeneratedValues.Add(retired);
    }

    /// <summary>
    /// Makes a generated mapping's settings row known to the register writes (#242, Phase 6), for unit tests that
    /// seed assignments without seeding the Synchronisation Rule that owns the generation. The real repository joins
    /// the settings row; a write for an assignment whose generation is unknown here retires nothing, exactly as that
    /// join would find nothing.
    /// </summary>
    public void SeedGeneration(SyncRuleMappingGeneration generation) => _seededGenerations[generation.Id] = generation;

    public void SeedGeneratedValueSequence(GeneratedValueSequence sequence)
    {
        if (sequence.Id == 0)
            sequence.Id = _nextGeneratedValueSequenceId++;
        else if (sequence.Id >= _nextGeneratedValueSequenceId)
            _nextGeneratedValueSequenceId = sequence.Id + 1;

        _generatedValueSequences[sequence.Id] = sequence;
    }

    #endregion

    #region Connected System Object — Reads

    public Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null)
    {
        var csos = GetCsosForSystem(connectedSystemId);
        if (partitionId != null)
            csos = csos.Where(c => c.PartitionId == partitionId);
        return Task.FromResult(csos.Count());
    }

    public Task<int> GetNonObsoleteConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null)
    {
        var csos = GetCsosForSystem(connectedSystemId).Where(c => c.Status != ConnectedSystemObjectStatus.Obsolete);
        if (partitionId != null)
            csos = csos.Where(c => c.PartitionId == partitionId);
        return Task.FromResult(csos.Count());
    }

    public Task<int> GetConnectedSystemObjectModifiedSinceCountAsync(int connectedSystemId, DateTime modifiedSince)
    {
        var count = GetCsosForSystem(connectedSystemId)
            .Count(c => IsModifiedSince(c, modifiedSince));
        return Task.FromResult(count);
    }

    /// <summary>
    /// Delta sync's "modified since" test, exactly the production query's: a CSO counts when it is marked pending
    /// synchronisation (#2092), for derived-input re-evaluation (#1750) or for scope review (#892), or was created OR
    /// last updated after the watermark. Strict, as PostgreSQL's is: an object last written at the instant the watermark
    /// records was processed by the run that wrote the watermark. A newly imported CSO has no LastUpdated until something changes it, so
    /// testing LastUpdated alone hid every joiner from delta sync in tests (the production query never did).
    /// </summary>
    private static bool IsModifiedSince(ConnectedSystemObject cso, DateTime modifiedSince) =>
        cso.SynchronisationPending ||
        cso.DerivedInputChangePending ||
        cso.ScopeReviewPending ||
        cso.Created > modifiedSince ||
        (cso.LastUpdated.HasValue && cso.LastUpdated.Value > modifiedSince);

    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsAsync(
        int connectedSystemId, int page, int pageSize, int? knownTotalCount = null, Guid? afterId = null,
        int? objectTypeId = null, DateTime? createdOnOrAfter = null, IReadOnlyCollection<Guid>? onlyIds = null)
    {
        if (afterId.HasValue)
        {
            // Keyset path: order by Id (matching the production loader's keyset ordering) and
            // return the first page of rows sorting after the cursor. .NET Guid comparison is
            // used for both the ordering and the filter, so the cursor chain is self-consistent
            // within this provider, mirroring the production contract.
            var afterIdValue = afterId.Value;
            var remaining = ApplySyncPageFilters(GetCsosForSystem(connectedSystemId), objectTypeId, createdOnOrAfter, onlyIds)
                .OrderBy(c => c.Id)
                .Where(c => c.Id.CompareTo(afterIdValue) > 0)
                .ToList();
            var keysetResult = BuildPagedResult(remaining, 1, pageSize);
            keysetResult.CurrentPage = page;
            return Task.FromResult(WithResolvedReferences(keysetResult));
        }

        var all = ApplySyncPageFilters(GetCsosForSystem(connectedSystemId), objectTypeId, createdOnOrAfter, onlyIds)
            .OrderBy(c => c.Created).ThenBy(c => c.Id)
            .ToList();
        return Task.FromResult(WithResolvedReferences(BuildPagedResult(all, page, pageSize)));
    }

    public Task<List<Guid>> GetConnectedSystemObjectIdsAsync(int connectedSystemId, int pageSize, Guid afterId, DateTime createdOnOrAfter)
        => Task.FromResult(SweepIdPage(ApplySyncPageFilters(GetCsosForSystem(connectedSystemId), null, createdOnOrAfter), pageSize, afterId));

    /// <summary>
    /// A closing sweep's id page (#2861), ordered and cursored as the keyset page loaders are.
    /// </summary>
    private static List<Guid> SweepIdPage(IEnumerable<ConnectedSystemObject> selection, int pageSize, Guid afterId)
        => selection
            .OrderBy(c => c.Id)
            .Where(c => c.Id.CompareTo(afterId) > 0)
            .Take(pageSize)
            .Select(c => c.Id)
            .ToList();

    /// <summary>
    /// The page loaders' optional Object Type, creation-floor (#2492) and id (#2861) filters, as the production loaders
    /// apply them.
    /// </summary>
    private static IEnumerable<ConnectedSystemObject> ApplySyncPageFilters(
        IEnumerable<ConnectedSystemObject> csos, int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds = null)
    {
        // Tests often build objects with only the Type navigation set, so match on either.
        if (objectTypeId.HasValue)
            csos = csos.Where(c => c.TypeId == objectTypeId.Value || c.Type?.Id == objectTypeId.Value);
        if (createdOnOrAfter.HasValue)
            csos = csos.Where(c => c.Created >= createdOnOrAfter.Value);
        if (onlyIds != null)
        {
            var ids = onlyIds.ToHashSet();
            csos = csos.Where(c => ids.Contains(c.Id));
        }
        return csos;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <paramref name="valueLoadPlan"/> is not applied (#2818): the store hands out its own instances, which a page must
    /// not lose values from, so every object is loaded whole, which is always correct. The comparison it stands in for is
    /// answered here all the same (<see cref="GetDriftHeldReferenceAnswersAsync"/>).
    /// </remarks>
    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsModifiedSinceAsync(
        int connectedSystemId, DateTime modifiedSince, int page, int pageSize, int? knownTotalCount = null, Guid? afterId = null,
        int? objectTypeId = null, DateTime? createdOnOrAfter = null, SynchronisationValueLoadPlan? valueLoadPlan = null,
        IReadOnlyCollection<Guid>? onlyIds = null)
    {
        var modified = ApplySyncPageFilters(GetCsosForSystem(connectedSystemId), objectTypeId, createdOnOrAfter, onlyIds)
            .Where(c => IsModifiedSince(c, modifiedSince));

        if (afterId.HasValue)
        {
            // Keyset path, as for GetConnectedSystemObjectsAsync: order by Id and return the first page after the
            // cursor, so rows deleted by an earlier page cannot shift later rows past the caller.
            var afterIdValue = afterId.Value;
            var remaining = modified
                .OrderBy(c => c.Id)
                .Where(c => c.Id.CompareTo(afterIdValue) > 0)
                .ToList();
            var keysetResult = BuildPagedResult(remaining, 1, pageSize);
            keysetResult.CurrentPage = page;
            return Task.FromResult(WithResolvedReferences(keysetResult));
        }

        var filtered = modified
            .OrderBy(c => c.Created).ThenBy(c => c.Id)
            .ToList();
        return Task.FromResult(WithResolvedReferences(BuildPagedResult(filtered, page, pageSize)));
    }

    public Task<List<Guid>> GetConnectedSystemObjectIdsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince, int pageSize, Guid afterId,
        DateTime createdOnOrAfter)
        => Task.FromResult(SweepIdPage(ApplySyncPageFilters(GetCsosForSystem(connectedSystemId), null, createdOnOrAfter)
            .Where(c => IsModifiedSince(c, modifiedSince)), pageSize, afterId));

    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsAsync(int connectedSystemId, int pageSize, Guid afterId,
        int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap)
        => Task.FromResult(ValueCountPage(ApplySyncPageFilters(GetCsosForSystem(connectedSystemId), objectTypeId, createdOnOrAfter, onlyIds),
            pageSize, afterId, valueCountCap));

    /// <inheritdoc />
    /// <remarks>
    /// <paramref name="valueLoadPlan"/> is not applied, as the page load does not apply it here: every object is loaded
    /// whole, so every value is counted.
    /// </remarks>
    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince,
        int pageSize, Guid afterId, int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap,
        SynchronisationValueLoadPlan? valueLoadPlan = null, IReadOnlyCollection<Guid>? earlierCandidateIds = null)
        => Task.FromResult(ValueCountPage(ApplySyncPageFilters(GetCsosForSystem(connectedSystemId), objectTypeId, createdOnOrAfter, onlyIds)
            .Where(c => IsModifiedSince(c, modifiedSince)), pageSize, afterId, valueCountCap));

    /// <inheritdoc />
    /// <remarks>
    /// Always empty: the page load here does not apply the plan, so every object is loaded whole and was counted whole.
    /// </remarks>
    public Task<IReadOnlyDictionary<Guid, int>> GetConnectedSystemObjectValueCountsLoadedWholeOnPageAsync(IReadOnlyCollection<Guid> pageObjectIds,
        SynchronisationValueLoadPlan valueLoadPlan, int valueCountCap)
        => Task.FromResult<IReadOnlyDictionary<Guid, int>>(new Dictionary<Guid, int>());

    /// <summary>
    /// A page plan (#2934): the objects the keyset page loaders would return, ordered and cursored as they are, each with its
    /// value count capped at <paramref name="valueCountCap"/>.
    /// </summary>
    private static List<(Guid Id, int ValueCount)> ValueCountPage(IEnumerable<ConnectedSystemObject> selection, int pageSize, Guid afterId,
        int valueCountCap)
        => selection
            .OrderBy(c => c.Id)
            .Where(c => c.Id.CompareTo(afterId) > 0)
            .Take(pageSize)
            .Select(c => (c.Id, Math.Min(c.AttributeValues.Count, valueCountCap)))
            .ToList();

    public Task<IReadOnlySet<int>> GetConnectedSystemObjectTypeIdsInUseAsync(int connectedSystemId)
    {
        // Tests often build objects with only the Type navigation set, so read either.
        IReadOnlySet<int> inUse = GetCsosForSystem(connectedSystemId)
            .Select(c => c.TypeId != 0 ? c.TypeId : c.Type?.Id ?? 0)
            .Where(id => id != 0)
            .ToHashSet();
        return Task.FromResult(inUse);
    }

    public Task<Dictionary<int, IReadOnlySet<int>>> GetReferencedObjectTypeIdsAsync(IReadOnlyCollection<int> attributeIds)
    {
        var wanted = attributeIds.ToHashSet();
        var result = wanted.ToDictionary(id => id, _ => (IReadOnlySet<int>)new HashSet<int>());
        foreach (var av in _csos.Values.SelectMany(c => c.AttributeValues)
                     .Where(av => wanted.Contains(av.AttributeId) && av.ReferenceValueId.HasValue))
        {
            if (_csos.TryGetValue(av.ReferenceValueId!.Value, out var target))
                ((HashSet<int>)result[av.AttributeId]).Add(target.TypeId != 0 ? target.TypeId : target.Type?.Id ?? 0);
        }
        return Task.FromResult(result);
    }

    /// <summary>
    /// The Connected System Objects <see cref="GetConnectedSystemObjectAsync"/> has been asked for, in call order.
    /// Lets a test prove which objects an evaluation actually put to the engine, rather than only what it reported
    /// (#1437: an Attribute Flow preview skips objects the rule does not manage, and skipping them is the whole
    /// difference between a preview that runs over a subset and one that evaluates a whole system twice).
    /// </summary>
    public List<Guid> RequestedConnectedSystemObjectIds { get; } = [];

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectAsync(int connectedSystemId, Guid csoId)
    {
        RequestedConnectedSystemObjectIds.Add(csoId);
        _csos.TryGetValue(csoId, out var cso);
        if (cso != null && cso.ConnectedSystemId != connectedSystemId)
            cso = null;

        // Cloned per #1079 Regression B - see CloneForHydration. Callers add the result to the
        // update-path working set and later release its AttributeValues.
        return Task.FromResult(cso == null ? null : CloneForHydration(cso));
    }

    /// <inheritdoc />
    /// <remarks>The store holds one instance per object, so this is <see cref="GetConnectedSystemObjectAsync"/>.</remarks>
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectWithAttributeValuesAsync(int connectedSystemId, Guid csoId)
        => GetConnectedSystemObjectAsync(connectedSystemId, csoId);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(
        int connectedSystemId, int attributeId, int attributeValue)
    {
        var cso = GetCsosForSystem(connectedSystemId)
            .FirstOrDefault(c => c.AttributeValues
                .Any(av => av.AttributeId == attributeId && av.IntValue == attributeValue));
        return Task.FromResult(cso == null ? null : CloneForHydration(cso));
    }

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(
        int connectedSystemId, int attributeId, string attributeValue)
    {
        // Mirrors the Postgres lookup: exact for a case-exact attribute, else ignoring case (#2051).
        var caseExact = IsCaseExact(attributeId);
        var key = IdentifierKey.For(attributeValue, caseExact);
        var cso = GetCsosForSystem(connectedSystemId)
            .FirstOrDefault(c => c.AttributeValues
                .Any(av => av.AttributeId == attributeId && av.StringValue != null && IdentifierKey.For(av.StringValue, caseExact) == key));
        return Task.FromResult(cso == null ? null : CloneForHydration(cso));
    }

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(
        int connectedSystemId, int attributeId, Guid attributeValue)
    {
        var cso = GetCsosForSystem(connectedSystemId)
            .FirstOrDefault(c => c.AttributeValues
                .Any(av => av.AttributeId == attributeId && av.GuidValue == attributeValue));
        return Task.FromResult(cso == null ? null : CloneForHydration(cso));
    }

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(
        int connectedSystemId, int attributeId, long attributeValue)
    {
        var cso = GetCsosForSystem(connectedSystemId)
            .FirstOrDefault(c => c.AttributeValues
                .Any(av => av.AttributeId == attributeId && av.LongValue == attributeValue));
        return Task.FromResult(cso == null ? null : CloneForHydration(cso));
    }

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(
        int connectedSystemId, int attributeId, decimal attributeValue)
    {
        var cso = GetCsosForSystem(connectedSystemId)
            .FirstOrDefault(c => c.AttributeValues
                // Numeric equality, so a stored 4200.00 matches a supplied 4200 (#1283).
                .Any(av => av.AttributeId == attributeId && av.DecimalValue == attributeValue));
        return Task.FromResult(cso == null ? null : CloneForHydration(cso));
    }

    /// <inheritdoc />
    /// <remarks>The first object in store order holding the value, among those deletion detection compared (#2948): the Object
    /// Type, in the Partition when one is given, not Pending Provisioning.</remarks>
    public Task<List<ConnectedSystemObjectExternalIdMatch?>> GetConnectedSystemObjectExternalIdMatchesAsync<T>(int connectedSystemId, int objectTypeId, int? partitionId,
        int attributeId, IReadOnlyList<T> attributeValues) where T : notnull
    {
        Func<ConnectedSystemObjectAttributeValue, T, bool> holds;
        if (typeof(T) == typeof(string))
        {
            var caseExact = IsCaseExact(attributeId);
            holds = (av, value) => av.StringValue != null && IdentifierKey.AreSame(av.StringValue, (string)(object)value, caseExact);
        }
        else if (typeof(T) == typeof(int))
            holds = (av, value) => av.IntValue == (int)(object)value;
        else if (typeof(T) == typeof(long))
            holds = (av, value) => av.LongValue == (long)(object)value;
        else if (typeof(T) == typeof(decimal))
            // Numeric equality, so a stored 4200.00 matches a supplied 4200 (#1283).
            holds = (av, value) => av.DecimalValue == (decimal)(object)value;
        else if (typeof(T) == typeof(Guid))
            holds = (av, value) => av.GuidValue == (Guid)(object)value;
        else
            throw new ArgumentOutOfRangeException(nameof(attributeValues), typeof(T).Name,
                $"Connected System Objects cannot be looked up by an External ID of type {typeof(T).Name}.");

        var csos = GetCsosForSystem(connectedSystemId)
            .Where(c => c.TypeId == objectTypeId && c.Status != ConnectedSystemObjectStatus.PendingProvisioning
                        && (partitionId == null || c.PartitionId == partitionId))
            .ToList();
        var matches = attributeValues
            .Select(value => csos.Where(c => c.AttributeValues.Any(av => av.AttributeId == attributeId && holds(av, value))).ToList())
            .Select(holders => holders.Count == 0
                ? null
                : new ConnectedSystemObjectExternalIdMatch(holders[0].Id, holders[0].Status, holders[0].TypeId, holders.Count))
            .ToList();
        return Task.FromResult(matches);
    }

    /// <inheritdoc />
    /// <remarks>Each object is cloned, as the single-value lookups clone the object they return.</remarks>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForDeletionDetectionAsync(int connectedSystemId, IReadOnlyCollection<Guid> csoIds)
    {
        var ids = csoIds.ToHashSet();
        return Task.FromResult(GetCsosForSystem(connectedSystemId).Where(c => ids.Contains(c.Id)).Select(CloneForHydration).ToList());
    }

    public virtual Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAsync(
        int connectedSystemId, int objectTypeId, string secondaryExternalIdValue)
    {
        // Same thing? Ignoring case unless the secondary external id attribute is case-exact (#2051).
        var cso = GetCsosForSystem(connectedSystemId)
            .FirstOrDefault(c => c.TypeId == objectTypeId &&
                c.SecondaryExternalIdAttributeId.HasValue &&
                c.AttributeValues.Any(av =>
                    av.AttributeId == c.SecondaryExternalIdAttributeId.Value &&
                    av.StringValue != null &&
                    IdentifierKey.AreSame(av.StringValue, secondaryExternalIdValue, IsCaseExact(av.AttributeId))));

        // Cloned for the same reason as GetConnectedSystemObjectsByIdsAsync (#1079 Regression B):
        // this is the confirming import's PendingProvisioning fallback lookup path
        // (SyncImportTaskProcessor.HydrateCsoAsync), whose result can end up in the update-path
        // working set and later have its AttributeValues released. Without cloning, that release
        // would empty the store's own copy too.
        return Task.FromResult(cso == null ? null : CloneForHydration(cso));
    }

    /// <summary>
    /// Honest in-memory equivalent of the Postgres batch query: same predicate as
    /// <see cref="GetConnectedSystemObjectBySecondaryExternalIdAsync"/> (<c>StringValue</c> equality
    /// against that CSO's own configured secondary external id attribute, ignoring case unless the
    /// attribute is case-exact), evaluated for many values at once, each match reported under the value
    /// asked for. Virtual so tests can spy on call counts to
    /// prove the import pipeline batches this per page instead of calling it per object.
    /// </summary>
    /// <param name="secondaryExternalIdAttributeId">The object type's CURRENT secondary external ID
    /// attribute id. The in-memory store has no index to protect, but the parameter's semantics are
    /// still enforced: combined with the existing <c>SecondaryExternalIdAttributeId</c> check below,
    /// only a CSO whose own configured secondary attribute equals this value can match (see the
    /// Postgres implementation for why that is the coherent behaviour, not merely an index aid).
    /// </param>
    public virtual Task<IReadOnlyList<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>> GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync(
        int connectedSystemId, int objectTypeId, int secondaryExternalIdAttributeId, IReadOnlyCollection<string> secondaryExternalIdValues)
    {
        var results = new List<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>();
        if (secondaryExternalIdValues.Count == 0)
            return Task.FromResult<IReadOnlyList<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>>(results);

        var caseExact = IsCaseExact(secondaryExternalIdAttributeId);
        var requestedByKey = secondaryExternalIdValues
            .Distinct(StringComparer.Ordinal)
            .GroupBy(value => IdentifierKey.For(value, caseExact), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        foreach (var cso in GetCsosForSystem(connectedSystemId))
        {
            if (cso.TypeId != objectTypeId ||
                cso.SecondaryExternalIdAttributeId != secondaryExternalIdAttributeId)
                continue;

            foreach (var av in cso.AttributeValues.Where(av =>
                av.AttributeId == secondaryExternalIdAttributeId &&
                av.AttributeId == cso.SecondaryExternalIdAttributeId!.Value &&
                av.StringValue != null &&
                requestedByKey.ContainsKey(IdentifierKey.For(av.StringValue, caseExact))))
            {
                results.AddRange(requestedByKey[IdentifierKey.For(av.StringValue!, caseExact)].Select(requested => (requested, cso.Id, cso.Status)));
            }
        }

        return Task.FromResult<IReadOnlyList<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>>(results);
    }

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(
        int connectedSystemId, string secondaryExternalIdValue)
    {
        var cso = GetCsosForSystem(connectedSystemId)
            .FirstOrDefault(c =>
                c.SecondaryExternalIdAttributeId.HasValue &&
                c.AttributeValues.Any(av =>
                    av.AttributeId == c.SecondaryExternalIdAttributeId.Value &&
                    av.StringValue == secondaryExternalIdValue));
        return Task.FromResult(cso == null ? null : CloneForHydration(cso));
    }

    /// <summary>
    /// SPEC-1082 D8: honest in-memory equivalent of the Postgres projection - keys each CSO by its
    /// primary external ID, or its secondary when it has no primary yet, and carries the stored
    /// hash/fingerprint/status/partition alongside the CSO ID.
    /// </summary>
    public virtual Task<Dictionary<string, CsoImportStateLookupEntry>> GetAllCsoImportStateLookupAsync(int connectedSystemId) =>
        Task.FromResult(BuildCsoImportStateLookup(connectedSystemId));

    /// <summary>
    /// #2705: honest in-memory equivalent of the Postgres per-page lookup: the entries the whole lookup holds for the keys
    /// asked about, built by the same code, so the two cannot disagree. Refuses a key ignoring case outside ASCII, as the
    /// Postgres implementation does, so a caller that forgets to load the whole lookup for one fails here too. Virtual so
    /// tests can see what a run asked for.
    /// </summary>
    public virtual Task<Dictionary<string, CsoImportStateLookupEntry>> GetCsoImportStateLookupByExternalIdsAsync(int connectedSystemId, IReadOnlyCollection<CsoExternalIdProbe> probes)
    {
        CsoLookupKey.EnsureCanBeLookedUpInDatabase(probes);

        var asked = probes.Select(probe => CsoLookupKey.For(connectedSystemId, probe.AttributeId, probe.ValueKey)).ToHashSet(CsoLookupKey.Comparer);
        var result = BuildCsoImportStateLookup(connectedSystemId)
            .Where(entry => asked.Contains(entry.Key))
            .ToDictionary(entry => entry.Key, entry => entry.Value, CsoLookupKey.Comparer);
        return Task.FromResult(result);
    }

    /// <summary>
    /// SPEC-1082 D8: keys each CSO by its primary external ID, or its secondary when it has no primary yet, and carries the
    /// stored hash/fingerprint/status/partition alongside the CSO ID.
    /// </summary>
    private Dictionary<string, CsoImportStateLookupEntry> BuildCsoImportStateLookup(int connectedSystemId)
    {
        var result = new Dictionary<string, CsoImportStateLookupEntry>(CsoLookupKey.Comparer);
        foreach (var cso in GetCsosForSystem(connectedSystemId))
        {
            var entry = new CsoImportStateLookupEntry(cso.Id, cso.ImportStateHash, cso.ImportStateFingerprint, cso.Status, cso.PartitionId);

            // Try primary external ID first
            var primaryAv = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == cso.ExternalIdAttributeId);
            var primaryValue = GetExternalIdValueString(cso, primaryAv);

            if (primaryValue != null)
            {
                var cacheKey = CsoLookupKey.For(connectedSystemId, cso.ExternalIdAttributeId, primaryValue);
                result.TryAdd(cacheKey, entry);
                continue;
            }

            // Fall back to secondary external ID (PendingProvisioning CSOs)
            if (cso.SecondaryExternalIdAttributeId.HasValue)
            {
                var secondaryAv = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == cso.SecondaryExternalIdAttributeId);
                var secondaryValue = GetExternalIdValueString(cso, secondaryAv);

                if (secondaryValue != null)
                {
                    var cacheKey = CsoLookupKey.For(connectedSystemId, cso.SecondaryExternalIdAttributeId.Value, secondaryValue);
                    result.TryAdd(cacheKey, entry);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// SPEC-1082 D6: honest in-memory equivalent of the Postgres stamp writer. Since <see cref="_csos"/>
    /// IS the live graph, stamping is a direct property assignment; deliberately does not touch
    /// <see cref="ConnectedSystemObject.LastUpdated"/>.
    /// </summary>
    public Task StampImportStateAsync(IReadOnlyCollection<(Guid CsoId, Guid? Hash, Guid? Fingerprint)> stamps)
    {
        var matches = stamps
            .Select(s => (Stamp: s, Cso: _csos.TryGetValue(s.CsoId, out var cso) ? cso : null))
            .Where(m => m.Cso != null);

        foreach (var (stamp, cso) in matches)
        {
            cso!.ImportStateHash = stamp.Hash;
            cso.ImportStateFingerprint = stamp.Fingerprint;
        }
        return Task.CompletedTask;
    }

    public virtual Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds)
    {
        var idSet = new HashSet<Guid>(csoIds);
        var result = GetCsosForSystem(connectedSystemId)
            .Where(cso => idSet.Contains(cso.Id))
            .Select(CloneForHydration)
            .ToList();
        return Task.FromResult(result);
    }

    /// <summary>
    /// Clones a stored CSO for hand-off to hydration callers, giving it its own AttributeValues
    /// list (referencing the same attribute value instances, not the store's list). Real Postgres
    /// hydration already hands out an independent, untracked graph per call; this fake must match
    /// that so callers who release their working copy's AttributeValues afterwards (e.g.
    /// SyncImportTaskProcessor bounding memory at import scale, #1079 Regression B) cannot
    /// accidentally empty the store's own copy by mutating a shared list reference.
    /// </summary>
    private static ConnectedSystemObject CloneForHydration(ConnectedSystemObject cso) => new()
    {
        Id = cso.Id,
        Created = cso.Created,
        LastUpdated = cso.LastUpdated,
        Type = cso.Type,
        TypeId = cso.TypeId,
        ConnectedSystem = cso.ConnectedSystem,
        ConnectedSystemId = cso.ConnectedSystemId,
        Partition = cso.Partition,
        PartitionId = cso.PartitionId,
        ExternalIdAttributeId = cso.ExternalIdAttributeId,
        SecondaryExternalIdAttributeId = cso.SecondaryExternalIdAttributeId,
        AttributeValues = new ReferenceIndexedList<ConnectedSystemObjectAttributeValue>(cso.AttributeValues),
        Status = cso.Status,
        MetaverseObject = cso.MetaverseObject,
        MetaverseObjectId = cso.MetaverseObjectId,
        JoinType = cso.JoinType,
        DateJoined = cso.DateJoined,
        JoinMethod = cso.JoinMethod,
        JoinSyncRuleId = cso.JoinSyncRuleId,
        JoinSyncRuleName = cso.JoinSyncRuleName,
        JoinObjectMatchingRuleId = cso.JoinObjectMatchingRuleId,
        JoinMatchValue = cso.JoinMatchValue,
        ScopeReviewPending = cso.ScopeReviewPending,
        LastScopeEvaluatedAt = cso.LastScopeEvaluatedAt,
        DerivedInputChangePending = cso.DerivedInputChangePending,
        DisabledByJimAt = cso.DisabledByJimAt
    };

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds)
        => GetConnectedSystemObjectsByIdsAsync(connectedSystemId, csoIds);

    /// <summary>
    /// #2817: the whole load (through the overridable overload, so a spy counting loads sees this one too), each clone then
    /// keeping, of the excluded attributes, only the included values. The store's own object keeps every value.
    /// </summary>
    public virtual async Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int> excludedAttributeIds, IReadOnlyCollection<Guid> includedValueIds)
    {
        var excluded = excludedAttributeIds.ToHashSet();
        var included = includedValueIds.ToHashSet();
        var csos = await GetConnectedSystemObjectsByIdsAsync(connectedSystemId, csoIds);
        foreach (var cso in csos)
        {
            cso.AttributeValues = new ReferenceIndexedList<ConnectedSystemObjectAttributeValue>(cso.AttributeValues
                .Where(av => !excluded.Contains(av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id ?? 0) || included.Contains(av.Id)));
        }

        return csos;
    }

    /// <summary>
    /// #2818: each answer worked out from the stored values, as <see cref="DriftHeldReferenceAnswer.Compute"/> works it out:
    /// a held value resolves to the Metaverse Object its referenced object is joined to now.
    /// </summary>
    public virtual Task<List<DriftHeldReferenceAnswer>> GetDriftHeldReferenceAnswersAsync(IReadOnlyList<DriftHeldReferenceQuestion> questions)
    {
        var answers = questions.Select(question =>
        {
            var held = _csos.TryGetValue(question.ConnectedSystemObjectId, out var cso)
                ? cso.AttributeValues.Where(value => value.AttributeId == question.AttributeId).OrderBy(value => value.Id).ToList()
                : [];
            return DriftHeldReferenceAnswer.Compute(question, held, value =>
                value.ReferenceValueId is { } referencedId && _csos.TryGetValue(referencedId, out var referenced) ? referenced.MetaverseObjectId : null);
        }).ToList();
        return Task.FromResult(answers);
    }

    /// <summary>
    /// #2817: the same answers as the SQL implementation: a held value is matched exactly by the string it keeps or by its
    /// object's External ID, byte for byte (ordinal); an imported value the same two ways; and the held values related to an
    /// unmatched imported value are those naming an object holding, under any attribute, text equal to it ignoring case
    /// (folded as <see cref="IdentifierKey"/> folds, which is what this repository's database is taken to do: see
    /// <see cref="DoesDatabaseFoldCaseLikeIdentifierKeyAsync"/>).
    /// </summary>
    public virtual Task<List<HeldReferenceValueAnswer>> GetHeldReferenceValueAnswersAsync(IReadOnlyList<HeldReferenceValueQuestion> questions)
    {
        var duplicate = questions.GroupBy(q => (q.ConnectedSystemObjectId, q.AttributeId)).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
            throw new ArgumentException(
                $"More than one held reference value question for attribute {duplicate.Key.AttributeId} of Connected System Object {duplicate.Key.ConnectedSystemObjectId}.",
                nameof(questions));

        var answers = new List<HeldReferenceValueAnswer>(questions.Count);
        foreach (var question in questions)
        {
            var answer = new HeldReferenceValueAnswer(question);
            answers.Add(answer);
            if (!_csos.TryGetValue(question.ConnectedSystemObjectId, out var cso))
                continue;

            var incoming = question.Values.ToHashSet(StringComparer.Ordinal);
            var held = cso.AttributeValues.Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == question.AttributeId).ToList();
            var heldUnmatched = held
                .Where(av => av.UnresolvedReferenceValue == null || !incoming.Contains(av.UnresolvedReferenceValue))
                .Select(av => (Value: av, ReferenceId: StoredReferenceId(av), ExternalId: HeldReferenceExternalId(av)))
                .ToList();

            foreach (var (value, referenceId, externalId) in heldUnmatched.Where(h => h.ExternalId == null || !incoming.Contains(h.ExternalId)))
            {
                answer.UnmatchedValueIds.Add(value.Id);
                if (referenceId.HasValue && externalId != null)
                    answer.ReferencedExternalIds.TryAdd(referenceId.Value, externalId);
            }

            var heldStrings = held.Select(av => av.UnresolvedReferenceValue).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var heldUnmatchedExternalIds = heldUnmatched.Select(h => h.ExternalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var value in question.Values.Where(v => !heldStrings.Contains(v) && !heldUnmatchedExternalIds.Contains(v)))
            {
                answer.UnmatchedIncomingValues.Add(value);
                var folded = IdentifierKey.For(value, caseExact: false);
                var namedObjectIds = _csos.Values
                    .Where(o => o.AttributeValues.Any(av => av.StringValue != null && IdentifierKey.For(av.StringValue, caseExact: false) == folded))
                    .Select(o => o.Id)
                    .ToHashSet();
                foreach (var related in held.Where(av => StoredReferenceId(av) is { } id && namedObjectIds.Contains(id)))
                {
                    var referenceId = StoredReferenceId(related)!.Value;
                    if (HeldReferenceExternalId(related) is { } externalId)
                        answer.ReferencedExternalIds.TryAdd(referenceId, externalId);
                    if (answer.RelatedValues.TrueForAll(r => r.Id != related.Id))
                        answer.RelatedValues.Add(new HeldReferenceValue(related.Id, related.UnresolvedReferenceValue, referenceId));
                }
            }
        }

        return Task.FromResult(answers);
    }

    /// <summary>
    /// #2836: as the SQL implementation decides it: every held value of the attribute keeps, byte for byte (ordinal), the
    /// string of a different imported value, and none of the imported values is left over. A question repeating a value
    /// is left to be asked, as it is there.
    /// </summary>
    public virtual Task<HashSet<(Guid ConnectedSystemObjectId, int AttributeId)>> GetReferenceAttributesHeldAsImportedAsync(IReadOnlyList<HeldReferenceValueQuestion> questions)
    {
        var heldAsImported = new HashSet<(Guid ConnectedSystemObjectId, int AttributeId)>();
        foreach (var question in questions.Where(q => q.Values.Count > 0 && _csos.ContainsKey(q.ConnectedSystemObjectId)
                     && q.Values.Distinct(StringComparer.Ordinal).Count() == q.Values.Count))
        {
            var remaining = question.Values.ToHashSet(StringComparer.Ordinal);
            var held = _csos[question.ConnectedSystemObjectId].AttributeValues
                .Where(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == question.AttributeId);
            if (held.All(av => av.UnresolvedReferenceValue != null && remaining.Remove(av.UnresolvedReferenceValue)) && remaining.Count == 0)
                heldAsImported.Add((question.ConnectedSystemObjectId, question.AttributeId));
        }

        return Task.FromResult(heldAsImported);
    }

    /// <summary>The object a held value was resolved to, as its foreign key would store it.</summary>
    private static Guid? StoredReferenceId(ConnectedSystemObjectAttributeValue value) =>
        value.ReferenceValueId ?? (value.ReferenceValue is { Id: var id } && id != Guid.Empty ? id : null);

    /// <summary>
    /// The External ID of the object a held value was resolved to: its Secondary External ID's text, else its External
    /// ID's, as the SQL implementation reads it.
    /// </summary>
    private string? HeldReferenceExternalId(ConnectedSystemObjectAttributeValue value)
    {
        if (StoredReferenceId(value) is not { } referenceId)
            return null;

        var referenced = _csos.TryGetValue(referenceId, out var stored) ? stored : value.ReferenceValue;
        if (referenced == null)
            return null;

        string? TextOf(int? attributeId) => attributeId == null
            ? null
            : referenced.AttributeValues.FirstOrDefault(av => (av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id) == attributeId)?.StringValue;

        return TextOf(referenced.SecondaryExternalIdAttributeId) ?? TextOf(referenced.ExternalIdAttributeId);
    }

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null)
        => GetConnectedSystemObjectsByIdsAsync(connectedSystemId, csoIds);

    /// <summary>
    /// Same answers as the SQL implementation (#2669): candidates by referenced id, and by exact string and by lowered
    /// string among unresolved rows (#2871), with the value count capped at two when asked.
    /// </summary>
    public Task<List<ProbedAttributeValues>> GetReconciliationProbeValuesAsync(IReadOnlyCollection<ReconciliationProbeQuestion> questions)
    {
        var answers = questions.Select(question =>
        {
            var rows = _csos.TryGetValue(question.ConnectedSystemObjectId, out var cso)
                ? cso.AttributeValues.Where(av => av.AttributeId == question.AttributeId).ToList()
                : [];
            var referenceIds = question.ReferenceIds.ToHashSet();
            var exactValues = question.ExactValues.ToHashSet(StringComparer.Ordinal);
            var loweredValues = question.CaseInsensitiveValues.Select(v => IdentifierKey.For(v, caseExact: false)).ToHashSet(StringComparer.Ordinal);

            var candidates = rows
                .Where(av => (av.ReferenceValueId.HasValue && referenceIds.Contains(av.ReferenceValueId.Value)) ||
                             (!av.ReferenceValueId.HasValue && av.UnresolvedReferenceValue != null && exactValues.Contains(av.UnresolvedReferenceValue)) ||
                             (!av.ReferenceValueId.HasValue && av.UnresolvedReferenceValue != null &&
                              loweredValues.Contains(IdentifierKey.For(av.UnresolvedReferenceValue, caseExact: false))))
                .Select(av => new ConnectedSystemObjectAttributeValue
                {
                    Id = av.Id, AttributeId = av.AttributeId, ReferenceValueId = av.ReferenceValueId, UnresolvedReferenceValue = av.UnresolvedReferenceValue
                })
                .ToList();

            return new ProbedAttributeValues
            {
                ConnectedSystemObjectId = question.ConnectedSystemObjectId,
                AttributeId = question.AttributeId,
                ProbedChangeIds = question.ChangeIds,
                CandidateValues = candidates,
                CappedValueCount = question.NeedsCount ? Math.Min(rows.Count, 2) : null
            };
        }).ToList();

        return Task.FromResult(answers);
    }

    public virtual Task<bool> DoesDatabaseFoldCaseLikeIdentifierKeyAsync() => Task.FromResult(true);

    public Task<Dictionary<Guid, ConnectedSystemObjectDisplaySnapshot>> GetConnectedSystemObjectDisplaySnapshotsAsync(IReadOnlyCollection<Guid> csoIds)
    {
        var result = new Dictionary<Guid, ConnectedSystemObjectDisplaySnapshot>();
        foreach (var id in csoIds.Where(_csos.ContainsKey))
        {
            var cso = _csos[id];
            FixupCsoNavigationProperties(cso);
            result[id] = new ConnectedSystemObjectDisplaySnapshot
            {
                ConnectedSystemObjectId = id,
                ExternalId = cso.ExternalIdAttributeValue?.ToStringNoName(),
                TypeName = cso.Type?.Name
            };
        }
        return Task.FromResult(result);
    }

    public Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsByAttributeValuesAsync(
        int connectedSystemId, int attributeId, IEnumerable<string> attributeValues)
    {
        // Reference values arrive as strings whatever the anchor's data type, so stored values are rendered
        // to their canonical strings for comparison, mirroring the Postgres implementation's typed matching
        // (#1285). Case-insensitive so Guid renderings match however the caller cased them, and text ignores case
        // unless the anchor is case-exact (#2051). Keyed by the value asked for, as the Postgres implementation is.
        var caseExact = IsCaseExact(attributeId);
        var comparer = IdentifierKey.Comparer(caseExact);
        var requestedByValue = attributeValues
            .Distinct(StringComparer.Ordinal)
            .GroupBy(value => value, comparer)
            .ToDictionary(group => group.Key, group => group.ToList(), comparer);
        var result = new Dictionary<string, ConnectedSystemObject>(comparer);
        foreach (var cso in GetCsosForSystem(connectedSystemId))
        {
            foreach (var av in cso.AttributeValues.Where(av => av.AttributeId == attributeId || av.Attribute?.Id == attributeId))
            {
                var renderedValue = av.StringValue
                    ?? av.GuidValue?.ToString()
                    ?? av.IntValue?.ToString()
                    ?? av.LongValue?.ToString()
                    ?? (av.DecimalValue.HasValue ? ExternalIdValue.ToCanonicalString(av.DecimalValue.Value) : null);
                if (renderedValue == null || !requestedByValue.TryGetValue(renderedValue, out var requested))
                    continue;

                foreach (var requestedValue in requested)
                    result.TryAdd(requestedValue, cso);
            }
        }
        return Task.FromResult(result);
    }

    public virtual Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(
        int connectedSystemId, IEnumerable<string> secondaryExternalIdValues)
    {
        // Mirrors the Postgres implementation: keyed by the value asked for, each object's value compared as its own
        // secondary external id attribute compares (ignoring case unless case-exact, #2051).
        var requested = secondaryExternalIdValues.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, ConnectedSystemObject>(StringComparer.Ordinal);
        foreach (var cso in GetCsosForSystem(connectedSystemId))
        {
            if (!cso.SecondaryExternalIdAttributeId.HasValue) continue;
            var secIdAv = cso.AttributeValues
                .FirstOrDefault(av => av.AttributeId == cso.SecondaryExternalIdAttributeId.Value);
            if (secIdAv?.StringValue == null) continue;

            var comparer = IdentifierKey.Comparer(IsCaseExact(secIdAv.AttributeId));
            foreach (var value in requested.Where(value => comparer.Equals(value, secIdAv.StringValue)))
                result.TryAdd(value, cso);
        }
        return Task.FromResult(result);
    }

    public async Task<Dictionary<string, Guid>> GetConnectedSystemObjectIdsByAttributeValuesAsync(
        int connectedSystemId, int attributeId, IEnumerable<string> attributeValues)
    {
        // The same objects the whole-object lookup finds, as ids, keyed alike.
        var objects = await GetConnectedSystemObjectsByAttributeValuesAsync(connectedSystemId, attributeId, attributeValues);
        return objects.ToDictionary(pair => pair.Key, pair => pair.Value.Id, objects.Comparer);
    }

    public async Task<Dictionary<string, Guid>> GetConnectedSystemObjectIdsBySecondaryExternalIdAnyTypeValuesAsync(
        int connectedSystemId, IEnumerable<string> secondaryExternalIdValues)
    {
        var objects = await GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(connectedSystemId, secondaryExternalIdValues);
        return objects.ToDictionary(pair => pair.Key, pair => pair.Value.Id, objects.Comparer);
    }

    public Task<List<OutstandingReferenceValue>> GetOutstandingReferenceValuesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var values = connectedSystemObjectIds
            .Distinct()
            .Select(id => _csos.TryGetValue(id, out var cso) ? cso : null)
            .OfType<ConnectedSystemObject>()
            .SelectMany(cso => cso.AttributeValues
                .Where(av => av.UnresolvedReferenceValue != null && !av.ReferenceValueId.HasValue)
                .Select(av => new OutstandingReferenceValue(av.Id, cso.Id, cso.TypeId,
                    av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id ?? 0, av.UnresolvedReferenceValue!)))
            .ToList();
        return Task.FromResult(values);
    }

    public Task<int> ApplyOutstandingReferenceResolutionsAsync(IReadOnlyList<OutstandingReferenceResolution> resolutions)
    {
        // Mirrors the Postgres writer: a value given its object's id only where it still has none, and the change record
        // value the run wrote for it, under the item's change, the same attribute and identifier, and still marked.
        var resolutionsByValueId = resolutions.GroupBy(r => r.AttributeValueId).ToDictionary(g => g.Key, g => g.First());
        var resolved = 0;
        foreach (var av in _csos.Values.SelectMany(cso => cso.AttributeValues)
                     .Where(av => !av.ReferenceValueId.HasValue && resolutionsByValueId.ContainsKey(av.Id)))
        {
            var target = resolutionsByValueId[av.Id].ReferencedConnectedSystemObjectId;
            av.ReferenceValueId = target;
            av.ReferenceValue = _csos.GetValueOrDefault(target);
            resolved++;
        }

        var byItem = resolutions.Where(r => r.ExecutionItemId.HasValue).ToLookup(r => r.ExecutionItemId!.Value);
        foreach (var change in GetStoredCsoChanges().Where(change => change.ActivityRunProfileExecutionItemId.HasValue &&
                                                                     byItem.Contains(change.ActivityRunProfileExecutionItemId.Value)))
        {
            foreach (var resolution in byItem[change.ActivityRunProfileExecutionItemId!.Value])
            {
                var values = change.AttributeChanges
                    .Where(attributeChange => attributeChange.AttributeIdForWrite() == resolution.AttributeId)
                    .SelectMany(attributeChange => attributeChange.ValueChanges)
                    .Where(value => value.IsUnresolvedReference && value.StringValue == resolution.UnresolvedReferenceValue);
                foreach (var value in values)
                {
                    value.ReferenceValueId = resolution.ReferencedConnectedSystemObjectId;
                    value.IsUnresolvedReference = false;
                }
            }
        }

        return Task.FromResult(resolved);
    }

    public Task<int> ReopenReferencesToRetiredObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<Guid> retiredConnectedSystemObjectIds,
        IReadOnlyCollection<Guid> executionItemIds)
    {
        // Mirrors the Postgres writer: the objects' values naming a retired object by an identifier they still hold lose the
        // id, and so do the values the items' change records added for them, which are marked as references still to resolve.
        var retired = retiredConnectedSystemObjectIds.ToHashSet();
        var reopened = 0;
        foreach (var av in connectedSystemObjectIds.Distinct()
                     .Select(id => _csos.TryGetValue(id, out var cso) ? cso : null)
                     .OfType<ConnectedSystemObject>()
                     .SelectMany(cso => cso.AttributeValues)
                     .Where(av => av.UnresolvedReferenceValue != null && (av.ReferenceValueId ?? av.ReferenceValue?.Id) is { } target && retired.Contains(target)))
        {
            av.ReferenceValueId = null;
            av.ReferenceValue = null;
            reopened++;
        }

        var items = executionItemIds.ToHashSet();
        foreach (var value in GetStoredCsoChanges()
                     .Where(change => change.ActivityRunProfileExecutionItemId is { } itemId && items.Contains(itemId))
                     .SelectMany(change => change.AttributeChanges)
                     .SelectMany(attributeChange => attributeChange.ValueChanges)
                     .Where(value => value.ValueChangeType == ValueChangeType.Add && value.StringValue != null &&
                                     value.ReferenceValueId is { } target && retired.Contains(target)))
        {
            value.ReferenceValueId = null;
            value.IsUnresolvedReference = true;
        }

        return Task.FromResult(reopened);
    }

    public Task<List<int>> GetAllExternalIdAttributeValuesOfTypeIntAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
    {
        // Excludes PendingProvisioning CSOs, mirroring ConnectedSystemRepository.BuildDeletionDetectionQuery
        // (Postgres): they have no External Id yet to compare and must never surface as a deletion candidate.
        var csos = GetCsosForSystem(connectedSystemId).Where(c => c.TypeId == objectTypeId && c.Status != ConnectedSystemObjectStatus.PendingProvisioning);
        if (partitionId != null)
            csos = csos.Where(c => c.PartitionId == partitionId);
        var values = csos
            .Select(c => c.AttributeValues.FirstOrDefault(av => av.AttributeId == c.ExternalIdAttributeId))
            .Where(av => av?.IntValue != null)
            .Select(av => av!.IntValue!.Value)
            .ToList();
        return Task.FromResult(values);
    }

    public Task<List<string>> GetAllExternalIdAttributeValuesOfTypeStringAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
    {
        // Excludes PendingProvisioning CSOs, mirroring ConnectedSystemRepository.BuildDeletionDetectionQuery
        // (Postgres): they have no External Id yet to compare and must never surface as a deletion candidate.
        var csos = GetCsosForSystem(connectedSystemId).Where(c => c.TypeId == objectTypeId && c.Status != ConnectedSystemObjectStatus.PendingProvisioning);
        if (partitionId != null)
            csos = csos.Where(c => c.PartitionId == partitionId);
        var values = csos
            .Select(c => c.AttributeValues.FirstOrDefault(av => av.AttributeId == c.ExternalIdAttributeId))
            .Where(av => av?.StringValue != null)
            .Select(av => av!.StringValue!)
            .ToList();
        return Task.FromResult(values);
    }

    public Task<List<Guid>> GetAllExternalIdAttributeValuesOfTypeGuidAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
    {
        // Excludes PendingProvisioning CSOs, mirroring ConnectedSystemRepository.BuildDeletionDetectionQuery
        // (Postgres): they have no External Id yet to compare and must never surface as a deletion candidate.
        var csos = GetCsosForSystem(connectedSystemId).Where(c => c.TypeId == objectTypeId && c.Status != ConnectedSystemObjectStatus.PendingProvisioning);
        if (partitionId != null)
            csos = csos.Where(c => c.PartitionId == partitionId);
        var values = csos
            .Select(c => c.AttributeValues.FirstOrDefault(av => av.AttributeId == c.ExternalIdAttributeId))
            .Where(av => av?.GuidValue != null)
            .Select(av => av!.GuidValue!.Value)
            .ToList();
        return Task.FromResult(values);
    }

    public Task<List<long>> GetAllExternalIdAttributeValuesOfTypeLongAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
    {
        // Excludes PendingProvisioning CSOs, mirroring ConnectedSystemRepository.BuildDeletionDetectionQuery
        // (Postgres): they have no External Id yet to compare and must never surface as a deletion candidate.
        var csos = GetCsosForSystem(connectedSystemId).Where(c => c.TypeId == objectTypeId && c.Status != ConnectedSystemObjectStatus.PendingProvisioning);
        if (partitionId != null)
            csos = csos.Where(c => c.PartitionId == partitionId);
        var values = csos
            .Select(c => c.AttributeValues.FirstOrDefault(av => av.AttributeId == c.ExternalIdAttributeId))
            .Where(av => av?.LongValue != null)
            .Select(av => av!.LongValue!.Value)
            .ToList();
        return Task.FromResult(values);
    }

    public Task<List<decimal>> GetAllExternalIdAttributeValuesOfTypeDecimalAsync(int connectedSystemId, int objectTypeId, int? partitionId = null)
    {
        // Excludes PendingProvisioning CSOs, mirroring ConnectedSystemRepository.BuildDeletionDetectionQuery
        // (Postgres): they have no External Id yet to compare and must never surface as a deletion candidate.
        var csos = GetCsosForSystem(connectedSystemId).Where(c => c.TypeId == objectTypeId && c.Status != ConnectedSystemObjectStatus.PendingProvisioning);
        if (partitionId != null)
            csos = csos.Where(c => c.PartitionId == partitionId);
        var values = csos
            .Select(c => c.AttributeValues.FirstOrDefault(av => av.AttributeId == c.ExternalIdAttributeId))
            .Where(av => av?.DecimalValue != null)
            .Select(av => av!.DecimalValue!.Value)
            .ToList();
        return Task.FromResult(values);
    }

    /// <summary>
    /// Number of times <see cref="GetExportedCreatePendingExportsForPendingProvisioningCsosAsync"/> has
    /// been called. Lets tests prove the two-phase unseen exported-Create retry step
    /// (<c>SyncImportTaskProcessor.RetryUnconfirmedExportedCreatesAsync</c>) only promotes candidates to
    /// this full graph load when the lean Summary-tier projection decided at least one is genuinely
    /// unseen, and never for a run type or empty run the early guard already excludes.
    /// </summary>
    public int GetExportedCreatePendingExportsForPendingProvisioningCsosCallCount { get; private set; }

    public Task<List<PendingExport>> GetExportedCreatePendingExportsForPendingProvisioningCsosAsync(
        int connectedSystemId, int objectTypeId, int? partitionId = null, IReadOnlyCollection<Guid>? pendingExportIds = null)
    {
        GetExportedCreatePendingExportsForPendingProvisioningCsosCallCount++;

        var result = _pendingExports.Values
            .Where(pe => pe.ConnectedSystemId == connectedSystemId
                      && pe.ChangeType == PendingExportChangeType.Create
                      && pe.Status is PendingExportStatus.Exported or PendingExportStatus.ExportNotConfirmed
                      && pe.ConnectedSystemObject != null
                      && pe.ConnectedSystemObject.Status == ConnectedSystemObjectStatus.PendingProvisioning
                      && pe.ConnectedSystemObject.TypeId == objectTypeId
                      && (partitionId == null || pe.ConnectedSystemObject.PartitionId == partitionId)
                      && (pendingExportIds == null || pendingExportIds.Contains(pe.Id)))
            .ToList();
        return Task.FromResult(result);
    }

    /// <summary>
    /// Number of times <see cref="GetExportedCreatePendingExportRetryCandidateSummariesAsync"/> has been
    /// called. Lets tests prove the retry step's early exit (the run did not read every object, or read nothing) skips
    /// every repository query for this Connected System, including the lean projection.
    /// </summary>
    public int GetExportedCreatePendingExportRetryCandidateSummariesCallCount { get; private set; }

    /// <summary>
    /// In-memory equivalent of the PostgreSQL raw-SQL projection: same eligibility as
    /// <see cref="GetExportedCreatePendingExportsForPendingProvisioningCsosAsync"/>, projected down to the
    /// typed External Id columns. Mirrors <see cref="ConnectedSystemObject.ExternalIdAttributeValue"/>'s
    /// own value selection (the attribute value whose AttributeId matches the CSO's ExternalIdAttributeId).
    /// </summary>
    public Task<List<PendingExportRetryCandidateSummary>> GetExportedCreatePendingExportRetryCandidateSummariesAsync(
        int connectedSystemId, int objectTypeId, int? partitionId = null)
    {
        GetExportedCreatePendingExportRetryCandidateSummariesCallCount++;

        var result = _pendingExports.Values
            .Where(pe => pe.ConnectedSystemId == connectedSystemId
                      && pe.ChangeType == PendingExportChangeType.Create
                      && pe.Status is PendingExportStatus.Exported or PendingExportStatus.ExportNotConfirmed
                      && pe.ConnectedSystemObject != null
                      && pe.ConnectedSystemObject.Status == ConnectedSystemObjectStatus.PendingProvisioning
                      && pe.ConnectedSystemObject.TypeId == objectTypeId
                      && (partitionId == null || pe.ConnectedSystemObject.PartitionId == partitionId))
            .Select(pe =>
            {
                var cso = pe.ConnectedSystemObject!;
                var externalIdValue = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == cso.ExternalIdAttributeId);
                return new PendingExportRetryCandidateSummary
                {
                    PendingExportId = pe.Id,
                    ConnectedSystemObjectId = cso.Id,
                    ExternalIdStringValue = externalIdValue?.StringValue,
                    ExternalIdIntValue = externalIdValue?.IntValue,
                    ExternalIdLongValue = externalIdValue?.LongValue,
                    ExternalIdDecimalValue = externalIdValue?.DecimalValue,
                    ExternalIdGuidValue = externalIdValue?.GuidValue
                };
            })
            .ToList();
        return Task.FromResult(result);
    }

    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForReferenceResolutionAsync(IList<Guid> csoIds)
    {
        var result = csoIds
            .Where(id => _csos.ContainsKey(id))
            .Select(id => _csos[id])
            .ToList();
        ResolveReferences(result);
        return Task.FromResult(result);
    }

    public Task<Dictionary<Guid, string>> GetReferenceExternalIdsAsync(Guid csoId)
    {
        var result = new Dictionary<Guid, string>();
        if (_csos.TryGetValue(csoId, out var cso))
        {
            foreach (var av in cso.AttributeValues)
            {
                if (av.UnresolvedReferenceValue != null)
                    result[av.Id] = av.UnresolvedReferenceValue;
            }
        }
        return Task.FromResult(result);
    }

    public virtual async Task<Dictionary<Guid, Dictionary<Guid, string>>> GetReferenceExternalIdsForCsosAsync(IReadOnlyCollection<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null)
    {
        // Mirrors the production contract: every requested ID gets an entry, empty when the
        // CSO has no reference lookups.
        var result = new Dictionary<Guid, Dictionary<Guid, string>>();
        foreach (var csoId in csoIds)
            result[csoId] = await GetReferenceExternalIdsAsync(csoId);
        return result;
    }

    public virtual Task<List<int>> GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(Guid metaverseObjectId)
    {
        if (!_csosByMvo.TryGetValue(metaverseObjectId, out var csoIds))
            return Task.FromResult(new List<int>());

        // One entry per joined CSO, duplicates preserved: mirrors the production row-per-CSO SELECT.
        var systemIds = csoIds
            .Select(csoId => _csos.TryGetValue(csoId, out var cso) ? cso : null)
            .Where(cso => cso != null)
            .Select(cso => cso!.ConnectedSystemId)
            .ToList();
        return Task.FromResult(systemIds);
    }

    public virtual Task<int> GetConnectedSystemObjectCountByMvoAsync(int connectedSystemId, Guid metaverseObjectId)
        => Task.FromResult(CountConnectedSystemObjectsJoinedTo(connectedSystemId, metaverseObjectId));

    /// <inheritdoc />
    public virtual Task<IReadOnlyDictionary<Guid, int>> GetConnectedSystemObjectCountsByMvoAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        // Absent when none, as the production GROUP BY leaves it.
        IReadOnlyDictionary<Guid, int> counts = metaverseObjectIds
            .Distinct()
            .Select(id => (Id: id, Count: CountConnectedSystemObjectsJoinedTo(connectedSystemId, id)))
            .Where(entry => entry.Count > 0)
            .ToDictionary(entry => entry.Id, entry => entry.Count);
        return Task.FromResult(counts);
    }

    private int CountConnectedSystemObjectsJoinedTo(int connectedSystemId, Guid metaverseObjectId) =>
        // Scan _csos directly rather than using the _csosByMvo index so that within-page joins
        // (where MetaverseObjectId has been set in-memory but the index hasn't been flushed yet)
        // are counted correctly. This matches the behaviour of the production EF Core query.
        _csos.Values.Count(c =>
            c.ConnectedSystemId == connectedSystemId &&
            c.MetaverseObjectId == metaverseObjectId);

    #endregion

    #region Connected System Object — Writes

    public Task CreateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, HashSet<Guid>? previouslyCommittedCsoIds = null)
    {
        // InMemory implementation does not need previouslyCommittedCsoIds — there are no FK
        // constraints or batch isolation. The parameter is accepted for interface compatibility.
        ConnectedSystemObject.EnsureWhollyLoaded(connectedSystemObjects, nameof(CreateConnectedSystemObjectsAsync));
        foreach (var cso in connectedSystemObjects)
        {
            // Ids for the object and its values where they have none, as the PostgreSQL writer gives them (#2929).
            TimeOrderedIds.AssignMissing(cso);

            FixupCsoNavigationProperties(cso);
            FixupReferenceNavigations(cso.AttributeValues);
            // A created object is pending synchronisation (#2092), as every production create writer records it.
            cso.SynchronisationPending = true;
            BumpRowVersion(cso);
            _csos[cso.Id] = cso;
            AddToCsIndex(cso);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Gives each object and each of its values an id where it has none. The PostgreSQL writer also settles reference
    /// value ids against the batch; this store holds no foreign keys, so its create leaves them as they are, and so does
    /// this.
    /// </summary>
    public void PrepareConnectedSystemObjectsForCreate(List<ConnectedSystemObject> connectedSystemObjects, HashSet<Guid>? previouslyCommittedCsoIds = null)
    {
        foreach (var cso in connectedSystemObjects)
            TimeOrderedIds.AssignMissing(cso);
    }

    /// <summary>
    /// The objects, then the items, then the items' change records, through the same members the PostgreSQL writer's
    /// single write stands in for, so a test overriding any of them sees what it always saw.
    /// </summary>
    public async Task<bool> CreateConnectedSystemObjectsWithHistoryAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis,
        HashSet<Guid>? previouslyCommittedCsoIds = null)
    {
        await CreateConnectedSystemObjectsAsync(connectedSystemObjects, previouslyCommittedCsoIds);
        var usedRawSql = await BulkInsertRpeisAsync(rpeis);
        foreach (var rpei in rpeis.Where(r => r.ConnectedSystemObjectChange != null))
            rpei.ConnectedSystemObjectChange!.ActivityRunProfileExecutionItemId = rpei.Id;
        await PersistRpeiCsoChangesAsync(rpeis);
        return usedRawSql;
    }

    public async Task CreateConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis,
        Func<int, Task>? onBatchPersisted = null)
    {
        await CreateConnectedSystemObjectsAsync(connectedSystemObjects);
        if (onBatchPersisted != null)
            await onBatchPersisted(connectedSystemObjects.Count);
    }

    /// <summary>
    /// #2817: the values an update leaves the stored object holding. An instance loaded whole holds them all already. One a
    /// Delta Import loaded without most of a group's members holds only those it loaded, as changed, so the members it never
    /// loaded (and so neither changed nor removed) are kept from the stored object: the PostgreSQL writer applies only the
    /// additions and removals, and never touches a value it was not told to.
    /// </summary>
    private static ReferenceIndexedList<ConnectedSystemObjectAttributeValue> WithValuesNotLoaded(ConnectedSystemObject stored,
        ConnectedSystemObject updated, List<Guid>? pendingRemovalIds)
    {
        if (updated.PartiallyLoadedAttributes is not { Count: > 0 } partiallyLoaded)
            return updated.AttributeValues;

        var updatedIds = updated.AttributeValues.Select(av => av.Id).ToHashSet();
        var removedIds = (pendingRemovalIds ?? []).ToHashSet();
        var merged = new ReferenceIndexedList<ConnectedSystemObjectAttributeValue>(updated.AttributeValues);
        merged.AddRange(stored.AttributeValues.Where(av =>
            partiallyLoaded.ContainsKey(av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id ?? 0)
            && !updatedIds.Contains(av.Id)
            && !removedIds.Contains(av.Id)));
        return merged;
    }

    public virtual Task UpdateConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<(Guid CsoId, ConnectedSystemObjectAttributeValue Value)>? pendingAdditions = null,
        List<Guid>? pendingRemovalIds = null)
    {
        // In the InMemory provider, import processing already modified cso.AttributeValues
        // in-memory (adds/removes, via ProcessConnectedSystemObjectAttributeValueChanges). The
        // pendingAdditions/RemovalIds snapshot is for the relational path where AsNoTracking
        // prevents EF from detecting these changes.
        //
        // When the incoming CSO is a DIFFERENT instance to the store's own (e.g. a hydrated clone
        // from GetConnectedSystemObjectsByIdsAsync, per #1079 Regression B), apply its mutable
        // fields onto the store's canonical instance by Id rather than replacing the dictionary
        // slot with the caller's instance. Aliasing the slot to the caller's object would let a
        // later release of the caller's own AttributeValues (a memory-bounding step some callers
        // take after this call returns) silently empty the store's copy too, since they'd be the
        // same object. Only genuinely new IDs adopt the incoming instance directly.
        // No EnsureWhollyLoaded (#2816, #2817): as in PostgreSQL, an object loaded in part is saved here, and WithValuesNotLoaded
        // keeps every value of an attribute it did not load.
        if (pendingAdditions != null)
            FixupReferenceNavigations(pendingAdditions.Select(addition => addition.Value));
        foreach (var cso in connectedSystemObjects)
        {
            if (_csos.TryGetValue(cso.Id, out var stored) && !ReferenceEquals(stored, cso))
            {
                stored.LastUpdated = cso.LastUpdated;
                stored.PartitionId = cso.PartitionId;
                stored.Status = cso.Status;
                stored.MetaverseObjectId = cso.MetaverseObjectId;
                stored.MetaverseObject = cso.MetaverseObject;
                stored.JoinType = cso.JoinType;
                stored.DateJoined = cso.DateJoined;
                stored.JoinMethod = cso.JoinMethod;
                stored.JoinSyncRuleId = cso.JoinSyncRuleId;
                stored.JoinSyncRuleName = cso.JoinSyncRuleName;
                stored.JoinObjectMatchingRuleId = cso.JoinObjectMatchingRuleId;
                stored.JoinMatchValue = cso.JoinMatchValue;
                stored.ScopeReviewPending = cso.ScopeReviewPending;
                stored.LastScopeEvaluatedAt = cso.LastScopeEvaluatedAt;
                stored.AttributeValues = WithValuesNotLoaded(stored, cso, pendingRemovalIds);
                // An update is pending synchronisation (#2092): a constant, never the caller's value, as in production.
                stored.SynchronisationPending = true;
                cso.SynchronisationPending = true;
                FixupCsoNavigationProperties(stored);
                BumpRowVersion(stored);
                UpdateMvoIndex(stored);
            }
            else
            {
                // Adopting an instance loaded in part would leave the store holding only what it loaded. One is only ever
                // loaded from an object the store holds, as a separate instance, which the branch above merges.
                if (cso.IsPartiallyLoaded)
                    throw new PartiallyLoadedObjectException(
                        $"{nameof(UpdateConnectedSystemObjectsAsync)} was handed Connected System Object {cso.Id}, loaded in part, as the store's own instance.");

                cso.SynchronisationPending = true;
                FixupCsoNavigationProperties(cso);
                BumpRowVersion(cso);
                _csos[cso.Id] = cso;
                UpdateMvoIndex(cso);
            }

            ClearCoverageIfUnjoined(cso.Id);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// A coverage row never outlives the join it was recorded under (#3170): once the stored object has no Metaverse Object
    /// its coverage rows go, as the PostgreSQL repository deletes them in the same write that breaks the join.
    /// </summary>
    private void ClearCoverageIfUnjoined(Guid connectedSystemObjectId)
    {
        if (_exportRuleCoverages.Count == 0 || !_csos.TryGetValue(connectedSystemObjectId, out var stored) || stored.MetaverseObjectId.HasValue)
            return;

        foreach (var key in _exportRuleCoverages.Keys.Where(key => key.ConnectedSystemObjectId == connectedSystemObjectId).ToList())
            _exportRuleCoverages.Remove(key);
    }

    public Task UpdateConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis)
    {
        // Apply PendingAttributeValueAdditions/Removals — in production this is done by
        // ConnectedSystemServer.ProcessConnectedSystemObjectAttributeValueChanges before
        // delegating to the repository. InMemoryData must do it here.
        // No EnsureWhollyLoaded: the pending values are applied to the instance, and the overload below keeps what it did not load.
        foreach (var cso in connectedSystemObjects)
        {
            FixupReferenceNavigations(cso.PendingAttributeValueAdditions);
            foreach (var addition in cso.PendingAttributeValueAdditions)
            {
                if (addition.Id == Guid.Empty)
                    addition.Id = TimeOrderedIds.New();
                if (addition.AttributeId == 0 && addition.Attribute != null)
                    addition.AttributeId = addition.Attribute.Id;
                cso.AttributeValues.Add(addition);
            }

            // Single pass over cso.AttributeValues (#988) instead of one RemoveAll/Remove scan per
            // pending removal - the latter is O(removals x AttributeValues), quadratic for a large
            // multi-valued attribute (e.g. a big group's next Full Import replacing membership).
            if (cso.PendingAttributeValueRemovals.Count > 0)
            {
                // Use reference equality when Id is Guid.Empty (newly created, not yet persisted).
                // With EF Core, these objects have DB-generated IDs. In-memory, they remain empty.
                var removalIds = new HashSet<Guid>(cso.PendingAttributeValueRemovals.Where(r => r.Id != Guid.Empty).Select(r => r.Id));
                var removalRefs = new HashSet<ConnectedSystemObjectAttributeValue>(cso.PendingAttributeValueRemovals.Where(r => r.Id == Guid.Empty));
                cso.AttributeValues.RemoveAll(av => (av.Id != Guid.Empty && removalIds.Contains(av.Id)) || removalRefs.Contains(av));
            }

            cso.PendingAttributeValueAdditions = new List<ConnectedSystemObjectAttributeValue>();
            cso.PendingAttributeValueRemovals = new List<ConnectedSystemObjectAttributeValue>();

            // Also fixup the joined MVO's attribute values — ApplyPendingMetaverseObjectAttributeChanges
            // adds values with Attribute nav prop set but AttributeId == 0
            if (cso.MetaverseObject != null)
                FixupMvoAttributeValues(cso.MetaverseObject);
        }

        return UpdateConnectedSystemObjectsAsync(connectedSystemObjects);
    }

    public Task<int> UpdateConnectedSystemObjectJoinStatesAsync(List<ConnectedSystemObject> connectedSystemObjects,
        IReadOnlyDictionary<Guid, uint>? synchronisationPendingSeenRowVersions = null)
    {
        var cleared = 0;
        foreach (var cso in connectedSystemObjects)
        {
            if (_csos.TryGetValue(cso.Id, out var stored))
            {
                // The join state as PostgreSQL's join-state flush writes it (CsoBulkColumns.ConnectedSystemObjectsJoinStateUpdate).
                stored.MetaverseObjectId = cso.MetaverseObjectId;
                stored.MetaverseObject = cso.MetaverseObject;
                stored.JoinType = cso.JoinType;
                stored.DateJoined = cso.DateJoined;
                stored.JoinMethod = cso.JoinMethod;
                stored.JoinSyncRuleId = cso.JoinSyncRuleId;
                stored.JoinSyncRuleName = cso.JoinSyncRuleName;
                stored.JoinObjectMatchingRuleId = cso.JoinObjectMatchingRuleId;
                stored.JoinMatchValue = cso.JoinMatchValue;
                stored.Status = cso.Status;
                // The synchronisation-pending mark (#2092) is cleared in the same write, guarded by the row version the
                // page load read, as the production statement does.
                if (synchronisationPendingSeenRowVersions != null &&
                    synchronisationPendingSeenRowVersions.TryGetValue(stored.Id, out var seen) &&
                    stored.xmin == seen && stored.SynchronisationPending)
                {
                    stored.SynchronisationPending = false;
                    cleared++;
                }
                BumpRowVersion(stored);
                UpdateMvoIndex(stored);
                ClearCoverageIfUnjoined(stored.Id);
            }
        }
        return Task.FromResult(cleared);
    }

    public Task ClearConnectedSystemObjectScopeReviewPendingAsync(IReadOnlyCollection<Guid> ids)
    {
        foreach (var stored in ids.Select(id => _csos.TryGetValue(id, out var cso) ? cso : null).Where(cso => cso != null))
        {
            stored!.ScopeReviewPending = false;
            BumpRowVersion(stored);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Number of times <see cref="MarkConnectedSystemObjectsDerivedInputChangePendingAsync"/> has been called, and the
    /// marks each call carried. Lets tests prove marking is one bulk call per page flush and never one per object.
    /// </summary>
    public List<IReadOnlyCollection<DerivedInputChangeMark>> DerivedInputMarkCalls { get; } = [];

    public Task<int> MarkConnectedSystemObjectsDerivedInputChangePendingAsync(IReadOnlyCollection<DerivedInputChangeMark> marks)
    {
        if (marks.Count == 0)
            return Task.FromResult(0);

        DerivedInputMarkCalls.Add(marks.ToList());
        // Scans _csos rather than the _csosByMvo index, for the reason GetConnectedSystemObjectCountByMvoAsync gives:
        // the index can lag a join made earlier in the same page.
        var markSet = marks.ToHashSet();
        // Every matched row is written, already-marked ones included, so its row version moves, as the production
        // statement's does: that is what stops a run that loaded the object earlier from clearing this mark.
        var toMark = _csos.Values
            .Where(cso => (cso.MetaverseObjectId ?? cso.MetaverseObject?.Id) is { } mvoId &&
                          markSet.Contains(new DerivedInputChangeMark(mvoId, cso.ConnectedSystemId)))
            .ToList();
        var newlyMarked = toMark.Count(cso => !cso.DerivedInputChangePending);
        foreach (var cso in toMark)
        {
            cso.DerivedInputChangePending = true;
            BumpRowVersion(cso);
        }

        return Task.FromResult(newlyMarked);
    }

    public Task<int> MarkConnectedSystemObjectsSynchronisationPendingAsync(IReadOnlyCollection<SynchronisationPendingMark> marks)
    {
        if (marks.Count == 0)
            return Task.FromResult(0);

        // As MarkConnectedSystemObjectsDerivedInputChangePendingAsync: a scan rather than the lagging _csosByMvo index,
        // and every matched row's version moved, already-marked ones included.
        var markSet = marks.ToHashSet();
        var toMark = _csos.Values
            .Where(cso => (cso.MetaverseObjectId ?? cso.MetaverseObject?.Id) is { } mvoId &&
                          markSet.Contains(new SynchronisationPendingMark(mvoId, cso.ConnectedSystemId)))
            .ToList();
        var newlyMarked = toMark.Count(cso => !cso.SynchronisationPending);
        foreach (var cso in toMark)
        {
            cso.SynchronisationPending = true;
            BumpRowVersion(cso);
        }

        return Task.FromResult(newlyMarked);
    }

    public Task<int> MarkSharedMatchPartnersSynchronisationPendingAsync(int connectedSystemId, DateTime modifiedSince)
    {
        // The production statement's selection: an object sharing a record with another the run selects, compared on
        // the state before this write, so marking one partner cannot draw in a partner of its own.
        var inSystem = _csos.Values.Where(cso => cso.ConnectedSystemId == connectedSystemId && cso.SharedMatchMetaverseObjectId.HasValue).ToList();
        var selected = inSystem.Where(cso => IsModifiedSince(cso, modifiedSince)).ToList();
        var toMark = inSystem
            .Where(cso => !IsModifiedSince(cso, modifiedSince) &&
                          selected.Any(trigger => trigger.Id != cso.Id && trigger.SharedMatchMetaverseObjectId == cso.SharedMatchMetaverseObjectId))
            .ToList();
        foreach (var cso in toMark)
        {
            cso.SynchronisationPending = true;
            BumpRowVersion(cso);
        }

        return Task.FromResult(toMark.Count);
    }

    public Task UpdateConnectedSystemObjectDisabledByJimAsync(IReadOnlyDictionary<Guid, DateTime?> records)
    {
        foreach (var (id, disabledAt) in records)
        {
            if (!_csos.TryGetValue(id, out var stored))
                continue;
            stored.DisabledByJimAt = disabledAt;
            BumpRowVersion(stored);
        }

        return Task.CompletedTask;
    }

    public Task UpdateConnectedSystemObjectSharedMatchesAsync(IReadOnlyDictionary<Guid, Guid?> records)
    {
        foreach (var (id, metaverseObjectId) in records)
        {
            if (!_csos.TryGetValue(id, out var stored))
                continue;
            stored.SharedMatchMetaverseObjectId = metaverseObjectId;
            BumpRowVersion(stored);
        }

        return Task.CompletedTask;
    }

    public Task<ConnectedSystemObjectMarkClearResult> ClearConnectedSystemObjectMarksAsync(IReadOnlyCollection<ConnectedSystemObjectMarkClear> clears)
    {
        // Mirrors the production xmin guard: a row whose version moved since the run loaded it keeps its marks.
        var synchronisationPendingCleared = 0;
        var derivedInputCleared = 0;
        foreach (var (stored, clear) in clears
                     .Select(clear => (Cso: _csos.TryGetValue(clear.ConnectedSystemObjectId, out var cso) ? cso : null, Clear: clear))
                     .Where(x => x.Cso != null && x.Cso.xmin == x.Clear.SeenRowVersion &&
                                 ((x.Clear.SynchronisationPending && x.Cso.SynchronisationPending) ||
                                  (x.Clear.DerivedInputChangePending && x.Cso.DerivedInputChangePending))))
        {
            if (clear.SynchronisationPending)
            {
                stored!.SynchronisationPending = false;
                synchronisationPendingCleared++;
            }

            if (clear.DerivedInputChangePending)
            {
                stored!.DerivedInputChangePending = false;
                derivedInputCleared++;
            }

            BumpRowVersion(stored!);
        }

        return Task.FromResult(new ConnectedSystemObjectMarkClearResult(synchronisationPendingCleared, derivedInputCleared));
    }

    private uint _lastRowVersion;

    /// <summary>
    /// Models PostgreSQL's <c>xmin</c> on the stored Connected System Object: every write through this repository
    /// gives the row a new version, so the derived-input mark's version-guarded clear (#1750) behaves as it does
    /// against the database.
    /// </summary>
    private void BumpRowVersion(ConnectedSystemObject cso) => cso.xmin = ++_lastRowVersion;

    public Task UpdateConnectedSystemObjectsWithNewAttributeValuesAsync(
        List<(ConnectedSystemObject cso, List<ConnectedSystemObjectAttributeValue> newAttributeValues)> updates,
        IReadOnlyCollection<Guid>? supersededValueIds = null)
    {
        if (FailConnectedSystemObjectUpdateWith != null)
            throw FailConnectedSystemObjectUpdateWith;

        var supersededIds = supersededValueIds?.Where(id => id != Guid.Empty).ToHashSet() ?? [];
        foreach (var (cso, newAvs) in updates)
        {
            if (_csos.TryGetValue(cso.Id, out var stored) || TryGetLeanOriginal(cso, out stored))
            {
                // The rows the new values replace are deleted, as the PostgreSQL writer deletes them.
                if (supersededIds.Count > 0)
                    stored.AttributeValues.RemoveAll(av => supersededIds.Contains(av.Id));

                var storedType = stored.Type ?? (_objectTypes.TryGetValue(stored.TypeId, out var knownType) ? knownType : null);

                // Since InMemoryData stores references (not copies), stored and cso may be the same object.
                // Only add values that aren't already in the collection to avoid duplicates.
                foreach (var av in newAvs)
                {
                    // An id where it has none, as the PostgreSQL writer gives it (#2929), so a later replacement can
                    // name the value it supersedes (#2930).
                    if (av.Id == Guid.Empty)
                        av.Id = TimeOrderedIds.New();

                    // Fixup FK from nav prop (EF Core does this automatically on SaveChanges)
                    if (av.AttributeId == 0 && av.Attribute != null)
                        av.AttributeId = av.Attribute.Id;

                    // And the attribute from the FK, as a database read of the value joins it. What a reference to the
                    // object is written as (its anchor) is read through the attribute, so the id a target system
                    // generated for a new object, recorded by its attribute id alone, would otherwise never serve a
                    // reference resolved later in the same run, as it does against the database (#3221).
                    if (av.Attribute == null && av.AttributeId > 0 && storedType?.Attributes.FirstOrDefault(a => a.Id == av.AttributeId) is { } attribute)
                        av.Attribute = attribute;

                    if (!stored.AttributeValues.Contains(av))
                        stored.AttributeValues.Add(av);
                }

                // SPEC-1082 D9: null the stored hash/fingerprint for any CSO that actually received
                // new attribute values, mirroring the Postgres raw-SQL writer's null-on-mutate behaviour.
                if (newAvs.Count > 0)
                {
                    stored.ImportStateHash = null;
                    stored.ImportStateFingerprint = null;
                    BumpRowVersion(stored);
                }
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// #2723: records each object's Partition, as the PostgreSQL statement does: the Partition alone, only where it
    /// differs, with nothing else marked. Virtual so a test can see the write was made, which it cannot otherwise tell
    /// here: this store holds the instances its callers hold, so a caller that set the Partition on its own copy and
    /// never persisted it would look the same.
    /// </summary>
    public virtual Task<int> UpdateConnectedSystemObjectPartitionsAsync(IReadOnlyCollection<(Guid ConnectedSystemObjectId, int PartitionId)> placements)
    {
        var changed = 0;
        foreach (var (stored, partitionId) in placements
                     .Select(placement => (Stored: _csos.GetValueOrDefault(placement.ConnectedSystemObjectId), placement.PartitionId))
                     .Where(placement => placement.Stored != null && placement.Stored.PartitionId != placement.PartitionId))
        {
            stored!.PartitionId = partitionId;
            BumpRowVersion(stored);
            changed++;
        }
        return Task.FromResult(changed);
    }

    /// <summary>
    /// Issue #1079 (optimistic export apply): the attribute-value delta itself is a no-op here for an object handed out
    /// as stored. Unlike the Postgres implementation, there is no separate persisted store to reconcile -
    /// <see cref="_csos"/> IS the live graph, so <c>ExportExecutionServer</c> mutating
    /// <see cref="ConnectedSystemObject.AttributeValues"/> directly (D10) is sufficient. An object handed out as a copy
    /// loaded in part (#2816) is the exception: the delta is applied to the stored object behind it.
    /// SPEC-1082 D9: still nulls <see cref="ConnectedSystemObject.ImportStateHash"/> and
    /// <see cref="ConnectedSystemObject.ImportStateFingerprint"/> for the affected CSOs directly on
    /// the live graph, so the in-memory fake honestly mirrors the Postgres implementation's
    /// null-on-mutate behaviour. Virtual so tests can override it to simulate a persistence
    /// failure (D7's failure-containment guarantee).
    /// </summary>
    public virtual Task ApplyExportedAttributeValuesAsync(List<ConnectedSystemObjectAttributeValue> additions, List<Guid> removalValueIds, IReadOnlyCollection<Guid> affectedCsoIds)
    {
        foreach (var cso in affectedCsoIds.Where(_csos.ContainsKey).Select(id => _csos[id]))
        {
            cso.ImportStateHash = null;
            cso.ImportStateFingerprint = null;
        }
        ApplyExportedValuesToLeanOriginals(additions, removalValueIds, affectedCsoIds);
        return Task.CompletedTask;
    }

    public Task DeleteConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects)
    {
        ClearReferencesToDeletedObjects(connectedSystemObjects.Select(cso => cso.Id).ToHashSet());
        foreach (var cso in connectedSystemObjects)
            RemoveCso(cso);
        return Task.CompletedTask;
    }

    /// <summary>
    /// What the PostgreSQL deletion does to the objects left behind (<c>ConnectedSystemObjectDeletionSql</c>): every
    /// other object's value naming a deleted object loses its link and keeps the identifier it was imported as, and the
    /// object holding it is marked pending synchronisation (#3205), so the next synchronisation processes it. Without the
    /// mark a group whose member was deleted in the source, and which the source did not report as changed, is never
    /// selected by a Delta Synchronisation, and keeps the member in the Metaverse while the member's Metaverse Object
    /// survives.
    /// </summary>
    private void ClearReferencesToDeletedObjects(HashSet<Guid> deletedIds)
    {
        foreach (var holder in _csos.Values.Where(cso => !deletedIds.Contains(cso.Id)))
        {
            var cleared = false;
            foreach (var value in holder.AttributeValues.Where(value =>
                         (value.ReferenceValueId ?? value.ReferenceValue?.Id) is { } named && deletedIds.Contains(named)))
            {
                value.ReferenceValueId = null;
                value.ReferenceValue = null;
                // What a page load resolved for the link, which a later load leaves as it is on a value naming no object.
                value.ResolvedReferenceMetaverseObjectId = null;
                value.ResolvedReferenceTypeId = null;
                value.ResolvedReferenceCreated = null;
                cleared = true;
            }

            if (!cleared)
                continue;

            // Written whether or not the mark was already set, as the production statement writes it: the row version
            // moves, so a clear guarded by a version read before the link went leaves the mark in place.
            holder.SynchronisationPending = true;
            BumpRowVersion(holder);
        }
    }

    public Task DeleteConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis)
        => DeleteConnectedSystemObjectsAsync(connectedSystemObjects);

    public Task<int> DeleteConnectedSystemObjectsByIdsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        if (connectedSystemObjectIds.Count == 0)
            return Task.FromResult(0);

        var idSet = connectedSystemObjectIds as HashSet<Guid> ?? connectedSystemObjectIds.ToHashSet();

        // Mirror the Postgres implementation's reference-clearing step: null any CSO attribute value's
        // ReferenceValueId that points at a CSO about to be deleted, and mark the object holding it.
        ClearReferencesToDeletedObjects(idSet);

        var toDelete = idSet.Where(_csos.ContainsKey).ToList();
        foreach (var csoId in toDelete)
            RemoveCso(_csos[csoId]);

        return Task.FromResult(toDelete.Count);
    }

    public Task<int> FixupCrossBatchReferenceIdsAsync(int connectedSystemId, int? batchSize = null)
    {
        // batchSize only affects the PostgreSQL implementation's statement chunking; the in-memory
        // resolution below is a single pass either way.
        var resolved = 0;
        ExternalIdTargets? externalIdTargets = null;
        foreach (var cso in GetCsosForSystem(connectedSystemId))
        {
            var linked = false;
            foreach (var av in cso.AttributeValues.Where(av => av.UnresolvedReferenceValue != null && !av.ReferenceValueId.HasValue))
            {
                // Mirrors the Postgres fixup: the CSO whose Secondary External ID the reference names, ignoring case
                // unless that attribute is case-exact (#2051).
                var target = GetCsosForSystem(connectedSystemId)
                    .FirstOrDefault(c => c.SecondaryExternalIdAttributeId.HasValue && c.AttributeValues
                        .Any(tav => tav.AttributeId == c.SecondaryExternalIdAttributeId &&
                                    tav.StringValue != null &&
                                    IdentifierKey.AreSame(tav.StringValue, av.UnresolvedReferenceValue, IsCaseExact(tav.AttributeId))));

                // Then, as the Postgres fixup does, the CSO whose External ID it names (#3205), where the import's own
                // lookup would resolve the reference that way.
                if (target == null && ResolvesByExternalId(av, out var declaredTargetTypeId))
                {
                    externalIdTargets ??= BuildExternalIdTargets(connectedSystemId);
                    target = externalIdTargets.Find(av.UnresolvedReferenceValue!, declaredTargetTypeId);
                }

                if (target == null)
                    continue;

                av.ReferenceValueId = target.Id;
                av.ReferenceValue = target;
                resolved++;
                linked = true;
            }

            // What the object flows has changed, though no import wrote it: marked as the Postgres fixup marks it, with
            // the row version moved so a clear guarded by an earlier read leaves the mark (#3205).
            if (linked)
            {
                cso.SynchronisationPending = true;
                BumpRowVersion(cso);
            }
        }
        return Task.FromResult(resolved);
    }

    /// <summary>
    /// Whether the reference fix-up looks a reference value up by External ID, by the rule the import's own lookup
    /// follows (#1285) and the Postgres fixup's <c>lookups</c> states: a Reference attribute that declares its target
    /// Object Type names an object of that type; one that does not is resolved by Secondary External ID alone where
    /// its own Object Type has a text one, and otherwise could name an object of any Object Type. An attribute the
    /// repository holds no definition of is not looked up, as the Postgres fixup finds no row for it.
    /// </summary>
    private bool ResolvesByExternalId(ConnectedSystemObjectAttributeValue referenceValue, out int? declaredTargetTypeId)
    {
        declaredTargetTypeId = null;
        var declaringType = _objectTypes.Values.FirstOrDefault(type => type.Attributes.Any(a => a.Id == referenceValue.AttributeId));
        if (declaringType == null || string.IsNullOrEmpty(referenceValue.UnresolvedReferenceValue))
            return false;

        declaredTargetTypeId = declaringType.Attributes.First(a => a.Id == referenceValue.AttributeId).ReferencedObjectTypeId;
        return declaredTargetTypeId.HasValue ||
               !declaringType.Attributes.Any(a => a.IsSecondaryExternalId && a.Type == AttributeDataType.Text);
    }

    /// <summary>
    /// The Connected System's objects by External ID, for the reference fix-up: each Object Type's External ID
    /// attributes, and the first object holding each value of one, keyed as that attribute's data type compares.
    /// </summary>
    private ExternalIdTargets BuildExternalIdTargets(int connectedSystemId)
    {
        var anchorsByTypeId = new Dictionary<int, List<ConnectedSystemObjectTypeAttribute>>();
        var objects = new Dictionary<(int AnchorAttributeId, string Key), ConnectedSystemObject>();
        foreach (var cso in GetCsosForSystem(connectedSystemId))
        {
            if (!anchorsByTypeId.TryGetValue(cso.TypeId, out var anchors))
            {
                anchors = _objectTypes.TryGetValue(cso.TypeId, out var type) ? type.Attributes.Where(a => a.IsExternalId).ToList() : [];
                anchorsByTypeId[cso.TypeId] = anchors;
            }

            var held = anchors.SelectMany(anchor => cso.AttributeValues
                .Where(value => value.AttributeId == anchor.Id)
                .Select(value => (AnchorId: anchor.Id, Key: ExternalIdTargets.StoredKey(anchor, value))));
            foreach (var (anchorId, key) in held.Where(pair => pair.Key != null))
                objects.TryAdd((anchorId, key!), cso);
        }

        return new ExternalIdTargets(anchorsByTypeId, objects);
    }

    /// <summary>
    /// What <see cref="BuildExternalIdTargets"/> builds, and the lookup the reference fix-up makes in it.
    /// </summary>
    private sealed record ExternalIdTargets(
        Dictionary<int, List<ConnectedSystemObjectTypeAttribute>> AnchorsByTypeId,
        Dictionary<(int AnchorAttributeId, string Key), ConnectedSystemObject> Objects)
    {
        /// <summary>
        /// The object a reference names by External ID: of the declared target Object Type alone where there is one,
        /// otherwise of whichever Object Type holds it. A reference objects of more than one Object Type hold is
        /// ambiguous and names none (#1285); within one Object Type the first object holding it stands.
        /// </summary>
        public ConnectedSystemObject? Find(string reference, int? declaredTargetTypeId)
        {
            var matches = AnchorsByTypeId
                .Where(type => declaredTargetTypeId == null || type.Key == declaredTargetTypeId)
                .Select(type => (TypeId: type.Key, Match: type.Value
                    .Select(anchor => (AnchorId: anchor.Id, Key: ReferenceKey(anchor, reference)))
                    .Where(probe => probe.Key != null)
                    .Select(probe => Objects.GetValueOrDefault((probe.AnchorId, probe.Key!)))
                    .FirstOrDefault(match => match != null)))
                .Where(type => type.Match != null)
                .ToList();
            return matches.Count == 1 ? matches[0].Match : null;
        }

        /// <summary>A stored External ID value as a key, by the column its attribute's data type is stored in.</summary>
        public static string? StoredKey(ConnectedSystemObjectTypeAttribute anchor, ConnectedSystemObjectAttributeValue value) => anchor.Type switch
        {
            AttributeDataType.Text => value.StringValue == null ? null : IdentifierKey.For(value.StringValue, anchor.CaseExact),
            AttributeDataType.Guid => value.GuidValue?.ToString("D"),
            AttributeDataType.Number => value.IntValue?.ToString(CultureInfo.InvariantCulture),
            AttributeDataType.LongNumber => value.LongValue?.ToString(CultureInfo.InvariantCulture),
            AttributeDataType.Decimal => value.DecimalValue.HasValue ? ExternalIdValue.ToCanonicalString(value.DecimalValue.Value) : null,
            _ => null
        };

        /// <summary>
        /// A reference as the key of the External ID it would name, read through the attribute's data type as the
        /// import reads it; null where it cannot be read as that type, so it names nothing of it (#1285).
        /// </summary>
        private static string? ReferenceKey(ConnectedSystemObjectTypeAttribute anchor, string reference) => anchor.Type switch
        {
            AttributeDataType.Text => IdentifierKey.For(reference, anchor.CaseExact),
            AttributeDataType.Guid => Guid.TryParse(reference, out var guid) ? guid.ToString("D") : null,
            AttributeDataType.Number => int.TryParse(reference, out var number) ? number.ToString(CultureInfo.InvariantCulture) : null,
            AttributeDataType.LongNumber => long.TryParse(reference, out var longNumber) ? longNumber.ToString(CultureInfo.InvariantCulture) : null,
            AttributeDataType.Decimal => decimal.TryParse(reference, NumberStyles.Number, CultureInfo.InvariantCulture, out var decimalNumber)
                ? ExternalIdValue.ToCanonicalString(decimalNumber)
                : null,
            _ => null
        };
    }

    public Task<int> FixupCrossBatchChangeRecordReferenceIdsAsync(int connectedSystemId, int? batchSize = null)
    {
        // batchSize only affects the PostgreSQL implementation's statement chunking; the in-memory
        // resolution below is a single pass either way.
        // Build a lookup of secondary external ID values → CSO for the Connected System, keyed as each attribute
        // compares its values (ignoring case unless case-exact, #2051), so it mirrors the Postgres fixup.
        var secondaryIdLookup = new Dictionary<string, ConnectedSystemObject>(StringComparer.Ordinal);
        var caseExactSecondaryKeys = new Dictionary<string, ConnectedSystemObject>(StringComparer.Ordinal);
        foreach (var cso in GetCsosForSystem(connectedSystemId))
        {
            foreach (var av in cso.AttributeValues.Where(av => av.Attribute?.IsSecondaryExternalId == true && av.StringValue != null))
            {
                if (av.Attribute!.CaseExact)
                    caseExactSecondaryKeys.TryAdd(av.StringValue!, cso);
                else
                    secondaryIdLookup.TryAdd(IdentifierKey.For(av.StringValue!, caseExact: false), cso);
            }
        }

        var resolved = 0;

        // Mirrors the Postgres fixup (#2690): only values the writer marked as references still to resolve are read, so
        // a value whose referenced object was stored when it was written is never re-pointed by its identifier; a
        // resolved value loses its mark, and one that matches nothing keeps it for a later run.
        var markedValues = GetStoredCsoChanges()
            .Where(change => change.ConnectedSystemId == connectedSystemId)
            .SelectMany(change => change.AttributeChanges)
            .SelectMany(attrChange => attrChange.ValueChanges)
            .Where(valueChange => valueChange.IsUnresolvedReference && valueChange.StringValue != null);

        foreach (var valueChange in markedValues)
        {
            if (caseExactSecondaryKeys.TryGetValue(valueChange.StringValue!, out var targetCso) ||
                secondaryIdLookup.TryGetValue(IdentifierKey.For(valueChange.StringValue!, caseExact: false), out targetCso))
            {
                valueChange.ReferenceValueId = targetCso.Id;
                valueChange.IsUnresolvedReference = false;
                resolved++;
            }
        }

        return Task.FromResult(resolved);
    }

    public Task<int> FixupMvoReferenceValueIdsAsync(IReadOnlyList<(Guid MvoId, int AttributeId, Guid TargetMvoId)> fixups)
    {
        // In-memory repo handles this via FixupMvoAttributeValues on read.
        return Task.FromResult(0);
    }

    #endregion

    #region Metaverse Object — Reads

    public Task<MetaverseObject?> FindMatchingMetaverseObjectAsync(
        ConnectedSystemObject cso, List<ObjectMatchingRule> matchingRules)
    {
        foreach (var rule in matchingRules.OrderBy(r => r.Order))
        {
            if (rule.TargetMetaverseAttributeId == null)
                continue;

            // Get the source value from the CSO
            string? sourceValue = null;
            foreach (var source in rule.Sources.OrderBy(s => s.Order))
            {
                if (source.ConnectedSystemAttributeId.HasValue)
                {
                    var av = cso.AttributeValues
                        .FirstOrDefault(a => a.AttributeId == source.ConnectedSystemAttributeId.Value);
                    sourceValue = av?.StringValue ?? av?.IntValue?.ToString() ??
                                  av?.GuidValue?.ToString() ?? av?.LongValue?.ToString() ??
                                  (av?.DecimalValue is { } sourceDecimal ? DecimalAttributeValue.ToCanonicalString(sourceDecimal) : null);
                    if (sourceValue != null) break;
                }
            }

            if (sourceValue == null)
                continue;

            // Find matching MVOs
            var comparison = rule.CaseSensitive
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;

            var targetAttrId = rule.TargetMetaverseAttributeId.Value;
            var matches = _mvos.Values
                .Where(mvo =>
                {
                    if (rule.MetaverseObjectTypeId.HasValue && mvo.Type?.Id != rule.MetaverseObjectTypeId.Value)
                        return false;
                    return mvo.AttributeValues.Any(a =>
                        a.AttributeId == targetAttrId &&
                        string.Equals(
                            a.StringValue ?? a.IntValue?.ToString() ?? a.GuidValue?.ToString() ?? a.LongValue?.ToString() ??
                                (a.DecimalValue is { } targetDecimal ? DecimalAttributeValue.ToCanonicalString(targetDecimal) : null),
                            sourceValue,
                            comparison));
                })
                .ToList();

            if (matches.Count > 1)
                throw new MultipleMatchesException(
                    $"Multiple Metaverse Objects matched for rule {rule.Id}",
                    matches.Select(m => m.Id).ToList());

            if (matches.Count == 1)
                return Task.FromResult<MetaverseObject?>(matches[0]);
        }

        return Task.FromResult<MetaverseObject?>(null);
    }

    /// <inheritdoc />
    public virtual Task<IReadOnlyList<Guid>> FindMetaverseObjectIdsByMatchValuesAsync(
        int metaverseObjectTypeId,
        int metaverseAttributeId,
        AttributeDataType valueType,
        IReadOnlyList<object> values,
        bool caseSensitive,
        int take)
        => Task.FromResult(FindMetaverseObjectIdsByMatchValues(metaverseObjectTypeId, metaverseAttributeId, valueType, values, caseSensitive, take));

    /// <inheritdoc />
    public virtual Task<IReadOnlyList<(object Value, Guid MetaverseObjectId)>> FindMetaverseObjectIdsByEachMatchValueAsync(
        int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive, int takePerValue)
    {
        // The per-object lookup, value by value, so the two cannot disagree about what a value finds.
        IReadOnlyList<(object Value, Guid MetaverseObjectId)> found = values
            .SelectMany(value => FindMetaverseObjectIdsByMatchValues(metaverseObjectTypeId, metaverseAttributeId, valueType, [value], caseSensitive, takePerValue)
                .Select(id => (value, id)))
            .ToList();
        return Task.FromResult(found);
    }

    private IReadOnlyList<Guid> FindMetaverseObjectIdsByMatchValues(
        int metaverseObjectTypeId,
        int metaverseAttributeId,
        AttributeDataType valueType,
        IReadOnlyList<object> values,
        bool caseSensitive,
        int take)
    {
        // Mirrors the PostgreSQL lookup: equality per data type, case folded for Text when asked, distinct ids in id
        // order. Decimal equality is numeric, so values differing only in scale (12.5 and 12.50) are equal.
        var comparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

        bool Holds(MetaverseObjectAttributeValue av) => valueType switch
        {
            AttributeDataType.Text => av.StringValue != null && values.Any(v => comparer.Equals((string)v, av.StringValue)),
            AttributeDataType.Number => av.IntValue.HasValue && values.Any(v => (int)v == av.IntValue.Value),
            AttributeDataType.LongNumber => av.LongValue.HasValue && values.Any(v => (long)v == av.LongValue.Value),
            AttributeDataType.Decimal => av.DecimalValue.HasValue && values.Any(v => (decimal)v == av.DecimalValue.Value),
            AttributeDataType.Guid => av.GuidValue.HasValue && values.Any(v => (Guid)v == av.GuidValue.Value),
            _ => throw new ArgumentOutOfRangeException(nameof(valueType), valueType, "Object Matching cannot compare this data type.")
        };

        return _mvos.Values
            .Where(mvo => mvo.Type?.Id == metaverseObjectTypeId
                          && mvo.AttributeValues.Any(av => av.AttributeId == metaverseAttributeId && Holds(av)))
            .Select(mvo => mvo.Id)
            .Order()
            .Take(take)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<int> CountMetaverseObjectsByMatchValuesAsync(
        int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive) =>
        (await FindMetaverseObjectIdsByMatchValuesAsync(metaverseObjectTypeId, metaverseAttributeId, valueType, values, caseSensitive, int.MaxValue)).Count;

    // Virtual so tests can simulate the identity split a real EF load produces (the SamePageJoinConflict
    // page-flush regression coverage): production's matching load and an already-loaded CSO's own
    // MetaverseObject navigation are separate database round trips, so a CSO obsoleted earlier in the same
    // page and a CSO joining via matching can end up with two distinct CLR instances of the same MVO row.
    // This dictionary-backed store returns the one stored reference for every lookup, so it cannot
    // reproduce that split on its own; a spy overriding this method can clone the match to reproduce it
    // deterministically. Matches the virtual precedent on the update/delete methods above.
    /// <inheritdoc />
    public virtual Task<MetaverseObject?> GetMetaverseObjectForJoinMatchAsync(Guid metaverseObjectId) =>
        Task.FromResult(_mvos.GetValueOrDefault(metaverseObjectId));

    /// <inheritdoc />
    /// <remarks>Virtual for the same reason as <see cref="GetMetaverseObjectForJoinMatchAsync"/>.</remarks>
    public virtual Task<IReadOnlyDictionary<Guid, MetaverseObject>> GetMetaverseObjectsForJoinMatchAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        IReadOnlyDictionary<Guid, MetaverseObject> loaded = metaverseObjectIds
            .Distinct()
            .Select(id => _mvos.GetValueOrDefault(id))
            .Where(mvo => mvo != null)
            .ToDictionary(mvo => mvo!.Id, mvo => mvo!);
        return Task.FromResult(loaded);
    }

    /// <summary>
    /// In-memory mirror of the PostgreSQL export matching candidate query for a single Object Matching
    /// Rule: finds every unjoined, Normal-status CSO of the given type whose named attribute equals one of
    /// the given values. Only unjoined, Normal-status CSOs are eligible: matching must never steal a CSO
    /// already joined to another Metaverse Object, and an Obsolete or PendingProvisioning CSO does not
    /// represent a live, unclaimed object in the target system. The attribute is identified by name
    /// (matching the query's name-based join), so seeded attribute values must carry their
    /// <c>Attribute</c> navigation.
    /// </summary>
    public virtual Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId)>> GetExportMatchCandidateIdsAsync(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values) =>
        Task.FromResult<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId)>>(FindExportMatches(
                connectedSystemId, connectedSystemObjectTypeId, connectedSystemAttributeName, dataType, caseSensitive, values, joined: false)
            .ConvertAll(match => (match.Value, match.ConnectedSystemObject.Id)));

    /// <summary>In-memory mirror of the PostgreSQL lookup of joined objects holding the given values (#3391).</summary>
    public virtual Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId, int MetaverseObjectTypeId)>> GetExportMatchJoinedObjectsAsync(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values) =>
        Task.FromResult<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId, int MetaverseObjectTypeId)>>(FindExportMatches(
                connectedSystemId, connectedSystemObjectTypeId, connectedSystemAttributeName, dataType, caseSensitive, values, joined: true)
            .Where(match => _mvos.ContainsKey(match.ConnectedSystemObject.MetaverseObjectId!.Value))
            .Select(match => (match.Value, match.ConnectedSystemObject.Id, _mvos[match.ConnectedSystemObject.MetaverseObjectId!.Value].Type.Id))
            .ToList());

    private List<(object Value, ConnectedSystemObject ConnectedSystemObject)> FindExportMatches(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values,
        bool joined)
    {
        if (values.Count == 0)
            return [];

        if (dataType is not (AttributeDataType.Text or AttributeDataType.Number or AttributeDataType.LongNumber
            or AttributeDataType.Decimal or AttributeDataType.Guid))
        {
            throw new ArgumentException($"Attribute type {dataType} is not supported for export match candidate lookup.", nameof(dataType));
        }

        // Exact equality either way: case-insensitive uses OrdinalIgnoreCase, never wildcard matching.
        var textComparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        var matches = new List<(object Value, ConnectedSystemObject ConnectedSystemObject)>();

        var eligibleCsos = _csos.Values
            .Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                          cso.TypeId == connectedSystemObjectTypeId &&
                          cso.MetaverseObjectId.HasValue == joined &&
                          cso.Status == ConnectedSystemObjectStatus.Normal);

        foreach (var cso in eligibleCsos)
        {
            var candidateAttributeValues = cso.AttributeValues
                .Where(av => av.Attribute != null && av.Attribute.Name == connectedSystemAttributeName);

            foreach (var av in candidateAttributeValues)
            {
                foreach (var value in values)
                {
                    var isMatch = dataType switch
                    {
                        AttributeDataType.Text => av.StringValue != null && string.Equals(av.StringValue, (string)value, textComparison),
                        AttributeDataType.Number => av.IntValue.HasValue && av.IntValue.Value == (int)value,
                        AttributeDataType.LongNumber => av.LongValue.HasValue && av.LongValue.Value == (long)value,
                        AttributeDataType.Decimal => av.DecimalValue.HasValue && av.DecimalValue.Value == (decimal)value,
                        AttributeDataType.Guid => av.GuidValue.HasValue && av.GuidValue.Value == (Guid)value,
                        _ => false
                    };

                    if (isMatch)
                        matches.Add((value, cso));
                }
            }
        }

        return matches
            .Distinct()
            .OrderBy(m => m.Value)
            .ThenBy(m => m.ConnectedSystemObject.Id)
            .ToList();
    }

    /// <summary>
    /// In-memory mirror of the PostgreSQL hydration query: returns the CSO if it still exists and is
    /// still eligible (unjoined and Normal-status), or null otherwise. Same object reference the
    /// dictionary holds, matching the tracked (not no-tracking) semantics of the PostgreSQL method.
    /// </summary>
    /// <summary>
    /// In-memory mirror of the PostgreSQL stream an expression-sourced Object Matching Rule's export index is built from
    /// (#2052): every unjoined, Normal-status CSO of the type, ordered by id, with its values for the given attributes.
    /// </summary>
    public virtual IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamUnjoinedConnectedSystemObjectValues(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds) =>
        StreamExportMatchValuesAsync(connectedSystemId, connectedSystemObjectTypeId, attributeIds, cso => cso.MetaverseObjectId == null);

    /// <summary>In-memory mirror of the PostgreSQL stream of objects joined to a Metaverse Object of another type (#3391).</summary>
    public virtual IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamConnectedSystemObjectValuesJoinedToOtherTypes(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds, int metaverseObjectTypeId) =>
        StreamExportMatchValuesAsync(connectedSystemId, connectedSystemObjectTypeId, attributeIds,
            cso => cso.MetaverseObjectId is { } mvoId && _mvos.TryGetValue(mvoId, out var mvo) && mvo.Type.Id != metaverseObjectTypeId);

    private async IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamExportMatchValuesAsync(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds, Func<ConnectedSystemObject, bool> isEligible)
    {
        var eligible = _csos.Values
            .Where(cso => cso.ConnectedSystemId == connectedSystemId &&
                          cso.TypeId == connectedSystemObjectTypeId &&
                          isEligible(cso) &&
                          cso.Status == ConnectedSystemObjectStatus.Normal)
            .OrderBy(cso => cso.Id)
            .ToList();

        foreach (var cso in eligible)
        {
            await Task.Yield();
            yield return (cso.Id, cso.AttributeValues
                .Where(av => attributeIds.Contains(av.AttributeId != 0 ? av.AttributeId : av.Attribute?.Id ?? 0))
                .ToList());
        }
    }

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectForExportMatchAsync(Guid connectedSystemObjectId)
    {
        if (_csos.TryGetValue(connectedSystemObjectId, out var cso) &&
            cso.MetaverseObjectId == null &&
            cso.Status == ConnectedSystemObjectStatus.Normal)
        {
            return Task.FromResult<ConnectedSystemObject?>(cso);
        }

        return Task.FromResult<ConnectedSystemObject?>(null);
    }

    /// <summary>
    /// In-memory twin of the PostgreSQL conditional UPDATE (#1051): claims the CSO only if it is
    /// still unclaimed, mirroring the "WHERE MetaverseObjectId IS NULL" guard. Test usage is
    /// single-threaded, so no locking is required here; this method exists purely to give tests a
    /// seam to simulate a lost race (see <c>virtual</c>), not to reproduce real concurrency.
    /// </summary>
    public virtual Task<bool> TryClaimConnectedSystemObjectForJoinAsync(Guid connectedSystemObjectId, Guid metaverseObjectId, DateTime dateJoined, int joinSyncRuleId, string joinSyncRuleName,
        int? joinObjectMatchingRuleId, string? joinMatchValue)
    {
        if (!_csos.TryGetValue(connectedSystemObjectId, out var cso) || cso.MetaverseObjectId != null)
            return Task.FromResult(false);

        cso.MetaverseObjectId = metaverseObjectId;
        cso.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso.DateJoined = dateJoined;
        cso.JoinMethod = ConnectedSystemObjectJoinMethod.ExportMatching;
        cso.JoinSyncRuleId = joinSyncRuleId;
        cso.JoinSyncRuleName = joinSyncRuleName;
        cso.JoinObjectMatchingRuleId = joinObjectMatchingRuleId;
        cso.JoinMatchValue = joinMatchValue;
        cso.Status = ConnectedSystemObjectStatus.Normal;
        BumpRowVersion(cso);
        return Task.FromResult(true);
    }

    #endregion

    #region Metaverse Object — Writes

    public Task<List<Guid>> GetMetaverseObjectIdsWithScopeReviewPendingAsync(int maxResults)
    {
        var ids = _mvos.Values
            .Where(mvo => mvo.ScopeReviewPending)
            .OrderBy(mvo => mvo.Id)
            .Select(mvo => mvo.Id)
            .Take(maxResults)
            .ToList();
        return Task.FromResult(ids);
    }

    // In-memory store: tracked and no-tracking loads are the same object references.
    public Task<List<MetaverseObject>> GetMetaverseObjectsByIdsForUpdateAsync(IEnumerable<Guid> ids)
        => GetMetaverseObjectsByIdsNoTrackingAsync(ids);

    public Task<List<MetaverseObject>> GetMetaverseObjectsByIdsNoTrackingAsync(IEnumerable<Guid> ids)
    {
        var result = ids
            .Select(id => _mvos.TryGetValue(id, out var mvo) ? mvo : null)
            .Where(mvo => mvo != null)
            .Select(mvo => mvo!)
            .ToList();
        return Task.FromResult(result);
    }

    public Task<List<Guid>> GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(int syncRuleId)
    {
        var result = _mvos.Values
            .Where(mvo => mvo.AttributeValues.Any(av => av.ContributedBySyncRuleId == syncRuleId && IsRecallable(av)))
            .Select(mvo => mvo.Id)
            .ToList();
        return Task.FromResult(result);
    }

    /// <summary>
    /// Mirrors the PostgreSQL selectors' exclusion of Accumulate attributes (#3059); a value loaded without its attribute
    /// is treated as recallable, as the in-memory store has no attribute table to join to.
    /// </summary>
    private static bool IsRecallable(MetaverseObjectAttributeValue av) =>
        av.Attribute?.ContributionMode != AttributeContributionMode.Accumulate;

    public virtual Task<List<Guid>> GetMetaverseObjectIdsWithStrandedValuesContributedBySyncRuleAsync(int syncRuleId, int connectedSystemId)
    {
        var result = _mvos.Values
            .Where(mvo => mvo.AttributeValues.Any(av => av.ContributedBySyncRuleId == syncRuleId && IsRecallable(av)))
            .Where(mvo => !_csos.Values.Any(cso => cso.MetaverseObjectId == mvo.Id && cso.ConnectedSystemId == connectedSystemId))
            .Select(mvo => mvo.Id)
            .ToList();
        return Task.FromResult(result);
    }

    public Task<Dictionary<Guid, string?>> GetMetaverseObjectDisplayNamesAsync(IReadOnlyCollection<Guid> ids)
    {
        var result = ids.Distinct().Where(_mvos.ContainsKey).ToDictionary(id => id, id => _mvos[id].Name);
        return Task.FromResult(result);
    }

    // The in-memory store does not model a Metaverse Object's row version (xmin), so, unlike the PostgreSQL statement, this
    // clears every object it is given whatever version the run read. It has no concurrent writers either, so a rule cannot
    // be saved between the check and the clear, and there is no second look at the export rules afterwards (the
    // PostgreSQL clear re-flags what it cleared when one was). Both guards are proved against PostgreSQL
    // (ScopeReviewFlagDatabaseTests). It clears the record of unsynchronised changes (#2615) with the flag.
    public virtual Task<bool> ClearMetaverseObjectScopeReviewPendingAsync(IReadOnlyDictionary<Guid, uint> seenRowVersions, DateTime? exportRulesReadWatermark)
    {
        // Mirrors the PostgreSQL statement: nothing is cleared once an export rule has been created or updated since
        // the run read its rules (#1925).
        if (ExportRulesChangedSince(exportRulesReadWatermark))
            return Task.FromResult(false);

        foreach (var stored in seenRowVersions.Keys.Select(id => _mvos.TryGetValue(id, out var mvo) ? mvo : null).Where(mvo => mvo != null))
            ClearScopeReview(stored!);
        return Task.FromResult(true);
    }

    public virtual Task<int> ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync(IReadOnlyCollection<int> coveredMetaverseObjectTypeIds, DateTime? exportRulesReadWatermark)
    {
        if (ExportRulesChangedSince(exportRulesReadWatermark))
            return Task.FromResult(0);

        // An object with no type loaded is left alone: nothing says no rule covers it.
        var toClear = _mvos.Values
            .Where(mvo => mvo.ScopeReviewPending && mvo.Type != null && !coveredMetaverseObjectTypeIds.Contains(mvo.Type.Id))
            .ToList();
        foreach (var mvo in toClear)
            ClearScopeReview(mvo);
        return Task.FromResult(toClear.Count);
    }

    private bool ExportRulesChangedSince(DateTime? exportRulesReadWatermark)
        => _syncRules.Values.Any(rule => rule.Direction == SyncRuleDirection.Export &&
            (exportRulesReadWatermark == null || (rule.LastUpdated ?? rule.Created) > exportRulesReadWatermark));

    private static void ClearScopeReview(MetaverseObject mvo)
    {
        mvo.ScopeReviewPending = false;
        mvo.UnsynchronisedChangesJson = null;
    }

    public Task<int> FlagMetaverseObjectsOfTypeForScopeReviewAsync(int metaverseObjectTypeId)
    {
        var toFlag = _mvos.Values.Where(mvo => !mvo.ScopeReviewPending && mvo.Type?.Id == metaverseObjectTypeId).ToList();
        foreach (var mvo in toFlag)
            mvo.ScopeReviewPending = true;
        return Task.FromResult(toFlag.Count);
    }

    // Like the PostgreSQL statement, counts every given object that exists, flagged already or not (which there rewrites the
    // row to move its row version; the in-memory store has no row versions to move).
    public Task<int> FlagMetaverseObjectsForScopeReviewAsync(IReadOnlyCollection<Guid> ids)
    {
        var toFlag = ids.Distinct()
            .Select(id => _mvos.TryGetValue(id, out var mvo) ? mvo : null)
            .Where(mvo => mvo != null)
            .ToList();
        foreach (var mvo in toFlag)
            mvo!.ScopeReviewPending = true;
        return Task.FromResult(toFlag.Count);
    }

    public Task<List<MvoReferenceRecallCandidate>> GetMetaverseObjectReferenceRecallCandidatesAsync(
        IReadOnlyCollection<Guid> referencedMetaverseObjectIds)
    {
        var referencedIds = referencedMetaverseObjectIds as HashSet<Guid> ?? [.. referencedMetaverseObjectIds];

        // Navigation fallback mirrors the FK-first convention used elsewhere in tests.
        var candidates = _mvos.Values
            .Where(mvo => !referencedIds.Contains(mvo.Id))
            .SelectMany(mvo => mvo.AttributeValues
                .Select(attributeValue => (Mvo: mvo, AttributeValue: attributeValue,
                    ReferencedId: attributeValue.ReferenceValueId ?? attributeValue.ReferenceValue?.Id))
                .Where(row => row.ReferencedId.HasValue && referencedIds.Contains(row.ReferencedId.Value)))
            .Select(row => new MvoReferenceRecallCandidate
            {
                ReferencingMetaverseObjectId = row.Mvo.Id,
                AttributeValueId = row.AttributeValue.Id,
                MetaverseAttributeId = row.AttributeValue.AttributeId,
                ReferencedMetaverseObjectId = row.ReferencedId!.Value
            })
            .ToList();
        return Task.FromResult(candidates);
    }

    public Task<List<MetaverseObjectRecallSummary>> GetMetaverseObjectRecallSummariesAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> scopingAttributeIds)
    {
        var scopingIds = scopingAttributeIds as HashSet<int> ?? [.. scopingAttributeIds];
        var summaries = metaverseObjectIds
            .Select(id => _mvos.TryGetValue(id, out var mvo) ? mvo : null)
            .Where(mvo => mvo != null)
            .Select(mvo =>
            {
                var summary = new MetaverseObjectRecallSummary
                {
                    Id = mvo!.Id,
                    TypeId = mvo.Type.Id,
                    DisplayName = mvo.CachedDisplayName
                };
                summary.ScopingAttributeValues.AddRange(
                    mvo.AttributeValues.Where(av => scopingIds.Contains(av.AttributeId)));
                return summary;
            })
            .ToList();
        return Task.FromResult(summaries);
    }

    public Task<List<ConnectedSystemObjectRecallTarget>> GetConnectedSystemObjectRecallTargetsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> targetConnectedSystemIds)
    {
        var mvoIds = metaverseObjectIds as HashSet<Guid> ?? [.. metaverseObjectIds];
        var systemIds = targetConnectedSystemIds as HashSet<int> ?? [.. targetConnectedSystemIds];
        var targets = _csos.Values
            .Where(cso => cso.MetaverseObjectId.HasValue && mvoIds.Contains(cso.MetaverseObjectId.Value) &&
                          systemIds.Contains(cso.ConnectedSystemId))
            .Select(cso => new ConnectedSystemObjectRecallTarget
            {
                ConnectedSystemObjectId = cso.Id,
                MetaverseObjectId = cso.MetaverseObjectId!.Value,
                ConnectedSystemId = cso.ConnectedSystemId,
                Status = cso.Status
            })
            .ToList();
        return Task.FromResult(targets);
    }

    public Task<List<CsoReferenceValueMatch>> GetCsoReferenceValueMatchesAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds,
        IReadOnlyCollection<int> connectedSystemAttributeIds,
        IReadOnlyCollection<Guid> deletedReferenceCsoIds,
        IReadOnlyCollection<string> referenceValues)
    {
        var csoIds = connectedSystemObjectIds as HashSet<Guid> ?? [.. connectedSystemObjectIds];
        var attributeIds = connectedSystemAttributeIds as HashSet<int> ?? [.. connectedSystemAttributeIds];
        var deletedCsoIds = deletedReferenceCsoIds as HashSet<Guid> ?? [.. deletedReferenceCsoIds];
        var loweredValues = referenceValues.Select(value => IdentifierKey.For(value, caseExact: false)).ToHashSet(StringComparer.Ordinal);

        // Same comparison semantics as the SQL implementation: a resolved reference by its id alone, an
        // unresolved one by the pre-lowered raw reference string against LOWER(value) (#2669).
        var matches = csoIds
            .Select(id => _csos.TryGetValue(id, out var cso) ? cso : null)
            .Where(cso => cso != null)
            .SelectMany(cso => cso!.AttributeValues
                .Where(av => attributeIds.Contains(av.AttributeId) &&
                             (av.ReferenceValueId.HasValue
                                 ? deletedCsoIds.Contains(av.ReferenceValueId.Value)
                                 : av.UnresolvedReferenceValue != null &&
                                   loweredValues.Contains(IdentifierKey.For(av.UnresolvedReferenceValue, caseExact: false))))
                .Select(av => new CsoReferenceValueMatch
                {
                    AttributeValueId = av.Id,
                    ConnectedSystemObjectId = cso.Id,
                    AttributeId = av.AttributeId,
                    ReferenceValueId = av.ReferenceValueId,
                    UnresolvedReferenceValue = av.UnresolvedReferenceValue
                }))
            .ToList();
        return Task.FromResult(matches);
    }

    public Task CreateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
    {
        foreach (var mvo in metaverseObjects)
        {
            // Ids for the object and its values where they have none, as the PostgreSQL writer gives them (#2929).
            TimeOrderedIds.AssignMissing(mvo);
            FixupMvoAttributeValues(mvo);
            _mvos[mvo.Id] = mvo;
        }
        return Task.CompletedTask;
    }

    // The objects a synchronisation page projected and has not yet published (#2848), as the PostgreSQL store's
    // UnpublishedMetaverseObjects table records them.
    private readonly HashSet<Guid> _unpublishedMvoIds = [];

    public async Task CreateUnpublishedMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects, Guid activityId)
    {
        var objects = metaverseObjects as List<MetaverseObject> ?? metaverseObjects.ToList();
        await CreateMetaverseObjectsAsync(objects);
        _unpublishedMvoIds.UnionWith(objects.Select(mvo => mvo.Id));
    }

    public Task PublishMetaverseObjectsAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        _unpublishedMvoIds.ExceptWith(metaverseObjectIds);
        return Task.CompletedTask;
    }

    public Task<UnpublishedMetaverseObjectRemoval> RemoveUnpublishedMetaverseObjectsAsync(IReadOnlyCollection<Guid>? metaverseObjectIds = null)
    {
        var candidates = metaverseObjectIds == null
            ? _unpublishedMvoIds.ToList()
            : metaverseObjectIds.Where(_unpublishedMvoIds.Contains).ToList();
        var joinedIds = _csos.Values.Where(cso => cso.MetaverseObjectId.HasValue).Select(cso => cso.MetaverseObjectId!.Value).ToHashSet();

        var removed = candidates.Where(id => !joinedIds.Contains(id)).ToList();
        var kept = candidates.Where(joinedIds.Contains).ToList();
        foreach (var id in removed)
            _mvos.Remove(id);
        _unpublishedMvoIds.ExceptWith(candidates);
        return Task.FromResult(new UnpublishedMetaverseObjectRemoval(removed, kept));
    }

    // Virtual so tests can simulate a persistence failure partway through a batch (the #1537 recall task's
    // failure-mode coverage), matching the DeleteMetaverseObjectAsync spy precedent above.
    public virtual Task UpdateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects)
    {
        foreach (var mvo in metaverseObjects)
        {
            // Ids for the values added since the object was written, as the PostgreSQL writer gives them (#2929).
            TimeOrderedIds.AssignMissing(mvo);
            FixupMvoAttributeValues(mvo);
            _mvos[mvo.Id] = mvo;
        }
        return Task.CompletedTask;
    }

    public Task SetMetaverseObjectLastConnectorDisconnectedDateAsync(Guid metaverseObjectId, DateTime lastConnectorDisconnectedDate)
    {
        if (_mvos.TryGetValue(metaverseObjectId, out var mvo))
            mvo.LastConnectorDisconnectedDate = lastConnectorDisconnectedDate;
        return Task.CompletedTask;
    }

    // Virtual so tests can spy on per-object deletes; the MVO deletion flush must use the
    // set-based DeleteMetaverseObjectsAsync instead (issue #993).
    public virtual Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectAsync(MetaverseObject metaverseObject)
        => DeleteMetaverseObjectsCoreAsync([metaverseObject]);

    public virtual Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectsAsync(IReadOnlyCollection<MetaverseObject> metaverseObjects)
        => DeleteMetaverseObjectsCoreAsync(metaverseObjects);

    /// <summary>
    /// Shared by both delete methods (so a spy overriding one still sees the other's behaviour unchanged). Mirrors
    /// the PostgreSQL path (#242, Phase 6): the objects' generated values are retired first, then the objects go,
    /// taking their assignments with them as the database's foreign-key cascade does.
    /// </summary>
    private Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectsCoreAsync(IReadOnlyCollection<MetaverseObject> metaverseObjects)
    {
        var ids = metaverseObjects.Select(mvo => mvo.Id).ToHashSet();
        var doomedAssignments = _generatedValueAssignments.Values
            .Where(a => a.MetaverseObjectId.HasValue && ids.Contains(a.MetaverseObjectId.Value))
            .ToList();

        var retirements = RetireAssignments(doomedAssignments, RetiredGeneratedValueReason.ObjectDeleted, activityId: null);

        foreach (var assignment in doomedAssignments)
            _generatedValueAssignments.Remove(assignment.Id);

        foreach (var metaverseObject in metaverseObjects)
        {
            _mvos.Remove(metaverseObject.Id);
            _csosByMvo.Remove(metaverseObject.Id);
        }
        NullReferencesToDeletedMvos(ids);

        // Deleting a Metaverse Object breaks every join to it, so coverage recorded under those joins goes too (#3170)
        if (_exportRuleCoverages.Count > 0)
        {
            var disconnected = _csos.Values.Where(cso => cso.MetaverseObjectId.HasValue && ids.Contains(cso.MetaverseObjectId.Value)).Select(cso => cso.Id).ToHashSet();
            foreach (var key in _exportRuleCoverages.Keys.Where(key => disconnected.Contains(key.ConnectedSystemObjectId)).ToList())
                _exportRuleCoverages.Remove(key);
        }

        return Task.FromResult(retirements);
    }

    /// <summary>
    /// Mirrors the PostgreSQL deletion path's reference row clean-up (#1003, #1019): valueless rows on
    /// surviving objects that reference deleted MVOs are removed entirely (leaving them behind as
    /// all-null "ghost" rows corrupted member lists and later exports), while rows carrying payload
    /// keep the legacy behaviour of having only their reference nulled. Without this mirror, code that
    /// wrongly reads live reference rows instead of the pre-deletion recall capture passes in-memory
    /// tests and fails only on PostgreSQL. Predicate parity with the raw SQL lives in
    /// <see cref="MetaverseObjectAttributeValue.IsValuelessReferenceRow"/>.
    /// </summary>
    private void NullReferencesToDeletedMvos(IReadOnlySet<Guid> deletedMvoIds)
    {
        foreach (var mvo in _mvos.Values)
        {
            if (deletedMvoIds.Contains(mvo.Id) || !mvo.AttributeValues.Any(av => ReferencesDeletedMvo(av, deletedMvoIds)))
                continue;

            // Losing a reference is a change to the object (#3403).
            mvo.LastUpdated = DateTime.UtcNow;
            mvo.AttributeValues.RemoveAll(av => ReferencesDeletedMvo(av, deletedMvoIds) && av.IsValuelessReferenceRow());

            foreach (var attributeValue in mvo.AttributeValues.Where(av => ReferencesDeletedMvo(av, deletedMvoIds)))
            {
                attributeValue.ReferenceValueId = null;
                attributeValue.ReferenceValue = null;
            }
        }
    }

    private static bool ReferencesDeletedMvo(MetaverseObjectAttributeValue attributeValue, IReadOnlySet<Guid> deletedMvoIds)
    {
        return (attributeValue.ReferenceValueId.HasValue && deletedMvoIds.Contains(attributeValue.ReferenceValueId.Value)) ||
               (attributeValue.ReferenceValue != null && deletedMvoIds.Contains(attributeValue.ReferenceValue.Id));
    }

    public Task DeleteMetaverseObjectAttributeValuesByIdsAsync(IReadOnlyList<Guid> attributeValueIds)
    {
        var idsToDelete = attributeValueIds.ToHashSet();
        foreach (var mvo in _mvos.Values)
        {
            mvo.AttributeValues.RemoveAll(av => idsToDelete.Contains(av.Id));
        }
        return Task.CompletedTask;
    }

    #endregion

    #region Pending Exports

    public virtual Task<List<PendingExport>> GetPendingExportsAsync(int connectedSystemId)
    {
        var result = GetPendingExportsForSystem(connectedSystemId).ToList();
        return Task.FromResult(result);
    }

    /// <summary>
    /// Retrieves the Pending Exports for a Connected System that are awaiting deferred
    /// reference resolution: Pending status with unresolved reference attribute values (#1102).
    /// </summary>
    public virtual Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesAsync(int connectedSystemId)
    {
        var result = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.HasUnresolvedReferences && pe.Status == PendingExportStatus.Pending)
            .ToList();
        return Task.FromResult(result);
    }

    public virtual Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesToAsync(int connectedSystemId,
        IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        var references = metaverseObjectIds.Select(id => id.ToString()).ToHashSet();
        var result = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.HasUnresolvedReferences
                      && pe.AttributeValueChanges.Any(avc => avc.UnresolvedReferenceValue != null && references.Contains(avc.UnresolvedReferenceValue)))
            .ToList();
        return Task.FromResult(result);
    }

    public virtual Task<List<PendingExport>> GetPendingExportsAwaitingRemovalOfReferencesToAsync(int connectedSystemId,
        IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var targets = connectedSystemObjectIds.ToHashSet();
        var result = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.AttributeValueChanges.Any(avc => avc.ChangeType == PendingExportAttributeChangeType.Remove
                      && avc.Status is PendingExportAttributeChangeStatus.ExportedPendingConfirmation or PendingExportAttributeChangeStatus.ExportedNotConfirmed
                      && avc.ResolvedReferenceCsoId is { } target && targets.Contains(target)))
            .ToList();
        return Task.FromResult(result);
    }

    public Task<int> GetPendingExportsCountAsync(int connectedSystemId)
    {
        var count = _pendingExportsByCs.TryGetValue(connectedSystemId, out var ids) ? ids.Count : 0;
        return Task.FromResult(count);
    }

    public Task<Dictionary<int, SyncRuleInitialPassword>> GetInitialPasswordConfigurationsAsync(IReadOnlyCollection<int> syncRuleIds)
    {
        var configurations = _syncRules.Values
            .Where(r => syncRuleIds.Contains(r.Id) && r.InitialPassword != null)
            .ToDictionary(r => r.Id, r => r.InitialPassword!);
        return Task.FromResult(configurations);
    }

    public Task<ConnectedSystemPasswordPolicy?> GetDiscoveredPasswordPolicyAsync(int connectedSystemId)
    {
        var system = _connectedSystems.TryGetValue(connectedSystemId, out var connectedSystem) ? connectedSystem : null;
        return Task.FromResult(system?.PasswordPolicy);
    }

    public virtual Task SetPendingExportQueueingItemsAsync(
        IReadOnlyCollection<(Guid PendingExportId, Guid QueuedByRunProfileExecutionItemId)> stamps)
    {
        foreach (var stamp in stamps.Where(s => _pendingExports.ContainsKey(s.PendingExportId)))
            _pendingExports[stamp.PendingExportId].RecordStager(stamp.QueuedByRunProfileExecutionItemId);
        return Task.CompletedTask;
    }

    public Task CreatePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
    {
        var batch = pendingExports.ToList();

        // PostgreSQL's IX_PendingExports_ConnectedSystemObjectId_Unique permits at most one Pending Export
        // per Connected System Object, and the bulk insert is a single statement, so a batch carrying a
        // duplicate is refused whole rather than half-applied. Validate before mutating anything so this
        // double cannot be left holding part of a rejected batch either. Pending Exports with no Connected
        // System Object are exempt: the index is filtered on "ConnectedSystemObjectId" IS NOT NULL, because
        // rows awaiting reference resolution must not collide with each other.
        //
        // Enforced here because the invariant used to live only in PostgreSQL (#1331): two outbound
        // Synchronisation Rules resolving to one Connected System Object staged two Pending Exports for it,
        // this double accepted both, and the entire unit suite passed while the sync run died on a raw 23505.
        var csoIdsInBatch = new HashSet<Guid>();
        foreach (var csoId in batch.Where(pe => pe.ConnectedSystemObjectId.HasValue)
                                   .Select(pe => pe.ConnectedSystemObjectId!.Value))
        {
            if (!csoIdsInBatch.Add(csoId))
                throw new InvalidOperationException(
                    $"Two Pending Exports in the same batch target Connected System Object {csoId}. " +
                    "Only one Pending Export may exist per Connected System Object.");

            if (_pendingExportsByCsoId.ContainsKey(csoId))
                throw new InvalidOperationException(
                    $"A Pending Export already exists for Connected System Object {csoId}. " +
                    "Only one Pending Export may exist per Connected System Object.");
        }

        foreach (var pe in batch)
        {
            // Ids for the export and its changes where they have none, as the PostgreSQL writer gives them (#2929).
            TimeOrderedIds.AssignMissing(pe);

            if (pe.ConnectedSystem == null && pe.ConnectedSystemId > 0 && _connectedSystems.TryGetValue(pe.ConnectedSystemId, out var cs))
                pe.ConnectedSystem = cs;
            if (pe.ConnectedSystemObject == null && pe.ConnectedSystemObjectId.HasValue)
            {
                if (_csos.TryGetValue(pe.ConnectedSystemObjectId.Value, out var cso))
                    pe.ConnectedSystemObject = cso;
            }

            // Fixup AttributeValueChange nav props (production code may set only Attribute or only AttributeId)
            FixupPendingExportAttributeChanges(pe);

            _pendingExports[pe.Id] = pe;
            AddToPeIndex(pe);
        }
        return Task.CompletedTask;
    }

    public Task DeletePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
    {
        foreach (var pe in pendingExports)
            RemovePe(pe);
        return Task.CompletedTask;
    }

    // Virtual for test-support subclasses (see GetPendingExportsByIdsAsync): persisting is the
    // event that makes state visible to fresh per-batch contexts in the parallel export path.
    public virtual Task UpdatePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
    {
        var written = new List<Guid>();
        foreach (var pe in pendingExports)
        {
            StorePendingExport(pe);
            written.Add(pe.Id);
        }

        OnPendingExportsUpdated?.Invoke(written);
        return Task.CompletedTask;
    }

    // The exports handed over hold every change as the batch decided it, so storing them in full is what the database's
    // narrower write leaves (#2851). Through UpdatePendingExportsAsync, so a test-support subclass treating that as the
    // persist event sees this one too.
    public Task UpdatePendingExportResultsAsync(PendingExportResultWrite results)
    {
        OnPendingExportResultsWritten?.Invoke(results);
        return UpdatePendingExportsAsync(results.PendingExports);
    }

    // The changes and exports handed over are the stored instances, so they already hold what resolution wrote. Virtual
    // for test-support subclasses that snapshot persisted state (see GetPendingExportsByIdsAsync).
    public virtual Task PersistResolvedReferencesAsync(IReadOnlyCollection<PendingExport> pendingExports,
        IReadOnlyCollection<PendingExportAttributeValueChange> resolvedChanges)
    {
        foreach (var pe in pendingExports)
            StorePendingExport(pe);
        return Task.CompletedTask;
    }

    public Task<int> DeletePendingExportsByConnectedSystemObjectIdsAsync(IEnumerable<Guid> connectedSystemObjectIds)
    {
        var deleted = 0;
        foreach (var csoId in connectedSystemObjectIds)
        {
            if (_pendingExportsByCsoId.TryGetValue(csoId, out var peId) && _pendingExports.TryGetValue(peId, out var pe))
            {
                RemovePe(pe);
                deleted++;
            }
        }
        return Task.FromResult(deleted);
    }

    public Task<IReadOnlyList<DeletedPendingExportSummary>> DeletePendingExportsOfDeletedObjectsAsync(IEnumerable<Guid> connectedSystemObjectIds)
    {
        var deleted = new List<DeletedPendingExportSummary>();
        foreach (var csoId in connectedSystemObjectIds.Distinct())
        {
            if (!_pendingExportsByCsoId.TryGetValue(csoId, out var peId) || !_pendingExports.TryGetValue(peId, out var pe))
                continue;

            deleted.Add(new DeletedPendingExportSummary(pe.Id, csoId, pe.ChangeType, pe.Status));
            RemovePe(pe);
        }
        return Task.FromResult<IReadOnlyList<DeletedPendingExportSummary>>(deleted);
    }

    public Task<PendingExport?> GetPendingExportByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId)
    {
        PendingExport? result = null;
        if (_pendingExportsByCsoId.TryGetValue(connectedSystemObjectId, out var peId))
            _pendingExports.TryGetValue(peId, out result);
        return Task.FromResult(result);
    }

    // This fake store has no Include-shape concept (there is no lazy loading and every seeded object
    // is already a fully wired-up graph in memory), so the lean merge-fetch variant is behaviourally
    // identical to the heavy one here. The distinction only exists - and is only provable - at the
    // Postgres repository layer, where Include chains genuinely control what gets loaded.
    public virtual Task<PendingExport?> GetPendingExportLightweightByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId)
        => GetPendingExportByConnectedSystemObjectIdAsync(connectedSystemObjectId);

    public Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(
        IEnumerable<Guid> connectedSystemObjectIds)
    {
        var result = connectedSystemObjectIds
            .Distinct()
            .Select(csoId => (csoId,
                pe: _pendingExportsByCsoId.TryGetValue(csoId, out var peId) && _pendingExports.TryGetValue(peId, out var found)
                    ? found
                    : null))
            .Where(pair => pair.pe != null)
            .ToDictionary(pair => pair.csoId, pair => pair.pe!);
        return Task.FromResult(result);
    }

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithPendingExportsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var result = connectedSystemObjectIds
            .Where(csoId => _pendingExportsByCsoId.TryGetValue(csoId, out var peId) && _pendingExports.ContainsKey(peId))
            .ToHashSet();
        return Task.FromResult(result);
    }

    public Task<MetaverseObjectConnections> GetMetaverseObjectConnectionsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> connectedSystemObjectTypeIds)
    {
        if (metaverseObjectIds.Count == 0 || connectedSystemObjectTypeIds.Count == 0)
            return Task.FromResult(new MetaverseObjectConnections([], [], connectedSystemObjectTypeIds));

        var mvoIds = metaverseObjectIds.ToHashSet();
        var typeIds = connectedSystemObjectTypeIds.ToHashSet();
        var joined = _csos.Values
            .Where(cso => cso.MetaverseObjectId.HasValue && mvoIds.Contains(cso.MetaverseObjectId.Value) &&
                          typeIds.Contains(cso.TypeId) && cso.Status != ConnectedSystemObjectStatus.Obsolete)
            .Select(cso => (cso.MetaverseObjectId!.Value, cso.TypeId));
        return Task.FromResult(new MetaverseObjectConnections(mvoIds, joined, typeIds));
    }

    private readonly Dictionary<(Guid ConnectedSystemObjectId, int SyncRuleId), ExportRuleCoverage> _exportRuleCoverages = [];

    /// <summary>
    /// The export rule coverage the store holds (#2826), for test assertions.
    /// </summary>
    public IReadOnlyCollection<ExportRuleCoverage> ExportRuleCoverages => _exportRuleCoverages.Values;

    public Task<Dictionary<Guid, HashSet<int>>> GetExportRuleCoveragesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var ids = connectedSystemObjectIds.ToHashSet();
        var result = _exportRuleCoverages.Keys
            .Where(key => ids.Contains(key.ConnectedSystemObjectId) && _csos.ContainsKey(key.ConnectedSystemObjectId))
            .GroupBy(key => key.ConnectedSystemObjectId)
            .ToDictionary(group => group.Key, group => group.Select(key => key.SyncRuleId).ToHashSet());
        return Task.FromResult(result);
    }

    public Task<DateTime?> GetExportRuleCoverageRecordedAsync(Guid connectedSystemObjectId, int syncRuleId) =>
        Task.FromResult(_exportRuleCoverages.TryGetValue((connectedSystemObjectId, syncRuleId), out var coverage) ? (DateTime?)coverage.Recorded : null);

    public Task<JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts> GetExportRuleCoveredValueCountsAsync(int syncRuleId, IReadOnlyCollection<int> attributeIds)
    {
        var wanted = attributeIds.ToHashSet();
        var values = _exportRuleCoverages.Keys
            .Where(key => key.SyncRuleId == syncRuleId && _csos.ContainsKey(key.ConnectedSystemObjectId))
            .SelectMany(key => _csos[key.ConnectedSystemObjectId].AttributeValues
                .Where(value => wanted.Contains(value.AttributeId != 0 ? value.AttributeId : value.Attribute?.Id ?? 0))
                .Select(value => (Account: key.ConnectedSystemObjectId, AttributeId: value.AttributeId != 0 ? value.AttributeId : value.Attribute!.Id)))
            .ToList();
        return Task.FromResult(new JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts
        {
            Attributes = values.GroupBy(v => v.AttributeId)
                .Select(group => (group.Key, group.Count(), group.Select(v => v.Account).Distinct().Count()))
                .ToList(),
            AccountCount = values.Select(v => v.Account).Distinct().Count()
        });
    }

    public Task<int> GetExportRuleManagedObjectCountAsync(int syncRuleId) =>
        Task.FromResult(_csos.Values.Count(cso => cso.JoinSyncRuleId == syncRuleId && cso.Status == ConnectedSystemObjectStatus.Normal &&
            (cso.JoinType == ConnectedSystemObjectJoinType.Provisioned ||
             cso.JoinMethod is ConnectedSystemObjectJoinMethod.Provisioning or ConnectedSystemObjectJoinMethod.ExportMatching)));

    public Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetExportRuleCoveredAccountPageAsync(int syncRuleId, Guid afterId, int take)
    {
        var page = _exportRuleCoverages.Keys
            .Where(key => key.SyncRuleId == syncRuleId && key.ConnectedSystemObjectId.CompareTo(afterId) > 0 &&
                          _csos.TryGetValue(key.ConnectedSystemObjectId, out var cso) && cso.MetaverseObjectId.HasValue)
            .OrderBy(key => key.ConnectedSystemObjectId)
            .Take(take)
            .Select(key => (key.ConnectedSystemObjectId, _csos[key.ConnectedSystemObjectId].MetaverseObjectId!.Value))
            .ToList();
        return Task.FromResult(page);
    }

    private IEnumerable<ConnectedSystemObject> ManagedObjectsOf(int syncRuleId) =>
        _csos.Values.Where(cso => cso.JoinSyncRuleId == syncRuleId && cso.Status == ConnectedSystemObjectStatus.Normal && cso.MetaverseObjectId.HasValue &&
            (cso.JoinType == ConnectedSystemObjectJoinType.Provisioned ||
             cso.JoinMethod is ConnectedSystemObjectJoinMethod.Provisioning or ConnectedSystemObjectJoinMethod.ExportMatching));

    public Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetExportRuleManagedAccountPageAsync(int syncRuleId, Guid afterId, int take) =>
        Task.FromResult(ManagedObjectsOf(syncRuleId)
            .Where(cso => cso.Id.CompareTo(afterId) > 0)
            .OrderBy(cso => cso.Id)
            .Take(take)
            .Select(cso => (cso.Id, cso.MetaverseObjectId!.Value))
            .ToList());

    public Task<JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts> GetExportRuleManagedValueCountsAsync(int syncRuleId, IReadOnlyCollection<int> attributeIds)
    {
        var wanted = attributeIds.ToHashSet();
        var values = ManagedObjectsOf(syncRuleId)
            .SelectMany(cso => cso.AttributeValues
                .Where(value => wanted.Contains(value.AttributeId != 0 ? value.AttributeId : value.Attribute?.Id ?? 0))
                .Select(value => (Account: cso.Id, AttributeId: value.AttributeId != 0 ? value.AttributeId : value.Attribute!.Id)))
            .ToList();
        return Task.FromResult(new JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts
        {
            Attributes = values.GroupBy(v => v.AttributeId)
                .Select(group => (group.Key, group.Count(), group.Select(v => v.Account).Distinct().Count()))
                .ToList(),
            AccountCount = values.Select(v => v.Account).Distinct().Count()
        });
    }

    /// <summary>The objects the departing rule would hand over, each with the lowest-id candidate covering it.</summary>
    private List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)> HandOversOf(int departingSyncRuleId, IReadOnlyCollection<int> candidateSyncRuleIds) =>
        ManagedObjectsOf(departingSyncRuleId)
            .Where(cso => cso.JoinMethod is ConnectedSystemObjectJoinMethod.Provisioning or ConnectedSystemObjectJoinMethod.ExportMatching)
            .Select(cso => (Cso: cso, Rules: _exportRuleCoverages.Keys
                .Where(key => key.ConnectedSystemObjectId == cso.Id && candidateSyncRuleIds.Contains(key.SyncRuleId))
                .Select(key => key.SyncRuleId).ToList()))
            .Where(entry => entry.Rules.Count > 0)
            .OrderBy(entry => entry.Cso.Id)
            .Select(entry => (entry.Cso.Id, entry.Cso.MetaverseObjectId!.Value, entry.Rules.Min()))
            .ToList();

    public Task<int> CountExportRuleHandOversAsync(int departingSyncRuleId, IReadOnlyCollection<int> candidateSyncRuleIds) =>
        Task.FromResult(candidateSyncRuleIds.Count == 0 ? 0 : HandOversOf(departingSyncRuleId, candidateSyncRuleIds).Count);

    public Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)>> GetExportRuleHandOverPageAsync(
        int departingSyncRuleId, IReadOnlyCollection<int> candidateSyncRuleIds, Guid afterId, int take) =>
        Task.FromResult(candidateSyncRuleIds.Count == 0
            ? []
            : HandOversOf(departingSyncRuleId, candidateSyncRuleIds).Where(entry => entry.ConnectedSystemObjectId.CompareTo(afterId) > 0).Take(take).ToList());

    public Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)>> HandOverExportRuleManagedObjectsAsync(
        int departingSyncRuleId, IReadOnlyList<SyncRule> candidates)
    {
        var handedOver = candidates.Count == 0 ? [] : HandOversOf(departingSyncRuleId, candidates.Select(rule => rule.Id).ToList());
        foreach (var (csoId, _, ruleId) in handedOver)
        {
            _csos[csoId].RecordJoinAdoption(candidates.First(rule => rule.Id == ruleId));
            _exportRuleCoverages.Remove((csoId, ruleId));
        }

        return Task.FromResult(handedOver);
    }

    public Task AddExportRuleCoveragesAsync(IReadOnlyCollection<ExportRuleCoverage> coverages)
    {
        foreach (var coverage in coverages)
            _exportRuleCoverages.TryAdd((coverage.ConnectedSystemObjectId, coverage.SyncRuleId), coverage);
        return Task.CompletedTask;
    }

    public Task DeleteExportRuleCoveragesAsync(IReadOnlyCollection<(Guid ConnectedSystemObjectId, int SyncRuleId)> coverages)
    {
        foreach (var coverage in coverages)
            _exportRuleCoverages.Remove(coverage);
        return Task.CompletedTask;
    }

    public virtual Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetJoinedConnectedSystemObjectPageAsync(
        int connectedSystemId, int connectedSystemObjectTypeId, Guid afterId, int take)
    {
        var page = _csos.Values
            .Where(cso => cso.ConnectedSystemId == connectedSystemId && cso.TypeId == connectedSystemObjectTypeId &&
                          cso.MetaverseObjectId.HasValue && cso.Id.CompareTo(afterId) > 0)
            .OrderBy(cso => cso.Id)
            .Take(take)
            .Select(cso => (cso.Id, cso.MetaverseObjectId!.Value))
            .ToList();
        return Task.FromResult(page);
    }

    public Task<int> CountExportRulesAwaitingCoverageAsync()
        => Task.FromResult(_syncRules.Values.Count(rule => rule.Enabled && rule.Direction == SyncRuleDirection.Export && rule.CoverageRecordedAt == null));

    public Task MarkSyncRuleCoverageRecordedAsync(int syncRuleId, DateTime recordedAt)
    {
        if (_syncRules.TryGetValue(syncRuleId, out var rule) && rule.CoverageRecordedAt == null)
            rule.CoverageRecordedAt = recordedAt;
        return Task.CompletedTask;
    }

    public Task<HashSet<Guid>> GetCsoIdsWithPendingExportsByConnectedSystemAsync(int connectedSystemId)
    {
        var result = new HashSet<Guid>();
        foreach (var pe in GetPendingExportsForSystem(connectedSystemId))
        {
            if (pe.ConnectedSystemObjectId.HasValue)
                result.Add(pe.ConnectedSystemObjectId.Value);
        }
        return Task.FromResult(result);
    }

    public Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemIdAsync(int connectedSystemId, int? chunkSize = null)
    {
        // chunkSize only affects the PostgreSQL implementation's statement chunking; the in-memory
        // load below is a single pass either way.
        var result = new Dictionary<Guid, PendingExport>();
        foreach (var pe in GetPendingExportsForSystem(connectedSystemId))
        {
            if (pe.ConnectedSystemObjectId.HasValue)
                result[pe.ConnectedSystemObjectId.Value] = pe;
        }
        return Task.FromResult(result);
    }

    public Task DeleteUntrackedPendingExportsAsync(IEnumerable<PendingExport> untrackedPendingExports)
        => DeletePendingExportsAsync(untrackedPendingExports);

    public Task DeleteUntrackedPendingExportAttributeValueChangesAsync(
        IEnumerable<PendingExportAttributeValueChange> untrackedAttributeValueChanges)
    {
        var changesToRemove = untrackedAttributeValueChanges.ToList();
        foreach (var change in changesToRemove)
        {
            if (change.PendingExportId.HasValue &&
                _pendingExports.TryGetValue(change.PendingExportId.Value, out var pe))
            {
                pe.AttributeValueChanges.RemoveAll(avc => avc.Id == change.Id);
            }
        }
        return Task.CompletedTask;
    }

    public Task UpdateUntrackedPendingExportsAsync(IEnumerable<PendingExport> untrackedPendingExports)
        => UpdatePendingExportsAsync(untrackedPendingExports);

    #endregion

    #region Activity and RPEIs

    public Task UpdateActivityAsync(Activity activity)
    {
        Interlocked.Increment(ref _activityWriteCount);
        _activities[activity.Id] = activity;
        return Task.CompletedTask;
    }

    public Task UpdateActivityMessageAsync(Activity activity, string message)
    {
        Interlocked.Increment(ref _activityWriteCount);
        if (FailActivityMessageUpdateFor != null && FailActivityMessageUpdateFor == message)
            throw new InvalidOperationException($"Simulated failure updating the Activity message to '{message}'.");

        activity.Message = message;
        activity.MessageDetailJson = null;
        _activities[activity.Id] = activity;
        return Task.CompletedTask;
    }

    public Task UpdateActivityMessageAsync(Activity activity, JimMessage message)
    {
        Interlocked.Increment(ref _activityWriteCount);
        activity.MessageDetail = message;
        _activities[activity.Id] = activity;
        return Task.CompletedTask;
    }

    private int _activityWriteCount;

    /// <summary>
    /// How many writes of an Activity or of its steps this repository has been asked for, through any method, a progress
    /// writer's included, for tests asserting how often a run writes its progress (#2521). Each call counts once, as one
    /// round trip to a real database would.
    /// </summary>
    public int ActivityWriteCount => Volatile.Read(ref _activityWriteCount);

    /// <summary>
    /// When false, <see cref="CreateActivityProgressWriter"/> returns null, as a repository with no connection of its own to
    /// write on does, so a test can prove progress is still written through the repository's own methods.
    /// </summary>
    public bool ProvidesActivityProgressWriter { get; set; } = true;

    /// <summary>
    /// When set, a progress writer's write throws while this returns true for it, so tests can prove a failed progress
    /// write neither fails the run nor loses what it was writing.
    /// </summary>
    public Func<ActivityProgressWrite, bool>? FailActivityProgressWrite { get; set; }

    private readonly List<ActivityProgressWrite> _activityProgressWrites = [];

    /// <summary>
    /// Everything progress writers have written, in order, for tests asserting what a run showed and when (#2521).
    /// </summary>
    public IReadOnlyList<ActivityProgressWrite> ActivityProgressWrites
    {
        get
        {
            lock (_activityProgressWrites)
                return _activityProgressWrites.ToList();
        }
    }

    public IActivityProgressWriter? CreateActivityProgressWriter() =>
        ProvidesActivityProgressWriter ? new InMemoryActivityProgressWriter(this) : null;

    /// <summary>
    /// Records what it is given, as a write on a connection of its own would: thread-safe, and keeping copies, so a test sees
    /// what was written rather than the run's live state.
    /// </summary>
    private sealed class InMemoryActivityProgressWriter(SyncRepository repository) : IActivityProgressWriter
    {
        public Task WriteAsync(ActivityProgressWrite progress)
        {
            Interlocked.Increment(ref repository._activityWriteCount);
            if (repository.FailActivityProgressWrite?.Invoke(progress) == true)
                throw new InvalidOperationException("Simulated failure writing an Activity's progress.");

            lock (repository._activityProgressWrites)
            {
                repository._activityProgressWrites.Add(progress);
                foreach (var phase in progress.Phases)
                    repository._activityPhases[phase.Id] = phase;
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// When set, <see cref="SaveActivityPhasesAsync"/> throws. Lets tests prove that a failure to
    /// record a step (a database blip on a cosmetic write) does not fail the run itself.
    /// </summary>
    public bool FailActivityPhaseSaves { get; set; }

    public Task SaveActivityPhasesAsync(IReadOnlyList<ActivityPhase> phases)
    {
        Interlocked.Increment(ref _activityWriteCount);
        if (FailActivityPhaseSaves)
            throw new InvalidOperationException("Simulated failure recording Activity phases.");

        foreach (var phase in phases)
            _activityPhases[phase.Id] = phase;

        return Task.CompletedTask;
    }

    /// <summary>
    /// The Activity phases recorded so far, keyed by phase id, for tests asserting how a run
    /// narrated its steps.
    /// </summary>
    public IReadOnlyCollection<ActivityPhase> ActivityPhases => _activityPhases.Values;

    public Task RecordExclusionDiscardCountsAsync(Guid activityId, IReadOnlyDictionary<int, long> entriesDiscardedByContainerId)
    {
        if (entriesDiscardedByContainerId.Count == 0)
            return Task.CompletedTask;

        var counts = _exclusionDiscardCounts.TryGetValue(activityId, out var existing)
            ? existing
            : _exclusionDiscardCounts[activityId] = new Dictionary<int, long>();

        // Accumulated rather than replaced, matching the real repository's upsert: a caller reporting per page
        // must reach the same total as one reporting once.
        foreach (var (containerId, discarded) in entriesDiscardedByContainerId)
            counts[containerId] = counts.GetValueOrDefault(containerId) + discarded;

        return Task.CompletedTask;
    }

    private readonly Dictionary<Guid, Dictionary<int, long>> _exclusionDiscardCounts = new();

    /// <summary>
    /// Entries discarded through an exclusion so far, keyed by Activity then by excluded Container id, for tests
    /// asserting what a run reported about the cost of its carve-outs (#1255).
    /// </summary>
    public IReadOnlyDictionary<Guid, Dictionary<int, long>> ExclusionDiscardCounts => _exclusionDiscardCounts;

    public Task UpdateActivityProgressOutOfBandAsync(Activity activity)
    {
        Interlocked.Increment(ref _activityWriteCount);
        _activities[activity.Id] = activity;
        return Task.CompletedTask;
    }

    public Task FailActivityWithErrorAsync(Activity activity, string errorMessage)
    {
        activity.Status = ActivityStatus.FailedWithError;
        activity.ErrorMessage = errorMessage;
        _activities[activity.Id] = activity;
        return Task.CompletedTask;
    }

    public Task FailActivityWithErrorAsync(Activity activity, Exception exception)
    {
        activity.Status = ActivityStatus.FailedWithError;
        activity.ErrorMessage = exception.Message;
        activity.ErrorStackTrace = exception.StackTrace;
        _activities[activity.Id] = activity;
        return Task.CompletedTask;
    }

    public Task<bool> BulkInsertRpeisAsync(List<ActivityRunProfileExecutionItem> rpeis, IReadOnlySet<Guid>? rowsAlreadyWritten = null)
    {
        foreach (var rpei in rpeis)
        {
            if (rpei.Id == Guid.Empty)
                rpei.Id = TimeOrderedIds.New();

            // An item whose row a deletion wrote already (#2807) is the same instance in this store, so storing it again
            // is the production writer's update of its mutable columns.
            _rpeis[rpei.Id] = rpei;

            // Generate IDs for SyncOutcomes (matches PostgresDataRepository.FlattenSyncOutcomes behaviour)
            AssignSyncOutcomeIds(rpei.SyncOutcomes, rpei.Id, null);

            // The change records the outcomes carry (the sync snapshots) are written by this flush in production, so
            // their values are marked here as the production writer marks them (#2690).
            MarkUnresolvedChangeReferences(GetOutcomeCsoChanges(rpei));

            // Drain the ambiguous match candidate buffer (#2052), as the production flush does.
            foreach (var candidate in rpei.MatchCandidates)
            {
                if (candidate.Id == Guid.Empty)
                    candidate.Id = TimeOrderedIds.New();
                candidate.ActivityRunProfileExecutionItemId = rpei.Id;
                _matchCandidates[candidate.Id] = candidate;
            }
            rpei.MatchCandidates.Clear();

            // Drain the causal edge buffer (#1223), matching the production flush: outcome ids exist only now,
            // so the edge's transient outcome reference is resolved here, and the buffer is emptied once written
            // so a later flush of the same RPEI cannot duplicate it.
            if (rpei.CausalEdges.Count == 0)
                continue;

            foreach (var edge in rpei.CausalEdges)
                edge.ResolveTransientReferences(rpei.Id);

            RecordCausalEdges(rpei.CausalEdges);
            rpei.CausalEdges.Clear();
        }
        // When SimulateRawSqlPersistence is off (default), return false so the processor keeps
        // RPEIs in the activity's RunProfileExecutionItems collection for simpler test assertions.
        // When on, return true so the processor clears that collection after each page — matching
        // the production raw-SQL path and exposing cross-page lookup bugs.
        return Task.FromResult(SimulateRawSqlPersistence);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Mirrors what this store's own writers did before history was prepared ahead of its write (#2874): ids for the
    /// items, their outcome trees, edges and candidates, and the buffers taken; and ids for the change records, which the
    /// write assigns none of. It copies no navigation
    /// into a scalar the production store's writers read, so a test sees the same objects it saw before. Stat counters
    /// are not kept here (stats derive from aggregation), so the batch carries none.
    /// </remarks>
    public SynchronisationHistoryBatch PrepareSynchronisationHistory(
        IReadOnlyList<ActivityRunProfileExecutionItem> items,
        IReadOnlySet<Guid>? itemIdsWrittenWithDeletion,
        bool includeItemChangeRecords,
        IReadOnlyList<MetaverseObjectChange> newMetaverseObjectChanges,
        IReadOnlyList<MetaverseObjectChange> metaverseObjectChangeAppends,
        int page,
        int totalPages)
    {
        var outcomes = new List<ActivityRunProfileExecutionItemSyncOutcome>();
        var outcomeChangeRecords = new List<ConnectedSystemObjectChange>();
        var itemChangeRecords = new List<ConnectedSystemObjectChange>();
        var edges = new List<CausalEdge>();
        var candidates = new List<ActivityRunProfileExecutionItemMatchCandidate>();

        foreach (var item in items)
        {
            if (item.Id == Guid.Empty)
                item.Id = TimeOrderedIds.New();

            // Matches PostgresDataRepository.FlattenSyncOutcomes.
            AssignSyncOutcomeIds(item.SyncOutcomes, item.Id, null);
            outcomes.AddRange(FlattenOutcomes(item.SyncOutcomes.Where(o => o.ParentSyncOutcome == null && o.ParentSyncOutcomeId == null)));
            outcomeChangeRecords.AddRange(GetOutcomeCsoChanges(item));

            foreach (var candidate in item.MatchCandidates)
            {
                if (candidate.Id == Guid.Empty)
                    candidate.Id = TimeOrderedIds.New();
                candidate.ActivityRunProfileExecutionItemId = item.Id;
            }

            candidates.AddRange(item.MatchCandidates);
            item.MatchCandidates.Clear();

            // Outcome ids exist only now, so the edge's transient outcome reference is resolved here.
            foreach (var edge in item.CausalEdges)
                edge.ResolveTransientReferences(item.Id);
            edges.AddRange(item.CausalEdges);
            item.CausalEdges.Clear();

            if (!includeItemChangeRecords || item.ConnectedSystemObjectChange == null)
                continue;

            item.ConnectedSystemObjectChange.ActivityRunProfileExecutionItemId = item.Id;
            if (itemIdsWrittenWithDeletion == null || !itemIdsWrittenWithDeletion.Contains(item.Id))
                itemChangeRecords.Add(item.ConnectedSystemObjectChange);
        }

        // Ids the production store's writers would assign; the writes below assign none.
        foreach (var change in outcomeChangeRecords.Concat(itemChangeRecords))
            TimeOrderedIds.AssignMissing(change);

        var newChanges = newMetaverseObjectChanges.ToList();
        foreach (var change in newChanges)
            TimeOrderedIds.AssignMissing(change);

        var appends = metaverseObjectChangeAppends.ToList();
        foreach (var append in appends)
        {
            if (append.Id == Guid.Empty)
                throw new InvalidOperationException(
                    "PrepareSynchronisationHistory: each Metaverse Object change appended to must carry the id of the existing change record it extends.");
            TimeOrderedIds.AssignMissingToAttributes(append);
        }

        return new SynchronisationHistoryBatch
        {
            Items = items.ToList(),
            ItemIdsWrittenWithDeletion = itemIdsWrittenWithDeletion ?? new HashSet<Guid>(),
            Outcomes = outcomes,
            OutcomeChangeRecords = outcomeChangeRecords,
            ItemChangeRecords = itemChangeRecords,
            CausalEdges = edges,
            MatchCandidates = candidates,
            MetaverseObjectChanges = newChanges,
            MetaverseObjectChangeAppends = appends,
            CounterDeltas = new Dictionary<ActivityStatCounterKey, long>(),
            Page = page,
            TotalPages = totalPages
        };
    }

    /// <inheritdoc />
    /// <remarks>Recorded as the production store records them, so the write marks the values as they stood here.</remarks>
    public Task FindSynchronisationHistoryReferenceTargetsAsync(SynchronisationHistoryBatch batch)
    {
        batch.RecordConnectedSystemObjectReferencesFound(batch.ConnectedSystemObjectReferenceIds().Where(_csos.ContainsKey).ToHashSet());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Records the batch as this store's earlier writers did: each item stored (an item a deletion stored already is the
    /// same instance, so storing it again is the production writer's update of its row), the change records' values
    /// marked as the production writer marks them (#2690), the edges and candidates recorded, the Metaverse Object
    /// change records stored and the appends added to the records they extend.
    /// </remarks>
    public Task<bool> WriteSynchronisationHistoryAsync(SynchronisationHistoryBatch batch)
    {
        batch.RequireEveryIdAssigned(nameof(WriteSynchronisationHistoryAsync));

        foreach (var item in batch.Items)
            _rpeis[item.Id] = item;

        MarkUnresolvedChangeReferences(batch.OutcomeChangeRecords, batch.ConnectedSystemObjectReferencesFound);

        foreach (var candidate in batch.MatchCandidates)
            _matchCandidates[candidate.Id] = candidate;

        RecordCausalEdges([.. batch.CausalEdges]);
        MarkUnresolvedChangeReferences(batch.ItemChangeRecords, batch.ConnectedSystemObjectReferencesFound);

        foreach (var change in batch.MetaverseObjectChanges)
            _mvoChanges[change.Id] = change;

        foreach (var append in batch.MetaverseObjectChangeAppends)
            AppendAttributeChildrenToExistingMvoChange(append);

        // When SimulateRawSqlPersistence is off (default), false keeps the items on the Activity for simpler test
        // assertions; when on, true releases them after each page, as the production store does.
        return Task.FromResult(SimulateRawSqlPersistence);
    }

    /// <inheritdoc />
    /// <remarks>Never: the store's dictionaries are not safe to use from two threads, so its history is written inline.</remarks>
    public bool SupportsConcurrentHistoryWrites => false;

    /// <inheritdoc />
    /// <remarks>The store holds no transaction.</remarks>
    public bool HasOpenTransaction => false;

    /// <summary>
    /// Records causal edges (#1223) in memory so worker tests can assert what a cascade attributed to what.
    /// </summary>
    /// <remarks>
    /// The retention asymmetry the production path depends on (effect cascades, cause survives) cannot be
    /// modelled here: this store enforces no foreign keys. That behaviour is covered by
    /// <c>CausalEdgePersistenceDatabaseTests</c> against real PostgreSQL, and a test asserting it against this
    /// implementation would prove nothing.
    /// </remarks>
    public Task BulkInsertCausalEdgesAsync(List<CausalEdge> edges)
    {
        RecordCausalEdges(edges);
        return Task.CompletedTask;
    }

    private void RecordCausalEdges(List<CausalEdge> edges)
    {
        foreach (var edge in edges)
        {
            if (edge.Id == Guid.Empty)
                edge.Id = TimeOrderedIds.New();
            _causalEdges[edge.Id] = edge;
        }
    }

    /// <summary>
    /// The causal edges recorded so far, for test assertions.
    /// </summary>
    public IReadOnlyCollection<CausalEdge> CausalEdges => _causalEdges.Values;

    /// <summary>
    /// The ambiguous match candidates recorded so far (#2052), for test assertions.
    /// </summary>
    public IReadOnlyCollection<ActivityRunProfileExecutionItemMatchCandidate> MatchCandidates => _matchCandidates.Values;

    private static void AssignSyncOutcomeIds(
        List<ActivityRunProfileExecutionItemSyncOutcome> outcomes, Guid rpeiId, Guid? parentId)
    {
        // Process only root outcomes from the flat list to avoid visiting children twice
        var roots = parentId == null
            ? outcomes.Where(o => o.ParentSyncOutcome == null && o.ParentSyncOutcomeId == null).ToList()
            : outcomes;

        foreach (var outcome in roots)
        {
            if (outcome.Id == Guid.Empty)
                outcome.Id = TimeOrderedIds.New();
            outcome.ActivityRunProfileExecutionItemId = rpeiId;
            outcome.ParentSyncOutcomeId = parentId;

            if (outcome.Children.Count > 0)
                AssignSyncOutcomeIds(outcome.Children, rpeiId, outcome.Id);
        }
    }

    public Task InsertRpeiRowsAsync(List<ActivityRunProfileExecutionItem> rpeis)
    {
        foreach (var rpei in rpeis)
        {
            if (rpei.ActivityId == Guid.Empty)
                throw new InvalidOperationException(
                    "InsertRpeiRowsAsync: every execution item must carry its Activity's id before its row is written.");
            if (rpei.Id == Guid.Empty)
                rpei.Id = TimeOrderedIds.New();
            _rpeis[rpei.Id] = rpei;
        }

        return Task.CompletedTask;
    }

    public Task BulkUpdateRpeiOutcomesAsync(
        List<ActivityRunProfileExecutionItem> rpeis,
        List<ActivityRunProfileExecutionItemSyncOutcome> newOutcomes)
    {
        foreach (var rpei in rpeis)
        {
            _rpeis[rpei.Id] = rpei;

            // Drain the causal edge buffer, matching the production path (#1223): confirming imports merge
            // their outcomes through here, so an edge written at the export-confirmation seam reaches the
            // store only if this path records it.
            if (rpei.CausalEdges.Count == 0)
                continue;

            foreach (var edge in rpei.CausalEdges)
                edge.ResolveTransientReferences(rpei.Id);

            RecordCausalEdges(rpei.CausalEdges);
            rpei.CausalEdges.Clear();
        }

        return Task.CompletedTask;
    }

    public Task UpdateUnresolvedReferenceReportsAsync(IReadOnlyList<UnresolvedReferenceReport> reports)
    {
        foreach (var report in reports)
        {
            if (!_rpeis.TryGetValue(report.ExecutionItemId, out var rpei))
                continue;

            rpei.UnresolvedReferenceCount = report.UnresolvedReferenceCount;
            if (report.ErrorType == null)
                continue;

            rpei.ErrorType = report.ErrorType;
            rpei.ErrorMessage = report.ErrorMessage;
            rpei.ErrorStackTrace = null;
        }

        return Task.CompletedTask;
    }

    public Task<List<CrossPageMergeRpei>> GetRpeisWithMvoChangeIdsForCrossPageMergeAsync(
        Guid activityId, IReadOnlyCollection<Guid> csoIds)
    {
        if (csoIds.Count == 0)
            return Task.FromResult(new List<CrossPageMergeRpei>());

        var csoIdSet = csoIds as HashSet<Guid> ?? csoIds.ToHashSet();
        var matchingRpeis = _rpeis.Values
            .Where(r => r.ActivityId == activityId
                        && r.ConnectedSystemObjectId.HasValue
                        && csoIdSet.Contains(r.ConnectedSystemObjectId.Value))
            .ToList();

        var rpeiIds = matchingRpeis.Select(r => r.Id).ToHashSet();
        var mvoChangeIdByRpeiId = _mvoChanges.Values
            .Where(c => c.ActivityRunProfileExecutionItemId.HasValue
                        && rpeiIds.Contains(c.ActivityRunProfileExecutionItemId.Value))
            .ToDictionary(c => c.ActivityRunProfileExecutionItemId!.Value, c => c.Id);

        var results = matchingRpeis
            .Select(r => new CrossPageMergeRpei
            {
                Rpei = r,
                ExistingMvoChangeId = mvoChangeIdByRpeiId.TryGetValue(r.Id, out var mvoChangeId)
                    ? mvoChangeId
                    : null
            })
            .ToList();

        return Task.FromResult(results);
    }

    private void AppendAttributeChildrenToExistingMvoChange(MetaverseObjectChange incoming)
    {
        if (!_mvoChanges.TryGetValue(incoming.Id, out var existing))
        {
            throw new InvalidOperationException(
                $"PersistPendingMvoChangesAsync (append): no existing MvoChange with Id {incoming.Id}");
        }

        foreach (var attrChange in incoming.AttributeChanges)
        {
            if (attrChange.Id == Guid.Empty)
                attrChange.Id = TimeOrderedIds.New();
            foreach (var valueChange in attrChange.ValueChanges.Where(vc => vc.Id == Guid.Empty))
                valueChange.Id = TimeOrderedIds.New();
            existing.AttributeChanges.Add(attrChange);
        }
    }

    public void DetachRpeisFromChangeTracker(List<ActivityRunProfileExecutionItem> rpeis)
    {
        // No-op — no EF change tracker in memory
    }

    public Task<ActivityRpeiErrorCounts> GetActivityRpeiErrorCountsAsync(
        Guid activityId)
    {
        var activityRpeis = _rpeis.Values.Where(r => r.ActivityId == activityId).ToList();
        var totalRpeis = activityRpeis.Count;
        var totalWithErrors = activityRpeis.Count(r =>
            r.ErrorType != null && r.ErrorType != ActivityRunProfileExecutionItemErrorType.NotSet);
        var totalUnhandledErrors = activityRpeis.Count(r =>
            r.ErrorType == ActivityRunProfileExecutionItemErrorType.UnhandledError);
        var totalObjectTypeChangeRefusals = activityRpeis.Count(r =>
            r.ErrorType == ActivityRunProfileExecutionItemErrorType.ObjectTypeChanged);
        return Task.FromResult(new ActivityRpeiErrorCounts(totalWithErrors, totalRpeis, totalUnhandledErrors, totalObjectTypeChangeRefusals));
    }

    public virtual Task PersistRpeiCsoChangesAsync(List<ActivityRunProfileExecutionItem> rpeis, bool allowParallelWrite = false)
    {
        // The CSO changes are already in memory on the RPEI objects; only their values' unresolved reference marks are
        // set, as the production writer sets them.
        MarkUnresolvedChangeReferences(rpeis.Where(r => r.ConnectedSystemObjectChange != null).Select(r => r.ConnectedSystemObjectChange!));
        return Task.CompletedTask;
    }

    public Task PersistCsoChangesAsync(List<ConnectedSystemObjectChange> changes, bool allowParallelWrite = false)
    {
        MarkUnresolvedChangeReferences(changes);
        _standaloneCsoChanges.AddRange(changes);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Sets each change value's unresolved reference mark as the PostgreSQL change record writer does on writing it
    /// (#2690): a reference's id counts as written only when the object it refers to is stored, mirroring the writer's
    /// check that the referenced row exists.
    /// </summary>
    private void MarkUnresolvedChangeReferences(IEnumerable<ConnectedSystemObjectChange> changes, IReadOnlySet<Guid>? referencesFound = null)
    {
        foreach (var attributeChange in changes.SelectMany(c => c.AttributeChanges))
        {
            foreach (var valueChange in attributeChange.ValueChanges)
            {
                var referenceIdWritten = valueChange.ReferenceValueId is { } referencedId
                                         && referencedId != Guid.Empty
                                         && (referencesFound?.Contains(referencedId) ?? _csos.ContainsKey(referencedId));
                valueChange.SetUnresolvedReferenceMark(attributeChange.AttributeType, referenceIdWritten);
            }
        }
    }

    /// <summary>
    /// Every change record the store holds: those on the execution items, those on their outcomes (the sync snapshots),
    /// and those written without an execution item.
    /// </summary>
    private IEnumerable<ConnectedSystemObjectChange> GetStoredCsoChanges() =>
        _rpeis.Values
            .SelectMany(rpei => GetOutcomeCsoChanges(rpei).Prepend(rpei.ConnectedSystemObjectChange))
            .Concat(_standaloneCsoChanges)
            .Where(change => change != null)
            .Select(change => change!)
            .Distinct();

    /// <summary>
    /// The change records an execution item's outcomes carry, whether its outcome list holds every outcome or only the
    /// roots of the tree.
    /// </summary>
    private static IEnumerable<ConnectedSystemObjectChange> GetOutcomeCsoChanges(ActivityRunProfileExecutionItem rpei) =>
        FlattenOutcomes(rpei.SyncOutcomes)
            .Select(outcome => outcome.ConnectedSystemObjectChange)
            .Where(change => change != null)
            .Select(change => change!)
            .Distinct();

    private static IEnumerable<ActivityRunProfileExecutionItemSyncOutcome> FlattenOutcomes(IEnumerable<ActivityRunProfileExecutionItemSyncOutcome> outcomes) =>
        outcomes.SelectMany(outcome => FlattenOutcomes(outcome.Children).Prepend(outcome));

    #endregion

    #region Import completeness (#2521)

    public Task<DateTime> MarkImportIncompleteAsync(int connectedSystemId, DateTime startedWritingAt)
    {
        if (!_connectedSystems.TryGetValue(connectedSystemId, out var connectedSystem))
            throw new InvalidOperationException($"MarkImportIncompleteAsync: Connected System {connectedSystemId} was not seeded.");

        connectedSystem.ImportIncompleteSince ??= startedWritingAt;
        return Task.FromResult(connectedSystem.ImportIncompleteSince.Value);
    }

    public Task ClearImportIncompleteAsync(int connectedSystemId)
    {
        if (!_connectedSystems.TryGetValue(connectedSystemId, out var connectedSystem))
            throw new InvalidOperationException($"ClearImportIncompleteAsync: Connected System {connectedSystemId} was not seeded.");

        connectedSystem.ImportIncompleteSince = null;
        return Task.CompletedTask;
    }

    public Task SetLastSyncCompletedAtAsync(int connectedSystemId, DateTime completedAt)
    {
        if (!_connectedSystems.TryGetValue(connectedSystemId, out var connectedSystem))
            throw new InvalidOperationException($"SetLastSyncCompletedAtAsync: Connected System {connectedSystemId} was not seeded.");

        connectedSystem.LastSyncCompletedAt = completedAt;
        return Task.CompletedTask;
    }

    #endregion

    #region Synchronisation Rules and Configuration

    public Task<List<SyncRule>> GetSyncRulesAsync(int connectedSystemId, bool includeDisabled, bool withChangeTracking = false)
    {
        var rules = _syncRules.Values
            .Where(r => r.ConnectedSystemId == connectedSystemId)
            .Where(r => includeDisabled || r.Enabled)
            .OrderBy(r => r.Name)
            .ThenBy(r => r.Id)
            .ToList();
        return Task.FromResult(rules);
    }

    /// <summary>
    /// Number of times <see cref="GetAllSyncRulesAsync"/> has been called. Lets tests prove that a
    /// pre-built export evaluation cache is honoured (no per-flush rule reloads, #1003).
    /// </summary>
    public int GetAllSyncRulesCallCount { get; private set; }

    public Task<List<SyncRule>> GetAllSyncRulesAsync(bool withChangeTracking = false)
    {
        if (FailSyncRuleLoadWith != null)
            throw FailSyncRuleLoadWith;

        GetAllSyncRulesCallCount++;
        return Task.FromResult(_syncRules.Values.ToList());
    }

    /// <summary>
    /// Number of times <see cref="GetSyncRuleNamesByIdsAsync"/> has been called. Lets tests prove that
    /// <c>SyncRuleNameResolverCache</c> makes at most one repository round trip for a batch of unresolved ids,
    /// however many distinct ids or repeat lookups the batch actually contains (#1519 follow-up).
    /// </summary>
    public int GetSyncRuleNamesByIdsCallCount { get; private set; }

    public Task<Dictionary<int, string>> GetSyncRuleNamesByIdsAsync(IReadOnlyCollection<int> syncRuleIds)
    {
        GetSyncRuleNamesByIdsCallCount++;
        var distinctIds = syncRuleIds.Distinct().ToList();
        var names = _syncRules.Values
            .Where(r => distinctIds.Contains(r.Id))
            .ToDictionary(r => r.Id, r => r.Name);
        return Task.FromResult(names);
    }

    public Task<ObjectMatchingRuleMode?> GetObjectMatchingRuleModeAsync(int connectedSystemId)
    {
        return Task.FromResult(_connectedSystems.TryGetValue(connectedSystemId, out var cs) ? cs.ObjectMatchingRuleMode : (ObjectMatchingRuleMode?)null);
    }

    /// <summary>
    /// How many times <see cref="GetSyncRuleIdsWithInitialPasswordEnabledAsync"/> has been called, so a test can prove
    /// the export run reads which rules ask for an Initial Password once per run (#2039, #2895).
    /// </summary>
    public int GetSyncRuleIdsWithInitialPasswordEnabledCallCount { get; private set; }

    /// <summary>
    /// When set, <see cref="GetSyncRuleIdsWithInitialPasswordEnabledAsync"/> throws it, so a test can prove a failed
    /// lookup is contained rather than failing the export batch.
    /// </summary>
    public Exception? FailInitialPasswordRuleLookupWith { get; set; }

    /// <summary>
    /// How many times <see cref="GetMetaverseObjectIdsOwedPasswordAsync"/> has been called, so a test can prove the
    /// confirming import asks only when a page holds a change awaiting an Initial Password (#2039), and the export run
    /// only when a batch holds an Update a password could follow (#2158).
    /// </summary>
    public int GetMetaverseObjectIdsOwedPasswordCallCount { get; private set; }

    /// <summary>
    /// When set, <see cref="GetMetaverseObjectIdsOwedPasswordAsync"/> throws it (after counting the call), so a test can
    /// prove a failed lookup is contained rather than failing the export batch (#2158).
    /// </summary>
    public Exception? FailOwedPasswordLookupWith { get; set; }

    public Task<HashSet<Guid>> GetMetaverseObjectIdsOwedPasswordAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        GetMetaverseObjectIdsOwedPasswordCallCount++;
        if (FailOwedPasswordLookupWith != null)
            throw FailOwedPasswordLookupWith;

        var asked = metaverseObjectIds.ToHashSet();
        var owed = _pendingPasswordChanges.Values
            .Where(c => c.ConnectedSystemId == connectedSystemId
                        && asked.Contains(c.MetaverseObjectId)
                        && c.Status is PendingPasswordChangeStatus.Pending or PendingPasswordChangeStatus.Delivering or PendingPasswordChangeStatus.Parked)
            .Select(c => c.MetaverseObjectId)
            .ToHashSet();
        return Task.FromResult(owed);
    }

    /// <summary>
    /// How many times <see cref="GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync"/> has been called: once per
    /// batch of drift evaluations in a synchronisation, so a test can hold another per-batch lookup to the same count.
    /// </summary>
    public int GetConnectedSystemObjectIdsAwaitingInitialPasswordCallCount { get; private set; }

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        GetConnectedSystemObjectIdsAwaitingInitialPasswordCallCount++;
        if (FailInitialPasswordHoldProbeWith != null)
            throw FailInitialPasswordHoldProbeWith;

        var asked = connectedSystemObjectIds.ToHashSet();
        var held = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.ConnectedSystemObjectId.HasValue
                         && asked.Contains(pe.ConnectedSystemObjectId.Value)
                         && pe.AttributeValueChanges.Any(c => c.AwaitsInitialPassword && c.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation))
            .Select(pe => pe.ConnectedSystemObjectId!.Value)
            .ToHashSet();
        return Task.FromResult(held);
    }

    /// <summary>
    /// How many times <see cref="GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync"/> has been called, so a test
    /// can prove a synchronisation asks only for a Connected System whose Connector declares a settling window (#3210).
    /// </summary>
    public int GetConnectedSystemObjectIdsAwaitingConfirmationSinceCallCount { get; private set; }

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds,
        DateTime exportedAfter)
    {
        GetConnectedSystemObjectIdsAwaitingConfirmationSinceCallCount++;
        var asked = connectedSystemObjectIds.ToHashSet();
        var awaiting = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.ConnectedSystemObjectId.HasValue
                         && asked.Contains(pe.ConnectedSystemObjectId.Value)
                         && pe.AttributeValueChanges.Any(c => c.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation
                                                              && c.LastExportedAt > exportedAfter))
            .Select(pe => pe.ConnectedSystemObjectId!.Value)
            .ToHashSet();
        return Task.FromResult(awaiting);
    }

    /// <summary>
    /// How many times <see cref="GetExportAwaitingConfirmationSummariesAsync"/> has been called, so a test can prove an
    /// import asks once per run.
    /// </summary>
    public int GetExportAwaitingConfirmationSummariesCallCount { get; private set; }

    /// <summary>
    /// How many of those calls asked for the changes awaiting their first judgement too, so a test can prove an import
    /// asks for them only of a Connected System whose Connector declares a settling window (#3224).
    /// </summary>
    public int GetExportAwaitingFirstJudgementSummariesCallCount { get; private set; }

    public Task<List<ExportAwaitingConfirmationSummary>> GetExportAwaitingConfirmationSummariesAsync(int connectedSystemId,
        bool includeChangesAwaitingFirstJudgement, int? partitionId = null)
    {
        GetExportAwaitingConfirmationSummariesCallCount++;
        if (includeChangesAwaitingFirstJudgement)
            GetExportAwaitingFirstJudgementSummariesCallCount++;

        static bool HasJudgeOfItsOwn(PendingExportAttributeValueChange change) => change.AwaitsInitialPassword || change.AwaitsExchange;
        bool AwaitsFirstJudgement(PendingExport pe) => includeChangesAwaitingFirstJudgement
            && pe.AttributeValueChanges.Any(c => c.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation && !HasJudgeOfItsOwn(c));
        static bool FoundNotConfirmed(PendingExport pe) =>
            pe.AttributeValueChanges.Any(c => c.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed && !HasJudgeOfItsOwn(c));

        // Joined to the Connected System Object, as the PostgreSQL query is: a Pending Export whose object is gone has
        // nothing for an import to return or a Connector to read.
        var awaiting = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.ConnectedSystemObjectId.HasValue && _csos.TryGetValue(pe.ConnectedSystemObjectId.Value, out var held)
                         && (!partitionId.HasValue || held.PartitionId == partitionId)
                         && (FoundNotConfirmed(pe) || AwaitsFirstJudgement(pe)))
            .Select(pe =>
            {
                var cso = _csos[pe.ConnectedSystemObjectId!.Value];
                var externalId = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == cso.ExternalIdAttributeId);
                return new ExportAwaitingConfirmationSummary
                {
                    ConnectedSystemObjectId = cso.Id,
                    ObjectTypeId = cso.TypeId,
                    AwaitsFirstJudgement = AwaitsFirstJudgement(pe),
                    ExternalIdStringValue = externalId?.StringValue,
                    ExternalIdIntValue = externalId?.IntValue,
                    ExternalIdLongValue = externalId?.LongValue,
                    ExternalIdDecimalValue = externalId?.DecimalValue,
                    ExternalIdGuidValue = externalId?.GuidValue
                };
            })
            .ToList();
        return Task.FromResult(awaiting);
    }

    public Task<Dictionary<Guid, Guid>> GetMetaverseObjectIdsByConnectedSystemObjectIdAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
        => Task.FromResult(connectedSystemObjectIds
            .Distinct()
            .Where(id => _csos.TryGetValue(id, out var cso) && cso.MetaverseObjectId.HasValue)
            .ToDictionary(id => id, id => _csos[id].MetaverseObjectId!.Value));

    /// <summary>
    /// How many times <see cref="GetConnectedSystemObjectIdsWithExchangeChangeAsync"/> has been called, so a test can
    /// prove the confirming import asks only when a page holds a change awaiting Exchange (#2021).
    /// </summary>
    public int GetConnectedSystemObjectIdsWithExchangeChangeCallCount { get; private set; }

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithExchangeChangeAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        GetConnectedSystemObjectIdsWithExchangeChangeCallCount++;
        // Every status counts, as in the PostgreSQL query: the row is the hold.
        var asked = connectedSystemObjectIds.ToHashSet();
        var queued = _pendingExchangeChanges.Values
            .Where(c => c.ConnectedSystemId == connectedSystemId && c.ConnectedSystemObjectId is { } id && asked.Contains(id))
            .Select(c => c.ConnectedSystemObjectId!.Value)
            .ToHashSet();
        return Task.FromResult(queued);
    }

    public Task<List<PendingExchangeChange>> GetExchangeChangesByActivityAsync(IReadOnlyCollection<Guid> activityIds)
    {
        var asked = activityIds.ToHashSet();
        return Task.FromResult(_pendingExchangeChanges.Values.Where(c => asked.Contains(c.ActivityId)).Select(CopyExchangeChange).ToList());
    }

    public Task<PendingExchangeChange?> GetExchangeChangeForConnectedSystemObjectAsync(Guid connectedSystemObjectId)
    {
        var change = _pendingExchangeChanges.Values.SingleOrDefault(c => c.ConnectedSystemObjectId == connectedSystemObjectId);
        return Task.FromResult(change == null ? null : CopyExchangeChange(change));
    }

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsAwaitingExchangeAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var asked = connectedSystemObjectIds.ToHashSet();
        var held = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.ConnectedSystemObjectId.HasValue
                         && asked.Contains(pe.ConnectedSystemObjectId.Value)
                         && pe.AttributeValueChanges.Any(c => c.AwaitsExchange && c.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation))
            .Select(pe => pe.ConnectedSystemObjectId!.Value)
            .ToHashSet();
        return Task.FromResult(held);
    }

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithReleasedExchangeHoldsAsync(int connectedSystemId)
    {
        var queued = _pendingExchangeChanges.Values
            .Where(c => c.ConnectedSystemObjectId.HasValue)
            .Select(c => c.ConnectedSystemObjectId!.Value)
            .ToHashSet();
        var released = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.ConnectedSystemObjectId.HasValue
                         && !queued.Contains(pe.ConnectedSystemObjectId.Value)
                         && pe.AttributeValueChanges.Any(c => c.AwaitsExchange && c.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation))
            .Select(pe => pe.ConnectedSystemObjectId!.Value)
            .ToHashSet();
        return Task.FromResult(released);
    }

    public Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithQueuedExchangeHoldsAsync(int connectedSystemId)
    {
        var queued = _pendingExchangeChanges.Values
            .Where(c => c.ConnectedSystemObjectId.HasValue)
            .Select(c => c.ConnectedSystemObjectId!.Value)
            .ToHashSet();
        var held = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.ConnectedSystemObjectId.HasValue
                         && queued.Contains(pe.ConnectedSystemObjectId.Value)
                         && pe.AttributeValueChanges.Any(c => c.AwaitsExchange && c.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation))
            .Select(pe => pe.ConnectedSystemObjectId!.Value)
            .ToHashSet();
        return Task.FromResult(held);
    }

    public async Task<AccountEnablementFacts> GetAccountEnablementFactsAsync(int connectedSystemId, Guid pendingPasswordChangeId, Guid connectedSystemObjectId,
        DateTime exportsInFlightSince)
    {
        // The stored row, not a claimed copy: that is the point of reading afresh.
        var holds = (await GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync(connectedSystemId, [connectedSystemObjectId])).Contains(connectedSystemObjectId);
        var marked = _pendingPasswordChanges.TryGetValue(pendingPasswordChangeId, out var stored) && stored.EnabledStateSetByAttributeFlow;
        // Read from the stored instances, which the engine mutates in memory before it persists them: closer to "now"
        // than PostgreSQL's persisted status, so a test interleaving a delivery with an export should assert on the
        // mark rather than on this fact.
        var executing = GetPendingExportsForSystem(connectedSystemId)
            .SingleOrDefault(pe => pe.ConnectedSystemObjectId == connectedSystemObjectId && pe.Status == PendingExportStatus.Executing);
        var stranded = executing?.LastAttemptedAt < exportsInFlightSince;
        var inFlight = executing != null && !stranded;
        return new AccountEnablementFacts(holds, marked, inFlight, stranded ? executing!.Id : null,
            inFlight && executing!.ChangeType == PendingExportChangeType.Create);
    }

    public Task<List<InitialPasswordHoldSummary>> GetInitialPasswordHoldSummariesAsync(int connectedSystemId)
    {
        // Joined to the Connected System Object, as the PostgreSQL query is: a Pending Export whose object is gone has
        // no account for a password to be owed to.
        var held = GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.ConnectedSystemObjectId.HasValue && _csos.ContainsKey(pe.ConnectedSystemObjectId.Value))
            .SelectMany(pe => pe.AttributeValueChanges
                .Where(c => c.AwaitsInitialPassword && c.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation)
                .Select(c => new InitialPasswordHoldSummary
                {
                    AttributeValueChangeId = c.Id,
                    PendingExportId = pe.Id,
                    ConnectedSystemObjectId = pe.ConnectedSystemObjectId!.Value,
                    MetaverseObjectId = _csos[pe.ConnectedSystemObjectId!.Value].MetaverseObjectId
                }))
            .ToList();
        return Task.FromResult(held);
    }

    public Task<HashSet<int>> GetSyncRuleIdsWithInitialPasswordEnabledAsync(IReadOnlyCollection<int> syncRuleIds)
    {
        GetSyncRuleIdsWithInitialPasswordEnabledCallCount++;
        if (FailInitialPasswordRuleLookupWith != null)
            throw FailInitialPasswordRuleLookupWith;

        var enabled = _syncRules.Values
            .Where(r => syncRuleIds.Contains(r.Id) && r.InitialPassword is { Enabled: true })
            .Select(r => r.Id)
            .ToHashSet();
        return Task.FromResult(enabled);
    }

    public Task<List<ConnectedSystemObjectType>> GetObjectTypesAsync(int connectedSystemId)
    {
        var types = _objectTypes.Values
            .Where(t => t.ConnectedSystemId == connectedSystemId)
            .ToList();
        return Task.FromResult(types);
    }

    public Task<Dictionary<int, string>> GetConnectedSystemNamesAsync()
        => Task.FromResult(_connectedSystems.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Name));

    public Task<Dictionary<int, string>> GetConnectorDefinitionNamesAsync(IReadOnlyCollection<int> connectedSystemIds)
        // A seeded Connected System a test gave no Connector Definition has no name to report, and is left out.
        => Task.FromResult(_connectedSystems.Values
            .Where(cs => connectedSystemIds.Contains(cs.Id) && cs.ConnectorDefinition?.Name != null)
            .ToDictionary(cs => cs.Id, cs => cs.ConnectorDefinition.Name));

    /// <summary>
    /// Metaverse Attribute names for causal edge wording (#1223). Seeded by tests via
    /// <see cref="SeedMetaverseAttributeName"/>; empty otherwise, which the seams treat as "no name known"
    /// rather than as an error.
    /// </summary>
    public Task<Dictionary<int, string>> GetMetaverseAttributeNamesAsync()
        => Task.FromResult(new Dictionary<int, string>(_metaverseAttributeNames));

    private readonly Dictionary<int, string> _metaverseAttributeNames = new();

    /// <summary>
    /// Test hook: registers a Metaverse Attribute's name so reference-recall wording can be asserted.
    /// </summary>
    public void SeedMetaverseAttributeName(int attributeId, string name) => _metaverseAttributeNames[attributeId] = name;

    #endregion

    #region Settings

    public Task<int> GetSyncPageSizeAsync()
        => Task.FromResult(_syncPageSize);

    public Task<ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel> GetSyncOutcomeTrackingLevelAsync()
        => Task.FromResult(_syncOutcomeTrackingLevel);

    public Task<bool> GetCsoChangeTrackingEnabledAsync()
        => Task.FromResult(_csoChangeTrackingEnabled);

    public Task<bool> GetMvoChangeTrackingEnabledAsync()
        => Task.FromResult(_mvoChangeTrackingEnabled);

    #endregion

    #region Change Tracker Management

    public void ClearChangeTracker()
    {
        // No-op — no EF change tracker in memory
    }

    public void ClearChangeTrackerRetaining(params object[] retained)
    {
        // No-op: no EF change tracker in memory
    }

    public int GetChangeTrackerEntityCount() => 0; // No EF change tracker in memory

    public void DetachSchemaEntitiesFromTracker()
    {
        // No-op — no EF change tracker in memory
    }

    public virtual void SetAutoDetectChangesEnabled(bool enabled)
    {
        // No-op — no EF change tracker in memory
    }

    #endregion

    #region Connected System Operations

    public Task RefreshAndAutoSelectContainersWithTriadAsync(
        ConnectedSystem connectedSystem,
        IConnector connector,
        IReadOnlyList<string> createdContainerExternalIds,
        ActivityInitiatorType initiatorType,
        Guid? initiatorId,
        string? initiatorName,
        Activity? parentActivity = null)
    {
        // No-op — tests seed their own object types and containers
        return Task.CompletedTask;
    }

    #endregion

    #region MVO Change History

    // Virtual so tests can spy on per-object change record creation; the MVO deletion flush
    // persists its Deleted change records via PersistPendingMvoChangesAsync instead (issue #993).
    public virtual Task CreateMetaverseObjectChangeDirectAsync(MetaverseObjectChange change)
    {
        if (change.Id == Guid.Empty)
            change.Id = TimeOrderedIds.New();
        _mvoChanges[change.Id] = change;
        return Task.CompletedTask;
    }

    public Task PersistPendingMvoChangesAsync(
        List<MetaverseObjectChange> newChanges,
        List<MetaverseObjectChange> attributeAppendsToExistingChanges)
    {
        foreach (var change in newChanges)
        {
            if (change.Id == Guid.Empty)
                change.Id = TimeOrderedIds.New();

            foreach (var attrChange in change.AttributeChanges)
            {
                if (attrChange.Id == Guid.Empty)
                    attrChange.Id = TimeOrderedIds.New();

                foreach (var valueChange in attrChange.ValueChanges)
                {
                    if (valueChange.Id == Guid.Empty)
                        valueChange.Id = TimeOrderedIds.New();
                }
            }

            // Stored by itself, naming its object by id (#2669): a change record is not reachable from the object.
            _mvoChanges[change.Id] = change;
        }

        foreach (var append in attributeAppendsToExistingChanges)
            AppendAttributeChildrenToExistingMvoChange(append);

        return Task.CompletedTask;
    }

    #endregion

    #region Connected System Object — Singular Convenience Methods

    public Task CreateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject)
    {
        ConnectedSystemObject.EnsureWhollyLoaded([connectedSystemObject], nameof(CreateConnectedSystemObjectAsync));
        return CreateConnectedSystemObjectsAsync(new List<ConnectedSystemObject> { connectedSystemObject });
    }

    public virtual Task UpdateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject)
    {
        ConnectedSystemObject.EnsureWhollyLoaded([connectedSystemObject], nameof(UpdateConnectedSystemObjectAsync));
        return UpdateConnectedSystemObjectsAsync(new List<ConnectedSystemObject> { connectedSystemObject });
    }

    public Task UpdateConnectedSystemObjectWithNewAttributeValuesAsync(
        ConnectedSystemObject connectedSystemObject,
        List<ConnectedSystemObjectAttributeValue> newAttributeValues)
    {
        ConnectedSystemObject.EnsureWhollyLoaded([connectedSystemObject], nameof(UpdateConnectedSystemObjectWithNewAttributeValuesAsync));
        return UpdateConnectedSystemObjectsWithNewAttributeValuesAsync(
            new List<(ConnectedSystemObject, List<ConnectedSystemObjectAttributeValue>)>
            {
                (connectedSystemObject, newAttributeValues)
            });
    }

    #endregion

    #region Pending Export — Singular Convenience Methods

    public virtual Task CreatePendingExportAsync(PendingExport pendingExport)
        => CreatePendingExportsAsync(new[] { pendingExport });

    public Task DeletePendingExportAsync(PendingExport pendingExport)
        => DeletePendingExportsAsync(new[] { pendingExport });

    private bool _pendingExportBatchOpen;

    /// <summary>
    /// This fake store enforces no unique index and has no change tracker, so a merge's delete is executed at once
    /// whether or not a batch is open: from a caller's side that is indistinguishable from the production queue, which
    /// hides a queued row from every read. Opening, flushing and abandoning still police the single open batch.
    /// </summary>
    public void BeginPendingExportBatch()
    {
        if (_pendingExportBatchOpen)
            throw new InvalidOperationException("A Pending Export batch is already open.");
        _pendingExportBatchOpen = true;
    }

    public Task DeletePendingExportForMergeAsync(PendingExport pendingExport)
        => DeletePendingExportAsync(pendingExport);

    public Task PrefetchPendingExportsForBatchAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        if (!_pendingExportBatchOpen)
            throw new InvalidOperationException("No Pending Export batch is open.");
        return Task.CompletedTask;
    }

    public Task FlushPendingExportBatchAsync()
    {
        _pendingExportBatchOpen = false;
        return Task.CompletedTask;
    }

    public void AbandonPendingExportBatch() => _pendingExportBatchOpen = false;

    public Task UpdatePendingExportAsync(PendingExport pendingExport)
        => UpdatePendingExportsAsync(new[] { pendingExport });

    /// <summary>
    /// This fake store has no change tracker to fix up (see the lightweight-fetch comment above): appending
    /// is a direct mutation of the seeded <see cref="PendingExport"/>'s own <see cref="PendingExport.AttributeValueChanges"/> list.
    /// </summary>
    public Task AppendAttributeChangesToPendingExportAsync(
        Guid pendingExportId,
        IReadOnlyList<PendingExportAttributeValueChange> changesToAdd,
        IReadOnlyList<Guid> changeIdsToRemove)
    {
        if (!_pendingExports.TryGetValue(pendingExportId, out var pe))
            return Task.CompletedTask;

        if (changeIdsToRemove.Count > 0)
            pe.AttributeValueChanges.RemoveAll(avc => changeIdsToRemove.Contains(avc.Id));

        foreach (var change in changesToAdd)
        {
            change.PendingExportId = pendingExportId;
            pe.AttributeValueChanges.Add(change);
        }

        return Task.CompletedTask;
    }

    public Task<List<PendingExport>> GetUpdatePendingExportsWithQueuedChangesPossiblyWithoutAuthorityAsync(int connectedSystemId, IReadOnlyCollection<int> classMembershipAttributeIds)
    {
        bool IsJoined(PendingExport pe)
        {
            var cso = pe.ConnectedSystemObjectId.HasValue && _csos.TryGetValue(pe.ConnectedSystemObjectId.Value, out var stored)
                ? stored
                : pe.ConnectedSystemObject;
            return cso == null || cso.MetaverseObjectId != null;
        }

        bool PossiblyWithoutAuthority(PendingExport pe, PendingExportAttributeValueChange c) =>
            !IsJoined(pe)
            || !_syncRules.TryGetValue(c.SyncRuleId!.Value, out var rule)
            || !rule.Enabled
            || (!classMembershipAttributeIds.Contains(c.AttributeId)
                && !rule.AttributeFlowRules.Any(m => m.Enabled && (m.TargetConnectedSystemAttributeId ?? m.TargetConnectedSystemAttribute?.Id) == c.AttributeId));

        var result = _pendingExports.Values
            .Where(pe => pe.ConnectedSystemId == connectedSystemId
                      && pe.ChangeType == PendingExportChangeType.Update
                      && pe.Status != PendingExportStatus.Executing
                      && pe.AttributeValueChanges.Any(c =>
                          c.Status is PendingExportAttributeChangeStatus.Pending or PendingExportAttributeChangeStatus.ExportedNotConfirmed
                          && c.SyncRuleId.HasValue
                          && PossiblyWithoutAuthority(pe, c)))
            .ToList();
        return Task.FromResult(result);
    }

    public Task<(int ChangesWithdrawn, int PendingExportsDeleted)> WithdrawPendingExportAttributeChangesAsync(IReadOnlyCollection<Guid> attributeChangeIds)
    {
        var ids = attributeChangeIds.ToHashSet();
        var changesWithdrawn = 0;
        var emptied = new List<PendingExport>();

        foreach (var pe in _pendingExports.Values)
        {
            var removed = pe.AttributeValueChanges.RemoveAll(c => ids.Contains(c.Id));
            if (removed == 0)
                continue;

            changesWithdrawn += removed;
            if (pe.IsEmptyUpdate && pe.Status != PendingExportStatus.Executing)
                emptied.Add(pe);
        }

        foreach (var pe in emptied)
            RemovePe(pe);

        return Task.FromResult((changesWithdrawn, emptied.Count));
    }

    #endregion

    #region Export Evaluation Support

    // Virtual so tests can spy on per-object fetches; the MVO deletion flush must use the
    // set-based GetConnectedSystemObjectsForMvoDeletionAsync instead (issue #993).
    public virtual Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByMetaverseObjectIdAsync(Guid metaverseObjectId)
    {
        var result = new List<ConnectedSystemObject>();
        if (_csosByMvo.TryGetValue(metaverseObjectId, out var csoIds))
        {
            foreach (var csoId in csoIds)
            {
                if (_csos.TryGetValue(csoId, out var cso))
                    result.Add(cso);
            }
        }
        return Task.FromResult(result);
    }

    public virtual async Task<Dictionary<Guid, List<ConnectedSystemObject>>> GetConnectedSystemObjectsByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int excludeConnectedSystemId, int maxValuesPerMetaverseObject)
    {
        var result = new Dictionary<Guid, List<ConnectedSystemObject>>();
        foreach (var metaverseObjectId in metaverseObjectIds.Distinct())
        {
            var joined = (await GetConnectedSystemObjectsByMetaverseObjectIdAsync(metaverseObjectId))
                .Where(cso => cso.ConnectedSystemId != excludeConnectedSystemId)
                .ToList();
            if (joined.Sum(cso => cso.AttributeValues.Count) <= maxValuesPerMetaverseObject)
                result[metaverseObjectId] = joined;
        }
        return result;
    }

    // In-memory objects carry their full attribute value lists; the Postgres implementation's
    // lean include shape (external ID attribute values only) cannot be modelled here (see the
    // EF in-memory caveat in test/CLAUDE.md).
    public virtual Task<Dictionary<Guid, List<ConnectedSystemObject>>> GetConnectedSystemObjectsForMvoDeletionAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        var result = new Dictionary<Guid, List<ConnectedSystemObject>>();
        foreach (var mvoId in metaverseObjectIds.Where(_csosByMvo.ContainsKey))
        {
            var joinedCsos = _csosByMvo[mvoId]
                .Where(_csos.ContainsKey)
                .Select(csoId => _csos[csoId])
                .ToList();

            if (joinedCsos.Count > 0)
                result[mvoId] = joinedCsos;
        }
        return Task.FromResult(result);
    }

    public virtual Task DisconnectConnectedSystemObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        foreach (var cso in connectedSystemObjectIds
            .Where(_csos.ContainsKey)
            .Select(csoId => _csos[csoId]))
        {
            cso.MetaverseObjectId = null;
            cso.MetaverseObject = null;
            cso.ClearJoinRecord();
            BumpRowVersion(cso);
            UpdateMvoIndex(cso);
            ClearCoverageIfUnjoined(cso.Id);
        }
        return Task.CompletedTask;
    }

    public Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByTargetSystemsAsync(
        IEnumerable<int> targetConnectedSystemIds)
    {
        var targetIds = targetConnectedSystemIds.ToHashSet();
        var result = new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>();

        foreach (var cso in _csos.Values)
        {
            if (targetIds.Contains(cso.ConnectedSystemId) && cso.MetaverseObjectId.HasValue)
            {
                var key = (cso.MetaverseObjectId.Value, cso.ConnectedSystemId);
                result.TryAdd(key, cso);
            }
        }

        return Task.FromResult(result);
    }

    public Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(
        IEnumerable<Guid> mvoIds, IEnumerable<int> targetConnectedSystemIds)
    {
        var mvoIdSet = mvoIds.ToHashSet();
        var targetIds = targetConnectedSystemIds.ToHashSet();
        var result = new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>();

        foreach (var cso in _csos.Values)
        {
            if (cso.MetaverseObjectId.HasValue
                && mvoIdSet.Contains(cso.MetaverseObjectId.Value)
                && targetIds.Contains(cso.ConnectedSystemId))
            {
                var key = (cso.MetaverseObjectId.Value, cso.ConnectedSystemId);
                result.TryAdd(key, cso);
            }
        }

        return Task.FromResult(result);
    }

    /// <summary>
    /// Same answers as the SQL implementation (#2832): every value of the objects, except that an attribute a member
    /// question names keeps only the values that could name one of its Metaverse Objects, as a member joined to one, or
    /// unresolved with that object's id as its text, ignoring case.
    /// </summary>
    public Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesForExportEvaluationAsync(
        IReadOnlyCollection<Guid> csoIds, IReadOnlyCollection<ExportEvaluationMemberQuestion> memberQuestions)
    {
        var questions = memberQuestions.ToDictionary(q => (q.ConnectedSystemObjectId, q.AttributeId));
        var ids = csoIds.ToHashSet();
        var result = new List<ConnectedSystemObjectAttributeValue>();

        foreach (var cso in _csos.Values.Where(cso => ids.Contains(cso.Id) && cso.AttributeValues != null))
        {
            foreach (var av in cso.AttributeValues)
            {
                if (questions.TryGetValue((cso.Id, av.AttributeId), out var question) && !CouldNameOneOf(av, question.MetaverseObjectIds))
                    continue;

                // Each value carries its object and its referenced object, as the SQL implementation's includes give them.
                av.ConnectedSystemObject ??= cso;
                if (av.ReferenceValue == null && av.ReferenceValueId is { } referencedObjectId && _csos.TryGetValue(referencedObjectId, out var referencedObject))
                    av.ReferenceValue = referencedObject;
                result.Add(av);
            }
        }

        return Task.FromResult(result);

        bool CouldNameOneOf(ConnectedSystemObjectAttributeValue av, IReadOnlySet<Guid> metaverseObjectIds)
        {
            var referenced = av.ReferenceValue ?? (av.ReferenceValueId is { } referencedId && _csos.TryGetValue(referencedId, out var found) ? found : null);
            if (referenced?.MetaverseObjectId is { } joinedTo && metaverseObjectIds.Contains(joinedTo))
                return true;

            return !av.ReferenceValueId.HasValue && av.UnresolvedReferenceValue != null &&
                   metaverseObjectIds.Any(id => string.Equals(av.UnresolvedReferenceValue, id.ToString(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public Task<List<ConnectedSystemObjectAttributeValue>> GetConnectedSystemObjectAttributeValuesAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<int>? attributeIds)
    {
        var ids = connectedSystemObjectIds.ToHashSet();
        var result = new List<ConnectedSystemObjectAttributeValue>();
        if (attributeIds is { Count: 0 })
            return Task.FromResult(result);

        foreach (var cso in _csos.Values.Where(cso => ids.Contains(cso.Id) && cso.AttributeValues != null))
        {
            // As the database read returns them: scalar copies naming a shell of the object, never the stored instances.
            result.AddRange(cso.AttributeValues
                .Where(av => attributeIds == null || attributeIds.Contains(av.AttributeId))
                .Select(av => new ConnectedSystemObjectAttributeValue
                {
                    Id = av.Id,
                    ConnectedSystemObject = new ConnectedSystemObject { Id = cso.Id },
                    AttributeId = av.AttributeId,
                    StringValue = av.StringValue,
                    IntValue = av.IntValue,
                    LongValue = av.LongValue,
                    DecimalValue = av.DecimalValue,
                    DateTimeValue = av.DateTimeValue,
                    BoolValue = av.BoolValue,
                    GuidValue = av.GuidValue
                }));
        }

        return Task.FromResult(result);
    }

    public Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesByCsoIdsAsync(IEnumerable<Guid> csoIds)
    {
        var ids = csoIds.ToHashSet();
        var result = new List<ConnectedSystemObjectAttributeValue>();

        foreach (var cso in _csos.Values)
        {
            if (ids.Contains(cso.Id) && cso.AttributeValues != null)
            {
                foreach (var av in cso.AttributeValues)
                {
                    av.ConnectedSystemObject ??= cso;
                    result.Add(av);
                }
            }
        }

        return Task.FromResult(result);
    }

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByMetaverseObjectIdAsync(
        Guid metaverseObjectId, int connectedSystemId)
    {
        ConnectedSystemObject? result = null;

        if (_csosByMvo.TryGetValue(metaverseObjectId, out var csoIds))
        {
            foreach (var csoId in csoIds)
            {
                if (_csos.TryGetValue(csoId, out var cso) && cso.ConnectedSystemId == connectedSystemId)
                {
                    result = cso;
                    break;
                }
            }
        }

        return Task.FromResult(result);
    }

    /// <summary>
    /// Every (Metaverse Object, Connected System) <see cref="GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync"/>
    /// has been asked for, in call order, so a test can prove a lookup is not repeated (#2492).
    /// </summary>
    public List<(Guid MetaverseObjectId, int ConnectedSystemId)> ConnectedSystemObjectLookupsByMetaverseObjectId { get; } = [];

    private Dictionary<Guid, ConnectedSystemObject> FindConnectedSystemObjectsByMetaverseObjectIds(
        IEnumerable<Guid> metaverseObjectIds, int connectedSystemId)
    {
        var result = new Dictionary<Guid, ConnectedSystemObject>();

        foreach (var mvoId in metaverseObjectIds)
        {
            ConnectedSystemObjectLookupsByMetaverseObjectId.Add((mvoId, connectedSystemId));
            if (_csosByMvo.TryGetValue(mvoId, out var csoIds))
            {
                foreach (var csoId in csoIds)
                {
                    if (_csos.TryGetValue(csoId, out var cso) && cso.ConnectedSystemId == connectedSystemId)
                    {
                        result.TryAdd(mvoId, cso);
                        break;
                    }
                }
            }
        }

        return result;
    }

    public Task<Dictionary<Guid, string>> GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId)
    {
        // The store's objects carry every value, so the identifier is the model's own rule over the whole object.
        var objects = FindConnectedSystemObjectsByMetaverseObjectIds(metaverseObjectIds, connectedSystemId);
        return Task.FromResult(objects.ToDictionary(pair => pair.Key, pair => pair.Value.NameOrId ?? pair.Value.Id.ToString()));
    }

    /// <summary>
    /// What references to the given Metaverse Objects are written as in a Connected System. Virtual for test-support
    /// subclasses, which simulate an anchor that arrives only once its object has been written.
    /// </summary>
    public virtual Task<Dictionary<Guid, ReferenceAnchorSummary>> GetReferenceAnchorsByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId)
    {
        var result = new Dictionary<Guid, ReferenceAnchorSummary>();
        foreach (var mvoId in metaverseObjectIds)
        {
            if (!_csosByMvo.TryGetValue(mvoId, out var csoIds))
                continue;

            var cso = csoIds
                .Select(csoId => _csos.TryGetValue(csoId, out var candidate) ? candidate : null)
                .FirstOrDefault(candidate => candidate != null && candidate.ConnectedSystemId == connectedSystemId);
            if (cso != null)
                result[mvoId] = ReferenceAnchorSummary.Of(cso);
        }

        return Task.FromResult(result);
    }

    public Task<ConnectedSystemObjectTypeAttribute?> GetAttributeAsync(int id)
    {
        ConnectedSystemObjectTypeAttribute? result = null;

        foreach (var objectType in _objectTypes.Values)
        {
            if (objectType.Attributes != null)
            {
                result = objectType.Attributes.FirstOrDefault(a => a.Id == id);
                if (result != null) break;
            }
        }

        return Task.FromResult(result);
    }

    /// <summary>
    /// How many times <see cref="GetAttributesByIdsAsync"/> has been called, so a test can prove the export run reads the
    /// attribute definitions it records external IDs with once per run, not once per batch (#2895).
    /// </summary>
    public int GetAttributesByIdsCallCount { get; private set; }

    public Task<Dictionary<int, ConnectedSystemObjectTypeAttribute>> GetAttributesByIdsAsync(IEnumerable<int> ids)
    {
        GetAttributesByIdsCallCount++;
        var idSet = ids.ToHashSet();
        var result = new Dictionary<int, ConnectedSystemObjectTypeAttribute>();

        foreach (var objectType in _objectTypes.Values)
        {
            if (objectType.Attributes == null) continue;
            foreach (var attr in objectType.Attributes)
            {
                if (idSet.Contains(attr.Id))
                    result.TryAdd(attr.Id, attr);
            }
        }

        return Task.FromResult(result);
    }

    #endregion

    #region Export Execution Support

    public Task<int> GetExecutableExportCountAsync(int connectedSystemId)
    {
        var count = GetExecutableExportsForSystem(connectedSystemId).Count();
        return Task.FromResult(count);
    }

    /// <summary>
    /// Run Profile Safeguards (#1618): mirrors the Postgres GROUP BY implementation over the same
    /// executable predicate as <see cref="GetExecutableExportCountAsync"/>.
    /// </summary>
    public Task<Dictionary<PendingExportChangeType, int>> GetExecutableExportCountsByChangeTypeAsync(int connectedSystemId)
    {
        var result = GetExecutableExportsForSystem(connectedSystemId)
            .GroupBy(pe => pe.ChangeType)
            .ToDictionary(g => g.Key, g => g.Count());
        return Task.FromResult(result);
    }

    public Task<List<PendingExport>> GetExecutableExportsAsync(int connectedSystemId)
    {
        var result = GetExecutableExportsForSystem(connectedSystemId).ToList();
        return Task.FromResult(result);
    }

    public virtual Task<List<ExecutableExportSummary>> GetExecutableExportBatchSummaryAsync(int connectedSystemId, int take, DateTime? afterCreatedAt, Guid? afterId,
        IReadOnlyCollection<PendingExportChangeType>? excludedChangeTypes = null)
    {
        // Keyset pagination on (CreatedAt, Id), mirroring the Postgres implementation.
        // Guid ordering only needs to be self-consistent within this store; .NET's
        // Guid comparison is used for both the predicate and the ordering.
        var query = GetExecutableExportsForSystem(connectedSystemId);

        // Run Profile Safeguards (#1618): mirrors the Postgres exclusion, so a withheld change type
        // is never returned in a batch, whichever repository the test harness or the worker uses.
        if (excludedChangeTypes is { Count: > 0 })
            query = query.Where(pe => !excludedChangeTypes.Contains(pe.ChangeType));

        if (afterCreatedAt.HasValue && afterId.HasValue)
        {
            var cursorCreatedAt = afterCreatedAt.Value;
            var cursorId = afterId.Value;
            query = query.Where(pe => pe.CreatedAt > cursorCreatedAt
                || (pe.CreatedAt == cursorCreatedAt && pe.Id.CompareTo(cursorId) > 0));
        }

        var result = query
            .OrderBy(pe => pe.CreatedAt)
            .ThenBy(pe => pe.Id)
            .Take(take)
            .Select(ExecutableExportSummary.Of)
            .ToList();
        return Task.FromResult(result);
    }

    /// <summary>
    /// Collects the ids of all remaining executable exports with unresolved references (deferred)
    /// strictly after the given keyset cursor, mirroring the Postgres implementation. Used to
    /// fast-path the export batch-collection loop once a batch is discovered to be made up entirely
    /// of deferred exports (issue #985).
    /// </summary>
    public virtual Task<List<Guid>> GetRemainingDeferredExportIdsAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
    {
        var query = GetExecutableExportsForSystem(connectedSystemId)
            .Where(pe => pe.HasUnresolvedReferences);

        if (afterCreatedAt.HasValue && afterId.HasValue)
        {
            var cursorCreatedAt = afterCreatedAt.Value;
            var cursorId = afterId.Value;
            query = query.Where(pe => pe.CreatedAt > cursorCreatedAt
                || (pe.CreatedAt == cursorCreatedAt && pe.Id.CompareTo(cursorId) > 0));
        }

        var result = query
            .OrderBy(pe => pe.CreatedAt)
            .ThenBy(pe => pe.Id)
            .Select(pe => pe.Id)
            .ToList();
        return Task.FromResult(result);
    }

    /// <summary>
    /// What the deferred pass orders the given exports by (#2905), mirroring the Postgres implementation: each export's
    /// change count, and each export referencing the object of another export among them that supplies that object's
    /// anchor (the object holds none yet, or the export, not being a Create, changes an external ID attribute), with the
    /// Metaverse Objects whose anchor those exports supply (#2605). Virtual for test-support subclasses.
    /// </summary>
    public virtual Task<DeferredExportOrderingSummary> GetDeferredExportOrderingSummaryAsync(int connectedSystemId, IReadOnlyCollection<Guid> pendingExportIds)
    {
        var exports = pendingExportIds
            .Distinct()
            .Select(id => _pendingExports.TryGetValue(id, out var pe) ? pe : null)
            .Where(pe => pe != null && pe.ConnectedSystemId == connectedSystemId)
            .Select(pe => pe!)
            .ToList();

        // The exports of the pass that supply their object's anchor, by the Metaverse Object a reference names.
        var suppliersByMetaverseObject = exports
            .Select(export => (Export: export,
                Object: export.ConnectedSystemObjectId is { } csoId && _csos.TryGetValue(csoId, out var held) ? held : export.ConnectedSystemObject))
            .Where(pair => pair.Object?.MetaverseObjectId != null && SuppliesItsAnchor(pair.Export, pair.Object!))
            .GroupBy(pair => pair.Object!.MetaverseObjectId!.Value, pair => pair.Export.Id)
            .ToDictionary(group => group.Key, group => group.ToList());

        var dependencies = exports
            .SelectMany(export => export.AttributeValueChanges
                .Select(change => Guid.TryParse(change.UnresolvedReferenceValue, out var referenced) ? referenced : (Guid?)null)
                .Where(referenced => referenced.HasValue && suppliersByMetaverseObject.ContainsKey(referenced.Value))
                .SelectMany(referenced => suppliersByMetaverseObject[referenced!.Value])
                .Where(targetId => targetId != export.Id)
                .Distinct()
                .Select(targetId => new DeferredExportDependency(export.Id, targetId)))
            .ToList();

        return Task.FromResult(new DeferredExportOrderingSummary
        {
            ChangeCounts = exports.ToDictionary(export => export.Id, export => export.AttributeValueChanges.Count),
            Dependencies = dependencies,
            AnchorSupplierMetaverseObjectIds = suppliersByMetaverseObject.Keys.ToHashSet()
        });
    }

    /// <summary>
    /// Whether <paramref name="export"/> supplies its object's anchor: the object holds none yet, or the export, not being
    /// a Create, changes an external ID attribute.
    /// </summary>
    private bool SuppliesItsAnchor(PendingExport export, ConnectedSystemObject connectedSystemObject)
    {
        FixupCsoNavigationProperties(connectedSystemObject);
        if (ReferenceAnchorSummary.Of(connectedSystemObject).AnchorValue == null)
            return true;

        return export.ChangeType != PendingExportChangeType.Create
            && export.AttributeValueChanges.Any(change => change.Attribute is { } attribute && (attribute.IsExternalId || attribute.IsSecondaryExternalId));
    }

    /// <summary>
    /// Returns whether any executable exports WITHOUT unresolved references exist strictly after
    /// the given keyset cursor, mirroring the Postgres implementation. Guards the
    /// deferred-collection fast path (issue #985): deferred and executable exports interleave in
    /// (CreatedAt, Id) order, so an all-deferred batch does not prove the rest of the queue is
    /// deferred too.
    /// </summary>
    public virtual Task<bool> AnyExecutableNonDeferredExportsAfterAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
    {
        var query = GetExecutableExportsForSystem(connectedSystemId)
            .Where(pe => !pe.HasUnresolvedReferences);

        if (afterCreatedAt.HasValue && afterId.HasValue)
        {
            var cursorCreatedAt = afterCreatedAt.Value;
            var cursorId = afterId.Value;
            query = query.Where(pe => pe.CreatedAt > cursorCreatedAt
                || (pe.CreatedAt == cursorCreatedAt && pe.Id.CompareTo(cursorId) > 0));
        }

        return Task.FromResult(query.Any());
    }

    /// <summary>
    /// Applies the same eligibility filters as the Postgres ExecutableExportsQuery:
    /// status must be Pending, Exported, or ExportNotConfirmed; exports not yet due for retry or
    /// that have exceeded max retries are excluded; Update exports must have at least one Pending or
    /// ExportedNotConfirmed attribute change; Delete exports that were already Exported are excluded
    /// (awaiting import confirmation, not re-execution).
    /// </summary>
    private IEnumerable<PendingExport> GetExecutableExportsForSystem(int connectedSystemId)
    {
        return GetPendingExportsForSystem(connectedSystemId)
            .Where(pe => pe.Status == PendingExportStatus.Pending
                      || pe.Status == PendingExportStatus.Exported
                      || pe.Status == PendingExportStatus.ExportNotConfirmed)
            // No count or age of failed attempts takes an export out of the queue (#2119)
            // Update exports must have at least one exportable attribute change
            .Where(pe => pe.ChangeType != PendingExportChangeType.Update
                      || pe.ReEnablesAccount
                      || pe.AttributeValueChanges.Any(ac =>
                            ac.Status == PendingExportAttributeChangeStatus.Pending
                         || ac.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed))
            // Create and Delete exports already exported are awaiting import confirmation — do not re-execute
            .Where(pe => !(pe.ChangeType == PendingExportChangeType.Delete
                        && pe.Status == PendingExportStatus.Exported))
            .Where(pe => !(pe.ChangeType == PendingExportChangeType.Create
                        && pe.Status == PendingExportStatus.Exported));
    }

    public Task<DateTime> MarkPendingExportsAsExecutingAsync(IList<PendingExport> pendingExports)
    {
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        foreach (var pe in pendingExports)
        {
            pe.Status = PendingExportStatus.Executing;
            pe.LastAttemptedAt = now;
            StorePendingExport(pe);
        }
        return Task.FromResult(now);
    }

    public Task<IReadOnlySet<Guid>> ReleaseExecutingPendingExportsAsync(IReadOnlyCollection<PendingExportRetryState> states, DateTime markedAt)
    {
        // Only rows still Executing are written, as the database's guarded UPDATE does. This store shares instances with
        // the caller, so a result the caller set in memory and has not persisted reads here as already recorded; the
        // guard's real semantics are proven against PostgreSQL.
        var released = new HashSet<Guid>();
        foreach (var state in states)
        {
            if (!_pendingExports.TryGetValue(state.PendingExportId, out var pe) || pe.Status != PendingExportStatus.Executing || pe.LastAttemptedAt != markedAt)
                continue;

            state.ApplyTo(pe);
            released.Add(pe.Id);
        }
        return Task.FromResult<IReadOnlySet<Guid>>(released);
    }

    /// <summary>
    /// Nothing to remove: this store writes every Pending Export in one step, so none is ever left Incomplete.
    /// </summary>
    public Task<int> RemoveIncompletePendingExportsAsync() => Task.FromResult(0);

    public Task<int> RecoverStrandedExecutingPendingExportsAsync()
    {
        var recovered = 0;
        foreach (var pe in _pendingExports.Values.Where(pe => pe.Status == PendingExportStatus.Executing))
        {
            var somethingAlreadySent = pe.AttributeValueChanges.Any(ac =>
                ac.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation ||
                ac.Status == PendingExportAttributeChangeStatus.ExportedNotConfirmed);

            pe.Status = somethingAlreadySent ? PendingExportStatus.Exported : PendingExportStatus.Pending;
            recovered++;
        }
        return Task.FromResult(recovered);
    }

    /// <summary>
    /// Loads Pending Exports by id, in (CreatedAt, Id) order: the one load export execution uses for a batch, sequential
    /// or parallel, and for a chunk of the deferred pass. Virtual for test-support subclasses: the parallel export batch
    /// path re-loads Pending Exports by ID on a fresh per-batch context, and tests need to simulate that database
    /// isolation (returning last-persisted state rather than live in-memory references), or to see the loads made.
    /// A large group's member attribute is loaded in part, as the database's load does (#2816): see
    /// <see cref="LoadForExport"/>.
    /// </summary>
    public virtual Task<List<PendingExport>> GetPendingExportsByIdsAsync(IReadOnlyCollection<Guid> pendingExportIds)
    {
        var result = pendingExportIds
            .Where(_pendingExports.ContainsKey)
            .Select(id => _pendingExports[id])
            .OrderBy(pe => pe.CreatedAt)
            .ThenBy(pe => pe.Id)
            .ToList();
        return Task.FromResult(LoadForExport(result));
    }

    #endregion

    #region Private Helpers

    private IEnumerable<ConnectedSystemObject> GetCsosForSystem(int connectedSystemId)
    {
        if (!_csosByConnectedSystem.TryGetValue(connectedSystemId, out var ids))
            return Enumerable.Empty<ConnectedSystemObject>();
        return ids.Where(id => _csos.ContainsKey(id)).Select(id =>
        {
            var cso = _csos[id];
            // Lazy fixup: production code may add attribute values with Attribute nav prop
            // but without AttributeId (relying on EF SaveChanges to resolve). Fix on read.
            FixupCsoNavigationProperties(cso);
            if (cso.MetaverseObject != null)
                FixupMvoAttributeValues(cso.MetaverseObject);
            return cso;
        });
    }

    private IEnumerable<PendingExport> GetPendingExportsForSystem(int connectedSystemId)
    {
        if (!_pendingExportsByCs.TryGetValue(connectedSystemId, out var ids))
            return Enumerable.Empty<PendingExport>();
        return ids.Where(id => _pendingExports.ContainsKey(id)).Select(id => _pendingExports[id]);
    }

    private static PagedResultSet<T> BuildPagedResult<T>(List<T> all, int page, int pageSize)
    {
        var results = all.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return new PagedResultSet<T>
        {
            Results = results,
            TotalResults = all.Count,
            CurrentPage = page,
            PageSize = pageSize
        };
    }

    private PagedResultSet<ConnectedSystemObject> WithResolvedReferences(PagedResultSet<ConnectedSystemObject> page)
    {
        ResolveReferences(page.Results);
        return page;
    }

    /// <summary>
    /// What the production page loads give each reference value (<c>PopulateReferenceValuesAsync</c>): the Metaverse
    /// Object, Object Type and creation time of the object it names, as they stand now. Drift detection and attribute flow
    /// read which Metaverse Object a held member stands for from these; without them every held member looks unjoined,
    /// a group looks empty, and its target's first synchronisation adds every member again.
    /// </summary>
    /// <remarks>
    /// Set afresh on every load, as a production load reads them afresh, since the store hands out the same instances
    /// each time and the object named may have joined, left or gone since. A value naming no object is left as it is.
    /// </remarks>
    private void ResolveReferences(IEnumerable<ConnectedSystemObject> csos)
    {
        foreach (var value in csos.Where(cso => cso.AttributeValues != null).SelectMany(cso => cso.AttributeValues))
        {
            var referenceId = value.ReferenceValueId ?? (value.ReferenceValue is { Id: var id } && id != Guid.Empty ? id : null);
            if (referenceId is not { } named)
                continue;

            var referenced = _csos.GetValueOrDefault(named);
            value.ResolvedReferenceMetaverseObjectId = referenced?.MetaverseObjectId;
            value.ResolvedReferenceTypeId = referenced == null ? null : referenced.TypeId != 0 ? referenced.TypeId : referenced.Type?.Id;
            value.ResolvedReferenceCreated = referenced?.Created;
        }
    }

    /// <summary>
    /// Simulates EF Core's automatic FK ↔ navigation property resolution.
    /// Production code may set only FK (TypeId) or only nav prop (Type) — EF resolves
    /// the other side on SaveChanges. InMemoryData must do this explicitly.
    /// Also fixes up AttributeValue FK/nav prop mismatches (AttributeId ↔ Attribute).
    /// </summary>
    private void FixupCsoNavigationProperties(ConnectedSystemObject cso)
    {
        // CSO-level nav props
        if (cso.Type == null && cso.TypeId > 0 && _objectTypes.TryGetValue(cso.TypeId, out var objectType))
            cso.Type = objectType;
        else if (cso.TypeId == 0 && cso.Type != null)
            cso.TypeId = cso.Type.Id; // reverse: nav prop set but FK missing (common in tests)
        if (cso.ConnectedSystem == null && cso.ConnectedSystemId > 0 && _connectedSystems.TryGetValue(cso.ConnectedSystemId, out var cs))
            cso.ConnectedSystem = cs;
        if (cso.MetaverseObject == null && cso.MetaverseObjectId.HasValue && _mvos.TryGetValue(cso.MetaverseObjectId.Value, out var mvo))
            cso.MetaverseObject = mvo;

        // Attribute value FK ↔ nav prop fixup
        foreach (var av in cso.AttributeValues)
        {
            if (av.AttributeId == 0 && av.Attribute != null)
                av.AttributeId = av.Attribute.Id;
            else if (av.Attribute == null && av.AttributeId > 0 && cso.Type != null)
                av.Attribute = cso.Type.Attributes.FirstOrDefault(a => a.Id == av.AttributeId)!;
        }
    }

    /// <summary>
    /// Gives a reference value written by its referenced object's id alone the object, as a database read that includes the
    /// reference gives it: a Full Import resolves a unit's references against what earlier units saved by id (#2521).
    /// </summary>
    private void FixupReferenceNavigations(IEnumerable<ConnectedSystemObjectAttributeValue> values)
    {
        foreach (var av in values.Where(av => av.ReferenceValue == null && av.ReferenceValueId.HasValue && _csos.ContainsKey(av.ReferenceValueId!.Value)))
            av.ReferenceValue = _csos[av.ReferenceValueId!.Value];
    }

    /// <summary>
    /// Fixes up PendingExportAttributeValueChange FK/nav prop mismatches.
    /// Drift detection creates changes with only AttributeId; export evaluation creates with both.
    /// </summary>
    private void FixupPendingExportAttributeChanges(PendingExport pe)
    {
        if (pe.AttributeValueChanges == null || pe.AttributeValueChanges.Count == 0) return;

        // Build attribute lookup from the CSO type (if available)
        ConnectedSystemObjectType? csoType = null;
        if (pe.ConnectedSystemObject?.Type != null)
            csoType = pe.ConnectedSystemObject.Type;
        else if (pe.ConnectedSystemObject?.TypeId > 0 && _objectTypes.TryGetValue(pe.ConnectedSystemObject.TypeId, out var ot))
            csoType = ot;

        foreach (var avc in pe.AttributeValueChanges)
        {
            if (avc.AttributeId == 0 && avc.Attribute != null)
                avc.AttributeId = avc.Attribute.Id;
            else if (avc.Attribute == null && avc.AttributeId > 0 && csoType != null)
                avc.Attribute = csoType.Attributes.FirstOrDefault(a => a.Id == avc.AttributeId)!;
        }
    }

    /// <summary>
    /// Fixes up MVO attribute value FK/nav prop mismatches.
    /// Production code sets Attribute nav prop but not AttributeId; EF resolves on SaveChanges.
    /// Similarly, ReferenceValue nav prop may be set without ReferenceValueId.
    /// </summary>
    private static void FixupMvoAttributeValues(MetaverseObject mvo)
    {
        foreach (var av in mvo.AttributeValues)
        {
            if (av.AttributeId == 0 && av.Attribute != null)
                av.AttributeId = av.Attribute.Id;
            if (av.ReferenceValue != null && av.ReferenceValue.Id != Guid.Empty
                && (!av.ReferenceValueId.HasValue || av.ReferenceValueId == Guid.Empty))
                av.ReferenceValueId = av.ReferenceValue.Id;
        }
    }

    /// <summary>
    /// A CSO anchor value in its lookup-key form, folded by its attribute's case-exact declaration. Mirrors
    /// ConnectedSystemRepository.GetAllCsoImportStateLookupAsync.
    /// </summary>
    private static string? GetExternalIdValueString(ConnectedSystemObject cso, ConnectedSystemObjectAttributeValue? av)
    {
        if (av == null) return null;
        var attribute = av.Attribute ?? cso.Type?.Attributes.FirstOrDefault(a => a.Id == av.AttributeId);
        return CsoLookupKey.ValueKey(av.StringValue, av.IntValue, av.LongValue, av.GuidValue, av.DecimalValue, attribute?.CaseExact ?? false);
    }

    private void AddToCsIndex(ConnectedSystemObject cso)
    {
        if (!_csosByConnectedSystem.TryGetValue(cso.ConnectedSystemId, out var csSet))
        {
            csSet = new HashSet<Guid>();
            _csosByConnectedSystem[cso.ConnectedSystemId] = csSet;
        }
        csSet.Add(cso.Id);

        if (cso.MetaverseObjectId.HasValue)
            AddToMvoIndex(cso.MetaverseObjectId.Value, cso.Id);
    }

    private void AddToMvoIndex(Guid metaverseObjectId, Guid csoId)
    {
        if (!_csosByMvo.TryGetValue(metaverseObjectId, out var mvoSet))
        {
            mvoSet = new HashSet<Guid>();
            _csosByMvo[metaverseObjectId] = mvoSet;
        }
        mvoSet.Add(csoId);
    }

    /// <summary>
    /// Updates the MVO index for a CSO after its MetaverseObjectId has been changed externally.
    /// Call this after manually setting cso.MetaverseObjectId in tests.
    /// </summary>
    public void RefreshCsoMvoIndex(ConnectedSystemObject cso) => UpdateMvoIndex(cso);

    private void UpdateMvoIndex(ConnectedSystemObject cso)
    {
        // Remove from all MVO indexes first
        foreach (var kvp in _csosByMvo)
            kvp.Value.Remove(cso.Id);

        // Re-add if joined
        if (cso.MetaverseObjectId.HasValue)
            AddToMvoIndex(cso.MetaverseObjectId.Value, cso.Id);
    }

    private void RemoveCso(ConnectedSystemObject cso)
    {
        _csos.Remove(cso.Id);
        if (_csosByConnectedSystem.TryGetValue(cso.ConnectedSystemId, out var csSet))
            csSet.Remove(cso.Id);
        foreach (var kvp in _csosByMvo)
            kvp.Value.Remove(cso.Id);

        // The database cascades an Object's export rule coverage rows on its delete; mirror it.
        foreach (var key in _exportRuleCoverages.Keys.Where(key => key.ConnectedSystemObjectId == cso.Id).ToList())
            _exportRuleCoverages.Remove(key);
    }

    private void AddToPeIndex(PendingExport pe)
    {
        if (!_pendingExportsByCs.TryGetValue(pe.ConnectedSystemId, out var csSet))
        {
            csSet = new HashSet<Guid>();
            _pendingExportsByCs[pe.ConnectedSystemId] = csSet;
        }
        csSet.Add(pe.Id);

        if (pe.ConnectedSystemObjectId.HasValue)
            _pendingExportsByCsoId[pe.ConnectedSystemObjectId.Value] = pe.Id;
    }

    private void RemovePe(PendingExport pe)
    {
        _pendingExports.Remove(pe.Id);
        if (_pendingExportsByCs.TryGetValue(pe.ConnectedSystemId, out var csSet))
            csSet.Remove(pe.Id);
        if (pe.ConnectedSystemObjectId.HasValue)
            _pendingExportsByCsoId.Remove(pe.ConnectedSystemObjectId.Value);
    }

    #endregion

    /// <summary>
    /// No transaction to hold in memory (#288 preview backstop); the preview's other defence-in-depth
    /// layers (structural purity, the read-only guard) still apply against this repository.
    /// </summary>
    // The in-memory store has no transaction to hold; its writes land as they are made.
    public Task<ISyncRepositoryTransaction?> BeginTransactionAsync() => Task.FromResult<ISyncRepositoryTransaction?>(null);

    // No transaction, so no savepoint: a step's writes land as they are made, as they always have here.
    public Task<ISyncRepositorySavepoint?> CreateSavepointAsync() => Task.FromResult<ISyncRepositorySavepoint?>(null);

    // Nothing is staged across connections here: every write lands as it is made.
    public Task<int> RemovePendingExportsStagedForTransactionAsync() => Task.FromResult(0);

    public Task<IAsyncDisposable?> BeginRollbackOnlyTransactionAsync()
        => Task.FromResult<IAsyncDisposable?>(null);

    /// <inheritdoc />
    /// <remarks>The store has no change tracker or transaction to keep a walk away from, so the scope is over this
    /// repository and owns nothing.</remarks>
    public ISyncRepositoryScope OpenIsolatedScope() => new SyncRepositoryScope(this);

    #region Password Synchronisation queue (#1119)

    public Task<List<PendingPasswordChange>> QueuePasswordChangesAsync(IEnumerable<PendingPasswordChange> changes)
    {
        var notQueued = new List<PendingPasswordChange>();
        foreach (var change in changes)
        {
            // Coalescing on (Metaverse Object, Connected System), matching the unique index in the real schema.
            // Looked up per iteration rather than snapshotted, so two changes for the same target inside one
            // batch coalesce against each other exactly as ON CONFLICT DO UPDATE does.
            var existing = _pendingPasswordChanges.Values.SingleOrDefault(c =>
                c.MetaverseObjectId == change.MetaverseObjectId && c.ConnectedSystemId == change.ConnectedSystemId);

            if (existing != null)
            {
                // Mirrors the real repository's WHERE (#2160): a propagated change does not replace a first password
                // still owed on a system whose Password Synchronisation is switched off.
                if (existing.KeepsInitialPasswordObligationOver(change) && change.IsPropagated
                    && !IsTakingPasswords(existing.ConnectedSystemId))
                {
                    notQueued.Add(change);
                    continue;
                }

                existing.Supersede(change);
                continue;
            }

            if (change.Id == Guid.Empty)
                change.Id = TimeOrderedIds.New();

            _pendingPasswordChanges[change.Id] = change;
        }

        return Task.FromResult(notQueued);
    }

    public Task<List<ProvisionedPasswordStagingOutcome>> StageProvisionedPasswordChangesAsync(IReadOnlyCollection<PendingPasswordChange> changes)
    {
        if (FailProvisionedPasswordStagingWith != null)
            throw FailProvisionedPasswordStagingWith;

        var outcomes = new List<ProvisionedPasswordStagingOutcome>(changes.Count);

        foreach (var change in changes)
        {
            if (change.Id == Guid.Empty)
                change.Id = TimeOrderedIds.New();

            var requestedId = change.Id;

            // Coalescing on (Metaverse Object, Connected System), matching the unique index in the real schema and the
            // staging statement's decision (#1697, #2160), which this mirrors over the data this repository
            // holds: the Connected Systems seeded with their Password Synchronisation, and the Connected System Objects.
            var existing = _pendingPasswordChanges.Values.SingleOrDefault(c =>
                c.MetaverseObjectId == change.MetaverseObjectId && c.ConnectedSystemId == change.ConnectedSystemId);

            if (existing == null)
            {
                _pendingPasswordChanges[change.Id] = change;
                outcomes.Add(new ProvisionedPasswordStagingOutcome
                {
                    RowId = change.Id,
                    RequestedId = requestedId,
                    Disposition = ProvisionedPasswordStagingDisposition.Inserted
                });
                continue;
            }

            var before = Copy(existing);
            var held = before.IsPropagated && !IsTakingPasswords(before.ConnectedSystemId);
            var accountGone = before.IsExplicit && !IsStillThePersons(before.ConnectedSystemObjectId, before.MetaverseObjectId);
            var givesWay = before.Status is PendingPasswordChangeStatus.Expired or PendingPasswordChangeStatus.Cancelled
                           || IsParkedBeyondCure(before) || held || accountGone || before.IsProvisioned;
            var forAnotherObjectType = before.IsPropagated
                                       && !ReachesPasswordSynchronisationTarget(before.ConnectedSystemId, change.ConnectedSystemObjectId);
            var reaches = (before.IsExplicit && before.ConnectedSystemObjectId == change.ConnectedSystemObjectId)
                          || (before.IsPropagated && !forAnotherObjectType);

            ProvisionedPasswordStagingDisposition disposition;
            if (!givesWay && reaches)
            {
                existing.CarryInitialPassword(change.ConnectedSystemObjectId!.Value, change.SyncRuleId!.Value,
                    change.EnabledStateSetByAttributeFlow, change.ExpiresAt);
                disposition = ProvisionedPasswordStagingDisposition.Coalesced;
            }
            else
            {
                // The row now in the table keeps its own id rather than taking the change's, matching the real
                // repository, so the caller must adopt it for anything it does with the change afterwards.
                existing.Supersede(change);
                disposition = ProvisionedPasswordStagingDisposition.Superseded;
            }

            change.Id = existing.Id;
            outcomes.Add(new ProvisionedPasswordStagingOutcome
            {
                RowId = existing.Id,
                RequestedId = requestedId,
                Disposition = disposition,
                ExistingOrigin = before.Origin,
                ExistingStatus = before.Status,
                ExistingFailureReason = before.FailureReason,
                ExistingTargetMessage = before.TargetMessage,
                ExistingActivityId = before.ActivityId,
                ExistingHeld = held,
                ExistingAccountGone = accountGone,
                ExistingForAnotherObjectType = forAnotherObjectType
            });
        }

        return Task.FromResult(outcomes);
    }

    public Task<List<ExchangeChangeStagingOutcome>> StageExchangeChangesAsync(IReadOnlyCollection<PendingExchangeChange> changes)
    {
        if (FailExchangeChangeStagingWith != null)
            throw FailExchangeChangeStagingWith;

        var outcomes = new List<ExchangeChangeStagingOutcome>(changes.Count);

        foreach (var change in changes)
        {
            if (change.ConnectedSystemObjectId == null)
                throw new ArgumentException($"Exchange change {change.Id} names no Connected System Object; staging is per account.", nameof(changes));

            if (change.Id == Guid.Empty)
                change.Id = TimeOrderedIds.New();

            var requestedId = change.Id;

            // Coalescing on the Connected System Object, matching the unique index in the real schema and the staging
            // statement's decision (#2021), which this mirrors.
            var existing = _pendingExchangeChanges.Values.SingleOrDefault(c => c.ConnectedSystemObjectId == change.ConnectedSystemObjectId);

            if (existing == null)
            {
                _pendingExchangeChanges[change.Id] = change;
                outcomes.Add(new ExchangeChangeStagingOutcome
                {
                    RequestedId = requestedId,
                    RowId = change.Id,
                    Disposition = ExchangeChangeStagingDisposition.Inserted
                });
                continue;
            }

            // The row keeps its own id, matching the real repository, so the caller adopts it.
            change.Id = existing.Id;

            // The same change leaves the row as it is, whatever its status (a Parked row stays parked, a retrying row
            // keeps its backoff, a cancellation or a refusal holds), matching the real staging statement.
            if (existing.IsSameChangeAs(change))
            {
                outcomes.Add(new ExchangeChangeStagingOutcome
                {
                    RequestedId = requestedId,
                    RowId = existing.Id,
                    Disposition = ExchangeChangeStagingDisposition.Unchanged,
                    ExistingStatus = existing.Status
                });
                continue;
            }

            var previousActivityId = existing.ActivityId;
            SupersedeExchangeChange(existing, change);
            outcomes.Add(new ExchangeChangeStagingOutcome
            {
                RequestedId = requestedId,
                RowId = existing.Id,
                Disposition = ExchangeChangeStagingDisposition.Superseded,
                PreviousActivityId = previousActivityId
            });
        }

        return Task.FromResult(outcomes);
    }

    /// <summary>
    /// What a newer declared state does to the row already held for the account: the in-memory twin of the staging
    /// statement's supersede (<c>PendingExchangeChangeBulkColumns.PendingExchangeChangesSupersedeUpdate</c>). The
    /// declared state and where and why it was declared are replaced, the status and failure fields take the offered
    /// change's own (Pending for a deliverable change, Refused and its reason for a refusal), and every trace of earlier
    /// attempts, the claim and the cancellation is cleared, so a deliverable row is due at once and an in-flight
    /// attempt's result lands nowhere.
    /// </summary>
    private static void SupersedeExchangeChange(PendingExchangeChange row, PendingExchangeChange newer)
    {
        row.MetaverseObjectId = newer.MetaverseObjectId;
        row.SyncRuleId = newer.SyncRuleId;
        row.RecipientType = newer.RecipientType;
        row.Alias = newer.Alias;
        row.Database = newer.Database;
        row.PrimarySmtpAddress = newer.PrimarySmtpAddress;
        row.ExternalAddress = newer.ExternalAddress;
        row.DomainController = newer.DomainController;
        row.ActivityId = newer.ActivityId;
        row.CreatedAt = newer.CreatedAt;
        row.Status = newer.Status;
        row.FailureKind = newer.FailureKind;
        row.FailureMessage = newer.FailureMessage;
        row.AttemptCount = 0;
        row.LastAttemptedAt = null;
        row.FirstFailedAt = null;
        row.NextRetryAt = null;
        row.ClaimedAt = null;
        row.ClaimedBy = null;
    }

    // ---- Exchange queue delivery (#2021, Phase 5) ----------------------------------------------------------------
    // Twins of the PostgreSQL delivery statements. Every write is guarded as there: on the row still being Delivering
    // under the writer's claim. A claim hands back copies, so a lane must go back through these methods for the store
    // to see what it did, exactly as it must against PostgreSQL.

    public Task<List<int>> GetConnectedSystemIdsWithDueExchangeChangesAsync(DateTime asOf, TimeSpan claimLease) =>
        Task.FromResult(_pendingExchangeChanges.Values
            .Where(c => ManagesExchangeRecipients(c.ConnectedSystemId) && (c.IsDue(asOf) || c.IsClaimExpired(asOf, claimLease)))
            .Select(c => c.ConnectedSystemId)
            .Distinct()
            .ToList());

    public Task<DeliveryQueueOutlook> GetExchangeQueueDeliveryOutlookAsync(DateTime asOf, TimeSpan claimLease)
    {
        var managed = _pendingExchangeChanges.Values.Where(c => ManagesExchangeRecipients(c.ConnectedSystemId)).ToList();
        var retrying = managed
            .Where(c => c.Status == PendingExchangeChangeStatus.Pending && c.NextRetryAt > asOf)
            .ToList();
        return Task.FromResult(new DeliveryQueueOutlook
        {
            DueCount = managed.Count(c => c.IsDue(asOf) || c.IsClaimExpired(asOf, claimLease)),
            RetryingCount = retrying.Count,
            NextAttemptAt = retrying.Min(c => c.NextRetryAt)
        });
    }

    public Task<List<PendingExchangeChange>> ClaimDueExchangeChangesAsync(int connectedSystemId, string claimedBy, DateTime asOf, TimeSpan lease, int maximum)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(claimedBy);

        var claimed = _pendingExchangeChanges.Values
            .Where(c => c.ConnectedSystemId == connectedSystemId && ManagesExchangeRecipients(connectedSystemId) && (c.IsDue(asOf) || c.IsClaimExpired(asOf, lease)))
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .Take(Math.Max(maximum, 0))
            .ToList();

        foreach (var change in claimed)
            change.Claim(claimedBy, asOf);

        return Task.FromResult(claimed.Select(CopyExchangeChange).ToList());
    }

    public Task<int> ReleaseExchangeChangeClaimsAsync(IEnumerable<Guid> ids, string claimedBy)
    {
        var released = 0;
        foreach (var stored in StoredExchangeChangesClaimedBy(ids, claimedBy))
        {
            stored.ReleaseClaim();
            released++;
        }

        return Task.FromResult(released);
    }

    public Task RecordExchangeChangeAttemptsAsync(IEnumerable<PendingExchangeChange> changes, string claimedBy)
    {
        var byId = changes.ToDictionary(c => c.Id);
        foreach (var stored in StoredExchangeChangesClaimedBy(byId.Keys, claimedBy))
        {
            // The columns of PendingExchangeChangesAttemptUpdate, and only those.
            var attempt = byId[stored.Id];
            stored.Status = attempt.Status;
            stored.FailureKind = attempt.FailureKind;
            stored.FailureMessage = attempt.FailureMessage;
            stored.AttemptCount = attempt.AttemptCount;
            stored.LastAttemptedAt = attempt.LastAttemptedAt;
            stored.FirstFailedAt = attempt.FirstFailedAt;
            stored.NextRetryAt = attempt.NextRetryAt;
            stored.ClaimedAt = attempt.ClaimedAt;
            stored.ClaimedBy = attempt.ClaimedBy;
        }

        return Task.CompletedTask;
    }

    public Task<int> DeleteExchangeChangesAsync(IEnumerable<Guid> ids, string claimedBy)
    {
        var deleting = StoredExchangeChangesClaimedBy(ids, claimedBy).ToList();
        foreach (var stored in deleting)
            _pendingExchangeChanges.Remove(stored.Id);

        return Task.FromResult(deleting.Count);
    }

    public Task<int> DeleteTerminalExchangeChangesAsync(DateTime olderThan, int maxRecords)
    {
        var deleting = _pendingExchangeChanges.Values
            .Where(c => c.Status == PendingExchangeChangeStatus.Parked && (c.LastAttemptedAt ?? c.CreatedAt) < olderThan)
            .OrderBy(c => c.LastAttemptedAt ?? c.CreatedAt)
            .Take(maxRecords)
            .Select(c => c.Id)
            .ToList();
        foreach (var id in deleting)
            _pendingExchangeChanges.Remove(id);

        return Task.FromResult(deleting.Count);
    }

    public Task<RangeResultSet<PendingExchangeChangeHeader>> GetPendingExchangeChangeHeadersAsync(
        PendingExchangeChangeFilter filter,
        int startIndex,
        int count,
        string sortBy,
        bool sortDescending,
        bool includeTotalCount)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var headers = FilterExchangeChangeHeaders(filter);
        IOrderedEnumerable<PendingExchangeChangeHeader> ordered = sortBy?.ToLowerInvariant() switch
        {
            "identity" => sortDescending ? headers.OrderByDescending(h => h.MetaverseObjectDisplayName) : headers.OrderBy(h => h.MetaverseObjectDisplayName),
            "system" => sortDescending ? headers.OrderByDescending(h => h.ConnectedSystemName) : headers.OrderBy(h => h.ConnectedSystemName),
            "attempts" => sortDescending ? headers.OrderByDescending(h => h.AttemptCount) : headers.OrderBy(h => h.AttemptCount),
            "nextattempt" => sortDescending ? headers.OrderByDescending(h => h.NextRetryAt) : headers.OrderBy(h => h.NextRetryAt),
            "lastattempt" => sortDescending ? headers.OrderByDescending(h => h.LastAttemptedAt) : headers.OrderBy(h => h.LastAttemptedAt),
            _ => sortDescending ? headers.OrderByDescending(h => h.CreatedAt) : headers.OrderBy(h => h.CreatedAt)
        };

        var sorted = ordered.ThenBy(h => h.Id).ToList();
        return Task.FromResult(new RangeResultSet<PendingExchangeChangeHeader>
        {
            Results = sorted.Skip(startIndex).Take(count).ToList(),
            TotalResults = includeTotalCount ? sorted.Count : null
        });
    }

    public Task<ExchangeQueueSummary> GetExchangeQueueSummaryAsync(DateTime asOf)
    {
        var headers = FilterExchangeChangeHeaders(new PendingExchangeChangeFilter());
        var due = _pendingExchangeChanges.Values.Count(c => ManagesExchangeRecipients(c.ConnectedSystemId) && c.IsDue(asOf));

        return Task.FromResult(new ExchangeQueueSummary
        {
            QueuedCount = headers.Count(h => h.State == ExchangeChangeState.Queued),
            DeliveringCount = headers.Count(h => h.State == ExchangeChangeState.Delivering),
            RetryingCount = headers.Count(h => h.State == ExchangeChangeState.Retrying),
            ParkedCount = headers.Count(h => h.State == ExchangeChangeState.Parked),
            RefusedCount = headers.Count(h => h.State == ExchangeChangeState.Refused),
            NotMadeCount = headers.Count(h => h.State == ExchangeChangeState.NotMade),
            HeldCount = headers.Count(h => h.State == ExchangeChangeState.Held),
            DueCount = due
        });
    }

    public Task<HashSet<int>> GetConnectedSystemIdsNotManagingExchangeRecipientsAsync(IReadOnlyCollection<int> connectedSystemIds) =>
        Task.FromResult(connectedSystemIds.Where(id => !ManagesExchangeRecipients(id)).ToHashSet());

    public Task<int> CountWaitingExchangeChangesAsync(int connectedSystemId) =>
        Task.FromResult(_pendingExchangeChanges.Values.Count(c => c.ConnectedSystemId == connectedSystemId
            && c.Status is PendingExchangeChangeStatus.Pending or PendingExchangeChangeStatus.Delivering));

    /// <summary>
    /// Whether a Connected System manages Exchange recipients now. One the store does not hold is taken as managing, so
    /// a test that queues changes without registering its system is not silently held.
    /// </summary>
    private bool ManagesExchangeRecipients(int connectedSystemId) =>
        !_connectedSystems.TryGetValue(connectedSystemId, out var system) || system.ManagesExchangeRecipients;

    public Task<List<RetriedExchangeChange>> RetryExchangeChangesAsync(PendingExchangeChangeFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        // Chosen through the list's own filter, as the PostgreSQL twin does, then retried through the row's own transition.
        var retrying = FilterExchangeChangeHeaders(filter)
            .Select(h => (h.ConnectedSystemName, Row: _pendingExchangeChanges[h.Id]))
            .Where(x => PendingExchangeChange.IsRetryable(x.Row.Status, x.Row.LastAttemptedAt, held: !ManagesExchangeRecipients(x.Row.ConnectedSystemId)))
            .ToList();
        foreach (var (_, row) in retrying)
            row.Retry();

        var retried = retrying
            .Select(x => new RetriedExchangeChange
            {
                Id = x.Row.Id,
                ActivityId = x.Row.ActivityId,
                ConnectedSystemId = x.Row.ConnectedSystemId,
                ConnectedSystemName = x.ConnectedSystemName,
                ConnectedSystemObjectId = x.Row.ConnectedSystemObjectId,
                MetaverseObjectId = x.Row.MetaverseObjectId,
                RecipientType = x.Row.RecipientType
            })
            .ToList();

        return Task.FromResult(retried);
    }

    /// <summary>
    /// The queue as list rows, narrowed by <paramref name="filter"/>: the in-memory twin of the PostgreSQL list and of the
    /// narrowing its retry shares.
    /// </summary>
    private List<PendingExchangeChangeHeader> FilterExchangeChangeHeaders(PendingExchangeChangeFilter filter)
    {
        IEnumerable<PendingExchangeChangeHeader> query = _pendingExchangeChanges.Values.Select(c =>
        {
            MetaverseObject? mvo = null;
            if (c.MetaverseObjectId is { } metaverseObjectId)
                _mvos.TryGetValue(metaverseObjectId, out mvo);
            _activities.TryGetValue(c.ActivityId, out var activity);

            return new PendingExchangeChangeHeader
            {
                Id = c.Id,
                ActivityId = c.ActivityId,
                ConnectedSystemId = c.ConnectedSystemId,
                ConnectedSystemName = _connectedSystems.TryGetValue(c.ConnectedSystemId, out var cs) ? cs.Name : string.Empty,
                ConnectedSystemObjectId = c.ConnectedSystemObjectId,
                MetaverseObjectId = c.MetaverseObjectId,
                MetaverseObjectDisplayName = mvo?.CachedDisplayName,
                MetaverseObjectTypePluralName = mvo?.Type?.PluralName,
                RecipientType = c.RecipientType,
                ConnectedSystemManagesExchangeRecipients = ManagesExchangeRecipients(c.ConnectedSystemId),
                Status = c.Status,
                FailureKind = c.FailureKind,
                FailureMessage = c.FailureMessage,
                AttemptCount = c.AttemptCount,
                CreatedAt = c.CreatedAt,
                LastAttemptedAt = c.LastAttemptedAt,
                FirstFailedAt = c.FirstFailedAt,
                NextRetryAt = c.NextRetryAt,
                ChangeActivityStatus = activity?.Status ?? ActivityStatus.CompleteWithError
            };
        });

        if (filter.ConnectedSystemId.HasValue)
        {
            var connectedSystemId = filter.ConnectedSystemId.Value;
            query = query.Where(h => h.ConnectedSystemId == connectedSystemId);
        }

        if (filter.State.HasValue)
        {
            var state = filter.State.Value;
            query = query.Where(h => h.State == state);
        }

        if (filter.FailureKind.HasValue)
        {
            var failureKind = filter.FailureKind.Value;
            query = query.Where(h => h.FailureKind == failureKind);
        }

        if (filter.MetaverseObjectId.HasValue)
        {
            var metaverseObjectId = filter.MetaverseObjectId.Value;
            query = query.Where(h => h.MetaverseObjectId == metaverseObjectId);
        }

        if (filter.ConnectedSystemObjectId.HasValue)
        {
            var connectedSystemObjectId = filter.ConnectedSystemObjectId.Value;
            query = query.Where(h => h.ConnectedSystemObjectId == connectedSystemObjectId);
        }

        if (filter.Ids is { Count: > 0 })
        {
            var ids = filter.Ids.ToList();
            query = query.Where(h => ids.Contains(h.Id));
        }

        if (!string.IsNullOrWhiteSpace(filter.SearchText))
        {
            var search = filter.SearchText.Trim();
            query = query.Where(h =>
                (h.MetaverseObjectDisplayName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                || h.ConnectedSystemName.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        return query.ToList();
    }

    public Task<List<ExchangeDeliveryObject>> GetExchangeDeliveryObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var objects = new List<ExchangeDeliveryObject>();
        foreach (var id in connectedSystemObjectIds)
        {
            if (!_csos.TryGetValue(id, out var cso))
                continue;

            var anchor = cso.AttributeValues.FirstOrDefault(v => v.AttributeId == cso.ExternalIdAttributeId);
            var secondary = cso.SecondaryExternalIdAttributeId is { } secondaryId
                ? cso.AttributeValues.FirstOrDefault(v => v.AttributeId == secondaryId)
                : null;
            var held = _pendingExports.Values
                .Where(pe => pe.ConnectedSystemObjectId == id)
                .SelectMany(pe => pe.AttributeValueChanges)
                .Where(c => c.AwaitsExchange && c.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation)
                .Select(c => new ExchangeHeldChange(c.Attribute.Name, c.ChangeType, c.StringValue))
                .ToList();

            objects.Add(new ExchangeDeliveryObject
            {
                ConnectedSystemObjectId = cso.Id,
                ObjectType = cso.Type?.Name ?? string.Empty,
                ObjectGuid = anchor?.GuidValue,
                DistinguishedName = secondary?.StringValue ?? anchor?.StringValue,
                ImportedValues = cso.AttributeValues
                    .Where(v => v.Attribute is { IsConnectorDefined: true } a && ExchangeRecipientAttributes.All.Contains(a.Name))
                    .GroupBy(v => v.Attribute.Name, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First().StringValue, StringComparer.Ordinal),
                HeldChanges = held
            });
        }

        return Task.FromResult(objects);
    }

    private IEnumerable<PendingExchangeChange> StoredExchangeChangesClaimedBy(IEnumerable<Guid> ids, string claimedBy) =>
        ids.Select(id => _pendingExchangeChanges.GetValueOrDefault(id))
            .Where(c => c is { Status: PendingExchangeChangeStatus.Delivering } && c.ClaimedBy == claimedBy)
            .Select(c => c!)
            .ToList();

    private static PendingExchangeChange CopyExchangeChange(PendingExchangeChange source) => new()
    {
        Id = source.Id,
        ConnectedSystemId = source.ConnectedSystemId,
        ConnectedSystemObjectId = source.ConnectedSystemObjectId,
        MetaverseObjectId = source.MetaverseObjectId,
        SyncRuleId = source.SyncRuleId,
        RecipientType = source.RecipientType,
        Alias = source.Alias,
        Database = source.Database,
        PrimarySmtpAddress = source.PrimarySmtpAddress,
        ExternalAddress = source.ExternalAddress,
        DomainController = source.DomainController,
        Status = source.Status,
        FailureKind = source.FailureKind,
        FailureMessage = source.FailureMessage,
        AttemptCount = source.AttemptCount,
        CreatedAt = source.CreatedAt,
        LastAttemptedAt = source.LastAttemptedAt,
        FirstFailedAt = source.FirstFailedAt,
        NextRetryAt = source.NextRetryAt,
        ClaimedAt = source.ClaimedAt,
        ClaimedBy = source.ClaimedBy,
        ActivityId = source.ActivityId
    };

    public Task<int> MarkOwedInitialPasswordsAsSetByAttributeFlowAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        if (FailInitialPasswordMarkingWith != null)
            throw FailInitialPasswordMarkingWith;

        // Mirrors the PostgreSQL status mark (#2064, #2160): rows owing one of these accounts its first password,
        // whatever their status, not already marked.
        var accounts = connectedSystemObjectIds.ToHashSet();
        var marking = _pendingPasswordChanges.Values
            .Where(c => c.ConnectedSystemId == connectedSystemId
                        && ((c.ProvisionedConnectedSystemObjectId.HasValue && accounts.Contains(c.ProvisionedConnectedSystemObjectId.Value))
                            || (c.IsProvisioned && c.ConnectedSystemObjectId.HasValue && accounts.Contains(c.ConnectedSystemObjectId.Value)))
                        && !c.EnabledStateSetByAttributeFlow)
            .ToList();

        foreach (var change in marking)
            change.EnabledStateSetByAttributeFlow = true;

        return Task.FromResult(marking.Count);
    }

    /// <summary>Whether a seeded Connected System is taking propagated passwords; one not seeded has no configuration.</summary>
    private bool IsTakingPasswords(int connectedSystemId) =>
        _connectedSystems.TryGetValue(connectedSystemId, out var system) && system.PasswordSynchronisation is { Enabled: true };

    /// <summary>Whether the named Connected System Object exists and still belongs to the person.</summary>
    private bool IsStillThePersons(Guid? connectedSystemObjectId, Guid metaverseObjectId) =>
        connectedSystemObjectId is { } id && _csos.TryGetValue(id, out var cso) && cso.MetaverseObjectId == metaverseObjectId;

    /// <summary>Whether the account just provisioned is of the Object Type the system's Password Synchronisation targets.</summary>
    private bool ReachesPasswordSynchronisationTarget(int connectedSystemId, Guid? connectedSystemObjectId) =>
        _connectedSystems.TryGetValue(connectedSystemId, out var system)
        && system.PasswordSynchronisation is { } configuration
        && connectedSystemObjectId is { } id && _csos.TryGetValue(id, out var cso)
        && cso.TypeId == configuration.TargetObjectTypeId;

    /// <summary>
    /// Whether a row is parked for a reason no attempt with the new account can cure: anything but a missing account or
    /// an unreachable target.
    /// </summary>
    private static bool IsParkedBeyondCure(PendingPasswordChange row) =>
        row.Status == PendingPasswordChangeStatus.Parked
        && row.FailureReason is not (PasswordSetFailureReason.TargetObjectNotFound or PasswordSetFailureReason.Transient);

    public Task CreateActivitiesAsync(IReadOnlyCollection<Activity> activities)
    {
        if (FailActivityCreationWith != null)
            throw FailActivityCreationWith;

        foreach (var activity in activities)
            _activities[activity.Id] = activity;

        return Task.CompletedTask;
    }

    public Task<List<PendingPasswordChange>> GetDuePasswordChangesAsync(int connectedSystemId, DateTime asOf, int maximum)
    {
        var due = _pendingPasswordChanges.Values
            .Where(c => c.ConnectedSystemId == connectedSystemId && c.IsDue(asOf))
            .OrderBy(c => c.CreatedAt)
            .Take(maximum)
            .ToList();

        return Task.FromResult(due);
    }

    public Task<List<int>> GetConnectedSystemIdsWithDuePasswordChangesAsync(DateTime asOf, TimeSpan claimLease)
    {
        // Deliberately without the real implementation's "and the system is enabled" condition: this fake holds
        // password changes and no Connected System configuration, so it has nothing to answer that from. The
        // condition is what stops the service running a lane for a switched-off system for ever, and it is
        // covered against real PostgreSQL in PasswordDeliveryReadsDatabaseTests rather than here.
        var systems = _pendingPasswordChanges.Values
            .Where(c => c.IsDue(asOf) || c.IsClaimExpired(asOf, claimLease))
            .Select(c => c.ConnectedSystemId)
            .Distinct()
            .ToList();

        return Task.FromResult(systems);
    }

    public Task<List<PendingPasswordChange>> ClaimDuePasswordChangesAsync(int connectedSystemId, string claimedBy, DateTime asOf, TimeSpan lease, int maximum, bool excludePropagated)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(claimedBy);

        // The claim is applied to the stored row and a copy handed back, mirroring the real repository, which
        // returns rows materialised from the statement rather than tracked entities. A lane mutating what it was
        // handed must therefore go back through RecordPasswordChangeAttemptsAsync for the store to see it, exactly
        // as it must against PostgreSQL.
        var claimed = _pendingPasswordChanges.Values
            .Where(c => c.ConnectedSystemId == connectedSystemId && (c.IsDue(asOf) || c.IsClaimExpired(asOf, lease)))
            .Where(c => !excludePropagated || !c.IsHeldWhilePasswordSynchronisationIsOff)
            .OrderBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .Take(maximum)
            .ToList();

        foreach (var change in claimed)
        {
            change.Claim(claimedBy, asOf);
            _claimedPasswordChangeIds.Add(change.Id);
        }

        return Task.FromResult(claimed.Select(Copy).ToList());
    }

    public Task<int> ReleasePasswordChangeClaimsAsync(IEnumerable<Guid> ids)
    {
        var released = 0;
        foreach (var id in ids)
        {
            _claimedPasswordChangeIds.Remove(id);
            if (!_pendingPasswordChanges.TryGetValue(id, out var stored) || stored.Status != PendingPasswordChangeStatus.Delivering)
                continue;

            stored.ReleaseClaim();
            released++;
        }

        return Task.FromResult(released);
    }

    public Task<DeliveryQueueOutlook> GetPasswordQueueDeliveryOutlookAsync(DateTime asOf, TimeSpan claimLease)
    {
        // As with the due-systems read above, this fake has no Connected System configuration to restrict to
        // enabled systems by; every queued change counts.
        var changes = _pendingPasswordChanges.Values.ToList();
        var retrying = changes.Where(c => c.Status == PendingPasswordChangeStatus.Pending && c.NextRetryAt > asOf).ToList();

        return Task.FromResult(new DeliveryQueueOutlook
        {
            DueCount = changes.Count(c => c.IsDue(asOf) || c.IsClaimExpired(asOf, claimLease)),
            RetryingCount = retrying.Count,
            NextAttemptAt = retrying.Count == 0 ? null : retrying.Min(c => c.NextRetryAt)
        });
    }

    public Task<List<PendingPasswordChange>> GetPasswordChangesByActivityAsync(Guid activityId)
    {
        var changes = _pendingPasswordChanges.Values
            .Where(c => c.ActivityId == activityId)
            .OrderBy(c => c.ConnectedSystemId)
            .Select(Copy)
            .ToList();

        return Task.FromResult(changes);
    }

    public Task RecordPasswordChangeAttemptsAsync(IEnumerable<PendingPasswordChange> changes)
    {
        foreach (var change in changes.Where(c => _pendingPasswordChanges.ContainsKey(c.Id)))
        {
            var stored = _pendingPasswordChanges[change.Id];

            // The real write is guarded on the row still being Delivering (a cancellation or a newer password
            // that arrived mid-attempt keeps its outcome). The fake honours the guard only for rows that were
            // claimed: fixtures that never claim use this write to arrange a row's state directly, and those
            // rows were never anybody's to take away.
            var wasClaimed = _claimedPasswordChangeIds.Remove(change.Id);
            if (wasClaimed && stored.Status != PendingPasswordChangeStatus.Delivering)
                continue;

            stored.ConnectedSystemObjectId = change.ConnectedSystemObjectId;
            stored.Status = change.Status;
            stored.FailureReason = change.FailureReason;
            stored.TargetMessage = change.TargetMessage;
            stored.AttemptCount = change.AttemptCount;
            stored.NextRetryAt = change.NextRetryAt;
            stored.LastAttemptedAt = change.LastAttemptedAt;
            stored.ClaimedAt = change.ClaimedAt;
            stored.ClaimedBy = change.ClaimedBy;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// A detached copy of a stored row, so a caller cannot mutate the store by mutating what it was handed. The
    /// PostgreSQL repository's reads are all no-tracking, and a fake that handed out live references would let a
    /// lane pass tests it fails against the real database.
    /// </summary>
    private static PendingPasswordChange Copy(PendingPasswordChange source) => new()
    {
        Id = source.Id,
        MetaverseObjectId = source.MetaverseObjectId,
        ConnectedSystemId = source.ConnectedSystemId,
        ConnectedSystemObjectId = source.ConnectedSystemObjectId,
        EncryptedPassword = source.EncryptedPassword,
        ExpiryBehaviour = source.ExpiryBehaviour,
        Status = source.Status,
        FailureReason = source.FailureReason,
        TargetMessage = source.TargetMessage,
        AttemptCount = source.AttemptCount,
        NextRetryAt = source.NextRetryAt,
        CreatedAt = source.CreatedAt,
        LastAttemptedAt = source.LastAttemptedAt,
        ExpiresAt = source.ExpiresAt,
        ActivityId = source.ActivityId,
        CancelledAt = source.CancelledAt,
        CancelledById = source.CancelledById,
        CancelledByName = source.CancelledByName,
        ClaimedAt = source.ClaimedAt,
        ClaimedBy = source.ClaimedBy,
        Origin = source.Origin,
        EnableAccount = source.EnableAccount,
        SyncRuleId = source.SyncRuleId,
        EnabledStateSetByAttributeFlow = source.EnabledStateSetByAttributeFlow,
        ProvisionedConnectedSystemObjectId = source.ProvisionedConnectedSystemObjectId
    };

    public Task DeletePasswordChangesAsync(IEnumerable<Guid> ids)
    {
        // Guarded on status (#1697, decision D9), mirroring the Postgres repository: a row superseded or
        // retried mid-flight is Pending again and carries newer work, so the older delivery's success must not
        // delete it out from under the retry. A Cancelled row whose password nevertheless landed is still
        // removed.
        foreach (var id in ids)
        {
            if (_pendingPasswordChanges.TryGetValue(id, out var stored)
                && stored.Status != PendingPasswordChangeStatus.Delivering
                && stored.Status != PendingPasswordChangeStatus.Cancelled)
                continue;

            _pendingPasswordChanges.Remove(id);
            _claimedPasswordChangeIds.Remove(id);
        }

        return Task.CompletedTask;
    }

    public Task<int> ExpirePasswordChangesAsync(int connectedSystemId, DateTime asOf, bool excludePropagated)
    {
        var expiring = _pendingPasswordChanges.Values
            .Where(c => c.ConnectedSystemId == connectedSystemId && c.HasExpired(asOf))
            .Where(c => !excludePropagated || !c.IsHeldWhilePasswordSynchronisationIsOff)
            .ToList();

        foreach (var change in expiring)
            change.Expire();

        return Task.FromResult(expiring.Count);
    }

    public Task<int> ReleasePasswordChangesForDeliveryAsync(int connectedSystemId)
    {
        var releasing = _pendingPasswordChanges.Values
            .Where(c => c.ConnectedSystemId == connectedSystemId && c.Status == PendingPasswordChangeStatus.Parked)
            .ToList();

        foreach (var change in releasing)
            change.Retry();

        return Task.FromResult(releasing.Count);
    }

    public Task<int> ReleaseParkedProvisionedPasswordChangesAsync(int syncRuleId)
    {
        var releasing = _pendingPasswordChanges.Values
            .Where(c => c.SyncRuleId == syncRuleId
                        && c.Origin == PendingPasswordChangeOrigin.Provisioned
                        && c.Status == PendingPasswordChangeStatus.Parked)
            .ToList();

        foreach (var change in releasing)
            change.Retry();

        return Task.FromResult(releasing.Count);
    }

    public Task<Dictionary<int, PasswordQueueAttention>> GetPasswordQueueAttentionAsync(IReadOnlyCollection<int> connectedSystemIds)
    {
        var attention = _pendingPasswordChanges.Values
            .Where(c => connectedSystemIds.Contains(c.ConnectedSystemId)
                        && c.Status is PendingPasswordChangeStatus.Parked or PendingPasswordChangeStatus.Expired)
            .GroupBy(c => c.ConnectedSystemId)
            .ToDictionary(g => g.Key, g => new PasswordQueueAttention
            {
                ParkedCount = g.Count(c => c.Status == PendingPasswordChangeStatus.Parked),
                ExpiredCount = g.Count(c => c.Status == PendingPasswordChangeStatus.Expired)
            });

        return Task.FromResult(attention);
    }

    public Task<Dictionary<int, InitialPasswordAttention>> GetProvisionedPasswordAttentionBySyncRuleAsync(IReadOnlyCollection<int> syncRuleIds)
    {
        var attention = _pendingPasswordChanges.Values
            .Where(c => c.Origin == PendingPasswordChangeOrigin.Provisioned
                        && c.SyncRuleId.HasValue && syncRuleIds.Contains(c.SyncRuleId.Value))
            .GroupBy(c => c.SyncRuleId!.Value)
            .Select(g => new { SyncRuleId = g.Key, Attention = SummarisePasswordChangeAttention(g) })
            .Where(x => x.Attention.NeedsAttention)
            .ToDictionary(x => x.SyncRuleId, x => x.Attention);

        return Task.FromResult(attention);
    }

    public Task<List<InitialPasswordRejection>> GetParkedProvisionedPasswordReasonsAsync(int syncRuleId)
    {
        var reasons = _pendingPasswordChanges.Values
            .Where(c => c.SyncRuleId == syncRuleId
                        && c.Origin == PendingPasswordChangeOrigin.Provisioned
                        && c.Status == PendingPasswordChangeStatus.Parked)
            .GroupBy(c => c.TargetMessage)
            .Select(g => new InitialPasswordRejection
            {
                TargetMessage = g.Key,
                FailureReason = g.Select(c => c.FailureReason).FirstOrDefault(r => r.HasValue),
                AccountCount = g.Count(),
                FirstSeenAt = g.Min(c => c.LastAttemptedAt)
            })
            .OrderByDescending(r => r.AccountCount)
            .ToList();

        return Task.FromResult(reasons);
    }

    private static InitialPasswordAttention SummarisePasswordChangeAttention(IEnumerable<PendingPasswordChange> records)
    {
        var byStatus = records.ToLookup(c => c.Status);
        return new InitialPasswordAttention
        {
            ParkedCount = byStatus[PendingPasswordChangeStatus.Parked].Count(),
            ExpiredCount = byStatus[PendingPasswordChangeStatus.Expired].Count()
        };
    }

    public Task<RangeResultSet<PendingPasswordChangeHeader>> GetPendingPasswordChangeHeadersAsync(
        PendingPasswordChangeFilter filter,
        int startIndex,
        int count,
        string sortBy,
        bool sortDescending,
        bool includeTotalCount)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var headers = FilterPasswordChanges(filter)
            .Select(c =>
            {
                // Looked up once and held, rather than reusing an out variable from one initialiser inside
                // another: that reads as though the second initialiser has its own lookup, and is only correct
                // because member initialisers happen to evaluate in source order.
                _mvos.TryGetValue(c.MetaverseObjectId, out var mvo);

                return new PendingPasswordChangeHeader
                {
                    Id = c.Id,
                    MetaverseObjectId = c.MetaverseObjectId,
                    MetaverseObjectDisplayName = mvo?.CachedDisplayName,
                    MetaverseObjectTypePluralName = mvo?.Type?.PluralName,
                    ConnectedSystemId = c.ConnectedSystemId,
                    ConnectedSystemName = _connectedSystems.TryGetValue(c.ConnectedSystemId, out var cs) ? cs.Name : string.Empty,
                    Origin = c.Origin,
                    SyncRuleId = c.SyncRuleId,
                    ProvisionedConnectedSystemObjectId = c.ProvisionedConnectedSystemObjectId,
                    Status = c.Status,
                    FailureReason = c.FailureReason,
                    TargetMessage = c.TargetMessage,
                    AttemptCount = c.AttemptCount,
                    NextRetryAt = c.NextRetryAt,
                    CreatedAt = c.CreatedAt,
                    LastAttemptedAt = c.LastAttemptedAt,
                    ExpiresAt = c.ExpiresAt,
                    CancelledAt = c.CancelledAt,
                    CancelledByName = c.CancelledByName
                };
            })
            .ToList();

        // The search is applied by FilterPasswordChanges, which retry and cancel share, so all three narrow alike.

        IOrderedEnumerable<PendingPasswordChangeHeader> ordered = sortBy?.ToLowerInvariant() switch
        {
            "identity" => sortDescending
                ? headers.OrderByDescending(h => h.MetaverseObjectDisplayName)
                : headers.OrderBy(h => h.MetaverseObjectDisplayName),
            "system" => sortDescending
                ? headers.OrderByDescending(h => h.ConnectedSystemName)
                : headers.OrderBy(h => h.ConnectedSystemName),
            "status" => sortDescending
                ? headers.OrderByDescending(h => h.Status)
                : headers.OrderBy(h => h.Status),
            "attempts" => sortDescending
                ? headers.OrderByDescending(h => h.AttemptCount)
                : headers.OrderBy(h => h.AttemptCount),
            "nextattempt" => sortDescending
                ? headers.OrderByDescending(h => h.NextRetryAt)
                : headers.OrderBy(h => h.NextRetryAt),
            "expires" => sortDescending
                ? headers.OrderByDescending(h => h.ExpiresAt)
                : headers.OrderBy(h => h.ExpiresAt),
            _ => sortDescending
                ? headers.OrderByDescending(h => h.CreatedAt)
                : headers.OrderBy(h => h.CreatedAt)
        };

        var sorted = ordered.ThenBy(h => h.Id).ToList();

        return Task.FromResult(new RangeResultSet<PendingPasswordChangeHeader>
        {
            Results = sorted.Skip(startIndex).Take(count).ToList(),
            TotalResults = includeTotalCount ? sorted.Count : null
        });
    }

    public Task<PasswordQueueSummary> GetPasswordQueueSummaryAsync(DateTime asOf)
    {
        var changes = _pendingPasswordChanges.Values.ToList();

        return Task.FromResult(new PasswordQueueSummary
        {
            WaitingCount = changes.Count(c => c.Status is PendingPasswordChangeStatus.Pending or PendingPasswordChangeStatus.Delivering),
            DueCount = changes.Count(c => c.IsDue(asOf)),
            ParkedCount = changes.Count(c => c.Status == PendingPasswordChangeStatus.Parked),
            ExpiredCount = changes.Count(c => c.Status == PendingPasswordChangeStatus.Expired),
            CancelledCount = changes.Count(c => c.Status == PendingPasswordChangeStatus.Cancelled)
        });
    }

    public Task<int> RetryPasswordChangesAsync(PendingPasswordChangeFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var retrying = FilterPasswordChanges(filter)
            .Where(c => c.Status is not (PendingPasswordChangeStatus.Expired or PendingPasswordChangeStatus.Delivering))
            .ToList();

        foreach (var change in retrying)
            change.Retry();

        return Task.FromResult(retrying.Count);
    }

    public Task<int> CancelPasswordChangesAsync(
        PendingPasswordChangeFilter filter,
        Guid? cancelledById,
        string? cancelledByName,
        DateTime asOf)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var cancelling = FilterPasswordChanges(filter)
            .Where(c => c.Status is PendingPasswordChangeStatus.Pending or PendingPasswordChangeStatus.Parked or PendingPasswordChangeStatus.Delivering)
            .ToList();

        foreach (var change in cancelling)
            change.Cancel(cancelledById, cancelledByName, asOf);

        return Task.FromResult(cancelling.Count);
    }

    /// <summary>
    /// The in-memory twin of the PostgreSQL filter, shared by the list, retry and cancel paths so all three
    /// narrow identically.
    /// </summary>
    private List<PendingPasswordChange> FilterPasswordChanges(PendingPasswordChangeFilter filter)
    {
        IEnumerable<PendingPasswordChange> query = _pendingPasswordChanges.Values;

        // Each criterion is captured into a local before the predicate closes over it, exactly as the PostgreSQL
        // twin does. Closing over the filter itself re-reads the property on every element and leaves a nullable
        // dereference in the lambda; matching the twin line for line is also what keeps "narrow identically"
        // true of the code rather than only of the comment.
        if (filter.ConnectedSystemId.HasValue)
        {
            var connectedSystemId = filter.ConnectedSystemId.Value;
            query = query.Where(c => c.ConnectedSystemId == connectedSystemId);
        }

        if (filter.Status.HasValue)
        {
            // Pending covers Delivering, as the PostgreSQL twin's ApplyChangeFilter explains (#1635).
            var status = filter.Status.Value;
            query = status == PendingPasswordChangeStatus.Pending
                ? query.Where(c => c.Status is PendingPasswordChangeStatus.Pending or PendingPasswordChangeStatus.Delivering)
                : query.Where(c => c.Status == status);
        }

        if (filter.FailureReason.HasValue)
        {
            var reason = filter.FailureReason.Value;
            query = query.Where(c => c.FailureReason == reason);
        }

        if (filter.MetaverseObjectId.HasValue)
        {
            var metaverseObjectId = filter.MetaverseObjectId.Value;
            query = query.Where(c => c.MetaverseObjectId == metaverseObjectId);
        }

        if (filter.Ids is { Count: > 0 })
        {
            var ids = filter.Ids.ToList();
            query = query.Where(c => ids.Contains(c.Id));
        }

        // The same search the list applies, so retry and cancel act on the changes shown and no others (#2725).
        if (!string.IsNullOrWhiteSpace(filter.SearchText))
        {
            var search = filter.SearchText.Trim();
            query = query.Where(c =>
                (_mvos.TryGetValue(c.MetaverseObjectId, out var mvo) ? mvo.CachedDisplayName ?? string.Empty : string.Empty)
                    .Contains(search, StringComparison.OrdinalIgnoreCase)
                || (_connectedSystems.TryGetValue(c.ConnectedSystemId, out var cs) ? cs.Name : string.Empty)
                    .Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        return query.ToList();
    }

    public Task<int> DeleteTerminalPasswordChangesAsync(DateTime olderThan, int maxRecords)
    {
        var removing = _pendingPasswordChanges.Values
            .Where(c => c.Status is PendingPasswordChangeStatus.Parked or PendingPasswordChangeStatus.Expired or PendingPasswordChangeStatus.Cancelled
                        && (c.LastAttemptedAt ?? c.CreatedAt) < olderThan)
            .OrderBy(c => c.LastAttemptedAt ?? c.CreatedAt)
            .Take(maxRecords)
            .Select(c => c.Id)
            .ToList();

        foreach (var id in removing)
            _pendingPasswordChanges.Remove(id);

        return Task.FromResult(removing.Count);
    }

    #endregion

    #region Generated Values (#242)

    /// <inheritdoc />
    public Task<HashSet<string>> GetMetaverseAttributeValuesInUseAsync(int metaverseAttributeId, IReadOnlyCollection<string> normalisedValues, Guid? excludingMetaverseObjectId)
    {
        if (normalisedValues.Count == 0)
            return Task.FromResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var wanted = new HashSet<string>(normalisedValues, StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mvo in _mvos.Values)
        {
            if (excludingMetaverseObjectId.HasValue && mvo.Id == excludingMetaverseObjectId.Value)
                continue;

            foreach (var av in mvo.AttributeValues)
            {
                if (av.AttributeId != metaverseAttributeId || av.StringValue == null)
                    continue;
                if (wanted.Contains(av.StringValue))
                    taken.Add(av.StringValue);
            }
        }

        return Task.FromResult(taken);
    }

    /// <inheritdoc />
    public Task<HashSet<string>> GetConnectedSystemAttributeValuesInUseAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues, Guid? excludingConnectedSystemObjectId)
    {
        if (normalisedValues.Count == 0)
            return Task.FromResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var wanted = new HashSet<string>(normalisedValues, StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cso in _csos.Values)
        {
            if (excludingConnectedSystemObjectId.HasValue && cso.Id == excludingConnectedSystemObjectId.Value)
                continue;

            foreach (var av in cso.AttributeValues)
            {
                if (av.AttributeId != connectedSystemObjectTypeAttributeId || av.StringValue == null)
                    continue;
                if (wanted.Contains(av.StringValue))
                    taken.Add(av.StringValue);
            }
        }

        return Task.FromResult(taken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ConnectorSpaceValueHolder>> GetConnectedSystemAttributeValueHoldersAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues)
    {
        var wanted = new HashSet<string>(normalisedValues, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<ConnectorSpaceValueHolder> holders = _csos.Values
            .SelectMany(cso => cso.AttributeValues
                .Where(av => av.AttributeId == connectedSystemObjectTypeAttributeId && av.StringValue != null && wanted.Contains(av.StringValue))
                .Select(av => new ConnectorSpaceValueHolder(av.StringValue!.ToLowerInvariant(), null, cso.Id, cso.MetaverseObjectId)))
            .ToList();
        return Task.FromResult(holders);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetConnectedSystemAttributeSampleValuesAsync(int connectedSystemObjectTypeAttributeId, int maximumCount)
    {
        IReadOnlyList<string> values = maximumCount <= 0
            ? []
            : _csos.Values
                .Where(cso => cso.Status == ConnectedSystemObjectStatus.Normal)
                .SelectMany(cso => cso.AttributeValues)
                .Where(av => av.AttributeId == connectedSystemObjectTypeAttributeId && !string.IsNullOrEmpty(av.StringValue))
                .Select(av => av.StringValue!)
                .Distinct()
                .Take(maximumCount)
                .ToList();
        return Task.FromResult(values);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ConnectorSpaceValueHolder>> GetConnectedSystemAttributeNumberHoldersAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<long> values)
    {
        var wanted = new HashSet<long>(values);
        IReadOnlyList<ConnectorSpaceValueHolder> holders = _csos.Values
            .SelectMany(cso => cso.AttributeValues
                .Where(av => av.AttributeId == connectedSystemObjectTypeAttributeId)
                .Select(av => av.IntValue ?? av.LongValue)
                .Where(n => n.HasValue && wanted.Contains(n.Value))
                .Select(n => new ConnectorSpaceValueHolder(null, n!.Value, cso.Id, cso.MetaverseObjectId)))
            .ToList();
        return Task.FromResult(holders);
    }

    /// <inheritdoc />
    public Task<HashSet<long>> GetMetaverseAttributeNumbersInUseAsync(int metaverseAttributeId, IReadOnlyCollection<long> values, Guid? excludingMetaverseObjectId)
    {
        if (values.Count == 0)
            return Task.FromResult(new HashSet<long>());

        var wanted = new HashSet<long>(values);
        var taken = new HashSet<long>();

        foreach (var mvo in _mvos.Values)
        {
            if (excludingMetaverseObjectId.HasValue && mvo.Id == excludingMetaverseObjectId.Value)
                continue;

            foreach (var av in mvo.AttributeValues)
            {
                if (av.AttributeId != metaverseAttributeId)
                    continue;

                if (av.IntValue.HasValue && wanted.Contains(av.IntValue.Value))
                    taken.Add(av.IntValue.Value);
                if (av.LongValue.HasValue && wanted.Contains(av.LongValue.Value))
                    taken.Add(av.LongValue.Value);
            }
        }

        return Task.FromResult(taken);
    }

    /// <inheritdoc />
    public Task<HashSet<long>> GetConnectedSystemAttributeNumbersInUseAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<long> values, Guid? excludingConnectedSystemObjectId)
    {
        if (values.Count == 0)
            return Task.FromResult(new HashSet<long>());

        var wanted = new HashSet<long>(values);
        var taken = new HashSet<long>();

        foreach (var cso in _csos.Values)
        {
            if (excludingConnectedSystemObjectId.HasValue && cso.Id == excludingConnectedSystemObjectId.Value)
                continue;

            foreach (var av in cso.AttributeValues)
            {
                if (av.AttributeId != connectedSystemObjectTypeAttributeId)
                    continue;

                if (av.IntValue.HasValue && wanted.Contains(av.IntValue.Value))
                    taken.Add(av.IntValue.Value);
                if (av.LongValue.HasValue && wanted.Contains(av.LongValue.Value))
                    taken.Add(av.LongValue.Value);
            }
        }

        return Task.FromResult(taken);
    }

    /// <inheritdoc />
    public Task<HashSet<string>> GetGeneratedValueAssignmentValuesInUseAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues, Guid? excludingObjectId)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

        if (normalisedValues.Count == 0)
            return Task.FromResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var wanted = new HashSet<string>(normalisedValues, StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var assignment in _generatedValueAssignments.Values)
        {
            var attributeMatches = metaverseAttributeId.HasValue
                ? assignment.MetaverseAttributeId == metaverseAttributeId
                : assignment.ConnectedSystemObjectTypeAttributeId == connectedSystemObjectTypeAttributeId;
            if (!attributeMatches)
                continue;

            var objectId = metaverseAttributeId.HasValue ? assignment.MetaverseObjectId : assignment.ConnectedSystemObjectId;
            if (excludingObjectId.HasValue && objectId == excludingObjectId.Value)
                continue;

            if (wanted.Contains(assignment.NormalisedValue))
                taken.Add(assignment.NormalisedValue);
        }

        return Task.FromResult(taken);
    }

    /// <inheritdoc />
    public virtual Task CreateGeneratedValueAssignmentsAsync(IReadOnlyCollection<GeneratedValueAssignment> assignments)
    {
        foreach (var assignment in assignments)
        {
            // Mirrors the real repository's cross-assignment unique index on (attribute, NormalisedValue):
            // a live assignment already holding this attribute/value combination is the losing-run conflict
            // (plan decision 13), whichever mode (Metaverse or Connected System) the row is in.
            var conflict = _generatedValueAssignments.Values.Any(a =>
                a.Id != assignment.Id &&
                ((a.MetaverseAttributeId.HasValue && a.MetaverseAttributeId == assignment.MetaverseAttributeId) ||
                 (a.ConnectedSystemObjectTypeAttributeId.HasValue && a.ConnectedSystemObjectTypeAttributeId == assignment.ConnectedSystemObjectTypeAttributeId)) &&
                string.Equals(a.NormalisedValue, assignment.NormalisedValue, StringComparison.OrdinalIgnoreCase));

            if (conflict)
                throw new GeneratedValueConflictException(
                    $"A generated value assignment could not be created because the value '{assignment.Value}' is already held by another live assignment for the same attribute.");

            if (assignment.Id == Guid.Empty)
                assignment.Id = TimeOrderedIds.New();

            _generatedValueAssignments[assignment.Id] = assignment;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdateGeneratedValueAssignmentAsync(GeneratedValueAssignment assignment)
    {
        assignment.LastUpdated = DateTime.UtcNow;
        _generatedValueAssignments[assignment.Id] = assignment;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteGeneratedValueAssignmentsAsync(IReadOnlyCollection<Guid> assignmentIds)
    {
        foreach (var id in assignmentIds)
            _generatedValueAssignments.Remove(id);

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<GeneratedValueAssignment?> GetGeneratedValueAssignmentAsync(Guid metaverseObjectId, int metaverseAttributeId)
    {
        var match = _generatedValueAssignments.Values.SingleOrDefault(a =>
            a.MetaverseObjectId == metaverseObjectId && a.MetaverseAttributeId == metaverseAttributeId);
        return Task.FromResult(match);
    }

    /// <inheritdoc />
    public Task<GeneratedValueAssignment?> GetGeneratedValueAssignmentForConnectedSystemObjectAsync(Guid connectedSystemObjectId, int connectedSystemObjectTypeAttributeId)
    {
        var match = _generatedValueAssignments.Values.SingleOrDefault(a =>
            a.ConnectedSystemObjectId == connectedSystemObjectId && a.ConnectedSystemObjectTypeAttributeId == connectedSystemObjectTypeAttributeId);
        return Task.FromResult(match);
    }

    /// <inheritdoc />
    public Task<List<GeneratedValueAssignment>> GetGeneratedValueAssignmentsForMetaverseObjectsAsync(IReadOnlyCollection<Guid> metaverseObjectIds)
    {
        var ids = metaverseObjectIds.ToHashSet();
        var matches = _generatedValueAssignments.Values
            .Where(a => a.MetaverseObjectId.HasValue && ids.Contains(a.MetaverseObjectId.Value))
            .ToList();
        return Task.FromResult(matches);
    }

    /// <inheritdoc />
    public Task<List<GeneratedValueAssignment>> GetGeneratedValueAssignmentsForConnectedSystemObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var ids = connectedSystemObjectIds.ToHashSet();
        var matches = _generatedValueAssignments.Values
            .Where(a => a.ConnectedSystemObjectId.HasValue && ids.Contains(a.ConnectedSystemObjectId.Value))
            .ToList();
        return Task.FromResult(matches);
    }

    /// <inheritdoc />
    public Task<List<GeneratedValueAssignment>> GetGeneratedValueAssignmentsForGenerationAsync(int syncRuleMappingGenerationId)
    {
        var matches = _generatedValueAssignments.Values
            .Where(a => a.SyncRuleMappingGenerationId == syncRuleMappingGenerationId)
            .ToList();
        return Task.FromResult(matches);
    }

    /// <inheritdoc />
    public Task<GeneratedValueSequence?> GetGeneratedValueSequenceAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

        var match = _generatedValueSequences.Values.SingleOrDefault(s =>
            s.MetaverseAttributeId == metaverseAttributeId && s.ConnectedSystemObjectTypeAttributeId == connectedSystemObjectTypeAttributeId);
        return Task.FromResult(match);
    }

    /// <inheritdoc />
    public Task<long?> GetHighestNumericValueForAttributeAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

        var candidates = new List<long>();

        if (metaverseAttributeId.HasValue)
        {
            foreach (var av in _mvos.Values.SelectMany(mvo => mvo.AttributeValues))
                CollectNumericCandidate(av.AttributeId, metaverseAttributeId.Value, av.IntValue, av.LongValue, av.StringValue, candidates);
        }
        else
        {
            foreach (var av in _csos.Values.SelectMany(cso => cso.AttributeValues))
                CollectNumericCandidate(av.AttributeId, connectedSystemObjectTypeAttributeId!.Value, av.IntValue, av.LongValue, av.StringValue, candidates);
        }

        return Task.FromResult(candidates.Count == 0 ? (long?)null : candidates.Max());
    }

    /// <summary>
    /// Shared by both halves of <see cref="GetHighestNumericValueForAttributeAsync"/>: adds a value to the seed
    /// candidate list from whichever of IntValue, LongValue or a purely-numeric StringValue is present, mirroring
    /// the real repository's three-column UNION.
    /// </summary>
    private static void CollectNumericCandidate(int rowAttributeId, int wantedAttributeId, int? intValue, long? longValue, string? stringValue, List<long> candidates)
    {
        if (rowAttributeId != wantedAttributeId)
            return;

        if (intValue.HasValue)
            candidates.Add(intValue.Value);
        if (longValue.HasValue)
            candidates.Add(longValue.Value);
        if (stringValue is { Length: >= 1 and <= 18 } && stringValue.All(char.IsAsciiDigit) && long.TryParse(stringValue, out var parsed))
            candidates.Add(parsed);
    }

    /// <inheritdoc />
    public Task<SequenceHeldRun> GetSequenceHeldRunAsync(SequenceSkipQuery query)
    {
        ValidateExactlyOneAttributeReference(query.MetaverseAttributeId, query.ConnectedSystemObjectTypeAttributeId);

        var holders = new List<SequenceNumberHolder>();
        var importMode = query.MetaverseAttributeId.HasValue;

        void AddText(string? value, SequenceNumberHolderKind kind, Guid? objectId, Guid? metaverseObjectId)
        {
            if (value != null && query.TryParseHeldNumber(value.ToLowerInvariant(), out var number))
                holders.Add(new SequenceNumberHolder(number, kind, objectId, metaverseObjectId));
        }

        void AddValue(int? intValue, long? longValue, string? stringValue, SequenceNumberHolderKind kind, Guid objectId, Guid? metaverseObjectId)
        {
            if (!query.NumericTarget)
                AddText(stringValue, kind, objectId, metaverseObjectId);
            else if ((intValue ?? longValue).HasValue)
                holders.Add(new SequenceNumberHolder((intValue ?? longValue)!.Value, kind, objectId, metaverseObjectId));
        }

        // The attribute's own values, as the value gate reads them.
        if (importMode)
        {
            foreach (var mvo in _mvos.Values)
            {
                foreach (var av in mvo.AttributeValues.Where(av => av.AttributeId == query.MetaverseAttributeId))
                    AddValue(av.IntValue, av.LongValue, av.StringValue, SequenceNumberHolderKind.AttributeValue, mvo.Id, null);
            }
        }
        else
        {
            foreach (var cso in _csos.Values)
            {
                foreach (var av in cso.AttributeValues.Where(av => av.AttributeId == query.ConnectedSystemObjectTypeAttributeId))
                    AddValue(av.IntValue, av.LongValue, av.StringValue, SequenceNumberHolderKind.AttributeValue, cso.Id, null);
            }
        }

        // Import mode: the participating targets' values, as the connector-space gate reads them.
        if (importMode && query.ConnectorSpaceAttributeIds.Count > 0)
        {
            foreach (var cso in _csos.Values)
            {
                foreach (var av in cso.AttributeValues.Where(av => query.ConnectorSpaceAttributeIds.Contains(av.AttributeId)))
                    AddValue(av.IntValue, av.LongValue, av.StringValue, SequenceNumberHolderKind.ConnectorSpace, cso.Id, cso.MetaverseObjectId);
            }
        }

        // Live assignments, and the retired values register.
        foreach (var assignment in _generatedValueAssignments.Values.Where(a => importMode
                     ? a.MetaverseAttributeId == query.MetaverseAttributeId
                     : a.ConnectedSystemObjectTypeAttributeId == query.ConnectedSystemObjectTypeAttributeId))
            AddText(assignment.NormalisedValue, SequenceNumberHolderKind.Assignment, importMode ? assignment.MetaverseObjectId : assignment.ConnectedSystemObjectId, null);

        foreach (var retired in _retiredGeneratedValues.Where(r =>
                     r.MetaverseAttributeId == query.MetaverseAttributeId && r.ConnectedSystemObjectTypeAttributeId == query.ConnectedSystemObjectTypeAttributeId))
            AddText(retired.NormalisedValue, SequenceNumberHolderKind.Retired, null, null);

        var heldNumbers = holders.Select(h => h.Number).ToHashSet();
        var firstFree = query.From;
        while (heldNumbers.Contains(firstFree))
            firstFree += query.Increment;

        IReadOnlyList<SequenceNumberHolder> inRun = holders
            .Where(h => h.Number >= query.From && h.Number < firstFree && (h.Number - query.From) % query.Increment == 0)
            .OrderBy(h => h.Number)
            .ToList();
        return Task.FromResult(new SequenceHeldRun(firstFree, inRun));
    }

    /// <inheritdoc />
    public Task<GeneratedValueSequenceBlock> ReserveGeneratedValueSequenceBlockAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long floor, int count, int increment)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

        // A plain lock stands in for the real repository's atomic UPDATE ... RETURNING: it is what makes two
        // concurrent reservations against the same attribute never overlap here too.
        lock (_generatedValueSequenceLock)
        {
            var sequence = _generatedValueSequences.Values.SingleOrDefault(s =>
                s.MetaverseAttributeId == metaverseAttributeId && s.ConnectedSystemObjectTypeAttributeId == connectedSystemObjectTypeAttributeId);

            if (sequence == null)
            {
                sequence = new GeneratedValueSequence
                {
                    Id = _nextGeneratedValueSequenceId++,
                    MetaverseAttributeId = metaverseAttributeId,
                    ConnectedSystemObjectTypeAttributeId = connectedSystemObjectTypeAttributeId,
                    NextValue = floor
                };
                _generatedValueSequences[sequence.Id] = sequence;
            }

            var advance = (long)count * increment;
            sequence.NextValue = Math.Max(sequence.NextValue, floor) + advance;
            sequence.LastUpdated = DateTime.UtcNow;

            return Task.FromResult(new GeneratedValueSequenceBlock(sequence.NextValue - advance, sequence.NextValue, sequence.LastMovedAt?.Ticks));
        }
    }

    /// <inheritdoc />
    public Task<bool> ReturnUnusedGeneratedValueSequenceNumbersAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, GeneratedValueSequenceBlock block, long firstUnused)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

        // The same lock as the reservation, standing in for the real repository's single compare-and-swap UPDATE.
        lock (_generatedValueSequenceLock)
        {
            var sequence = _generatedValueSequences.Values.SingleOrDefault(s =>
                s.MetaverseAttributeId == metaverseAttributeId && s.ConnectedSystemObjectTypeAttributeId == connectedSystemObjectTypeAttributeId);

            if (sequence == null || firstUnused >= block.CounterAfter || sequence.NextValue != block.CounterAfter || sequence.LastMovedAt?.Ticks != block.CounterMovedStamp)
                return Task.FromResult(false);

            sequence.NextValue = firstUnused;
            sequence.LastUpdated = DateTime.UtcNow;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task IncrementGeneratedValueSequenceAssignedCountAsync(int sequenceId, long by)
    {
        if (_generatedValueSequences.TryGetValue(sequenceId, out var sequence))
        {
            sequence.AssignedCount += by;
            sequence.LastUpdated = DateTime.UtcNow;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<long?> RaiseGeneratedValueSequenceIfHigherAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long newStart, int syncRuleMappingId)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);
        return Task.FromResult(MoveGeneratedValueSequence(metaverseAttributeId, connectedSystemObjectTypeAttributeId, newStart, syncRuleMappingId, onlyIfHigher: true));
    }

    /// <inheritdoc />
    public Task<long?> ResetGeneratedValueSequenceAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long newValue, int syncRuleMappingId)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);
        return Task.FromResult(MoveGeneratedValueSequence(metaverseAttributeId, connectedSystemObjectTypeAttributeId, newValue, syncRuleMappingId, onlyIfHigher: false));
    }

    /// <summary>
    /// Mirrors <c>SyncRepository.GeneratedValueOperations.MoveGeneratedValueSequenceAsync</c> in the PostgreSQL
    /// implementation: a no-op (returns null) when no counter row exists yet, otherwise moves it and returns its
    /// previous value.
    /// </summary>
    private long? MoveGeneratedValueSequence(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long newValue, int syncRuleMappingId, bool onlyIfHigher)
    {
        lock (_generatedValueSequenceLock)
        {
            var sequence = _generatedValueSequences.Values.SingleOrDefault(s =>
                s.MetaverseAttributeId == metaverseAttributeId && s.ConnectedSystemObjectTypeAttributeId == connectedSystemObjectTypeAttributeId);

            if (sequence == null)
                return null;

            if (onlyIfHigher && newValue <= sequence.NextValue)
                return null;

            var previous = sequence.NextValue;
            sequence.NextValue = newValue;
            sequence.LastMovedAt = DateTime.UtcNow;
            sequence.LastMovedBySyncRuleMappingId = syncRuleMappingId;
            sequence.LastUpdated = DateTime.UtcNow;
            return previous;
        }
    }

    /// <inheritdoc />
    public Task<int> CountMetaverseObjectsAwaitingGeneratedValueAsync(int metaverseObjectTypeId, int connectedSystemId, int metaverseAttributeId)
    {
        var count = _mvos.Values.Count(mvo =>
            mvo.Type.Id == metaverseObjectTypeId &&
            _csos.Values.Any(cso => cso.MetaverseObjectId == mvo.Id && cso.ConnectedSystemId == connectedSystemId) &&
            mvo.AttributeValues.All(v => v.AttributeId != metaverseAttributeId));

        return Task.FromResult(count);
    }

    /// <inheritdoc />
    public Task<List<GeneratedValueAssignmentHeader>> GetGeneratedValueAssignmentHeadersForMetaverseObjectAsync(Guid metaverseObjectId)
    {
        var headers = _generatedValueAssignments.Values
            .Where(a => a.MetaverseObjectId == metaverseObjectId)
            .Select(a => new GeneratedValueAssignmentHeader
            {
                AssignmentId = a.Id,
                MetaverseAttributeId = a.MetaverseAttributeId!.Value,
                AttributeName = a.MetaverseAttribute?.Name ?? string.Empty,
                Value = a.Value,
                TokenKind = a.SyncRuleMappingGeneration?.TokenKind ?? default,
                SyncRuleId = a.SyncRuleMappingGeneration?.SyncRuleMapping?.SyncRuleId ?? 0,
                SyncRuleName = a.SyncRuleMappingGeneration?.SyncRuleMapping?.SyncRule?.Name,
                SyncRuleMappingId = a.SyncRuleMappingGeneration?.SyncRuleMappingId ?? 0,
                State = a.State,
                AssignedDate = a.CommittedAt ?? a.Created
            })
            .ToList();

        return Task.FromResult(headers);
    }

    // ---- Retired values register (#242, Phase 6) ----

    /// <inheritdoc />
    public Task<HashSet<string>> GetRetiredGeneratedValuesInUseAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

        var wanted = new HashSet<string>(normalisedValues, StringComparer.OrdinalIgnoreCase);
        var taken = _retiredGeneratedValues
            .Where(r => r.MetaverseAttributeId == metaverseAttributeId && r.ConnectedSystemObjectTypeAttributeId == connectedSystemObjectTypeAttributeId)
            .Select(r => r.NormalisedValue.ToLowerInvariant())
            .Where(wanted.Contains)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Task.FromResult(taken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GeneratedValueRetirement>> RetireAndDeleteGeneratedValueAssignmentsAsync(IReadOnlyCollection<Guid> assignmentIds, RetiredGeneratedValueReason reason, Guid? activityId)
    {
        var doomed = assignmentIds
            .Select(id => _generatedValueAssignments.GetValueOrDefault(id))
            .Where(a => a != null)
            .Select(a => a!)
            .ToList();

        var retirements = RetireAssignments(doomed, reason, activityId);

        foreach (var assignment in doomed)
            _generatedValueAssignments.Remove(assignment.Id);

        return Task.FromResult(retirements);
    }

    /// <inheritdoc />
    public Task<List<RetiredGeneratedValueCount>> GetRetiredGeneratedValueCountsAsync(IReadOnlyCollection<int> metaverseAttributeIds, IReadOnlyCollection<int> connectedSystemObjectTypeAttributeIds)
    {
        var mvIds = metaverseAttributeIds.ToHashSet();
        var csIds = connectedSystemObjectTypeAttributeIds.ToHashSet();

        var counts = _retiredGeneratedValues
            .Where(r => r.MetaverseAttributeId.HasValue && mvIds.Contains(r.MetaverseAttributeId.Value))
            .GroupBy(r => r.MetaverseAttributeId)
            .Select(g => new RetiredGeneratedValueCount { MetaverseAttributeId = g.Key, Count = g.Count() })
            .Concat(_retiredGeneratedValues
                .Where(r => r.ConnectedSystemObjectTypeAttributeId.HasValue && csIds.Contains(r.ConnectedSystemObjectTypeAttributeId.Value))
                .GroupBy(r => r.ConnectedSystemObjectTypeAttributeId)
                .Select(g => new RetiredGeneratedValueCount { ConnectedSystemObjectTypeAttributeId = g.Key, Count = g.Count() }))
            .ToList();

        return Task.FromResult(counts);
    }

    /// <inheritdoc />
    public Task<(List<RetiredGeneratedValueHeader> Items, int? TotalCount)> GetRetiredGeneratedValueHeadersRangeAsync(
        int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, string? search, int offset, int count, bool includeTotalCount)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

        var matches = _retiredGeneratedValues
            .Where(r => r.MetaverseAttributeId == metaverseAttributeId && r.ConnectedSystemObjectTypeAttributeId == connectedSystemObjectTypeAttributeId);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            matches = matches.Where(r =>
                r.NormalisedValue.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (r.FromObjectDisplayName != null && r.FromObjectDisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        var ordered = matches.OrderByDescending(r => r.RetiredAt).ThenByDescending(r => r.Id).ToList();
        int? total = includeTotalCount ? ordered.Count : null;
        var items = ordered.Skip(offset).Take(count).Select(ToRetiredHeader).ToList();

        return Task.FromResult((items, total));
    }

    /// <inheritdoc />
    public Task<List<RetiredGeneratedValueHeader>> GetRetiredGeneratedValueHeadersForObjectAsync(Guid fromObjectId)
    {
        var headers = _retiredGeneratedValues
            .Where(r => r.FromObjectId == fromObjectId)
            .OrderByDescending(r => r.RetiredAt)
            .ThenByDescending(r => r.Id)
            .Select(ToRetiredHeader)
            .ToList();

        return Task.FromResult(headers);
    }

    /// <inheritdoc />
    public Task<int> DeleteRetiredGeneratedValuesForAttributeAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId)
    {
        ValidateExactlyOneAttributeReference(metaverseAttributeId, connectedSystemObjectTypeAttributeId);

        var removed = _retiredGeneratedValues.RemoveAll(r =>
            r.MetaverseAttributeId == metaverseAttributeId && r.ConnectedSystemObjectTypeAttributeId == connectedSystemObjectTypeAttributeId);

        return Task.FromResult(removed);
    }

    /// <summary>
    /// Mirrors <c>RetiredGeneratedValueSql</c>'s write in the PostgreSQL implementation: keeps only the assignments
    /// whose generation never reuses values (NeverReuse on, or a Sequence token), skips a value the attribute's
    /// register already holds (ON CONFLICT DO NOTHING), and reports what it wrote. An assignment whose generation is
    /// not known to this repository retires nothing, as the real statement's join would find nothing.
    /// </summary>
    private IReadOnlyList<GeneratedValueRetirement> RetireAssignments(IEnumerable<GeneratedValueAssignment> assignments, RetiredGeneratedValueReason reason, Guid? activityId)
    {
        var retirements = new List<GeneratedValueRetirement>();
        var now = DateTime.UtcNow;

        foreach (var assignment in assignments)
        {
            var generation = FindGeneration(assignment.SyncRuleMappingGenerationId);
            if (generation == null || !(generation.NeverReuse || generation.TokenKind == GeneratedValueTokenKind.Sequence))
                continue;

            var normalised = (assignment.NormalisedValue ?? assignment.Value).ToLowerInvariant();
            var alreadyRetired = _retiredGeneratedValues.Any(r =>
                r.MetaverseAttributeId == assignment.MetaverseAttributeId &&
                r.ConnectedSystemObjectTypeAttributeId == assignment.ConnectedSystemObjectTypeAttributeId &&
                string.Equals(r.NormalisedValue, normalised, StringComparison.OrdinalIgnoreCase));
            if (alreadyRetired)
                continue;

            var fromObjectId = assignment.MetaverseObjectId ?? assignment.ConnectedSystemObjectId;
            var displayName = assignment.MetaverseObjectId.HasValue && _mvos.TryGetValue(assignment.MetaverseObjectId.Value, out var mvo)
                ? mvo.Name
                : null;

            _retiredGeneratedValues.Add(new RetiredGeneratedValue
            {
                Id = _nextRetiredGeneratedValueId++,
                MetaverseAttributeId = assignment.MetaverseAttributeId,
                ConnectedSystemObjectTypeAttributeId = assignment.ConnectedSystemObjectTypeAttributeId,
                Value = assignment.Value,
                NormalisedValue = normalised,
                RetiredAt = now,
                Reason = reason,
                FromObjectDisplayName = displayName,
                FromObjectId = fromObjectId,
                ActivityId = activityId
            });

            retirements.Add(new GeneratedValueRetirement
            {
                MetaverseAttributeId = assignment.MetaverseAttributeId,
                ConnectedSystemObjectTypeAttributeId = assignment.ConnectedSystemObjectTypeAttributeId,
                AttributeName = generation.SyncRuleMapping?.TargetMetaverseAttribute?.Name
                    ?? generation.SyncRuleMapping?.TargetConnectedSystemAttribute?.Name
                    ?? assignment.MetaverseAttribute?.Name
                    ?? string.Empty,
                Value = assignment.Value,
                Reason = reason,
                FromObjectId = fromObjectId
            });
        }

        return retirements;
    }

    /// <summary>
    /// A generation settings row by id: one seeded directly, else one hanging off a seeded Synchronisation Rule's
    /// Attribute Flow (the shape the workflow tests build).
    /// </summary>
    private SyncRuleMappingGeneration? FindGeneration(int generationId)
    {
        if (_seededGenerations.TryGetValue(generationId, out var seeded))
            return seeded;

        return _syncRules.Values
            .SelectMany(r => r.AttributeFlowRules)
            .Select(m => m.Generation)
            .FirstOrDefault(g => g != null && g.Id == generationId);
    }

    private RetiredGeneratedValueHeader ToRetiredHeader(RetiredGeneratedValue retired)
    {
        var holder = retired.FromObjectId.HasValue && retired.MetaverseAttributeId.HasValue
            ? _mvos.GetValueOrDefault(retired.FromObjectId.Value)
            : null;
        var csoHolder = retired.FromObjectId.HasValue && retired.ConnectedSystemObjectTypeAttributeId.HasValue
            ? _csos.GetValueOrDefault(retired.FromObjectId.Value)
            : null;
        var activity = retired.ActivityId.HasValue ? _activities.GetValueOrDefault(retired.ActivityId.Value) : null;

        return new RetiredGeneratedValueHeader
        {
            Id = retired.Id,
            MetaverseAttributeId = retired.MetaverseAttributeId,
            ConnectedSystemObjectTypeAttributeId = retired.ConnectedSystemObjectTypeAttributeId,
            AttributeName = retired.MetaverseAttribute?.Name ?? retired.ConnectedSystemObjectTypeAttribute?.Name ?? string.Empty,
            Value = retired.Value,
            RetiredAt = retired.RetiredAt,
            Reason = retired.Reason,
            FromObjectId = retired.FromObjectId,
            FromObjectDisplayName = retired.FromObjectDisplayName,
            FromObjectExists = holder != null || csoHolder != null,
            FromObjectTypeName = holder?.Type?.Name ?? csoHolder?.Type?.Name,
            FromObjectTypePluralName = holder?.Type?.PluralName,
            FromObjectConnectedSystemId = csoHolder?.ConnectedSystemId,
            ActivityId = retired.ActivityId,
            ActivityTargetName = activity?.TargetName,
            ActivityTargetContext = activity?.TargetContext
        };
    }

    /// <summary>
    /// Mirrors <c>SyncRepository.GeneratedValueOperations.ValidateExactlyOneAttributeReference</c> in the
    /// PostgreSQL implementation, so a test exercising the in-memory repository sees the same contract.
    /// </summary>
    private static void ValidateExactlyOneAttributeReference(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId)
    {
        if (metaverseAttributeId.HasValue == connectedSystemObjectTypeAttributeId.HasValue)
            throw new ArgumentException("Exactly one of metaverseAttributeId and connectedSystemObjectTypeAttributeId must be given.");
    }

    #endregion
    #region Collision Remediation (#242, release 4)

    private readonly Dictionary<Guid, GeneratedValueRevisionPending> _generatedValueRevisionsPending = new();

    /// <summary>
    /// The revision-pending records currently held (#242, release 4), for test inspection.
    /// </summary>
    public IReadOnlyDictionary<Guid, GeneratedValueRevisionPending> GeneratedValueRevisionsPending => _generatedValueRevisionsPending;

    /// <summary>
    /// Seeds a revision-pending record directly (#242, release 4).
    /// </summary>
    public void SeedGeneratedValueRevisionPending(GeneratedValueRevisionPending record)
    {
        if (record.Id == Guid.Empty)
            record.Id = TimeOrderedIds.New();
        _generatedValueRevisionsPending[record.Id] = record;
    }

    /// <inheritdoc />
    public Task<GeneratedValueAssignment?> GetGeneratedValueAssignmentByIdAsync(Guid assignmentId)
        => Task.FromResult(_generatedValueAssignments.TryGetValue(assignmentId, out var assignment) ? assignment : null);

    /// <inheritdoc />
    public virtual Task<GeneratedValueRevisionResult> ApplyGeneratedValueRevisionAsync(GeneratedValueRevision revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        var assignment = revision.Assignment;

        // The cross-assignment unique index (plan decision 13): another live assignment already holding the new value.
        var taken = _generatedValueAssignments.Values.Any(a =>
            a.Id != assignment.Id &&
            ((a.MetaverseAttributeId.HasValue && a.MetaverseAttributeId == assignment.MetaverseAttributeId) ||
             (a.ConnectedSystemObjectTypeAttributeId.HasValue && a.ConnectedSystemObjectTypeAttributeId == assignment.ConnectedSystemObjectTypeAttributeId)) &&
            string.Equals(a.NormalisedValue, assignment.NormalisedValue, StringComparison.OrdinalIgnoreCase));
        if (taken)
            return Task.FromResult(GeneratedValueRevisionResult.ValueTaken);

        MetaverseObjectAttributeValue? metaverseValue = null;
        PendingExportAttributeValueChange? exportChange = null;

        if (assignment.MetaverseObjectId.HasValue)
        {
            // The optimistic concurrency check: the object must still hold the value the export carried.
            if (!_mvos.TryGetValue(assignment.MetaverseObjectId.Value, out var mvo))
                return Task.FromResult(GeneratedValueRevisionResult.ValueChanged);

            metaverseValue = mvo.AttributeValues.FirstOrDefault(av => av.AttributeId == assignment.MetaverseAttributeId && HoldsValue(av.StringValue, av.IntValue, av.LongValue, revision.PreviousValue, revision.PreviousNumericValue));
            if (metaverseValue == null)
                return Task.FromResult(GeneratedValueRevisionResult.ValueChanged);
        }
        else
        {
            exportChange = _pendingExports.Values
                .SelectMany(pe => pe.AttributeValueChanges)
                .FirstOrDefault(c => c.Id == revision.PendingExportAttributeValueChangeId);
            if (exportChange == null || !HoldsValue(exportChange.StringValue, exportChange.IntValue, exportChange.LongValue, revision.PreviousValue, revision.PreviousNumericValue))
                return Task.FromResult(GeneratedValueRevisionResult.ValueChanged);
        }

        // Every check has passed; write every part, as the real repository's single transaction does.
        if (revision.RetirePreviousValue && _generatedValueAssignments.TryGetValue(assignment.Id, out var stored))
        {
            var previous = new GeneratedValueAssignment
            {
                Id = stored.Id,
                MetaverseObjectId = stored.MetaverseObjectId,
                MetaverseAttributeId = stored.MetaverseAttributeId,
                ConnectedSystemObjectId = stored.ConnectedSystemObjectId,
                ConnectedSystemObjectTypeAttributeId = stored.ConnectedSystemObjectTypeAttributeId,
                SyncRuleMappingGenerationId = stored.SyncRuleMappingGenerationId,
                Value = revision.PreviousValue,
                NormalisedValue = revision.PreviousValue.ToLowerInvariant()
            };
            RetireAssignments([previous], RetiredGeneratedValueReason.Regenerated, activityId: null);
        }

        if (metaverseValue != null)
        {
            SetValue(metaverseValue, assignment.Value, revision.NewNumericValue, revision.IsLongNumber);
            if (revision.ContributedBySyncRuleId.HasValue)
                metaverseValue.ContributedBySyncRuleId = revision.ContributedBySyncRuleId;
            if (revision.ContributedBySystemId.HasValue)
                metaverseValue.ContributedBySystemId = revision.ContributedBySystemId;

            if (revision.MetaverseObjectChange != null)
            {
                if (revision.MetaverseObjectChange.Id == Guid.Empty)
                    revision.MetaverseObjectChange.Id = TimeOrderedIds.New();
                _mvoChanges[revision.MetaverseObjectChange.Id] = revision.MetaverseObjectChange;
            }

            var mvo = _mvos[assignment.MetaverseObjectId!.Value];
            mvo.LastUpdated = DateTime.UtcNow;
            if (revision.CachedDisplayName != null)
                mvo.CachedDisplayName = revision.CachedDisplayName;

            if (revision.RevisionPending != null)
                SeedGeneratedValueRevisionPending(revision.RevisionPending);
        }
        else
        {
            SetValue(exportChange!, assignment.Value, revision.NewNumericValue, revision.IsLongNumber);
        }

        assignment.LastUpdated = DateTime.UtcNow;
        _generatedValueAssignments[assignment.Id] = assignment;
        return Task.FromResult(GeneratedValueRevisionResult.Applied);
    }

    private static bool HoldsValue(string? stringValue, int? intValue, long? longValue, string expected, long? expectedNumeric) =>
        expectedNumeric.HasValue
            ? (intValue ?? longValue) == expectedNumeric
            : string.Equals(stringValue, expected, StringComparison.OrdinalIgnoreCase);

    private static void SetValue(MetaverseObjectAttributeValue value, string text, long? numeric, bool isLongNumber)
    {
        if (!numeric.HasValue)
        {
            value.StringValue = text;
            return;
        }

        if (isLongNumber)
            value.LongValue = numeric;
        else
            value.IntValue = (int)numeric.Value;
    }

    private static void SetValue(PendingExportAttributeValueChange change, string text, long? numeric, bool isLongNumber)
    {
        if (!numeric.HasValue)
        {
            change.StringValue = text;
            return;
        }

        if (isLongNumber)
            change.LongValue = numeric;
        else
            change.IntValue = (int)numeric.Value;
    }

    /// <inheritdoc />
    public Task<List<GeneratedValueRevisionPending>> GetGeneratedValueRevisionsPendingAsync(int maxResults)
        => Task.FromResult(_generatedValueRevisionsPending.Values
            // Mirrors the real foreign keys' cascade: a record whose object has gone is gone with it.
            .Where(r => _mvos.ContainsKey(r.MetaverseObjectId))
            .OrderBy(r => r.Created)
            .ThenBy(r => r.Id)
            .Take(maxResults)
            .ToList());

    /// <inheritdoc />
    public Task<bool> AnyGeneratedValueRevisionsPendingAsync()
        => Task.FromResult(_generatedValueRevisionsPending.Values.Any(r => _mvos.ContainsKey(r.MetaverseObjectId)));

    /// <inheritdoc />
    public Task<bool> HasGeneratedValueRevisionPendingAsync(Guid metaverseObjectId, int metaverseAttributeId)
        => Task.FromResult(_generatedValueRevisionsPending.Values.Any(r => r.MetaverseObjectId == metaverseObjectId && r.MetaverseAttributeId == metaverseAttributeId));

    /// <inheritdoc />
    public Task DeleteGeneratedValueRevisionsPendingAsync(IReadOnlyCollection<Guid> ids)
    {
        foreach (var id in ids)
            _generatedValueRevisionsPending.Remove(id);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<int> ReleaseParkedPendingExportsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var idSet = connectedSystemObjectIds.ToHashSet();
        var released = 0;
        foreach (var pendingExport in _pendingExports.Values.Where(pe =>
                     pe.Status == PendingExportStatus.Parked && pe.ConnectedSystemObjectId.HasValue && idSet.Contains(pe.ConnectedSystemObjectId.Value)))
        {
            pendingExport.Status = PendingExportStatus.Pending;
            released++;
        }

        return Task.FromResult(released);
    }

    /// <inheritdoc />
    public Task<int> ClearRenameAuthorisationsAfterSuccessfulExportAsync(
        int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds, IReadOnlyCollection<Guid> connectedSystemObjectIds)
    {
        var mvoSet = metaverseObjectIds.ToHashSet();
        var csoSet = connectedSystemObjectIds.ToHashSet();
        var cleared = 0;
        foreach (var assignment in _generatedValueAssignments.Values.Where(a =>
                     a.RenameAuthorised && a.State != GeneratedValueAssignmentState.NeedsDecision && a.RejectedByConnectedSystemId == connectedSystemId
                     && ((a.MetaverseObjectId.HasValue && mvoSet.Contains(a.MetaverseObjectId.Value))
                         || (a.ConnectedSystemObjectId.HasValue && csoSet.Contains(a.ConnectedSystemObjectId.Value)))))
        {
            assignment.RenameAuthorised = false;
            assignment.RenameAuthorisedAt = null;
            assignment.RenameAuthorisedByName = null;
            assignment.State = GeneratedValueAssignmentState.Committed;
            assignment.NeedsDecisionEnteredAt = null;
            assignment.NeedsDecisionReason = null;
            assignment.AnchoredByConnectedSystemId = null;
            assignment.NeedsDecisionActivityRunProfileExecutionItemId = null;
            assignment.LastUpdated = DateTime.UtcNow;
            cleared++;
        }

        return Task.FromResult(cleared);
    }

    #endregion

    #region Generated value decisions (#242, release 4, Phase 9)

    /// <inheritdoc />
    public Task<RangeResultSet<GeneratedValueDecisionHeader>> GetGeneratedValueDecisionHeadersAsync(
        GeneratedValueDecisionQuery query, int offset, int count, bool includeTotalCount)
    {
        ArgumentNullException.ThrowIfNull(query);

        var matching = MatchDecisions(query);
        return Task.FromResult(new RangeResultSet<GeneratedValueDecisionHeader>
        {
            Results = matching.Skip(offset).Take(count).Select(ToDecisionHeader).ToList(),
            TotalResults = includeTotalCount ? matching.Count : null
        });
    }

    /// <inheritdoc />
    public Task<List<Guid>> GetGeneratedValueDecisionIdsAsync(GeneratedValueDecisionQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Task.FromResult(MatchDecisions(query).Select(a => a.Id).ToList());
    }

    /// <inheritdoc />
    public Task<List<GeneratedValueDecisionCount>> GetGeneratedValueDecisionCountsAsync(DateTime correctedSince)
    {
        var counts = _generatedValueAssignments.Values
            .Where(a => a.State == GeneratedValueAssignmentState.NeedsDecision || a.RenameAuthorised || a.RemediatedAt >= correctedSince)
            .GroupBy(a => (a.SyncRuleMappingGenerationId, a.RejectedByConnectedSystemId, a.AnchoredByConnectedSystemId))
            .Select(g => new GeneratedValueDecisionCount
            {
                GenerationId = g.Key.SyncRuleMappingGenerationId,
                RejectedByConnectedSystemId = g.Key.RejectedByConnectedSystemId,
                AnchoredByConnectedSystemId = g.Key.AnchoredByConnectedSystemId,
                NeedsDecisionCount = g.Count(a => a.State == GeneratedValueAssignmentState.NeedsDecision),
                RenameAllowedCount = g.Count(a => a.State != GeneratedValueAssignmentState.NeedsDecision && a.RenameAuthorised),
                CorrectedCount = g.Count(a => a.RemediatedAt >= correctedSince)
            })
            .ToList();

        return Task.FromResult(counts);
    }

    private List<GeneratedValueAssignment> MatchDecisions(GeneratedValueDecisionQuery query)
    {
        IEnumerable<GeneratedValueAssignment> matching = _generatedValueAssignments.Values;
        matching = query.Status switch
        {
            GeneratedValueDecisionStatus.NeedsDecision => matching.Where(a => a.State == GeneratedValueAssignmentState.NeedsDecision),
            GeneratedValueDecisionStatus.RenameAllowed => matching.Where(a => a.State != GeneratedValueAssignmentState.NeedsDecision && a.RenameAuthorised),
            GeneratedValueDecisionStatus.Released => matching.Where(a => a.State != GeneratedValueAssignmentState.NeedsDecision && !a.RenameAuthorised),
            _ when query.IncludeReleased => matching,
            _ => matching.Where(a => a.State == GeneratedValueAssignmentState.NeedsDecision || a.RenameAuthorised)
        };

        if (query.GenerationIds != null)
        {
            var generationIds = query.GenerationIds.ToHashSet();
            matching = matching.Where(a => generationIds.Contains(a.SyncRuleMappingGenerationId));
        }

        if (query.ConnectedSystemId.HasValue)
        {
            var connectedSystemId = query.ConnectedSystemId.Value;
            var participating = query.GenerationIdsParticipatingInConnectedSystem.ToHashSet();
            matching = matching.Where(a => a.RejectedByConnectedSystemId == connectedSystemId
                                           || a.AnchoredByConnectedSystemId == connectedSystemId
                                           || participating.Contains(a.SyncRuleMappingGenerationId));
        }

        if (query.MetaverseObjectId.HasValue)
        {
            var metaverseObjectId = query.MetaverseObjectId.Value;
            matching = matching.Where(a => a.MetaverseObjectId == metaverseObjectId || JoinedMetaverseObjectId(a) == metaverseObjectId);
        }

        if (query.Ids != null)
        {
            var ids = query.Ids.ToHashSet();
            matching = matching.Where(a => ids.Contains(a.Id));
        }

        return matching
            .OrderBy(a => a.NeedsDecisionEnteredAt == null)
            .ThenByDescending(a => a.NeedsDecisionEnteredAt)
            .ThenBy(a => a.Id)
            .ToList();
    }

    private Guid? JoinedMetaverseObjectId(GeneratedValueAssignment assignment) =>
        assignment.ConnectedSystemObjectId.HasValue && _csos.TryGetValue(assignment.ConnectedSystemObjectId.Value, out var cso)
            ? cso.MetaverseObjectId
            : null;

    private GeneratedValueDecisionHeader ToDecisionHeader(GeneratedValueAssignment a)
    {
        var mapping = _syncRules.Values.SelectMany(r => r.AttributeFlowRules).FirstOrDefault(m => m.Generation?.Id == a.SyncRuleMappingGenerationId);
        var rule = mapping?.SyncRule ?? (mapping != null ? _syncRules.GetValueOrDefault(mapping.SyncRuleId) : null);
        var metaverseObjectId = a.MetaverseObjectId ?? JoinedMetaverseObjectId(a);
        var mvo = metaverseObjectId.HasValue ? _mvos.GetValueOrDefault(metaverseObjectId.Value) : null;
        var cso = a.ConnectedSystemObjectId.HasValue ? _csos.GetValueOrDefault(a.ConnectedSystemObjectId.Value) : null;
        var allowed = a.State != GeneratedValueAssignmentState.NeedsDecision && a.RenameAuthorised;

        return new GeneratedValueDecisionHeader
        {
            AssignmentId = a.Id,
            Status = a.State == GeneratedValueAssignmentState.NeedsDecision
                ? GeneratedValueDecisionStatus.NeedsDecision
                : a.RenameAuthorised ? GeneratedValueDecisionStatus.RenameAllowed : GeneratedValueDecisionStatus.Released,
            MetaverseObjectId = metaverseObjectId,
            MetaverseObjectDisplayName = mvo?.CachedDisplayName,
            MetaverseObjectTypeName = mvo?.Type?.Name,
            MetaverseObjectTypePluralName = mvo?.Type?.PluralName,
            ConnectedSystemObjectId = a.ConnectedSystemObjectId,
            ConnectedSystemObjectConnectedSystemId = cso?.ConnectedSystemId,
            AttributeName = a.MetaverseAttributeId.HasValue
                ? a.MetaverseAttribute?.Name ?? mapping?.TargetMetaverseAttribute?.Name ?? _metaverseAttributeNames.GetValueOrDefault(a.MetaverseAttributeId.Value) ?? string.Empty
                : a.ConnectedSystemObjectTypeAttribute?.Name ?? mapping?.TargetConnectedSystemAttribute?.Name ?? string.Empty,
            Value = a.Value,
            Reason = a.NeedsDecisionReason,
            RemediationCount = a.RemediationCount,
            RejectedByConnectedSystemId = a.RejectedByConnectedSystemId,
            RejectedByConnectedSystemName = a.RejectedByConnectedSystemId.HasValue ? _connectedSystems.GetValueOrDefault(a.RejectedByConnectedSystemId.Value)?.Name : null,
            AnchoredByConnectedSystemId = a.AnchoredByConnectedSystemId,
            AnchoredByConnectedSystemName = a.AnchoredByConnectedSystemId.HasValue ? _connectedSystems.GetValueOrDefault(a.AnchoredByConnectedSystemId.Value)?.Name : null,
            Since = a.NeedsDecisionEnteredAt,
            RenameAllowedAt = allowed ? a.RenameAuthorisedAt : null,
            RenameAllowedBy = allowed ? a.RenameAuthorisedByName : null,
            SyncRuleId = rule?.Id ?? mapping?.SyncRuleId ?? 0,
            SyncRuleName = rule?.Name,
            SyncRuleMappingId = mapping?.Id ?? 0
        };
    }

    #endregion

    #region Configuration Changes Awaiting Synchronisation (#2615)

    private readonly List<ConfigurationChangeSynchronisation> _configurationChangeSynchronisations = [];
    private long _nextConfigurationChangeSynchronisationId = 1;

    /// <summary>
    /// Every configuration change recorded as awaiting synchronisation, claimed and applied ones included, in the order
    /// they were seeded.
    /// </summary>
    public IReadOnlyList<ConfigurationChangeSynchronisation> ConfigurationChangeSynchronisations => _configurationChangeSynchronisations;

    /// <summary>
    /// Records a configuration change awaiting synchronisation, as the saving side does in production (there the row is
    /// written through <c>IConnectedSystemRepository</c> to the same database; here the two sides are separate stores, so
    /// a test seeds it). A missing <see cref="ConfigurationChangeSynchronisation.Id"/> is numbered. A test simulates a
    /// change saved while a run is in flight by seeding from a per-object hook: the claim below sees only the rows that
    /// existed when it ran, exactly as a READ COMMITTED statement does.
    /// </summary>
    public ConfigurationChangeSynchronisation SeedConfigurationChangeSynchronisation(ConfigurationChangeSynchronisation change)
    {
        if (change.Id == 0)
            change.Id = _nextConfigurationChangeSynchronisationId++;
        else if (change.Id >= _nextConfigurationChangeSynchronisationId)
            _nextConfigurationChangeSynchronisationId = change.Id + 1;

        _configurationChangeSynchronisations.Add(change);
        return change;
    }

    public Task<IReadOnlyList<long>> GetConfigurationChangeSynchronisationIdsAwaitingAsync(int connectedSystemId)
    {
        IReadOnlyList<long> ids = _configurationChangeSynchronisations
            .Where(c => c.ConnectedSystemId == connectedSystemId && c.AppliedAt == null)
            .Select(c => c.Id)
            .ToList();
        return Task.FromResult(ids);
    }

    public Task<IReadOnlyList<ClaimedConfigurationChangeSynchronisation>> ClaimConfigurationChangeSynchronisationsAsync(int connectedSystemId, IReadOnlyCollection<long> eligibleIds, Guid runActivityId)
    {
        // Every eligible row still awaiting synchronisation, including one an earlier run claimed and never applied: that
        // claim is overwritten, as the production statement does. A row seeded after the caller read the eligible ids is
        // not among them and is left alone.
        var claimed = _configurationChangeSynchronisations
            .Where(c => c.ConnectedSystemId == connectedSystemId && c.AppliedAt == null && eligibleIds.Contains(c.Id))
            .ToList();
        foreach (var change in claimed)
            change.ClaimedByActivityId = runActivityId;

        return Task.FromResult<IReadOnlyList<ClaimedConfigurationChangeSynchronisation>>(
            claimed.Select(c => new ClaimedConfigurationChangeSynchronisation(c.Id, c.ConnectedSystemObjectTypeId)).ToList());
    }

    public Task<int> ApplyClaimedConfigurationChangeSynchronisationsAsync(Guid runActivityId)
    {
        var applied = _configurationChangeSynchronisations
            .Where(c => c.ClaimedByActivityId == runActivityId && c.AppliedAt == null)
            .ToList();
        var appliedAt = DateTime.UtcNow;
        foreach (var change in applied)
            change.AppliedAt = appliedAt;

        return Task.FromResult(applied.Count);
    }

    public Task<IReadOnlySet<int>> GetConnectedSystemObjectTypeIdsAwaitingSynchronisationAsync(int connectedSystemId)
    {
        IReadOnlySet<int> awaiting = _configurationChangeSynchronisations
            .Where(c => c.ConnectedSystemId == connectedSystemId && c.AppliedAt == null)
            .Select(c => c.ConnectedSystemObjectTypeId)
            .ToHashSet();
        return Task.FromResult(awaiting);
    }

    public Task<int> GetConnectedSystemObjectModifiedSinceOrOfTypesCountAsync(int connectedSystemId, DateTime modifiedSince, IReadOnlyCollection<int> objectTypeIds)
    {
        // Tests often build objects with only the Type navigation set, so read either (as the type filters do).
        var count = GetCsosForSystem(connectedSystemId)
            .Count(c => IsModifiedSince(c, modifiedSince) || objectTypeIds.Contains(c.TypeId != 0 ? c.TypeId : c.Type?.Id ?? 0));
        return Task.FromResult(count);
    }

    #endregion
}
