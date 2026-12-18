// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Expressions;
using JIM.Application.Servers.Preview;
using JIM.Application.Services;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using Serilog;
using System.Runtime.CompilerServices;

namespace JIM.Application.Servers;

/// <summary>
/// The read-only twin of the Synchronisation Rule deletion (#1537, #2826): what deleting a rule, keeping or recalling the
/// values it contributed or wrote, would do, reported per object as preview deltas, with nothing changed.
/// </summary>
public partial class ConnectedSystemServer
{
    private const int SyncRuleDeletionPreviewBatchSize = 500;

    /// <summary>
    /// Whether a deletion of the Synchronisation Rule is already queued or running. The real deletion disables the rule and
    /// queues a task, so a second deletion has nothing left to do.
    /// </summary>
    internal async Task<bool> IsSyncRuleBeingDeletedAsync(int syncRuleId) =>
        (await Application.Repository.Tasking.GetSyncRuleIdsWithQueuedDeletionAsync([syncRuleId])).Contains(syncRuleId);

    /// <summary>
    /// The number of Connected System Objects an export Synchronisation Rule still manages, which deleting the rule leaves managed by no export rule.
    /// </summary>
    internal Task<int> GetExportRuleManagedObjectCountAsync(int syncRuleId) =>
        Application.SyncRepo.GetExportRuleManagedObjectCountAsync(syncRuleId);

    /// <summary>
    /// How many Connected System Objects deleting an export Synchronisation Rule would hand to another export rule (#3293).
    /// </summary>
    internal async Task<int> GetExportRuleHandOverCountAsync(int syncRuleId) =>
        await Application.Repository.ConnectedSystems.GetSyncRuleAsync(syncRuleId) is { Direction: SyncRuleDirection.Export } rule
            ? await CountExportRuleHandOversAsync(rule)
            : 0;

    /// <summary>
    /// The size of a Synchronisation Rule deletion preview: the objects the real deletion walks (the Metaverse Objects holding
    /// values the rule contributed, or the Connected System Objects an export rule covers), by the attributes the rule maps, each of which an
    /// object can move.
    /// </summary>
    internal async Task<PreviewCostEstimate> EstimateSyncRuleDeletionPreviewAsync(int syncRuleId)
    {
        var rule = await Application.Repository.ConnectedSystems.GetSyncRuleAsync(syncRuleId);
        if (rule == null)
            return new PreviewCostEstimate(0, 1);

        // An export rule's walk is the objects it covers that hold what it wrote, then every object it manages (#3293).
        var objects = rule.Direction == SyncRuleDirection.Import
            ? (await Application.SyncRepo.GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(syncRuleId)).Count
            : (await Application.SyncRepo.GetExportRuleCoveredValueCountsAsync(syncRuleId, RecallableAttributesOf(rule, null).Keys.ToList())).AccountCount +
              await Application.SyncRepo.GetExportRuleManagedObjectCountAsync(syncRuleId);
        return new PreviewCostEstimate(objects, Math.Max(1, rule.AttributeFlowRules.Count));
    }

    /// <summary>
    /// Previews deleting a Synchronisation Rule (the deletion adapter's evaluation), with the values it contributed or wrote
    /// kept or recalled. Mirrors what the real deletion does, through the same cores, so the two cannot drift:
    /// <list type="bullet">
    /// <item><b>Both options, export rules</b>: the changes the rule has queued on Connected System Objects' Pending Exports are withdrawn,
    /// because the rule is disabled first and nothing then authorises them.</item>
    /// <item><b>Import rule, Keep</b>: the values the rule contributed stay on their Metaverse Objects, reported once per
    /// object.</item>
    /// <item><b>Import rule, Recall</b>: the recall <see cref="RecallSyncRuleContributedValuesAsync"/> performs, by the same
    /// re-election, the export consequences, and the objects it would hold back.</item>
    /// <item><b>Export rule, Recall</b>: what <see cref="RecallExportRuleValuesAsync"/> clears from each Connected System Object the rule
    /// covers or manages, except what another covering rule still writes.</item>
    /// <item><b>Export rule, both options</b>: each Connected System Object the rule manages that another enabled provisioning export rule
    /// covers, handed to that rule (<see cref="HandOverDepartingExportRuleObjectsAsync"/>).</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// The real deletion disables the rule before recalling, so the preview evaluates against a disabled stand-in of the
    /// rule: it is dormant in the priority contributor cache and in the export evaluation, and cannot be re-elected. Zero
    /// side effects is delivered as the Connected System deletion preview delivers it: every read goes through a
    /// <see cref="ReadOnlySyncRepositoryGuard"/>, each page runs in a transaction that is always rolled back, and only
    /// preview-owned clones are mutated.
    /// </remarks>
    internal async IAsyncEnumerable<PreviewDelta> PreviewSyncRuleDeletionAsync(
        int syncRuleId,
        bool keepContributedValues,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var rule = await Application.Repository.ConnectedSystems.GetSyncRuleAsync(syncRuleId)
            ?? throw new InvalidDataException($"PreviewSyncRuleDeletionAsync: Synchronisation Rule {syncRuleId} does not exist.");

        using var isolated = Application.SyncRepo.OpenIsolatedScope();
        var guard = new ReadOnlySyncRepositoryGuard(isolated.Repository);

        // The rule as the real deletion leaves it while it recalls: disabled.
        var disabledRule = SyncRuleStandIn.CloneOf(rule);
        disabledRule.Enabled = false;
        var allSyncRules = (await guard.GetAllSyncRulesAsync())
            .Select(candidate => candidate.Id == syncRuleId ? disabledRule : candidate)
            .ToList();

        var counts = new SyncRuleDeletionPreviewCounts();

        if (rule.Direction == SyncRuleDirection.Export)
        {
            await foreach (var delta in PreviewQueuedChangeWithdrawalsAsync(guard, rule, allSyncRules, counts, cancellationToken))
                yield return delta;

            if (!keepContributedValues)
            {
                await foreach (var delta in PreviewExportRuleRecallAsync(guard, rule, allSyncRules, counts, cancellationToken))
                    yield return delta;
            }

            // The managed objects another provisioning export rule covers go to it, under Keep as under Recall (#3293).
            await foreach (var delta in PreviewExportRuleHandOversAsync(guard, rule, allSyncRules, counts, cancellationToken))
                yield return delta;
        }
        else if (keepContributedValues)
        {
            await foreach (var delta in PreviewKeptContributionsAsync(guard, rule, counts, cancellationToken))
                yield return delta;
        }
        else
        {
            await foreach (var delta in PreviewImportRuleRecallAsync(guard, rule, allSyncRules, counts, cancellationToken))
                yield return delta;
        }

        Log.Information(
            "PreviewSyncRuleDeletionAsync: Synchronisation Rule {SyncRuleId} ({Option}): {ObjectCount} object(s) affected, {DeltaCount} delta(s), " +
            "{WithdrawnCount} queued change(s) withdrawn, {HeldBackCount} object(s) held back.",
            syncRuleId, keepContributedValues ? "keep" : "recall", counts.Objects, counts.Deltas, counts.Withdrawn, counts.HeldBack);
    }

    /// <summary>
    /// The changes the deleted export rule has queued on its system's Pending Exports, which the real deletion withdraws as
    /// it disables the rule: selected by the engine's own "without authority" decision against the rule set with the rule
    /// disabled, then narrowed to the changes attributed to this rule (others are withdrawn or kept whatever is deleted).
    /// </summary>
    private async IAsyncEnumerable<PreviewDelta> PreviewQueuedChangeWithdrawalsAsync(
        ReadOnlySyncRepositoryGuard guard, SyncRule rule, List<SyncRule> allSyncRules,
        SyncRuleDeletionPreviewCounts counts, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var systemRules = allSyncRules.Where(candidate => candidate.ConnectedSystemId == rule.ConnectedSystemId).ToList();
        var classMembershipAttributeIds = ExportExecutionServer.ClassMembershipAttributeIds(systemRules);
        var syncRulesById = systemRules.ToDictionary(candidate => candidate.Id);
        var syncEngine = new SyncEngine();

        var withdrawalsByAccount = new List<(PendingExport PendingExport, List<PendingExportAttributeValueChange> Changes)>();

        // Every queued Pending Export of the system, not the repository's "possibly without authority" candidates: that query
        // reads the rule as stored, enabled, while the real deletion disables it first.
        foreach (var pendingExport in (await guard.GetPendingExportsLightweightByConnectedSystemIdAsync(rule.ConnectedSystemId)).Values)
        {
            if (!pendingExport.ConnectedSystemObjectId.HasValue)
                continue;

            var isJoined = pendingExport.ConnectedSystemObject == null || pendingExport.ConnectedSystemObject.MetaverseObjectId != null;
            var withdrawn = syncEngine.SelectQueuedChangesWithoutAuthority(pendingExport, isJoined, syncRulesById, classMembershipAttributeIds)
                .Where(change => change.SyncRuleId == rule.Id)
                .ToList();
            if (withdrawn.Count > 0)
                withdrawalsByAccount.Add((pendingExport, withdrawn));
        }

        foreach (var batch in withdrawalsByAccount.Chunk(SyncRuleDeletionPreviewBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var accounts = (await guard.GetConnectedSystemObjectsByIdsAsync(rule.ConnectedSystemId, batch.Select(entry => entry.PendingExport.ConnectedSystemObjectId!.Value)))
                .ToDictionary(account => account.Id);
            var mvoIds = accounts.Values.Where(account => account.MetaverseObjectId.HasValue).Select(account => account.MetaverseObjectId!.Value).Distinct().ToList();
            var mvos = mvoIds.Count > 0
                ? (await guard.GetMetaverseObjectsByIdsNoTrackingAsync(mvoIds)).ToDictionary(mvo => mvo.Id)
                : [];

            foreach (var (pendingExport, changes) in batch)
            {
                if (!accounts.TryGetValue(pendingExport.ConnectedSystemObjectId!.Value, out var account))
                    continue;

                var mvo = account.MetaverseObjectId.HasValue ? mvos.GetValueOrDefault(account.MetaverseObjectId.Value) : null;
                counts.Objects++;
                counts.Withdrawn += changes.Count;
                foreach (var delta in PreviewQueuedChangeWithdrawals.Describe(changes, account, (attributeName, queued, kept) =>
                             new PreviewDelta(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn,
                                 ObjectDisplayName: mvo?.NameOrId ?? account.NameOrId ?? account.Id.ToString(),
                                 ObjectTypeName: mvo?.Type?.Name ?? account.Type?.Name,
                                 MetaverseObjectTypeId: mvo?.Type?.Id,
                                 MetaverseObjectId: mvo?.Id,
                                 ConnectedSystemObjectId: account.Id,
                                 ConnectedSystemId: account.ConnectedSystemId,
                                 AttributeName: attributeName,
                                 OldValue: queued,
                                 NewValue: kept)))
                {
                    counts.Deltas++;
                    yield return delta;
                }
            }
        }
    }

    /// <summary>
    /// Keep for an import rule: the values the rule contributed stay, one delta per Metaverse Object holding any, so
    /// "nothing was cleared" is not read as "nothing was contributed".
    /// </summary>
    private async IAsyncEnumerable<PreviewDelta> PreviewKeptContributionsAsync(
        ReadOnlySyncRepositoryGuard guard, SyncRule rule, SyncRuleDeletionPreviewCounts counts,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var mvoIds = await guard.GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(rule.Id);
        foreach (var batch in mvoIds.Chunk(SyncRuleDeletionPreviewBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var mvo in await guard.GetMetaverseObjectsByIdsNoTrackingAsync(batch))
            {
                var keptCount = mvo.AttributeValues.Count(av => av.ContributedBySyncRuleId == rule.Id && ContributedValueRecall.IsRecallable(av));
                if (keptCount == 0)
                    continue;

                counts.Objects++;
                counts.Deltas++;
                yield return new PreviewDelta(
                    ActivityRunProfileExecutionItemSyncOutcomeType.WouldRetainContributedValues,
                    ObjectDisplayName: mvo.NameOrId,
                    ObjectTypeName: mvo.Type?.Name,
                    MetaverseObjectTypeId: mvo.Type?.Id,
                    MetaverseObjectId: mvo.Id,
                    NewValue: keptCount == 1 ? "1 value kept" : $"{keptCount} values kept");
            }
        }
    }

    /// <summary>
    /// Recall for an import rule: the real recall's per-object mechanics (<see cref="PreviewResidueBatchAsync"/> is the
    /// shared read-only core), scoped to the deleted rule, without the Connected System deletion's special cases.
    /// </summary>
    private async IAsyncEnumerable<PreviewDelta> PreviewImportRuleRecallAsync(
        ReadOnlySyncRepositoryGuard guard, SyncRule rule, List<SyncRule> allSyncRules, SyncRuleDeletionPreviewCounts counts,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pass = new DeprovisioningPreviewPass(
            ConnectedSystemId: NoDeletedConnectedSystemId,
            ConnectedSystemName: string.Empty,
            Guard: guard,
            SystemSyncRules: [],
            PriorityContext: BuildRecallPriorityContext(allSyncRules),
            SyncEngine: new SyncEngine(),
            ExpressionEvaluator: new DynamicExpressoEvaluator(),
            RecallScope: ContributorRecallScope.ForDeletedSyncRule(rule.Id),
            RemainingImportSourceEvaluator: new RemainingImportSourceEvaluator(guard),
            SurvivorObjectTypes: [],
            ExportEvaluationCache: await new ExportEvaluationServer(Application, guard).BuildExportEvaluationCacheAsync(allSyncRules),
            FallibleImportRules: FallibleSurvivingRules(allSyncRules, rule.ConnectedSystemId, SyncRuleDirection.Import),
            FallibleExportRules: FallibleSurvivingRules(allSyncRules, rule.ConnectedSystemId, SyncRuleDirection.Export),
            ForgetsDeletedSystemAccounts: false,
            SkipsMetaverseObjectsPendingDeletion: false);
        var progress = new DeprovisioningPreviewProgress();

        var mvoIds = await guard.GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(rule.Id);
        foreach (var batch in mvoIds.Chunk(SyncRuleDeletionPreviewBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var delta in await PreviewResidueBatchAsync(pass, rule.Id, batch, progress))
            {
                counts.Deltas++;
                if (delta.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail)
                    counts.HeldBack++;
                yield return delta;
            }
        }

        counts.Objects += mvoIds.Count;
    }

    /// <summary>
    /// Recall for an export rule: a read-only mirror of <see cref="RecallExportRuleValuesAsync"/>. Pages the Connected System Objects the
    /// rule covers, then those it manages (#3293), plans the clears with the engine's own <see cref="SyncEngine.PlanExportRuleRecall"/>
    /// against the other rules still covering each Connected System Object, and reports each Connected System Object's clears in the
    /// shape the outbound preview uses.
    /// </summary>
    private async IAsyncEnumerable<PreviewDelta> PreviewExportRuleRecallAsync(
        ReadOnlySyncRepositoryGuard guard, SyncRule rule, List<SyncRule> allSyncRules,
        SyncRuleDeletionPreviewCounts counts, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!rule.AttributeFlowRules.Any(SyncEngine.RecallCanClear))
            yield break;

        var otherExportRules = OtherEnabledExportRules(allSyncRules, rule);
        var cache = await new ExportEvaluationServer(Application, guard).BuildExportEvaluationCacheAsync(allSyncRules, [rule.ConnectedSystemId]);

        var after = Guid.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await guard.GetExportRuleCoveredAccountPageAsync(rule.Id, after, SyncRuleDeletionPreviewBatchSize);
            if (page.Count == 0)
                break;
            after = page[^1].ConnectedSystemObjectId;

            // Yielded only once the page's scope has closed.
            foreach (var delta in await PreviewExportRuleRecallPageAsync(guard, rule, page, otherExportRules, cache, counts))
                yield return delta;
        }

        after = Guid.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await guard.GetExportRuleManagedAccountPageAsync(rule.Id, after, SyncRuleDeletionPreviewBatchSize);
            if (page.Count == 0)
                break;
            after = page[^1].ConnectedSystemObjectId;

            foreach (var delta in await PreviewExportRuleRecallPageAsync(guard, rule, page, otherExportRules, cache, counts))
                yield return delta;
        }
    }

    /// <summary>
    /// One page of <see cref="PreviewExportRuleRecallAsync"/>, whether its Connected System Objects are covered or managed by the
    /// rule: the deltas for the objects the recall would change, read inside a transaction that is always rolled back.
    /// </summary>
    private async Task<List<PreviewDelta>> PreviewExportRuleRecallPageAsync(
        ReadOnlySyncRepositoryGuard guard, SyncRule rule, List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)> page,
        List<SyncRule> otherExportRules, ExportEvaluationCache cache, SyncRuleDeletionPreviewCounts counts)
    {
        var deltas = new List<PreviewDelta>();
        await using (await guard.BeginRollbackOnlyTransactionAsync())
        {
            var mvoIds = page.Select(entry => entry.MetaverseObjectId).Distinct().ToList();
            await new ExportEvaluationServer(Application, guard).RefreshExportEvaluationCacheForPageAsync(cache, mvoIds);
            var mvos = (await guard.GetMetaverseObjectsByIdsNoTrackingAsync(mvoIds)).ToDictionary(mvo => mvo.Id);

            // Only the objects the cache can supply, live: the recall itself skips (and counts) the rest.
            var recallable = page
                .Select(entry => (Mvo: mvos.GetValueOrDefault(entry.MetaverseObjectId),
                    Account: cache.CsoLookup.TryGetValue((entry.MetaverseObjectId, rule.ConnectedSystemId), out var found) &&
                             found.Id == entry.ConnectedSystemObjectId && found.Status == ConnectedSystemObjectStatus.Normal ? found : null))
                .Where(pair => pair.Mvo != null && pair.Account != null)
                .Select(pair => (Mvo: pair.Mvo!, Account: pair.Account!));
            foreach (var (mvo, account) in recallable)
            {
                var stillCovering = ExportRulesStillCoveringAccount(otherExportRules, account, cache);
                var changes = SyncEngine.PlanExportRuleRecall(rule, stillCovering, attributeId =>
                    cache.CsoAttributeValues[(account.Id, attributeId)].Any() ||
                    cache.PartiallyLoadedCsoAttributeValues.ContainsKey((account.Id, attributeId)));
                if (changes.Count == 0)
                    continue;

                deltas.Add(new PreviewDelta(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
                    ObjectDisplayName: mvo.NameOrId,
                    ObjectTypeName: mvo.Type?.Name,
                    MetaverseObjectTypeId: mvo.Type?.Id,
                    MetaverseObjectId: mvo.Id,
                    ConnectedSystemObjectId: account.Id,
                    ConnectedSystemId: account.ConnectedSystemId,
                    OldValue: rule.Name,
                    NewValue: string.Join(", ", changes.Select(change => change.Attribute?.Name ?? change.AttributeId.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
                counts.Objects++;
            }
        }

        counts.Deltas += deltas.Count;
        return deltas;
    }

    /// <summary>
    /// The hand-overs deleting an export rule would make (#3293): a read-only mirror of
    /// <see cref="HandOverDepartingExportRuleObjectsAsync"/>, through the same candidate selection and the same repository
    /// predicate, one delta per Connected System Object, shaped as the outbound preview shapes a hand-over (the departed rule, then
    /// the rule that takes the object over).
    /// </summary>
    private async IAsyncEnumerable<PreviewDelta> PreviewExportRuleHandOversAsync(
        ReadOnlySyncRepositoryGuard guard, SyncRule rule, List<SyncRule> allSyncRules,
        SyncRuleDeletionPreviewCounts counts, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var candidates = ExportRuleHandOverCandidates(allSyncRules, rule).ToDictionary(candidate => candidate.Id);
        if (candidates.Count == 0)
            yield break;

        var after = Guid.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await guard.GetExportRuleHandOverPageAsync(rule.Id, candidates.Keys.ToList(), after, SyncRuleDeletionPreviewBatchSize);
            if (page.Count == 0)
                break;
            after = page[^1].ConnectedSystemObjectId;

            var mvos = (await guard.GetMetaverseObjectsByIdsNoTrackingAsync(page.Select(entry => entry.MetaverseObjectId).Distinct().ToList()))
                .ToDictionary(mvo => mvo.Id);
            foreach (var entry in page)
            {
                var mvo = mvos.GetValueOrDefault(entry.MetaverseObjectId);
                var covering = candidates[entry.SyncRuleId];
                counts.Deltas++;
                yield return new PreviewDelta(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule,
                    ObjectDisplayName: mvo?.NameOrId ?? entry.MetaverseObjectId.ToString(),
                    ObjectTypeName: mvo?.Type?.Name,
                    MetaverseObjectTypeId: mvo?.Type?.Id,
                    MetaverseObjectId: entry.MetaverseObjectId,
                    ConnectedSystemObjectId: entry.ConnectedSystemObjectId,
                    ConnectedSystemId: rule.ConnectedSystemId,
                    OldValue: rule.Name,
                    NewValue: covering.Name,
                    SyncRuleId: covering.Id,
                    SyncRuleName: covering.Name);
            }
        }
    }

    /// <summary>
    /// The pass's Connected System id when no Connected System is being deleted (a Synchronisation Rule deletion): no
    /// Connected System has this id, so nothing is left out as "the deleted system's".
    /// </summary>
    private const int NoDeletedConnectedSystemId = 0;

    private sealed class SyncRuleDeletionPreviewCounts
    {
        public int Objects { get; set; }

        public int Deltas { get; set; }

        public int Withdrawn { get; set; }

        public int HeldBack { get; set; }
    }
}
