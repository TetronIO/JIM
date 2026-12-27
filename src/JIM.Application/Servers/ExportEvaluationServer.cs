// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using DynamicExpresso.Exceptions;
using JIM.Application.Expressions;
using JIM.Application.Localisation;
using JIM.Application.Interfaces;
using JIM.Application.Staging;
using JIM.Application.UniqueValues;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Expressions;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// Evaluates export rules and creates PendingExports when Metaverse Objects change.
/// Implements Q1 decision: evaluate exports immediately when MVO changes.
/// </summary>
public class ExportEvaluationServer
{
    private JimApplication Application { get; }
    private ISyncRepository SyncRepo { get; }
    private IExpressionEvaluator ExpressionEvaluator { get; }
    private ScopingEvaluationServer ScopingEvaluation { get; }

    /// <summary>
    /// The pure decision engine the outbound verdicts are being extracted into (#288). Stateless and
    /// zero-dependency by design, so constructed inline as <see cref="ExportExecutionServer"/> already does.
    /// </summary>
    private readonly ISyncEngine _syncEngine = new SyncEngine();

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package H): this preview session's own dry-run service and
    /// options, built lazily on first need (<see cref="EnsurePreviewUniqueValueGenerationServiceBuilt"/>). Used
    /// only by <see cref="BuildStagingPreviewEntryAsync"/>, which every outbound preview entry point
    /// (<see cref="EvaluateOutboundPreviewAsync"/>, <see cref="EvaluateOutboundPreviewForMaterialisedMvosAsync"/>)
    /// funnels through; a real (non-preview) evaluation never touches these fields. Scoped to this
    /// <see cref="ExportEvaluationServer"/> instance, which <c>SyncPreviewServer</c> constructs fresh per preview
    /// call and reuses for every Metaverse Object that call previews, so two objects previewed together that
    /// would collide on the same candidate are shown colliding, as a real run's process-wide reservation set
    /// would see them; nothing here survives past the preview call, and <see cref="UniqueValueResolveOptions.DryRun"/>
    /// means it writes nothing regardless.
    /// </summary>
    private UniqueValueGenerationServer? _previewUniqueValueGenerationServer;
    private UniqueValueResolveOptions? _previewUniqueValueResolveOptions;

    internal ExportEvaluationServer(JimApplication application, ISyncRepository syncRepo)
    {
        Application = application;
        SyncRepo = syncRepo;
        ExpressionEvaluator = new DynamicExpressoEvaluator();
        ScopingEvaluation = new ScopingEvaluationServer();
    }

    /// <summary>
    /// Builds a cache of export rules and CSO lookups for optimised batch evaluation.
    /// Call this once at the start of sync, then pass the cache to evaluation methods.
    /// Also loads target CSO attribute values for no-net-change detection during export evaluation.
    /// Every export rule's target system is included, the run's own source system among them: an
    /// outbound rule targeting the system being synchronised is evaluated like any other (#1284), and
    /// excluding the source here would blind the per-page CSO load, making every source-system object
    /// look unprovisioned and no-net-change detection impossible for it.
    /// </summary>
    /// <param name="preloadedSyncRules">Optional pre-loaded Synchronisation Rules to avoid redundant database query.</param>
    /// <param name="additionalTargetSystemIds">Optional Connected Systems whose Connected System Objects are loaded as well,
    /// though no enabled export rule targets them. A departing export rule is disabled before its recall runs, so its own
    /// system would otherwise be missing when it was the only enabled export rule targeting it (#3285). The rules evaluated
    /// are unchanged: this widens what is loaded, never what is treated as enabled.</param>
    /// <returns>A cache object to pass to evaluation methods.</returns>
    public async Task<ExportEvaluationCache> BuildExportEvaluationCacheAsync(
        List<SyncRule>? preloadedSyncRules = null,
        IEnumerable<int>? additionalTargetSystemIds = null)
    {
        // Use pre-loaded Synchronisation Rules if available, otherwise load from database
        var allSyncRules = preloadedSyncRules
            ?? await SyncRepo.GetAllSyncRulesAsync();

        var exportRules = allSyncRules
            .Where(sr => sr.Enabled && sr.Direction == SyncRuleDirection.Export)
            .ToList();

        var exportRulesByMvoTypeId = exportRules
            .GroupBy(sr => sr.MetaverseObjectTypeId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Every distinct target system, the run's source included (#1284)
        var targetSystemIds = exportRules
            .Select(sr => sr.ConnectedSystemId)
            .Concat(additionalTargetSystemIds ?? [])
            .Distinct()
            .ToList();

        // CsoLookup and CsoAttributeValues are now populated per-page via RefreshExportEvaluationCacheForPageAsync.
        // This avoids loading ALL target CSOs upfront, which at 100K+ objects consumes multiple GB of memory.
        var emptyCsoLookup = new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>();
        var emptyCsoAttributeValues = Array.Empty<ConnectedSystemObjectAttributeValue>()
            .ToLookup(x => (x.ConnectedSystemObject.Id, x.AttributeId));

        Log.Debug("BuildExportEvaluationCacheAsync: Cached {RuleCount} export rules across {TypeCount} MVO types for {SystemCount} target systems (CSO data loaded per-page)",
            exportRules.Count, exportRulesByMvoTypeId.Count, targetSystemIds.Count);

        // Taken over every export rule, disabled ones included: re-enabling a rule is one of the changes the scope
        // review drain must not clear flags across (#1925).
        var exportRulesReadWatermark = allSyncRules
            .Where(sr => sr.Direction == SyncRuleDirection.Export)
            .Select(sr => (DateTime?)(sr.LastUpdated ?? sr.Created))
            .Max();

        return new ExportEvaluationCache(exportRulesByMvoTypeId, emptyCsoLookup, emptyCsoAttributeValues, targetSystemIds)
        {
            ExportRulesReadWatermark = exportRulesReadWatermark,
            ConnectionCriteriaObjectTypeIds = exportRules.SelectMany(ScopingEvaluationServer.ConnectedObjectTypeIds).ToHashSet(),
            ExportTargetObjectTypeIds = exportRules.Select(sr => sr.ConnectedSystemObjectTypeId).ToHashSet(),
            ExportSettlingCutoffs = await GetExportSettlingCutoffsAsync(targetSystemIds),
            DisableAttributeNames = await GetDisableAttributeNamesAsync(exportRules)
        };
    }

    /// <summary>
    /// The attribute each Connected System disables an account through (#3356), read only for the systems a rule that
    /// re-enables returning people targets, so a run with no such rule reads nothing.
    /// </summary>
    private async Task<IReadOnlyDictionary<int, string>> GetDisableAttributeNamesAsync(IEnumerable<SyncRule> exportRules)
    {
        var names = new Dictionary<int, string>();
        foreach (var connectedSystemId in exportRules
            .Where(rule => rule is { OutboundDeprovisionAction: OutboundDeprovisionAction.Disable, ReEnableOnReturn: true })
            .Select(rule => rule.ConnectedSystemId)
            .Distinct())
        {
            try
            {
                if ((await Application.ConnectedSystems.GetConnectedSystemDisableMethodAsync(connectedSystemId))?.Attribute is { } attribute)
                    names[connectedSystemId] = attribute;
            }
            catch (NotSupportedException)
            {
                Log.Debug("GetDisableAttributeNamesAsync: No Connector exists for Connected System {ConnectedSystemId}, so how it disables an account is not known.", connectedSystemId);
            }
        }

        return names;
    }

    /// <summary>
    /// For each target Connected System whose Connector declares an export settling window (#3210), the instant settling
    /// is judged from for the run this cache serves: the moment it is built, less the window. One configuration-sized
    /// read of the targets' Connector Definitions, and none when no export rule is enabled; what each Connector declares
    /// is asked of the Connector itself (<see cref="ConnectedSystemServer.GetExportSettlingWindows"/>).
    /// </summary>
    private async Task<IReadOnlyDictionary<int, DateTime>> GetExportSettlingCutoffsAsync(IReadOnlyCollection<int> targetSystemIds)
    {
        if (targetSystemIds.Count == 0)
            return new Dictionary<int, DateTime>();

        var connectorDefinitionNames = await SyncRepo.GetConnectorDefinitionNamesAsync(targetSystemIds);
        var windows = Application.ConnectedSystems.GetExportSettlingWindows(connectorDefinitionNames);
        var builtAt = DateTime.UtcNow;
        var cutoffs = new Dictionary<int, DateTime>();
        foreach (var (connectedSystemId, window) in windows)
        {
            if (SyncEngine.GetExportSettlingCutoff(window, builtAt) is { } cutoff)
                cutoffs[connectedSystemId] = cutoff;
        }

        return cutoffs;
    }

    /// <summary>
    /// Rebuilds the per-page portions of the export evaluation cache (CsoLookup, CsoAttributeValues)
    /// for only the MVOs that changed in the current page. This bounds memory to page size rather than
    /// total dataset size, enabling sync of 100K+ objects without OOM.
    /// </summary>
    /// <param name="cache">The cache to refresh (rules and target system IDs are preserved).</param>
    /// <param name="mvoIds">MVO IDs from the current page's Pending Export evaluations.</param>
    public Task RefreshExportEvaluationCacheForPageAsync(
        ExportEvaluationCache cache,
        IEnumerable<Guid> mvoIds)
        => RefreshExportEvaluationCacheAsync(cache, mvoIds.ToList(), evaluations: null);

    /// <summary>
    /// Rebuilds the per-page portions of the export evaluation cache for a synchronisation page's export evaluations,
    /// loading each target group's member attribute only in part where the page's changes allow it (#2832).
    /// </summary>
    /// <remarks>
    /// A membership change stages only the members that changed, so no-net-change detection needs to know only whether
    /// the target holds those. <see cref="ExportEvaluationMemberLoadPlanner"/> decides which multi-valued reference
    /// attributes can be loaded with just those members' values; every other value is loaded whole, as
    /// <see cref="RefreshExportEvaluationCacheForPageAsync"/> loads it. The attributes loaded in part are recorded on
    /// <see cref="ExportEvaluationCache.PartiallyLoadedCsoAttributeValues"/>, and export evaluation fails rather than
    /// answer any other question from them.
    /// </remarks>
    /// <param name="cache">The cache to refresh (rules and target system IDs are preserved).</param>
    /// <param name="evaluations">The page's export evaluations: each Metaverse Object with the values it changed.</param>
    public Task RefreshExportEvaluationCacheForEvaluationsAsync(
        ExportEvaluationCache cache,
        IReadOnlyCollection<(MetaverseObject Mvo, IReadOnlyCollection<MetaverseObjectAttributeValue> ChangedAttributes)> evaluations)
        => RefreshExportEvaluationCacheAsync(cache,
            evaluations.Select(e => e.Mvo.Id).Where(id => id != Guid.Empty).Distinct().ToList(),
            evaluations);

    private async Task RefreshExportEvaluationCacheAsync(
        ExportEvaluationCache cache,
        List<Guid> mvoIdList,
        IReadOnlyCollection<(MetaverseObject Mvo, IReadOnlyCollection<MetaverseObjectAttributeValue> ChangedAttributes)>? evaluations)
    {
        cache.PartiallyLoadedCsoAttributeValues = [];

        // Connection criteria (#2021) read which named Object Types each object is joined to: one statement per page,
        // and none at all when no export rule has such a criterion.
        cache.Connections = cache.ConnectionCriteriaObjectTypeIds.Count == 0
            ? null
            : await SyncRepo.GetMetaverseObjectConnectionsAsync(mvoIdList, [.. cache.ConnectionCriteriaObjectTypeIds]);

        if (mvoIdList.Count == 0 || cache.TargetSystemIds.Count == 0)
        {
            cache.CsoLookup = new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>();
            cache.CsoAttributeValues = Array.Empty<ConnectedSystemObjectAttributeValue>()
                .ToLookup(x => (x.ConnectedSystemObject.Id, x.AttributeId));
            cache.CsoIdsWithPersistedPendingExports = [];
            cache.Coverage = [];
            return;
        }

        // Load only target CSOs joined to this page's MVOs (AsNoTracking via the repository method)
        cache.CsoLookup = await SyncRepo.GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(
            mvoIdList, cache.TargetSystemIds);

        // Load attribute values for only these CSOs
        var targetCsoIds = cache.CsoLookup.Values.Select(cso => cso.Id).ToList();
        if (targetCsoIds.Count > 0)
        {
            var memberQuestions = evaluations == null ? [] : ExportEvaluationMemberLoadPlanner.Plan(cache, evaluations);
            List<ConnectedSystemObjectAttributeValue> csoAttributeValues;
            using (var loadSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("LoadExportEvaluationCsoValues"))
            {
                loadSpan.SetTag("csoCount", targetCsoIds.Count);
                loadSpan.SetTag("partialAttributeCount", memberQuestions.Count);
                loadSpan.SetTag("askedMemberCount", memberQuestions.Sum(q => q.MetaverseObjectIds.Count));

                csoAttributeValues = memberQuestions.Count == 0
                    ? await SyncRepo.GetCsoAttributeValuesByCsoIdsAsync(targetCsoIds)
                    : await SyncRepo.GetCsoAttributeValuesForExportEvaluationAsync(targetCsoIds, memberQuestions);

                loadSpan.SetTag("valueCount", csoAttributeValues.Count);
                loadSpan.SetSuccess();
            }

            cache.PartiallyLoadedCsoAttributeValues = memberQuestions.ToDictionary(
                q => (q.ConnectedSystemObjectId, q.AttributeId), q => q.MetaverseObjectIds);
            cache.CsoAttributeValues = csoAttributeValues
                .ToLookup(av => (av.ConnectedSystemObject.Id, av.AttributeId));
            cache.CsoIdsWithPersistedPendingExports = await SyncRepo.GetConnectedSystemObjectIdsWithPendingExportsAsync(targetCsoIds);
            cache.Coverage = await SyncRepo.GetExportRuleCoveragesAsync(targetCsoIds);
        }
        else
        {
            cache.Coverage = [];
            cache.CsoAttributeValues = Array.Empty<ConnectedSystemObjectAttributeValue>()
                .ToLookup(x => (x.ConnectedSystemObject.Id, x.AttributeId));
            cache.CsoIdsWithPersistedPendingExports = [];
        }

        Log.Verbose("RefreshExportEvaluationCacheForPageAsync: Loaded {CsoCount} CSOs with attribute values for {MvoCount} MVOs across {SystemCount} target systems",
            cache.CsoLookup.Count, mvoIdList.Count, cache.TargetSystemIds.Count);
    }

    /// <summary>
    /// Prefetches export-matching candidates for a whole page of Metaverse Objects in one batch query
    /// per distinct (Connected System, Connected System Object Type, Object Matching Rule, attribute,
    /// data type, case sensitivity) combination on the page, instead of the one-database-round-trip-per-object
    /// cost <see cref="AttemptExportMatchingAsync"/> otherwise pays for every
    /// <see cref="OutboundStagingOutcome.ProvisionNewCso"/> verdict. Always starts from a fresh
    /// <see cref="ExportMatchCandidates"/>: candidates left over from a previous page must never be reused.
    /// <para>
    /// This is an optimisation only. The eligibility filter below mirrors exactly when
    /// <c>SyncEngine.ExportStaging.DecideOutboundStaging</c> reaches
    /// <see cref="OutboundStagingOutcome.ProvisionNewCso"/> (no existing Connected System Object for the
    /// pair, and the rule's Connected System is a genuine target with provisioning enabled). A pair the
    /// prefetch does not cover simply falls back to the correct, if slower,
    /// <see cref="ObjectMatchingServer.FindMatchingConnectedSystemObjectAsync"/>, so under-covering here is
    /// safe and over-covering is impossible by construction.
    /// </para>
    /// <para>
    /// Deliberately uncaught: per the Synchronisation Integrity rule that a hard failure beats continuing
    /// on unknown state, a failed prefetch must fail the page loudly rather than silently leaving every
    /// object on it to fall back to provisioning duplicates.
    /// </para>
    /// </summary>
    /// <param name="cache">The export evaluation cache to populate.
    /// <see cref="ExportEvaluationCache.ExportRulesByMvoTypeId"/>, <see cref="ExportEvaluationCache.TargetSystemIds"/>
    /// and <see cref="ExportEvaluationCache.CsoLookup"/> must already reflect the current page.</param>
    /// <param name="metaverseObjects">The page's Metaverse Objects to prefetch export-matching candidates for.</param>
    public async Task PrefetchExportMatchCandidatesForPageAsync(
        ExportEvaluationCache cache,
        IReadOnlyCollection<MetaverseObject> metaverseObjects)
    {
        var candidates = new ExportMatchCandidates();
        cache.ExportMatchCandidates = candidates;

        using var span = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("PrefetchExportMatchCandidates");
        span.SetTag("mvoCount", metaverseObjects.Count);

        var groups = new Dictionary<
            (int ConnectedSystemId, int ConnectedSystemObjectTypeId, int ObjectMatchingRuleId, string AttributeName, AttributeDataType DataType, bool CaseSensitive),
            HashSet<object>>();

        var coveredPairCount = 0;

        var mvoRulePairs = metaverseObjects
            .Where(mvo => mvo.Id != Guid.Empty && mvo.Type != null)
            .Select(mvo => (Mvo: mvo, Rules: cache.ExportRulesByMvoTypeId.GetValueOrDefault(mvo.Type!.Id)))
            .Where(pair => pair.Rules != null);

        foreach (var (mvo, rulesForType) in mvoRulePairs)
        {
            var eligibleRules = rulesForType!.Where(exportRule =>
                cache.TargetSystemIds.Contains(exportRule.ConnectedSystemId) &&
                exportRule.ProvisionToConnectedSystem == true &&
                !cache.CsoLookup.ContainsKey((mvo.Id, exportRule.ConnectedSystemId)));

            foreach (var exportRule in eligibleRules)
            {
                candidates.MarkCovered(mvo.Id, exportRule.Id);
                coveredPairCount++;

                // A rule computing its value with an expression has no attribute to query; it is answered from the run's
                // expression index instead (#2052).
                var resolvedForRule = _syncEngine.SelectExportMatchingRules(exportRule)
                    .Select(matchingRule => (MatchingRule: matchingRule, Resolved: ExportMatchingValue.Resolve(mvo, matchingRule)))
                    .Where(x => x.Resolved.Outcome == ExportMatchingOutcome.Resolved && x.Resolved.Expression == null);

                foreach (var (matchingRule, resolved) in resolvedForRule)
                {
                    var key = (exportRule.ConnectedSystemId, exportRule.ConnectedSystemObjectType.Id, matchingRule.Id,
                        resolved.ConnectedSystemAttributeName!, resolved.DataType, resolved.CaseSensitive);

                    if (!groups.TryGetValue(key, out var values))
                    {
                        values = [];
                        groups[key] = values;
                    }

                    // Every value the Metaverse Object holds is looked up (#2052).
                    values.UnionWith(resolved.Values);
                }
            }
        }

        var queryCount = 0;
        var candidateCount = 0;

        foreach (var (key, values) in groups)
        {
            var results = await SyncRepo.GetExportMatchCandidateIdsAsync(
                key.ConnectedSystemId, key.ConnectedSystemObjectTypeId, key.AttributeName, key.DataType, key.CaseSensitive, values);
            queryCount++;

            foreach (var (value, connectedSystemObjectId) in results)
            {
                candidates.AddCandidate(key.ObjectMatchingRuleId, value, connectedSystemObjectId);
                candidateCount++;
            }

            // And the objects already joined, so an account a Metaverse Object of another type holds is reported rather
            // than duplicated (#3391).
            var joined = await SyncRepo.GetExportMatchJoinedObjectsAsync(
                key.ConnectedSystemId, key.ConnectedSystemObjectTypeId, key.AttributeName, key.DataType, key.CaseSensitive, values);
            queryCount++;
            foreach (var (value, connectedSystemObjectId, metaverseObjectTypeId) in joined)
                candidates.AddJoined(key.ObjectMatchingRuleId, value, connectedSystemObjectId, metaverseObjectTypeId);
        }

        span.SetTag("coveredPairCount", coveredPairCount);
        span.SetTag("queryCount", queryCount);
        span.SetTag("candidateCount", candidateCount);
        span.SetSuccess();

        Log.Debug("PrefetchExportMatchCandidatesForPageAsync: {MvoCount} Metaverse Object(s), {CoveredCount} covered (Metaverse Object, export rule) pair(s), {QueryCount} batch queries, {CandidateCount} candidate(s) found",
            metaverseObjects.Count, coveredPairCount, queryCount, candidateCount);
    }

    /// <summary>
    /// Evaluates all export rules for an MVO that has changed and creates PendingExports.
    /// This is the main entry point called after inbound sync updates an MVO.
    /// </summary>
    /// <param name="mvo">The Metaverse Object that changed</param>
    /// <param name="changedAttributes">The attributes that changed on the MVO</param>
    /// <returns>List of PendingExports that were created</returns>
    public async Task<List<PendingExport>> EvaluateExportRulesAsync(
        MetaverseObject mvo,
        List<MetaverseObjectAttributeValue> changedAttributes)
    {
        var pendingExports = new List<PendingExport>();

        if (mvo.Type == null)
        {
            Log.Warning("EvaluateExportRulesAsync: MVO {MvoId} has no type set, cannot evaluate export rules", mvo.Id);
            return pendingExports;
        }

        // Get all enabled export rules for this MVO's object type. Rules targeting the system whose
        // synchronisation raised the change are evaluated like any other (#1284): circular sync is
        // prevented at value level by no-net-change detection (an echo of a value the target already
        // holds stages nothing), not by excluding the whole system, which silenced every legitimate
        // writeback into a source system. Q3's original whole-system skip is superseded; see
        // EvaluateExportRulesWithNoNetChangeDetectionAsync for the production path.
        var exportRules = await GetExportRulesForObjectTypeAsync(mvo.Type.Id);
        var connections = await ReadConnectionsAsync(mvo.Id, exportRules);

        var inScopeExportRules = new List<SyncRule>();
        foreach (var exportRule in exportRules)
        {
            // Check if MVO is in scope for this export rule
            if (!IsMvoInScopeForExportRule(mvo, exportRule, connections))
            {
                Log.Debug("EvaluateExportRulesAsync: MVO {MvoId} is not in scope for export rule {RuleName}",
                    mvo.Id, exportRule.Name);
                continue;
            }

            inScopeExportRules.Add(exportRule);
        }

        foreach (var exportRule in StandaloneExportRulesLoggingOverlaps(mvo, inScopeExportRules))
        {
            // Find or create the Pending Export for this MVO → target system
            var pendingExport = await CreateOrUpdatePendingExportAsync(mvo, exportRule, changedAttributes);
            if (pendingExport != null)
            {
                pendingExports.Add(pendingExport);
            }
        }

        return pendingExports;
    }

    /// <summary>
    /// Evaluates if an MVO has fallen out of scope for any export rules and handles deprovisioning.
    /// Called when MVO attributes change to check if scoping criteria no longer match.
    /// </summary>
    /// <param name="mvo">The Metaverse Object that changed</param>
    /// <param name="workingSet">Optional working set accumulating this run's staging decisions (#288 Phase 1a);
    /// when omitted, a local instance records for this call only.</param>
    /// <param name="existingPendingExports">Optional list of Pending Exports already staged for batch save this page (e.g. by
    /// drift detection), which a kept join's withdrawal looks in as well as the database (#3170).</param>
    /// <returns>List of PendingExports for deprovisioning actions</returns>
    public async Task<List<PendingExport>> EvaluateOutOfScopeExportsAsync(
        MetaverseObject mvo,
        ExportEvaluationWorkingSet? workingSet = null,
        List<PendingExport>? existingPendingExports = null)
    {
        workingSet ??= new ExportEvaluationWorkingSet();
        var pendingExports = new List<PendingExport>();

        if (mvo.Type == null)
        {
            Log.Warning("EvaluateOutOfScopeExportsAsync: MVO {MvoId} has no type set, cannot evaluate scope", mvo.Id);
            return pendingExports;
        }

        // Get all enabled export rules for this MVO's object type. Rules targeting the run's own
        // source system are included (#1284): scope-out is a state assertion, and skipping the source
        // silently left objects provisioned that the administrator's scoping said to deprovision.
        var exportRules = await GetExportRulesForObjectTypeAsync(mvo.Type.Id);
        var connections = await ReadConnectionsAsync(mvo.Id, exportRules);

        // Scope is decided for every rule first, as the cached evaluation decides it (#2822).
        var inScopeExportRules = exportRules.Where(exportRule => IsMvoInScopeForExportRule(mvo, exportRule, connections)).ToList();
        var managingRuleIdsBeforeExit = new Dictionary<Guid, int?>();
        var coverageReadForAccounts = new Dictionary<Guid, HashSet<int>>();

        foreach (var exportRule in exportRules.Except(inScopeExportRules))
        {
            // MVO is OUT of scope - check if there's an existing CSO to deprovision
            var existingCso = await SyncRepo.GetConnectedSystemObjectByMetaverseObjectIdAsync(mvo.Id, exportRule.ConnectedSystemId);

            if (existingCso == null)
            {
                // No CSO exists, nothing to deprovision
                continue;
            }

            // Who manages the account, read before any departing rule acts on it (#2826).
            var managingRuleIdBeforeExit = ManagingRuleIdBeforeExit(managingRuleIdsBeforeExit, existingCso);

            // The object retrieved is the Metaverse Object's only one in this system whatever its Object Type,
            // so it may not be the one this Rule targets (#1331). Deprovisioning an object this Rule never
            // owned would disconnect or delete another Rule's object, so skip; and skip QUIETLY (#1399),
            // because deprovisioning is always the duty of the Rule targeting the object's own type, and two
            // Rules with disjoint scopes sharing a Connected System make this encounter the configuration's
            // normal state, once per correctly provisioned object per sync. The in-scope staging path keeps
            // the #1331 report, which is where an overlapping-scope misconfiguration actually surfaces.
            var deprovisionConflict = DetectObjectTypeConflict(mvo, exportRule, existingCso);
            if (deprovisionConflict != null)
            {
                Log.Debug("EvaluateOutOfScopeExportsAsync: MVO {MvoId} is out of scope for rule {RuleName}, but its object " +
                    "in system {SystemId} is a '{ExistingType}', not this rule's '{TargetType}'; its own rule owns its lifecycle.",
                    mvo.Id, exportRule.Name, exportRule.ConnectedSystemId,
                    LogSanitiser.Sanitise(deprovisionConflict.ExistingObjectTypeName),
                    LogSanitiser.Sanitise(deprovisionConflict.TargetObjectTypeName));
                continue;
            }

            // The rule that manages the account decides whether it exists (#2826): an add-on rule leaving deprovisions nothing,
            // and the managing rule's exit is kept only by a rule that provisions, which takes the account over (#2822). An
            // account no export rule manages is kept by any rule still covering it.
            var coveringRuleIds = await GetCoveringRuleIdsAsync(null, existingCso, managingRuleIdBeforeExit, coverageReadForAccounts);
            if (SkipsDeprovisioningOnScopeExit(mvo, exportRule, existingCso, inScopeExportRules, managingRuleIdBeforeExit, coveringRuleIds, workingSet))
                continue;

            Log.Information("EvaluateOutOfScopeExportsAsync: MVO {MvoId} is out of scope for export rule {RuleName}. Handling deprovisioning for CSO {CsoId}",
                mvo.Id, exportRule.Name, existingCso.Id);

            // Provisioning that was never exported is cancelled outright, whichever recognised action the rule
            // carries: the object does not exist in the target system, so there is nothing there to delete and
            // nothing to leave behind disconnected.
            if (await TryCancelNeverExportedProvisioningOnScopeOutAsync(mvo, existingCso, exportRule, workingSet))
                continue;

            // Handle based on OutboundDeprovisionAction
            var pendingExport = await HandleOutboundDeprovisioningAsync(mvo, existingCso, exportRule, workingSet, cache: null, existingPendingExports);
            if (pendingExport != null)
            {
                pendingExports.Add(pendingExport);
            }
        }

        return pendingExports;
    }

    /// <summary>
    /// Optimised version of EvaluateExportRulesAsync that uses pre-cached data.
    /// Avoids O(N×M) database queries by using cached export rules and CSO lookups.
    /// </summary>
    /// <param name="mvo">The Metaverse Object that changed.</param>
    /// <param name="changedAttributes">The attributes that changed on the MVO.</param>
    /// <param name="cache">The pre-loaded cache from BuildExportEvaluationCacheAsync.</param>
    /// <returns>List of PendingExports that were created.</returns>
    public async Task<List<PendingExport>> EvaluateExportRulesAsync(
        MetaverseObject mvo,
        List<MetaverseObjectAttributeValue> changedAttributes,
        ExportEvaluationCache cache)
    {
        var pendingExports = new List<PendingExport>();

        if (mvo.Type == null)
        {
            Log.Warning("EvaluateExportRulesAsync: MVO {MvoId} has no type set, cannot evaluate export rules", mvo.Id);
            return pendingExports;
        }

        // Get export rules from cache instead of database query. Rules targeting the run's own source
        // system are evaluated like any other (#1284); see the class notes on circular sync prevention.
        if (!cache.ExportRulesByMvoTypeId.TryGetValue(mvo.Type.Id, out var exportRules))
        {
            // No export rules for this MVO type
            return pendingExports;
        }

        var inScopeExportRules = new List<SyncRule>();
        foreach (var exportRule in exportRules)
        {
            // Check if MVO is in scope for this export rule
            if (!IsMvoInScopeForExportRule(mvo, exportRule, cache.Connections))
            {
                Log.Debug("EvaluateExportRulesAsync: MVO {MvoId} is not in scope for export rule {RuleName}",
                    mvo.Id, exportRule.Name);
                continue;
            }

            inScopeExportRules.Add(exportRule);
        }

        foreach (var exportRule in StandaloneExportRulesLoggingOverlaps(mvo, inScopeExportRules))
        {
            // Find or create the Pending Export using cached CSO lookup
            var pendingExport = await CreateOrUpdatePendingExportAsync(mvo, exportRule, changedAttributes, cache);
            if (pendingExport != null)
            {
                pendingExports.Add(pendingExport);
            }
        }

        return pendingExports;
    }

    /// <summary>
    /// Evaluates export rules with no-net-change detection using target CSO attribute cache.
    /// Returns an ExportEvaluationResult that includes both Pending Exports and no-net-change statistics.
    /// No-net-change detection uses target CSO attributes from cache.CsoAttributeValues to avoid creating
    /// duplicate ADD operations for multi-valued attributes (e.g., group members that already exist).
    /// </summary>
    /// <param name="mvo">The Metaverse Object that changed.</param>
    /// <param name="changedAttributes">The attributes that changed on the MVO.</param>
    /// <param name="cache">The pre-loaded cache from BuildExportEvaluationCacheAsync (includes target CSO attributes).</param>
    /// <param name="deferSave">When true, Pending Exports are not saved to the database. The caller is responsible
    /// for batch saving the Pending Exports returned in the result. Default is false for backwards compatibility.</param>
    /// <param name="removedAttributes">Optional set of attribute values that were removed (for multi-valued attr handling).</param>
    /// <param name="existingPendingExports">Optional list of Pending Exports already staged for batch save (e.g., from drift detection).
    /// Used to merge attribute changes into existing PEs instead of creating duplicates for the same CSO.
    /// Export evaluation values take precedence over existing values on attribute conflicts.</param>
    /// <param name="recallSemantics">True for a recall, which updates existing accounts and never provisions, and in which an
    /// existing Delete export wins (reference recall #1003, a Synchronisation Rule's deletion, a Connected System's deletion).
    /// On its own a recall asserts nothing about who manages an object, so it takes no account over and records no coverage.</param>
    /// <param name="evaluatesScopeChange">True alongside <paramref name="recallSemantics"/> when the recall can move the Metaverse
    /// Object's scope for the export rules, as a synchronisation's own change does (a Connected System's or Synchronisation Rule's
    /// deletion, the stranded-value sweep): the hand-over of an account, the coverage record and the clearing of a rule's
    /// values from an account it no longer covers then run exactly as they do in a synchronisation, so the two cannot drift.
    /// Still never provisions.</param>
    /// <returns>ExportEvaluationResult containing Pending Exports and no-net-change counts.</returns>
    public async Task<ExportEvaluationResult> EvaluateExportRulesWithNoNetChangeDetectionAsync(
        MetaverseObject mvo,
        List<MetaverseObjectAttributeValue> changedAttributes,
        ExportEvaluationCache cache,
        bool deferSave = false,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes = null,
        List<PendingExport>? existingPendingExports = null,
        Dictionary<Guid, Dictionary<int, ResolvedRecallReference>>? preResolvedReferences = null,
        bool recallSemantics = false,
        bool evaluatesScopeChange = false)
    {
        var result = new ExportEvaluationResult();

        if (mvo.Type == null)
        {
            Log.Warning("EvaluateExportRulesWithNoNetChangeDetectionAsync: MVO {MvoId} has no type set, cannot evaluate export rules", mvo.Id);
            return result;
        }

        // Get export rules from cache instead of database query
        if (!cache.ExportRulesByMvoTypeId.TryGetValue(mvo.Type.Id, out var exportRules))
        {
            // No export rules for this MVO type
            return result;
        }

        var skippedDueToScope = 0;

        // Build the MVO attribute dictionary once for all export rules — avoids rebuilding
        // per-rule when the same MVO is evaluated against multiple export rules with expressions.
        Dictionary<string, object?>? mvAttributeDictionary = null;

        using var loopSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("EvaluateExportRuleLoop");
        loopSpan.SetTag("ruleCount", exportRules.Count);
        loopSpan.SetTag("mvoId", mvo.Id);

        // Rules targeting the run's own source system are evaluated like any other (#1284). Circular
        // sync is prevented at value level rather than by excluding the system: a flow whose value the
        // target Connected System Object already holds is dropped by no-net-change detection below, so
        // an echo of an imported value stages nothing, while a genuine writeback (a value the source
        // system does not hold, however it was derived) stages normally. The old whole-system skip
        // silenced every writeback into a source system, and consumed the triggering change with it.
        var inScopeExportRules = new List<SyncRule>();
        foreach (var exportRule in exportRules)
        {
            // Check if MVO is in scope for this export rule
            if (!IsMvoInScopeForExportRule(mvo, exportRule, cache.Connections))
            {
                Log.Debug("EvaluateExportRulesWithNoNetChangeDetectionAsync: MVO {MvoId} is not in scope for export rule {RuleName}",
                    mvo.Id, exportRule.Name);
                skippedDueToScope++;
                continue;
            }

            inScopeExportRules.Add(exportRule);

            // Record joined, non-PendingProvisioning target CSOs whose (Metaverse Object, export rule)
            // pair passed the scope gate, whether or not any attribute changes are staged below. The page
            // flush uses these to cancel stale Delete Pending Exports left by an earlier scope-out (#1018).
            // Reference recall is excluded: it is not a desired-state assertion for existence. An object two
            // rules overlap on still counts: it is wanted, so an earlier Delete must not go ahead.
            if (!recallSemantics &&
                cache.CsoLookup.TryGetValue((mvo.Id, exportRule.ConnectedSystemId), out var inScopeCso) &&
                inScopeCso.Status != ConnectedSystemObjectStatus.PendingProvisioning)
            {
                result.InScopeJoinedCsoIds.Add(inScopeCso.Id);
            }
        }

        // The rules covering the object in one Connected System and Object Type share the one Connected System Object it holds
        // there, so they stage into its one Pending Export together (#2826): the rule that manages the account, or would create
        // it, first, so every other rule's changes join its Create. An attribute two of them write is staged by neither and
        // reported; everything else they write still goes.
        var groups = SyncEngine.PlanExportGroups(inScopeExportRules,
            connectedSystemId => cache.CsoLookup.TryGetValue((mvo.Id, connectedSystemId), out var cso) ? cso : null);
        var overlaps = SyncEngine.DescribeExportRuleOverlaps(mvo, groups,
            connectedSystemId => cache.CsoLookup.TryGetValue((mvo.Id, connectedSystemId), out var cso) ? cso : null);
        foreach (var overlap in overlaps)
            LogExportRuleOverlap(overlap);
        result.RuleOverlaps.AddRange(overlaps);

        // An account whose managing rule no longer covers the object, with no provisioning rule to take it over, is being
        // deprovisioned by that rule (#2826): the add-on rules still covering the object stage nothing for it, and it is not
        // an account this evaluation wants kept, so an earlier Delete for it stands.
        foreach (var leavingAccount in inScopeExportRules
            .Select(rule => cache.CsoLookup.TryGetValue((mvo.Id, rule.ConnectedSystemId), out var account) ? account : null)
            .Where(account => SyncEngine.IsLeavingWithItsManagingRule(account, exportRules, inScopeExportRules))
            .Distinct()
            .ToList())
        {
            Log.Debug("EvaluateExportRulesWithNoNetChangeDetectionAsync: CSO {CsoId} is leaving with the export rule that manages it, " +
                "so the other rules covering MVO {MvoId} stage nothing for it.", leavingAccount!.Id, mvo.Id);
            result.InScopeJoinedCsoIds.Remove(leavingAccount.Id);
            groups.RemoveAll(group => group.ConnectedSystemId == leavingAccount.ConnectedSystemId &&
                                      group.ConnectedSystemObjectTypeId == leavingAccount.TypeId);
        }

        // An account the rule now covering the object did not provision is taken over when the rule that managed it no
        // longer covers the object (#2822): its join is re-pointed, and the covering rule's Attribute Flows stage below as
        // for any account it manages. Only each group's lead can take it over: the first rule there that provisions, since
        // the managing rule has left. Not on a recall, which asserts nothing about who manages an object.
        if (!recallSemantics || evaluatesScopeChange)
            await AdoptHandedOverObjectsAsync(mvo, cache, exportRules, inScopeExportRules, groups.Select(group => group.OrderedRules[0]).ToList(), existingPendingExports, result);

        // Which rules cover each of the object's accounts besides the one managing it (#2826): a rule starting to cover one
        // sends every attribute it writes, once. Not on a recall (unless it moves scope), and not where the page did not load the record (a caller
        // outside synchronisation), since a start can only be told from a steady state by reading it.
        var fullSends = (recallSemantics && !evaluatesScopeChange) || cache.Coverage == null
            ? null
            : RecordExportRuleCoverage(mvo, cache, exportRules, groups, result);

        // The Pending Export each account's group staged in this evaluation, so a recall's clears merge into it (#2826).
        var stagedForAccount = new Dictionary<Guid, PendingExport>();

        foreach (var group in groups)
        {
            // The Pending Export this group has staged so far in this evaluation, so the next rule's changes merge into it.
            PendingExport? groupPendingExport = null;
            // Whether it was staged by this evaluation (and so is reported whole through its own outcome) or came from the caller's batch.
            var groupPendingExportStagedHere = false;

            foreach (var exportRule in group.OrderedRules)
            {
                // Flatten the pre-resolved reference values for this rule's target system (reference recall, #908).
                IReadOnlyDictionary<Guid, ResolvedRecallReference>? preResolvedForSystem = null;
                if (preResolvedReferences != null)
                {
                    var forSystem = new Dictionary<Guid, ResolvedRecallReference>();
                    foreach (var (referencedMvoId, resolvedReference) in preResolvedReferences
                        .Select(kvp => (kvp.Key, Value: kvp.Value.TryGetValue(exportRule.ConnectedSystemId, out var value) ? value : null))
                        .Where(pair => pair.Value != null))
                    {
                        forSystem[referencedMvoId] = resolvedReference!;
                    }
                    preResolvedForSystem = forSystem;
                }

                // Find or create the Pending Export using cached CSO lookup, with no-net-change detection
                using (JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("CreateOrUpdatePendingExport")
                    .SetTag("ruleName", exportRule.Name ?? "unnamed")
                    .SetTag("targetSystem", exportRule.ConnectedSystem?.Name ?? exportRule.ConnectedSystemId.ToString()))
                {
                    var (pendingExport, mergedExistingPendingExport, provisioningCso, csoAlreadyCurrentCount) = await CreateOrUpdatePendingExportWithNoNetChangeAsync(
                        mvo, exportRule, changedAttributes, cache, deferSave, removedAttributes, existingPendingExports,
                        mvAttributeDictionary, preResolvedForSystem, recallSemantics, result.AttributeFlowErrors,
                        result.ObjectTypeConflicts, result.Withdrawals, result.ProvisioningMatchErrors,
                        groupPendingExport, group.ClashedAttributeIds,
                        stageEveryMapping: fullSends != null &&
                            cache.CsoLookup.TryGetValue((mvo.Id, exportRule.ConnectedSystemId), out var coveredAccount) &&
                            fullSends.Contains((coveredAccount.Id, exportRule.Id)),
                        appendedChanges: result.AppendedChanges,
                        groupPendingExportStagedHere: groupPendingExportStagedHere,
                        reEnableCoveringRules: recallSemantics ? null : group.OrderedRules);

                    result.CsoAlreadyCurrentCount += csoAlreadyCurrentCount;

                    if (pendingExport != null)
                    {
                        result.PendingExports.Add(pendingExport);
                        groupPendingExport = pendingExport;
                        groupPendingExportStagedHere = true;
                    }

                    // Merged into an already-staged Pending Export (#242): never added to PendingExports (it
                    // already belongs to the caller's batch and must not be queued a second time), but still
                    // reported so a generated export mapping's change merged into it gets resolved. One this group
                    // staged in this evaluation is already in PendingExports, and one merged into twice is reported once.
                    if (mergedExistingPendingExport != null)
                    {
                        if (!result.PendingExports.Contains(mergedExistingPendingExport) &&
                            !result.MergedExistingPendingExports.Contains(mergedExistingPendingExport))
                            result.MergedExistingPendingExports.Add(mergedExistingPendingExport);
                        if (groupPendingExport == null)
                        {
                            groupPendingExport = mergedExistingPendingExport;
                            groupPendingExportStagedHere = false;
                        }
                    }

                    // Collect provisioning CSOs for batch creation when deferSave is true, recording
                    // which export Synchronisation Rule caused each provisioning so the worker can
                    // attribute the Provisioned sync outcome to it (#1085).
                    if (provisioningCso != null)
                    {
                        result.ProvisioningCsosToCreate.Add(provisioningCso);
                        result.ProvisioningSyncRulesByCsoId[provisioningCso.Id] = exportRule;
                    }
                }
            }

            if (groupPendingExport?.ConnectedSystemObjectId is { } stagedAccountId)
                stagedForAccount[stagedAccountId] = groupPendingExport;
        }

        // The values a rule set to Recall its values wrote to an account it no longer covers, while the account stays, are
        // cleared (#2826). Only where the coverage record was read, as for a full send.
        if (fullSends != null)
            await StageExportRuleRecallsAsync(mvo, cache, exportRules, groups, stagedForAccount, deferSave, existingPendingExports, result);

        // An account created in this evaluation is covered by every rule of its group except the one creating it, whose
        // changes all join the Create, so nothing needs sending later.
        if (fullSends != null)
            RecordProvisionedAccountsCoverage(groups, result);

        // A cancelled provisioning is normally followed by the remaining rule's new account in the same evaluation. Where none
        // followed (a provisioning match error, an Object Type conflict), the cancellation may have left the Metaverse Object
        // with no connector, which the scope-out cancellation would have recorded, so record it here the same way (#3197).
        foreach (var cancelled in result.CancelledProvisionings.Where(c => !cache.CsoLookup.ContainsKey((mvo.Id, c.ConnectedSystemId))))
        {
            if (_syncEngine.ShouldMarkLastConnectorDisconnected(mvo, await CountRemainingConnectorsAsync(mvo)))
            {
                mvo.LastConnectorDisconnectedDate = DateTime.UtcNow;
                Log.Information("EvaluateExportRulesWithNoNetChangeDetectionAsync: MVO {MvoId} has no more connectors after cancelling the " +
                    "provisioning of CSO {CsoId}. LastConnectorDisconnectedDate set to {Date}", mvo.Id, cancelled.ConnectedSystemObjectId, mvo.LastConnectorDisconnectedDate);
            }
        }

        loopSpan.SetTag("skippedDueToScope", skippedDueToScope);
        loopSpan.SetTag("pendingExportsCreated", result.PendingExports.Count);
        loopSpan.SetSuccess();

        return result;
    }

    /// <summary>
    /// Compares, for each account the Metaverse Object holds in a system its export rules target, the rules now covering it
    /// besides the one managing it against the page's coverage record (#2826), and records what started and ended on
    /// <paramref name="result"/> for the page flush to write. Returns the (account, rule) pairs that must send every attribute
    /// they write: a rule starting to cover an account it has never written to, where the rule was created since the record
    /// began. A rule from before then records the coverage without sending, since it cannot tell a new account from one it
    /// has always covered. An account not created yet counts (#3209): what the rule writes goes into its Create while that is
    /// unsent, and behind it once it may have been sent, exactly as for an account that exists.
    /// </summary>
    /// <remarks>
    /// <paramref name="accountsToIgnore"/> names accounts the evaluation has set aside (a preview's cancelled Creates, which the
    /// run has already removed from its cache). The preview calls this with a throwaway result to learn the full sends and discards
    /// what it records.
    /// An account joined by an import rule has no managing export rule, so every export rule covering it is recorded. A
    /// disabled rule is not among <paramref name="exportRules"/>, so its record is left alone: switching a rule off pauses it.
    /// An account whose managing rule is deprovisioning it has no group left, so every recorded rule ends.
    /// </remarks>
    private static HashSet<(Guid ConnectedSystemObjectId, int SyncRuleId)> RecordExportRuleCoverage(MetaverseObject mvo,
        ExportEvaluationCache cache, IReadOnlyList<SyncRule> exportRules, IReadOnlyList<ExportGroupPlan> groups, ExportEvaluationResult result,
        IReadOnlySet<Guid>? accountsToIgnore = null)
    {
        var fullSends = new HashSet<(Guid ConnectedSystemObjectId, int SyncRuleId)>();
        var recordedAt = DateTime.UtcNow;
        var accounts = exportRules
            .Select(rule => rule.ConnectedSystemId)
            .Distinct()
            .Select(systemId => cache.CsoLookup.TryGetValue((mvo.Id, systemId), out var account) ? account : null)
            .OfType<ConnectedSystemObject>()
            .Where(account => accountsToIgnore == null || !accountsToIgnore.Contains(account.Id));

        foreach (var account in accounts)
        {
            var ruleIdsForAccount = exportRules
                .Where(rule => rule.ConnectedSystemId == account.ConnectedSystemId && rule.ConnectedSystemObjectTypeId == account.TypeId)
                .Select(rule => rule.Id)
                .ToHashSet();
            if (ruleIdsForAccount.Count == 0)
                continue;

            var group = groups.FirstOrDefault(g => g.ConnectedSystemId == account.ConnectedSystemId && g.ConnectedSystemObjectTypeId == account.TypeId);
            // The rule managing the account once this evaluation's hand-overs are applied: the run has already re-pointed the
            // account at the rule taking it over by now, whereas a preview mutates nothing, so both read it from the hand-overs.
            var managingRuleId = result.HandOvers.FirstOrDefault(handOver => handOver.ConnectedSystemObjectId == account.Id)?.CoveringSyncRuleId
                                 ?? SyncEngine.ManagingExportRuleId(account);
            var covering = group?.OrderedRules.Where(rule => rule.Id != managingRuleId).ToList() ?? [];
            var recorded = cache.Coverage!.TryGetValue(account.Id, out var held) ? held : [];

            foreach (var rule in covering.Where(rule => !recorded.Contains(rule.Id)))
            {
                result.CoverageStarted.Add(new ExportRuleCoverage { ConnectedSystemObjectId = account.Id, SyncRuleId = rule.Id, Recorded = recordedAt });
                if (rule.CoverageRecordedAt != null && AccountExistsOrIsBeingCreated(account))
                    fullSends.Add((account.Id, rule.Id));
            }

            // A rule that has just taken the account over (#2822) and was not covering it before has never written to it, so it
            // sends everything too; one that was covering it already has, and its row ends below as it now manages the account.
            var takenOverBy = group?.OrderedRules.FirstOrDefault(rule => rule.Id == managingRuleId &&
                result.HandOvers.Any(handOver => handOver.ConnectedSystemObjectId == account.Id));
            if (takenOverBy != null && !recorded.Contains(takenOverBy.Id) && takenOverBy.CoverageRecordedAt != null &&
                AccountExistsOrIsBeingCreated(account))
                fullSends.Add((account.Id, takenOverBy.Id));

            // An account no export rule manages keeps each rule's row until that rule's deprovisioning of it is settled (#3170):
            // a rule leaving the Metaverse Object's scope has not stopped being the rule that decides what becomes of the
            // account (a queued Delete may yet be switched to a Disconnect), so the scope-exit evaluation ends the row, and a
            // join break clears them all. Only a rule that has become the account's managing rule has its row ended here.
            result.CoverageEnded.AddRange(recorded
                .Where(ruleId => ruleIdsForAccount.Contains(ruleId) && covering.All(rule => rule.Id != ruleId) &&
                                 managingRuleId.HasValue)
                .Select(ruleId => (account.Id, ruleId)));
        }

        return fullSends;
    }

    /// <summary>
    /// Whether an account is one a rule starting to cover it sends its values to (#3209): one that exists, or one not created yet,
    /// whose Create takes them while unsent and carries them behind it once sent.
    /// </summary>
    private static bool AccountExistsOrIsBeingCreated(ConnectedSystemObject account) =>
        account.Status is ConnectedSystemObjectStatus.Normal or ConnectedSystemObjectStatus.PendingProvisioning;

    /// <summary>
    /// Clears, from each account the Metaverse Object holds that stays, what a rule set to Recall its values wrote there
    /// before it stopped covering the account (#2826; see <see cref="PlanExportRuleRecalls"/>). The clears are merged into
    /// the account's one Pending Export and recorded on <paramref name="result"/> for the worker to report.
    /// </summary>
    private async Task StageExportRuleRecallsAsync(MetaverseObject mvo, ExportEvaluationCache cache, IReadOnlyList<SyncRule> exportRules,
        IReadOnlyList<ExportGroupPlan> groups, Dictionary<Guid, PendingExport> stagedForAccount, bool deferSave,
        List<PendingExport>? existingPendingExports, ExportEvaluationResult result)
    {
        var pendingExportsOfAccountsNotCreatedYet = new Dictionary<Guid, PendingExport>();
        foreach (var account in FindAccountsNotCreatedYetToRecallFrom(mvo, cache, exportRules, groups, result.HandOvers))
        {
            var pendingExport = stagedForAccount.GetValueOrDefault(account.Id)
                ?? await ResolveExistingPendingExportForStagingDecisionAsync(account, existingPendingExports);
            if (pendingExport != null)
                pendingExportsOfAccountsNotCreatedYet[account.Id] = pendingExport;
        }

        foreach (var planned in PlanExportRuleRecalls(mvo, cache, exportRules, groups, result.HandOvers, pendingExportsOfAccountsNotCreatedYet))
        {
            // An account whose Create is provably unsent has nothing to recall: what the rule queued in the Create is withdrawn from
            // the Pending Export the evaluation already holds or reads, so the account is created without it (#3195). One whose
            // Create may have been sent takes the merge below like any account that exists (#3209), so a clear lands behind it.
            if (_syncEngine.IsProvisioningNeverExported(planned.Account, pendingExportsOfAccountsNotCreatedYet.GetValueOrDefault(planned.Account.Id)))
            {
                RecordWithdrawal(result.Withdrawals, planned.Account.Id, planned.Rule, mvo.Id,
                    await WithdrawQueuedChangesOfDepartedRuleAsync(planned.Account.Id, planned.Rule.Id, planned.Rule,
                        stagedForAccount.GetValueOrDefault(planned.Account.Id), cache, existingPendingExports, mvo.Id));
                continue;
            }

            // The clears and the withdrawal of what the rule queued are one merge into the account's one Pending Export (#3192).
            var (pendingExport, mergedExistingPendingExport, _, _) = await CreateOrUpdatePendingExportWithNoNetChangeAsync(
                mvo, planned.Rule, changedAttributes: [], cache, deferSave, existingPendingExports: existingPendingExports,
                withdrawals: result.Withdrawals,
                groupPendingExport: stagedForAccount.GetValueOrDefault(planned.Account.Id), recallChanges: planned.Changes,
                withdrawQueuedChangesOfRuleId: planned.Rule.Id, appendedChanges: result.AppendedChanges,
                groupPendingExportStagedHere: stagedForAccount.TryGetValue(planned.Account.Id, out var stagedHere) && result.PendingExports.Contains(stagedHere));

            if (pendingExport != null)
            {
                result.PendingExports.Add(pendingExport);
                stagedForAccount[planned.Account.Id] = pendingExport;
            }

            if (mergedExistingPendingExport != null && !result.PendingExports.Contains(mergedExistingPendingExport) &&
                !result.MergedExistingPendingExports.Contains(mergedExistingPendingExport))
                result.MergedExistingPendingExports.Add(mergedExistingPendingExport);

            if (planned.Changes.Count == 0)
                continue;

            result.Recalls.Add(planned.Describe(mvo.Id));
            Log.Information("Export evaluation: Recalled {Count} attribute value(s) export rule {RuleName} wrote to Connected System Object {CsoId} " +
                "for Metaverse Object {MvoId}; it no longer covers the object, and the account stays.",
                planned.Changes.Count, LogSanitiser.Sanitise(planned.Rule.Name), planned.Account.Id, mvo.Id);
        }
    }

    /// <summary>
    /// Stages, outside a synchronisation, the clearing changes recalling what <paramref name="exportRule"/> wrote to an account
    /// (#2826; a rule's deletion or a mapping's removal): merged into the account's one Pending Export and saved. Returns
    /// whether anything was staged.
    /// </summary>
    internal async Task<bool> StageExportRuleRecallAsync(MetaverseObject mvo, SyncRule exportRule,
        List<PendingExportAttributeValueChange> recallChanges, ExportEvaluationCache cache)
    {
        var appended = new List<PendingExportChangesAppended>();
        var (pendingExport, mergedExistingPendingExport, _, _) = await CreateOrUpdatePendingExportWithNoNetChangeAsync(
            mvo, exportRule, changedAttributes: [], cache, deferSave: false, recallChanges: recallChanges, appendedChanges: appended);
        return pendingExport != null || mergedExistingPendingExport != null || appended.Count > 0;
    }

    /// <summary>
    /// What each rule that has stopped covering an account the Metaverse Object holds that stays would clear from it, and
    /// have withdrawn from its Pending Export (#2826, #3192): an add-on rule the account's coverage record lists that no longer
    /// covers it, or the managing rule an account is handed over from. A rule set to Recall its values plans the clears; every
    /// such rule, whatever its Out-of-Scope Action, plans the withdrawal of what it queued and had not exported. The run stages
    /// both in one merge; the preview proposes them.
    /// </summary>
    /// <remarks>
    /// Ownership decides, never the account's values: an add-on rule recalls only from an account its coverage record lists,
    /// and only once that record is complete (its baseline has run), since coverage recorded before then may include accounts
    /// it never wrote to. A managing rule's ownership is its join, so a hand-over recalls whenever the rule is set to. An
    /// account being deprovisioned has no group left, so nothing is recalled from it: its Deprovisioning Action applies. A
    /// disabled rule is not among <paramref name="exportRules"/>, so it recalls nothing. Needs the coverage record loaded.
    /// An account not created yet whose Create is provably unsent holds nothing to recall (#3195): only the rule's queued changes
    /// in the Create are withdrawn, and a hand-over never names such an account, which is provisioned afresh (#3197). One whose
    /// Create may have been sent (<see cref="SyncEngine.MayHoldExportedValues"/>, #3209) is recalled from like an account that
    /// exists, the clears going behind the Create, for each attribute the Create carries or that is read as held
    /// (<see cref="SyncEngine.MayHoldValue"/>).
    /// </remarks>
    /// <param name="pendingExportsOfAccountsNotCreatedYet">The Pending Export of each account not created yet that
    /// <see cref="FindAccountsNotCreatedYetToRecallFrom"/> names, by Connected System Object id; an account with none is absent,
    /// which reads as a Create that was sent and confirmed away. The caller resolves them: the run from its batch and the
    /// database, the preview from the database alone.</param>
    internal static List<PlannedExportRuleRecall> PlanExportRuleRecalls(MetaverseObject mvo, ExportEvaluationCache cache,
        IReadOnlyList<SyncRule> exportRules, IReadOnlyList<ExportGroupPlan> groups, IEnumerable<ExportRuleHandOver> handOvers,
        IReadOnlyDictionary<Guid, PendingExport> pendingExportsOfAccountsNotCreatedYet, IReadOnlySet<Guid>? cancelledAccountIds = null)
    {
        if (cache.Coverage == null)
            return [];

        var accountsThatStay = AccountsThatStay(mvo, cache, groups, cancelledAccountIds);

        var planned = new List<PlannedExportRuleRecall>();
        foreach (var (group, account) in accountsThatStay)
        {
            var pendingExport = pendingExportsOfAccountsNotCreatedYet.GetValueOrDefault(account.Id);
            var accountMayHoldValues = SyncEngine.MayHoldExportedValues(account, pendingExport);

            // Every rule that has stopped covering the account is planned, whatever its Out-of-Scope Action (#3192): what it queued
            // for the account and had not exported is withdrawn under either. Only a rule set to Recall has clears to stage. A
            // hand-over counts only for an account that may hold values: one whose Create is unsent is provisioned afresh (#3197).
            planned.AddRange(RulesThatStoppedCovering(mvo, cache, exportRules, group, account, accountMayHoldValues ? handOvers : [])
                .Select(rule => new PlannedExportRuleRecall(account, rule, !accountMayHoldValues || rule.OutboundOutOfScopeAction != OutboundOutOfScopeAction.RecallValues
                    ? []
                    : SyncEngine.PlanExportRuleRecall(rule, group.OrderedRules, attributeId =>
                        SyncEngine.MayHoldValue(account, pendingExport, attributeId,
                            cache.CsoAttributeValues[(account.Id, attributeId)].Any() ||
                            cache.PartiallyLoadedCsoAttributeValues.ContainsKey((account.Id, attributeId)))))));
        }

        return planned;
    }

    /// <summary>
    /// The rules that have stopped covering an account that stays: an add-on rule the account's coverage record lists, once that
    /// record is complete, and the managing rule each of <paramref name="handOvers"/> names for it; never a rule still among the
    /// group's covering rules. Needs the coverage record loaded.
    /// </summary>
    private static List<SyncRule> RulesThatStoppedCovering(MetaverseObject mvo, ExportEvaluationCache cache, IReadOnlyList<SyncRule> exportRules,
        ExportGroupPlan group, ConnectedSystemObject account, IEnumerable<ExportRuleHandOver> handOvers)
    {
        var recorded = cache.Coverage!.TryGetValue(account.Id, out var held) ? held : [];
        var departedAddOns = exportRules.Where(rule => recorded.Contains(rule.Id) && rule.CoverageRecordedAt != null);
        var handedOverFrom = handOvers
            .Where(handOver => handOver.MetaverseObjectId == mvo.Id && handOver.ConnectedSystemObjectId == account.Id)
            .Select(handOver => exportRules.FirstOrDefault(rule => rule.Id == handOver.DepartedSyncRuleId))
            .OfType<SyncRule>();

        return [.. departedAddOns.Concat(handedOverFrom)
            .DistinctBy(rule => rule.Id)
            .Where(rule => rule.ConnectedSystemId == account.ConnectedSystemId && rule.ConnectedSystemObjectTypeId == account.TypeId &&
                           group.OrderedRules.All(covering => covering.Id != rule.Id))];
    }

    /// <summary>
    /// The accounts the Metaverse Object holds that stay, in a group that covers them (neither Obsolete nor being cancelled).
    /// </summary>
    private static IEnumerable<(ExportGroupPlan Group, ConnectedSystemObject Account)> AccountsThatStay(MetaverseObject mvo,
        ExportEvaluationCache cache, IReadOnlyList<ExportGroupPlan> groups, IReadOnlySet<Guid>? cancelledAccountIds) =>
        groups
            .Select(group => (Group: group, Account: cache.CsoLookup.TryGetValue((mvo.Id, group.ConnectedSystemId), out var account) ? account : null))
            .Where(pair => pair.Account is { Status: ConnectedSystemObjectStatus.Normal or ConnectedSystemObjectStatus.PendingProvisioning } &&
                           pair.Account.TypeId == pair.Group.ConnectedSystemObjectTypeId &&
                           cancelledAccountIds?.Contains(pair.Account.Id) != true)
            .Select(pair => (pair.Group, Account: pair.Account!));

    /// <summary>
    /// The accounts not created yet that <see cref="PlanExportRuleRecalls"/> needs the Pending Export of (#3209): those that stay
    /// and that a rule has stopped covering. Any other has no rule to recall from, so its Pending Export is not read, which keeps
    /// the read off the path of an account whose rules all still cover it.
    /// </summary>
    internal static List<ConnectedSystemObject> FindAccountsNotCreatedYetToRecallFrom(MetaverseObject mvo, ExportEvaluationCache cache,
        IReadOnlyList<SyncRule> exportRules, IReadOnlyList<ExportGroupPlan> groups, IEnumerable<ExportRuleHandOver> handOvers,
        IReadOnlySet<Guid>? cancelledAccountIds = null)
    {
        if (cache.Coverage == null)
            return [];

        return [.. AccountsThatStay(mvo, cache, groups, cancelledAccountIds)
            .Where(pair => pair.Account.Status == ConnectedSystemObjectStatus.PendingProvisioning &&
                           RulesThatStoppedCovering(mvo, cache, exportRules, pair.Group, pair.Account, handOvers).Count > 0)
            .Select(pair => pair.Account)];
    }

    /// <summary>
    /// Takes one step of the export rule coverage baseline (#2826): for the first enabled export rule whose existing coverage
    /// has not been recorded, records, for one page of the joined accounts in its Object Type, which are in its scope and
    /// managed by another rule (or by none, having been joined on import); and once the last page is done, marks the rule
    /// recorded, from when on an account it starts covering is sent everything it writes. Returns false when no rule is
    /// waiting, so there was nothing to do.
    /// </summary>
    /// <remarks>
    /// A rule that existed before the coverage record cannot tell an account it has always covered from one it starts to
    /// cover, so until this has run for it, coverage it starts is recorded without a full send. The Worker runs it while idle,
    /// a page per tick, so no synchronisation overlaps a page; one that runs between pages records the rule's coverage the
    /// same way, silently, since the rule is not yet marked. Recording a coverage already held changes nothing, so a page
    /// repeated after a restart is harmless.
    /// </remarks>
    public async Task<bool> AdvanceExportRuleCoverageBaselineAsync(ExportRuleCoverageBaselineCursor cursor, int pageSize)
        => (await AdvanceExportRuleCoverageBaselineStepAsync(cursor, pageSize)).Worked;

    /// <summary>
    /// Accounts the baseline looks at per step when it is finished in one go (#3170): a synchronisation page's worth, the
    /// size the Worker's idle-time recording uses, so a step reads and writes no more than a page of a run does and the
    /// progress callback is called about as often as a page of a run reports.
    /// </summary>
    public const int ExportRuleCoverageEnsurePageSize = 500;

    /// <summary>
    /// Finishes recording the existing coverage of every enabled export rule still waiting (#3170), before anything
    /// evaluates a scope exit or a Metaverse Object deletion. While a rule is waiting, an account no rule manages is left
    /// alone on scope exit, and on deletion it is left behind for good, because nothing records that the rule ever
    /// covered it. A no-op, costing one small count, when nothing is waiting.
    /// </summary>
    /// <remarks>
    /// It runs on this server's own repository, so a caller that has already read the rules on a context that tracks them
    /// (the Worker's) must call it on a JimApplication of its own, before reading them: a tracked rule is not refreshed
    /// from a later query, so the caller would still see <c>CoverageRecordedAt</c> null.
    /// </remarks>
    /// <param name="cancellationToken">Stops between pages.</param>
    /// <param name="onProgress">Called after each page with the accounts looked at so far; optional.</param>
    /// <param name="pageSize">Accounts per step.</param>
    public async Task<ExportRuleCoverageRecording> EnsureExportRuleCoverageRecordedAsync(CancellationToken cancellationToken = default,
        Func<int, Task>? onProgress = null, int pageSize = ExportRuleCoverageEnsurePageSize)
    {
        if (await SyncRepo.CountExportRulesAwaitingCoverageAsync() == 0)
            return default;

        var cursor = new ExportRuleCoverageBaselineCursor();
        var rulesRecorded = 0;
        var accountsLookedAt = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = await AdvanceExportRuleCoverageBaselineStepAsync(cursor, pageSize);
            if (!step.Worked)
                break;

            accountsLookedAt += step.AccountsLookedAt;
            if (step.RuleCompleted)
                rulesRecorded++;
            if (onProgress != null)
                await onProgress(accountsLookedAt);
        }

        Log.Information("EnsureExportRuleCoverageRecordedAsync: Recorded the existing coverage of {RuleCount} export rule(s) from {AccountCount} account(s)",
            rulesRecorded, accountsLookedAt);
        return new ExportRuleCoverageRecording(rulesRecorded, accountsLookedAt);
    }

    private readonly record struct CoverageBaselineStep(bool Worked, int AccountsLookedAt, bool RuleCompleted);

    private async Task<CoverageBaselineStep> AdvanceExportRuleCoverageBaselineStepAsync(ExportRuleCoverageBaselineCursor cursor, int pageSize)
    {
        var allSyncRules = await SyncRepo.GetAllSyncRulesAsync();
        var awaiting = allSyncRules
            .Where(rule => rule.Enabled && rule.Direction == SyncRuleDirection.Export && rule.CoverageRecordedAt == null)
            .OrderBy(rule => rule.Id)
            .ToList();
        if (awaiting.Count == 0)
        {
            cursor.SyncRuleId = null;
            return new CoverageBaselineStep(false, 0, false);
        }

        var rule = awaiting.FirstOrDefault(candidate => candidate.Id == cursor.SyncRuleId) ?? awaiting[0];
        if (rule.Id != cursor.SyncRuleId)
        {
            cursor.SyncRuleId = rule.Id;
            cursor.AfterConnectedSystemObjectId = Guid.Empty;
            Log.Information("AdvanceExportRuleCoverageBaselineAsync: Recording the accounts export rule {RuleName} already covers", LogSanitiser.Sanitise(rule.Name));
        }

        var page = await SyncRepo.GetJoinedConnectedSystemObjectPageAsync(rule.ConnectedSystemId, rule.ConnectedSystemObjectTypeId,
            cursor.AfterConnectedSystemObjectId, pageSize);
        if (page.Count > 0)
        {
            var coverages = await FindExistingCoverageAsync(rule, allSyncRules, page);
            await SyncRepo.AddExportRuleCoveragesAsync(coverages);
            cursor.AfterConnectedSystemObjectId = page[^1].ConnectedSystemObjectId;
            Log.Debug("AdvanceExportRuleCoverageBaselineAsync: Export rule {RuleName} covers {Covered} of {Accounts} accounts on this page",
                LogSanitiser.Sanitise(rule.Name), coverages.Count, page.Count);
        }

        var ruleCompleted = page.Count < pageSize;
        if (ruleCompleted)
        {
            await SyncRepo.MarkSyncRuleCoverageRecordedAsync(rule.Id, DateTime.UtcNow);
            cursor.SyncRuleId = null;
            Log.Information("AdvanceExportRuleCoverageBaselineAsync: Recorded the accounts export rule {RuleName} covers; an account it starts " +
                "covering from now on is sent every attribute it writes", LogSanitiser.Sanitise(rule.Name));
        }

        return new CoverageBaselineStep(true, page.Count, ruleCompleted);
    }

    /// <summary>
    /// The coverage <paramref name="rule"/> already has among one page of accounts in its Object Type (#2826): each account
    /// whose Metaverse Object is in its scope and which another rule manages, or none does.
    /// </summary>
    private async Task<List<ExportRuleCoverage>> FindExistingCoverageAsync(SyncRule rule, List<SyncRule> allSyncRules,
        List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)> page)
    {
        var mvoIds = page.Select(entry => entry.MetaverseObjectId).Distinct().ToList();
        var mvos = await SyncRepo.GetMetaverseObjectsByIdsNoTrackingAsync(mvoIds);
        var cache = await BuildExportEvaluationCacheAsync(allSyncRules);
        await RefreshExportEvaluationCacheForPageAsync(cache, mvoIds);

        var accountIds = page.Select(entry => entry.ConnectedSystemObjectId).ToHashSet();
        var recordedAt = DateTime.UtcNow;
        var coverages = new List<ExportRuleCoverage>();
        var candidates = mvos
            .Where(mvo => mvo.Type?.Id == rule.MetaverseObjectTypeId)
            .Select(mvo => (Mvo: mvo, Account: cache.CsoLookup.TryGetValue((mvo.Id, rule.ConnectedSystemId), out var account) ? account : null))
            .Where(candidate => candidate.Account != null && accountIds.Contains(candidate.Account.Id) &&
                                SyncEngine.ManagingExportRuleId(candidate.Account) != rule.Id)
            .Select(candidate => (candidate.Mvo, Account: candidate.Account!));
        foreach (var (mvo, account) in candidates)
        {
            bool inScope;
            try
            {
                inScope = IsMvoInScopeForExportRule(mvo, rule, cache.Connections);
            }
            catch (ScopingCriterionFailedException ex)
            {
                // Left unrecorded, the account is read as never covered, so the rule's next evaluation of it records the
                // coverage and sends what it writes: what any rule does on starting to cover an account.
                Log.Warning("AdvanceExportRuleCoverageBaselineAsync: Could not decide whether Metaverse Object {MvoId} is in the scope of " +
                    "export rule {RuleName}, so its coverage is not recorded: {Message}", mvo.Id, LogSanitiser.Sanitise(rule.Name), ex.Message);
                continue;
            }

            if (inScope)
                coverages.Add(new ExportRuleCoverage { ConnectedSystemObjectId = account.Id, SyncRuleId = rule.Id, Recorded = recordedAt });
        }

        return coverages;
    }

    /// <summary>
    /// Records the coverage of each account this evaluation is creating (#2826): every rule of its group but the one creating
    /// it. The page flush writes these once the accounts themselves exist.
    /// </summary>
    private static void RecordProvisionedAccountsCoverage(IReadOnlyList<ExportGroupPlan> groups, ExportEvaluationResult result)
    {
        var recordedAt = DateTime.UtcNow;
        var provisionedAccounts = result.ProvisioningCsosToCreate
            .Select(account => (Account: account, Group: groups.FirstOrDefault(g => g.ConnectedSystemId == account.ConnectedSystemId &&
                                                                                   g.ConnectedSystemObjectTypeId == account.TypeId)))
            .Where(provisioned => provisioned.Group != null)
            .Select(provisioned => (provisioned.Account, Group: provisioned.Group!))
            .ToList();
        foreach (var (account, group) in provisionedAccounts)
        {
            var creatingRuleId = SyncEngine.ManagingExportRuleId(account)
                ?? (result.ProvisioningSyncRulesByCsoId.TryGetValue(account.Id, out var creatingRule) ? creatingRule.Id : (int?)null);
            result.CoverageStarted.AddRange(group.OrderedRules
                .Where(rule => rule.Id != creatingRuleId)
                .Select(rule => new ExportRuleCoverage { ConnectedSystemObjectId = account.Id, SyncRuleId = rule.Id, Recorded = recordedAt }));
        }
    }

    /// <summary>
    /// Optimised version of EvaluateOutOfScopeExportsAsync that uses pre-cached data.
    /// Avoids O(N×M) database queries by using cached export rules and CSO lookups.
    /// </summary>
    /// <param name="mvo">The Metaverse Object that changed.</param>
    /// <param name="cache">The pre-loaded cache from BuildExportEvaluationCacheAsync.</param>
    /// <param name="workingSet">Optional working set accumulating this run's staging decisions (#288 Phase 1a);
    /// when omitted, a local instance records for this call only.</param>
    /// <param name="existingPendingExports">Optional list of Pending Exports already staged for batch save this page (e.g. by
    /// drift detection), which a kept join's withdrawal looks in as well as the database (#3170).</param>
    /// <returns>List of PendingExports for deprovisioning actions.</returns>
    public async Task<List<PendingExport>> EvaluateOutOfScopeExportsAsync(
        MetaverseObject mvo,
        ExportEvaluationCache cache,
        ExportEvaluationWorkingSet? workingSet = null,
        List<PendingExport>? existingPendingExports = null)
    {
        workingSet ??= new ExportEvaluationWorkingSet();
        var pendingExports = new List<PendingExport>();

        if (mvo.Type == null)
        {
            Log.Warning("EvaluateOutOfScopeExportsAsync: MVO {MvoId} has no type set, cannot evaluate scope", mvo.Id);
            return pendingExports;
        }

        // Get export rules from cache instead of database query. Rules targeting the run's own source
        // system are included (#1284): scope-out is a state assertion, and skipping the source silently
        // left objects provisioned that the administrator's scoping said to deprovision.
        if (!cache.ExportRulesByMvoTypeId.TryGetValue(mvo.Type.Id, out var exportRules))
        {
            // No export rules for this MVO type
            return pendingExports;
        }

        // Scope is decided for every rule first: an account the object leaves one rule's scope for stays when another rule
        // on the same system and Object Type still covers the object (#2822), which takes it over.
        var inScopeExportRules = exportRules.Where(exportRule => IsMvoInScopeForExportRule(mvo, exportRule, cache.Connections)).ToList();
        var managingRuleIdsBeforeExit = new Dictionary<Guid, int?>();
        var coverageReadForAccounts = new Dictionary<Guid, HashSet<int>>();

        foreach (var exportRule in exportRules.Except(inScopeExportRules))
        {

            // MVO is OUT of scope - check if there's an existing CSO to deprovision using cache
            var lookupKey = (mvo.Id, exportRule.ConnectedSystemId);
            if (!cache.CsoLookup.TryGetValue(lookupKey, out var existingCso))
            {
                // No CSO exists, nothing to deprovision
                continue;
            }

            // Who manages the account, read before any departing rule acts on it (#2826).
            var managingRuleIdBeforeExit = ManagingRuleIdBeforeExit(managingRuleIdsBeforeExit, existingCso);

            // The lookup carries no Object Type, so the object found may belong to a different Object Type
            // than this Rule targets (#1331). Deprovisioning an object this Rule never owned would disconnect
            // or delete another Rule's object, so skip; and skip QUIETLY (#1399), because deprovisioning is
            // always the duty of the Rule targeting the object's own type, and two Rules with disjoint scopes
            // sharing a Connected System make this encounter the configuration's normal state, once per
            // correctly provisioned object per sync. Reporting it here raised a warning RPEI against every
            // clean run of such a configuration. The in-scope staging path keeps the #1331 report, which is
            // where an overlapping-scope misconfiguration actually surfaces.
            var deprovisionConflict = DetectObjectTypeConflict(mvo, exportRule, existingCso);
            if (deprovisionConflict != null)
            {
                Log.Debug("EvaluateOutOfScopeExportsAsync: MVO {MvoId} is out of scope for rule {RuleName}, but its object " +
                    "in system {SystemId} is a '{ExistingType}', not this rule's '{TargetType}'; its own rule owns its lifecycle.",
                    mvo.Id, exportRule.Name, exportRule.ConnectedSystemId,
                    LogSanitiser.Sanitise(deprovisionConflict.ExistingObjectTypeName),
                    LogSanitiser.Sanitise(deprovisionConflict.TargetObjectTypeName));
                continue;
            }

            // The rule that manages the account decides whether it exists (#2826): an add-on rule leaving deprovisions nothing,
            // and the managing rule's exit is kept only by a rule that provisions, which takes the account over (#2822). An
            // account no export rule manages is kept by any rule still covering it.
            var coveringRuleIds = await GetCoveringRuleIdsAsync(cache, existingCso, managingRuleIdBeforeExit, coverageReadForAccounts);
            if (SkipsDeprovisioningOnScopeExit(mvo, exportRule, existingCso, inScopeExportRules, managingRuleIdBeforeExit, coveringRuleIds, workingSet))
                continue;

            Log.Information("EvaluateOutOfScopeExportsAsync: MVO {MvoId} is out of scope for export rule {RuleName}. Handling deprovisioning for CSO {CsoId}",
                mvo.Id, exportRule.Name, existingCso.Id);

            // Provisioning that was never exported is cancelled outright, whichever recognised action the rule
            // carries: the object does not exist in the target system, so there is nothing there to delete and
            // nothing to leave behind disconnected. The cache entry goes with the CSO, so nothing later in the
            // page can reuse an object that no longer exists.
            if (await TryCancelNeverExportedProvisioningOnScopeOutAsync(mvo, existingCso, exportRule, workingSet))
            {
                cache.CsoLookup.Remove(lookupKey);
                continue;
            }

            // Handle based on OutboundDeprovisionAction
            var pendingExport = await HandleOutboundDeprovisioningAsync(mvo, existingCso, exportRule, workingSet, cache, existingPendingExports);
            if (pendingExport != null)
            {
                pendingExports.Add(pendingExport);
            }
        }

        return pendingExports;
    }

    /// <summary>
    /// Handles deprovisioning based on the Synchronisation Rule's OutboundDeprovisionAction setting.
    /// The verdict comes from the pure engine (#288 extraction); this method is orchestration: apply the
    /// join-break mutations, withdraw an unsent Delete a Disconnect supersedes, persist, and stage the Delete
    /// export where the engine says so.
    /// </summary>
    private async Task<PendingExport?> HandleOutboundDeprovisioningAsync(
        MetaverseObject mvo,
        ConnectedSystemObject cso,
        SyncRule exportRule,
        ExportEvaluationWorkingSet workingSet,
        ExportEvaluationCache? cache = null,
        List<PendingExport>? existingPendingExports = null)
    {
        // A Disconnect needs the Pending Export already attached to the CSO: a Delete queued under an earlier Delete
        // action must be withdrawn, or left alone once sent (#1970). A Delete staged earlier in this run, for another
        // rule the object also left the scope of, is that rule's decision and stands (Delete beats Disconnect when rules
        // conflict, as for a deletion, #655), so only a Pending Export from before the run is consulted. For a Delete
        // action this is a verdict call only: the existing Pending Export is resolved inside the staging path, where
        // the engine is consulted again with it (a pure function, so the second call costs nothing).
        var existingPendingExport = exportRule.OutboundDeprovisionAction == OutboundDeprovisionAction.Disconnect &&
                                    !workingSet.TryGetStagedDeleteExport(cso.Id, out _)
            ? await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(cso.Id)
            : null;
        var decision = _syncEngine.DecideOutOfScopeDeprovisioning(exportRule, existingPendingExport);
        switch (decision.Action)
        {
            case OutOfScopeDeprovisioningAction.DeprovisioningAlreadySent:
                // The account is gone or going from the target system; the join stays until the confirming import
                // finishes the Delete, so nothing is reported as kept.
                Log.Information("HandleOutboundDeprovisioningAsync: Not disconnecting CSO {CsoId} from MVO {MvoId}: the rule now says Disconnect, " +
                    "but the Delete PendingExport {PendingExportId} queued for it has already been sent (status: {Status}); the confirming import finishes it",
                    cso.Id, mvo.Id, existingPendingExport!.Id, existingPendingExport.Status);
                return null;

            case OutOfScopeDeprovisioningAction.Disconnect:
                // Break the join between CSO and MVO, but leave CSO in the target system
                Log.Information("HandleOutboundDeprovisioningAsync: Disconnecting CSO {CsoId} from MVO {MvoId} (OutboundDeprovisionAction=Disconnect)",
                    cso.Id, mvo.Id);

                // The account stays, so a Delete still waiting to be sent must not remove it at the next export.
                if (decision.ExistingDeprovisioningToWithdraw is { } deleteToWithdraw)
                {
                    await SyncRepo.DeletePendingExportAsync(deleteToWithdraw);
                    Log.Information("HandleOutboundDeprovisioningAsync: Withdrew Delete PendingExport {PendingExportId} (status: {Status}) for CSO {CsoId}, " +
                        "queued while rule {RuleName} said Delete; the rule now says Disconnect, so the object stays in the target system",
                        deleteToWithdraw.Id, deleteToWithdraw.Status, cso.Id, exportRule.Name);
                }

                // A join an import rule made is the import rule's: while an enabled import rule still has the account in scope,
                // an export rule leaving scope cannot end it (#3170). Nothing is staged and no value is touched.
                var joinBreak = await JoinBreakEvaluator.DecideAsync(cso);
                if (joinBreak.Outcome != ExportJoinBreakOutcome.BreakJoin)
                {
                    // A kept join exports nothing: the rule stops covering the account, so what it queued while the object was in
                    // scope goes too. The export's sweep would keep it (the account is still joined and the rule still enabled).
                    await WithdrawDepartingRulesQueuedChangesAsync(cso, mvo, exportRule, workingSet, cache, existingPendingExports);
                    RecordJoinKept(workingSet, cso, mvo, exportRule, joinBreak);
                    return null;
                }

                // Break the join
                cso.MetaverseObject = null;
                cso.MetaverseObjectId = null;
                cso.ClearJoinRecord();

                // Remove from MVO's collection
                mvo.ConnectedSystemObjects.Remove(cso);

                // Update the CSO in the database
                await SyncRepo.UpdateConnectedSystemObjectAsync(cso);
                workingSet.RecordDisconnection(new OutboundDisconnection(cso.Id, cso.ConnectedSystemId, mvo.Id, exportRule.Id, exportRule.Name));

                // Was that the last connector? Counted from what is still joined, now the disconnect is written, not
                // from mvo.ConnectedSystemObjects, which holds only the connectors this run loaded (#2598).
                if (_syncEngine.ShouldMarkLastConnectorDisconnected(mvo, await CountRemainingConnectorsAsync(mvo)))
                {
                    mvo.LastConnectorDisconnectedDate = DateTime.UtcNow;
                    Log.Information("HandleOutboundDeprovisioningAsync: MVO {MvoId} has no more connectors. LastConnectorDisconnectedDate set to {Date}",
                        mvo.Id, mvo.LastConnectorDisconnectedDate);
                }

                return null; // No Pending Export needed for disconnect

            case OutOfScopeDeprovisioningAction.StageDeprovisioningExport:
                // Create (or reclaim) a Delete PendingExport for this CSO. The helper handles
                // the collision case where a previous export's PE is still attached to the CSO
                // because the next confirming import hasn't run yet to reconcile it away.
                Log.Information("HandleOutboundDeprovisioningAsync: Ensuring delete PendingExport for CSO {CsoId} (OutboundDeprovisionAction=Delete)",
                    cso.Id);

                var deletePendingExport = await EnsureDeprovisioningPendingExportAsync(cso, mvo.Id, exportRule, workingSet);
                // Recorded once the Delete is persisted, so the scope exit's report can name the rule that queued it (#1811).
                if (deletePendingExport != null)
                    workingSet.RecordDeprovisioningRule(cso.Id, exportRule);
                return deletePendingExport;

            default:
                Log.Warning("HandleOutboundDeprovisioningAsync: Unknown OutboundDeprovisionAction {Action} for rule {RuleName}",
                    exportRule.OutboundDeprovisionAction, exportRule.Name);
                return null;
        }
    }

    /// <summary>
    /// Withdraws the changes <paramref name="exportRule"/> queued for the account while the object was in its scope, now the
    /// object has left it and the join is kept (#3170), and records the withdrawal on <paramref name="workingSet"/> for the run
    /// to report. First from the page's staged Pending Exports (one drift detection staged earlier in the same page can
    /// carry the rule's change), then from a persisted one, whose lookup is skipped when the page's cache says the account
    /// has none. A Pending Export left with no changes is
    /// removed; only Update exports are touched, and never one a connector is executing right now.
    /// </summary>
    private async Task WithdrawDepartingRulesQueuedChangesAsync(
        ConnectedSystemObject cso,
        MetaverseObject mvo,
        SyncRule exportRule,
        ExportEvaluationWorkingSet workingSet,
        ExportEvaluationCache? cache,
        List<PendingExport>? existingPendingExports)
    {
        var withdrawn = new List<PendingExportAttributeValueChange>();

        var inMemory = existingPendingExports?.FirstOrDefault(pe => pe.ConnectedSystemObjectId == cso.Id);
        if (inMemory != null)
        {
            var selected = _syncEngine.SelectQueuedChangesOfDepartingRule(inMemory, exportRule.Id);
            if (selected.Count > 0)
            {
                var selectedIds = selected.Select(c => c.Id).ToHashSet();
                inMemory.AttributeValueChanges.RemoveAll(c => selectedIds.Contains(c.Id));
                withdrawn.AddRange(selected);

                var inMemoryRemoved = inMemory.AttributeValueChanges.Count == 0;
                if (inMemoryRemoved)
                    existingPendingExports!.Remove(inMemory);

                Log.Information("WithdrawDepartingRulesQueuedChangesAsync: Withdrew {Count} staged change(s) from the in-memory Pending Export for CSO {CsoId}, " +
                    "queued by rule {RuleName}; MVO {MvoId} left its scope and the join is kept, so nothing is exported for it{Removed}",
                    selected.Count, cso.Id, LogSanitiser.Sanitise(exportRule.Name), mvo.Id, inMemoryRemoved ? " (Pending Export removed)" : string.Empty);
            }
        }

        if (cache?.CsoIdsWithPersistedPendingExports == null || cache.CsoIdsWithPersistedPendingExports.Contains(cso.Id))
        {
            var persisted = await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(cso.Id);
            if (persisted != null)
            {
                var selected = _syncEngine.SelectQueuedChangesOfDepartingRule(persisted, exportRule.Id);
                if (selected.Count > 0)
                {
                    // Read before the writes below, which detach the persisted rows from the change tracker.
                    var selectedIds = selected.Select(c => c.Id).ToHashSet();
                    var removed = persisted.AttributeValueChanges.All(c => selectedIds.Contains(c.Id));
                    var pendingExportId = persisted.Id;

                    if (removed)
                    {
                        await SyncRepo.DeletePendingExportAsync(persisted);
                        cache?.CsoIdsWithPersistedPendingExports?.Remove(cso.Id);
                    }
                    else
                    {
                        await SyncRepo.AppendAttributeChangesToPendingExportAsync(pendingExportId, [], [.. selectedIds]);
                    }

                    withdrawn.AddRange(selected);
                    Log.Information("WithdrawDepartingRulesQueuedChangesAsync: Withdrew {Count} queued change(s) from Pending Export {PendingExportId} for CSO {CsoId}, " +
                        "queued by rule {RuleName}; MVO {MvoId} left its scope and the join is kept, so nothing is exported for it{Removed}",
                        selectedIds.Count, pendingExportId, cso.Id, LogSanitiser.Sanitise(exportRule.Name), mvo.Id,
                        removed ? " (Pending Export removed)" : string.Empty);
                }
            }
        }

        if (withdrawn.Count > 0)
            workingSet.RecordWithdrawal(new PendingExportChangesWithdrawal(cso.Id, exportRule.ConnectedSystemId, exportRule.Id, exportRule.Name, mvo.Id, withdrawn));
    }

    private ExportJoinBreakEvaluator? _joinBreakEvaluator;

    private ExportJoinBreakEvaluator JoinBreakEvaluator => _joinBreakEvaluator ??= new ExportJoinBreakEvaluator(SyncRepo, Application.ScopingEvaluation);

    /// <summary>
    /// Records that an export rule's deprovisioning left an import rule's join in place (#3170). When an import rule holds the
    /// account, the departing rule's coverage of it ends (its next evaluation finds the rule never covered it and does nothing);
    /// when JIM could not decide, the coverage stays so the next evaluation decides again.
    /// </summary>
    private static void RecordJoinKept(ExportEvaluationWorkingSet workingSet, ConnectedSystemObject account, MetaverseObject mvo,
        SyncRule exportRule, ExportJoinBreakDecision decision)
    {
        if (decision.Outcome == ExportJoinBreakOutcome.KeptByImportRule)
        {
            workingSet.RecordCoverageEnded(new ExportRuleCoverageEnd(account.Id, exportRule.Id));
            Log.Information("HandleOutboundDeprovisioningAsync: Keeping the join of CSO {CsoId} to MVO {MvoId}: import rule {ImportRuleName} still has it in scope, " +
                "so export rule {RuleName} leaving scope does not disconnect it", account.Id, mvo.Id,
                LogSanitiser.Sanitise(decision.HoldingImportRule!.Name), LogSanitiser.Sanitise(exportRule.Name));
        }
        else
        {
            Log.Warning("HandleOutboundDeprovisioningAsync: Keeping the join of CSO {CsoId} to MVO {MvoId}: JIM could not decide whether an import rule still has it " +
                "in scope, so export rule {RuleName} leaving scope does not disconnect it; the next evaluation decides again", account.Id, mvo.Id,
                LogSanitiser.Sanitise(exportRule.Name));
        }

        workingSet.RecordJoinKept(new ExportJoinKept(account.Id, account.ConnectedSystemId, mvo.Id, exportRule.Id, exportRule.Name,
            decision.HoldingImportRule?.Id, decision.HoldingImportRule?.Name));
    }

    /// <summary>
    /// How many Connected System Objects are still joined to <paramref name="mvo"/> in the store. Asked once a
    /// disconnect or deletion has been written, it is the number of connectors the object has left.
    /// </summary>
    private async Task<int> CountRemainingConnectorsAsync(MetaverseObject mvo)
        => (await SyncRepo.GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(mvo.Id)).Count;

    /// <summary>
    /// Scope-out form of the never-exported cancellation. The CSO here comes from the per-page cache, which also
    /// holds Pending Provisioning CSOs created earlier in the same page and not yet persisted (their Create is
    /// deferred to the page flush alongside them). Those have no persisted Pending Export, so the engine's verdict
    /// leaves them alone, and the flush's own reconciliation of deferred Creates against persisted Deletes unwinds
    /// them as it always has. A persisted, unsent Create is the proof both that nothing was exported and that the
    /// CSO itself is persisted and safe to remove here.
    /// </summary>
    /// <param name="workingSet">Records the cancellation once its deletes succeed, so the caller can report it
    /// as a <see cref="JIM.Models.Activities.ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled"/>
    /// outcome once the run finishes.</param>
    /// <returns>True when the provisioning was cancelled and no further deprovisioning applies.</returns>
    private async Task<bool> TryCancelNeverExportedProvisioningOnScopeOutAsync(
        MetaverseObject mvo,
        ConnectedSystemObject cso,
        SyncRule exportRule,
        ExportEvaluationWorkingSet workingSet)
    {
        if (cso.Status != ConnectedSystemObjectStatus.PendingProvisioning)
            return false;

        var existingPe = await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(cso.Id);
        if (existingPe == null || !ScopeOutCancelsNeverExportedProvisioning(cso, exportRule, existingPe))
            return false;

        await DeleteNeverExportedProvisioningAsync(mvo, cso);

        // Recorded only after both deletes succeed, so a failed batch write cannot leave the working set
        // claiming a cancellation that never happened.
        workingSet.RecordCancelledProvisioning(new CancelledProvisioning(cso.Id, cso.ConnectedSystemId, mvo.Id, cso.TypeId));

        Log.Information("TryCancelNeverExportedProvisioningOnScopeOutAsync: Cancelled never-exported provisioning of CSO {CsoId} in system {SystemId} for MVO {MvoId}: removed unsent Create Pending Export {PendingExportId} and the CSO; nothing was exported",
            cso.Id, cso.ConnectedSystemId, mvo.Id, existingPe.Id);

        // Was that the last connector? Counted from what is still joined, now the object is deleted (#2598).
        if (_syncEngine.ShouldMarkLastConnectorDisconnected(mvo, await CountRemainingConnectorsAsync(mvo)))
        {
            mvo.LastConnectorDisconnectedDate = DateTime.UtcNow;
            Log.Information("TryCancelNeverExportedProvisioningOnScopeOutAsync: MVO {MvoId} has no more connectors. LastConnectorDisconnectedDate set to {Date}",
                mvo.Id, mvo.LastConnectorDisconnectedDate);
        }

        return true;
    }

    /// <summary>
    /// Removes a never-exported provisioning: its unsent Create Pending Export, the Connected System Object's place on
    /// the Metaverse Object, and the Connected System Object itself. Shared by the scope-out cancellation and the
    /// in-scope one (the creating rule leaving while another provisioning rule still covers the object), so the two
    /// cannot drift.
    /// </summary>
    private async Task DeleteNeverExportedProvisioningAsync(MetaverseObject mvo, ConnectedSystemObject cso)
    {
        await SyncRepo.DeletePendingExportsByConnectedSystemObjectIdsAsync([cso.Id]);
        mvo.ConnectedSystemObjects.Remove(cso);
        cso.MetaverseObject = null;
        await SyncRepo.DeleteConnectedSystemObjectsAsync([cso]);
    }

    /// <summary>
    /// The scope-out cancellation verdict, shared by the real run and the outbound preview so the two cannot
    /// drift: the engine's never-exported verdict, and never under an unrecognised deprovisioning action, which
    /// does nothing at all (deprovisioning semantics are never guessed at;
    /// <see cref="HandleOutboundDeprovisioningAsync"/> surfaces the warning).
    /// </summary>
    private bool ScopeOutCancelsNeverExportedProvisioning(ConnectedSystemObject cso, SyncRule exportRule, PendingExport? existingPendingExport) =>
        _syncEngine.IsProvisioningNeverExported(cso, existingPendingExport) &&
        _syncEngine.DecideOutOfScopeDeprovisioning(exportRule, existingPendingExport: null).Action != OutOfScopeDeprovisioningAction.UnknownAction;

    /// <summary>
    /// Cancels the provisioning of every given CSO whose provisioning was provably never exported (per
    /// <see cref="ISyncEngine.IsProvisioningNeverExported"/>): removes its unsent Create Pending Export and the
    /// CSO itself, set-based. Callers must pass persisted CSOs only. The common case (no Pending Provisioning
    /// CSO among them) costs no query.
    /// </summary>
    /// <param name="csosByMvo">The candidate CSOs, keyed by the Metaverse Object each is joined to, so a
    /// cancellation can be recorded against the right Metaverse Object without a second lookup.</param>
    /// <param name="workingSet">Records each cancellation once its deletes succeed, so the caller can report it
    /// as a <see cref="JIM.Models.Activities.ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled"/>
    /// outcome once the run finishes.</param>
    /// <param name="callerName">The calling method's name, for the summary log line.</param>
    /// <returns>The ids of the CSOs cancelled, for the caller to exclude from any further deprovisioning.</returns>
    private async Task<HashSet<Guid>> CancelNeverExportedProvisioningAsync(
        IReadOnlyDictionary<Guid, List<ConnectedSystemObject>> csosByMvo,
        ExportEvaluationWorkingSet workingSet,
        string callerName)
    {
        var cancelledCsoIds = new HashSet<Guid>();
        var mvoIdByCsoId = new Dictionary<Guid, Guid>();
        var allCsos = new List<ConnectedSystemObject>();
        foreach (var (mvoId, csos) in csosByMvo)
        {
            foreach (var cso in csos)
            {
                mvoIdByCsoId[cso.Id] = mvoId;
                allCsos.Add(cso);
            }
        }

        var pendingProvisioningCsos = allCsos
            .Where(cso => cso.Status == ConnectedSystemObjectStatus.PendingProvisioning)
            .ToList();
        if (pendingProvisioningCsos.Count == 0)
            return cancelledCsoIds;

        var existingPesByCsoId = await SyncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(
            pendingProvisioningCsos.Select(cso => cso.Id).ToList());
        var csosToCancel = pendingProvisioningCsos
            .Where(cso => _syncEngine.IsProvisioningNeverExported(cso, existingPesByCsoId.GetValueOrDefault(cso.Id)))
            .ToList();
        if (csosToCancel.Count == 0)
            return cancelledCsoIds;

        cancelledCsoIds.UnionWith(csosToCancel.Select(cso => cso.Id));
        var cancelledPeCount = await SyncRepo.DeletePendingExportsByConnectedSystemObjectIdsAsync(cancelledCsoIds);
        await SyncRepo.DeleteConnectedSystemObjectsAsync(csosToCancel);

        // Recorded only after both deletes succeed, so a failed batch write cannot leave the working set
        // claiming a cancellation that never happened.
        foreach (var cso in csosToCancel)
            workingSet.RecordCancelledProvisioning(new CancelledProvisioning(cso.Id, cso.ConnectedSystemId, mvoIdByCsoId[cso.Id], cso.TypeId));

        Log.Information("{Caller}: Cancelled never-exported provisioning of {CsoCount} CSO(s): removed {PeCount} unsent Create Pending Export(s) and the CSO(s); nothing was exported",
            callerName, csosToCancel.Count, cancelledPeCount);
        Log.Debug("{Caller}: Cancelled never-exported provisioning for CSO ids {CsoIds}", callerName, cancelledCsoIds);

        return cancelledCsoIds;
    }

    /// <summary>
    /// Evaluates export rules for an MVO that is being deleted.
    /// Deprovisioning is driven by each matching export Synchronisation Rule's
    /// OutboundDeprovisionAction, regardless of the CSO's join type (issue #655).
    /// Stores the secondary external ID (e.g., DN for LDAP) in AttributeValueChanges
    /// so the delete export can be processed even after the CSO is deleted.
    /// Also disconnects CSOs from the MVO to prevent spurious sync processing.
    /// </summary>
    /// <param name="mvo">The Metaverse Object about to be deleted.</param>
    /// <param name="exportEvaluationCache">Optional pre-built cache carrying the export rules;
    /// when omitted, the enabled export Synchronisation Rules are loaded from the repository.</param>
    public async Task<List<PendingExport>> EvaluateMvoDeletionAsync(
        MetaverseObject mvo,
        ExportEvaluationCache? exportEvaluationCache = null,
        ExportEvaluationWorkingSet? workingSet = null)
        => await EvaluateMvoDeletionsAsync([mvo], exportEvaluationCache, workingSet);

    /// <summary>
    /// Set-based form of <see cref="EvaluateMvoDeletionAsync(MetaverseObject, ExportEvaluationCache?)"/>
    /// (issue #993): evaluates all the given MVOs' deletions with one CSO fetch, one existing
    /// Pending Export lookup, one bulk Pending Export replace/create, and one CSO disconnect
    /// statement, instead of several round trips per object. Per-object semantics are identical:
    /// delete Pending Exports are ensured for CSOs matched by an export Synchronisation Rule whose
    /// OutboundDeprovisionAction is Delete (issue #655; reusing an existing Delete PE, replacing
    /// any other change type), and every joined CSO is disconnected from its MVO.
    /// </summary>
    /// <param name="mvos">The Metaverse Objects about to be deleted.</param>
    /// <param name="exportEvaluationCache">Optional pre-built cache carrying the export rules;
    /// when omitted, the enabled export Synchronisation Rules are loaded from the repository.</param>
    /// <returns>The Delete Pending Exports for the CSOs whose export Synchronisation Rule action is
    /// Delete: newly created ones plus any existing Delete Pending Exports that were reused.</returns>
    public async Task<List<PendingExport>> EvaluateMvoDeletionsAsync(
        IReadOnlyCollection<MetaverseObject> mvos,
        ExportEvaluationCache? exportEvaluationCache = null,
        ExportEvaluationWorkingSet? workingSet = null)
    {
        // The working set accumulates this run's decisions so a later evaluation path touching the same CSO
        // consults a dictionary rather than reading this run's own writes back from the database (#288 Phase 1a).
        // Callers that evaluate once may omit it; the local instance then simply records and is discarded.
        workingSet ??= new ExportEvaluationWorkingSet();

        var pendingExports = new List<PendingExport>();
        if (mvos.Count == 0)
            return pendingExports;

        // One query for all CSOs joined to any of the MVOs (lean shape: external ID attribute
        // values only, which is all the delete PE stamping below needs).
        var csosByMvo = await SyncRepo.GetConnectedSystemObjectsForMvoDeletionAsync(
            mvos.Select(m => m.Id).ToList());
        if (csosByMvo.Count == 0)
            return pendingExports;

        // Issue #655: deprovisioning is driven by each matching export Synchronisation Rule's
        // OutboundDeprovisionAction, not by the CSO's join type. A rule matches a CSO on the full
        // (Connected System, Connected System Object Type, Metaverse Object Type) triple; Delete
        // wins when multiple matching rules disagree. CSOs with no matching rule, or whose rules
        // all say Disconnect, are still disconnected to prevent spurious sync processing after the
        // MVO is deleted, but nothing is exported to the Connected System.
        var exportRulesByMvoTypeId = exportEvaluationCache?.ExportRulesByMvoTypeId
            ?? await GetExportRulesByMvoTypeIdAsync();
        var mvoTypeIdsByMvoId = mvos.ToDictionary(m => m.Id, m => m.Type?.Id);

        // The fetched dictionary is iterated directly: its keys are exactly the given MVOs that
        // have joined CSOs, so no per-MVO lookup or implicit filtering is needed. The verdict per CSO comes
        // from the pure engine (#288 extraction); this loop is orchestration: resolve inputs, call, log, sort
        // the CSOs into their fates. The engine is called here without the existing Pending Export (verdict
        // only) and again below with it once the batch pre-read has run; it is a pure function, so the second
        // call costs nothing and keeps one implementation of the semantics.
        // An export rule has a say over an account no rule manages only if it has covered it (#3170): the coverage record of
        // every account concerned, in one statement for the batch. The deleted Metaverse Objects are not in a synchronisation
        // page's cache, so it is read here rather than from there.
        var coverageByCsoId = await SyncRepo.GetExportRuleCoveragesAsync(
            csosByMvo.Values.SelectMany(joined => joined).Select(cso => cso.Id).Distinct().ToList());
        IReadOnlyCollection<int> CoveringRuleIdsOf(ConnectedSystemObject cso) =>
            coverageByCsoId.TryGetValue(cso.Id, out var ruleIds) ? ruleIds : [];

        var csoIdsToDisconnect = new List<Guid>();
        var csosToDelete = new List<(ConnectedSystemObject Cso, Guid MvoId)>();
        // Accounts a Disconnect action leaves in place. Recorded on the working set only once the broken joins are
        // persisted below, so the run can report each one, naming the rule that decided it (#1811).
        var disconnectionsByRule = new List<OutboundDisconnection>();
        var disconnectedByRuleCount = 0;
        var noMatchingRuleCount = 0;

        // Provisioning that was never exported is cancelled outright, ahead of and regardless of the rules
        // below: the object does not exist in the target system, so neither a Delete nor a Disconnect means
        // anything about it.
        var cancelledCsoIds = await CancelNeverExportedProvisioningAsync(
            csosByMvo, workingSet, nameof(EvaluateMvoDeletionsAsync));

        foreach (var (mvoId, allJoinedCsos) in csosByMvo)
        {
            var joinedCsos = allJoinedCsos.Where(cso => !cancelledCsoIds.Contains(cso.Id)).ToList();

            if (!mvoTypeIdsByMvoId.TryGetValue(mvoId, out var mvoTypeId) || mvoTypeId == null)
            {
                mvoTypeId = null;
                Log.Warning("EvaluateMvoDeletionsAsync: MVO {MvoId} has no Type set; cannot match export Synchronisation Rules. Its CSOs will be disconnected only.",
                    mvoId);
            }

            foreach (var cso in joinedCsos)
            {
                csoIdsToDisconnect.Add(cso.Id);

                var verdict = _syncEngine.DecideMvoDeletionExport(cso, mvoTypeId, exportRulesByMvoTypeId, existingPendingExport: null, CoveringRuleIdsOf(cso));
                switch (verdict.Reason)
                {
                    case MvoDeletionExportReason.NoMetaverseObjectType:
                    case MvoDeletionExportReason.NoMatchingExportRule:
                        noMatchingRuleCount++;
                        workingSet.RecordDeleteDecision(cso.Id, verdict);
                        Log.Debug("EvaluateMvoDeletionsAsync: No export Synchronisation Rule matches CSO {CsoId} (system {SystemId}, object type {TypeId}); disconnecting only",
                            cso.Id, cso.ConnectedSystemId, cso.TypeId);
                        continue;
                    case MvoDeletionExportReason.NoCoveringExportRule:
                        // No rule manages the account and none that matches it has covered it, so none has a say: the account is
                        // only disconnected. A rule whose Deprovisioning Action would have deleted or disabled it is recorded as
                        // having left it alone, for the run's summary.
                        noMatchingRuleCount++;
                        workingSet.RecordDeleteDecision(cso.Id, verdict);
                        foreach (var rule in exportRulesByMvoTypeId[mvoTypeId!.Value].Where(rule =>
                                     rule.ConnectedSystemId == cso.ConnectedSystemId && rule.ConnectedSystemObjectTypeId == cso.TypeId &&
                                     rule.OutboundDeprovisionAction is OutboundDeprovisionAction.Delete or OutboundDeprovisionAction.Disable))
                            workingSet.RecordNeverCoveredAccount(new NeverCoveredAccount(cso.Id, rule.Id, rule.Name));
                        Log.Debug("EvaluateMvoDeletionsAsync: No export Synchronisation Rule that matches CSO {CsoId} (system {SystemId}, object type {TypeId}) has covered it, " +
                            "and none manages it; none has a say over it, so disconnecting only",
                            cso.Id, cso.ConnectedSystemId, cso.TypeId);
                        continue;
                    case MvoDeletionExportReason.MatchingRulesDeclineDeletion:
                        disconnectedByRuleCount++;
                        workingSet.RecordDeleteDecision(cso.Id, verdict);
                        disconnectionsByRule.Add(new OutboundDisconnection(
                            cso.Id, cso.ConnectedSystemId, mvoId, verdict.WinningRule!.Id, verdict.WinningRule.Name));
                        Log.Debug("EvaluateMvoDeletionsAsync: CSO {CsoId} matches export Synchronisation Rule(s) whose action is Disconnect; disconnecting only",
                            cso.Id);
                        continue;
                }

                if (verdict.RulesConflicted)
                {
                    Log.Information("EvaluateMvoDeletionsAsync: {RuleCount} export Synchronisation Rules match CSO {CsoId} with conflicting deprovisioning actions; {Action} wins via rule '{RuleName}'",
                        verdict.MatchingRuleCount, cso.Id, verdict.ExportChangeType, LogSanitiser.Sanitise(verdict.WinningRule!.Name));
                }

                Log.Information("EvaluateMvoDeletionsAsync: Staging {ChangeType} Pending Export for CSO {CsoId} (join type {JoinType}) per export Synchronisation Rule '{RuleName}'",
                    verdict.ExportChangeType, cso.Id, cso.JoinType, LogSanitiser.Sanitise(verdict.WinningRule!.Name));
                csosToDelete.Add((cso, mvoId));
            }
        }

        if (csosToDelete.Count > 0)
        {
            // Delete-PE collision policy, set-based. PendingExports has a unique index on
            // ConnectedSystemObjectId, so only one PE per CSO is allowed: an existing Delete PE
            // is reused; any other change type is deleted and replaced with a Delete PE (the same
            // policy EnsureDeprovisioningPendingExportAsync applies on the singular path).
            var existingPesByCsoId = await SyncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(
                csosToDelete.Select(p => p.Cso.Id).ToList());

            var replacedPeCsoIds = new List<Guid>();
            var newPendingExports = new List<PendingExport>();
            foreach (var (cso, mvoId) in csosToDelete)
            {
                // The definitive decision, now that the existing Pending Export is known; recorded in the
                // working set so anything else this run asks about the CSO gets this answer without a query.
                // A Delete Pending Export this run already staged (working set) takes precedence over the
                // batched pre-read: it is this run's own write, and by construction the reuse case.
                var existingPe = workingSet.TryGetStagedDeleteExport(cso.Id, out var stagedPe)
                    ? stagedPe
                    : existingPesByCsoId.GetValueOrDefault(cso.Id);
                var decision = _syncEngine.DecideMvoDeletionExport(
                    cso, mvoTypeIdsByMvoId[mvoId], exportRulesByMvoTypeId, existingPe, CoveringRuleIdsOf(cso));
                workingSet.RecordDeleteDecision(cso.Id, decision);

                if (decision.ExistingPendingExportToReuse is { } reusedPe)
                {
                    Log.Information("EvaluateMvoDeletionsAsync: Delete PendingExport {ExistingPeId} already exists for CSO {CsoId} (status: {Status}). Reusing.",
                        reusedPe.Id, cso.Id, reusedPe.Status);
                    workingSet.RecordStagedDeleteExport(cso.Id, reusedPe);
                    workingSet.RecordDeprovisioningRule(cso.Id, decision.WinningRule!);
                    pendingExports.Add(reusedPe);
                    continue;
                }

                if (decision.MustReplaceExistingPendingExport)
                {
                    Log.Information("EvaluateMvoDeletionsAsync: Replacing existing {ChangeType} PendingExport {ExistingPeId} for CSO {CsoId} with a {NewChangeType} PE",
                        existingPe!.ChangeType, existingPe.Id, cso.Id, decision.ExportChangeType);
                    replacedPeCsoIds.Add(cso.Id);
                }

                // The secondary external ID (e.g. DN for LDAP) was captured on the decision, because the CSO
                // is disconnected right after this and may be deleted by housekeeping before the export runs;
                // connectors like LDAP need the DN preserved on the PE to perform the actual delete.
                var attributeValueChanges = new List<PendingExportAttributeValueChange>();
                if (decision.SecondaryExternalIdAttribute != null && decision.SecondaryExternalIdValue != null)
                {
                    attributeValueChanges.Add(new PendingExportAttributeValueChange
                    {
                        Id = TimeOrderedIds.New(),
                        Attribute = decision.SecondaryExternalIdAttribute,
                        AttributeId = decision.SecondaryExternalIdAttribute.Id,
                        StringValue = decision.SecondaryExternalIdValue,
                        ChangeType = PendingExportAttributeChangeType.Update,
                        SyncRuleId = decision.WinningRule?.Id,
                        SyncRuleName = decision.WinningRule?.Name
                    });

                    Log.Debug("EvaluateMvoDeletionsAsync: Will store secondary external ID '{Value}' (attr {AttrName}) on delete PE for CSO {CsoId}",
                        LogSanitiser.Sanitise(decision.SecondaryExternalIdValue), decision.SecondaryExternalIdAttribute.Name, cso.Id);
                }
                else
                {
                    Log.Warning("EvaluateMvoDeletionsAsync: CSO {CsoId} has no secondary external ID - delete export may fail if CSO is deleted before export",
                        cso.Id);
                }

                // Only set the FK property (ConnectedSystemObjectId), NOT the navigation property,
                // matching EnsureDeprovisioningPendingExportAsync.
                var pendingExport = new PendingExport
                {
                    Id = TimeOrderedIds.New(),
                    ConnectedSystemId = cso.ConnectedSystemId,
                    ConnectedSystemObjectId = cso.Id,
                    ChangeType = decision.ExportChangeType,
                    Status = PendingExportStatus.Pending,
                    SourceMetaverseObjectId = mvoId,
                    CreatedAt = DateTime.UtcNow
                };
                foreach (var avc in attributeValueChanges)
                    pendingExport.AttributeValueChanges.Add(avc);

                newPendingExports.Add(pendingExport);
                Log.Information("EvaluateMvoDeletionsAsync: {ChangeType} PendingExport {ExportId} staged for CSO {CsoId} in system {SystemId}",
                    pendingExport.ChangeType, pendingExport.Id, cso.Id, cso.ConnectedSystemId);
            }

            if (replacedPeCsoIds.Count > 0)
                await SyncRepo.DeletePendingExportsByConnectedSystemObjectIdsAsync(replacedPeCsoIds);

            if (newPendingExports.Count > 0)
            {
                await SyncRepo.CreatePendingExportsAsync(newPendingExports);
                pendingExports.AddRange(newPendingExports);

                // Recorded after the bulk create succeeds, so a failed write cannot leave the working set
                // claiming Pending Exports that were never persisted (the per-MVO fallback re-evaluates with
                // this same working set and must not reuse a phantom).
                foreach (var newPendingExport in newPendingExports)
                {
                    var newPendingExportCsoId = newPendingExport.ConnectedSystemObjectId!.Value;
                    workingSet.RecordStagedDeleteExport(newPendingExportCsoId, newPendingExport);
                    if (workingSet.TryGetDeleteDecision(newPendingExportCsoId, out var stagingDecision) && stagingDecision.WinningRule != null)
                        workingSet.RecordDeprovisioningRule(newPendingExportCsoId, stagingDecision.WinningRule);
                }
            }
        }

        // Disconnect every joined CSO from its MVO in one statement, to prevent spurious sync
        // processing after the MVOs are deleted. The confirming import will mark target CSOs as
        // Obsolete when the objects are deleted from the target.
        if (csoIdsToDisconnect.Count > 0)
        {
            await SyncRepo.DisconnectConnectedSystemObjectsAsync(csoIdsToDisconnect);
            Log.Information("EvaluateMvoDeletionsAsync: Disconnected {CsoCount} CSO(s) across {MvoCount} MVO(s); {PeCount} delete Pending Export(s) ensured, {ByRuleCount} disconnect-only by rule action, {NoRuleCount} with no matching export Synchronisation Rule",
                csoIdsToDisconnect.Count, mvos.Count, pendingExports.Count, disconnectedByRuleCount, noMatchingRuleCount);

            // Only now that the broken joins are persisted: the accounts a Disconnect action left in place.
            foreach (var disconnection in disconnectionsByRule)
                workingSet.RecordDisconnection(disconnection);
        }

        return pendingExports;
    }

    /// <summary>
    /// Loads all enabled export Synchronisation Rules grouped by Metaverse Object Type ID.
    /// Fallback for deletion-evaluation callers with no <see cref="ExportEvaluationCache"/>
    /// (the housekeeping grace-period path); sync task processors pass their run-scoped cache.
    /// </summary>
    private async Task<Dictionary<int, List<SyncRule>>> GetExportRulesByMvoTypeIdAsync()
    {
        var allSyncRules = await SyncRepo.GetAllSyncRulesAsync();
        return allSyncRules
            .Where(sr => sr.Enabled && sr.Direction == SyncRuleDirection.Export)
            .GroupBy(sr => sr.MetaverseObjectTypeId)
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    /// <summary>
    /// Creates a Delete PendingExport for the given CSO, handling collisions with any
    /// existing PendingExport already attached to that CSO.
    /// </summary>
    /// <remarks>
    /// PendingExports has a unique index on ConnectedSystemObjectId (filtered NOT NULL),
    /// so only one PE per CSO is allowed at a time. After a successful export the PE row
    /// stays attached to the CSO until the next import on the target system reconciles
    /// it away; if a sync fires the deprovision cascade or an MVO deletion in that window
    /// (overlapping schedules, late or failed imports), a naive insert hits the unique
    /// constraint. This helper centralises the collision policy so every Delete-PE-creation
    /// path observes it: if an existing Delete PE is found it's reused; any other change
    /// type is deleted and replaced with the Delete PE.
    /// </remarks>
    /// <param name="cso">The CSO to deprovision.</param>
    /// <param name="sourceMetaverseObjectId">The MVO that triggered the deprovisioning, recorded on the PE for causality tracing.</param>
    /// <param name="exportRule">The export Synchronisation Rule whose Delete action asked for this, consulted
    /// (via the pure engine) for the collision policy once the existing Pending Export is known.</param>
    /// <param name="workingSet">The run's working set, consulted for a Delete Pending Export this run already
    /// staged for the CSO before the per-object database read is paid (#288 Phase 1a).</param>
    /// <param name="attributeValueChanges">
    /// Optional attribute value changes to attach to a freshly-created PE (for example, the
    /// secondary external ID so a connector can still resolve the target DN after the CSO
    /// is detached from the MVO). Ignored when reusing an existing Delete PE.
    /// </param>
    /// <returns>The Delete PendingExport for the CSO — either the existing one reused, or a newly created one.</returns>
    private async Task<PendingExport> EnsureDeprovisioningPendingExportAsync(
        ConnectedSystemObject cso,
        Guid sourceMetaverseObjectId,
        SyncRule exportRule,
        ExportEvaluationWorkingSet workingSet,
        List<PendingExportAttributeValueChange>? attributeValueChanges = null)
    {
        // This run's own writes are answered from the working set: a Delete Pending Export staged earlier in
        // the run is by construction the reuse case, so the per-object read below is only paid for Pending
        // Exports that existed before the run began.
        // A Delete staged by another rule this run stands whatever this rule says, as the stronger action; a Disable
        // stands unless this rule says Delete, which then replaces it below (#2085).
        if (workingSet.TryGetStagedDeleteExport(cso.Id, out var stagedPe) &&
            (stagedPe.ChangeType == PendingExportChangeType.Delete || exportRule.OutboundDeprovisionAction != OutboundDeprovisionAction.Delete))
        {
            Log.Information("EnsureDeprovisioningPendingExportAsync: Delete PendingExport {ExistingPeId} already staged for CSO {CsoId} this run (status: {Status}). Reusing without a database read.",
                stagedPe.Id, cso.Id, stagedPe.Status);
            return stagedPe;
        }

        // Lean fetch (issue #986): this method only reads ChangeType/Id/Status off the existing
        // Pending Export. AttributeValueChanges is still loaded here (see the lightweight query's own
        // remarks: needed by GetAttributeChangeMergeKey for single-vs-multi-valued dedup elsewhere on this
        // path), not because DeletePendingExportAsync below requires it: it now deletes child rows via raw
        // SQL keyed on PendingExportId directly, so it works whether or not this navigation is populated
        // (#1818). The heavy fetch also loaded the CSO's and source Metaverse Object's full attribute value
        // graphs, which for a large group CSO (group deprovisioning) runs into the hundreds of thousands of
        // rows, none of them read here.
        var existingPe = await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(cso.Id);

        // The definitive decision, now that the existing Pending Export is known: the engine owns the
        // one-Pending-Export-per-CSO collision policy (reuse a Delete, replace anything else).
        var decision = _syncEngine.DecideOutOfScopeDeprovisioning(exportRule, existingPe);

        if (decision.ExistingPendingExportToReuse is { } reusedPe)
        {
            Log.Information("EnsureDeprovisioningPendingExportAsync: Delete PendingExport {ExistingPeId} already exists for CSO {CsoId} (status: {Status}). Reusing.",
                reusedPe.Id, cso.Id, reusedPe.Status);
            workingSet.RecordStagedDeleteExport(cso.Id, reusedPe);
            return reusedPe;
        }

        if (decision.MustReplaceExistingPendingExport)
        {
            Log.Information("EnsureDeprovisioningPendingExportAsync: Replacing existing {ChangeType} PendingExport {ExistingPeId} for CSO {CsoId} with a {NewChangeType} PE",
                existingPe!.ChangeType, existingPe.Id, cso.Id, decision.ExportChangeType);
            await SyncRepo.DeletePendingExportAsync(existingPe);
        }

        // Only set the FK property (ConnectedSystemObjectId), NOT the navigation property (ConnectedSystemObject).
        // Setting both can cause EF Core change tracker conflicts where the FK gets overwritten.
        var pendingExport = new PendingExport
        {
            Id = TimeOrderedIds.New(),
            ConnectedSystemId = cso.ConnectedSystemId,
            ConnectedSystemObjectId = cso.Id,
            ChangeType = decision.ExportChangeType,
            Status = PendingExportStatus.Pending,
            SourceMetaverseObjectId = sourceMetaverseObjectId,
            CreatedAt = DateTime.UtcNow
        };

        if (attributeValueChanges != null)
        {
            foreach (var avc in attributeValueChanges)
                pendingExport.AttributeValueChanges.Add(avc);
        }

        await SyncRepo.CreatePendingExportAsync(pendingExport);

        // Recorded after the create succeeds, so the working set never claims a Pending Export that a failed
        // write left unpersisted.
        workingSet.RecordStagedDeleteExport(cso.Id, pendingExport);

        Log.Information("EnsureDeprovisioningPendingExportAsync: Created {ChangeType} PendingExport {ExportId} for CSO {CsoId} in system {SystemId}",
            pendingExport.ChangeType, pendingExport.Id, cso.Id, cso.ConnectedSystemId);

        return pendingExport;
    }

    #region Reference Recall (issue #908)

    /// <summary>
    /// Captures the state reference recall needs BEFORE Metaverse Objects are deleted: which other
    /// Metaverse Objects reference them (deletion nulls the reference FKs), and the per-system
    /// resolved reference values of the deletion candidates (deletion disconnects their Connected
    /// System Objects, after which export-time reference resolution can never succeed for them).
    /// Call before <see cref="EvaluateMvoDeletionAsync"/>; pass the result to
    /// <see cref="StageReferenceRecallExportsAsync"/> after the deletions have been performed.
    /// </summary>
    /// <param name="deletionCandidateMvoIds">The Metaverse Objects about to be deleted.</param>
    public async Task<ReferenceRecallContext> CaptureReferenceRecallContextAsync(
        IReadOnlyCollection<Guid> deletionCandidateMvoIds)
    {
        var context = new ReferenceRecallContext();
        if (deletionCandidateMvoIds.Count == 0)
            return context;

        context.Candidates.AddRange(
            await SyncRepo.GetMetaverseObjectReferenceRecallCandidatesAsync(deletionCandidateMvoIds));
        if (context.Candidates.Count == 0)
            return context;

        // Resolve the deletion candidates' per-system reference values now, while their CSOs are
        // still joined. Preference order matches export-time resolution: secondary external ID
        // (for example the DN for LDAP) first, else the primary external ID. One bulk CSO fetch
        // for all referenced MVOs (issue #993); the lean shape loads exactly the external ID
        // attribute values this resolution reads.
        var referencedIds = context.Candidates
            .Select(c => c.ReferencedMetaverseObjectId)
            .ToHashSet();

        var joinedCsosByReferencedId = await SyncRepo.GetConnectedSystemObjectsForMvoDeletionAsync(referencedIds);
        foreach (var (referencedId, joinedCsos) in joinedCsosByReferencedId)
        {
            foreach (var cso in joinedCsos)
            {
                // Record the joined CSO id per system regardless of value resolution: the set-based
                // fast path (#1003) matches target-side reference rows by these ids, and a match
                // without a resolvable value must be counted as dropped, not silently missed.
                if (!context.DeletedCsoIdsBySystem.TryGetValue(referencedId, out var csoIdsBySystem))
                {
                    csoIdsBySystem = new Dictionary<int, Guid>();
                    context.DeletedCsoIdsBySystem[referencedId] = csoIdsBySystem;
                }
                csoIdsBySystem[cso.ConnectedSystemId] = cso.Id;

                var resolvedAnchor = ResolveCsoReferenceAnchor(cso);
                var resolvedValue = resolvedAnchor?.ToReferenceValueString();
                if (resolvedValue == null)
                    continue;

                if (resolvedAnchor!.Attribute?.CaseExact == true)
                    context.CaseExactReferenceValues.Add((referencedId, cso.ConnectedSystemId));

                if (!context.ResolvedReferencesBySystem.TryGetValue(referencedId, out var bySystem))
                {
                    bySystem = new Dictionary<int, ResolvedRecallReference>();
                    context.ResolvedReferencesBySystem[referencedId] = bySystem;
                }
                // The value and the object it names are taken from the same Connected System Object, so a removal staged
                // from them names one object both ways (#2809).
                bySystem[cso.ConnectedSystemId] = new ResolvedRecallReference(cso.Id, resolvedValue);
            }
        }

        Log.Debug("CaptureReferenceRecallContextAsync: {CandidateCount} inbound reference(s) held by other " +
            "Metaverse Objects across {DeletionCount} deletion candidate(s)",
            context.Candidates.Count, deletionCandidateMvoIds.Count);

        return context;
    }

    /// <summary>
    /// Resolves the reference value a target system uses for a CSO: the secondary external ID
    /// (for example the DN for LDAP) when available, else the primary external ID. The same
    /// preference order export execution's reference resolution uses.
    /// </summary>
    internal static string? ResolveCsoReferenceValue(ConnectedSystemObject cso) =>
        ResolveCsoReferenceAnchor(cso)?.ToReferenceValueString();

    /// <summary>
    /// The attribute value <see cref="ResolveCsoReferenceValue"/> renders, so a caller can also read its attribute's
    /// case-exact declaration.
    /// </summary>
    private static ConnectedSystemObjectAttributeValue? ResolveCsoReferenceAnchor(ConnectedSystemObject cso) =>
        cso.AttributeValues.FirstOrDefault(av => av.Attribute?.IsSecondaryExternalId == true) ??
        cso.AttributeValues.FirstOrDefault(av => av.Attribute?.IsExternalId == true);

    /// <summary>
    /// Stages membership-removal Pending Exports for Metaverse Objects that referenced now-deleted
    /// Metaverse Objects (reference recall, #908). Without this, a target system without referential
    /// integrity keeps the deleted object (for example a leaver) as a group member forever: the
    /// referencing group's CSOs never change, so no Delta Synchronisation ever re-evaluates
    /// them. Each referencing Metaverse Object is evaluated ONCE with every reference it lost in this
    /// batch, so a group losing many members in one run gets one Pending Export carrying all removals.
    /// Recall only updates existing target objects; provisioning remains the job of normal sync.
    /// </summary>
    /// <param name="context">State captured by <see cref="CaptureReferenceRecallContextAsync"/> before deletion.</param>
    /// <param name="deletedMvoIds">The Metaverse Objects that were actually deleted (a candidate can be
    /// skipped, for example when re-joined mid-page); only their references are recalled.</param>
    public async Task<ReferenceRecallResult> StageReferenceRecallExportsAsync(
        ReferenceRecallContext context,
        IReadOnlyCollection<Guid> deletedMvoIds,
        ExportEvaluationCache? recallCache = null)
    {
        var result = new ReferenceRecallResult();
        if (context.Candidates.Count == 0 || deletedMvoIds.Count == 0)
            return result;

        var deletedIds = deletedMvoIds as HashSet<Guid> ?? [.. deletedMvoIds];
        var byReferencingMvo = context.Candidates
            .Where(c => deletedIds.Contains(c.ReferencedMetaverseObjectId))
            .GroupBy(c => c.ReferencingMetaverseObjectId)
            .ToDictionary(g => g.Key, g => g.ToList());
        if (byReferencingMvo.Count == 0)
            return result;

        // Run-scoped cache preferred (#1003): the sync processors build one recall cache per run.
        // Callers without one (housekeeping) build it ad hoc.
        var cache = recallCache;
        if (cache == null)
        {
            using var cacheSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("RecallBuildCache");
            cache = await BuildExportEvaluationCacheAsync();
            cacheSpan.SetTag("ruleCount", cache.ExportRulesByMvoTypeId.Values.Sum(rules => rules.Count));
            cacheSpan.SetSuccess();
        }

        // Classify the rule shapes once: types whose recall-relevant flows are all direct
        // single-source reference mappings take the set-based fast path; types where a candidate
        // attribute is sourced through an expression or multi-source chain keep the full
        // per-object evaluation. The split depends only on configuration, never on data.
        var candidateAttributeIds = byReferencingMvo.Values
            .SelectMany(candidates => candidates)
            .Select(candidate => candidate.MetaverseAttributeId)
            .ToHashSet();
        var plan = BuildReferenceRecallRulePlan(cache, candidateAttributeIds);

        // Lean summaries route each referencing object to a path and carry the scoping-criteria
        // attribute values and display names; the fast path never loads anything heavier.
        Dictionary<Guid, MetaverseObjectRecallSummary> summariesById;
        using (var metadataSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("RecallReferencingMetadataFetch"))
        {
            var summaries = await SyncRepo.GetMetaverseObjectRecallSummariesAsync(
                byReferencingMvo.Keys.ToList(), plan.ScopingAttributeIds.ToList());
            summariesById = summaries.ToDictionary(summary => summary.Id);
            metadataSpan.SetTag("referencingCount", summaries.Count);
            metadataSpan.SetTag("scopingAttributeCount", plan.ScopingAttributeIds.Count);
            metadataSpan.SetSuccess();
        }
        foreach (var summary in summariesById.Values)
            result.ReferencingObjectDisplayNames[summary.Id] = summary.DisplayName;

        // Summaries only exist for referencing objects that still exist (a missing summary
        // means a raced deletion), so routing iterates the summaries rather than the keys.
        var fastMvoIds = new List<Guid>();
        var fallbackMvoIds = new List<Guid>();
        foreach (var (referencingId, summary) in summariesById)
        {
            if (plan.FallbackTypeIds.Contains(summary.TypeId))
                fallbackMvoIds.Add(referencingId);
            else
                fastMvoIds.Add(referencingId);
        }

        var stagedPendingExports = new List<PendingExport>();

        if (fastMvoIds.Count > 0)
        {
            using var fastSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("RecallFastPath");
            fastSpan.SetTag("fastCount", fastMvoIds.Count);
            await StageRecallFastPathAsync(context, deletedIds, byReferencingMvo, plan, summariesById,
                fastMvoIds, stagedPendingExports, result);
            fastSpan.SetSuccess();
        }

        if (fallbackMvoIds.Count > 0)
        {
            using var fallbackSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("RecallFallbackEvaluate");
            fallbackSpan.SetTag("fallbackCount", fallbackMvoIds.Count);
            await StageRecallFallbackAsync(context, deletedIds, byReferencingMvo, cache,
                fallbackMvoIds, stagedPendingExports, result);
            fallbackSpan.SetSuccess();
        }

        if (stagedPendingExports.Count > 0)
        {
            using var persistSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("RecallPersistPendingExports");

            // Same delete-then-create pattern as the sync flush: prevents unique-index collisions on
            // ConnectedSystemObjectId. Pre-existing PEs were already merged into these instances.
            var csoIds = stagedPendingExports
                .Where(pe => pe.ConnectedSystemObjectId.HasValue)
                .Select(pe => pe.ConnectedSystemObjectId!.Value)
                .Distinct()
                .ToList();
            if (csoIds.Count > 0)
                await SyncRepo.DeletePendingExportsByConnectedSystemObjectIdsAsync(csoIds);

            await SyncRepo.CreatePendingExportsAsync(stagedPendingExports);

            persistSpan.SetTag("peCount", stagedPendingExports.Count);
            persistSpan.SetTag("changeCount", stagedPendingExports.Sum(pe => pe.AttributeValueChanges.Count));
            persistSpan.SetSuccess();
        }

        result.StagedPendingExports.AddRange(stagedPendingExports);
        result.PendingExportsStaged = stagedPendingExports.Count;
        result.RemovalChangesStaged = stagedPendingExports.Sum(pe => pe.AttributeValueChanges.Count);
        return result;
    }

    /// <summary>
    /// The set-based recall fast path (#1003): synthesises removal changes directly from the
    /// pre-deletion capture and a targeted existence query, sized by the number of deletions
    /// rather than by referencing-group membership. Never loads a referencing object's full
    /// attribute graph and never re-evaluates attribute flows.
    /// </summary>
    private async Task StageRecallFastPathAsync(
        ReferenceRecallContext context,
        HashSet<Guid> deletedIds,
        Dictionary<Guid, List<MvoReferenceRecallCandidate>> byReferencingMvo,
        ReferenceRecallRulePlan plan,
        Dictionary<Guid, MetaverseObjectRecallSummary> summariesById,
        List<Guid> fastMvoIds,
        List<PendingExport> stagedPendingExports,
        ReferenceRecallResult result)
    {
        result.FastPathReferencingObjects += fastMvoIds.Count;
        result.ReferencingObjectsEvaluated += fastMvoIds.Count;

        if (plan.FastTargetSystemIds.Count == 0)
            return; // no direct reference flows anywhere: nothing can be staged

        // The referencing objects' CSOs in the flow target systems, scalars only. CSOs still
        // pending provisioning are excluded: nothing exists in the target to remove a member
        // from, and their pending Create export must be left untouched (recall never provisions).
        List<ConnectedSystemObjectRecallTarget> targets;
        using (var targetsSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("RecallReferencingTargetsFetch"))
        {
            targets = await SyncRepo.GetConnectedSystemObjectRecallTargetsAsync(
                fastMvoIds, plan.FastTargetSystemIds.ToList());
            targetsSpan.SetTag("targetCount", targets.Count);
            targetsSpan.SetSuccess();
        }
        var targetsByMvoAndSystem = new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObjectRecallTarget>();
        foreach (var target in targets.Where(t => t.Status != ConnectedSystemObjectStatus.PendingProvisioning))
            targetsByMvoAndSystem[(target.MetaverseObjectId, target.ConnectedSystemId)] = target;

        // Aggregate the existence-query inputs per target system (per-system queries so identical
        // reference values cannot cross-match between systems), remembering how to map matched
        // rows back to their deleted object and flow.
        var csoIdsBySystem = new Dictionary<int, HashSet<Guid>>();
        var attributeIdsBySystem = new Dictionary<int, HashSet<int>>();
        var deletedCsoToMvoBySystem = new Dictionary<int, Dictionary<Guid, Guid>>();
        // Reference values per system, compared as the referenced anchor compares its values (#2051).
        var referenceValueToMvoBySystem = new Dictionary<int, ReferenceValueIndex<Guid>>();
        var flowBySystemAndAttribute = new Dictionary<(int ConnectedSystemId, int AttributeId), ReferenceRecallDirectFlow>();
        var referencingMvoByCsoId = new Dictionary<Guid, Guid>();
        var scopeResults = new Dictionary<(Guid MvoId, int RuleId), bool>();

        using (var inputsSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("RecallBuildFastPathInputs"))
        {
            foreach (var mvoId in fastMvoIds)
            {
                var summary = summariesById[mvoId];
                if (!plan.DirectFlowsByTypeThenAttribute.TryGetValue(summary.TypeId, out var flowsByAttribute))
                    continue; // no export rule flows any candidate attribute for this type

                // An object whose scope cannot be decided for one rule is left out of recall altogether, as export
                // evaluation leaves it out of every export: what it should hold anywhere is unknown until it is corrected.
                var scopedRules = byReferencingMvo[mvoId]
                    .Where(c => flowsByAttribute.ContainsKey(c.MetaverseAttributeId))
                    .SelectMany(c => flowsByAttribute[c.MetaverseAttributeId])
                    .Select(flow => flow.ExportRule)
                    .Where(rule => rule.ObjectScopingCriteriaGroups.Count > 0 && targetsByMvoAndSystem.ContainsKey((mvoId, rule.ConnectedSystemId)))
                    .DistinctBy(rule => rule.Id);
                if (!RecallScopeDecidable(summary, scopedRules, scopeResults, result))
                    continue;

                foreach (var candidate in byReferencingMvo[mvoId].Where(c => flowsByAttribute.ContainsKey(c.MetaverseAttributeId)))
                {
                    var flows = flowsByAttribute[candidate.MetaverseAttributeId];

                    foreach (var flow in flows)
                    {
                        var systemId = flow.ExportRule.ConnectedSystemId;
                        if (!targetsByMvoAndSystem.TryGetValue((mvoId, systemId), out var target))
                            continue; // the referencing object has no (exportable) presence in this target

                        // Rule scoping survives on the fast path via the lean criteria-only attribute
                        // load; an out-of-scope object must not receive recall exports (parity with
                        // full evaluation). Memoised per (object, rule).
                        if (flow.ExportRule.ObjectScopingCriteriaGroups.Count > 0)
                        {
                            var scopeKey = (mvoId, flow.ExportRule.Id);
                            if (!scopeResults.TryGetValue(scopeKey, out var inScope))
                            {
                                var scopeMvo = new MetaverseObject { Id = summary.Id };
                                scopeMvo.AttributeValues.AddRange(summary.ScopingAttributeValues);
                                inScope = ScopingEvaluation.IsMvoInScopeForExportRule(scopeMvo, flow.ExportRule);
                                scopeResults[scopeKey] = inScope;
                            }
                            if (!inScope)
                                continue;
                        }

                        // The deleted object's identifiers in this system, captured before deletion.
                        // Neither present means it was never provisioned there: nothing to remove.
                        Guid? deletedCsoId = null;
                        if (context.DeletedCsoIdsBySystem.TryGetValue(candidate.ReferencedMetaverseObjectId, out var deletedCsoIds) &&
                            deletedCsoIds.TryGetValue(systemId, out var deletedCsoIdValue))
                            deletedCsoId = deletedCsoIdValue;
                        string? resolvedValue = null;
                        if (context.ResolvedReferencesBySystem.TryGetValue(candidate.ReferencedMetaverseObjectId, out var resolvedBySystem) &&
                            resolvedBySystem.TryGetValue(systemId, out var resolvedReferenceForSystem))
                            resolvedValue = resolvedReferenceForSystem.Value;
                        if (deletedCsoId == null && resolvedValue == null)
                            continue;

                        if (!csoIdsBySystem.TryGetValue(systemId, out var csoIds))
                        {
                            csoIds = [];
                            csoIdsBySystem[systemId] = csoIds;
                            attributeIdsBySystem[systemId] = [];
                            deletedCsoToMvoBySystem[systemId] = [];
                            referenceValueToMvoBySystem[systemId] = new ReferenceValueIndex<Guid>();
                        }
                        csoIds.Add(target.ConnectedSystemObjectId);
                        referencingMvoByCsoId[target.ConnectedSystemObjectId] = mvoId;
                        attributeIdsBySystem[systemId].Add(flow.TargetAttribute.Id);
                        var flowKey = (systemId, flow.TargetAttribute.Id);
                        if (flowBySystemAndAttribute.TryGetValue(flowKey, out var existingFlow))
                        {
                            if (existingFlow.SourcePlurality != flow.SourcePlurality)
                                Log.Warning("StageRecallFastPathAsync: Conflicting source pluralities flow into attribute {AttributeId} " +
                                    "in system {SystemId}; keeping the first flow's {Plurality} semantics",
                                    flow.TargetAttribute.Id, systemId, existingFlow.SourcePlurality);
                        }
                        else
                        {
                            flowBySystemAndAttribute[flowKey] = flow;
                        }
                        if (deletedCsoId.HasValue)
                            deletedCsoToMvoBySystem[systemId][deletedCsoId.Value] = candidate.ReferencedMetaverseObjectId;
                        if (resolvedValue != null)
                            referenceValueToMvoBySystem[systemId].Register(resolvedValue,
                                context.CaseExactReferenceValues.Contains((candidate.ReferencedMetaverseObjectId, systemId)),
                                candidate.ReferencedMetaverseObjectId);
                    }
                }
            }

            inputsSpan.SetTag("referencingCount", fastMvoIds.Count);
            inputsSpan.SetTag("targetSystemCount", csoIdsBySystem.Count);
            inputsSpan.SetTag("csoCount", referencingMvoByCsoId.Count);
            inputsSpan.SetSuccess();
        }

        // One existence query per target system: the rows returned are exactly the values the
        // target still holds for the deleted objects; rows not returned need no removal (this
        // replaces per-group no-net-change detection).
        var changesByCso = new Dictionary<Guid, Dictionary<string, PendingExportAttributeValueChange>>();
        var systemByCso = new Dictionary<Guid, int>();
        foreach (var (systemId, csoIds) in csoIdsBySystem)
        {
            List<CsoReferenceValueMatch> matches;
            using (var existenceSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("RecallExistenceQuery"))
            {
                var deletedCsoIdsForSystem = deletedCsoToMvoBySystem[systemId].Keys.ToList();
                var referenceValuesForSystem = referenceValueToMvoBySystem[systemId].Values.ToList();
                existenceSpan.SetTag("connectedSystemId", systemId);
                existenceSpan.SetTag("csoCount", csoIds.Count);
                existenceSpan.SetTag("deletedCsoIdCount", deletedCsoIdsForSystem.Count);
                existenceSpan.SetTag("referenceValueCount", referenceValuesForSystem.Count);
                matches = await SyncRepo.GetCsoReferenceValueMatchesAsync(
                    csoIds.ToList(),
                    attributeIdsBySystem[systemId].ToList(),
                    deletedCsoIdsForSystem,
                    referenceValuesForSystem);
                existenceSpan.SetTag("matchCount", matches.Count);
                existenceSpan.SetSuccess();
            }

            // A resolved reference names its object by id, and only an unresolved one by its string (#2669): a resolved
            // row whose retained DN happens to equal a deleted object's names some other object, and is left alone.
            // The query returns each row once; the de-duplication keeps "one change per target row" true regardless.
            foreach (var match in matches.DistinctBy(m => m.AttributeValueId))
            {
                Guid deletedMvoId;
                if (match.ReferenceValueId.HasValue &&
                    deletedCsoToMvoBySystem[systemId].TryGetValue(match.ReferenceValueId.Value, out var mvoIdByReference))
                    deletedMvoId = mvoIdByReference;
                else if (!match.ReferenceValueId.HasValue && match.UnresolvedReferenceValue != null &&
                         referenceValueToMvoBySystem[systemId].TryMatch(match.UnresolvedReferenceValue, out var mvoIdByValue))
                    deletedMvoId = mvoIdByValue;
                else
                    continue; // defensive: the row matched an identifier not registered for this system

                var flow = flowBySystemAndAttribute[(systemId, match.AttributeId)];

                ResolvedRecallReference? removal = null;
                if (context.ResolvedReferencesBySystem.TryGetValue(deletedMvoId, out var resolvedBySystem) &&
                    resolvedBySystem.TryGetValue(systemId, out var resolvedReferenceForSystem))
                    removal = resolvedReferenceForSystem;

                // The removal-change verdict comes from the pure engine (#288 extraction), and follows the target
                // attribute's plurality (#2182): a value-carrying Remove where source and target are both
                // multi-valued (or null when that value cannot be resolved, so nothing can be staged), and a
                // null-clearing Update everywhere else.
                var change = _syncEngine.DecideRecallRemovalChange(flow, removal);
                if (change == null)
                {
                    result.UnresolvableChangesDropped++;
                    continue;
                }

                if (!changesByCso.TryGetValue(match.ConnectedSystemObjectId, out var changesByMergeKey))
                {
                    changesByMergeKey = [];
                    changesByCso[match.ConnectedSystemObjectId] = changesByMergeKey;
                    systemByCso[match.ConnectedSystemObjectId] = systemId;
                }
                changesByMergeKey.TryAdd(GetAttributeChangeMergeKey(change), change);
            }
        }

        if (changesByCso.Count == 0)
            return;

        // Merge with any existing unexported Pending Exports for the matched CSOs, honouring the
        // collision policy: Delete wins (deprovisioning supersedes membership updates), Create is
        // untouched (unreachable here after the PendingProvisioning filter; defensive), Update is
        // merged with recall changes taking precedence on merge-key collisions.
        using var mergeSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("RecallPendingExportMerge");
        var existingPendingExports = await SyncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(changesByCso.Keys.ToList());
        mergeSpan.SetTag("existingPeCount", existingPendingExports.Count);

        foreach (var (csoId, changesByMergeKey) in changesByCso)
        {
            // The collision policy and merge live in the pure engine (#288 extraction): an existing Delete
            // wins, a Create is protected, an Update merges in with recall winning key collisions and
            // deleted-object references purged.
            var existingPendingExport = existingPendingExports.GetValueOrDefault(csoId);
            var mergeResult = _syncEngine.MergeRecallChangesWithExistingPendingExport(
                changesByMergeKey, existingPendingExport, deletedIds);

            if (mergeResult.Outcome == RecallPendingExportMergeOutcome.SkippedDeleteSupersedes)
            {
                result.SkippedDueToExistingDeletePendingExport++;
                Log.Information("StageRecallFastPathAsync: CSO {CsoId} has a pending Delete export; skipping " +
                    "{ChangeCount} recall change(s) (deprovisioning supersedes membership updates)",
                    csoId, changesByMergeKey.Count);
                continue;
            }
            if (mergeResult.Outcome == RecallPendingExportMergeOutcome.SkippedCreateProtected)
            {
                Log.Warning("StageRecallFastPathAsync: CSO {CsoId} has a pending Create export but is not " +
                    "PendingProvisioning; skipping recall changes to preserve the provisioning export", csoId);
                continue;
            }
            if (mergeResult.PurgedChangeCount > 0)
            {
                Log.Debug("StageRecallFastPathAsync: Purged {PurgedCount} change(s) from Pending Export {PendingExportId}: " +
                    "their unresolved references are deleted Metaverse Objects",
                    mergeResult.PurgedChangeCount, existingPendingExport!.Id);
            }

            // The replacement takes over what the queued export carried, a re-enable (#3356) included.
            var reEnablesAccount = existingPendingExport is { ReEnablesAccount: true };
            var attributeChanges = changesByMergeKey.Values.ToList();
            if (attributeChanges.Count == 0 && !reEnablesAccount)
                continue;

            stagedPendingExports.Add(new PendingExport
            {
                Id = TimeOrderedIds.New(),
                ConnectedSystemId = systemByCso[csoId],
                ConnectedSystemObjectId = csoId,
                ChangeType = PendingExportChangeType.Update,
                Status = PendingExportStatus.Pending,
                SourceMetaverseObjectId = referencingMvoByCsoId[csoId],
                ReEnablesAccount = reEnablesAccount,
                AttributeValueChanges = new(attributeChanges),
                CreatedAt = DateTime.UtcNow,
                HasUnresolvedReferences = attributeChanges.Any(avc => !string.IsNullOrEmpty(avc.UnresolvedReferenceValue))
            });
        }
        mergeSpan.SetTag("deleteSkips", result.SkippedDueToExistingDeletePendingExport);
        mergeSpan.SetSuccess();
    }

    /// <summary>
    /// Adds the class membership values this export must write, where the Connected System has the concept.
    /// </summary>
    /// <remarks>
    /// JIM owns this attribute rather than an administrator flowing it, because an object's classes follow from
    /// which of its merged auxiliary classes' attributes actually have values, and that differs object by object.
    /// See <see cref="ClassMembershipPlanner"/>.
    /// <para>
    /// Computed here rather than at export time so that what JIM will send is visible on the Pending Export before
    /// it is sent, like every other value on it.
    /// </para>
    /// </remarks>
    private void AddClassMembershipChanges(
        SyncRule exportRule,
        ConnectedSystemObject? csoForExport,
        PendingExportChangeType changeType,
        List<PendingExportAttributeValueChange> attributeChanges)
    {
        var objectType = exportRule.ConnectedSystemObjectType;
        if (objectType == null)
            return;

        // The CSO this export writes onto, not the CSO the Metaverse Object was joined to when evaluation
        // started: on the export-matching rejoin path those differ (existingCso is null, which is what routed
        // evaluation into provisioning), and the classes the entry already carries live on the matched CSO.
        // Planned against null, the planner restated the structural class and the directory refused the
        // duplicate value.
        var currentValues = csoForExport?.AttributeValues ?? [];
        var plan = ClassMembershipPlanner.Plan(
            objectType,
            currentClasses: ClassValuesOn(currentValues, objectType),
            attributesBeingWritten: attributeChanges.Where(c => c.Attribute != null).Select(c => c.Attribute.Name),
            isCreate: changeType == PendingExportChangeType.Create,
            attributesAlreadyOnTheObject: currentValues.Where(v => v.Attribute != null).Select(v => v.Attribute.Name));

        if (!plan.HasChanges)
            return;

        var classAttribute = objectType.Attributes?.FirstOrDefault(a =>
            a.Name.Equals(plan.AttributeName, StringComparison.OrdinalIgnoreCase));

        if (classAttribute == null)
        {
            // The Connected System says it has class membership but its schema does not carry the attribute. Nothing
            // can be written, and going ahead would provision objects the Connected System will reject, so say so
            // loudly rather than exporting something that cannot work.
            Log.Error("AddClassMembershipChanges: Object Type '{ObjectType}' declares '{AttributeName}' as its class membership attribute, but no such attribute is in its schema. Class membership cannot be exported; refresh the schema.",
                objectType.Name, plan.AttributeName);
            return;
        }

        foreach (var className in plan.ClassesToWrite)
        {
            attributeChanges.Add(new PendingExportAttributeValueChange
            {
                Id = TimeOrderedIds.New(),
                Attribute = classAttribute,
                AttributeId = classAttribute.Id,
                StringValue = className,

                // Add rather than Update: class membership is multi-valued, and an update that restated the classes
                // an object already carries is a change the Connected System has no reason to accept.
                ChangeType = PendingExportAttributeChangeType.Add,

                // Class membership is JIM-computed rather than sourced from an explicit mapping, but it is
                // this export rule's evaluation that decided to write it, so attribute it the same way.
                SyncRuleId = exportRule.Id,
                SyncRuleName = exportRule.Name
            });
        }

        Log.Debug("AddClassMembershipChanges: {ChangeType} export for Object Type '{ObjectType}' will write {AttributeName}: {Classes}",
            changeType, objectType.Name, plan.AttributeName, string.Join(", ", plan.ClassesToWrite));
    }

    /// <summary>
    /// The class names an object currently carries at the Connected System.
    /// </summary>
    private static List<string> ClassValuesOn(IList<ConnectedSystemObjectAttributeValue> values, ConnectedSystemObjectType objectType)
    {
        var attributeName = objectType.Tags
            .FirstOrDefault(tag => tag.Key == ObjectTypeTags.Keys.ClassMembershipAttribute)?.Value;

        if (string.IsNullOrEmpty(attributeName))
            return [];

        return values
            .Where(value => value.Attribute != null && value.Attribute.Name.Equals(attributeName, StringComparison.OrdinalIgnoreCase))
            .Select(value => value.StringValue)
            .Where(value => !string.IsNullOrEmpty(value))
            .Select(value => value!)
            .ToList();
    }

    /// <summary>
    /// The full-evaluation recall fallback: referencing object types where a candidate reference
    /// attribute is sourced through an expression or multi-source chain keep the pre-#1003
    /// per-object evaluation (full object load, attribute flow recomputation with no-net-change),
    /// with recall semantics applied (no provisioning; an existing Delete Pending Export wins).
    /// </summary>
    private async Task StageRecallFallbackAsync(
        ReferenceRecallContext context,
        HashSet<Guid> deletedIds,
        Dictionary<Guid, List<MvoReferenceRecallCandidate>> byReferencingMvo,
        ExportEvaluationCache cache,
        List<Guid> fallbackMvoIds,
        List<PendingExport> stagedPendingExports,
        ReferenceRecallResult result)
    {
        const int batchSize = 500;
        var fallbackPendingExports = new List<PendingExport>();

        for (var offset = 0; offset < fallbackMvoIds.Count; offset += batchSize)
        {
            var batchIds = fallbackMvoIds.Skip(offset).Take(batchSize).ToList();
            var referencingMvos = await SyncRepo.GetMetaverseObjectsByIdsNoTrackingAsync(batchIds);
            await RefreshExportEvaluationCacheForPageAsync(cache, batchIds);

            foreach (var referencingMvo in referencingMvos)
            {
                // Reconstruct the removed reference rows from the pre-deletion capture; the live rows
                // have had their reference FKs nulled by the deletion and carry no target any more.
                var removedRows = byReferencingMvo[referencingMvo.Id]
                    .Select(candidate => new MetaverseObjectAttributeValue
                    {
                        Id = candidate.AttributeValueId,
                        AttributeId = candidate.MetaverseAttributeId,
                        ReferenceValueId = candidate.ReferencedMetaverseObjectId
                    })
                    .ToList();

                ExportEvaluationResult evaluation;
                try
                {
                    evaluation = await EvaluateExportRulesWithNoNetChangeDetectionAsync(
                        referencingMvo, removedRows, cache, deferSave: true,
                        removedAttributes: [.. removedRows], existingPendingExports: fallbackPendingExports,
                        preResolvedReferences: context.ResolvedReferencesBySystem,
                        recallSemantics: true);
                }
                catch (ScopingCriterionFailedException scopingEx)
                {
                    // As on the fast path: nothing is staged for an object whose scope is unknown, and it is reported.
                    result.ScopingFailures.Add(new ReferenceRecallScopingFailure(referencingMvo.Id, scopingEx.Message, scopingEx.DetailOf()));
                    continue;
                }

                result.ReferencingObjectsEvaluated++;
                result.FallbackReferencingObjects++;

                // Recall must not provision: a referencing object with no CSO in a target has nothing
                // there to remove a member from. Only Update Pending Exports are kept.
                fallbackPendingExports.AddRange(
                    evaluation.PendingExports.Where(pe => pe.ChangeType == PendingExportChangeType.Update));
            }
        }

        // Drop changes that could not be pre-resolved: the deleted object had no presence in that
        // target system, so the removal is a no-op there (and could never resolve at export time).
        // The purge lives in the pure engine (#288 extraction).
        foreach (var pendingExport in fallbackPendingExports)
        {
            result.UnresolvableChangesDropped += _syncEngine.PurgeChangesReferencingDeletedObjects(pendingExport, deletedIds);

            if (pendingExport.IsEmptyUpdate)
                continue;

            pendingExport.HasUnresolvedReferences = pendingExport.AttributeValueChanges
                .Any(avc => !string.IsNullOrEmpty(avc.UnresolvedReferenceValue));
            stagedPendingExports.Add(pendingExport);
        }
    }

    /// <summary>
    /// Classifies the export rule shapes for reference recall (#1003): per Metaverse Object Type,
    /// either a map of direct single-source reference flows (fast path) or a fallback marker when
    /// any rule sources a candidate attribute through an expression or multi-source chain. Also
    /// collects the scoping-criteria attribute ids and target systems the fast path needs.
    /// Expressions are matched by attribute-name mention (an expression can only read an attribute
    /// via mv["Name"]); dynamically constructed attribute names are not supported by this
    /// classification and land on the fallback only when the name literal appears.
    /// </summary>
    private static ReferenceRecallRulePlan BuildReferenceRecallRulePlan(
        ExportEvaluationCache cache,
        HashSet<int> candidateAttributeIds)
    {
        var plan = new ReferenceRecallRulePlan();

        // Resolve the candidate attributes' names for the expression mention check from wherever
        // the cached rule graph carries them. A candidate attribute that appears nowhere as a
        // direct source and is absent from the loaded type attribute lists cannot be name-checked;
        // in that case any expression rule is conservatively routed to the fallback.
        var candidateNamesById = new Dictionary<int, string>();
        foreach (var rule in cache.ExportRulesByMvoTypeId.Values.SelectMany(rules => rules))
        {
            foreach (var source in rule.AttributeFlowRules
                         .SelectMany(mapping => mapping.Sources)
                         .Where(s => s.MetaverseAttribute != null && candidateAttributeIds.Contains(s.MetaverseAttribute.Id)))
                candidateNamesById[source.MetaverseAttribute!.Id] = source.MetaverseAttribute.Name;

            foreach (var attribute in (rule.MetaverseObjectType?.Attributes ?? [])
                         .Where(a => candidateAttributeIds.Contains(a.Id)))
                candidateNamesById[attribute.Id] = attribute.Name;
        }
        var hasUnresolvableCandidateNames = candidateAttributeIds.Count > candidateNamesById.Count;

        foreach (var (typeId, rules) in cache.ExportRulesByMvoTypeId)
        {
            var flowsByAttribute = new Dictionary<int, List<ReferenceRecallDirectFlow>>();
            var routeToFallback = false;

            foreach (var rule in rules)
            {
                // The fast path decides scope on a lean object holding only the scoping attributes' values by id. An
                // expression criterion (#2054) reads its inputs by name from the whole object, so the type takes the
                // full-evaluation fallback rather than be scoped against values the lean object does not carry.
                // A connection criterion (#2021) reads which Object Types the object is joined to, which the lean object
                // does not carry either.
                if (ScopingEvaluationServer.HasExpressionCriteria(rule) || ScopingEvaluationServer.HasConnectionCriteria(rule))
                {
                    routeToFallback = true;
                    break;
                }

                // A disabled mapping (#1485) does not run, so it neither carries a direct recall flow nor
                // routes its Object Type to the fallback path; a disabled expression mapping left in here
                // would force whole-type fallbacks for a flow that never executes.
                foreach (var mapping in rule.AttributeFlowRules.Where(m => m.Enabled))
                {
                    var singleSource = mapping.Sources.Count == 1 ? mapping.Sources[0] : null;
                    var isDirectCandidateFlow =
                        mapping.TargetConnectedSystemAttribute != null &&
                        singleSource?.MetaverseAttribute != null &&
                        string.IsNullOrWhiteSpace(singleSource.Expression) &&
                        candidateAttributeIds.Contains(singleSource.MetaverseAttribute.Id);
                    if (isDirectCandidateFlow)
                    {
                        // Synchronisation integrity: recall stages Update exports, and a WritableOnCreate
                        // attribute must never reach one. Clearing or removing a value from it would rewrite
                        // the Connected System's identifier for the object and sever the link to the row or
                        // entry the Connected System Object is anchored to, which is the exact corruption
                        // that writability state exists to prevent. The reference is deliberately left as the
                        // target holds it; this is not routed to the fallback path, because the fallback
                        // would only reach the same exclusion in CreateAttributeValueChanges.
                        if (mapping.TargetConnectedSystemAttribute!.Writability == AttributeWritability.WritableOnCreate)
                            continue;

                        if (!flowsByAttribute.TryGetValue(singleSource!.MetaverseAttribute!.Id, out var flows))
                        {
                            flows = [];
                            flowsByAttribute[singleSource.MetaverseAttribute.Id] = flows;
                        }
                        flows.Add(new ReferenceRecallDirectFlow
                        {
                            ExportRule = rule,
                            TargetAttribute = mapping.TargetConnectedSystemAttribute!,
                            SourcePlurality = singleSource.MetaverseAttribute.AttributePlurality
                        });
                        continue;
                    }

                    if (MappingTouchesCandidateNonDirectly(mapping, candidateAttributeIds, candidateNamesById, hasUnresolvableCandidateNames))
                    {
                        routeToFallback = true;
                        break;
                    }
                }
                if (routeToFallback)
                    break;
            }

            if (routeToFallback)
            {
                plan.FallbackTypeIds.Add(typeId);
                continue;
            }
            if (flowsByAttribute.Count == 0)
                continue; // no rule of this type touches a candidate attribute: fast no-op

            plan.DirectFlowsByTypeThenAttribute[typeId] = flowsByAttribute;
            foreach (var flow in flowsByAttribute.Values.SelectMany(flows => flows))
            {
                plan.FastTargetSystemIds.Add(flow.ExportRule.ConnectedSystemId);
                CollectScopingAttributeIds(flow.ExportRule, plan.ScopingAttributeIds);
            }
        }

        return plan;
    }

    /// <summary>
    /// True when the mapping consumes a candidate reference attribute in a way the direct fast
    /// path cannot reproduce: as part of a multi-source chain, or inside an expression that
    /// mentions the attribute's name (or any expression when a candidate attribute's name could
    /// not be resolved for checking).
    /// </summary>
    private static bool MappingTouchesCandidateNonDirectly(
        SyncRuleMapping mapping,
        HashSet<int> candidateAttributeIds,
        Dictionary<int, string> candidateNamesById,
        bool hasUnresolvableCandidateNames)
    {
        if (mapping.Sources.Count > 1 && mapping.Sources.Any(source =>
                (source.MetaverseAttributeId.HasValue && candidateAttributeIds.Contains(source.MetaverseAttributeId.Value)) ||
                (source.MetaverseAttribute != null && candidateAttributeIds.Contains(source.MetaverseAttribute.Id))))
            return true;

        foreach (var expression in mapping.Sources
                     .Select(source => source.Expression)
                     .Where(expression => !string.IsNullOrWhiteSpace(expression)))
        {
            if (hasUnresolvableCandidateNames)
                return true;
            if (candidateNamesById.Values.Any(name => expression!.Contains(name, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Collects the Metaverse Attribute ids an export rule's scoping criteria evaluate, including
    /// nested criteria groups, so the recall fast path can lean-load exactly those values.
    /// </summary>
    private static void CollectScopingAttributeIds(SyncRule exportRule, HashSet<int> scopingAttributeIds)
    {
        foreach (var group in exportRule.ObjectScopingCriteriaGroups)
            Collect(group);
        return;

        void Collect(SyncRuleScopingCriteriaGroup group)
        {
            foreach (var criterion in group.Criteria)
            {
                var attributeId = criterion.MetaverseAttribute?.Id ?? criterion.MetaverseAttributeId;
                if (attributeId.HasValue)
                    scopingAttributeIds.Add(attributeId.Value);
            }
            foreach (var childGroup in group.ChildGroups)
                Collect(childGroup);
        }
    }

    #endregion

    /// <summary>
    /// Gets all enabled export Synchronisation Rules for a given MVO object type.
    /// </summary>
    private async Task<List<SyncRule>> GetExportRulesForObjectTypeAsync(int metaverseObjectTypeId)
    {
        var allSyncRules = await SyncRepo.GetAllSyncRulesAsync();

        return allSyncRules
            .Where(sr => sr.Enabled &&
                         sr.Direction == SyncRuleDirection.Export &&
                         sr.MetaverseObjectTypeId == metaverseObjectTypeId)
            .ToList();
    }

    /// <summary>
    /// Checks if an MVO is in scope for an export rule based on scoping criteria.
    /// No scoping criteria means all objects of the type are in scope.
    /// </summary>
    /// <summary>
    /// Decides, on the recall fast path, the scope of one referencing object for the scoped export rules that could
    /// stage recall for it (the ones the per-flow loop would ask about), memoising each answer for that loop. False,
    /// with the object reported on <paramref name="result"/>, when a criterion cannot be evaluated for it.
    /// </summary>
    private bool RecallScopeDecidable(
        MetaverseObjectRecallSummary summary,
        IEnumerable<SyncRule> scopedRules,
        Dictionary<(Guid MvoId, int RuleId), bool> scopeResults,
        ReferenceRecallResult result)
    {
        foreach (var exportRule in scopedRules)
        {
            var scopeKey = (summary.Id, exportRule.Id);
            if (scopeResults.ContainsKey(scopeKey))
                continue;

            var scopeMvo = new MetaverseObject { Id = summary.Id };
            scopeMvo.AttributeValues.AddRange(summary.ScopingAttributeValues);
            try
            {
                scopeResults[scopeKey] = ScopingEvaluation.IsMvoInScopeForExportRule(scopeMvo, exportRule);
            }
            catch (ScopingCriterionFailedException scopingEx)
            {
                result.ScopingFailures.Add(new ReferenceRecallScopingFailure(summary.Id, scopingEx.Message, scopingEx.DetailOf()));
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether the Metaverse Object is in the export rule's scope. A rule with a connection criterion (#2021) needs the
    /// object's <paramref name="connections"/>; without them it cannot be decided and throws
    /// <see cref="ScopingCriterionFailedException"/>.
    /// </summary>
    public bool IsMvoInScopeForExportRule(MetaverseObject mvo, SyncRule exportRule, MetaverseObjectConnections? connections = null)
    {
        return ScopingEvaluation.IsMvoInScopeForExportRule(mvo, exportRule, connections: connections);
    }

    /// <summary>
    /// The Metaverse Objects' connections to the Object Types the export rules' connection criteria name (#2021), read in
    /// one statement; null, with nothing read, when no rule has a connection criterion. For callers that decide export
    /// scope outside synchronisation's page loop, which reads them into its cache.
    /// </summary>
    public async Task<MetaverseObjectConnections?> ReadConnectionsAsync(IReadOnlyCollection<Guid> metaverseObjectIds, IEnumerable<SyncRule> exportRules)
    {
        var typeIds = exportRules.SelectMany(ScopingEvaluationServer.ConnectedObjectTypeIds).ToHashSet();
        return typeIds.Count == 0 ? null : await SyncRepo.GetMetaverseObjectConnectionsAsync(metaverseObjectIds, typeIds);
    }

    /// <summary>
    /// Records in the cache a join made or broken in memory (#2021) that the database read behind the cache's connections
    /// cannot see yet: a preview's, or a Connected System deletion's, whose run breaks the join before it deletes the object: the Metaverse Object's connections are read afresh (none for a projection not yet
    /// saved) and the join applied. Nothing is done when no export rule has a connection criterion, or the object's type
    /// is not one a criterion names. Returns whether the object's connections changed, so the caller can evaluate its
    /// exports as the run does.
    /// </summary>
    internal async Task<bool> RecordJoinChangeInCacheAsync(ExportEvaluationCache cache, Guid metaverseObjectId, int connectedSystemObjectTypeId, bool joined)
    {
        if (!cache.ConnectionCriteriaObjectTypeIds.Contains(connectedSystemObjectTypeId))
            return false;

        var typeIds = cache.ConnectionCriteriaObjectTypeIds;
        var current = metaverseObjectId == Guid.Empty
            ? new HashSet<int>()
            : (await SyncRepo.GetMetaverseObjectConnectionsAsync([metaverseObjectId], [.. typeIds])).JoinedObjectTypeIds(metaverseObjectId).ToHashSet();
        if (joined)
            current.Add(connectedSystemObjectTypeId);
        else
            current.Remove(connectedSystemObjectTypeId);

        cache.Connections = (cache.Connections ?? new MetaverseObjectConnections([], [], typeIds)).WithObject(metaverseObjectId, current);
        return true;
    }

    /// <summary>
    /// Adds a Metaverse Object's target accounts, their values, queued exports and coverage to a cache built for other
    /// objects, leaving what it already holds as it is (a join a preview recorded in memory must not be replaced by the
    /// database's older view). For a preview that meets an object joining a Metaverse Object the page's cache was not
    /// built for.
    /// </summary>
    internal async Task MergeMetaverseObjectIntoExportEvaluationCacheAsync(ExportEvaluationCache cache, Guid metaverseObjectId)
    {
        if (metaverseObjectId == Guid.Empty || cache.TargetSystemIds.Count == 0)
            return;

        // The object's existing connections, for a rule scoped on a connection to an Object Type (#2021). Added only where the
        // cache holds none for it: a join a preview already recorded in memory is the newer answer and is kept.
        if (cache.ConnectionCriteriaObjectTypeIds.Count > 0 &&
            !cache.ConnectionCriteriaObjectTypeIds.Any(typeId => cache.Connections?.Has(metaverseObjectId, typeId) != null))
        {
            var typeIds = cache.ConnectionCriteriaObjectTypeIds;
            var existing = await SyncRepo.GetMetaverseObjectConnectionsAsync([metaverseObjectId], [.. typeIds]);
            cache.Connections = (cache.Connections ?? new MetaverseObjectConnections([], [], typeIds))
                .WithObject(metaverseObjectId, existing.JoinedObjectTypeIds(metaverseObjectId));
        }

        var accounts = await SyncRepo.GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync([metaverseObjectId], cache.TargetSystemIds);
        // Only the accounts this adds are loaded further: one the cache already holds has its values, and appending them again
        // would double every value the evaluation reads. They are loaded whole, so none is a partially loaded attribute.
        var accountIds = accounts.Where(entry => cache.CsoLookup.TryAdd(entry.Key, entry.Value)).Select(entry => entry.Value.Id).ToList();
        if (accountIds.Count == 0)
            return;

        var values = await SyncRepo.GetCsoAttributeValuesByCsoIdsAsync(accountIds);
        if (cache.CsoAttributeValues is not AppendableLookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue> appendable)
            cache.CsoAttributeValues = appendable = AppendableLookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue>.From(cache.CsoAttributeValues);
        foreach (var value in values)
            appendable.Append((value.ConnectedSystemObject.Id, value.AttributeId), value);

        if (cache.CsoIdsWithPersistedPendingExports != null)
            cache.CsoIdsWithPersistedPendingExports.UnionWith(await SyncRepo.GetConnectedSystemObjectIdsWithPendingExportsAsync(accountIds));

        cache.Coverage ??= [];
        foreach (var (accountId, ruleIds) in await SyncRepo.GetExportRuleCoveragesAsync(accountIds))
            cache.Coverage.TryAdd(accountId, ruleIds);
    }

    /// <summary>
    /// Puts an account a preview joins or projects only in memory in front of the export evaluation as the account it
    /// would be (#3170). The run evaluates the Metaverse Object of every join to an Object Type an enabled export rule
    /// writes to (<see cref="SyncEngine.JoinNeedsExportEvaluation"/>), and by then the account is joined in the database.
    /// The cache read cannot see the join a preview has not made, so without this the evaluation would find no account and
    /// propose creating one. The joined copy carries the join, its values are read as the cache reads them, and it holds
    /// no coverage (a join starts none). Nothing is written. Returns whether the object is to be evaluated.
    /// </summary>
    internal async Task<bool> RecordPreviewedAccountJoinAsync(ExportEvaluationCache cache, ConnectedSystemObject account,
        Guid metaverseObjectId, ConnectedSystemObjectJoinMethod method)
    {
        if (!SyncEngine.JoinNeedsExportEvaluation(account.TypeId, cache.ExportTargetObjectTypeIds))
            return false;

        var key = (metaverseObjectId, account.ConnectedSystemId);
        if (cache.CsoLookup.ContainsKey(key))
            return true;

        var joined = new ConnectedSystemObject
        {
            Id = account.Id,
            Created = account.Created,
            LastUpdated = account.LastUpdated,
            Type = account.Type,
            TypeId = account.TypeId,
            ConnectedSystem = account.ConnectedSystem,
            ConnectedSystemId = account.ConnectedSystemId,
            PartitionId = account.PartitionId,
            ExternalIdAttributeId = account.ExternalIdAttributeId,
            SecondaryExternalIdAttributeId = account.SecondaryExternalIdAttributeId,
            Status = account.Status,
            MetaverseObjectId = metaverseObjectId
        };
        joined.RecordJoin(method, null, DateTime.UtcNow);
        cache.CsoLookup[key] = joined;

        var values = await SyncRepo.GetCsoAttributeValuesByCsoIdsAsync([account.Id]);
        // Appended to, not rebuilt: a page can join hundreds of accounts, and rebuilding the lookup for each would cost the whole
        // page's values every time. The first join converts it once; later joins add only their own values.
        if (cache.CsoAttributeValues is not AppendableLookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue> appendable)
            cache.CsoAttributeValues = appendable = AppendableLookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue>.From(cache.CsoAttributeValues);
        foreach (var value in values)
            appendable.Append((value.ConnectedSystemObject.Id, value.AttributeId), value);
        if (cache.CsoIdsWithPersistedPendingExports != null &&
            (await SyncRepo.GetConnectedSystemObjectIdsWithPendingExportsAsync([account.Id])).Contains(account.Id))
            cache.CsoIdsWithPersistedPendingExports.Add(account.Id);
        return true;
    }

    private Task<MetaverseObjectConnections?> ReadConnectionsAsync(Guid metaverseObjectId, IEnumerable<SyncRule> exportRules) =>
        ReadConnectionsAsync([metaverseObjectId], exportRules);

    /// <summary>
    /// Records which Synchronisation Rule's provisioning decision produced an export, for a Create only.
    /// <para>
    /// This is the one moment the answer is known for certain. Delivering an initial password happens much
    /// later, once the account exists in the target and has an external id, and by then working out which rule
    /// was responsible would mean re-evaluating scope against rules that may have been edited in the meantime:
    /// expensive, and capable of reaching a different answer than the one that created the account.
    /// </para>
    /// <para>
    /// Deliberately null for updates and deletes. Only a create brings an account into existence, and a stamp on
    /// anything else would let delivery fire again later in that account's life.
    /// </para>
    /// </summary>
    private static int? ProvisioningRuleFor(PendingExportChangeType changeType, SyncRule exportRule) =>
        changeType == PendingExportChangeType.Create ? exportRule.Id : null;

    /// <summary>
    /// Resolves the Pending Export already attached to a PendingProvisioning CSO, ahead of an outbound
    /// staging decision: <see cref="SyncEngine.DecideOutboundStaging"/> needs it to tell a Create that has
    /// never been sent apart from one already sent (or auto-confirmed away) and awaiting confirmation.
    /// Checked only for a PendingProvisioning CSO - a Normal CSO's decision does not depend on it, and the
    /// lookup would be wasted work on the hot path otherwise. Consults the run's in-memory batch of Pending
    /// Exports staged so far this page first, where supplied (a CSO provisioned earlier in this same run
    /// has its Create only there, not yet in the database), then falls back to a lightweight database read.
    /// </summary>
    private async Task<PendingExport?> ResolveExistingPendingExportForStagingDecisionAsync(
        ConnectedSystemObject? existingCso,
        List<PendingExport>? existingPendingExports)
    {
        if (existingCso is not { Status: ConnectedSystemObjectStatus.PendingProvisioning })
            return null;

        var inMemory = existingPendingExports?.FirstOrDefault(pe => pe.ConnectedSystemObjectId == existingCso.Id);
        if (inMemory != null)
            return inMemory;

        return await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(existingCso.Id);
    }

    /// <summary>
    /// Creates or updates a PendingExport for an MVO change to a target system.
    /// For provisioning (Create) scenarios, also creates a CSO with Status=PendingProvisioning
    /// to establish the CSO↔MVO relationship before the object exists in the target system.
    /// </summary>
    /// <param name="mvo">The Metaverse Object that changed.</param>
    /// <param name="exportRule">The export rule to evaluate.</param>
    /// <param name="changedAttributes">The attributes that changed on the MVO.</param>
    /// <param name="removedAttributes">Optional set of attribute values that were removed (for multi-valued attr handling).</param>
    private async Task<PendingExport?> CreateOrUpdatePendingExportAsync(
        MetaverseObject mvo,
        SyncRule exportRule,
        List<MetaverseObjectAttributeValue> changedAttributes,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes = null)
    {
        // Find existing CSO for this MVO in the target system
        var existingCso = await SyncRepo.GetConnectedSystemObjectByMetaverseObjectIdAsync(mvo.Id, exportRule.ConnectedSystemId);
        var existingPendingExport = await ResolveExistingPendingExportForStagingDecisionAsync(existingCso, existingPendingExports: null);

        // The verdict comes from the pure engine (#288 extraction); this method is orchestration: resolve
        // the CSO, act on the verdict, compute the delta and persist.
        var decision = _syncEngine.DecideOutboundStaging(mvo, exportRule, existingCso, changedAttributes, recallSemantics: false, existingPendingExport);

        ConnectedSystemObject? csoForExport = existingCso;
        var createdNewCso = false;

        switch (decision.Outcome)
        {
            case OutboundStagingOutcome.ObjectTypeConflict:
                // This overload has no channel to a Run Profile Execution Item, so the conflict (#1331) is
                // logged rather than reported; the cached entry point used by the synchronisation engine
                // raises a CouldNotExportDueToExistingConnectedSystemObject RPEI.
                LogObjectTypeConflict(nameof(CreateOrUpdatePendingExportAsync), decision.Conflict!, exportRule.ConnectedSystemId);
                return null;

            case OutboundStagingOutcome.ProvisioningDeclined:
                Log.Debug("CreateOrUpdatePendingExportAsync: No CSO exists (or PendingProvisioning) and ProvisionToConnectedSystem is not enabled for rule {RuleName}",
                    exportRule.Name);
                return null;

            case OutboundStagingOutcome.PendingProvisioningChangesIrrelevant:
                Log.Debug("CreateOrUpdatePendingExportAsync: Skipping PendingProvisioning CSO {CsoId} for rule {RuleName} — " +
                    "none of the {ChangeCount} changed attributes map to this export rule's Attribute Flow Rules",
                    existingCso!.Id, exportRule.Name, changedAttributes.Count);
                return null;

            case OutboundStagingOutcome.ProvisionNewCso:
                // Create CSO with PendingProvisioning status to establish the relationship before export
                csoForExport = await CreatePendingProvisioningCsoAsync(mvo, exportRule);
                createdNewCso = true;
                break;

                // ReusePendingProvisioningCso and UpdateExistingCso: export onto the existing CSO.
        }

        var changeType = decision.ChangeType!.Value;

        // Create attribute value changes based on the export rule mappings
        // Note: No CSO attribute cache available in non-optimised path, so no-net-change detection is disabled
        var attributeChanges = CreateAttributeValueChanges(mvo, exportRule, changedAttributes, changeType,
            existingCso: existingCso, csoAttributeCache: null, out _, removedAttributes: removedAttributes);

        if (attributeChanges.Count == 0 && changeType == PendingExportChangeType.Update)
        {
            Log.Debug("CreateOrUpdatePendingExportAsync: No attribute changes for MVO {MvoId} to system {SystemId}",
                mvo.Id, exportRule.ConnectedSystemId);
            return null;
        }

        // For newly provisioned CSOs, add the secondary external ID value so confirming import can match
        // Don't add it for reused PendingProvisioning CSOs - they already have it from when they were created
        if (createdNewCso && csoForExport != null)
        {
            await AddSecondaryExternalIdToCsoAsync(csoForExport, attributeChanges, exportRule);
        }

        AddClassMembershipChanges(exportRule, csoForExport, changeType, attributeChanges);

        // Only set the FK property (ConnectedSystemObjectId), NOT the navigation property (ConnectedSystemObject).
        // Setting both can cause EF Core change tracker conflicts where the FK gets overwritten.
        var pendingExport = new PendingExport
        {
            Id = TimeOrderedIds.New(),
            ConnectedSystemId = exportRule.ConnectedSystemId,
            ConnectedSystemObjectId = csoForExport?.Id,
            ChangeType = changeType,
            Status = PendingExportStatus.Pending,
            SourceMetaverseObjectId = mvo.Id,
            AttributeValueChanges = new(attributeChanges),
            CreatedAt = DateTime.UtcNow,
            ProvisioningSyncRuleId = ProvisioningRuleFor(changeType, exportRule)
        };

        // Unique Value Generation (#242, Phase 2 work package H) integrity guard: this overload has no
        // run-scoped Unique Value Generation service to resolve a generated export mapping's marked change
        // through (unlike the batched, deferSave-aware overload the sync worker uses), so fail fast rather
        // than silently persist a change with a blank value (Synchronisation Integrity).
        ThrowIfPendingExportHasUnresolvedGeneration(pendingExport, nameof(CreateOrUpdatePendingExportAsync));

        await SyncRepo.CreatePendingExportAsync(pendingExport);

        Log.Information("CreateOrUpdatePendingExportAsync: Created {ChangeType} PendingExport {ExportId} for MVO {MvoId} to system {SystemName} with {AttrCount} attribute changes",
            changeType, pendingExport.Id, mvo.Id, exportRule.ConnectedSystem?.Name ?? exportRule.ConnectedSystemId.ToString(), attributeChanges.Count);

        return pendingExport;
    }

    /// <summary>
    /// Optimised version of CreateOrUpdatePendingExportAsync that uses pre-cached CSO lookup.
    /// Also updates the cache when new CSOs are created for provisioning.
    /// </summary>
    /// <param name="mvo">The Metaverse Object that changed.</param>
    /// <param name="exportRule">The export rule to evaluate.</param>
    /// <param name="changedAttributes">The attributes that changed on the MVO.</param>
    /// <param name="cache">The pre-loaded cache for CSO lookups.</param>
    /// <param name="removedAttributes">Optional set of attribute values that were removed (for multi-valued attr handling).</param>
    private async Task<PendingExport?> CreateOrUpdatePendingExportAsync(
        MetaverseObject mvo,
        SyncRule exportRule,
        List<MetaverseObjectAttributeValue> changedAttributes,
        ExportEvaluationCache cache,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes = null)
    {
        // Find existing CSO using cached lookup instead of database query
        var lookupKey = (mvo.Id, exportRule.ConnectedSystemId);
        cache.CsoLookup.TryGetValue(lookupKey, out var existingCso);
        var existingPendingExport = await ResolveExistingPendingExportForStagingDecisionAsync(existingCso, existingPendingExports: null);

        // The verdict comes from the pure engine (#288 extraction); this method is orchestration: resolve
        // the CSO from the cache, act on the verdict, compute the delta and persist.
        var decision = _syncEngine.DecideOutboundStaging(mvo, exportRule, existingCso, changedAttributes, recallSemantics: false, existingPendingExport);

        ConnectedSystemObject? csoForExport = existingCso;
        var createdNewCso = false;

        switch (decision.Outcome)
        {
            case OutboundStagingOutcome.ObjectTypeConflict:
                // This overload has no channel to a Run Profile Execution Item, so the conflict (#1331) is
                // logged rather than reported; the cached entry point used by the synchronisation engine
                // raises a CouldNotExportDueToExistingConnectedSystemObject RPEI.
                LogObjectTypeConflict(nameof(CreateOrUpdatePendingExportAsync), decision.Conflict!, exportRule.ConnectedSystemId);
                return null;

            case OutboundStagingOutcome.ProvisioningDeclined:
                Log.Debug("CreateOrUpdatePendingExportAsync: No CSO exists (or PendingProvisioning) and ProvisionToConnectedSystem is not enabled for rule {RuleName}",
                    exportRule.Name);
                return null;

            case OutboundStagingOutcome.PendingProvisioningChangesIrrelevant:
                Log.Debug("CreateOrUpdatePendingExportAsync: Skipping PendingProvisioning CSO {CsoId} for rule {RuleName} — " +
                    "none of the {ChangeCount} changed attributes map to this export rule's Attribute Flow Rules",
                    existingCso!.Id, exportRule.Name, changedAttributes.Count);
                return null;

            case OutboundStagingOutcome.ProvisionNewCso:
                // Create CSO with PendingProvisioning status to establish the relationship before export
                csoForExport = await CreatePendingProvisioningCsoAsync(mvo, exportRule);
                createdNewCso = true;

                // Update the cache with the newly created CSO so subsequent lookups find it
                cache.CsoLookup[lookupKey] = csoForExport;
                break;

                // ReusePendingProvisioningCso and UpdateExistingCso: export onto the existing CSO.
        }

        var changeType = decision.ChangeType!.Value;

        // Create attribute value changes based on the export rule mappings
        // Note: CSO attribute cache is not available in the global ExportEvaluationCache -
        // the per-page cache is managed by sync processors and passed via the overload below
        var attributeChanges = CreateAttributeValueChanges(mvo, exportRule, changedAttributes, changeType,
            existingCso: existingCso, csoAttributeCache: null, out _, removedAttributes: removedAttributes);

        if (attributeChanges.Count == 0 && changeType == PendingExportChangeType.Update)
        {
            Log.Debug("CreateOrUpdatePendingExportAsync: No attribute changes for MVO {MvoId} to system {SystemId}",
                mvo.Id, exportRule.ConnectedSystemId);
            return null;
        }

        // For newly provisioned CSOs, add the secondary external ID value so confirming import can match
        // Don't add it for reused PendingProvisioning CSOs - they already have it from when they were created
        if (createdNewCso && csoForExport != null)
        {
            await AddSecondaryExternalIdToCsoAsync(csoForExport, attributeChanges, exportRule);
        }

        AddClassMembershipChanges(exportRule, csoForExport, changeType, attributeChanges);

        var csoId = csoForExport?.Id;
        Log.Verbose("CreateOrUpdatePendingExportAsync: Creating Pending Export. csoForExport={CsoForExport}, csoId={CsoId}, changeType={ChangeType}",
            csoForExport != null ? csoForExport.Id.ToString() : "null", csoId?.ToString() ?? "null", changeType);

        // Only set the FK property (ConnectedSystemObjectId), NOT the navigation property (ConnectedSystemObject).
        // Setting both can cause EF Core change tracker conflicts where the FK gets overwritten.
        // When both are set, EF Core's relationship fixup may use the navigation property's tracking state
        // to determine the FK value, which can result in null FKs for entities loaded from different contexts.
        var pendingExport = new PendingExport
        {
            Id = TimeOrderedIds.New(),
            ConnectedSystemId = exportRule.ConnectedSystemId,
            ConnectedSystemObjectId = csoId,
            ChangeType = changeType,
            Status = PendingExportStatus.Pending,
            SourceMetaverseObjectId = mvo.Id,
            AttributeValueChanges = new(attributeChanges),
            CreatedAt = DateTime.UtcNow,
            ProvisioningSyncRuleId = ProvisioningRuleFor(changeType, exportRule)
        };

        // Unique Value Generation (#242, Phase 2 work package H) integrity guard: see the non-cached overload
        // above for the rationale.
        ThrowIfPendingExportHasUnresolvedGeneration(pendingExport, nameof(CreateOrUpdatePendingExportAsync));

        // Save immediately - batching causes memory pressure with large datasets (5000+ objects)
        // which leads to worse performance than individual saves due to GC overhead
        await SyncRepo.CreatePendingExportAsync(pendingExport);

        Log.Debug("CreateOrUpdatePendingExportAsync: Created {ChangeType} PendingExport {ExportId} for MVO {MvoId} to system {SystemName} with {AttrCount} attribute changes, CsoId={CsoId}",
            changeType, pendingExport.Id, mvo.Id, exportRule.ConnectedSystem?.Name ?? exportRule.ConnectedSystemId.ToString(), attributeChanges.Count, pendingExport.ConnectedSystemObjectId);

        return pendingExport;
    }

    /// <summary>
    /// Creates or updates a Pending Export with no-net-change detection.
    /// Returns both the Pending Export (if created) and the count of attributes skipped due to no-net-change.
    /// Uses cache.CsoAttributeValues for no-net-change detection against target CSO attributes.
    /// </summary>
    /// <param name="mvo">The Metaverse Object that changed.</param>
    /// <param name="exportRule">The export rule to evaluate.</param>
    /// <param name="changedAttributes">The attributes that changed on the MVO.</param>
    /// <param name="cache">The pre-loaded cache from BuildExportEvaluationCacheAsync (includes target CSO attributes).</param>
    /// <param name="deferSave">When true, Pending Exports and provisioning CSOs are not saved to the database
    /// and the caller is responsible for batch saving. Default is false for backwards compatibility.</param>
    /// <param name="removedAttributes">Optional set of attribute values that were removed (for multi-valued attr handling).</param>
    /// <param name="existingPendingExports">Optional list of Pending Exports already staged for batch save (e.g., from drift detection).
    /// Used to merge attribute changes in-memory instead of creating duplicates. Export evaluation values win on conflict.</param>
    /// <returns>Tuple containing the Pending Export (if created), CSO created for provisioning (if any), and no-net-change count.</returns>
    /// <summary>
    /// Decides whether an outbound Synchronisation Rule may export to the Connected System Object already
    /// occupying a Metaverse Object's single slot in the target Connected System, returning a conflict when
    /// that Object is of a different Connected System Object Type than the Rule targets.
    /// </summary>
    /// <remarks>
    /// A Metaverse Object holds at most one Connected System Object per Connected System (an application
    /// invariant that IX_ConnectedSystemObjects_ConnectedSystemId_MetaverseObjectId_Unique also backs), so a
    /// second Rule wanting a different Object Type has nowhere to put one. Pending Provisioning Objects
    /// count as occupying the slot: the Rule would otherwise take the provisioning path and try to create a
    /// second Object for the Metaverse Object, which that index rejects. An Object joined to no Metaverse
    /// Object occupies nothing, so export matching is still free to claim it.
    /// </remarks>
    /// <summary>
    /// Logs an Object Type conflict identically wherever it is detected, so the three export entry points
    /// read the same way in a service log.
    /// </summary>
    /// <remarks>
    /// Warning, not Error. This is a handled, per-object configuration outcome, not a failure of the
    /// synchronisation run: the authoritative report is the CouldNotExportDueToExistingConnectedSystemObject
    /// Run Profile Execution Item raised against the Activity. Logging it at Error would emit one application
    /// error per object per Rule (a single misconfiguration over fifty objects yields a hundred lines), burying
    /// genuine errors and tripping any consumer that treats an Error line as a run-level failure.
    /// </remarks>
    private static void LogObjectTypeConflict(string caller, ExportObjectTypeConflict conflict, int connectedSystemId)
    {
        Log.Warning("{Caller}: Synchronisation Rule '{SyncRule}' targets Connected System Object Type '{TargetType}', but " +
            "Metaverse Object {MvoId} already holds Connected System Object {CsoId} of type '{ExistingType}' in Connected " +
            "System {SystemId}. A Metaverse Object can hold only one Connected System Object per Connected System, so " +
            "nothing was staged for this Rule.",
            caller, LogSanitiser.Sanitise(conflict.SyncRuleName), LogSanitiser.Sanitise(conflict.TargetObjectTypeName),
            conflict.MetaverseObjectId, conflict.ExistingConnectedSystemObjectId,
            LogSanitiser.Sanitise(conflict.ExistingObjectTypeName), connectedSystemId);
    }

    /// <summary>
    /// Settles each Connected System Object a covering export Synchronisation Rule would take over (#2822). An account that
    /// exists has its join re-pointed, persisted, and the hand-over recorded for the worker to report. An account not created
    /// yet, whose Create is provably unsent, is instead withdrawn (#3197): the Create carries the departed rule's values and
    /// provisioning rule, so the covering rule provisions afresh as it would for an object it had never covered, and the
    /// evaluation caches forget the cancelled account so it does.
    /// </summary>
    private async Task AdoptHandedOverObjectsAsync(MetaverseObject mvo, ExportEvaluationCache cache, IReadOnlyList<SyncRule> exportRules,
        IReadOnlyList<SyncRule> inScopeExportRules, IReadOnlyList<SyncRule> standaloneExportRules,
        List<PendingExport>? existingPendingExports, ExportEvaluationResult result)
    {
        var handOvers = standaloneExportRules
            .Select(rule => (Rule: rule, Cso: cache.CsoLookup.TryGetValue((mvo.Id, rule.ConnectedSystemId), out var cso) ? cso : null))
            .Select(pair => (pair.Rule, pair.Cso, HandOver: SyncEngine.FindExportRuleHandOver(mvo, pair.Rule, pair.Cso, exportRules, inScopeExportRules)))
            .Where(adoption => adoption.HandOver != null)
            .ToList();
        if (handOvers.Count == 0)
            return;

        var adoptions = new List<(SyncRule Rule, ConnectedSystemObject Cso, ExportRuleHandOver HandOver)>();
        foreach (var (rule, cso, handOver) in handOvers)
        {
            var account = cso!;
            var persistedCreate = await ReadPersistedPendingExportForHandOverAsync(account, cache);
            if (SyncEngine.DecideExportRuleHandOver(handOver!, account, persistedCreate) == ExportRuleHandOverVerdict.HandOver)
            {
                adoptions.Add((rule, account, handOver!));
                continue;
            }

            await DeleteNeverExportedProvisioningAsync(mvo, account);
            cache.CsoLookup.Remove((mvo.Id, account.ConnectedSystemId));
            cache.Coverage?.Remove(account.Id);
            cache.CsoIdsWithPersistedPendingExports?.Remove(account.Id);
            existingPendingExports?.RemoveAll(pe => pe.ConnectedSystemObjectId == account.Id);
            result.CancelledProvisionings.Add(new CancelledProvisioning(account.Id, account.ConnectedSystemId, mvo.Id, account.TypeId));

            Log.Information("Export evaluation: Connected System Object {CsoId} for Metaverse Object {MvoId} was not created yet when export rule " +
                "{DepartedRule} left its scope; its queued Create was withdrawn and {CoveringRule} provisions the object afresh.",
                account.Id, mvo.Id, LogSanitiser.Sanitise(handOver!.DepartedSyncRuleName), LogSanitiser.Sanitise(handOver.CoveringSyncRuleName));
        }

        if (adoptions.Count == 0)
            return;

        foreach (var (rule, cso, _) in adoptions)
            cso.RecordJoinAdoption(rule);
        await SyncRepo.UpdateConnectedSystemObjectJoinStatesAsync([.. adoptions.Select(adoption => adoption.Cso)]);

        foreach (var handOver in adoptions.Select(adoption => adoption.HandOver))
        {
            Log.Information("Export evaluation: Connected System Object {CsoId} for Metaverse Object {MvoId} left the scope of export rule " +
                "{DepartedRule}; {CoveringRule} still covers it and now manages it.",
                handOver.ConnectedSystemObjectId, mvo.Id, LogSanitiser.Sanitise(handOver.DepartedSyncRuleName),
                LogSanitiser.Sanitise(handOver.CoveringSyncRuleName));
            result.HandOvers.Add(handOver);
        }
    }

    /// <summary>
    /// The persisted Pending Export of an account not created yet, for the hand-over verdict. Only a persisted one counts: a
    /// Create held only in the page's batch is deferred to the page flush with its account, which unwinds it itself. Read
    /// only for an account still pending provisioning, and not at all where the page already knows it has none.
    /// </summary>
    private async Task<PendingExport?> ReadPersistedPendingExportForHandOverAsync(ConnectedSystemObject account, ExportEvaluationCache cache)
    {
        if (account.Status != ConnectedSystemObjectStatus.PendingProvisioning)
            return null;
        if (cache.CsoIdsWithPersistedPendingExports != null && !cache.CsoIdsWithPersistedPendingExports.Contains(account.Id))
            return null;
        return await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(account.Id);
    }

    /// <summary>
    /// Logs an object that two or more export rules cover in one Connected System and Object Type (#2820). The worker's
    /// ExportRuleOverlap RPEI is the authoritative report; this keeps the log in step with it.
    /// </summary>
    private static void LogExportRuleOverlap(ExportRuleOverlap overlap)
    {
        Log.Warning("Export evaluation: Metaverse Object {MvoId} is in scope of {RuleCount} export Synchronisation Rules that target " +
            "Connected System Object Type '{ObjectType}' in Connected System {SystemId} ({Rules}). Only one rule may manage the " +
            "object, so nothing was staged for any of them.",
            overlap.MetaverseObjectId, overlap.SyncRuleNames.Count, LogSanitiser.Sanitise(overlap.ObjectTypeName),
            overlap.ConnectedSystemId, LogSanitiser.Sanitise(string.Join(", ", overlap.SyncRuleNames)));
    }

    /// <summary>
    /// Whether an export rule leaving the Metaverse Object's scope leaves <paramref name="account"/> in place: another rule
    /// manages it, another rule keeps it (#2822, #2826), or the rule never covered it and so has no say over it (#3170). Logs
    /// which, at Debug, as the decision is the configuration's normal state for every object that moves between rules.
    /// </summary>
    /// <param name="coveringRuleIds">The export rules recorded as covering <paramref name="account"/>.</param>
    /// <param name="workingSet">Records an account left alone because the rule never covered it, for the run's summary.</param>
    private static bool SkipsDeprovisioningOnScopeExit(MetaverseObject mvo, SyncRule exportRule, ConnectedSystemObject account,
        IReadOnlyList<SyncRule> inScopeExportRules, int? managingRuleIdBeforeExit, IReadOnlySet<int> coveringRuleIds,
        ExportEvaluationWorkingSet workingSet)
    {
        // Until JIM has finished recording which accounts the rule covers it cannot say the rule covered this one, and a
        // rule that does not know what it covers deprovisions nothing: that would delete accounts the rule never had.
        var coverageKnown = exportRule.CoverageRecordedAt != null;
        if (!managingRuleIdBeforeExit.HasValue && !coverageKnown)
        {
            // Warned once per rule per run from the run's tally, not per object.
            Log.Debug("EvaluateOutOfScopeExportsAsync: MVO {MvoId} is out of scope for export rule {RuleName}, but JIM has not finished " +
                "recording which accounts that rule covers, so CSO {CsoId} is not deprovisioned.",
                mvo.Id, LogSanitiser.Sanitise(exportRule.Name), account.Id);
            workingSet.RecordUnrecordedCoverageRule(new UnrecordedCoverageRule(exportRule.Id, exportRule.Name));
            return true;
        }

        var coveredByDepartingRule = coverageKnown && coveringRuleIds.Contains(exportRule.Id);
        var scopeExit = SyncEngine.DecideExportScopeExit(exportRule, managingRuleIdBeforeExit, inScopeExportRules, coveredByDepartingRule);
        switch (scopeExit.Outcome)
        {
            case ExportScopeExitOutcome.ManagedByAnotherRule:
                Log.Debug("EvaluateOutOfScopeExportsAsync: MVO {MvoId} is out of scope for export rule {RuleName}, but CSO {CsoId} is " +
                    "managed by another export rule ({ManagingRule}), so this rule does not deprovision it.",
                    mvo.Id, LogSanitiser.Sanitise(exportRule.Name), account.Id, LogSanitiser.Sanitise(account.JoinSyncRuleName));
                return true;

            case ExportScopeExitOutcome.KeptByCoveringRule:
                Log.Debug("EvaluateOutOfScopeExportsAsync: MVO {MvoId} is out of scope for export rule {RuleName}, but {CoveringRule} " +
                    "still covers it, so CSO {CsoId} is not deprovisioned.",
                    mvo.Id, LogSanitiser.Sanitise(exportRule.Name), LogSanitiser.Sanitise(scopeExit.CoveringRule!.Name), account.Id);
                // The rule no longer has a say over an account no rule manages: a sibling keeps it (#3170).
                if (!managingRuleIdBeforeExit.HasValue)
                    workingSet.RecordCoverageEnded(new ExportRuleCoverageEnd(account.Id, exportRule.Id));
                return true;

            case ExportScopeExitOutcome.NeverCovered:
                Log.Debug("EvaluateOutOfScopeExportsAsync: MVO {MvoId} is out of scope for export rule {RuleName}, but the rule never covered " +
                    "CSO {CsoId} and no export rule manages it, so the rule has no say over it and does not deprovision it.",
                    mvo.Id, LogSanitiser.Sanitise(exportRule.Name), account.Id);
                workingSet.RecordNeverCoveredAccount(new NeverCoveredAccount(account.Id, exportRule.Id, exportRule.Name));
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// The export rules recorded as covering <paramref name="account"/> (#3170). Read from the page's loaded coverage where it
    /// has one; otherwise (a cache built outside synchronisation, or no cache) read from the repository, once per account for the
    /// evaluation, in <paramref name="readForAccounts"/>. Only an account no export rule manages needs it, so a managed
    /// account reads nothing.
    /// </summary>
    private async Task<IReadOnlySet<int>> GetCoveringRuleIdsAsync(ExportEvaluationCache? cache, ConnectedSystemObject account,
        int? managingRuleId, Dictionary<Guid, HashSet<int>> readForAccounts)
    {
        if (managingRuleId.HasValue)
            return new HashSet<int>();

        if (cache?.Coverage != null)
            return cache.Coverage.TryGetValue(account.Id, out var held) ? held : new HashSet<int>();

        if (!readForAccounts.TryGetValue(account.Id, out var read))
        {
            var rows = await SyncRepo.GetExportRuleCoveragesAsync([account.Id]);
            readForAccounts[account.Id] = read = rows.TryGetValue(account.Id, out var ruleIds) ? ruleIds : [];
        }

        return read;
    }

    /// <summary>
    /// Whether <paramref name="exportRule"/> cannot know it covered <paramref name="account"/>, because JIM has not finished
    /// recording which accounts the rule covers and no export rule manages the account (#3170). Such a rule deprovisions
    /// nothing, as the run decides in <see cref="SkipsDeprovisioningOnScopeExit"/>.
    /// </summary>
    private static bool SyncRuleLacksSayOverAccount(SyncRule exportRule, ConnectedSystemObject account) =>
        exportRule.CoverageRecordedAt == null && SyncEngine.ManagingExportRuleId(account) == null;

    /// <summary>
    /// The export rule that managed <paramref name="account"/> when the scope-exit evaluation first saw it (#2826), so a rule
    /// judged after another has disconnected the account (clearing its join record) is still judged against that rule.
    /// </summary>
    private static int? ManagingRuleIdBeforeExit(Dictionary<Guid, int?> managingRuleIdsBeforeExit, ConnectedSystemObject account)
    {
        if (!managingRuleIdsBeforeExit.TryGetValue(account.Id, out var managingRuleId))
            managingRuleIdsBeforeExit[account.Id] = managingRuleId = SyncEngine.ManagingExportRuleId(account);
        return managingRuleId;
    }

    /// <summary>
    /// The in-scope export rules that may stage for the Metaverse Object, for the overloads with no channel to a Run Profile
    /// Execution Item, which only tests call: a rule sharing its account with another is logged and held back, as #2820 held
    /// every such rule back. Several rules stage into one account together only through
    /// <see cref="EvaluateExportRulesWithNoNetChangeDetectionAsync"/> (#2826), the path every run and preview takes.
    /// </summary>
    private static List<SyncRule> StandaloneExportRulesLoggingOverlaps(MetaverseObject mvo, List<SyncRule> inScopeExportRules)
    {
        foreach (var overlap in SyncEngine.FindExportRuleOverlaps(mvo, inScopeExportRules, _ => null))
            LogExportRuleOverlap(overlap);
        return SyncEngine.StandaloneExportRules(inScopeExportRules);
    }

    /// <summary>
    /// The fault guard for a member attribute loaded in part (#2832): every change no-net-change detection judged against
    /// such an attribute must be an Add or Remove naming one of the Metaverse Objects its values were loaded for, the only
    /// question they answer exactly. Anything else would be judged against an incomplete set, so evaluation stops rather
    /// than stage, or drop, a change on a wrong answer. The planner never produces that case
    /// (<see cref="ExportEvaluationMemberLoadPlanner"/>); this catches a future path that would.
    /// </summary>
    internal static void EnsureJudgedByLoadedValues(ExportEvaluationCache cache, Guid csoId, IEnumerable<PendingExportAttributeValueChange> judged)
    {
        if (cache.PartiallyLoadedCsoAttributeValues.Count == 0)
            return;

        foreach (var change in judged)
        {
            if (!cache.PartiallyLoadedCsoAttributeValues.TryGetValue((csoId, change.AttributeId), out var loadedFor))
                continue;

            var answerable = change.ChangeType is PendingExportAttributeChangeType.Add or PendingExportAttributeChangeType.Remove &&
                             !change.ResolvedReferenceCsoId.HasValue &&
                             SyncEngine.NamedMetaverseObjectId(change) is { } named &&
                             loadedFor.Contains(named);
            if (!answerable)
            {
                throw new InvalidOperationException(
                    $"Export evaluation judged a {change.ChangeType} change to attribute {change.AttributeId} of Connected System Object {csoId} " +
                    "against values loaded only for the members this page changes. Judged against an incomplete set, it could be staged or " +
                    "dropped wrongly, so the evaluation stops instead.");
            }
        }
    }

    /// <summary>
    /// Whether the account's Pending Export, staged on this page or persisted by an earlier run, already re-enables it
    /// (#3356), so an evaluation with nothing else to stage leaves it as it is.
    /// </summary>
    private async Task<bool> IsReEnableAlreadyQueuedAsync(Guid csoId, PendingExport? groupPendingExport, List<PendingExport>? existingPendingExports)
    {
        var staged = groupPendingExport ?? existingPendingExports?.FirstOrDefault(pe => pe.ConnectedSystemObjectId == csoId);
        if (staged != null)
            return staged.ReEnablesAccount;

        return await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(csoId) is { ReEnablesAccount: true };
    }

    internal static ExportObjectTypeConflict? DetectObjectTypeConflict(
        MetaverseObject mvo,
        SyncRule exportRule,
        ConnectedSystemObject? existingCso)
        => SyncEngine.DetectExportObjectTypeConflict(mvo, exportRule, existingCso);

    /// <returns>
    /// <c>PendingExport</c> is a brand-new Pending Export the caller must add to its batch. <c>MergedExistingPendingExport</c>
    /// is instead set when this call merged its attribute changes into an ALREADY-STAGED Pending Export from
    /// <paramref name="existingPendingExports"/> (e.g. one drift detection staged earlier in the same page): that
    /// row already belongs to the caller's batch, so it must never be added again, but a generated export
    /// mapping's change merged into it still needs <c>SyncTaskProcessorBase.ResolveExportGeneratedValuesAsync</c>
    /// to see and resolve it (#242; before this field existed, a marker merged this way was invisible to the
    /// resolver and reached <c>FlushPendingExportOperationsAsync</c>'s integrity guard unresolved, throwing).
    /// The two are never both set.
    /// </returns>
    private async Task<(PendingExport? PendingExport, PendingExport? MergedExistingPendingExport, ConnectedSystemObject? ProvisioningCso, int CsoAlreadyCurrentCount)> CreateOrUpdatePendingExportWithNoNetChangeAsync(
        MetaverseObject mvo,
        SyncRule exportRule,
        List<MetaverseObjectAttributeValue> changedAttributes,
        ExportEvaluationCache cache,
        bool deferSave = false,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes = null,
        List<PendingExport>? existingPendingExports = null,
        Dictionary<string, object?>? mvAttributeDictionary = null,
        IReadOnlyDictionary<Guid, ResolvedRecallReference>? preResolvedReferenceValues = null,
        bool recallSemantics = false,
        List<AttributeFlowError>? flowErrors = null,
        List<ExportObjectTypeConflict>? objectTypeConflicts = null,
        List<PendingExportChangesWithdrawal>? withdrawals = null,
        List<ProvisioningMatchError>? provisioningMatchErrors = null,
        PendingExport? groupPendingExport = null,
        IReadOnlySet<int>? clashedAttributeIds = null,
        bool stageEveryMapping = false,
        List<PendingExportAttributeValueChange>? recallChanges = null,
        int? withdrawQueuedChangesOfRuleId = null,
        List<PendingExportChangesAppended>? appendedChanges = null,
        bool groupPendingExportStagedHere = false,
        IReadOnlyCollection<SyncRule>? reEnableCoveringRules = null)
    {
        // Find existing CSO using cached lookup instead of database query
        var lookupKey = (mvo.Id, exportRule.ConnectedSystemId);
        cache.CsoLookup.TryGetValue(lookupKey, out var existingCso);

        // The Pending Export another rule covering the same account staged earlier in this evaluation (#2826): this rule's
        // changes merge into it rather than staging a second one for the same Connected System Object.
        var groupPendingExportForCso = existingCso != null && groupPendingExport?.ConnectedSystemObjectId == existingCso.Id
            ? groupPendingExport
            : null;

        // Resolved once, ahead of the decision, and reused below in the merge-fallback block instead of a
        // second database round trip for the same row (only ever relevant for a PendingProvisioning CSO).
        // Named distinctly from the in-memory-batch "existingPendingExport" local further down (a
        // different, narrower lookup scoped to Update merges only) to avoid shadowing it.
        var existingPendingExportForDecision = existingCso is { Status: ConnectedSystemObjectStatus.PendingProvisioning } && groupPendingExportForCso != null
            ? groupPendingExportForCso
            : await ResolveExistingPendingExportForStagingDecisionAsync(existingCso, existingPendingExports);

        // The verdict comes from the pure engine (#288 extraction); this method is orchestration: resolve
        // the CSO, attempt export matching where the verdict provisions, compute the delta and persist. The
        // lookup is keyed by (Metaverse Object, Connected System) with no Object Type in it, so a Rule
        // targeting a different Object Type resolves to whichever Object holds that slot; the engine reports
        // that conflict (#1331) and the Metaverse Object's other export Rules are unaffected.
        var decision = _syncEngine.DecideOutboundStaging(mvo, exportRule, existingCso, changedAttributes, recallSemantics, existingPendingExportForDecision,
            groupCreateStagedThisEvaluation: groupPendingExportForCso?.ChangeType == PendingExportChangeType.Create,
            stagesRegardlessOfWhatChanged: stageEveryMapping || recallChanges != null);

        if (decision.Outcome == OutboundStagingOutcome.ObjectTypeConflict)
        {
            objectTypeConflicts?.Add(decision.Conflict!);
            LogObjectTypeConflict(nameof(CreateOrUpdatePendingExportWithNoNetChangeAsync), decision.Conflict!, exportRule.ConnectedSystemId);
            return (null, null, null, 0);
        }

        // Reference recall must never provision (#1003): a referencing object with no presence in
        // the target has nothing there to remove a member from. This also protects a pending
        // Create export: without the guard, the merge below would delete it and the recall
        // caller's Update-only filter would then discard the merged Create, silently losing the
        // provisioning export (a pre-#1003 defect).
        if (decision.Outcome == OutboundStagingOutcome.RecallSkippedNoTargetPresence)
        {
            Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: Recall skipping MVO {MvoId} for system {SystemId}: " +
                "no exportable presence (CSO {CsoStatus})",
                mvo.Id, exportRule.ConnectedSystemId, existingCso?.Status.ToString() ?? "absent");
            return (null, null, null, 0);
        }

        PendingExportChangeType changeType;
        ConnectedSystemObject? csoForExport = existingCso;
        ConnectedSystemObject? provisioningCso = null;
        var createdNewCso = false;

        Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: MVO {MvoId} to system {SystemId}: existingCso={ExistingCso}, csoStatus={CsoStatus}, needsProvisioning={NeedsProvisioning}",
            mvo.Id, exportRule.ConnectedSystemId,
            existingCso != null ? existingCso.Id.ToString() : "null",
            existingCso?.Status.ToString() ?? "N/A",
            decision.Outcome != OutboundStagingOutcome.UpdateExistingCso);

        switch (decision.Outcome)
        {
            case OutboundStagingOutcome.ProvisioningDeclined:
                Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: No CSO exists (or PendingProvisioning) and ProvisionToConnectedSystem is not enabled for rule {RuleName}",
                    exportRule.Name);
                return (null, null, null, 0);

            case OutboundStagingOutcome.PendingProvisioningChangesIrrelevant:
                // Restaging the existing Create Pending Export from changes irrelevant to this rule would
                // misattribute it to this sync in the causality tree.
                Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: Skipping PendingProvisioning CSO {CsoId} for rule {RuleName} — " +
                    "none of the {ChangeCount} changed attributes map to this export rule's Attribute Flow Rules",
                    existingCso!.Id, exportRule.Name, changedAttributes.Count);
                return (null, null, null, 0);

            case OutboundStagingOutcome.ReusePendingProvisioningCso:
                // Reuse existing PendingProvisioning CSO (already has secondary external ID); a previous
                // sync already created the Create PE with all mapped attributes.
                changeType = PendingExportChangeType.Create;
                break;

            case OutboundStagingOutcome.ProvisionNewCso:
                // Before provisioning, attempt export matching to find an existing CSO in the target system.
                // This prevents creating duplicates when the object already exists in the target. Matching is
                // data access, so it stays orchestrator-side; a matched and claimed CSO turns the verdict's
                // Create into an Update.
                ExportMatch? match;
                using (JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("ExportMatching"))
                {
                    try
                    {
                        match = await AttemptExportMatchingAsync(mvo, exportRule, cache);
                    }
                    catch (Exception ex) when (ex is MultipleMatchesException or ObjectMatchingRuleFailedException or MatchHeldByAnotherTypeException && provisioningMatchErrors != null)
                    {
                        // Neither joined nor provisioned (#2052): reported for the administrator to resolve, as an
                        // Object Type conflict is, and the Metaverse Object's other export rules carry on.
                        provisioningMatchErrors!.Add(DescribeProvisioningMatchError(mvo, exportRule, ex));
                        Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: Export matching stopped MVO {MvoId} for rule {RuleName}: {Reason}",
                            mvo.Id, exportRule.Name, ex.Message);
                        return (null, null, null, 0);
                    }
                }

                var matchedCso = match?.ConnectedSystemObject;
                if (matchedCso != null)
                {
                    // Claim the CSO atomically: the eligibility check above is a point-in-time read,
                    // so two Metaverse Objects can both reach here for the same CSO in overlapping
                    // evaluations (#1051). The conditional UPDATE re-checks MetaverseObjectId IS NULL
                    // at write time, so only one caller wins the join; on failure, fall through to
                    // provisioning below by clearing matchedCso.
                    var dateJoined = DateTime.UtcNow;
                    var matchedCsoId = matchedCso.Id;
                    var claimed = await SyncRepo.TryClaimConnectedSystemObjectForJoinAsync(matchedCsoId, mvo.Id, dateJoined, exportRule.Id, exportRule.Name,
                        match!.Rule.Id > 0 ? match.Rule.Id : null, match.MatchedValue);

                    // Whether the claim won or lost, this Connected System Object must not be offered to
                    // any other Metaverse Object evaluated later on this page: a win means it is now
                    // joined, a loss means another Metaverse Object has already claimed it.
                    if (claimed)
                        cache.MarkExportMatchJoined(matchedCsoId, mvo.Type.Id);
                    else
                        cache.RemoveExportMatch(matchedCsoId);

                    if (!claimed)
                    {
                        Log.Warning("CreateOrUpdatePendingExportWithNoNetChangeAsync: Export matching found Connected System Object {CsoId} for Metaverse Object {MvoId} in system {SystemId}, but another Metaverse Object claimed it first; falling back to provisioning",
                            matchedCsoId, mvo.Id, exportRule.ConnectedSystemId);
                        matchedCso = null;
                    }
                    else
                    {
                        // Fix up the tracked instance to match the conditional UPDATE: raw SQL bypasses
                        // the change tracker, so without this the next SaveChangesAsync could write
                        // stale values back over the claimed row.
                        matchedCso.MetaverseObjectId = mvo.Id;
                        matchedCso.Status = ConnectedSystemObjectStatus.Normal;
                        matchedCso.RecordJoin(ConnectedSystemObjectJoinMethod.ExportMatching, exportRule, dateJoined, match.Rule, match.MatchedValue);

                        Log.Information("CreateOrUpdatePendingExportWithNoNetChangeAsync: Export matching found existing CSO {CsoId} for MVO {MvoId} in system {SystemId}: joined instead of provisioning",
                            matchedCso.Id, mvo.Id, exportRule.ConnectedSystemId);
                    }
                }

                if (matchedCso != null)
                {
                    // Join the MVO to the existing CSO instead of provisioning
                    // Update cache so subsequent lookups find the joined CSO
                    cache.CsoLookup[lookupKey] = matchedCso;

                    csoForExport = matchedCso;
                    changeType = PendingExportChangeType.Update;
                }
                else
                {
                    // No match found: create CSO with PendingProvisioning status to establish the relationship before export
                    // When deferSave is true, CSO is created in-memory and the caller batch-saves it
                    using (JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("CreateProvisioningCso"))
                    {
                        csoForExport = await CreatePendingProvisioningCsoAsync(mvo, exportRule, deferSave);
                        provisioningCso = csoForExport; // Track for batch saving
                    }

                    // Update the cache with the newly created CSO so subsequent lookups find it
                    cache.CsoLookup[lookupKey] = csoForExport;
                    createdNewCso = true;
                    changeType = PendingExportChangeType.Create;
                }
                break;

            default:
                changeType = PendingExportChangeType.Update;
                break;
        }

        // Whether the Update also re-enables an account JIM disabled when its person left (#3356). Decided once the account is
        // known, since a rejoin by export matching finds it only above. Null rules: a recall, which asserts nothing about it.
        var reEnablesAccount = reEnableCoveringRules != null && changeType == PendingExportChangeType.Update && csoForExport != null &&
                               _syncEngine.ShouldReEnableReturningAccount(csoForExport, reEnableCoveringRules,
                                   cache.DisableAttributeNames.GetValueOrDefault(exportRule.ConnectedSystemId));

        // Create attribute value changes with no-net-change detection.
        // Use cache.CsoAttributeValues which contains TARGET CSO attribute values (loaded at sync start).
        // The csoAttributeCache parameter (from sync processor) contains SOURCE CSO values which is incorrect
        // for detecting no-net-change on exports to target systems.
        List<PendingExportAttributeValueChange> attributeChanges;
        int csoAlreadyCurrentCount;
        // The changes no-net-change detection skipped because the target already holds what they would set. They
        // withdraw any change still queued for the same attribute (or value), below: the Metaverse and the target
        // already agree, so a queued change there no longer reflects the Metaverse and must not be exported.
        var alreadyCurrentChanges = new List<PendingExportAttributeValueChange>();
        using (var attrSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("CreateAttributeValueChanges"))
        {
            attrSpan.SetTag("mappingCount", exportRule.AttributeFlowRules.Count);
            attrSpan.SetTag("changeType", changeType.ToString());

            // A recall (#2826) stages the clearing changes it was given, already judged against what the account holds; the
            // rule's Attribute Flows are not evaluated, since it no longer covers the object.
            if (recallChanges != null)
            {
                attributeChanges = recallChanges;
                csoAlreadyCurrentCount = 0;
            }
            else
            {
                attributeChanges = CreateAttributeValueChanges(mvo, exportRule, changedAttributes, changeType,
                    existingCso: existingCso, csoAttributeCache: cache.CsoAttributeValues, out csoAlreadyCurrentCount,
                    removedAttributes: removedAttributes, mvAttributeDictionary: mvAttributeDictionary,
                    preResolvedReferenceValues: preResolvedReferenceValues, flowErrors: flowErrors,
                    noNetChangeSkipped: alreadyCurrentChanges, stageEveryMapping: stageEveryMapping);
            }

            // An attribute another rule covering the account also writes is staged by neither (#2826), and so withdraws
            // nothing queued for it either: which value is right is not this rule's to decide.
            if (clashedAttributeIds is { Count: > 0 })
            {
                attributeChanges.RemoveAll(change => clashedAttributeIds.Contains(change.AttributeId));
                alreadyCurrentChanges.RemoveAll(change => clashedAttributeIds.Contains(change.AttributeId));
            }

            attrSpan.SetTag("changeCount", attributeChanges.Count);
            attrSpan.SetTag("skippedNoNetChange", csoAlreadyCurrentCount);
            attrSpan.SetSuccess();
        }

        // Every change no-net-change detection judged must be one the cache's values could answer (#2832).
        // A recall's clears replace the whole attribute, so they are not judged value by value.
        if (changeType != PendingExportChangeType.Create && existingCso != null && recallChanges == null)
            EnsureJudgedByLoadedValues(cache, existingCso.Id, attributeChanges.Concat(alreadyCurrentChanges));

        // A re-enable is staged with no attribute change to carry it, unless the account's Pending Export already carries it.
        if (attributeChanges.Count == 0 && changeType == PendingExportChangeType.Update &&
            (!reEnablesAccount || await IsReEnableAlreadyQueuedAsync(csoForExport!.Id, groupPendingExportForCso, existingPendingExports)))
        {
            Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: No attribute changes for MVO {MvoId} to system {SystemId} (skipped {SkippedCount} no-net-change attributes)",
                mvo.Id, exportRule.ConnectedSystemId, csoAlreadyCurrentCount);

            // Nothing new to stage, but a change queued earlier for one of these attributes may now be stale.
            if (existingCso != null)
            {
                var withdrawn = await WithdrawQueuedChangesAlreadyCurrentAsync(existingCso.Id, alreadyCurrentChanges, exportRule.ConnectedSystemObjectType, cache, existingPendingExports, mvo.Id);
                RecordWithdrawal(withdrawals, existingCso.Id, exportRule, mvo.Id, withdrawn);

                // A rule that has stopped covering the account has nothing to recall here, but what it queued while it covered the
                // account is withdrawn all the same (#3192); with no incoming change there is no merge to do it in.
                if (withdrawQueuedChangesOfRuleId is { } departedRuleId)
                {
                    var departedWithdrawn = await WithdrawQueuedChangesOfDepartedRuleAsync(existingCso.Id, departedRuleId, exportRule, groupPendingExportForCso, cache, existingPendingExports, mvo.Id);
                    RecordWithdrawal(withdrawals, existingCso.Id, exportRule, mvo.Id, departedWithdrawn);
                }
            }

            return (null, null, null, csoAlreadyCurrentCount);
        }

        // For newly provisioned CSOs, add the secondary external ID value so confirming import can match
        // Don't add it for reused PendingProvisioning CSOs - they already have it from when they were created
        // When deferSave is true, the CSO (with its attribute values) is batch-saved later
        if (createdNewCso && csoForExport != null)
        {
            await AddSecondaryExternalIdToCsoAsync(csoForExport, attributeChanges, exportRule, deferSave);
        }

        // The class membership values this export obliges (#492), added after the empty-check above so a
        // fully no-net-change update never stages a bare class add, and before the merge paths below so an
        // existing Pending Export gaining its first merged-class attribute gains the class with it. This is
        // the overload the synchronisation engine's per-page path stages through; without this call, exports
        // went out carrying a merged class's attributes with no class add, and the directory refused them.
        // A recall only clears, so it obliges no class membership.
        if (recallChanges == null && (attributeChanges.Count > 0 || changeType == PendingExportChangeType.Create))
            AddClassMembershipChanges(exportRule, csoForExport, changeType, attributeChanges);

        var csoId = csoForExport?.Id;

        // Check if a Pending Export already exists for this CSO in the in-memory batch list
        // (e.g., created by drift detection earlier in the same page). If so, merge our attribute
        // changes into the existing one to avoid duplicates. Export evaluation values take precedence
        // over drift values on attribute conflicts (export eval uses the latest MVO state).
        // A Create from another rule covering the account in this evaluation (#2826) takes this rule's attributes the same way.
        var mergesIntoGroupCreate = changeType == PendingExportChangeType.Create &&
                                    groupPendingExportForCso is { ChangeType: PendingExportChangeType.Create } &&
                                    groupPendingExportForCso.ConnectedSystemObjectId == csoId;
        if (csoId.HasValue && (changeType == PendingExportChangeType.Update || mergesIntoGroupCreate) &&
            (existingPendingExports != null || groupPendingExportForCso != null))
        {
            var existingPendingExport = groupPendingExportForCso?.ConnectedSystemObjectId == csoId.Value
                ? groupPendingExportForCso
                : existingPendingExports?.FirstOrDefault(pe => pe.ConnectedSystemObjectId == csoId.Value);

            if (existingPendingExport != null)
            {
                // Merge export eval changes into the existing drift PE. The merge semantics live in the pure
                // engine (#288 extraction): value-level merging for multi-valued attributes, export
                // evaluation winning a collision, and the #1199 whole-attribute supersede.
                using var inMemoryMergeSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("MergeIntoInMemoryPendingExport")
                    .SetTag("existingChangeCount", existingPendingExport.AttributeValueChanges.Count)
                    .SetTag("newChangeCount", attributeChanges.Count);

                // A Pending Export rebuilt earlier on this page can carry a held change (#2039); a restatement of it is
                // dropped here exactly as in the merge-replace branch below.
                var changesToMergeInMemory = await DropChangesRestatingAHeldChangeAsync(attributeChanges, existingPendingExport, csoId.Value,
                    cache.GetExportSettlingCutoff(exportRule.ConnectedSystemId));

                // What a rule that has stopped covering the account queued is withdrawn in the same merge as its recall's clears
                // (#3192), selected before the merge changes the list: a queued change its own clear replaces is superseded, not withdrawn.
                if (withdrawQueuedChangesOfRuleId is { } departedFromInMemory)
                {
                    var withdrawnFromInMemory = SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(existingPendingExport, departedFromInMemory, changesToMergeInMemory);
                    foreach (var change in withdrawnFromInMemory)
                        existingPendingExport.AttributeValueChanges.Remove(change);
                    RecordWithdrawal(withdrawals, csoId.Value, exportRule, mvo.Id, [.. withdrawnFromInMemory]);
                    LogDepartedRuleWithdrawal(withdrawnFromInMemory, existingPendingExport.Id, csoId.Value, exportRule, mvo.Id, inMemory: true);
                }

                // What the run reports as newly queued (#3227): the changes this merge adds that the Pending Export did not already
                // carry, worked out before the merge changes its list. Only for a Pending Export the caller's batch already held
                // (a drift correction staged earlier on the page, or one an earlier rule of this evaluation merged into): one this
                // evaluation staged is reported in full with its own Pending Export, so a report here would count the changes twice.
                var existingIsStagedHere = groupPendingExportStagedHere && ReferenceEquals(existingPendingExport, groupPendingExportForCso);
                var changesNotAlreadyQueuedInMemory = appendedChanges != null && !existingIsStagedHere
                    ? SyncEngine.ChangesNotAlreadyQueued(changesToMergeInMemory, existingPendingExport.AttributeValueChanges)
                    : [];

                existingPendingExport.ReEnablesAccount |= reEnablesAccount;
                var mergeResult = _syncEngine.MergeAttributeChangesIntoPendingExport(existingPendingExport, changesToMergeInMemory);
                var withdrawnInMemory = _syncEngine.WithdrawChangesAlreadyCurrent(existingPendingExport, alreadyCurrentChanges, exportRule.ConnectedSystemObjectType);
                RecordWithdrawal(withdrawals, csoId.Value, exportRule, mvo.Id, withdrawnInMemory);

                if (mergeResult.ReplacedCount > 0 || mergeResult.AddedCount > 0)
                {
                    Log.Information("CreateOrUpdatePendingExportWithNoNetChangeAsync: Merged attribute changes into existing PendingExport {ExistingPeId} for CSO {CsoId}: " +
                        "{MergedCount} replaced (export eval wins), {AddedCount} added, total now {TotalCount}. Source: MVO {MvoId}",
                        existingPendingExport.Id, csoId.Value,
                        mergeResult.ReplacedCount, mergeResult.AddedCount, existingPendingExport.AttributeValueChanges.Count, mvo.Id);
                }
                else
                {
                    Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: All attribute changes for CSO {CsoId} already present in existing PendingExport {ExistingPeId}. No merge needed.",
                        csoId.Value, existingPendingExport.Id);
                }

                if (appendedChanges != null && changesNotAlreadyQueuedInMemory.Count > 0)
                {
                    appendedChanges.Add(new PendingExportChangesAppended(
                        existingPendingExport.Id, csoId.Value, exportRule.ConnectedSystemId, exportRule.Id, exportRule.Name, mvo.Id, changesNotAlreadyQueuedInMemory));
                }

                // Return null for PendingExport since we merged into an existing one (no new PE to batch-create),
                // but report the merged-into PE via MergedExistingPendingExport (#242) so a generated export
                // mapping's change just merged into it is still visible to ResolveExportGeneratedValuesAsync.
                return (null, existingPendingExport, provisioningCso, csoAlreadyCurrentCount);
            }
        }

        // Fallback: check if a Pending Export exists in the database from a previous activity
        // (e.g., drift detection ran in a previous sync step and its PE hasn't been exported yet,
        // or a previous sync created a pending Create export that hasn't been exported yet).
        // If found, delete the old PE and return a new merged PE for batch creation - UNLESS it is a
        // Create that has already been sent and is awaiting confirmation (see the append branch below),
        // which must never be deleted and replaced.
        // Skipped entirely when createdNewCso is true: csoForExport was minted moments ago by
        // CreatePendingProvisioningCsoAsync with a fresh Guid.NewGuid(), so no persisted Pending Export
        // can possibly reference it yet. Without this guard the lookup always returns null - profiling
        // recorded 100,098 such no-op lookups on one run - and the database round trip is pure waste.
        // The export this call's merged replacement supersedes, when it found one still queued from an earlier run
        // (#2100): the replacement carries the runs that staged it and, while nothing has been sent, its id.
        PendingExport? replacedPendingExport = null;
        if (!createdNewCso && csoId.HasValue && (changeType == PendingExportChangeType.Update || changeType == PendingExportChangeType.Create))
        {
            PendingExport? dbPendingExport;

            // Reuse the Pending Export already resolved ahead of the staging decision above when it is the
            // same row (only ever true for a PendingProvisioning CSO): avoids a second database round trip
            // for the same lookup.
            if (existingPendingExportForDecision != null && existingCso != null && csoId.Value == existingCso.Id)
            {
                dbPendingExport = existingPendingExportForDecision;
            }
            else
            {
                using var peLookupSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("GetPendingExportByCsoIdForMerge")
                    .SetTag("leanFetch", true);

                // Lean fetch (issue #986): the merge logic below only ever reads Id and
                // AttributeValueChanges off dbPendingExport, never ConnectedSystemObject,
                // SourceMetaverseObject or ConnectedSystem. The heavy GetPendingExportByConnectedSystemObjectIdAsync
                // also loads those CSO/MVO attribute value graphs, which for a large group can run into
                // the hundreds of thousands of rows and dominated this fetch (measured 99.5% of merge cost).
                dbPendingExport = await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(csoId.Value);
                peLookupSpan.SetTag("found", dbPendingExport != null);
                peLookupSpan.SetTag("existingChangeCount", dbPendingExport?.AttributeValueChanges.Count ?? 0);
                peLookupSpan.SetSuccess();
            }

            if (dbPendingExport != null)
            {
                // Reference recall: an existing Delete export wins (#1003). The object is being
                // deprovisioned from the target, so a membership removal is moot; merging would
                // replace the Delete with an Update and leave the object alive in the target
                // forever (a pre-#1003 defect).
                // A pending Disable wins the same way (#2085): merging would turn it into an Update and leave the account enabled.
                if (recallSemantics && dbPendingExport.ChangeType.IsDeprovisioning())
                {
                    Log.Information("CreateOrUpdatePendingExportWithNoNetChangeAsync: CSO {CsoId} has a pending Delete export; " +
                        "recall skipping {ChangeCount} change(s) (deprovisioning supersedes membership updates)",
                        csoId, attributeChanges.Count);
                    return (null, null, provisioningCso, csoAlreadyCurrentCount);
                }

                // A Create that has already been sent (or auto-confirmed away) and is awaiting confirmation
                // by import must never be deleted and replaced: that would mean sending a second Create,
                // which most connectors reject for an object that already exists. Append the newly
                // evaluated changes onto the SAME row instead, keeping its ChangeType (Create) and Status
                // untouched; only once SyncEngine.Reconciliation confirms the Create does the row flip to
                // Update and the appended changes go out (SyncEngine.Reconciliation.cs). Guarded on the
                // actual fetched row's shape (Create, not provably never-exported) rather than solely on
                // the staging outcome, so a Create that was attempted-but-failed-and-is-retrying (still
                // Status Pending, but not provably unsent either) is appended too rather than risking a
                // replacement that silently drops its Create semantics.
                if (csoForExport is { Status: ConnectedSystemObjectStatus.PendingProvisioning } &&
                    dbPendingExport.ChangeType == PendingExportChangeType.Create &&
                    !_syncEngine.IsProvisioningNeverExported(csoForExport, dbPendingExport))
                {
                    // Compute the merge against a throwaway shell sharing the same AttributeValueChanges
                    // list contents, never the tracked entity's own list: SyncEngine.MergeAttributeChangesIntoPendingExport
                    // mutates in place, and this method must not touch a database-loaded PendingExport's
                    // real navigation before the repository call below has had a chance to persist the
                    // change (and, on the EF-backed repository, fix up its own tracked graph safely).
                    var mergeShell = new PendingExport
                    {
                        Id = dbPendingExport.Id,
                        AttributeValueChanges = new(dbPendingExport.AttributeValueChanges)
                    };
                    var beforeIds = mergeShell.AttributeValueChanges.Select(avc => avc.Id).ToHashSet();

                    // A generated export mapping re-evaluated here stages an unresolved marker, which this branch cannot
                    // resolve (see the guard below). Where the Create already carries that attribute, the marker would
                    // only resolve to the same sticky assignment the Create was staged with (or corrected to, by
                    // Collision Remediation's export-mode rewrite), so the Create's own value stands and the marker is
                    // no change at all. Reached when a revision drain (Unique Value Generation, #242, release 4)
                    // re-evaluates an object whose rejected Create carries an export-mode generated value.
                    var attributeIdsTheCreateCarries = dbPendingExport.AttributeValueChanges
                        .Where(c => c.PendingGeneration == null)
                        .Select(c => c.AttributeId)
                        .ToHashSet();
                    // A change restating a held change is dropped too (#2039): the Create's interim value awaits its Initial
                    // Password, and appended over it the restatement would be sent the moment the Create is confirmed.
                    var changesToMerge = (await DropChangesRestatingAHeldChangeAsync(attributeChanges, dbPendingExport, csoId.Value,
                            cache.GetExportSettlingCutoff(exportRule.ConnectedSystemId)))
                        .Where(c => c.PendingGeneration == null || !attributeIdsTheCreateCarries.Contains(c.AttributeId))
                        .ToList();
                    var mergeResult = _syncEngine.MergeAttributeChangesIntoPendingExport(mergeShell, changesToMerge);
                    var changesToAdd = mergeShell.AttributeValueChanges.Where(avc => !beforeIds.Contains(avc.Id)).ToList();
                    var changeIdsToRemove = beforeIds.Except(mergeShell.AttributeValueChanges.Select(avc => avc.Id)).ToList();
                    // What the run reports as newly queued (#3213): the changes added, less those that only restate what the
                    // Create already carried. Worked out before the repository call, which may touch the loaded row's own list.
                    var changesNotAlreadyQueued = SyncEngine.ChangesNotAlreadyQueued(changesToAdd, dbPendingExport.AttributeValueChanges);

                    // Unique Value Generation (#242) integrity guard: this branch persists immediately via a
                    // direct repository call below, with no deferred resolution step afterwards, unlike every
                    // other path through this method (which routes its result through the caller's batch for
                    // SyncTaskProcessorBase.ResolveExportGeneratedValuesAsync to resolve before
                    // FlushPendingExportOperationsAsync persists). A generated export mapping re-evaluating this
                    // Connected System Object before its Create is confirmed would otherwise write an unresolved
                    // marker straight to the database with no later chance to resolve it. Fail fast rather than
                    // risk that (Synchronisation Integrity); a full fix would give this branch the same deferred
                    // resolution the others have.
                    var unresolvedGeneration = changesToAdd.Find(c => c.PendingGeneration != null);
                    if (unresolvedGeneration != null)
                    {
                        throw new InvalidOperationException(
                            $"Pending Export attribute change {unresolvedGeneration.Id} for Connected System Object {csoId.Value} still " +
                            $"has an unresolved generated value marker for attribute {unresolvedGeneration.AttributeId}. Appending onto " +
                            "an exported-but-unconfirmed Create Pending Export has no deferred resolution step; persisting now would " +
                            "silently drop the value.");
                    }

                    await SyncRepo.AppendAttributeChangesToPendingExportAsync(dbPendingExport.Id, changesToAdd, changeIdsToRemove);

                    Log.Information("CreateOrUpdatePendingExportWithNoNetChangeAsync: Appended {AddedCount} attribute change(s) onto " +
                        "exported-but-unconfirmed Create PendingExport {ExistingPeId} for CSO {CsoId} ({ReplacedCount} superseded a prior " +
                        "staged change); the Create is never re-sent, and the change travels as an Update once the Create is confirmed. Source: MVO {MvoId}",
                        changesToAdd.Count, dbPendingExport.Id, csoId.Value, mergeResult.ReplacedCount, mvo.Id);

                    if (appendedChanges != null && changesNotAlreadyQueued.Count > 0)
                    {
                        appendedChanges.Add(new PendingExportChangesAppended(
                            dbPendingExport.Id, csoId.Value, exportRule.ConnectedSystemId, exportRule.Id, exportRule.Name, mvo.Id, changesNotAlreadyQueued));
                    }

                    return (null, null, provisioningCso, csoAlreadyCurrentCount);
                }

                // A change restating exactly what a held change asserts (written with an interim value until an Initial
                // Password is delivered, #2039) is dropped, so the held change survives below rather than being
                // superseded and re-sent to an account the target will not enable without a password. So is one restating
                // a change an eventually consistent target has not caught up with, inside its settling window (#3210).
                var evaluatedChangeCount = attributeChanges.Count;
                attributeChanges = await DropChangesRestatingAHeldChangeAsync(attributeChanges, dbPendingExport, csoId.Value,
                    cache.GetExportSettlingCutoff(exportRule.ConnectedSystemId));

                // The queued changes the target no longer needs are withdrawn rather than carried into the replacement;
                // read before the delete below detaches them, so the run can report what was withdrawn (#2001).
                var withdrawnFromPersisted = SyncEngine.SelectChangesWithdrawnAsAlreadyCurrent(
                    attributeChanges, dbPendingExport.AttributeValueChanges, alreadyCurrentChanges, exportRule.ConnectedSystemObjectType);

                // And what a rule that has stopped covering the account queued (#3192), withdrawn by the same replacement: it is
                // left out of the survivors below, so it is never carried into the new Pending Export.
                var departedWithdrawnFromPersisted = withdrawQueuedChangesOfRuleId is { } departedFromPersisted
                    ? SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(dbPendingExport, departedFromPersisted, attributeChanges)
                    : [];

                // Every incoming change restated a held change: the evaluation stages nothing new, so the persisted
                // Pending Export is kept, as the no-change path above keeps it. Anything the target no longer needs is
                // withdrawn from it in place, and otherwise it is left exactly as it is. Rebuilding it would re-stamp the
                // item that queued it over the provisioning that did, and report a staged export on every
                // synchronisation until the Initial Password arrives (#2039).
                if (evaluatedChangeCount > 0 && attributeChanges.Count == 0 && (!reEnablesAccount || dbPendingExport.ReEnablesAccount))
                {
                    var withdrawnInPlace = withdrawnFromPersisted.Concat(departedWithdrawnFromPersisted).Distinct().ToList();
                    if (withdrawnInPlace.Count > 0)
                    {
                        await RemoveWithdrawnChangesFromPersistedPendingExportAsync(dbPendingExport, withdrawnInPlace, cache, csoId.Value, mvo.Id,
                            departedWithdrawnFromPersisted.Count > 0
                                ? $"rule {LogSanitiser.Sanitise(exportRule.Name)} no longer covers the object and another rule keeps the account, so nothing it queued is exported"
                                : "the target already holds the values the Metaverse now wants");
                        RecordWithdrawal(withdrawals, csoId.Value, exportRule, mvo.Id, withdrawnFromPersisted);
                        RecordWithdrawal(withdrawals, csoId.Value, exportRule, mvo.Id, [.. departedWithdrawnFromPersisted]);
                    }

                    Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: Nothing to stage for CSO {CsoId}; Pending Export {PendingExportId} " +
                        "already holds what the Metaverse Object wants until an Initial Password is delivered ({WithdrawnCount} queued change(s) withdrawn). Source: MVO {MvoId}",
                        csoId.Value, dbPendingExport.Id, withdrawnFromPersisted.Count, mvo.Id);
                    return (null, null, provisioningCso, csoAlreadyCurrentCount);
                }

                RecordWithdrawal(withdrawals, csoId.Value, exportRule, mvo.Id, withdrawnFromPersisted);
                RecordWithdrawal(withdrawals, csoId.Value, exportRule, mvo.Id, [.. departedWithdrawnFromPersisted]);
                LogDepartedRuleWithdrawal(departedWithdrawnFromPersisted, dbPendingExport.Id, csoId.Value, exportRule, mvo.Id, inMemory: false);

                // Build merged attribute changes: start with export eval changes (takes precedence),
                // then add any drift-only changes not superseded by export eval (see
                // SelectSurvivingDriftChanges).
                // Clone drift-only changes with new IDs: DeletePendingExportAsync below deletes the old
                // child rows via raw SQL and then detaches their tracked instances from the change tracker
                // (DetachPendingExportGraphs; #1818), so dbPendingExport.AttributeValueChanges no longer
                // holds live, attachable entities by the time the new PE is built.
                // A survivor keeps its place in the export lifecycle (#2039 Phase 0): one already sent and
                // awaiting its confirming import stays ExportedPendingConfirmation, so it is confirmed rather
                // than sent again with its attempt count restarted (SelectSurvivingDriftChanges keeps such a
                // change on purpose). The rebuilt Pending Export is reconciled while any change awaits
                // confirmation, whatever its own status (see SyncEngine.ReconcileCsoAgainstPendingExport).
                var departedWithdrawnSet = departedWithdrawnFromPersisted.ToHashSet();
                var driftOnlyChanges = SelectSurvivingDriftChanges(attributeChanges, dbPendingExport.AttributeValueChanges, alreadyCurrentChanges)
                    .Where(change => !departedWithdrawnSet.Contains(change))
                    .Select(SyncEngine.CarryOverSurvivingChange)
                    .ToList();

                var mergedChanges = new List<PendingExportAttributeValueChange>(attributeChanges);
                mergedChanges.AddRange(driftOnlyChanges);

                Log.Information("CreateOrUpdatePendingExportWithNoNetChangeAsync: Found existing PendingExport {ExistingPeId} in database for CSO {CsoId}. " +
                    "Deleting old PE and creating merged replacement with {ExportEvalCount} export eval + {DriftOnlyCount} drift-only = {TotalCount} attribute changes. Source: MVO {MvoId}",
                    dbPendingExport.Id, csoId.Value,
                    attributeChanges.Count, driftOnlyChanges.Count, mergedChanges.Count, mvo.Id);

                replacedPendingExport = dbPendingExport;

                // Delete the old PE from the database: at once, or queued for the batch's single delete when the
                // caller has opened a Pending Export batch (the cross-page reference step, #2492). Either way it reads
                // as gone from here on, and the replacement below is inserted after it.
                using (var deleteSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("DeletePendingExportForMerge")
                    .SetTag("attributeChangeCount", dbPendingExport.AttributeValueChanges.Count))
                {
                    await SyncRepo.DeletePendingExportForMergeAsync(dbPendingExport);
                    deleteSpan.SetSuccess();
                }

                // Replace attributeChanges with merged set so the new PE created below includes everything
                attributeChanges = mergedChanges;
            }
        }

        // Check if any attribute changes have unresolved reference values
        // This is used to defer exports with reference attributes until the referenced objects have been exported
        var hasUnresolvedReferences = attributeChanges.Any(ac => !string.IsNullOrEmpty(ac.UnresolvedReferenceValue));

        // The replacement continues the export it replaces unless that was a Delete: an Update superseding a Delete
        // means the object came back into scope, so the Delete is withdrawn rather than merged, and neither its id
        // nor the run that queued it carries over (#1018, #2100).
        var continuedPendingExport = replacedPendingExport != null && !replacedPendingExport.ChangeType.IsDeprovisioning()
            ? replacedPendingExport
            : null;

        var pendingExport = new PendingExport
        {
            // A replacement for an export still waiting is the same queued work, so it keeps the same id: every
            // earlier run's outcome names the export by id, and that is how each finds its change still queued
            // (#2100). One already sent and awaiting confirmation is an export cycle of its own, and its id stays
            // with what was sent. A Pending one that failed and awaits a retry keeps its id across retries anyway.
            Id = continuedPendingExport is { Status: PendingExportStatus.Pending } ? continuedPendingExport.Id : TimeOrderedIds.New(),
            ReusesReplacedExportId = continuedPendingExport is { Status: PendingExportStatus.Pending },
            ConnectedSystemId = exportRule.ConnectedSystemId,
            ConnectedSystemObjectId = csoId,
            ChangeType = changeType,
            Status = PendingExportStatus.Pending,
            SourceMetaverseObjectId = mvo.Id,
            AttributeValueChanges = new(attributeChanges),
            CreatedAt = DateTime.UtcNow,
            HasUnresolvedReferences = hasUnresolvedReferences,
            ProvisioningSyncRuleId = ProvisioningRuleFor(changeType, exportRule),
            // An evaluation decides it afresh; a recall, which cannot, keeps what the export it replaces carried.
            ReEnablesAccount = reEnablesAccount || (reEnableCoveringRules == null && continuedPendingExport is { ReEnablesAccount: true })
        };

        // It carries every change the original did that this run did not supersede, so the runs that staged those
        // are its stagers too. The run staging it now is recorded after them, by the caller. Where one of those is an
        // exported change still unconfirmed, the run of imports that found it not confirmed carries over with it (#3247).
        if (continuedPendingExport != null)
        {
            pendingExport.InheritStagersFrom(continuedPendingExport);
            pendingExport.ContinueNotConfirmedRunOf(continuedPendingExport);
        }

        if (hasUnresolvedReferences)
        {
            Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: PendingExport {ExportId} has {Count} unresolved reference(s), will be deferred for resolution",
                pendingExport.Id, attributeChanges.Count(ac => !string.IsNullOrEmpty(ac.UnresolvedReferenceValue)));
        }

        // Save immediately unless caller requested deferred saving for batch operations
        if (!deferSave)
        {
            // Unique Value Generation (#242, Phase 2 work package H) integrity guard: the sync worker (the
            // only caller with a run-scoped Unique Value Generation service to resolve a marked change
            // through) always passes deferSave: true and resolves before FlushPendingExportOperationsAsync
            // persists; an immediate save here has nothing to resolve it, so fail fast rather than silently
            // persist a change with a blank value (Synchronisation Integrity).
            ThrowIfPendingExportHasUnresolvedGeneration(pendingExport, nameof(CreateOrUpdatePendingExportWithNoNetChangeAsync));

            using (JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("SavePendingExport"))
            {
                await SyncRepo.CreatePendingExportAsync(pendingExport);
            }
        }

        Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: Created {ChangeType} PendingExport {ExportId} for MVO {MvoId} with {AttrCount} attribute changes (skipped {SkippedCount} no-net-change, deferSave={DeferSave})",
            changeType, pendingExport.Id, mvo.Id, attributeChanges.Count, csoAlreadyCurrentCount, deferSave);

        return (pendingExport, null, provisioningCso, csoAlreadyCurrentCount);
    }

    /// <summary>
    /// Creates a Connected System Object with PendingProvisioning status for provisioning scenarios.
    /// This establishes the CSO↔MVO relationship before the object exists in the target system,
    /// ensuring that the subsequent import will correctly join rather than create a duplicate.
    /// </summary>
    /// <param name="mvo">The Metaverse Object being provisioned.</param>
    /// <param name="exportRule">The export rule triggering the provisioning.</param>
    /// <param name="deferSave">When true, the CSO is not saved to the database. The caller is responsible
    /// for batch saving the CSO. Default is false for backwards compatibility.</param>
    private async Task<ConnectedSystemObject> CreatePendingProvisioningCsoAsync(
        MetaverseObject mvo,
        SyncRule exportRule,
        bool deferSave = false)
    {
        if (exportRule.ConnectedSystemObjectType == null)
            throw new InvalidOperationException($"Export rule {exportRule.Name} has no ConnectedSystemObjectType configured.");

        // Find the external ID and secondary external ID attributes from the object type
        var externalIdAttribute = exportRule.ConnectedSystemObjectType.Attributes
            .FirstOrDefault(a => a.IsExternalId);
        var secondaryExternalIdAttribute = exportRule.ConnectedSystemObjectType.Attributes
            .FirstOrDefault(a => a.IsSecondaryExternalId);

        // Only set FK properties, not navigation properties, to avoid EF Core change tracker conflicts.
        // When both are set on a new entity, EF Core might try to track the related entity (MVO)
        // which can cause issues if that entity is already tracked in a different state.
        var cso = new ConnectedSystemObject
        {
            Id = TimeOrderedIds.New(),
            ConnectedSystemId = exportRule.ConnectedSystemId,
            TypeId = exportRule.ConnectedSystemObjectType.Id,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            MetaverseObjectId = mvo.Id,
            Created = DateTime.UtcNow,
            ExternalIdAttributeId = externalIdAttribute?.Id ?? 0,
            SecondaryExternalIdAttributeId = secondaryExternalIdAttribute?.Id
        };
        cso.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, exportRule, cso.Created);

        // Note: We don't add the CSO to the MVO's collection here because:
        // 1. The MVO might be loaded with tracking, which could interfere with the save
        // 2. The navigation collection is not needed for our purposes - we use the FK
        // The relationship is established via MetaverseObjectId = mvo.Id

        // Save immediately unless caller requested deferred saving for batch operations
        if (!deferSave)
        {
            await SyncRepo.CreateConnectedSystemObjectAsync(cso);
        }

        Log.Debug("CreatePendingProvisioningCsoAsync: Created PendingProvisioning CSO {CsoId} for MVO {MvoId} in system {SystemId} (deferSave={DeferSave})",
            cso.Id, mvo.Id, exportRule.ConnectedSystemId, deferSave);

        return cso;
    }

    /// <summary>
    /// Adds the secondary external ID value to a PendingProvisioning CSO so that confirming import
    /// can find the CSO by secondary external ID (e.g. distinguishedName) when matching.
    /// This is essential for the confirming import to match PendingProvisioning CSOs that don't yet
    /// have a primary external ID (which is typically system-assigned, like objectGUID in AD).
    /// </summary>
    /// <param name="cso">The CSO to add the secondary external ID to.</param>
    /// <param name="attributeChanges">The attribute changes containing the secondary ID value.</param>
    /// <param name="exportRule">The export rule (unused but kept for signature consistency).</param>
    /// <param name="deferSave">When true, the CSO update is not persisted. The caller is responsible
    /// for batch saving the CSO. Default is false for backwards compatibility.</param>
    private async Task AddSecondaryExternalIdToCsoAsync(
        ConnectedSystemObject cso,
        List<PendingExportAttributeValueChange> attributeChanges,
        SyncRule exportRule,
        bool deferSave = false)
    {
        if (cso.SecondaryExternalIdAttributeId == null)
        {
            Log.Debug("AddSecondaryExternalIdToCsoAsync: CSO {CsoId} has no secondary external ID attribute configured",
                cso.Id);
            return;
        }

        // Find the secondary external ID value in the attribute changes
        var secondaryIdChange = attributeChanges.FirstOrDefault(ac =>
            ac.AttributeId == cso.SecondaryExternalIdAttributeId);

        if (secondaryIdChange == null)
        {
            Log.Warning("AddSecondaryExternalIdToCsoAsync: No secondary external ID value found in attribute changes for CSO {CsoId}. " +
                "Confirming import may not be able to match this CSO.",
                cso.Id);
            return;
        }

        // Create the attribute value on the CSO
        var attributeValue = new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            AttributeId = secondaryIdChange.AttributeId,
            StringValue = secondaryIdChange.StringValue,
            IntValue = secondaryIdChange.IntValue,
            DateTimeValue = secondaryIdChange.DateTimeValue,
            ByteValue = secondaryIdChange.ByteValue
        };

        // Add to CSO in-memory
        cso.AttributeValues ??= [];
        cso.AttributeValues.Add(attributeValue);

        // SPEC-1082 D9: this writes an attribute value outside the Full Import stamp path (D6/D7).
        // Null both columns in-memory (for the !deferSave EF-tracked SaveChanges path below) AND via
        // an explicit StampImportStateAsync(null, null) call, which persists regardless of
        // deferSave/persistence mechanism - the deferred batch flush path does not read these
        // in-memory properties, so relying on the in-memory assignment alone would leave a stale
        // hash in the database when deferSave is true. Guarded on the loaded values: this method
        // runs once per provisioned object, and freshly provisioned PendingProvisioning CSOs are
        // born with NULL import state (D6 creates NULL-write both columns), so an unguarded call
        // would add one no-op UPDATE round trip per object at bulk provisioning scale.
        if (cso.ImportStateHash != null || cso.ImportStateFingerprint != null)
        {
            cso.ImportStateHash = null;
            cso.ImportStateFingerprint = null;
            await SyncRepo.StampImportStateAsync([(cso.Id, (Guid?)null, (Guid?)null)]);
        }

        // Persist immediately unless caller requested deferred saving for batch operations
        if (!deferSave)
            await SyncRepo.UpdateConnectedSystemObjectAsync(cso);

        Log.Debug("AddSecondaryExternalIdToCsoAsync: Added secondary external ID value '{SecondaryIdValue}' to CSO {CsoId} for confirming import matching (deferSave={DeferSave})",
            LogSanitiser.Sanitise(secondaryIdChange.StringValue ?? secondaryIdChange.IntValue?.ToString() ?? "unknown"), cso.Id, deferSave);
    }

    /// <summary>
    /// Creates PendingExportAttributeValueChange objects based on export rule mappings, mapping MVO
    /// attributes to CSO attributes. The computation lives in the pure engine (#288 extraction:
    /// <c>SyncEngine.ComputeAttributeValueChanges</c>); this wrapper supplies the server's expression
    /// evaluator so existing callers and characterisation tests keep one entry point with unchanged
    /// semantics.
    /// </summary>
    internal List<PendingExportAttributeValueChange> CreateAttributeValueChanges(
        MetaverseObject mvo,
        SyncRule exportRule,
        List<MetaverseObjectAttributeValue> changedAttributes,
        PendingExportChangeType changeType,
        ConnectedSystemObject? existingCso,
        ILookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue>? csoAttributeCache,
        out int csoAlreadyCurrentCount,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes = null,
        Dictionary<string, object?>? mvAttributeDictionary = null,
        IReadOnlyDictionary<Guid, ResolvedRecallReference>? preResolvedReferenceValues = null,
        List<AttributeFlowError>? flowErrors = null,
        List<PendingExportAttributeValueChange>? noNetChangeSkipped = null,
        bool stageEveryMapping = false)
        => _syncEngine.ComputeAttributeValueChanges(mvo, exportRule, changedAttributes, changeType,
            existingCso, csoAttributeCache, out csoAlreadyCurrentCount, ExpressionEvaluator,
            removedAttributes, mvAttributeDictionary, preResolvedReferenceValues, flowErrors, noNetChangeSkipped, stageEveryMapping);

    /// <summary>
    /// Compares a Pending Export attribute value change against existing CSO attribute values to determine
    /// if they represent a no-net-change (the CSO already has the target state). The comparison lives in the
    /// pure engine (#288 extraction); this wrapper keeps the established entry point.
    /// </summary>
    public static bool IsCsoAttributeAlreadyCurrent(
        PendingExportAttributeValueChange pendingChange,
        IEnumerable<ConnectedSystemObjectAttributeValue>? existingValues)
        => SyncEngine.IsCsoAttributeAlreadyCurrent(pendingChange, existingValues);

    /// <summary>
    /// Builds a dictionary of attribute values from a Metaverse Object for expression evaluation. The
    /// computation lives in the pure engine (#288 extraction); this wrapper keeps the established entry point.
    /// </summary>
    internal Dictionary<string, object?> BuildAttributeDictionary(MetaverseObject mvo)
        => SyncEngine.BuildAttributeDictionary(mvo);

    /// <summary>
    /// Checks whether any of the changed MVO attributes are relevant to the given export rule.
    /// An attribute is relevant if it is a direct source for one of the rule's Attribute Flow mappings,
    /// or if the rule has expression-based mappings (which may depend on any changed attribute).
    /// Used to avoid replacing an existing Create PE on a PendingProvisioning CSO when the current
    /// sync's changes are entirely unrelated to this export rule.
    /// </summary>
    internal static bool HasRelevantChangedAttributes(
        List<MetaverseObjectAttributeValue> changedAttributes,
        SyncRule exportRule)
        => SyncEngine.HasRelevantChangedAttributes(changedAttributes, exportRule);

    /// <summary>
    /// Generates a composite key for a PendingExportAttributeValueChange that identifies
    /// the specific attribute+value combination. Used to deduplicate when merging export
    /// evaluation changes with drift correction changes. For multi-valued attributes like
    /// group membership, each individual value (e.g., each member DN) gets a distinct key,
    /// allowing both sources to contribute different values for the same attribute.
    /// </summary>
    internal static string GetAttributeChangeKey(PendingExportAttributeValueChange change)
        => SyncEngine.GetAttributeChangeKey(change);

    /// <summary>
    /// Returns a merge key for deduplicating attribute changes when combining Pending Exports.
    /// For single-valued attributes, the key is just the attribute ID — the newest change always
    /// wins regardless of value. For multi-valued attributes, the key includes the value so that
    /// distinct values (e.g., different group members) are preserved during merge.
    /// </summary>
    internal static string GetAttributeChangeMergeKey(PendingExportAttributeValueChange change)
        => SyncEngine.GetAttributeChangeMergeKey(change);

    /// <summary>
    /// Withdraws the changes queued for <paramref name="csoId"/> that an evaluation needing nothing new has just
    /// found stale (<see cref="SyncEngine.WithdrawChangesAlreadyCurrent"/>): first from the run's in-memory batch
    /// (a change staged earlier this page, typically by drift detection), then from a Pending Export persisted by an
    /// earlier run or page. The persisted lookup is made only for an object the page's cache says has one
    /// (<see cref="ExportEvaluationCache.CsoIdsWithPersistedPendingExports"/>), so an object that needs nothing
    /// costs no database round trip. A Pending Export left with no changes is removed; only Update exports are
    /// touched (a Create's changes provision the object), and never one a connector is executing right now.
    /// </summary>
    /// <returns>Every change withdrawn, from either Pending Export, for the run to report (#2001).</returns>
    private async Task<List<PendingExportAttributeValueChange>> WithdrawQueuedChangesAlreadyCurrentAsync(
        Guid csoId,
        IReadOnlyCollection<PendingExportAttributeValueChange> alreadyCurrentChanges,
        ConnectedSystemObjectType? objectType,
        ExportEvaluationCache cache,
        List<PendingExport>? existingPendingExports,
        Guid mvoId)
    {
        var withdrawn = new List<PendingExportAttributeValueChange>();
        if (alreadyCurrentChanges.Count == 0)
            return withdrawn;

        var inMemory = existingPendingExports?.FirstOrDefault(pe => pe.ConnectedSystemObjectId == csoId);
        if (inMemory is { ChangeType: PendingExportChangeType.Update })
        {
            withdrawn.AddRange(_syncEngine.WithdrawChangesAlreadyCurrent(inMemory, alreadyCurrentChanges, objectType));
            if (withdrawn.Count > 0)
            {
                if (inMemory.IsEmptyUpdate)
                    existingPendingExports!.Remove(inMemory);

                Log.Information("WithdrawQueuedChangesAlreadyCurrentAsync: Withdrew {Count} staged change(s) from the in-memory Pending Export for CSO {CsoId}; " +
                    "the target already holds the values the Metaverse now wants{Removed}. Source: MVO {MvoId}",
                    withdrawn.Count, csoId, inMemory.IsEmptyUpdate ? " (Pending Export removed)" : string.Empty, mvoId);
            }
        }

        if (cache.CsoIdsWithPersistedPendingExports != null && !cache.CsoIdsWithPersistedPendingExports.Contains(csoId))
            return withdrawn;

        var persisted = await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(csoId);
        if (persisted is not { ChangeType: PendingExportChangeType.Update } || persisted.Status == PendingExportStatus.Executing)
            return withdrawn;

        var withdrawnFromPersisted = SyncEngine.SelectChangesWithdrawnAsAlreadyCurrent([], persisted.AttributeValueChanges, alreadyCurrentChanges, objectType);
        if (withdrawnFromPersisted.Count == 0)
            return withdrawn;

        withdrawn.AddRange(withdrawnFromPersisted);
        await RemoveWithdrawnChangesFromPersistedPendingExportAsync(persisted, withdrawnFromPersisted, cache, csoId, mvoId);
        return withdrawn;
    }

    /// <summary>
    /// Removes <paramref name="withdrawnChanges"/> from <paramref name="persisted"/>, a Pending Export persisted by an
    /// earlier run or page, in place: the row keeps its id, its status and the item that queued it, and only the
    /// withdrawn changes go (#2001). A Pending Export left with no changes is removed, and the page's cache told so.
    /// </summary>
    private async Task RemoveWithdrawnChangesFromPersistedPendingExportAsync(
        PendingExport persisted,
        List<PendingExportAttributeValueChange> withdrawnChanges,
        ExportEvaluationCache cache,
        Guid csoId,
        Guid mvoId,
        string reason = "the target already holds the values the Metaverse now wants")
    {
        // Read before the writes below, which detach the persisted rows from the change tracker.
        var withdrawnIds = withdrawnChanges.Select(c => c.Id).ToHashSet();
        var removed = !persisted.ReEnablesAccount && persisted.AttributeValueChanges.All(c => withdrawnIds.Contains(c.Id));

        if (removed)
        {
            await SyncRepo.DeletePendingExportAsync(persisted);
            cache.CsoIdsWithPersistedPendingExports?.Remove(csoId);
        }
        else
        {
            await SyncRepo.AppendAttributeChangesToPendingExportAsync(persisted.Id, [], [.. withdrawnIds]);
        }

        Log.Information("RemoveWithdrawnChangesFromPersistedPendingExportAsync: Withdrew {Count} queued change(s) ({ChangeIds}) from Pending Export {PendingExportId} for CSO {CsoId}; " +
            "{Reason}{Removed}. Source: MVO {MvoId}",
            withdrawnIds.Count, string.Join(", ", withdrawnIds), persisted.Id, csoId, reason,
            removed ? " (Pending Export removed)" : string.Empty, mvoId);
    }

    /// <summary>
    /// Withdraws the changes <paramref name="departedRule"/> queued for the account before the Metaverse Object left its scope
    /// while another rule keeps the account (#3192), when the evaluation has no change of its own to merge them out in: from
    /// the Pending Export this evaluation staged for the account (<paramref name="groupPendingExport"/>), from one staged
    /// earlier on the page (<paramref name="existingPendingExports"/>), and from a persisted one. The last is read only for
    /// an object the page's cache says has one, and a persisted Pending Export a merge in this evaluation replaced reads as
    /// already deleted, so it is never touched twice: what it carried is on the replacement, which is where the first two
    /// look. A Pending Export left with no changes is removed, and the page's cache told so.
    /// </summary>
    /// <returns>Every change withdrawn, for the run to report.</returns>
    private async Task<List<PendingExportAttributeValueChange>> WithdrawQueuedChangesOfDepartedRuleAsync(
        Guid csoId,
        int departedRuleId,
        SyncRule departedRule,
        PendingExport? groupPendingExport,
        ExportEvaluationCache cache,
        List<PendingExport>? existingPendingExports,
        Guid mvoId)
    {
        var withdrawn = new List<PendingExportAttributeValueChange>();

        var stagedInMemory = new[] { groupPendingExport, existingPendingExports?.FirstOrDefault(pe => pe.ConnectedSystemObjectId == csoId) }
            .OfType<PendingExport>()
            .Where(pe => pe.ConnectedSystemObjectId == csoId)
            .Distinct();
        foreach (var inMemory in stagedInMemory)
        {
            var selected = SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(inMemory, departedRuleId, []);
            if (selected.Count == 0)
                continue;

            foreach (var change in selected)
                inMemory.AttributeValueChanges.Remove(change);
            withdrawn.AddRange(selected);

            // An in-memory Pending Export left empty is dropped from the page's batch; one this evaluation staged is dropped
            // from the result by the processor, which removes every empty Update export before the flush.
            if (inMemory.IsEmptyUpdate)
                existingPendingExports?.Remove(inMemory);

            LogDepartedRuleWithdrawal(selected, inMemory.Id, csoId, departedRule, mvoId, inMemory: true);
        }

        if (cache.CsoIdsWithPersistedPendingExports != null && !cache.CsoIdsWithPersistedPendingExports.Contains(csoId))
            return withdrawn;

        var persisted = await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(csoId);
        if (persisted == null)
            return withdrawn;

        var selectedFromPersisted = SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(persisted, departedRuleId, []);
        if (selectedFromPersisted.Count == 0)
            return withdrawn;

        withdrawn.AddRange(selectedFromPersisted);
        await RemoveWithdrawnChangesFromPersistedPendingExportAsync(persisted, [.. selectedFromPersisted], cache, csoId, mvoId,
            $"rule {LogSanitiser.Sanitise(departedRule.Name)} no longer covers the object and another rule keeps the account, so nothing it queued is exported");
        return withdrawn;
    }

    /// <summary>
    /// Logs what a merge withdrew of a departed rule's queued changes (#3192), when it withdrew anything.
    /// </summary>
    private static void LogDepartedRuleWithdrawal(IReadOnlyCollection<PendingExportAttributeValueChange> withdrawn, Guid pendingExportId,
        Guid csoId, SyncRule departedRule, Guid mvoId, bool inMemory)
    {
        if (withdrawn.Count == 0)
            return;

        Log.Information("WithdrawQueuedChangesOfDepartedRule: Withdrew {Count} queued change(s) ({ChangeIds}) from {Where} Pending Export {PendingExportId} " +
            "for CSO {CsoId}, queued by rule {RuleName}; MVO {MvoId} left its scope and another rule keeps the account, so nothing it queued is exported",
            withdrawn.Count, string.Join(", ", withdrawn.Select(c => c.Id)), inMemory ? "the staged" : "the persisted", pendingExportId, csoId,
            LogSanitiser.Sanitise(departedRule.Name), mvoId);
    }

    /// <summary>
    /// Adds a withdrawal to the caller's collector (#2001), when it collects them and anything was withdrawn.
    /// </summary>
    private static void RecordWithdrawal(
        List<PendingExportChangesWithdrawal>? withdrawals,
        Guid csoId,
        SyncRule exportRule,
        Guid mvoId,
        List<PendingExportAttributeValueChange> withdrawn)
    {
        if (withdrawals == null || withdrawn.Count == 0)
            return;

        withdrawals.Add(new PendingExportChangesWithdrawal(csoId, exportRule.ConnectedSystemId, exportRule.Id, exportRule.Name, mvoId, withdrawn));
    }

    /// <summary>
    /// Selects the changes on an existing (stale, typically drift-staged) Pending Export that survive a merge with a
    /// newly evaluated set of export changes. Export evaluation always wins on a collision, because it derives from
    /// the latest Metaverse Object state.
    /// </summary>
    /// <param name="incomingChanges">The newly evaluated export changes, which take precedence.</param>
    /// <param name="existingChanges">The changes already staged on the Pending Export being merged into.</param>
    /// <returns>The existing changes that are not superseded, in their original order.</returns>
    internal static List<PendingExportAttributeValueChange> SelectSurvivingDriftChanges(
        IReadOnlyCollection<PendingExportAttributeValueChange> incomingChanges,
        IEnumerable<PendingExportAttributeValueChange> existingChanges,
        IReadOnlyCollection<PendingExportAttributeValueChange>? alreadyCurrentChanges = null)
        => SyncEngine.SelectSurvivingDriftChanges(incomingChanges, existingChanges, alreadyCurrentChanges);

    /// <summary>
    /// For the references a Pending Export holds for settling (#3210), which Metaverse Object each referenced object is
    /// joined to, so <see cref="SyncEngine.WithoutChangesRestatingAHeldChange"/> can recognise an evaluation's
    /// restatement of one (see <see cref="SyncEngine.GetReferencedObjectsHeldForSettling"/>). Null, and no query, when
    /// the Pending Export holds none the incoming changes could restate: every Pending Export of a Connected System
    /// whose Connector declares no window, and nearly every one of a system whose Connector does.
    /// </summary>
    /// <param name="repository">Where the joins are read from.</param>
    /// <param name="existingChanges">The changes on the Pending Export.</param>
    /// <param name="exportSettlingCutoff">The instant settling is judged from, or null when no window is declared.</param>
    /// <param name="incomingChanges">The newly evaluated changes, or null to ask for every held reference.</param>
    public static async Task<IReadOnlyDictionary<Guid, Guid>?> ReadMetaverseObjectsOfReferencesHeldForSettlingAsync(
        ISyncRepository repository,
        IEnumerable<PendingExportAttributeValueChange> existingChanges,
        DateTime? exportSettlingCutoff,
        IEnumerable<PendingExportAttributeValueChange>? incomingChanges = null)
    {
        ArgumentNullException.ThrowIfNull(repository);

        var referencedObjectIds = SyncEngine.GetReferencedObjectsHeldForSettling(existingChanges, exportSettlingCutoff, incomingChanges);
        return referencedObjectIds.Count == 0
            ? null
            : await repository.GetMetaverseObjectIdsByConnectedSystemObjectIdAsync(referencedObjectIds);
    }

    /// <summary>
    /// The newly evaluated changes less any restating a change the existing Pending Export holds: until an Initial
    /// Password is delivered (#2039), until Exchange acts (#2021), or while an eventually consistent Connected System
    /// catches up, inside the window its Connector declares (#3210; see
    /// <see cref="SyncEngine.WithoutChangesRestatingAHeldChange"/>), saying so when it drops anything. Returns
    /// <paramref name="attributeChanges"/> itself when nothing is held.
    /// </summary>
    /// <param name="attributeChanges">The newly evaluated changes.</param>
    /// <param name="existingPendingExport">The Pending Export they are about to be merged into.</param>
    /// <param name="csoId">The Connected System Object, for the log.</param>
    /// <param name="exportSettlingCutoff">The instant settling is judged from for the Pending Export's Connected System
    /// (<see cref="ExportEvaluationCache.GetExportSettlingCutoff"/>), or null when its Connector declares no window.</param>
    private async Task<List<PendingExportAttributeValueChange>> DropChangesRestatingAHeldChangeAsync(
        List<PendingExportAttributeValueChange> attributeChanges,
        PendingExport existingPendingExport,
        Guid csoId,
        DateTime? exportSettlingCutoff)
    {
        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(attributeChanges, existingPendingExport.AttributeValueChanges, exportSettlingCutoff,
            await ReadMetaverseObjectsOfReferencesHeldForSettlingAsync(SyncRepo, existingPendingExport.AttributeValueChanges, exportSettlingCutoff, attributeChanges));
        if (kept.Count != attributeChanges.Count)
        {
            Log.Debug("CreateOrUpdatePendingExportWithNoNetChangeAsync: Dropped {Count} change(s) for CSO {CsoId} restating what Pending Export " +
                "{PendingExportId} holds (awaiting an Initial Password, Exchange, or an eventually consistent Connected System); the held change(s) stand",
                attributeChanges.Count - kept.Count, csoId, existingPendingExport.Id);
        }

        return kept;
    }

    /// <summary>
    /// The attribute ids among a set of changes whose change type sets the attribute's ENTIRE value set rather than
    /// one value within it (#1199). <see cref="PendingExportAttributeChangeType.Update"/> and
    /// <see cref="PendingExportAttributeChangeType.RemoveAll"/> both export as a replace, so every other staged change
    /// for the same attribute is superseded, whatever its value or change type.
    /// </summary>
    /// <remarks>
    /// The merge key alone is not enough to catch this. It keys multi-valued attributes by value, which is right for
    /// genuine per-value adds and removals, but a single-valued Metaverse attribute flowing to a multi-valued Connected
    /// System attribute (a Metaverse "Job Title" flowing to LDAP's multi-valued <c>title</c>) is staged as an Update
    /// (#2182), which replaces the whole set while its key still carries a value. A stale per-value Remove for the same
    /// attribute would then survive the merge, and the connector would emit the replace followed by a delete of a value
    /// the replace has already removed. LDAP rejects that modify atomically ("modify/delete: title: no such value"), so
    /// the export would never apply and would retry until it exhausted its attempts.
    /// </remarks>
    internal static HashSet<int> GetWholeAttributeReplacementAttributeIds(IEnumerable<PendingExportAttributeValueChange> changes)
        => SyncEngine.GetWholeAttributeReplacementAttributeIds(changes);

    #region Outbound preview (#288 plan Phase 2)

    /// <summary>
    /// Runs the extracted outbound evaluation core over a population of Metaverse Objects and returns the
    /// decision records a real evaluation would act on, staging nothing and persisting nothing (#288 plan
    /// Phase 2; the evaluation-only path #1115 consumes). Zero side effects is delivered as defence in depth
    /// (PRD requirement 8): the engine verdicts are structurally pure; every read this method performs goes
    /// through a <see cref="ReadOnlySyncRepositoryGuard"/> that throws on any write attempt (including the
    /// export matching claim, which a preview must never make); and the whole evaluation runs inside a
    /// transaction that is unconditionally rolled back, so anything that slipped both guards is discarded.
    /// </summary>
    /// <param name="metaverseObjectIds">The Metaverse Objects to preview. Bounded by the caller; the sampling
    /// strategy over whole Connected Systems arrives with the plan's Phase 4.</param>
    /// <param name="repositoryFactory">Optional factory for a preview-owned repository scope (its own
    /// DbContext), so the rolled-back transaction can never entangle a live run's context. When omitted, the
    /// ambient repository is used behind the guard; the worker's callers should pass their scope factory.</param>
    public async Task<OutboundPreviewResult> EvaluateOutboundPreviewAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        Func<ISyncRepositoryScope>? repositoryFactory = null)
    {
        var result = new OutboundPreviewResult();
        if (metaverseObjectIds.Count == 0)
            return result;

        using var scope = repositoryFactory?.Invoke();
        var guardedRepository = new ReadOnlySyncRepositoryGuard(scope?.Repository ?? SyncRepo);

        // A sibling server over the guarded repository, so every reused read path (cache build, page
        // refresh, matching probe) runs under the guard; a future edit that adds a write to any of them
        // fails loudly here instead of committing.
        var previewServer = new ExportEvaluationServer(Application, guardedRepository);

        await using var rollbackScope = await guardedRepository.BeginRollbackOnlyTransactionAsync();

        // The cache spans every export rule's target system: a preview is a state assertion, so no source
        // system is excluded (the same reasoning as reference recall's cache).
        var cache = await previewServer.BuildExportEvaluationCacheAsync();
        await previewServer.RefreshExportEvaluationCacheForPageAsync(cache, metaverseObjectIds);

        var mvos = await guardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync(metaverseObjectIds);
        result = await previewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync(mvos, cache);
        result.SkippedMetaverseObjectCount += metaverseObjectIds.Count - mvos.Count;
        return result;
    }

    /// <summary>
    /// The per-object core of <see cref="EvaluateOutboundPreviewAsync"/>, over Metaverse Objects the caller
    /// has already materialised. Exists so <see cref="SyncPreviewServer"/> can evaluate the outbound chain
    /// for a prospective in-memory Metaverse Object (a projection preview's object has no id and no row) as
    /// well as for a loaded one. Call it on a server whose repository is a
    /// <see cref="ReadOnlySyncRepositoryGuard"/>; it stages nothing and persists nothing, but that guard is
    /// what turns a future regression into a loud failure rather than a write.
    /// </summary>
    /// <param name="recall">
    /// The change a recall made to the one Metaverse Object passed (#134): its changed values (re-elected additions
    /// first, then the removals) and the removals themselves. When given, the evaluation answers as the recall
    /// executors' own staging does rather than as a synchronisation asserting the object's whole state: only the
    /// changed values are considered, a removal clears its target attribute, and recall semantics apply (existing
    /// target objects are updated; none is provisioned). Null asks the state-assertion question.
    /// </param>
    /// <param name="recallEvaluatesScopeChange">
    /// With <paramref name="recall"/>, whether the recall can move the object's scope for the export rules as a synchronisation's
    /// change does (a Connected System's deletion): the hand-over, coverage and recall of an export rule's values are then
    /// answered as the run answers them (<c>evaluatesScopeChange</c> of the export evaluation). Still never provisions.
    /// </param>
    /// <param name="synchronisationChanges">
    /// The change a synchronisation's inbound evaluation made to the one Metaverse Object passed (#1530): its changed
    /// values (additions, then removals) and the removals themselves. When given, the evaluation answers as the run's
    /// own export evaluation does after Attribute Flow: only the changed values are considered, scope transitions
    /// provision and deprovision, and no-net-change detection applies. Empty changes ask only the scope question, as
    /// the run's export scope review does (#892, #1925). Null, with no recall, asks the state-assertion question.
    /// </param>
    internal async Task<OutboundPreviewResult> EvaluateOutboundPreviewForMaterialisedMvosAsync(
        IReadOnlyCollection<MetaverseObject> mvos,
        ExportEvaluationCache cache,
        (List<MetaverseObjectAttributeValue> ChangedAttributes, HashSet<MetaverseObjectAttributeValue> RemovedAttributes)? recall = null,
        (List<MetaverseObjectAttributeValue> ChangedAttributes, HashSet<MetaverseObjectAttributeValue>? RemovedAttributes)? synchronisationChanges = null,
        bool recallEvaluatesScopeChange = false)
    {
        if (recall != null && mvos.Count != 1)
            throw new ArgumentException("A recall change describes one Metaverse Object, so exactly one must be passed with it.", nameof(recall));
        if (synchronisationChanges != null && mvos.Count != 1)
            throw new ArgumentException("A synchronisation's change describes one Metaverse Object, so exactly one must be passed with it.", nameof(synchronisationChanges));
        if (recall != null && synchronisationChanges != null)
            throw new ArgumentException("A change is either a recall or a synchronisation's, not both.", nameof(synchronisationChanges));

        var result = new OutboundPreviewResult();

        foreach (var mvo in mvos)
        {
            if (mvo.Type == null)
            {
                result.SkippedMetaverseObjectCount++;
                continue;
            }

            result.EvaluatedMetaverseObjectCount++;
            if (!cache.ExportRulesByMvoTypeId.TryGetValue(mvo.Type.Id, out var exportRules))
                continue;

            // What a synchronisation of this object now would consider: its current values (asserted-null
            // markers excluded, exactly as evaluation sources them). A recall, or a synchronisation's own change,
            // considers only what it changed.
            var changedAttributes = recall?.ChangedAttributes
                ?? synchronisationChanges?.ChangedAttributes
                ?? mvo.AttributeValues.Where(av => !av.NullValue).ToList();
            var removedAttributes = recall?.RemovedAttributes ?? synchronisationChanges?.RemovedAttributes;

            // Scope is decided for every rule before anything is evaluated, as the run decides it: two or more rules in
            // scope for one Connected System and Object Type are an overlap (#2820), and the run stages nothing for them.
            var inScopeExportRules = exportRules.Where(exportRule => IsMvoInScopeForExportRule(mvo, exportRule, cache.Connections)).ToList();
            var groups = SyncEngine.PlanExportGroups(inScopeExportRules,
                csId => cache.CsoLookup.TryGetValue((mvo.Id, csId), out var cso) ? cso : null);
            result.RuleOverlaps.AddRange(SyncEngine.DescribeExportRuleOverlaps(mvo, groups,
                csId => cache.CsoLookup.TryGetValue((mvo.Id, csId), out var cso) ? cso : null));
            groups.RemoveAll(group => SyncEngine.IsLeavingWithItsManagingRule(
                cache.CsoLookup.TryGetValue((mvo.Id, group.ConnectedSystemId), out var account) ? account : null, exportRules, inScopeExportRules));
            var standaloneExportRules = groups.Select(group => group.OrderedRules[0]).ToHashSet();

            // The accounts a covering rule would take over (#2822), as the run's adoption finds them. A recall asserts
            // nothing about who manages an object, so it takes none over.
            // An account not created yet, whose queued Create is provably unsent, is not taken over: the run withdraws the Create and
            // the covering rule provisions afresh (#3197), so the preview reports the cancellation and stages as for no account. It
            // forgets nothing in the shared cache (previews are read-only); the account is set aside here instead.
            var cancelledAccountIds = new HashSet<Guid>();
            var assertsScope = recall == null || recallEvaluatesScopeChange;
            if (assertsScope)
            {
                foreach (var (rule, account, handOver) in standaloneExportRules
                    .Select(rule => (Rule: rule, Account: cache.CsoLookup.TryGetValue((mvo.Id, rule.ConnectedSystemId), out var cso) ? cso : null))
                    .Select(pair => (pair.Rule, pair.Account, HandOver: SyncEngine.FindExportRuleHandOver(mvo, pair.Rule, pair.Account, exportRules, inScopeExportRules)))
                    .Where(pair => pair.HandOver != null))
                {
                    var persistedCreate = await ReadPersistedPendingExportForHandOverAsync(account!, cache);
                    if (SyncEngine.DecideExportRuleHandOver(handOver!, account!, persistedCreate) == ExportRuleHandOverVerdict.HandOver)
                    {
                        result.HandOvers.Add(handOver!);
                        continue;
                    }

                    cancelledAccountIds.Add(account!.Id);
                    result.Entries.Add(new OutboundPreviewEntry
                    {
                        Kind = OutboundPreviewEntryKind.ProvisioningCancelled,
                        MetaverseObjectId = mvo.Id,
                        SyncRuleId = handOver!.DepartedSyncRuleId,
                        SyncRuleName = handOver.DepartedSyncRuleName,
                        ConnectedSystemId = handOver.ConnectedSystemId,
                        ExistingTargetCsoId = account.Id
                    });
                }
            }

            // The (account, rule) pairs that start covering an account and so send everything they write (#2826, #3214), worked out
            // as the run works them out but recorded nowhere: the throwaway result takes what the run would write to its page.
            var fullSends = !assertsScope || cache.Coverage == null
                ? null
                : RecordExportRuleCoverage(mvo, cache, exportRules, groups, new ExportEvaluationResult { HandOvers = [.. result.HandOvers] }, cancelledAccountIds);

            // Staged group by group, as the run stages them (#2826): the lead first, then each other rule, which adds its
            // attributes to the lead's Create where the lead would create the account. An attribute two of them write is
            // staged by neither.
            foreach (var group in groups)
            {
                cache.CsoLookup.TryGetValue((mvo.Id, group.ConnectedSystemId), out var groupCso);
                if (groupCso != null && cancelledAccountIds.Contains(groupCso.Id))
                    groupCso = null;
                var groupCreate = false;
                foreach (var exportRule in group.OrderedRules)
                {
                    var entry = await BuildStagingPreviewEntryAsync(this, cache, mvo, exportRule, groupCso, changedAttributes, removedAttributes,
                        recallSemantics: recall != null, groupCreate, group.ClashedAttributeIds,
                        stageEveryMapping: fullSends != null && groupCso != null && fullSends.Contains((groupCso.Id, exportRule.Id)),
                        // Asked once for the account, of its first rule, though every covering rule has a say in the answer (#3356).
                        reEnableCoveringRules: recall == null && ReferenceEquals(exportRule, group.OrderedRules[0]) ? group.OrderedRules : null);
                    result.Entries.Add(entry);
                    groupCreate |= entry.EffectiveChangeType == PendingExportChangeType.Create;
                }
            }

            // What a rule set to Recall its values would clear from an account it no longer covers (#2826), as the run
            // stages it: its clears join the account's proposed Update. Not on a recall that moves no scope, as in the run.
            if (assertsScope)
            {
                // The Pending Export of each account not created yet, read-only, from what the page's load says is persisted: the preview
                // sees no batch, so a Create held only in one (unsent by definition) is not among them.
                var pendingExportsOfAccountsNotCreatedYet = new Dictionary<Guid, PendingExport>();
                foreach (var account in FindAccountsNotCreatedYetToRecallFrom(mvo, cache, exportRules, groups, result.HandOvers, cancelledAccountIds))
                {
                    var persisted = await ReadPersistedPendingExportForHandOverAsync(account, cache);
                    if (persisted != null)
                        pendingExportsOfAccountsNotCreatedYet[account.Id] = persisted;
                }

                foreach (var planned in PlanExportRuleRecalls(mvo, cache, exportRules, groups, result.HandOvers, pendingExportsOfAccountsNotCreatedYet, cancelledAccountIds))
                {
                    // What the rule queued for the account is withdrawn, as the run withdraws it (#3192), read-only here: the
                    // same selection, from the Pending Export the run would merge into, less what its own clears replace.
                    // Not read for an account the page's load found no persisted Pending Export for, as the run's withdrawal skips it.
                    var queuedPendingExport = cache.CsoIdsWithPersistedPendingExports != null &&
                                              !cache.CsoIdsWithPersistedPendingExports.Contains(planned.Account.Id)
                        ? null
                        : await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(planned.Account.Id);
                    var wouldWithdraw = queuedPendingExport == null
                        ? []
                        : SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(queuedPendingExport, planned.Rule.Id, planned.Changes);
                    if (planned.Changes.Count == 0 && wouldWithdraw.Count == 0)
                        continue;

                    result.Entries.Add(new OutboundPreviewEntry
                    {
                        Kind = OutboundPreviewEntryKind.Staging,
                        MetaverseObjectId = mvo.Id,
                        SyncRuleId = planned.Rule.Id,
                        SyncRuleName = planned.Rule.Name,
                        ConnectedSystemId = planned.Rule.ConnectedSystemId,
                        StagingOutcome = OutboundStagingOutcome.UpdateExistingCso,
                        EffectiveChangeType = planned.Changes.Count > 0 ? PendingExportChangeType.Update : null,
                        ExistingTargetCsoId = planned.Account.Id,
                        AttributeChanges = planned.Changes,
                        WithdrawnChanges = [.. wouldWithdraw],
                        CurrentTargetValues = [.. wouldWithdraw
                            .Select(change => change.AttributeId)
                            .Distinct()
                            .SelectMany(attributeId => cache.CsoAttributeValues[(planned.Account.Id, attributeId)])]
                    });

                    if (planned.Changes.Count == 0)
                        continue;

                    result.Recalls.Add(planned.Describe(mvo.Id));
                }
            }

            // What the run would read for the scope exits below: the export rules recorded as covering each of the Metaverse
            // Object's accounts (#3170), from the loaded page where it holds them, otherwise in one statement for the accounts.
            var coverageByCsoId = cache.Coverage ?? await SyncRepo.GetExportRuleCoveragesAsync(
                exportRules.Select(rule => cache.CsoLookup.GetValueOrDefault((mvo.Id, rule.ConnectedSystemId)))
                    .OfType<ConnectedSystemObject>().Select(account => account.Id).Distinct().ToList());

            foreach (var exportRule in exportRules)
            {
                cache.CsoLookup.TryGetValue((mvo.Id, exportRule.ConnectedSystemId), out var existingCso);

                if (standaloneExportRules.Contains(exportRule))
                    continue;

                if (inScopeExportRules.Contains(exportRule))
                    continue;

                // Out of scope: meaningful only for a joined object of this rule's own Object Type (#1331,
                // #1399 parity with the real out-of-scope path).
                if (existingCso is not { MetaverseObjectId: not null })
                    continue;
                if (DetectObjectTypeConflict(mvo, exportRule, existingCso) != null)
                    continue;

                // Cancelled above, as the run has already deleted it before this rule's scope exit is evaluated (#3197).
                if (cancelledAccountIds.Contains(existingCso.Id))
                    continue;

                // Another rule manages the account, or keeps it (#2822, #2826): nothing is deprovisioned, as in the run.
                // A rule whose coverage JIM has not finished recording deprovisions nothing, as in the run, and neither does a
                // rule that has never covered the account (#3170); the run records nothing for either, so the preview says why
                // in a note rather than as an outcome.
                if (SyncRuleLacksSayOverAccount(exportRule, existingCso))
                {
                    result.ScopeExitNotes.Add(DescribeScopeExitNote(ExportRuleScopeExitNoteKind.CoverageNotRecorded, mvo, exportRule, existingCso));
                    continue;
                }

                var coveredByExitingRule = exportRule.CoverageRecordedAt != null &&
                                           coverageByCsoId.TryGetValue(existingCso.Id, out var coveringRuleIds) && coveringRuleIds.Contains(exportRule.Id);
                var scopeExit = SyncEngine.DecideExportScopeExit(exportRule, existingCso, inScopeExportRules, coveredByExitingRule);
                if (scopeExit.Outcome == ExportScopeExitOutcome.NeverCovered)
                {
                    result.ScopeExitNotes.Add(DescribeScopeExitNote(ExportRuleScopeExitNoteKind.NeverCovered, mvo, exportRule, existingCso));
                    continue;
                }

                if (scopeExit.Outcome != ExportScopeExitOutcome.Deprovision)
                    continue;

                var existingPe = await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(existingCso.Id);

                // Provisioning that was never exported is cancelled outright by the real run: nothing is
                // staged, so the preview proposes nothing either, but the cancellation itself is still a
                // reportable outcome, so it gets its own entry rather than disappearing.
                if (ScopeOutCancelsNeverExportedProvisioning(existingCso, exportRule, existingPe))
                {
                    result.Entries.Add(new OutboundPreviewEntry
                    {
                        Kind = OutboundPreviewEntryKind.ProvisioningCancelled,
                        MetaverseObjectId = mvo.Id,
                        SyncRuleId = exportRule.Id,
                        SyncRuleName = exportRule.Name,
                        ConnectedSystemId = exportRule.ConnectedSystemId,
                        ExistingTargetCsoId = existingCso.Id
                    });
                    continue;
                }

                var deprovisioningDecision = _syncEngine.DecideOutOfScopeDeprovisioning(exportRule, existingPe);

                // A join an import rule made is the import rule's: while an enabled import rule still has the account in scope, the
                // run keeps the join and stages nothing (#3170), so the preview proposes the same kept join, decided by the same
                // read-only evaluation, and no disconnection.
                if (deprovisioningDecision.Action == OutOfScopeDeprovisioningAction.Disconnect)
                {
                    var joinBreak = await JoinBreakEvaluator.DecideAsync(existingCso);
                    if (joinBreak.Outcome != ExportJoinBreakOutcome.BreakJoin)
                    {
                        result.Entries.Add(new OutboundPreviewEntry
                        {
                            Kind = OutboundPreviewEntryKind.JoinKept,
                            MetaverseObjectId = mvo.Id,
                            SyncRuleId = exportRule.Id,
                            SyncRuleName = exportRule.Name,
                            ConnectedSystemId = exportRule.ConnectedSystemId,
                            ExistingTargetCsoId = existingCso.Id,
                            // What the run withdraws from the account's queued export, since a kept join exports nothing; read-only here.
                            WithdrawnChanges = existingPe == null ? [] : [.. _syncEngine.SelectQueuedChangesOfDepartingRule(existingPe, exportRule.Id)],
                            JoinKept = new ExportJoinKept(existingCso.Id, existingCso.ConnectedSystemId, mvo.Id, exportRule.Id, exportRule.Name,
                                joinBreak.HoldingImportRule?.Id, joinBreak.HoldingImportRule?.Name)
                        });
                        continue;
                    }
                }

                // Why the rule has a say over the account, and since when: read only for an account that is about to be deprovisioned,
                // which is rare, never per object for a page (#3170).
                var managesAccount = SyncEngine.ManagingExportRuleId(existingCso) == exportRule.Id;
                result.Entries.Add(new OutboundPreviewEntry
                {
                    Kind = OutboundPreviewEntryKind.Deprovisioning,
                    MetaverseObjectId = mvo.Id,
                    SyncRuleId = exportRule.Id,
                    SyncRuleName = exportRule.Name,
                    ConnectedSystemId = exportRule.ConnectedSystemId,
                    ExistingTargetCsoId = existingCso.Id,
                    DeprovisioningDecision = deprovisioningDecision,
                    RuleRelationship = managesAccount ? ExportRuleRelationship.Manages : ExportRuleRelationship.Covers,
                    RuleRelationshipSince = managesAccount
                        ? existingCso.DateJoined
                        : await SyncRepo.GetExportRuleCoverageRecordedAsync(existingCso.Id, exportRule.Id)
                });
            }
        }

        return result;
    }

    private static ExportRuleScopeExitNote DescribeScopeExitNote(ExportRuleScopeExitNoteKind kind, MetaverseObject mvo, SyncRule exportRule,
        ConnectedSystemObject account) => new()
    {
        Kind = kind,
        SyncRuleId = exportRule.Id,
        SyncRuleName = exportRule.Name,
        ConnectedSystemId = exportRule.ConnectedSystemId,
        MetaverseObjectId = mvo.Id,
        ConnectedSystemObjectId = account.Id,
        DeprovisionAction = exportRule.OutboundDeprovisionAction
    };

    /// <summary>
    /// Builds the staging decision record for one in-scope (Metaverse Object, export Synchronisation Rule)
    /// pair: the engine's verdict, a read-only export matching probe where the verdict provisions (a real
    /// run would claim the match and stage an Update; the preview never claims), and the attribute changes a
    /// real evaluation would stage, with no-net-change detection against the cached target values.
    /// </summary>
    private async Task<OutboundPreviewEntry> BuildStagingPreviewEntryAsync(
        ExportEvaluationServer previewServer,
        ExportEvaluationCache cache,
        MetaverseObject mvo,
        SyncRule exportRule,
        ConnectedSystemObject? existingCso,
        List<MetaverseObjectAttributeValue> changedAttributes,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes,
        bool recallSemantics,
        bool groupCreate = false,
        IReadOnlySet<int>? clashedAttributeIds = null,
        bool stageEveryMapping = false,
        IReadOnlyCollection<SyncRule>? reEnableCoveringRules = null)
    {
        // Read-only lookup (the preview never writes): needed for the same reason as the real staging
        // path - telling a never-sent Create apart from one already sent and awaiting confirmation.
        var existingPendingExport = await ResolveExistingPendingExportForStagingDecisionAsync(existingCso, existingPendingExports: null);
        var decision = _syncEngine.DecideOutboundStaging(mvo, exportRule, existingCso, changedAttributes,
            recallSemantics, existingPendingExport, groupCreateStagedThisEvaluation: groupCreate,
            stagesRegardlessOfWhatChanged: stageEveryMapping);

        // Another rule covering the account would create it in this evaluation (#2826): the run adds this rule's attributes
        // to that Create, whatever this rule's own provisioning setting, so the preview does too.
        if (groupCreate && !recallSemantics &&
            decision.Outcome is OutboundStagingOutcome.ProvisioningDeclined or OutboundStagingOutcome.ProvisionNewCso)
            decision = new OutboundStagingDecision { Outcome = OutboundStagingOutcome.ReusePendingProvisioningCso, ChangeType = PendingExportChangeType.Create };

        Guid? wouldJoinCsoId = null;
        var effectiveChangeType = decision.ChangeType;
        var effectiveExistingCso = existingCso;
        if (decision.Outcome == OutboundStagingOutcome.ProvisionNewCso)
        {
            ExportMatch? matched;
            try
            {
                // The preview's cache carries no prefetch, but keeps any expression index for the rest of the preview,
                // so a preview over many objects works a rule's expression out over the target once, not per object.
                matched = await previewServer.AttemptExportMatchingAsync(mvo, exportRule, cache);
            }
            catch (Exception ex) when (ex is MultipleMatchesException or ObjectMatchingRuleFailedException or MatchHeldByAnotherTypeException)
            {
                // The run would neither join nor provision (#2052), and would stage nothing for this rule.
                return new OutboundPreviewEntry
                {
                    Kind = OutboundPreviewEntryKind.Staging,
                    MetaverseObjectId = mvo.Id,
                    SyncRuleId = exportRule.Id,
                    SyncRuleName = exportRule.Name,
                    ConnectedSystemId = exportRule.ConnectedSystemId,
                    StagingOutcome = decision.Outcome,
                    ProvisioningMatchError = DescribeProvisioningMatchError(mvo, exportRule, ex, previewing: true)
                };
            }

            if (matched != null)
            {
                wouldJoinCsoId = matched.ConnectedSystemObject.Id;
                effectiveChangeType = PendingExportChangeType.Update;
                effectiveExistingCso = matched.ConnectedSystemObject;
            }
        }

        var attributeChanges = new List<PendingExportAttributeValueChange>();
        var noNetChangeSkipped = 0;

        // The values already correct in the target are collected, not merely counted (#1443): a configuration
        // change preview diffs what two configurations would stage, and a value the target already holds is staged
        // by neither, so without these the old side of an export delta would always be empty.
        var noNetChangeSkippedChanges = new List<PendingExportAttributeValueChange>();

        // The object's queued Pending Export, read once for both questions the run asks of it: which new changes merely
        // restate a change it holds until an Initial Password is delivered (#2039), and which of its changes the target
        // no longer needs (#2001). An object export matching would join is not read: one not yet joined has nothing queued
        // from a Metaverse Object.
        PendingExport? queuedPendingExport = null;
        var evaluatedChangeCount = 0;
        List<PendingExportAttributeValueChange> heldChangeRestatements = [];
        if (effectiveChangeType.HasValue)
        {
            attributeChanges = _syncEngine.ComputeAttributeValueChanges(
                mvo, exportRule, changedAttributes, effectiveChangeType.Value,
                existingCso: effectiveExistingCso, csoAttributeCache: cache.CsoAttributeValues,
                out noNetChangeSkipped, ExpressionEvaluator,
                removedAttributes: removedAttributes,
                noNetChangeSkipped: noNetChangeSkippedChanges,
                stageEveryMapping: stageEveryMapping);

            // An attribute another rule covering the account also writes is staged by neither (#2826).
            if (clashedAttributeIds is { Count: > 0 })
            {
                attributeChanges.RemoveAll(change => clashedAttributeIds.Contains(change.AttributeId));
                noNetChangeSkippedChanges.RemoveAll(change => clashedAttributeIds.Contains(change.AttributeId));
            }

            evaluatedChangeCount = attributeChanges.Count;

            if (!wouldJoinCsoId.HasValue && (attributeChanges.Count > 0 || noNetChangeSkippedChanges.Count > 0))
                queuedPendingExport = await ReadQueuedPendingExportForPreviewAsync(cache, existingCso, effectiveChangeType.Value, existingPendingExport);

            // A restatement of a held change is no change at all, so the run drops it before merging into the queued
            // Pending Export; when nothing else is left it stages nothing and records no Pending Export (withdrawing in
            // place anything the target no longer needs), so the preview proposes none. Dropped before generated values
            // are resolved below, as the run drops it before its own resolution. What was dropped is kept aside for the
            // entry (see below).
            if (queuedPendingExport != null)
            {
                var previewSettlingCutoff = cache.GetExportSettlingCutoff(exportRule.ConnectedSystemId);
                var kept = SyncEngine.WithoutChangesRestatingAHeldChange(attributeChanges, queuedPendingExport.AttributeValueChanges, previewSettlingCutoff,
                    await ReadMetaverseObjectsOfReferencesHeldForSettlingAsync(SyncRepo, queuedPendingExport.AttributeValueChanges, previewSettlingCutoff, attributeChanges));
                if (kept.Count != attributeChanges.Count)
                {
                    var keptSet = kept.ToHashSet();
                    heldChangeRestatements = [.. attributeChanges.Where(change => !keptSet.Contains(change))];
                }

                attributeChanges = kept;
            }

            // Behind a Create that may have been sent, the run appends the changes and records only those the Create did
            // not already carry (#3213): one that restates a queued change is no change to what will be exported.
            if (queuedPendingExport is { ChangeType: PendingExportChangeType.Create } &&
                existingCso is { Status: ConnectedSystemObjectStatus.PendingProvisioning } &&
                !_syncEngine.IsProvisioningNeverExported(existingCso, queuedPendingExport))
            {
                attributeChanges = SyncEngine.ChangesNotAlreadyQueued(attributeChanges, queuedPendingExport.AttributeValueChanges);
            }

            // Unique Value Generation (#242, Phase 2 work package H): a generated export mapping stages a
            // marked, unresolved change (decision 6: the engine performs no I/O). The preview never writes, so
            // resolve it here, through this session's own dry-run service, rather than leaving it to a
            // persistence-time resolver that a preview never reaches.
            if (attributeChanges.Exists(c => c.PendingGeneration != null))
                await ResolvePreviewGeneratedExportValuesAsync(effectiveExistingCso, attributeChanges);
        }

        // What a real evaluation would withdraw from the object's queued Pending Export (#2001), for a synchronisation and
        // a recall alike: the recall executors record the same withdrawal (#2011).
        var withdrawnChanges = PreviewQueuedChangesWithdrawn(
            queuedPendingExport, existingCso, effectiveChangeType, evaluatedChangeCount, attributeChanges, noNetChangeSkippedChanges,
            exportRule.ConnectedSystemObjectType);

        // As the run decides it (#3356), and as it leaves a re-enable already queued with nothing else to add.
        var reEnablesAccount = reEnableCoveringRules != null && effectiveChangeType == PendingExportChangeType.Update && effectiveExistingCso != null &&
                               _syncEngine.ShouldReEnableReturningAccount(effectiveExistingCso, reEnableCoveringRules,
                                   cache.DisableAttributeNames.GetValueOrDefault(exportRule.ConnectedSystemId)) &&
                               (attributeChanges.Count > 0 || !await IsReEnableAlreadyQueuedAsync(effectiveExistingCso.Id, null, null));

        return new OutboundPreviewEntry
        {
            Kind = OutboundPreviewEntryKind.Staging,
            ReEnablesAccount = reEnablesAccount,
            MetaverseObjectId = mvo.Id,
            SyncRuleId = exportRule.Id,
            SyncRuleName = exportRule.Name,
            ConnectedSystemId = exportRule.ConnectedSystemId,
            StagingOutcome = decision.Outcome,
            EffectiveChangeType = effectiveChangeType,
            ExistingTargetCsoId = existingCso?.Id,
            WouldJoinCsoId = wouldJoinCsoId,
            AttributeChanges = attributeChanges,
            NoNetChangeSkippedCount = noNetChangeSkipped,
            NoNetChangeSkippedChanges = noNetChangeSkippedChanges,
            // Read by the configuration change preview alone, for the old side of a held attribute's pair; the outcome
            // tree, the proposed exports and the withdrawal above never see them, as the run never stages them.
            HeldChangeRestatements = heldChangeRestatements,
            WithdrawnChanges = withdrawnChanges,
            CurrentTargetValues = effectiveExistingCso == null
                ? []
                : [.. attributeChanges
                    .Concat(withdrawnChanges)
                    .Select(change => change.AttributeId)
                    .Distinct()
                    .SelectMany(attributeId => cache.CsoAttributeValues[(effectiveExistingCso.Id, attributeId)])]
        };
    }

    /// <summary>
    /// The Pending Export queued for <paramref name="existingCso"/> that a real evaluation merges its changes into
    /// (<see cref="CreateOrUpdatePendingExportWithNoNetChangeAsync"/>), read without changing anything, for an Update or
    /// a Create of an object already in the target's connector space. The one the staging decision has already read is
    /// reused, as the run reuses it (that read is made only for a Pending Provisioning object, so it is the same row);
    /// otherwise the lookup is made only for an object the cache says has a queued export, or when the cache does not
    /// know, so an object with nothing queued costs no database round trip.
    /// </summary>
    private async Task<PendingExport?> ReadQueuedPendingExportForPreviewAsync(
        ExportEvaluationCache cache,
        ConnectedSystemObject? existingCso,
        PendingExportChangeType changeType,
        PendingExport? pendingExportReadForDecision)
    {
        if (existingCso == null || changeType is not (PendingExportChangeType.Update or PendingExportChangeType.Create))
            return null;
        if (existingCso.Status == ConnectedSystemObjectStatus.PendingProvisioning)
            return pendingExportReadForDecision;
        if (cache.CsoIdsWithPersistedPendingExports != null && !cache.CsoIdsWithPersistedPendingExports.Contains(existingCso.Id))
            return null;

        return await SyncRepo.GetPendingExportLightweightByConnectedSystemObjectIdAsync(existingCso.Id);
    }

    /// <summary>
    /// The changes on <paramref name="queued"/>, the Pending Export queued for <paramref name="existingCso"/>, that a real
    /// evaluation would withdraw as already current (#2001). Mirrors the run's two persisted paths in
    /// <see cref="CreateOrUpdatePendingExportWithNoNetChangeAsync"/>: when the evaluation found nothing new to stage, only
    /// a queued Update export no connector is executing is touched; when new changes merge into the queued export, the
    /// changes they replace are not withdrawals, and a Create already sent and awaiting confirmation is appended to
    /// rather than rebuilt, so nothing is withdrawn from it. An evaluation whose every change restated a held change
    /// (#2039) selects as the merge path does, with what is left after the restatements are dropped; the run then
    /// withdraws those changes from the queued export in place rather than rebuilding it, which selects the same ones.
    /// </summary>
    /// <param name="evaluatedChangeCount">How many changes the evaluation found before any restatement was dropped,
    /// which is what decides the path the run takes.</param>
    /// <param name="attributeChanges">The changes the evaluation stages, restatements of a held change dropped.</param>
    private List<PendingExportAttributeValueChange> PreviewQueuedChangesWithdrawn(
        PendingExport? queued,
        ConnectedSystemObject? existingCso,
        PendingExportChangeType? changeType,
        int evaluatedChangeCount,
        List<PendingExportAttributeValueChange> attributeChanges,
        List<PendingExportAttributeValueChange> alreadyCurrentChanges,
        ConnectedSystemObjectType? objectType)
    {
        if (queued == null || existingCso == null || alreadyCurrentChanges.Count == 0)
            return [];

        if (evaluatedChangeCount == 0)
        {
            return changeType == PendingExportChangeType.Update && queued.ChangeType == PendingExportChangeType.Update && queued.Status != PendingExportStatus.Executing
                ? SyncEngine.SelectChangesWithdrawnAsAlreadyCurrent([], queued.AttributeValueChanges, alreadyCurrentChanges, objectType)
                : [];
        }

        if (existingCso.Status == ConnectedSystemObjectStatus.PendingProvisioning &&
            queued.ChangeType == PendingExportChangeType.Create &&
            !_syncEngine.IsProvisioningNeverExported(existingCso, queued))
        {
            return [];
        }

        return SyncEngine.SelectChangesWithdrawnAsAlreadyCurrent(attributeChanges, queued.AttributeValueChanges, alreadyCurrentChanges, objectType);
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package H): resolves every marked change
    /// <paramref name="attributeChanges"/> carries through this preview session's own dry-run
    /// <see cref="UniqueValueGenerationServer"/> (<see cref="EnsurePreviewUniqueValueGenerationServiceBuilt"/>),
    /// so the preview shows the candidate value without writing anything. A change whose outcome is not
    /// immediately displayable (<see cref="GenerationOutcomeKind.Waiting"/>, or any failure kind) is removed
    /// from <paramref name="attributeChanges"/> rather than shown with no value, mirroring how a real run drops
    /// it.
    /// </summary>
    private async Task ResolvePreviewGeneratedExportValuesAsync(
        ConnectedSystemObject? existingCso,
        List<PendingExportAttributeValueChange> attributeChanges)
    {
        var marked = attributeChanges.Where(c => c.PendingGeneration != null).ToList();
        if (marked.Count == 0)
            return;

        EnsurePreviewUniqueValueGenerationServiceBuilt();
        var generationServer = _previewUniqueValueGenerationServer!;
        var resolveOptions = _previewUniqueValueResolveOptions!;

        // A joined Connected System Object's existing value is never taken over by a generated export mapping,
        // in preview or in a real run: with no assignment, generation runs, so this preview needs neither
        // changeType nor existingCso to decide anything beyond the object id.
        var requests = new List<GenerationRequest>(marked.Count);
        foreach (var change in marked)
        {
            requests.Add(new GenerationRequest
            {
                Mode = GeneratedValueMode.Export,
                ConnectedSystemObjectId = existingCso?.Id,
                ConnectedSystemObjectTypeAttributeId = change.AttributeId,
                Generation = change.PendingGeneration!.Mapping.Generation!,
                TargetType = change.Attribute.Type,
                AttributeName = change.Attribute.Name,
                BaseValue = change.PendingGeneration.BaseValue,
                StickyOnly = change.PendingGeneration.BaseUnavailable,
                CallerState = change
            });
        }

        var outcomes = await generationServer.ResolveAsync(requests, resolveOptions);

        for (var i = 0; i < outcomes.Count; i++)
        {
            var outcome = outcomes[i];
            var change = marked[i];

            switch (outcome.Kind)
            {
                case GenerationOutcomeKind.Generated:
                case GenerationOutcomeKind.Sticky:
                    GeneratedExportValueWriter.Apply(change, outcome.Value, outcome.NumericValue);
                    break;

                default:
                    // Waiting, and every failure kind (Exhausted, NoBaseValue, WidthExceeded): nothing resolvable to show, so the preview omits the attribute rather than displaying a
                    // blank or stale marker.
                    attributeChanges.Remove(change);
                    break;
            }
        }
    }

    /// <summary>
    /// Lazily builds this preview session's own <see cref="UniqueValueGenerationServer"/> and
    /// <see cref="UniqueValueResolveOptions"/> (<see cref="UniqueValueResolveOptions.DryRun"/> set), on first
    /// need. A preview session with no generated export mapping in scope never calls this.
    /// </summary>
    private void EnsurePreviewUniqueValueGenerationServiceBuilt()
    {
        if (_previewUniqueValueGenerationServer != null)
            return;

        _previewUniqueValueGenerationServer = new UniqueValueGenerationServer(SyncRepo);
        _previewUniqueValueResolveOptions = new UniqueValueResolveOptions
        {
            DryRun = true,
            Reservations = new UniqueValueReservationSet(),
            // random-id: an in-memory reservation owner for a dry run; never a row's id
            ReservationOwnerId = Guid.NewGuid()
        };
    }

    #endregion

    /// <summary>
    /// Attempts to find an existing CSO in the target system that matches the MVO using Object Matching Rules.
    /// This prevents provisioning duplicates when the object already exists in the target.
    /// </summary>
    /// <param name="mvo">The Metaverse Object about to be provisioned.</param>
    /// <param name="exportRule">The export Synchronisation Rule under evaluation.</param>
    /// <param name="cache">The run's export evaluation cache. When its
    /// <see cref="ExportEvaluationCache.ExportMatchCandidates"/> covers this (Metaverse Object, export
    /// Synchronisation Rule) pair (<see cref="ExportMatchCandidates.IsCovered"/>), the lookup is answered
    /// from the page's prefetched candidates instead of a query of its own, and an expression rule from the cache's
    /// run-scoped index. Null builds an expression index for this lookup alone.</param>
    /// <exception cref="MultipleMatchesException">A rule's values find more than one Connected System Object.</exception>
    /// <exception cref="ObjectMatchingRuleFailedException">A rule cannot be worked out for this Metaverse Object.</exception>
    private async Task<ExportMatch?> AttemptExportMatchingAsync(MetaverseObject mvo, SyncRule exportRule, ExportEvaluationCache? cache = null)
    {
        // Which rules to try, and in what order, is the pure engine's verdict (#288 extraction); an empty
        // answer (no rules configured, or the mode unreadable because a navigation is not loaded) means
        // matching is not attempted and provisioning proceeds.
        var matchingRules = _syncEngine.SelectExportMatchingRules(exportRule);
        if (matchingRules.Count == 0)
            return null;

        // Nothing is caught here (#2052): an ambiguous match or a rule that cannot be worked out stops this
        // Metaverse Object for this rule, and the caller reports it. Provisioning on any error, as this once did,
        // created the very duplicate matching exists to prevent, with nothing to say why.
        var prefetched = cache?.ExportMatchCandidates is { } candidates && candidates.IsCovered(mvo.Id, exportRule.Id)
            ? candidates
            : null;
        return await Application.ObjectMatching.FindMatchingConnectedSystemObjectAsync(
            SyncRepo, mvo, exportRule.ConnectedSystem, exportRule.ConnectedSystemObjectType, matchingRules.ToList(), prefetched,
            cache?.ExpressionMatchIndexes, cache?.ExportMatchHeldObjects, cache?.JoinedExpressionMatchIndexes);
    }

    /// <summary>
    /// The error an export rule records when export matching stops a Metaverse Object before provisioning (#2052).
    /// </summary>
    private static ProvisioningMatchError DescribeProvisioningMatchError(MetaverseObject mvo, SyncRule exportRule, Exception matchingFailure,
        bool previewing = false)
    {
        var ambiguity = matchingFailure as MultipleMatchesException;
        var held = matchingFailure as MatchHeldByAnotherTypeException;
        var systemName = exportRule.ConnectedSystem?.Name ?? exportRule.ConnectedSystemId.ToString(CultureInfo.InvariantCulture);
        var (errorType, detail) = matchingFailure switch
        {
            MultipleMatchesException => (ActivityRunProfileExecutionItemErrorType.AmbiguousProvisioningMatch,
                ObjectMatchingServer.DescribeProvisioningAmbiguity(ambiguity!, systemName, previewing)),
            MatchHeldByAnotherTypeException => (ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin,
                ObjectMatchingServer.DescribeHeldMatch(held!, systemName, previewing)),
            _ => (ActivityRunProfileExecutionItemErrorType.ObjectMatchingRuleFailed,
                ActivityMessage.ProvisioningMatchFailed(systemName, ActivityMessage.CauseOf(matchingFailure)))
        };
        return new ProvisioningMatchError
        {
            MetaverseObjectId = mvo.Id,
            SyncRuleId = exportRule.Id,
            SyncRuleName = exportRule.Name,
            ConnectedSystemId = exportRule.ConnectedSystemId,
            ErrorType = errorType,
            Message = detail.ToEnglish(),
            MessageDetail = detail,
            Candidates = held != null ? [held.Candidate] : ambiguity?.Candidates ?? []
        };
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package H) integrity guard: throws if
    /// <paramref name="pendingExport"/> carries an attribute value change whose generated value marker was
    /// never resolved. Called immediately before every persistence point in this class that has no run-scoped
    /// Unique Value Generation service available to resolve one through (the sync worker's own deferSave-aware
    /// flush is the one caller that does have one, and resolves before persisting; see
    /// <c>SyncTaskProcessorBase.ResolveExportGeneratedValuesAsync</c> and its own integrity guard in
    /// <c>FlushPendingExportOperationsAsync</c>).
    /// </summary>
    private static void ThrowIfPendingExportHasUnresolvedGeneration(PendingExport pendingExport, string callerName)
    {
        var leftover = pendingExport.AttributeValueChanges.FirstOrDefault(change => change.PendingGeneration != null);
        if (leftover == null)
            return;

        throw new InvalidOperationException(
            $"Pending Export attribute change {leftover.Id} still has an unresolved generated value marker for attribute " +
            $"{leftover.AttributeId}. {callerName} has no Unique Value Generation service to resolve it through; " +
            "persisting now would silently drop the value.");
    }
}
