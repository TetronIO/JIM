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
using JIM.Models.Sync;
using JIM.Models.Transactional;
using Serilog;
using System.Runtime.CompilerServices;

namespace JIM.Application.Servers;

/// <summary>
/// The read-only twin of <see cref="ExecuteSynchronisedDeprovisioningAsync"/> (#134): what deleting a Connected System
/// through synchronisation would do, reported per object as preview deltas, with nothing changed.
/// </summary>
public partial class ConnectedSystemServer
{
    /// <summary>
    /// The size of a Synchronised Deprovisioning preview of <paramref name="connectedSystemId"/>, read from what the real
    /// run sizes itself from: the system's Connected System Objects, each of which is obsoleted, by the distinct
    /// Metaverse attributes its import Synchronisation Rules contribute, each of which an object can move. Every import
    /// rule counts, enabled or not, because the residue pass recalls by provenance.
    /// </summary>
    internal async Task<PreviewCostEstimate> EstimateSynchronisedDeprovisioningPreviewAsync(int connectedSystemId)
    {
        var objects = await Application.SyncRepo.GetConnectedSystemObjectCountAsync(connectedSystemId);
        var allSyncRules = await Application.SyncRepo.GetAllSyncRulesAsync();
        var contributedAttributes = allSyncRules
            .Where(rule => rule.ConnectedSystemId == connectedSystemId && rule.Direction == SyncRuleDirection.Import)
            .SelectMany(rule => rule.AttributeFlowRules)
            .Select(mapping => mapping.TargetMetaverseAttribute?.Id ?? mapping.TargetMetaverseAttributeId)
            .Where(id => id.HasValue)
            .Distinct()
            .Count();

        return new PreviewCostEstimate(objects, Math.Max(1, contributedAttributes));
    }

    /// <summary>
    /// Previews deleting the Connected System with Synchronised Deprovisioning (#134, the Connected System deletion
    /// adapter's evaluation). Walks the same two passes the real run does, through the same obsoletion core
    /// (<see cref="ConnectedSystemObjectObsoletionService"/>) and the same recall re-election, so the answer cannot drift
    /// from what the deletion then does:
    /// <list type="number">
    /// <item><b>Per-object pass</b>: every Connected System Object of the system, page by page, obsoleted on a preview-owned
    /// clone. Recalled values, values taken over by a surviving contributor, Metaverse Object deletion eligibility, values
    /// kept by an Object Type with recall switched off, and the export consequences (corrective updates, queued changes
    /// withdrawn because the target already holds the value, and deprovisioning for export rules the object leaves) are
    /// reported.</item>
    /// <item><b>Residue pass</b>: values still carrying the system's provenance on objects the first pass did not reach
    /// (stranded by an earlier Connector Space clear, or kept joined by a RemainJoined rule), recalled by provenance as
    /// the real run's residue pass recalls them.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// <para>
    /// Zero side effects is delivered as the Sync Preview engine delivers it (<c>engineering/SYNC_PREVIEW_ZERO_SIDE_EFFECTS.md</c>):
    /// the decisions come from the pure engine; every repository call goes through a <see cref="ReadOnlySyncRepositoryGuard"/>
    /// that throws on any write; each page runs inside a transaction that is always rolled back; and the core mutates only
    /// preview-owned clones of the Connected System Objects and Metaverse Objects it is handed. Deltas are yielded only after
    /// a page's transaction has closed, so a caller persisting them between pages never writes inside it.
    /// </para>
    /// <para>
    /// Deletion eligibility is judged against the state the deletion leaves behind: none of the system's objects remains a
    /// connector. The real run deletes each batch's objects before the next, then marks any Metaverse Object the deletion
    /// orphaned as its final step, so it reaches the same end state; a page-by-page dry run, which deletes nothing, has to
    /// be told it. Values a pending deletion freezes, and values an Object Type with recall switched off keeps, are not
    /// reported as cleared, because the real run does not clear them.
    /// </para>
    /// <para>
    /// Exports targeting the system being deleted are not reported: the real run would stage them, and they would go with
    /// the system moments later.
    /// </para>
    /// </remarks>
    internal async IAsyncEnumerable<PreviewDelta> PreviewSynchronisedDeprovisioningAsync(
        int connectedSystemId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        const int batchSize = 500;

        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId)
            ?? throw new InvalidDataException($"PreviewSynchronisedDeprovisioningAsync: Connected System {connectedSystemId} does not exist.");

        // Every read goes through the guard, including the ones made before a page's rollback scope opens, and on its
        // own context (#2598): the walk's pages hold their Metaverse Objects untracked under tracked Connected System
        // Objects, and the caller persisting deltas between pages on the shared context would have EF attach them.
        using var isolated = Application.SyncRepo.OpenIsolatedScope();
        var guard = new ReadOnlySyncRepositoryGuard(isolated.Repository);

        // The run's support set, exactly as ExecuteSynchronisedDeprovisioningAsync builds it.
        var allSyncRules = await guard.GetAllSyncRulesAsync();
        var systemSyncRules = allSyncRules.Where(rule => rule.ConnectedSystemId == connectedSystemId).ToList();
        var priorityContext = BuildRecallPriorityContext(allSyncRules);
        var syncEngine = new SyncEngine();
        var expressionEvaluator = new DynamicExpressoEvaluator();
        var recallScope = ContributorRecallScope.ForDeletedConnectedSystem(connectedSystemId);
        var remainingImportSourceEvaluator = new RemainingImportSourceEvaluator(guard);
        var survivorObjectTypes = new List<ConnectedSystemObjectType>();
        var exportEvaluationCache = await new ExportEvaluationServer(Application, guard).BuildExportEvaluationCacheAsync(allSyncRules);

        // What the per-object pass did to each Metaverse Object, so the residue pass leaves alone what the real run's
        // residue pass would find already gone (recalled), frozen (pending deletion) or deleted.
        var outcome = new DeprovisioningPreviewProgress();

        var pass = new DeprovisioningPreviewPass(connectedSystemId, connectedSystem.Name, guard, systemSyncRules, priorityContext,
            syncEngine, expressionEvaluator, recallScope, remainingImportSourceEvaluator, survivorObjectTypes, exportEvaluationCache,
            FallibleSurvivingRules(allSyncRules, connectedSystemId, SyncRuleDirection.Import),
            FallibleSurvivingRules(allSyncRules, connectedSystemId, SyncRuleDirection.Export));

        // Pass A: per-object obsoletion, keyset-paged in ascending id order as the real run pages.
        var knownTotal = await guard.GetConnectedSystemObjectCountAsync(connectedSystemId);
        var cursor = Guid.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await guard.GetConnectedSystemObjectsAsync(
                connectedSystemId, page: 1, pageSize: batchSize, knownTotalCount: knownTotal, afterId: cursor);
            if (page.Results.Count == 0)
                break;
            cursor = page.Results[^1].Id;

            foreach (var delta in await PreviewDeprovisioningPageAsync(pass, page.Results, outcome))
                yield return delta;
        }

        // Pass B: the residue pass, per import rule in ascending id order, skipping a rule whose Object Type keeps its
        // values by policy exactly as the real residue pass does. The run never reaches it while it holds an object back
        // (#2336), so neither does the preview.
        foreach (var importRule in systemSyncRules
                     .Where(rule => rule.Direction == SyncRuleDirection.Import && outcome.HeldBack.Count == 0)
                     .OrderBy(rule => rule.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var objectType = await ResolveImportRuleObjectTypeAsync(importRule, connectedSystemId);
            if (!objectType.RemoveContributedAttributesOnObsoletion)
                continue;

            var residueMvoIds = (await guard.GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(importRule.Id))
                .Where(id => !outcome.Recalled.Contains(id) && !outcome.PendingDeletion.Contains(id) && !outcome.Deleted.Contains(id))
                .ToList();

            foreach (var batch in residueMvoIds.Chunk(batchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var delta in await PreviewResidueBatchAsync(pass, importRule.Id, batch, outcome))
                    yield return delta;
            }
        }

        Log.Information(
            "PreviewSynchronisedDeprovisioningAsync: Connected System {ConnectedSystemId}: {RecalledCount} Metaverse Object(s) would have values recalled, " +
            "{PendingCount} would become eligible for deletion after a grace period, {DeletedCount} immediately.",
            connectedSystemId, outcome.Recalled.Count, outcome.PendingDeletion.Count, outcome.Deleted.Count);
    }

    /// <summary>
    /// One page of the per-object pass, inside its own rolled-back scope. Returns the page's deltas once the scope has
    /// closed.
    /// </summary>
    private async Task<List<PreviewDelta>> PreviewDeprovisioningPageAsync(
        DeprovisioningPreviewPass pass,
        List<ConnectedSystemObject> page,
        DeprovisioningPreviewProgress progress)
    {
        var deltas = new List<PreviewDelta>();
        await using var rollbackScope = await pass.Guard.BeginRollbackOnlyTransactionAsync();
        var previewExportServer = new ExportEvaluationServer(Application, pass.Guard);

        var joinedMvoIds = page.Where(cso => cso.MetaverseObjectId.HasValue).Select(cso => cso.MetaverseObjectId!.Value).Distinct().ToList();
        if (joinedMvoIds.Count > 0)
            await previewExportServer.RefreshExportEvaluationCacheForPageAsync(pass.ExportEvaluationCache, joinedMvoIds);

        // One clone per Metaverse Object for the page, so two of the system's objects joined to the same identity act on
        // the same working copy, as they act on the same instance in the real run.
        var mvoClones = new Dictionary<Guid, MetaverseObject>();

        // The run's pre-flight answers for this page, which re-election then reads, as the run's do.
        var survivorScopeAnswers = new Dictionary<(Guid CsoId, int SyncRuleId), bool>();

        foreach (var original in page)
        {
            var cso = ObsoletionPreviewClone.Of(original, metaverseObject: null, mvoClones);
            cso.Status = ConnectedSystemObjectStatus.Obsolete;
            var mvo = cso.MetaverseObject;

            // Named as the administrator knows it today, from the untouched original: applying the recall recomputes the
            // clone's name from what remains, so an object whose name this deletion clears would otherwise be shown by id
            // on exactly the rows that matter most.
            var objectName = original.MetaverseObject?.NameOrId ?? mvo?.NameOrId;

            // The run's own pre-flight (#2336), on the untouched original and through the guard: an object it holds back is
            // errored and left as it was, so nothing else is proposed for it.
            if (await DescribeUndecidableScopeAsync(original, pass.FallibleImportRules, pass.FallibleExportRules, survivorScopeAnswers,
                    pass.Guard, pass.ExportEvaluationCache.Connections) is { } undecidableBeforehand)
            {
                progress.HeldBack.Add(original.Id);
                if (mvo != null && objectName != null)
                    deltas.Add(WouldFailForUndecidableScope(mvo, objectName, undecidableBeforehand.Message, original.Id, pass.ConnectedSystemId));
                continue;
            }

            var result = await ConnectedSystemObjectObsoletionService.ProcessObsoleteConnectedSystemObjectAsync(
                cso,
                pass.SystemSyncRules,
                pass.RecallScope,
                pass.PriorityContext,
                pass.RemainingImportSourceEvaluator,
                pass.SyncEngine,
                pass.Guard,
                ContributorReElectionService.AnsweringFrom(survivorScopeAnswers,
                    (survivor, rule) => Application.ScopingEvaluation.IsCsoInScopeForImportRule(survivor, rule)),
                pass.SurvivorObjectTypes,
                pass.ExpressionEvaluator,
                () => new ActivityRunProfileExecutionItem(),
                ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None,
                (target, disconnectingSystemId, remaining) => Task.FromResult(EvaluateDeletionAtEndState(pass, target, disconnectingSystemId, remaining)),
                recordPreRecallAttributeSnapshot: _ => { },
                leaveSurvivorsAsFound: true);

            // Held back by the core's own survivor-scope pre-flight, as the run would be.
            var undecidable = result.UndecidableSurvivorScope;
            if (undecidable != null)
                progress.HeldBack.Add(original.Id);

            // As the run does after the core: the identity no longer holds this system's object, so the system's own account is
            // forgotten and the connection dropped from the connection criteria's answers (#3255).
            if (undecidable == null && result.DisconnectedMetaverseObjectId is { } disconnectedMetaverseObjectId)
            {
                ForgetDeletedSystemAccounts(pass.ExportEvaluationCache, [disconnectedMetaverseObjectId], pass.ConnectedSystemId);
                await previewExportServer.RecordJoinChangeInCacheAsync(pass.ExportEvaluationCache, disconnectedMetaverseObjectId, original.TypeId, joined: false);
            }

            if (mvo == null || objectName == null)
                continue;

            if (undecidable != null)
            {
                deltas.Add(WouldFailForUndecidableScope(mvo, objectName, undecidable.Message, original.Id, pass.ConnectedSystemId));
                continue;
            }

            if (result.MvoDeletionDecision is { Fate: not MvoDeletionFate.NotDeleted } decision && progress.EligibilityReported.Add(mvo.Id))
            {
                deltas.Add(new PreviewDelta(
                    ActivityRunProfileExecutionItemSyncOutcomeType.WouldBecomeDeletionEligible,
                    ObjectDisplayName: objectName,
                    ObjectTypeName: mvo.Type?.Name,
                    MetaverseObjectTypeId: mvo.Type?.Id,
                    MetaverseObjectId: mvo.Id,
                    AttributeName: PreviewDeletionEligibilityEvaluator.DeletionEligibilityAttributeName,
                    OldValue: PreviewDeletionEligibilityEvaluator.NotDeletionEligible,
                    NewValue: PreviewDeletionEligibilityEvaluator.DescribeDeletionOutcome(decision)));

                if (decision.Fate == MvoDeletionFate.DeletedImmediately)
                {
                    progress.Deleted.Add(mvo.Id);
                    deltas.AddRange(await PreviewDeletionCascadeAsync(pass, mvo, objectName));
                }
                else
                {
                    progress.PendingDeletion.Add(mvo.Id);
                }
            }

            if (result.MvoAttributeChange is { } change)
            {
                progress.Recalled.Add(mvo.Id);
                deltas.AddRange(ClassifyRecall(mvo, objectName, change.Additions, change.Removals));
            }
            else if (original.Type is { RemoveContributedAttributesOnObsoletion: false } && result.MvoDeletionDecision?.Fate != MvoDeletionFate.DeletedImmediately)
            {
                // Kept by the Object Type's policy, not by accident: say so, once per object, so "nothing was cleared"
                // does not read as "nothing was contributed".
                var keptCount = mvo.AttributeValues.Count(av => av.ContributedBySystemId == pass.ConnectedSystemId && !av.NullValue);
                if (keptCount > 0)
                {
                    deltas.Add(new PreviewDelta(
                        ActivityRunProfileExecutionItemSyncOutcomeType.WouldRetainContributedValues,
                        ObjectDisplayName: objectName,
                        ObjectTypeName: mvo.Type?.Name,
                        MetaverseObjectTypeId: mvo.Type?.Id,
                        MetaverseObjectId: mvo.Id,
                        NewValue: keptCount == 1 ? "1 value kept" : $"{keptCount} values kept"));
                }
            }

            // The question the run asks the export rules: the values the recall changed, or only the scope question where it changed
            // none and a lost connection can move a connection-scoped rule.
            var exportEvaluationQuestion = result.ExportEvaluation;
            if (exportEvaluationQuestion == null && result.DisconnectedMetaverseObjectId != null &&
                result.MvoDeletionDecision?.Fate != MvoDeletionFate.DeletedImmediately &&
                pass.ExportEvaluationCache.ConnectionCriteriaObjectTypeIds.Contains(original.TypeId))
            {
                exportEvaluationQuestion = (mvo, [], []);
            }

            if (exportEvaluationQuestion is { } exportEvaluation)
            {
                var outbound = await previewExportServer.EvaluateOutboundPreviewForMaterialisedMvosAsync(
                    [exportEvaluation.Mvo], pass.ExportEvaluationCache, (exportEvaluation.ChangedAttributes, exportEvaluation.RemovedAttributes),
                    recallEvaluatesScopeChange: true);
                var outboundDeltas = ClassifyOutbound(pass, exportEvaluation.Mvo, objectName, outbound).ToList();
                deltas.AddRange(outboundDeltas);
                if (await PreviewLastConnectorDisconnectAsync(pass, exportEvaluation.Mvo, objectName, outboundDeltas, progress) is { } eligibility)
                    deltas.Add(eligibility);
            }
        }

        return deltas;
    }

    /// <summary>
    /// One batch of the residue pass for one import rule, inside its own rolled-back scope: mirrors
    /// <see cref="RecallSyncRuleContributedValuesAsync"/> (no preservation gate), on clones. For a deleted Connected System,
    /// objects pending deletion are left alone and the system's own accounts are forgotten; for a deleted Synchronisation
    /// Rule (<see cref="PreviewSyncRuleDeletionAsync"/>) neither applies, as the real recall does neither.
    /// </summary>
    private async Task<List<PreviewDelta>> PreviewResidueBatchAsync(DeprovisioningPreviewPass pass, int syncRuleId, Guid[] batch,
        DeprovisioningPreviewProgress progress)
    {
        var deltas = new List<PreviewDelta>();
        await using var rollbackScope = await pass.Guard.BeginRollbackOnlyTransactionAsync();
        var previewExportServer = new ExportEvaluationServer(Application, pass.Guard);

        var metaverseObjects = await pass.Guard.GetMetaverseObjectsByIdsNoTrackingAsync(batch);
        await previewExportServer.RefreshExportEvaluationCacheForPageAsync(pass.ExportEvaluationCache, batch);
        if (pass.ForgetsDeletedSystemAccounts)
            ForgetDeletedSystemAccounts(pass.ExportEvaluationCache, batch, pass.ConnectedSystemId);

        foreach (var original in metaverseObjects.Where(mvo => !pass.SkipsMetaverseObjectsPendingDeletion || mvo.LastConnectorDisconnectedDate == null))
        {
            var mvo = ObsoletionPreviewClone.Of(original);
            var objectName = original.NameOrId;
            var recalledValues = mvo.AttributeValues.Where(av => av.ContributedBySyncRuleId == syncRuleId && ContributedValueRecall.IsRecallable(av)).ToList();
            if (recalledValues.Count == 0)
                continue;

            // The recall's survivor-scope pre-flight (#2336), as RecallSyncRuleContributedValuesAsync runs it.
            var survivorScopeAnswers = new Dictionary<(Guid CsoId, int SyncRuleId), bool>();
            bool IsSurvivorInScope(ConnectedSystemObject survivor, SyncRule rule) => Application.ScopingEvaluation.IsCsoInScopeForImportRule(survivor, rule);
            if (await ContributorReElectionService.FindUndecidableSurvivorScopeAsync(
                    mvo, recalledValues, pass.RecallScope, pass.PriorityContext, pass.Guard, IsSurvivorInScope, survivorScopeAnswers) is { } undecidable)
            {
                deltas.Add(WouldFailForUndecidableScope(mvo, objectName, undecidable.Message, connectedSystemObjectId: null, connectedSystemId: null));
                continue;
            }

            mvo.PendingAttributeValueRemovals.AddRange(recalledValues);
            await ContributorReElectionService.ReElectSurvivingContributorsAsync(
                mvo, recalledValues, pass.RecallScope, pass.PriorityContext, pass.SyncEngine, pass.Guard,
                ContributorReElectionService.AnsweringFrom(survivorScopeAnswers, IsSurvivorInScope),
                pass.SurvivorObjectTypes, pass.ExpressionEvaluator, leaveSurvivorsAsFound: true);

            var additions = mvo.PendingAttributeValueAdditions.ToList();
            var removals = mvo.PendingAttributeValueRemovals.ToList();
            var changedAttributes = additions.Concat(removals).ToList();
            pass.SyncEngine.ApplyPendingAttributeChanges(mvo);

            deltas.AddRange(ClassifyRecall(mvo, objectName, additions, removals));

            var outbound = await previewExportServer.EvaluateOutboundPreviewForMaterialisedMvosAsync(
                [mvo], pass.ExportEvaluationCache, (changedAttributes, removals.ToHashSet()), recallEvaluatesScopeChange: true);
            var outboundDeltas = ClassifyOutbound(pass, mvo, objectName, outbound).ToList();
            deltas.AddRange(outboundDeltas);
            if (await PreviewLastConnectorDisconnectAsync(pass, mvo, objectName, outboundDeltas, progress) is { } eligibility)
                deltas.Add(eligibility);
        }

        return deltas;
    }

    /// <summary>
    /// A scope exit whose Deprovisioning Action is Disconnect breaks the target object's join, and where that leaves the
    /// Metaverse Object with no connector at all, synchronisation marks it as having lost its last one
    /// (<c>ExportEvaluationServer.HandleOutboundDeprovisioningAsync</c>), which housekeeping then deletes under the
    /// type's grace period. Asked of the engine's own rule (<see cref="ISyncEngine.ShouldMarkLastConnectorDisconnected"/>)
    /// against the end state: none of the deleted system's objects, and none of the disconnected targets.
    /// </summary>
    private async Task<PreviewDelta?> PreviewLastConnectorDisconnectAsync(
        DeprovisioningPreviewPass pass, MetaverseObject mvo, string objectName, IReadOnlyCollection<PreviewDelta> outboundDeltas,
        DeprovisioningPreviewProgress progress)
    {
        var disconnectedSystemIds = outboundDeltas
            .Where(delta => delta.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject && delta.ConnectedSystemId.HasValue)
            .Select(delta => delta.ConnectedSystemId!.Value)
            .ToList();
        if (disconnectedSystemIds.Count == 0 || progress.EligibilityReported.Contains(mvo.Id))
            return null;

        var remaining = (await pass.Guard.GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(mvo.Id))
            .Where(id => id != pass.ConnectedSystemId)
            .ToList();
        foreach (var disconnectedSystemId in disconnectedSystemIds)
            remaining.Remove(disconnectedSystemId);
        if (remaining.Count > 0)
            return null;

        // A probe carrying no connectors, so the engine is asked the question it asks itself after the removal.
        if (!pass.SyncEngine.ShouldMarkLastConnectorDisconnected(new MetaverseObject { Origin = mvo.Origin, Type = mvo.Type }, remainingConnectorCount: 0))
            return null;

        progress.EligibilityReported.Add(mvo.Id);
        progress.PendingDeletion.Add(mvo.Id);
        var gracePeriod = mvo.Type?.DeletionGracePeriod;
        var decision = gracePeriod is { } grace && grace > TimeSpan.Zero
            ? new MvoDeletionDecision { Fate = MvoDeletionFate.DeletionScheduled, GracePeriod = grace }
            : new MvoDeletionDecision { Fate = MvoDeletionFate.DeletedImmediately };

        return new PreviewDelta(
            ActivityRunProfileExecutionItemSyncOutcomeType.WouldBecomeDeletionEligible,
            ObjectDisplayName: objectName,
            ObjectTypeName: mvo.Type?.Name,
            MetaverseObjectTypeId: mvo.Type?.Id,
            MetaverseObjectId: mvo.Id,
            AttributeName: PreviewDeletionEligibilityEvaluator.DeletionEligibilityAttributeName,
            OldValue: PreviewDeletionEligibilityEvaluator.NotDeletionEligible,
            NewValue: PreviewDeletionEligibilityEvaluator.DescribeDeletionOutcome(decision));
    }

    /// <summary>
    /// The evaluate-only deletion-rule delegate: the engine's verdict on the state the deletion leaves behind, with none
    /// of the system's objects remaining a connector, and nothing marked.
    /// </summary>
    private static (MvoDeletionDecision Decision, string? PolicySnapshotJson) EvaluateDeletionAtEndState(
        DeprovisioningPreviewPass pass, MetaverseObject mvo, int disconnectingSystemId, IReadOnlyCollection<int> remainingConnectedSystemIds)
    {
        var remainingAtEndState = remainingConnectedSystemIds.Where(id => id != pass.ConnectedSystemId).ToList();
        return (pass.SyncEngine.EvaluateMvoDeletionRule(mvo, disconnectingSystemId, remainingAtEndState, pass.ConnectedSystemName), null);
    }

    /// <summary>
    /// What an immediate deletion does downstream: each of the object's remaining Connected System Objects in other systems
    /// is deprovisioned, disconnected, or has its never-exported provisioning cancelled, by the engine's own decision
    /// (<c>ExportEvaluationServer.EvaluateMvoDeletionsAsync</c> acts on the same verdicts).
    /// </summary>
    private async Task<List<PreviewDelta>> PreviewDeletionCascadeAsync(DeprovisioningPreviewPass pass, MetaverseObject mvo, string objectName)
    {
        var deltas = new List<PreviewDelta>();
        var joined = (await pass.Guard.GetConnectedSystemObjectsForMvoDeletionAsync([mvo.Id])).GetValueOrDefault(mvo.Id) ?? [];
        var downstream = joined.Where(cso => cso.ConnectedSystemId != pass.ConnectedSystemId).ToList();
        if (downstream.Count == 0)
            return deltas;

        var pendingProvisioningIds = downstream.Where(cso => cso.Status == ConnectedSystemObjectStatus.PendingProvisioning).Select(cso => cso.Id).ToList();
        var existingPendingExports = pendingProvisioningIds.Count > 0
            ? await pass.Guard.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(pendingProvisioningIds)
            : [];

        // The export rules recorded as covering each downstream object (#3170), in one read for the Metaverse Object's objects:
        // where no export rule manages an object, only a rule that has covered it decides its fate.
        var coverageByCsoId = await pass.Guard.GetExportRuleCoveragesAsync([.. downstream.Select(cso => cso.Id)]);

        foreach (var cso in downstream)
        {
            var transition = pass.SyncEngine.IsProvisioningNeverExported(cso, existingPendingExports.GetValueOrDefault(cso.Id))
                ? ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled
                : DeletionCascadeExportTransition(pass, cso, mvo, coverageByCsoId.TryGetValue(cso.Id, out var coveringRuleIds) ? coveringRuleIds : []);

            deltas.Add(new PreviewDelta(transition,
                ObjectDisplayName: objectName,
                ObjectTypeName: mvo.Type?.Name,
                MetaverseObjectTypeId: mvo.Type?.Id,
                MetaverseObjectId: mvo.Id,
                ConnectedSystemObjectId: cso.Id,
                ConnectedSystemId: cso.ConnectedSystemId));
        }

        return deltas;
    }

    /// <summary>
    /// What deleting the Metaverse Object does to one of its exported Connected System Objects, per the engine's own
    /// decision: a delete export, or a disconnection that leaves the object where it is.
    /// </summary>
    private static ActivityRunProfileExecutionItemSyncOutcomeType DeletionCascadeExportTransition(
        DeprovisioningPreviewPass pass, ConnectedSystemObject cso, MetaverseObject mvo, IReadOnlyCollection<int> coveringRuleIds)
    {
        var decision = pass.SyncEngine.DecideMvoDeletionExport(cso, mvo.Type?.Id, pass.ExportEvaluationCache.ExportRulesByMvoTypeId,
            existingPendingExport: null, coveringRuleIds);
        if (!decision.ShouldStageDeprovisioningExport)
            return ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject;
        return decision.ExportChangeType == PendingExportChangeType.Disable
            ? ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDisableExport
            : ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport;
    }

    /// <summary>
    /// Classifies a recall's change to one Metaverse Object, attribute by attribute: cleared when nothing replaces the
    /// withdrawn value; taken over, with or without a change of value, when a surviving contributor does; withdrawn when
    /// other values of a multi-valued attribute remain.
    /// </summary>
    private static IEnumerable<PreviewDelta> ClassifyRecall(MetaverseObject mvo, string objectName,
        IReadOnlyCollection<MetaverseObjectAttributeValue> additions, IReadOnlyCollection<MetaverseObjectAttributeValue> removals)
    {
        var clearedAttributeIds = ContributorReElectionService.GetClearedAttributeIds(mvo, additions, removals);

        foreach (var attributeId in removals.Select(av => av.AttributeId).Concat(additions.Select(av => av.AttributeId)).Distinct())
        {
            var removed = removals.Where(av => av.AttributeId == attributeId).ToList();
            var added = additions.Where(av => av.AttributeId == attributeId).ToList();
            var attributeName = removed.Concat(added).Select(av => av.Attribute?.Name).FirstOrDefault(name => name != null)
                ?? $"attribute {attributeId}";
            var oldValue = PreviewValueRenderer.Join(removed.Select(PreviewValueRenderer.Render));
            var newValue = PreviewValueRenderer.Join(added.Select(PreviewValueRenderer.Render));

            // Only a takeover names a Connected System: the surviving contributor the value now comes from. A cleared or
            // withdrawn value happens on the Metaverse Object, and naming the deleted system on it would group and label
            // Metaverse Objects as though they lived in the system being deleted.
            ActivityRunProfileExecutionItemSyncOutcomeType transition;
            int? connectedSystemId = null;
            if (clearedAttributeIds.Contains(attributeId))
            {
                transition = ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor;
                newValue = null;
            }
            else if (added.Count > 0)
            {
                transition = oldValue == newValue
                    ? ActivityRunProfileExecutionItemSyncOutcomeType.WouldTakeOverSameValue
                    : ActivityRunProfileExecutionItemSyncOutcomeType.WouldTakeOverContributedValue;
                connectedSystemId = added.Select(av => av.ContributedBySystemId).FirstOrDefault(id => id.HasValue);
            }
            else
            {
                transition = ActivityRunProfileExecutionItemSyncOutcomeType.WouldWithdrawContributedValues;
                newValue = null;
            }

            yield return new PreviewDelta(transition,
                ObjectDisplayName: objectName,
                ObjectTypeName: mvo.Type?.Name,
                MetaverseObjectTypeId: mvo.Type?.Id,
                MetaverseObjectId: mvo.Id,
                ConnectedSystemId: connectedSystemId,
                AttributeName: attributeName,
                OldValue: oldValue,
                NewValue: newValue);
        }
    }

    /// <summary>
    /// Classifies the outbound decisions for one recalled object: a corrective update per exported attribute, a
    /// withdrawal per attribute whose queued change the target no longer needs, and the deprovisioning for each export
    /// rule the object leaves, named per the rule's Deprovisioning Action. Anything targeting the system being deleted is
    /// left out; it goes with the system.
    /// </summary>
    private static IEnumerable<PreviewDelta> ClassifyOutbound(DeprovisioningPreviewPass pass, MetaverseObject mvo, string objectName,
        OutboundPreviewResult outbound)
    {
        foreach (var entry in outbound.Entries.Where(entry => entry.ConnectedSystemId != pass.ConnectedSystemId))
        {
            // Changes queued on the target's Pending Export that the deletion would withdraw, because the target already
            // holds the values (#2011), by attribute as the Full Synchronisation preview states them: what was queued
            // against what the target keeps. Independent of whether anything new is staged. A kept join (#3170) withdraws the
            // departing rule's queued changes too, since it exports nothing.
            if (entry is { Kind: OutboundPreviewEntryKind.Staging or OutboundPreviewEntryKind.JoinKept, ExistingTargetCsoId: { } withdrawnFromCsoId })
            {
                foreach (var withdrawnForAttribute in entry.WithdrawnChanges.GroupBy(change => change.AttributeId))
                {
                    var attributeName = withdrawnForAttribute.Select(change => change.Attribute?.Name).FirstOrDefault(name => name != null)
                        ?? $"attribute {withdrawnForAttribute.Key}";
                    var kept = pass.ExportEvaluationCache.CsoAttributeValues[(withdrawnFromCsoId, withdrawnForAttribute.Key)]
                        .Select(value => value.ToStringNoName());

                    yield return OutboundDelta(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn, mvo, objectName, entry,
                        withdrawnFromCsoId, attributeName, PreviewValueRenderer.Join(withdrawnForAttribute.Select(PreviewValueRenderer.Render)),
                        PreviewValueRenderer.Join(kept));
                }
            }

            switch (entry.Kind)
            {
                case OutboundPreviewEntryKind.Staging when entry.ExistingTargetCsoId.HasValue && entry.AttributeChanges.Count > 0:
                    foreach (var changesForAttribute in entry.AttributeChanges.GroupBy(change => change.AttributeId))
                    {
                        var targetCsoId = entry.ExistingTargetCsoId.Value;
                        var attributeName = changesForAttribute.Select(change => change.Attribute?.Name).FirstOrDefault(name => name != null)
                            ?? $"attribute {changesForAttribute.Key}";
                        var current = pass.ExportEvaluationCache.CsoAttributeValues[(targetCsoId, changesForAttribute.Key)]
                            .Select(value => value.ToStringNoName());

                        yield return OutboundDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport, mvo, objectName, entry, targetCsoId,
                            attributeName, PreviewValueRenderer.Join(current), PreviewValueRenderer.Join(changesForAttribute.Select(PreviewValueRenderer.Render)));
                    }
                    break;

                case OutboundPreviewEntryKind.Deprovisioning when entry.DeprovisioningDecision?.Action == OutOfScopeDeprovisioningAction.StageDeprovisioningExport:
                    yield return OutboundDelta(entry.DeprovisioningDecision.Value.ExportChangeType == PendingExportChangeType.Disable
                            ? ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDisableExport
                            : ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport,
                        mvo, objectName, entry, entry.ExistingTargetCsoId);
                    break;

                case OutboundPreviewEntryKind.Deprovisioning when entry.DeprovisioningDecision?.Action == OutOfScopeDeprovisioningAction.Disconnect:
                    yield return OutboundDelta(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject, mvo, objectName, entry, entry.ExistingTargetCsoId);
                    break;

                // A join an import rule holds is left in place and nothing is exported (#3170); the run records the kept join on
                // the object beside the withdrawn changes above, naming the account, so the preview states it too (#3191).
                case OutboundPreviewEntryKind.JoinKept when entry.JoinKept is { } joinKept:
                    yield return OutboundDelta(ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept, mvo, objectName, entry, joinKept.ConnectedSystemObjectId);
                    break;

                case OutboundPreviewEntryKind.ProvisioningCancelled:
                    yield return OutboundDelta(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled, mvo, objectName, entry, entry.ExistingTargetCsoId);
                    break;
            }
        }

        // The accounts another export rule would take over as the identity leaves the rule managing them, and the values a rule
        // set to Recall its values would clear from an account it stops covering: what the run records beside what it stages (#3255).
        foreach (var handOver in outbound.HandOvers.Where(handOver => handOver.ConnectedSystemId != pass.ConnectedSystemId))
        {
            yield return new PreviewDelta(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule,
                ObjectDisplayName: objectName,
                ObjectTypeName: mvo.Type?.Name,
                MetaverseObjectTypeId: mvo.Type?.Id,
                MetaverseObjectId: mvo.Id,
                ConnectedSystemObjectId: handOver.ConnectedSystemObjectId,
                ConnectedSystemId: handOver.ConnectedSystemId,
                OldValue: handOver.DepartedSyncRuleName,
                NewValue: handOver.CoveringSyncRuleName,
                SyncRuleId: handOver.CoveringSyncRuleId,
                SyncRuleName: handOver.CoveringSyncRuleName);
        }

        foreach (var recall in outbound.Recalls.Where(recall => recall.ConnectedSystemId != pass.ConnectedSystemId))
        {
            yield return new PreviewDelta(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
                ObjectDisplayName: objectName,
                ObjectTypeName: mvo.Type?.Name,
                MetaverseObjectTypeId: mvo.Type?.Id,
                MetaverseObjectId: mvo.Id,
                ConnectedSystemObjectId: recall.ConnectedSystemObjectId,
                ConnectedSystemId: recall.ConnectedSystemId,
                OldValue: recall.SyncRuleName,
                NewValue: string.Join(", ", recall.AttributeNames));
        }
    }

    private static PreviewDelta OutboundDelta(ActivityRunProfileExecutionItemSyncOutcomeType transition, MetaverseObject mvo, string objectName,
        OutboundPreviewEntry entry, Guid? targetCsoId, string? attributeName = null, string? oldValue = null, string? newValue = null) =>
        new(transition,
            ObjectDisplayName: objectName,
            ObjectTypeName: mvo.Type?.Name,
            MetaverseObjectTypeId: mvo.Type?.Id,
            MetaverseObjectId: mvo.Id,
            ConnectedSystemObjectId: targetCsoId,
            ConnectedSystemId: entry.ConnectedSystemId,
            AttributeName: attributeName,
            OldValue: oldValue,
            NewValue: newValue);

    /// <summary>
    /// The shared, read-only inputs every page of one deprovisioning preview evaluates against; the preview's twin of the
    /// support set <see cref="ExecuteSynchronisedDeprovisioningAsync"/> builds. A private record in the
    /// <see cref="SyncPreviewServer"/> context-record style, because it carries Application services.
    /// </summary>
    private sealed record DeprovisioningPreviewPass(
        int ConnectedSystemId,
        string ConnectedSystemName,
        ReadOnlySyncRepositoryGuard Guard,
        List<SyncRule> SystemSyncRules,
        AttributePriorityContext PriorityContext,
        SyncEngine SyncEngine,
        DynamicExpressoEvaluator ExpressionEvaluator,
        ContributorRecallScope RecallScope,
        RemainingImportSourceEvaluator RemainingImportSourceEvaluator,
        List<ConnectedSystemObjectType> SurvivorObjectTypes,
        ExportEvaluationCache ExportEvaluationCache,
        List<SyncRule> FallibleImportRules,
        List<SyncRule> FallibleExportRules,
        bool ForgetsDeletedSystemAccounts = true,
        bool SkipsMetaverseObjectsPendingDeletion = true);

    /// <summary>
    /// The delta for an object the run would hold back because a scope it depends on cannot be decided (#2250, #2336): the
    /// run records a ScopingCriterionFailed error for it and changes nothing, so the preview reports it as one that would
    /// fail, with the reason.
    /// </summary>
    private static PreviewDelta WouldFailForUndecidableScope(MetaverseObject mvo, string objectName, string undecidable,
        Guid? connectedSystemObjectId, int? connectedSystemId) =>
        new(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail,
            ObjectDisplayName: objectName,
            ObjectTypeName: mvo.Type?.Name,
            MetaverseObjectTypeId: mvo.Type?.Id,
            MetaverseObjectId: mvo.Id,
            ConnectedSystemObjectId: connectedSystemObjectId,
            ConnectedSystemId: connectedSystemId,
            AttributeName: PreviewScopeAnswer.AttributeName,
            NewValue: new PreviewScopeAnswer(false, undecidable).Describe());

    /// <summary>
    /// What the per-object pass decided per Metaverse Object, kept as ids only so a preview of a large system holds no
    /// object graphs between pages.
    /// </summary>
    private sealed class DeprovisioningPreviewProgress
    {
        /// <summary>Objects whose values the per-object pass recalls; the residue pass finds nothing left on them.</summary>
        public HashSet<Guid> Recalled { get; } = [];

        /// <summary>Objects the deletion would mark for deletion after a grace period; their values are frozen.</summary>
        public HashSet<Guid> PendingDeletion { get; } = [];

        /// <summary>Objects the deletion would delete immediately.</summary>
        public HashSet<Guid> Deleted { get; } = [];

        /// <summary>Objects already reported as becoming eligible for deletion, so none is reported twice.</summary>
        public HashSet<Guid> EligibilityReported { get; } = [];

        /// <summary>
        /// Connected System Objects the run would hold back, because a surviving contributor's scope cannot be decided
        /// (#2336). The run stops before its residue pass when any is held back, so the preview does too.
        /// </summary>
        public HashSet<Guid> HeldBack { get; } = [];
    }
}
