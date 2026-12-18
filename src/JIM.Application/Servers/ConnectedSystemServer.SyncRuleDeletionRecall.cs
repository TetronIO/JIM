// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Resources;
using JIM.Application.Localisation;
using JIM.Application.Expressions;
using JIM.Application.Services;
using JIM.Application.Utilities;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// The executor for a queued <see cref="DeleteSyncRuleWorkerTask"/> (#1537): withdraws the Synchronisation
/// Rule's contributed Metaverse attribute values by provenance, re-electing surviving contributors and
/// staging Pending Exports through the normal model, then deletes the rule via the ordinary delete path as
/// its final step. See <see cref="ExecuteSyncRuleDeletionRecallAsync"/>.
/// </summary>
public partial class ConnectedSystemServer
{
    /// <summary>
    /// Executes a queued Synchronisation Rule deletion recall (#1537), on the worker: selects every Metaverse
    /// Object holding values the rule contributed (by provenance, which is why this runs BEFORE the deletion
    /// severs it), and per object stages the values for removal, re-elects any surviving contributor (the
    /// attribute is handed over rather than blanked), stages resulting Pending Exports for mapped target
    /// systems, and records one Run Profile Execution Item. Work is batched with progress reported on the
    /// task's Activity; the FINAL step deletes the rule via the existing delete path (configuration snapshot,
    /// priority reconciliation) as a child Activity.
    /// <para>
    /// Failure mode is fast and hard: an exception propagates to the worker's dispatch boundary (which fails
    /// the Activity), the rule survives, still disabled with its deletion-in-progress reason, completed
    /// objects are consistent, and the deletion can be retried.
    /// </para>
    /// <para>
    /// An object whose surviving contributor's scope cannot be decided is left as it was, with an error, and the
    /// others are recalled (#2336); the rule is then not deleted, and the run fails with
    /// <see cref="SyncRuleDeletionIncompleteException"/> so the deletion can be retried once the cause is corrected.
    /// </para>
    /// </summary>
    /// <param name="task">The queued task, carrying the Synchronisation Rule id and the Activity to report to.</param>
    public async Task<SyncRuleDeletionRecallResult> ExecuteSyncRuleDeletionRecallAsync(DeleteSyncRuleWorkerTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.Activity == null)
            throw new InvalidDataException("ExecuteSyncRuleDeletionRecallAsync: the task must carry the Activity it was queued under.");

        var result = new SyncRuleDeletionRecallResult();
        var activity = task.Activity;

        // The rule must still exist: it was disabled, not deleted, when the task queued. Its full graph is
        // needed for the final delete's configuration snapshot.
        var syncRule = await GetSyncRuleAsync(task.SyncRuleId)
            ?? throw new InvalidDataException($"ExecuteSyncRuleDeletionRecallAsync: Synchronisation Rule {task.SyncRuleId} no longer exists; nothing to recall or delete.");

        var exportRecall = task.RecallContributedValues && syncRule.Direction == SyncRuleDirection.Export;
        if (exportRecall)
        {
            // An export rule wrote to the accounts it covers rather than to the Metaverse (#2826): what it wrote is cleared
            // from each, except what another covering rule still writes.
            result = await RecallExportRuleValuesAsync(syncRule, syncRule, activity, nameof(JIM.Models.Resources.SyncMessages.ExportRuleValuesRecalledOnDeletion));
        }
        else if (task.RecallContributedValues)
        {
            // The recall support set: the priority contributor cache is built from every Synchronisation Rule
            // (the deleted rule is disabled, so it is dormant in the cache and cannot be re-elected), the
            // export cache drives Pending Export staging, and the scope tells the re-election core that only
            // the deleted rule's own contribution is ineligible (other rules of the same system are
            // legitimate survivors here, unlike the obsoletion path).
            var allSyncRules = await Application.SyncRepo.GetAllSyncRulesAsync();
            var priorityContext = BuildRecallPriorityContext(allSyncRules);
            var syncEngine = new SyncEngine();
            var expressionEvaluator = new DynamicExpressoEvaluator();
            var exportEvaluationCache = await Application.ExportEvaluation.BuildExportEvaluationCacheAsync(allSyncRules);
            var recallScope = ContributorRecallScope.ForDeletedSyncRule(task.SyncRuleId);

            // Derived-input marks (#1750 Phase 4) come from the rule set as it stands once the deletion completes: the
            // deleted rule's own derived mappings go with it, so they must not count as hosting flows, whatever its
            // Enabled state (it is disabled at queue time, but the marking must not depend on that).
            var derivedInputMarks = CreateDerivedInputMarkBatch(
                allSyncRules.Where(rule => rule.Id != task.SyncRuleId), "Synchronisation Rule deletion recall");

            var affectedMvoIds = await Application.SyncRepo.GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(task.SyncRuleId);
            activity.ObjectsToProcess = affectedMvoIds.Count;
            activity.ObjectsProcessed = 0;
            await Application.Repository.Activity.UpdateActivityAsync(activity);

            result = await RecallSyncRuleContributedValuesAsync(
                task.SyncRuleId,
                recallScope,
                priorityContext,
                syncEngine,
                expressionEvaluator,
                exportEvaluationCache,
                activity,
                derivedInputMarks,
                reElectedDetailMessage: $"Synchronisation Rule '{syncRule.Name}' is being deleted; a surviving contributor was re-elected for the recalled attribute value(s).",
                clearedDetailMessage: $"Synchronisation Rule '{syncRule.Name}' is being deleted; the recalled attribute value(s) had no remaining contributor and were cleared.",
                trackActivityProgress: true);
            derivedInputMarks.LogSummary();

            // An object held back still carries values with this rule's provenance, which deleting the rule would sever
            // (stranding them with nothing to recall them by). The rule stays, disabled, and the run fails with the
            // reason; every other object's recall is persisted. Deleting the rule again finishes the held-back objects.
            if (result.MetaverseObjectsHeldBack > 0)
            {
                Log.Warning("ExecuteSyncRuleDeletionRecallAsync: Synchronisation Rule {SyncRuleId}: {HeldBack} Metaverse Object(s) held back, " +
                            "{Processed} processed; the rule is not deleted.",
                    task.SyncRuleId, result.MetaverseObjectsHeldBack, result.MetaverseObjectsProcessed);
                throw new SyncRuleDeletionIncompleteException(syncRule.Name, result.MetaverseObjectsHeldBack);
            }
        }

        // An export rule's managed Connected System Objects another provisioning export rule covers go to it, under Recall as under
        // Keep (#3293), after the recall (which counts the covering rule's coverage as it stood, so what it writes is kept) and before the
        // deletion (which clears every join's rule).
        if (syncRule.Direction == SyncRuleDirection.Export)
            result.AccountsHandedToAnotherExportRule = await HandOverDepartingExportRuleObjectsAsync(syncRule, activity);

        // FINAL step: delete the rule via the existing delete path (configuration snapshot, priority
        // reconciliation), as a child Activity of the recall so the history reads as one action. Any change
        // reason was recorded on the task's Activity at queue time. The initiator triad survives principal
        // deletion; a task queued without one (internal callers) is attributed to the system.
        var deleteActivity = new Activity
        {
            TargetName = syncRule.Name,
            TargetContext = syncRule.ConnectedSystem?.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            TargetOperationType = ActivityTargetOperationType.Delete,
            // The Connected System id is what keeps a rule deletion attributable once the rule itself is gone.
            ConnectedSystemId = syncRule.ConnectedSystemId,
            ParentActivityId = activity.Id
        };
        var initiatorType = task.InitiatedByType == ActivityInitiatorType.NotSet
            ? ActivityInitiatorType.System
            : task.InitiatedByType;
        await Application.Activities.CreateActivityWithTriadAsync(deleteActivity, initiatorType, task.InitiatedById, task.InitiatedByName);
        await DeleteSyncRuleCoreAsync(syncRule, deleteActivity, changeReason: null);

        // Complete the task's Activity with summary statistics (the worker's dispatch boundary owns the
        // completion call itself, exactly as it does for the other queued task types).
        activity.MessageDetail = exportRecall
            ? ActivityMessage.Create(nameof(ActivityMessages.ExportRuleDeletionRecalledWithHandOver), result.AttributesCleared, result.MetaverseObjectsProcessed,
                result.ManagedConnectedSystemObjectsRecalled, result.PendingExportsStaged, result.AccountsHandedToAnotherExportRule)
            : ActivityMessage.Create(nameof(ActivityMessages.SyncRuleDeletionRecalledWithScopeExits), result.ValuesRecalled, result.MetaverseObjectsProcessed, result.AttributesReElected, result.AttributesCleared, result.PendingExportsStaged,
                result.ExportRuleValuesRecalled, result.AccountsHandedToAnotherExportRule);

        Log.Information(
            "ExecuteSyncRuleDeletionRecallAsync: Synchronisation Rule {SyncRuleId}: {ObjectCount} Metaverse Object(s) processed, " +
            "{ValueCount} value(s) recalled, {ReElectedCount} attribute(s) re-elected, {ClearedCount} attribute(s) cleared, " +
            "{PendingExportCount} Pending Export(s) staged, {WithdrawnCount} queued Pending Export change(s) withdrawn as already current, " +
            "{ExportRuleRecallCount} export rule recall(s) of values from surviving Connected System Objects, {HandedOverCount} Connected System Object(s) handed to another export rule; rule deleted.",
            task.SyncRuleId, result.MetaverseObjectsProcessed, result.ValuesRecalled, result.AttributesReElected,
            result.AttributesCleared, result.PendingExportsStaged, result.PendingExportChangesWithdrawn,
            result.ExportRuleValuesRecalled, result.AccountsHandedToAnotherExportRule);

        return result;
    }

    /// <summary>
    /// Recalls every Metaverse attribute value the given Synchronisation Rule contributed, selected by
    /// intact provenance, re-electing surviving contributors under the caller's
    /// <see cref="ContributorRecallScope"/> and staging Pending Exports for mapped target systems through
    /// the normal model. Batched, with one Run Profile Execution Item per affected Metaverse Object. Shared
    /// by the rule-deletion recall (#1537) and the Connected System Synchronised Deprovisioning residue pass
    /// (#809), whose scopes and audit wording differ but whose mechanics are one implementation.
    /// </summary>
    /// <param name="syncRuleId">The Synchronisation Rule whose contributed values are recalled (by provenance).</param>
    /// <param name="recallScope">Whose contribution is ineligible for re-election and who may take over.</param>
    /// <param name="priorityContext">The attribute priority contributor cache (#91), built from all Synchronisation Rules.</param>
    /// <param name="syncEngine">The synchronisation decision engine, for the re-election re-flow and change application.</param>
    /// <param name="expressionEvaluator">The evaluator for expression-based mappings in the re-election re-flow.</param>
    /// <param name="exportEvaluationCache">The pre-built export evaluation cache driving Pending Export staging.</param>
    /// <param name="activity">The Activity the per-object results are recorded on.</param>
    /// <param name="derivedInputMarks">Collects the Metaverse-Derived Attribute Flow marks (#1750 Phase 4) for every
    /// object whose attribute values change, flushed once per batch after the batch is persisted.</param>
    /// <param name="reElectedDetailMessage">The outcome wording for values a surviving contributor took over.</param>
    /// <param name="clearedDetailMessage">The outcome wording for values cleared with no remaining contributor.</param>
    /// <param name="trackActivityProgress">Whether to advance the Activity's ObjectsProcessed counter per batch
    /// (true for the #1537 task, whose counters track Metaverse Objects; false for the deprovisioning residue
    /// pass, whose counters track Connected System Objects).</param>
    /// <param name="skipMetaverseObjectsPendingDeletion">Whether to leave Metaverse Objects already marked for
    /// deferred deletion untouched (true for the deprovisioning residue pass: their single-source values were
    /// deliberately frozen for the grace window by the per-object pass, and housekeeping owns their removal).</param>
    /// <param name="affectedMetaverseObjectIds">The candidate Metaverse Object ids, when the caller has
    /// already selected them (the stranded-value sweep's join-absence selector, #1549); null re-selects via
    /// GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync as before.</param>
    /// <param name="remainingImportSourceEvaluator">When supplied AND the scope is not a deliberate
    /// withdrawal, gates each object's recall on the #1570 last-known-state preservation check: an object
    /// with no remaining enabled import source for its type keeps its values instead of being recalled. Null
    /// (the #1537/#809 callers) preserves today's behaviour: the gate is never consulted.</param>
    /// <param name="preservedDetailMessage">The outcome wording for values preserved by the gate above.</param>
    /// <param name="deletedConnectedSystemId">Set only by a Connected System's deletion (#3255): the deleted system's own accounts
    /// are left out of the evaluation and of what is recorded, as they go with the system. Null leaves nothing out.</param>
    internal async Task<SyncRuleDeletionRecallResult> RecallSyncRuleContributedValuesAsync(
        int syncRuleId,
        ContributorRecallScope recallScope,
        AttributePriorityContext priorityContext,
        SyncEngine syncEngine,
        JIM.Models.Interfaces.IExpressionEvaluator expressionEvaluator,
        ExportEvaluationCache exportEvaluationCache,
        Activity activity,
        DerivedInputMarkBatch derivedInputMarks,
        string reElectedDetailMessage,
        string clearedDetailMessage,
        bool trackActivityProgress,
        bool skipMetaverseObjectsPendingDeletion = false,
        IReadOnlyList<Guid>? affectedMetaverseObjectIds = null,
        RemainingImportSourceEvaluator? remainingImportSourceEvaluator = null,
        string? preservedDetailMessage = null,
        int? deletedConnectedSystemId = null)
    {
        const int batchSize = 500;
        var result = new SyncRuleDeletionRecallResult();
        var survivorObjectTypes = new List<Models.Staging.ConnectedSystemObjectType>();
        var affectedMvoIds = affectedMetaverseObjectIds
            ?? await Application.SyncRepo.GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(syncRuleId);
        var csoChangeTrackingEnabled = await Application.ServiceSettings.GetCsoChangeTrackingEnabledAsync();
        bool IsSurvivorInScope(JIM.Models.Staging.ConnectedSystemObject survivor, SyncRule rule) =>
            Application.ScopingEvaluation.IsCsoInScopeForImportRule(survivor, rule);

        foreach (var batch in affectedMvoIds.Chunk(batchSize))
        {
            // Tracked load: the re-election path hydrates survivors as tracked entities in this same
            // context, and persisting a no-tracking graph beside them throws an identity conflict on
            // shared principals (each object's MetaverseObjectType). Found at runtime; the in-memory
            // test provider always tracks and cannot catch it.
            var metaverseObjects = await Application.SyncRepo.GetMetaverseObjectsByIdsForUpdateAsync(batch);
            await Application.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(exportEvaluationCache, batch);
            if (deletedConnectedSystemId is { } deletedSystemId)
                ForgetDeletedSystemAccounts(exportEvaluationCache, batch, deletedSystemId);

            var coverageStarted = new List<ExportRuleCoverage>();
            var coverageEnded = new List<(Guid ConnectedSystemObjectId, int SyncRuleId)>();
            var changedMvos = new List<MetaverseObject>();
            var removedValueIds = new List<Guid>();
            var stagedPendingExports = new List<PendingExport>();
            var executionItems = new List<ActivityRunProfileExecutionItem>();
            var scopeExitCandidates = new List<(MetaverseObject Mvo, ActivityRunProfileExecutionItem ExecutionItem)>();

            // A Metaverse Object marked for deferred deletion keeps its values for the grace window;
            // recalling them here would undo the per-object pass's deliberate freeze.
            foreach (var mvo in metaverseObjects
                         .Where(mvo => !skipMetaverseObjectsPendingDeletion || mvo.LastConnectorDisconnectedDate == null))
            {
                // Select this object's recalled values by intact provenance. An empty set means the
                // provenance moved since the id query ran (a concurrent re-election); nothing to do.
                // An Accumulate attribute's values stay, keeping their recorded Connected System (#3059).
                var recalledValues = mvo.AttributeValues
                    .Where(av => av.ContributedBySyncRuleId == syncRuleId && ContributedValueRecall.IsRecallable(av))
                    .ToList();
                if (recalledValues.Count == 0)
                    continue;

                // The #1570 last-known-state preservation gate: only consulted for a disappearance scope
                // (never a deliberate withdrawal, where the administrator's consequences were already
                // surfaced), and only when the caller supplied an evaluator. An object with no remaining
                // joined system carrying an enabled import Synchronisation Rule for its type keeps its
                // values as-is; recalling them would blank a live target account or feed an expression-based
                // mapping with nulls.
                if (remainingImportSourceEvaluator != null && !recallScope.IsDeliberateWithdrawal && mvo.Type != null)
                {
                    var remainingConnectedSystemIds = await Application.SyncRepo.GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(mvo.Id);
                    if (!await remainingImportSourceEvaluator.AnyImportSourceRemainsAsync(remainingConnectedSystemIds, mvo.Type.Id))
                    {
                        executionItems.Add(BuildPreservedExecutionItem(mvo, preservedDetailMessage, recalledValues.Count));
                        result.MetaverseObjectsPreserved++;
                        result.ValuesPreserved += recalledValues.Count;
                        continue;
                    }
                }

                // Survivor-scope pre-flight (#2336), before the object is touched: a surviving contributor whose scope
                // cannot be decided might or might not take a value over, so the object is left exactly as it was, with
                // an error naming the criterion, rather than recalled on a guess. Its values keep the rule's provenance,
                // so the caller can finish the recall once the scope can be decided.
                var survivorScopeAnswers = new Dictionary<(Guid CsoId, int SyncRuleId), bool>();
                if (await ContributorReElectionService.FindUndecidableSurvivorScopeAsync(
                        mvo, recalledValues, recallScope, priorityContext, Application.SyncRepo, IsSurvivorInScope,
                        survivorScopeAnswers) is { } undecidable)
                {
                    executionItems.Add(BuildHeldBackExecutionItem(mvo, undecidable));
                    result.MetaverseObjectsHeldBack++;
                    Log.Warning("RecallSyncRuleContributedValuesAsync: MVO {MvoId} held back; a surviving contributor's scope could not be decided: {Message}",
                        mvo.Id, LogSanitiser.Sanitise(undecidable.Message));
                    continue;
                }

                mvo.PendingAttributeValueRemovals.AddRange(recalledValues);

                // Re-elect any surviving contributor for the recalled attributes: with the recalled rule's
                // values marked for removal, re-flowing the survivors through the normal attribute-flow
                // gate elects the highest-priority survivor; attributes with no other contributor gain
                // nothing and are genuinely cleared.
                await ContributorReElectionService.ReElectSurvivingContributorsAsync(
                    mvo, recalledValues, recallScope, priorityContext, syncEngine, Application.SyncRepo,
                    ContributorReElectionService.AnsweringFrom(survivorScopeAnswers, IsSurvivorInScope),
                    survivorObjectTypes, expressionEvaluator);

                // Capture pending changes BEFORE applying (which clears the pending lists), additions
                // first, and every removal in removedAttributes: where the source or target is single-valued,
                // export evaluation stages the first changed value that was not removed (#2182), so a
                // re-elected survivor's addition is exported rather than the recalled, stale value.
                var additions = mvo.PendingAttributeValueAdditions.ToList();
                var removals = mvo.PendingAttributeValueRemovals.ToList();
                var changedAttributes = additions.Concat(removals).ToList();
                var removedAttributes = removals.ToHashSet();
                var clearedAttributeCount = ContributorReElectionService.GetClearedAttributeIds(mvo, additions, removals).Count;

                // Every attribute whose values changed (recalled values and re-elected survivors) may be a derived
                // flow's input; a hosting system's next synchronisation must re-derive (#1750 Phase 4, FR 9).
                derivedInputMarks.Collect(mvo, changedAttributes);

                syncEngine.ApplyPendingAttributeChanges(mvo);
                changedMvos.Add(mvo);
                removedValueIds.AddRange(removals.Where(av => av.Id != Guid.Empty).Select(av => av.Id));

                // Stage the resulting export changes for mapped target systems. Recall semantics: a
                // recall updates existing target objects and never provisions new ones; ordinary
                // synchronisation remains the provisioning path.
                var exportEvaluation = await Application.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
                    mvo, changedAttributes, exportEvaluationCache, deferSave: true,
                    removedAttributes: removedAttributes, existingPendingExports: stagedPendingExports,
                    recallSemantics: true, evaluatesScopeChange: true);
                // The evaluation can return an export it merged into rather than a new one; only genuinely
                // new instances join the batch's staging list.
                var newlyStagedExports = exportEvaluation.PendingExports
                    .Where(pendingExport => !stagedPendingExports.Contains(pendingExport))
                    .ToList();
                stagedPendingExports.AddRange(newlyStagedExports);

                var executionItem = BuildRecallExecutionItem(mvo, reElectedDetailMessage, clearedDetailMessage, additions.Count, clearedAttributeCount);
                executionItems.Add(executionItem);
                scopeExitCandidates.Add((mvo, executionItem));

                // What the recall did to the object's accounts besides updating them, recorded on its item as synchronisation
                // records it: queued changes withdrawn (#2011), a rule's values recalled and accounts handed over as the object
                // leaves an export rule's scope (#3255, #3256).
                var scopeChange = await RecordExportScopeChangeAsync(executionItem, exportEvaluation, exportEvaluationCache, activity, deletedConnectedSystemId,
                    recordOutcomes: true, snapshotChanges: csoChangeTrackingEnabled, coverageStarted, coverageEnded);
                result.PendingExportChangesWithdrawn += scopeChange.Withdrawn;
                result.ExportRuleValuesRecalled += scopeChange.Recalled;
                result.AccountsHandedToAnotherExportRule += scopeChange.HandedOver;

                result.MetaverseObjectsProcessed++;
                result.ValuesRecalled += recalledValues.Count;
                result.AttributesReElected += additions.Count;
                result.AttributesCleared += clearedAttributeCount;
            }

            // Persist the batch: apply the attribute changes, explicitly delete the recalled value rows
            // (the objects were loaded untracked, so nothing else would), then stage the Pending Exports
            // with the same delete-then-create pattern the sync flush uses (prevents unique-index
            // collisions on ConnectedSystemObjectId; pre-existing exports were merged into these instances).
            await Application.SyncRepo.UpdateMetaverseObjectsAsync(changedMvos);
            if (removedValueIds.Count > 0)
                await Application.SyncRepo.DeleteMetaverseObjectAttributeValuesByIdsAsync(removedValueIds);

            // Unique Value Generation (#242, Phase 2 work package H fix): this recall path has no run-scoped
            // Unique Value Generation service to resolve a generated export mapping's marked change through
            // (unlike the sync worker's own flush), and "update evaluation always includes expression
            // mappings" means a generated mapping's marker is staged on ANY pass that touches the object, not
            // only when the generated attribute itself changed. Throwing here (as an earlier revision did)
            // would fail an ordinary recall outright, e.g. deleting a Synchronisation Rule whose target export
            // rule happens to carry a generated mapping. Strip the marker instead: the generating Connected
            // System's own next synchronisation resolves it normally and reasserts the value (FR 10, Sticky).
            StripUnresolvedGeneratedExportMarkers(stagedPendingExports, nameof(RecallSyncRuleContributedValuesAsync));

            if (stagedPendingExports.Count > 0)
            {
                var targetCsoIds = stagedPendingExports
                    .Where(pe => pe.ConnectedSystemObjectId.HasValue)
                    .Select(pe => pe.ConnectedSystemObjectId!.Value)
                    .Distinct()
                    .ToList();
                if (targetCsoIds.Count > 0)
                    await Application.SyncRepo.DeletePendingExportsByConnectedSystemObjectIdsAsync(targetCsoIds);
                await Application.SyncRepo.CreatePendingExportsAsync(stagedPendingExports);
                result.PendingExportsStaged += stagedPendingExports.Count;
            }

            // The coverage the batch's evaluations started and ended, written as the worker's page flush writes it (#3255).
            await PersistExportRuleCoverageAsync(coverageStarted, coverageEnded);

            // The export rules the recall took objects out of: deprovisioned as a synchronisation would (#134). Only
            // now, with the batch's Metaverse changes and staged exports persisted, mirroring synchronisation's own
            // order (persist the page's objects, then evaluate exports): the evaluation saves what it decides as it
            // goes, and must neither flush a half-applied object nor have its Delete replaced by the staging above.
            foreach (var (scopeExitMvo, scopeExitItem) in scopeExitCandidates)
            {
                var scopeExit = await DeprovisionRecallScopeExitsAsync(
                    scopeExitMvo, exportEvaluationCache, scopeExitItem, activity, recordOutcomes: true, snapshotChanges: csoChangeTrackingEnabled);
                result.PendingExportsStaged += scopeExit.PendingExportsStaged;
                result.PendingExportChangesWithdrawn += scopeExit.PendingExportChangesWithdrawn;
            }

            // The batch's Metaverse changes are persisted; mark their hosting systems in one bulk update. Marking
            // after the write means a hosting system's run that clears a mark has seen the values that caused it.
            await derivedInputMarks.FlushAsync(Application.SyncRepo);

            await Application.Activities.AddRunProfileExecutionItemsAsync(activity, executionItems);

            if (trackActivityProgress)
            {
                activity.ObjectsProcessed += batch.Length;
                await Application.Repository.Activity.UpdateActivityAsync(activity);
            }
        }

        return result;
    }

    /// <summary>
    /// Builds the per-object Run Profile Execution Item for a recall: an Attribute Flow change whose outcomes
    /// record what was re-elected and what was cleared, so the decision's history names every object it touched.
    /// </summary>
    private static ActivityRunProfileExecutionItem BuildRecallExecutionItem(
        MetaverseObject mvo, string reElectedDetailMessage, string clearedDetailMessage, int reElectedCount, int clearedCount)
    {
        var item = new ActivityRunProfileExecutionItem
        {
            Id = TimeOrderedIds.New(),
            ObjectChangeType = ObjectChangeType.AttributeFlow,
            DisplayNameSnapshot = mvo.NameOrId,
            ObjectTypeSnapshot = mvo.Type?.Name
        };

        var ordinal = 0;
        if (reElectedCount > 0)
        {
            item.SyncOutcomes.Add(new ActivityRunProfileExecutionItemSyncOutcome
            {
                OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow,
                TargetEntityId = mvo.Id,
                TargetEntityDescription = mvo.NameOrId,
                DetailMessage = reElectedDetailMessage,
                DetailCount = reElectedCount,
                Ordinal = ordinal++
            });
        }
        if (clearedCount > 0)
        {
            item.SyncOutcomes.Add(new ActivityRunProfileExecutionItemSyncOutcome
            {
                OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor,
                TargetEntityId = mvo.Id,
                TargetEntityDescription = mvo.NameOrId,
                DetailMessage = clearedDetailMessage,
                DetailCount = clearedCount,
                Ordinal = ordinal
            });
        }

        item.OutcomeSummary = string.Join(",", item.SyncOutcomes
            .GroupBy(o => o.OutcomeType)
            .Select(g => $"{g.Key}:{g.Count()}"));
        return item;
    }

    /// <summary>
    /// Builds the per-object Run Profile Execution Item for an object the recall left as it was because a surviving
    /// contributor's scope could not be decided (#2336): a ScopingCriterionFailed error naming the criterion.
    /// </summary>
    private static ActivityRunProfileExecutionItem BuildHeldBackExecutionItem(MetaverseObject mvo, ScopingCriterionFailedException undecidable) => new()
    {
        Id = TimeOrderedIds.New(),
        ErrorType = ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed,
        ErrorMessageDetail = ActivityMessage.Create(nameof(ActivityMessages.RecallScopeHeldBack), ActivityMessage.CauseOf(undecidable), mvo.Id.ToString()),
        DisplayNameSnapshot = mvo.NameOrId,
        ObjectTypeSnapshot = mvo.Type?.Name
    };

    /// <summary>
    /// Builds the per-object Run Profile Execution Item for the #1570 preservation gate: a single
    /// ValuesPreserved outcome, so an object whose recall was skipped still gets a durable, auditable record
    /// naming why its values were left alone.
    /// </summary>
    private static ActivityRunProfileExecutionItem BuildPreservedExecutionItem(
        MetaverseObject mvo, string? preservedDetailMessage, int preservedCount)
    {
        var item = new ActivityRunProfileExecutionItem
        {
            Id = TimeOrderedIds.New(),
            ObjectChangeType = ObjectChangeType.AttributeFlow,
            DisplayNameSnapshot = mvo.NameOrId,
            ObjectTypeSnapshot = mvo.Type?.Name
        };

        item.SyncOutcomes.Add(new ActivityRunProfileExecutionItemSyncOutcome
        {
            OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.ValuesPreserved,
            TargetEntityId = mvo.Id,
            TargetEntityDescription = mvo.NameOrId,
            DetailMessage = preservedDetailMessage,
            DetailCount = preservedCount,
            Ordinal = 0
        });

        item.OutcomeSummary = $"{ActivityRunProfileExecutionItemSyncOutcomeType.ValuesPreserved}:1";
        return item;
    }

    /// <summary>
    /// The scope-exit half of a recall's outbound evaluation (#134). A recall stages corrective updates for the
    /// export Synchronisation Rules a Metaverse Object is still in scope of, but a synchronisation that withdrew the
    /// same values would also deprovision the targets of any rule the object has now left, per each rule's Outbound
    /// Deprovision Action (<c>SyncTaskProcessorBase.EvaluateOutboundExportsAsync</c>). Without this, a recall that
    /// takes an object out of an export rule's scope leaves its target provisioned, and nothing revisits it. Shared
    /// by every recall executor (Synchronised Deprovisioning's per-object pass, and
    /// <see cref="RecallSyncRuleContributedValuesAsync"/> for Synchronisation Rule deletion, the residue pass and the
    /// stranded-value sweep) so they cannot diverge from each other or from synchronisation.
    /// </summary>
    /// <remarks>
    /// The evaluation persists what it decides as it goes, exactly as on the synchronisation path: a Delete Pending
    /// Export, a broken join, or a cancelled never-exported provisioning. Each is idempotent on a resumed run (an
    /// existing Delete Pending Export is reused, a broken join is no longer found). Call it after the object's
    /// recalled values have been applied, so scope is judged on the values the object is left with.
    /// </remarks>
    /// <param name="executionItem">The object's execution item; each staged deprovisioning and cancelled
    /// provisioning is recorded on it, as synchronisation records them.</param>
    /// <param name="activity">The recall's Activity, whose initiator the withdrawn-change snapshots carry.</param>
    /// <param name="snapshotChanges">Whether Connected System Object change tracking is on, as for every export snapshot.</param>
    /// <returns>The number of Delete Pending Exports staged or reused, and the number of queued changes withdrawn because a
    /// kept join (#3170) exports nothing, whether or not outcomes are recorded.</returns>
    private async Task<(int PendingExportsStaged, int PendingExportChangesWithdrawn)> DeprovisionRecallScopeExitsAsync(
        MetaverseObject mvo,
        ExportEvaluationCache exportEvaluationCache,
        ActivityRunProfileExecutionItem executionItem,
        Activity activity,
        bool recordOutcomes,
        bool snapshotChanges)
    {
        var workingSet = new ExportEvaluationWorkingSet();
        var deprovisioningExports = await Application.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo, exportEvaluationCache, workingSet);

        // The coverage a sibling's keeping of an account ended (#3170): persisted here, as the worker's page flush does on the
        // synchronisation path, or the departing rule would keep a say over an account another rule now keeps.
        var endedCoverage = workingSet.CoverageEnds.Where(end => end.SyncRuleId.HasValue)
            .Select(end => (end.ConnectedSystemObjectId, end.SyncRuleId!.Value)).ToList();
        if (endedCoverage.Count > 0)
            await Application.SyncRepo.DeleteExportRuleCoveragesAsync(endedCoverage);

        if (deprovisioningExports.Count == 0 && workingSet.CancelledProvisionings.Count == 0 && workingSet.Disconnections.Count == 0 && workingSet.JoinsKept.Count == 0 &&
            workingSet.Withdrawals.Count == 0)
            return (0, 0);

        Log.Information(
            "DeprovisionRecallScopeExitsAsync: Metaverse Object {MvoId} left the scope of {ExportRuleCount} export rule(s) when its values were recalled: " +
            "{DeleteCount} deprovisioning Pending Export(s) staged, {DisconnectedCount} target object(s) disconnected, " +
            "{CancelledCount} never-exported provisioning(s) cancelled, {JoinsKeptCount} join(s) kept by an import rule, " +
            "{WithdrawnCount} queued change(s) withdrawn from kept joins.",
            mvo.Id, deprovisioningExports.Count + workingSet.Disconnections.Count + workingSet.CancelledProvisionings.Count,
            deprovisioningExports.Count, workingSet.Disconnections.Count, workingSet.CancelledProvisionings.Count,
            workingSet.JoinsKept.Count, workingSet.Withdrawals.Sum(withdrawal => withdrawal.Changes.Count));

        if (recordOutcomes)
        {
            var exportRules = exportEvaluationCache.ExportRulesByMvoTypeId.Values.SelectMany(rules => rules).ToList();
            string? SystemName(int connectedSystemId) =>
                exportRules.FirstOrDefault(rule => rule.ConnectedSystemId == connectedSystemId)?.ConnectedSystem?.Name;
            // A system can export more than one type, so the object's type is named by the rule that acted on it.
            var typeNames = ExportTargetTypeNames.From(exportRules);

            foreach (var pendingExport in deprovisioningExports)
            {
                // The rule whose Deprovisioning Action queued the Delete, named so the item says why (#1811).
                workingSet.TryGetDeprovisioningRule(pendingExport.ConnectedSystemObjectId!.Value, out var deprovisioningRule);
                SyncOutcomeBuilder.AddRootOutcome(executionItem,
                    SyncOutcomeTypes.ForPendingExport(pendingExport),
                    targetEntityId: pendingExport.Id,
                    targetEntityDescription: SystemName(pendingExport.ConnectedSystemId),
                    detailCount: pendingExport.AttributeValueChanges.Count,
                    detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(pendingExport.ConnectedSystemId,
                        typeNames.ForPendingExport(pendingExport, syncRuleId: deprovisioningRule?.Id, metaverseObjectTypeId: mvo.Type?.Id)),
                    syncRuleId: deprovisioningRule?.Id,
                    syncRuleName: deprovisioningRule?.Name,
                    stagedChangeType: pendingExport.ChangeType);
            }

            foreach (var cancellation in workingSet.CancelledProvisionings)
            {
                SyncOutcomeBuilder.AddRootOutcome(executionItem,
                    ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
                    targetEntityDescription: SystemName(cancellation.ConnectedSystemId),
                    detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(cancellation.ConnectedSystemId,
                        typeNames.Resolve(cancellation.ConnectedSystemId, objectTypeId: cancellation.ConnectedSystemObjectTypeId)));
            }

            // A Disconnect leaves the object in the target system and queues nothing, so this outcome is the only
            // record that the recall deprovisioned it (#1966).
            foreach (var disconnection in workingSet.Disconnections)
            {
                SyncOutcomeBuilder.AddRootOutcome(executionItem,
                    ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected,
                    targetEntityId: disconnection.ConnectedSystemObjectId,
                    targetEntityDescription: SystemName(disconnection.ConnectedSystemId),
                    detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(disconnection.ConnectedSystemId,
                        typeNames.Resolve(disconnection.ConnectedSystemId, syncRuleId: disconnection.SyncRuleId)),
                    syncRuleId: disconnection.SyncRuleId,
                    syncRuleName: disconnection.SyncRuleName);
            }

            // A join an import rule holds, left in place by the export rule's deprovisioning (#3170).
            foreach (var joinKept in workingSet.JoinsKept)
            {
                SyncOutcomeBuilder.AddRootOutcome(executionItem,
                    ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept,
                    targetEntityId: joinKept.ConnectedSystemObjectId,
                    targetEntityDescription: SystemName(joinKept.ConnectedSystemId),
                    detailMessage: joinKept.DescribeForAdministrator(),
                    syncRuleId: joinKept.ExportSyncRuleId,
                    syncRuleName: joinKept.ExportSyncRuleName);
            }

            SyncOutcomeBuilder.BuildOutcomeSummary(executionItem);
        }

        // What a kept join withdrew from the departing rule's queued changes (#3170), reported by the one reporter every recall
        // path uses, beside the kept join recorded above. It rebuilds the item's outcome summary itself, so nothing is counted twice.
        var withdrawn = await RecordRecallWithdrawalsAsync(executionItem, workingSet.Withdrawals, exportEvaluationCache, activity,
            recordOutcomes, snapshotChanges);

        return (deprovisioningExports.Count, withdrawn);
    }

    /// <summary>
    /// What a recall that moves an identity's scope does to its accounts besides updating them (#3255, #3256), taken from the same
    /// export evaluation a synchronisation runs and recorded on the object's execution item as a synchronisation records it:
    /// the values a rule set to Recall its values clears from an account it stopped covering, the accounts another rule takes
    /// over, and the queued changes withdrawn. The coverage the evaluation started and ended is collected for
    /// <see cref="PersistExportRuleCoverageAsync"/>, to be written with the batch. Everything about the system being deleted is
    /// left out: its accounts go with it.
    /// </summary>
    /// <param name="executionItem">The object's execution item.</param>
    /// <param name="evaluation">What the export evaluation decided for the object.</param>
    /// <param name="deletedConnectedSystemId">The system being deleted, whose accounts are left out; null for a recall that deletes no system.</param>
    /// <param name="coverageStarted">Collects the coverage the evaluation started.</param>
    /// <param name="coverageEnded">Collects the coverage the evaluation ended.</param>
    private async Task<(int Withdrawn, int Recalled, int HandedOver)> RecordExportScopeChangeAsync(
        ActivityRunProfileExecutionItem executionItem,
        ExportEvaluationResult evaluation,
        ExportEvaluationCache exportEvaluationCache,
        Activity activity,
        int? deletedConnectedSystemId,
        bool recordOutcomes,
        bool snapshotChanges,
        List<ExportRuleCoverage> coverageStarted,
        List<(Guid ConnectedSystemObjectId, int SyncRuleId)> coverageEnded)
    {
        coverageStarted.AddRange(evaluation.CoverageStarted);
        coverageEnded.AddRange(evaluation.CoverageEnded);

        var withdrawn = await RecordRecallWithdrawalsAsync(executionItem,
            evaluation.Withdrawals.Where(withdrawal => withdrawal.ConnectedSystemId != deletedConnectedSystemId).ToList(),
            exportEvaluationCache, activity, recordOutcomes, snapshotChanges);

        var handOvers = evaluation.HandOvers.Where(handOver => handOver.ConnectedSystemId != deletedConnectedSystemId).ToList();
        var recalls = evaluation.Recalls.Where(recall => recall.ConnectedSystemId != deletedConnectedSystemId).ToList();

        if (recordOutcomes && (handOvers.Count > 0 || recalls.Count > 0))
        {
            var exportRules = exportEvaluationCache.ExportRulesByMvoTypeId.Values.SelectMany(rules => rules).ToList();
            string? SystemName(int ruleId) => exportRules.FirstOrDefault(rule => rule.Id == ruleId)?.ConnectedSystem?.Name;

            foreach (var handOver in handOvers)
            {
                SyncOutcomeBuilder.AddRootOutcome(executionItem,
                    ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule,
                    targetEntityId: handOver.ConnectedSystemObjectId,
                    targetEntityDescription: SystemName(handOver.CoveringSyncRuleId),
                    detailMessage: handOver.DescribeForAdministrator(),
                    syncRuleId: handOver.CoveringSyncRuleId,
                    syncRuleName: handOver.CoveringSyncRuleName);
            }

            foreach (var recall in recalls)
            {
                SyncOutcomeBuilder.AddRootOutcome(executionItem,
                    ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
                    targetEntityId: recall.ConnectedSystemObjectId,
                    targetEntityDescription: SystemName(recall.SyncRuleId),
                    detailMessage: recall.DescribeForAdministrator(),
                    syncRuleId: recall.SyncRuleId,
                    syncRuleName: recall.SyncRuleName);
            }

            SyncOutcomeBuilder.BuildOutcomeSummary(executionItem);
        }

        return (withdrawn, recalls.Count, handOvers.Count);
    }

    /// <summary>
    /// Writes the export rule coverage a batch's export evaluations started and ended (#2826), as the worker's page flush does
    /// on the synchronisation path: without it a rule that has started or stopped covering an account would be judged against
    /// a record that no longer says so.
    /// </summary>
    private async Task PersistExportRuleCoverageAsync(List<ExportRuleCoverage> started, List<(Guid ConnectedSystemObjectId, int SyncRuleId)> ended)
    {
        if (started.Count == 0 && ended.Count == 0)
            return;

        await Application.SyncRepo.AddExportRuleCoveragesAsync(started);
        await Application.SyncRepo.DeleteExportRuleCoveragesAsync(ended);
        Log.Debug("PersistExportRuleCoverageAsync: Recorded {Started} export rule coverage start(s) and {Ended} end(s)", started.Count, ended.Count);
    }

    /// <summary>
    /// Forgets, for the Metaverse Objects given, the accounts they hold in the Connected System being deleted, which a
    /// synchronisation's export evaluation would not find either once its object is deleted: the system's own export rules
    /// then neither stage for them, take them over, nor clear them, and nothing is recorded about rows that are about to go.
    /// </summary>
    private static void ForgetDeletedSystemAccounts(ExportEvaluationCache cache, IEnumerable<Guid> metaverseObjectIds, int deletedConnectedSystemId)
    {
        foreach (var metaverseObjectId in metaverseObjectIds)
            cache.CsoLookup.Remove((metaverseObjectId, deletedConnectedSystemId));
    }

    /// <summary>
    /// Reports the changes a recall's export evaluation withdrew from target objects' Pending Exports, because the targets
    /// already hold the values the Metaverse now has (#2011), or because a kept join exports nothing (#3170): one Pending Export Changes Withdrawn outcome per target
    /// object on the recalled object's execution item, with the same count, snapshot of the withdrawn values and
    /// Synchronisation Rule attribution a synchronisation records for the same withdrawal
    /// (<c>SyncTaskProcessorBase.ReportPendingExportChangeWithdrawalsAsync</c>, #2001). Placed at root level, where the
    /// recall executors record their other export outcomes (<see cref="DeprovisionRecallScopeExitsAsync"/>). Shared by
    /// every recall executor so they cannot diverge from each other or from synchronisation.
    /// </summary>
    /// <param name="executionItem">The recalled object's execution item.</param>
    /// <param name="withdrawals">What the object's export evaluation withdrew, one per target object.</param>
    /// <param name="exportEvaluationCache">The cache the evaluation ran against, for the export rules' names.</param>
    /// <param name="activity">The recall's Activity, whose initiator the snapshots carry.</param>
    /// <param name="recordOutcomes">Whether outcomes are recorded at all (the executor's sync outcome tracking).</param>
    /// <param name="snapshotChanges">Whether Connected System Object change tracking is on, as for every export snapshot.</param>
    /// <returns>How many changes were withdrawn, for the executor's summary statistics, recorded or not.</returns>
    private async Task<int> RecordRecallWithdrawalsAsync(
        ActivityRunProfileExecutionItem executionItem,
        IReadOnlyList<PendingExportChangesWithdrawal> withdrawals,
        ExportEvaluationCache exportEvaluationCache,
        Activity activity,
        bool recordOutcomes,
        bool snapshotChanges)
    {
        if (withdrawals.Count == 0)
            return 0;

        var withdrawnCount = withdrawals.Sum(withdrawal => withdrawal.Changes.Count);
        if (!recordOutcomes)
            return withdrawnCount;

        var exportRulesById = exportEvaluationCache.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .GroupBy(rule => rule.Id)
            .ToDictionary(group => group.Key, group => group.First());

        foreach (var withdrawal in withdrawals)
        {
            exportRulesById.TryGetValue(withdrawal.SyncRuleId, out var exportRule);
            var outcome = SyncOutcomeBuilder.AddRootOutcome(executionItem,
                ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn,
                targetEntityId: withdrawal.ConnectedSystemObjectId,
                targetEntityDescription: exportRule?.ConnectedSystem?.Name,
                detailCount: withdrawal.Changes.Count,
                detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(withdrawal.ConnectedSystemId, exportRule?.ConnectedSystemObjectType?.Name),
                syncRuleId: withdrawal.SyncRuleId,
                syncRuleName: withdrawal.SyncRuleName);

            if (snapshotChanges)
                outcome.ConnectedSystemObjectChange = await SnapshotWithdrawnChangesAsync(withdrawal, activity);
        }

        SyncOutcomeBuilder.BuildOutcomeSummary(executionItem);
        return withdrawnCount;
    }

    /// <summary>
    /// The withdrawn values as a Connected System Object change snapshot, so the Activity shows what will no longer be
    /// exported, built as a synchronisation builds a staged export's: reference values resolved to the referenced objects
    /// in the target where they exist. Built from a shell, never the Pending Export itself, whose withdrawn rows may
    /// already be deleted and detached.
    /// </summary>
    private async Task<Models.Staging.ConnectedSystemObjectChange> SnapshotWithdrawnChangesAsync(PendingExportChangesWithdrawal withdrawal, Activity activity)
    {
        var shell = new PendingExport
        {
            ConnectedSystemId = withdrawal.ConnectedSystemId,
            ConnectedSystemObjectId = withdrawal.ConnectedSystemObjectId,
            ChangeType = PendingExportChangeType.Update,
            AttributeValueChanges = [.. withdrawal.Changes]
        };

        var referencedMvoIds = ExportChangeHistoryBuilder.GetUnresolvedReferenceMetaverseObjectIds(shell.AttributeValueChanges);
        var referenceDisplayIdentifiers = referencedMvoIds.Count > 0
            ? await Application.SyncRepo.GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync(referencedMvoIds, withdrawal.ConnectedSystemId)
            : null;

        var change = ExportChangeHistoryBuilder.BuildFromPendingExport(
            shell, activity.InitiatedByType, activity.InitiatedById, activity.InitiatedByName, referenceDisplayIdentifiers);
        change.ConnectedSystemObjectId ??= withdrawal.ConnectedSystemObjectId;
        return change;
    }

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package H fix): strips every attribute change still
    /// carrying an unresolved generated-value marker from <paramref name="pendingExports"/>, then discards any
    /// Update Pending Export left with no attribute changes as a result (the same shape the sync worker's own
    /// page flush uses when a generation outcome removes every change on an object,
    /// <c>SyncTaskProcessorBase.ResolveExportGeneratedValuesAsync</c>). Shared by the Synchronisation Rule
    /// deletion recall (<see cref="RecallSyncRuleContributedValuesAsync"/>, also used by the Synchronised
    /// Deprovisioning residue pass) and the Synchronised Deprovisioning per-object pass
    /// (<c>ConnectedSystemServer.ProcessDeprovisioningBatchAsync</c>): neither holds a run-scoped Unique Value
    /// Generation context, so a marker reaching either is expected, not a defect (unlike the worker's own page
    /// flush and <see cref="ExportEvaluationServer"/>'s immediate-persist paths, which still throw). The
    /// generating Connected System's own next synchronisation resolves the mapping normally and reasserts the
    /// value there (FR 10, Sticky), so the object's other staged changes are not held back by it.
    /// </summary>
    /// <param name="pendingExports">The Pending Exports about to be persisted; mutated in place.</param>
    /// <param name="callerName">Names the caller in the Debug log, for whoever is reading the trace.</param>
    private static void StripUnresolvedGeneratedExportMarkers(List<PendingExport> pendingExports, string callerName)
    {
        foreach (var pendingExport in pendingExports)
        {
            var markedChanges = pendingExport.AttributeValueChanges.Where(change => change.PendingGeneration != null).ToList();
            foreach (var change in markedChanges)
            {
                Log.Debug(
                    "{CallerName}: Pending Export {PendingExportId} (Connected System Object {ConnectedSystemObjectId}): " +
                    "dropping the attribute change for generated attribute {AttributeId}, whose value marker this path " +
                    "does not resolve; the generating Connected System's next synchronisation will assert the value.",
                    callerName, pendingExport.Id, pendingExport.ConnectedSystemObjectId, change.AttributeId);
                pendingExport.AttributeValueChanges.Remove(change);
            }
        }

        pendingExports.RemoveAll(pendingExport =>
            pendingExport.ChangeType == PendingExportChangeType.Update && pendingExport.AttributeValueChanges.Count == 0);
    }
}
