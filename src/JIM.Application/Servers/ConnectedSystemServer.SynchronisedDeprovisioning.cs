// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Expressions;
using JIM.Application.Services;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Exceptions;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Sync;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// The executor for a queued <see cref="DeleteConnectedSystemWorkerTask"/> whose mode is Synchronised
/// Deprovisioning (#809): processes every one of the system's Connected System Objects through the
/// obsoletion core extracted in Phase 1 (attribute recall, surviving-contributor re-election, Metaverse
/// Object deletion rules, Pending Export staging), runs a by-provenance residue pass per import
/// Synchronisation Rule, then deletes the system via the existing delete path as its final step. See
/// <see cref="ExecuteSynchronisedDeprovisioningAsync"/>.
/// </summary>
public partial class ConnectedSystemServer
{
    /// <summary>
    /// Executes a queued Connected System Synchronised Deprovisioning run (#809), on the worker, in three
    /// passes:
    /// <list type="number">
    /// <item><b>Per-object pass</b>: batched over the system's Connected System Objects in ascending id
    /// order, each marked Obsolete and processed through
    /// <see cref="ConnectedSystemObjectObsoletionService"/> with the deleted-system recall scope, so
    /// attribute recall, surviving-contributor re-election, Metaverse Object deletion rules (grace-period
    /// identities marked, immediate ones deleted, with deletion-cascade and reference-recall Pending
    /// Exports staged) and downstream export staging all run exactly as a synchronisation disconnect would.
    /// One Run Profile Execution Item per object; Activity counters per batch.</item>
    /// <item><b>Residue pass</b>: per import Synchronisation Rule, remaining contributed values are
    /// recalled by provenance (values stranded with no backing Connected System Object, #1549's scenario),
    /// strictly BEFORE any rule is deleted: deletion's ON DELETE SET NULL severs the provenance the recall
    /// selects on. A rule whose Connected System Object Type has RemoveContributedAttributesOnObsoletion
    /// switched off is skipped: the values it contributed are kept by policy, not residue.</item>
    /// <item><b>Final step</b>: the existing <see cref="ExecuteDeletionAsync"/> (tombstone snapshot,
    /// orphan marking, bulk delete), then the Activity message is set with summary statistics (the worker's
    /// dispatch boundary owns the completion call itself).</item>
    /// </list>
    /// <para>
    /// Resumability: a checkpoint (phase, last completed Connected System Object id, last completed
    /// Synchronisation Rule id) is persisted on the task row after each fully persisted batch. Per-object
    /// processing is designed for idempotence rather than exactly-once: an already-obsoleted or deleted
    /// object is a no-op, and export staging uses the delete-then-create pattern, so re-staging an export
    /// for an object processed just before a crash merges into (replaces) the previous staging rather than
    /// duplicating it.
    /// </para>
    /// <para>
    /// Failure mode is fast and hard: an exception propagates to the worker's dispatch boundary (which
    /// fails the Activity), the system survives fenced (Status stays Deleting so nothing synchronises a
    /// half-deprovisioned system), completed batches are consistent, and the run is retryable from the
    /// checkpoint.
    /// </para>
    /// </summary>
    /// <param name="task">The queued task, carrying the Connected System id, the mode flag, any resume
    /// checkpoint, and the Activity to report to.</param>
    public async Task<ConnectedSystemDeprovisioningResult> ExecuteSynchronisedDeprovisioningAsync(DeleteConnectedSystemWorkerTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.Activity == null)
            throw new InvalidDataException("ExecuteSynchronisedDeprovisioningAsync: the task must carry the Activity it was queued under.");
        if (!task.SynchronisedDeprovisioning)
            throw new InvalidDataException("ExecuteSynchronisedDeprovisioningAsync: the task is not a Synchronised Deprovisioning task.");

        const int batchSize = 500;
        var result = new ConnectedSystemDeprovisioningResult();
        var activity = task.Activity;

        // Verify the fence before touching anything: the system must exist and must have been marked
        // Deleting at queue time, or a concurrent synchronisation could interleave with the run.
        var connectedSystem = await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(task.ConnectedSystemId)
            ?? throw new InvalidDataException($"ExecuteSynchronisedDeprovisioningAsync: Connected System {task.ConnectedSystemId} no longer exists; nothing to deprovision.");
        if (connectedSystem.Status != ConnectedSystemStatus.Deleting)
            throw new InvalidDataException($"ExecuteSynchronisedDeprovisioningAsync: Connected System {task.ConnectedSystemId} is not fenced (Status={connectedSystem.Status}); refusing to run without the Deleting fence.");

        // The run's support set, mirroring the #1537 recall executor: the priority contributor cache is
        // built from every Synchronisation Rule, the export cache drives Pending Export staging, and the
        // scope tells the re-election core that the whole system is leaving: every one of its rules is
        // ineligible and none of its objects counts as a survivor.
        var allSyncRules = await Application.SyncRepo.GetAllSyncRulesAsync();
        var systemSyncRules = allSyncRules.Where(sr => sr.ConnectedSystemId == task.ConnectedSystemId).ToList();
        var priorityContext = BuildRecallPriorityContext(allSyncRules);
        var syncEngine = new SyncEngine();
        var syncServer = new SyncServer(Application);
        var expressionEvaluator = new DynamicExpressoEvaluator();
        var exportEvaluationCache = await Application.ExportEvaluation.BuildExportEvaluationCacheAsync(allSyncRules);
        var recallScope = ContributorRecallScope.ForDeletedConnectedSystem(task.ConnectedSystemId);

        // The surviving systems' import rules whose scope can fail to evaluate (any criterion, since a survivor can hold
        // the attribute it reads under an earlier data type, #2329): an object whose survivor such a rule cannot decide is
        // held back rather than recalled on a guess. Empty, and free, when no surviving import rule has criteria.
        var fallibleImportRules = FallibleSurvivingRules(allSyncRules, task.ConnectedSystemId, SyncRuleDirection.Import);

        // Likewise the export rules whose scope can fail to evaluate. This run is one-shot: an object whose export scope it
        // cannot decide would keep stale values downstream with nothing to revisit it, so it is held back too.
        var fallibleExportRules = FallibleSurvivingRules(allSyncRules, task.ConnectedSystemId, SyncRuleDirection.Export);

        // Derived-input marks (#1750 Phase 4) come from the rule set as it stands once the system is gone: its own
        // rules' derived mappings go with it, so they neither mark it (its objects are being deleted anyway) nor carry
        // transitivity onwards. Collected per batch and flushed once the batch is persisted.
        var derivedInputMarks = CreateDerivedInputMarkBatch(
            allSyncRules.Where(rule => rule.ConnectedSystemId != task.ConnectedSystemId), "Synchronised Deprovisioning");

        var remainingImportSourceEvaluator = new RemainingImportSourceEvaluator(Application.SyncRepo);
        var survivorObjectTypes = new List<ConnectedSystemObjectType>();
        var systemNamesById = await Application.SyncRepo.GetConnectedSystemNamesAsync();
        var syncOutcomeTrackingLevel = await Application.ServiceSettings.GetSyncOutcomeTrackingLevelAsync();
        var csoChangeTrackingEnabled = await Application.ServiceSettings.GetCsoChangeTrackingEnabledAsync();

        // Pass A: per-object obsoletion, batched in ascending id order (keyset pagination, which is also
        // what makes the checkpoint deterministic). Skipped entirely when a resumed run had already
        // finished this pass.
        if (task.CheckpointPhase is null or SynchronisedDeprovisioningPhase.ObjectPass)
        {
            // On resume, the count reflects only the remaining objects: completed batches deleted theirs.
            activity.ObjectsToProcess = await Application.SyncRepo.GetConnectedSystemObjectCountAsync(task.ConnectedSystemId);
            activity.ObjectsProcessed = 0;
            await Application.Repository.Activity.UpdateActivityAsync(activity);

            // Guid.Empty sorts first under both PostgreSQL's bytewise uuid ordering and .NET's Guid
            // comparison, so it is a safe "from the start" cursor that selects the keyset (id-ordered)
            // load path from the first page.
            var cursor = task.CheckpointPhase == SynchronisedDeprovisioningPhase.ObjectPass
                ? task.CheckpointConnectedSystemObjectId ?? Guid.Empty
                : Guid.Empty;

            // Change detection is off while Pass A runs, and the tracker is cleared once it ends (#2598). Each page's
            // Metaverse Objects are loaded untracked and hang off its tracked Connected System Objects, so a detection
            // pass (any EF save while it is on) would attach them as Modified, and the save would then issue
            // xmin-guarded updates that match no rows. Every save in the pass marks what it writes explicitly
            // (Entry().State, SetValues, AddRange of the batch's own new rows), as the synchronisation page flush does.
            Application.SyncRepo.SetAutoDetectChangesEnabled(false);
            try
            {
                while (true)
                {
                    var page = await Application.SyncRepo.GetConnectedSystemObjectsAsync(
                        task.ConnectedSystemId, page: 1, pageSize: batchSize,
                        knownTotalCount: activity.ObjectsToProcess, afterId: cursor);
                    if (page.Results.Count == 0)
                        break;

                    await ProcessDeprovisioningBatchAsync(task, activity, page.Results, systemSyncRules, fallibleImportRules, fallibleExportRules, recallScope,
                        priorityContext, remainingImportSourceEvaluator, syncEngine, syncServer, expressionEvaluator,
                        exportEvaluationCache, survivorObjectTypes, systemNamesById, syncOutcomeTrackingLevel, csoChangeTrackingEnabled,
                        connectedSystem.Name, derivedInputMarks, result);

                    // Persist the checkpoint AFTER the batch is fully persisted: a crash between the two
                    // re-processes the batch, which is safe (idempotent per object, delete-then-create export
                    // staging), where the reverse ordering would skip unpersisted work.
                    cursor = page.Results[^1].Id;
                    task.CheckpointPhase = SynchronisedDeprovisioningPhase.ObjectPass;
                    task.CheckpointConnectedSystemObjectId = cursor;
                    await Application.Tasking.UpdateWorkerTaskAsync(task);
                }
            }
            finally
            {
                // The task and its Activity stay tracked through the clear: the next checkpoint save reloads the task with
                // its Activity, which after a plain clear would track second instances of both, and the Worker completing
                // its own instance of the Activity would then collide (Scenario 014).
                Application.SyncRepo.ClearChangeTrackerRetaining(task, activity);
                Application.SyncRepo.SetAutoDetectChangesEnabled(true);
            }
        }

        // An object held back leaves the system undeletable this run. Start the next run from the first object, so it
        // revisits the held-back ones (the cursor has moved past them), and fail with the reason: the system stays fenced.
        if (result.ConnectedSystemObjectsHeldBack > 0)
        {
            task.CheckpointPhase = null;
            task.CheckpointConnectedSystemObjectId = null;
            task.CheckpointSyncRuleId = null;
            await Application.Tasking.UpdateWorkerTaskAsync(task);
            derivedInputMarks.LogSummary();
            Log.Warning("ExecuteSynchronisedDeprovisioningAsync: Connected System {ConnectedSystemId}: {HeldBack} Connected System Object(s) held back; " +
                        "{Processed} processed; the system is not deleted.",
                task.ConnectedSystemId, result.ConnectedSystemObjectsHeldBack, result.ConnectedSystemObjectsProcessed);
            throw new SynchronisedDeprovisioningIncompleteException(connectedSystem.Name, result.ConnectedSystemObjectsHeldBack);
        }

        // Pass B: residue recall by provenance, per import Synchronisation Rule in ascending id order,
        // reusing the #1537 per-rule recall. Catches values whose Metaverse Object no longer holds one of
        // this system's Connected System Objects (stranded by an earlier connector-space clear), which the
        // per-object pass structurally cannot reach. Runs strictly before the final deletion severs the
        // provenance.
        if (task.CheckpointPhase is not SynchronisedDeprovisioningPhase.FinalDeletion)
        {
            var importRules = systemSyncRules
                .Where(sr => sr.Direction == SyncRuleDirection.Import)
                .OrderBy(sr => sr.Id)
                .Where(sr => task.CheckpointPhase != SynchronisedDeprovisioningPhase.ResiduePass
                             || task.CheckpointSyncRuleId == null
                             || sr.Id > task.CheckpointSyncRuleId)
                .ToList();

            foreach (var importRule in importRules)
            {
                // An Object Type with RemoveContributedAttributesOnObsoletion switched off keeps the values it
                // contributed: the per-object pass honoured that and left them in place, provenance intact, which
                // is exactly what this pass selects on. Recalling them here would override the policy, so the rule
                // is skipped, as the stranded-value sweep skips it for the same reason.
                var objectType = await ResolveImportRuleObjectTypeAsync(importRule, connectedSystem.Id);
                if (!objectType.RemoveContributedAttributesOnObsoletion)
                {
                    Log.Information(
                        "ExecuteSynchronisedDeprovisioningAsync: residue pass skipped Synchronisation Rule {SyncRuleId}: recall is switched off for Object Type {ObjectTypeName}, so its contributed values are kept.",
                        importRule.Id, objectType.Name);
                    continue;
                }

                var residueResult = await RecallSyncRuleContributedValuesAsync(
                    importRule.Id,
                    recallScope,
                    priorityContext,
                    syncEngine,
                    expressionEvaluator,
                    exportEvaluationCache,
                    activity,
                    derivedInputMarks,
                    reElectedDetailMessage: $"Connected System '{connectedSystem.Name}' is being deprovisioned; a surviving contributor was re-elected for the recalled attribute value(s).",
                    clearedDetailMessage: $"Connected System '{connectedSystem.Name}' is being deprovisioned; the recalled attribute value(s) had no remaining contributor and were cleared.",
                    trackActivityProgress: false,
                    skipMetaverseObjectsPendingDeletion: true,
                    deletedConnectedSystemId: task.ConnectedSystemId);

                result.ResidueMetaverseObjectsProcessed += residueResult.MetaverseObjectsProcessed;
                result.ResidueValuesRecalled += residueResult.ValuesRecalled;
                result.AttributesReElected += residueResult.AttributesReElected;
                result.AttributesCleared += residueResult.AttributesCleared;
                result.PendingExportsStaged += residueResult.PendingExportsStaged;
                result.PendingExportChangesWithdrawn += residueResult.PendingExportChangesWithdrawn;
                result.ExportRuleValuesRecalled += residueResult.ExportRuleValuesRecalled;
                result.AccountsHandedToAnotherExportRule += residueResult.AccountsHandedToAnotherExportRule;

                // An object the residue recall held back (#2336) still carries this system's provenance, which the final
                // deletion would sever. Fail as the object pass does, the system fenced and the next run starting over.
                if (residueResult.MetaverseObjectsHeldBack > 0)
                {
                    task.CheckpointPhase = null;
                    task.CheckpointConnectedSystemObjectId = null;
                    task.CheckpointSyncRuleId = null;
                    await Application.Tasking.UpdateWorkerTaskAsync(task);
                    derivedInputMarks.LogSummary();
                    Log.Warning("ExecuteSynchronisedDeprovisioningAsync: Connected System {ConnectedSystemId}: residue pass held back {HeldBack} Metaverse Object(s) " +
                                "for Synchronisation Rule {SyncRuleId}; the system is not deleted.",
                        task.ConnectedSystemId, residueResult.MetaverseObjectsHeldBack, importRule.Id);
                    throw SynchronisedDeprovisioningIncompleteException.ForResidue(connectedSystem.Name, residueResult.MetaverseObjectsHeldBack);
                }

                task.CheckpointPhase = SynchronisedDeprovisioningPhase.ResiduePass;
                task.CheckpointSyncRuleId = importRule.Id;
                await Application.Tasking.UpdateWorkerTaskAsync(task);
            }
        }

        derivedInputMarks.LogSummary();

        // Final step: the existing deletion (tombstone snapshot, orphan marking, bulk delete). The orphan
        // marking is retained for belt-and-braces: the per-object pass has already evaluated every
        // deletion rule, so it ordinarily finds nothing. Checkpointed first so a crash mid-deletion
        // resumes straight here; re-running the deletion is the ordinary retry of the immediate path.
        task.CheckpointPhase = SynchronisedDeprovisioningPhase.FinalDeletion;
        await Application.Tasking.UpdateWorkerTaskAsync(task);
        await ExecuteDeletionAsync(task.ConnectedSystemId, activity, changeReason: null,
            task.EvaluateMvoDeletionRules, task.DeleteChangeHistory);

        // Complete the task's Activity with summary statistics (the worker's dispatch boundary owns the
        // completion call itself, exactly as it does for the other queued task types).
        activity.Message =
            $"Deprovisioned {result.ConnectedSystemObjectsProcessed:N0} Connected System Object(s) through synchronisation: " +
            $"{result.AttributesReElected:N0} attribute value(s) re-elected to a surviving contributor, " +
            $"{result.AttributesCleared:N0} cleared (no remaining contributor); " +
            $"{result.MetaverseObjectsDeleted:N0} Metaverse Object(s) deleted and {result.MetaverseObjectsMarkedForDeletion:N0} marked for deletion by Deletion Rules; " +
            $"{result.ResidueValuesRecalled:N0} residual value(s) recalled by provenance across {result.ResidueMetaverseObjectsProcessed:N0} Metaverse Object(s); " +
            $"{result.PendingExportsStaged:N0} Pending Export(s) staged, {result.ExportRuleValuesRecalled:N0} export rule recall(s) of values from surviving Connected System Objects, " +
            $"{result.AccountsHandedToAnotherExportRule:N0} Connected System Object(s) handed to another export rule. The Connected System has been deleted.";

        Log.Information(
            "ExecuteSynchronisedDeprovisioningAsync: Connected System {ConnectedSystemId}: {CsoCount} Connected System Object(s) processed, " +
            "{ReElectedCount} attribute(s) re-elected, {ClearedCount} attribute(s) cleared, {MvoDeletedCount} Metaverse Object(s) deleted, " +
            "{MvoMarkedCount} Metaverse Object(s) marked for deletion, {ResidueValueCount} residual value(s) recalled across {ResidueObjectCount} object(s), " +
            "{PendingExportCount} Pending Export(s) staged, {WithdrawnCount} queued Pending Export change(s) withdrawn, " +
            "{ExportRuleRecallCount} export rule recall(s) of values from surviving Connected System Objects, {HandedOverCount} Connected System Object(s) handed to another export rule; system deleted.",
            task.ConnectedSystemId, result.ConnectedSystemObjectsProcessed, result.AttributesReElected, result.AttributesCleared,
            result.MetaverseObjectsDeleted, result.MetaverseObjectsMarkedForDeletion, result.ResidueValuesRecalled,
            result.ResidueMetaverseObjectsProcessed, result.PendingExportsStaged, result.PendingExportChangesWithdrawn,
            result.ExportRuleValuesRecalled, result.AccountsHandedToAnotherExportRule);

        return result;
    }

    /// <summary>
    /// Processes one Pass A batch: marks each Connected System Object Obsolete, runs it through the
    /// obsoletion core, then persists the batch in dependency order (Metaverse Object updates and recalled
    /// value deletions, Connected System Object deletions with change records, immediate Metaverse Object
    /// deletions with their deletion-cascade and reference-recall Pending Exports, recall export staging,
    /// deprovisioning for the export rules a recall took an object out of, per-object results, Activity counters). Everything is persisted before the caller records the
    /// checkpoint.
    /// </summary>
    private async Task ProcessDeprovisioningBatchAsync(
        DeleteConnectedSystemWorkerTask task,
        Activity activity,
        List<ConnectedSystemObject> batch,
        List<SyncRule> systemSyncRules,
        List<SyncRule> fallibleImportRules,
        List<SyncRule> fallibleExportRules,
        ContributorRecallScope recallScope,
        AttributePriorityContext priorityContext,
        RemainingImportSourceEvaluator remainingImportSourceEvaluator,
        SyncEngine syncEngine,
        SyncServer syncServer,
        DynamicExpressoEvaluator expressionEvaluator,
        ExportEvaluationCache exportEvaluationCache,
        List<ConnectedSystemObjectType> survivorObjectTypes,
        Dictionary<int, string> systemNamesById,
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel syncOutcomeTrackingLevel,
        bool csoChangeTrackingEnabled,
        string connectedSystemName,
        DerivedInputMarkBatch derivedInputMarks,
        ConnectedSystemDeprovisioningResult result)
    {
        // Refresh the export cache for the batch's joined Metaverse Objects BEFORE the joins are broken.
        var joinedMvoIds = batch
            .Where(cso => cso.MetaverseObjectId.HasValue)
            .Select(cso => cso.MetaverseObjectId!.Value)
            .Distinct()
            .ToList();
        if (joinedMvoIds.Count > 0)
            await Application.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(exportEvaluationCache, joinedMvoIds);

        var changedMvos = new List<MetaverseObject>();
        var graceMarkedMvos = new List<MetaverseObject>();
        var removedValueIds = new List<Guid>();
        var stagedPendingExports = new List<PendingExport>();
        var quietCsoDeletions = new List<ConnectedSystemObject>();
        var csoDeletions = new List<(ConnectedSystemObject Cso, ActivityRunProfileExecutionItem ExecutionItem)>();
        var executionItems = new List<ActivityRunProfileExecutionItem>();
        var pendingMvoDeletions = new List<(MetaverseObject Mvo, List<MetaverseObjectAttributeValue> FinalAttributeValues)>();
        var preRecallAttributeSnapshots = new Dictionary<Guid, List<MetaverseObjectAttributeValue>>();
        var scopeExitCandidates = new List<(MetaverseObject Mvo, ActivityRunProfileExecutionItem ExecutionItem)>();
        var coverageStarted = new List<ExportRuleCoverage>();
        var coverageEnded = new List<(Guid ConnectedSystemObjectId, int SyncRuleId)>();

        // The Metaverse Object deletion rule delegate: evaluates and applies the marking fields via the
        // shared applier (also used by the post-clear reconciliation sweep, #1605), then queues the fate at
        // application level, mirroring the worker processor's MarkMvoForDeletionAsync semantics: a
        // grace-period identity is marked for deferred deletion (housekeeping deletes it after the window),
        // an immediate one is queued for this batch's deletion flush.
        async Task<(MvoDeletionDecision Decision, string? PolicySnapshotJson)> ProcessMvoDeletionRuleAsync(
            MetaverseObject mvo, int disconnectingSystemId, IReadOnlyCollection<int> remainingConnectedSystemIds)
        {
            var (decision, policySnapshotJson) = MetaverseObjectDeletionRuleApplier.Apply(
                syncEngine, mvo, disconnectingSystemId, remainingConnectedSystemIds, systemNamesById, connectedSystemName,
                activity.InitiatedByType, activity.InitiatedById, activity.InitiatedByName);

            switch (decision.Fate)
            {
                case MvoDeletionFate.DeletedImmediately:
                    if (!pendingMvoDeletions.Any(d => d.Mvo.Id == mvo.Id))
                    {
                        // Use the pre-recall snapshot for the deletion change record where one was captured
                        // (recall is skipped for immediate deletions, so the current values normally suffice).
                        var finalAttributeValues = preRecallAttributeSnapshots.TryGetValue(mvo.Id, out var snapshot)
                            ? snapshot
                            : mvo.AttributeValues.ToList();
                        preRecallAttributeSnapshots.Remove(mvo.Id);
                        pendingMvoDeletions.Add((mvo, finalAttributeValues));
                    }
                    break;

                case MvoDeletionFate.DeletionScheduled:
                    graceMarkedMvos.Add(mvo);
                    break;
            }

            return (decision, policySnapshotJson);
        }

        // The pre-flight's answers for the fallible import rules, by survivor and rule. Re-election reads them rather than
        // evaluating again, so one evaluation decides: a second could run past the time limit after recall has begun.
        var survivorScopeAnswers = new Dictionary<(Guid CsoId, int SyncRuleId), bool>();

        // An object held back is recorded and counted, and left (with its Metaverse Object) exactly as it was.
        void HoldBack(ConnectedSystemObject heldBack, ScopingCriterionFailedException undecidable)
        {
            executionItems.Add(new ActivityRunProfileExecutionItem
            {
                Id = TimeOrderedIds.New(),
                ConnectedSystemObjectId = heldBack.Id,
                ErrorType = ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed,
                ErrorMessageDetail = ActivityMessage.Create(nameof(ActivityMessages.DeprovisioningScopeHeldBack),
                    ActivityMessage.CauseOf(undecidable), heldBack.MetaverseObjectId?.ToString() ?? string.Empty),
                DisplayNameSnapshot = heldBack.NameOrId,
                ObjectTypeSnapshot = heldBack.Type?.Name
            });
            Log.Warning("ExecuteSynchronisedDeprovisioningAsync: CSO {CsoId} held back; a surviving contributor's scope could not be decided: {Message}",
                heldBack.Id, LogSanitiser.Sanitise(undecidable.Message));
            result.ConnectedSystemObjectsHeldBack++;
        }

        foreach (var connectedSystemObject in batch)
        {
            // Fail closed (#2053): an object whose surviving contributor's scope cannot be decided is left exactly as it
            // was, with its Metaverse Object, rather than recalled on a guess. Checked before anything is touched.
            if (await DescribeUndecidableScopeAsync(connectedSystemObject, fallibleImportRules, fallibleExportRules, survivorScopeAnswers,
                    Application.SyncRepo, exportEvaluationCache.Connections) is { } undecidable)
            {
                HoldBack(connectedSystemObject, undecidable);
                continue;
            }

            // Mark Obsolete and process through the shared obsoletion core. An object a crashed run already
            // obsoleted re-enters here identically; one it already deleted is simply absent from the page.
            var statusBeforeObsoletion = connectedSystemObject.Status;
            connectedSystemObject.Status = ConnectedSystemObjectStatus.Obsolete;

            // Held before the core breaks the join: a connection-scoped export rule is re-evaluated for this identity below.
            var joinedMetaverseObject = connectedSystemObject.MetaverseObject;

            var obsoletionResult = await ConnectedSystemObjectObsoletionService.ProcessObsoleteConnectedSystemObjectAsync(
                connectedSystemObject,
                systemSyncRules,
                recallScope,
                priorityContext,
                remainingImportSourceEvaluator,
                syncEngine,
                Application.SyncRepo,
                ContributorReElectionService.AnsweringFrom(survivorScopeAnswers,
                    (survivor, rule) => Application.ScopingEvaluation.IsCsoInScopeForImportRule(survivor, rule)),
                survivorObjectTypes,
                expressionEvaluator,
                activity.PrepareRunProfileExecutionItem,
                syncOutcomeTrackingLevel,
                ProcessMvoDeletionRuleAsync,
                recordPreRecallAttributeSnapshot: mvo =>
                {
                    // First snapshot wins: a second object of the same Metaverse Object obsoleting in the
                    // same batch must not overwrite the pre-recall state the first capture recorded.
                    if (!preRecallAttributeSnapshots.ContainsKey(mvo.Id))
                        preRecallAttributeSnapshots[mvo.Id] = mvo.AttributeValues.ToList();
                });

            // The core's own pre-flight (#2336) checks the pairs re-election evaluates, which the pre-flight above covers
            // in all but edge cases; should it still hold the object back, nothing was changed, so the object is put back
            // as it was and held back like any other.
            if (obsoletionResult.UndecidableSurvivorScope is { } undecidableInCore)
            {
                connectedSystemObject.Status = statusBeforeObsoletion;
                HoldBack(connectedSystemObject, undecidableInCore);
                continue;
            }

            // The identity no longer holds this system's object, which a synchronisation's export evaluation sees because it runs
            // after the page has deleted it. Here the object is deleted later in the batch, so the evaluation is told: the
            // system's own account for the identity is forgotten (its rules have nothing to say about rows that are going), and
            // the connection is dropped from the connection criteria's answers (#2021).
            if (obsoletionResult.DisconnectedMetaverseObjectId is { } disconnectedMetaverseObjectId)
            {
                ForgetDeletedSystemAccounts(exportEvaluationCache, [disconnectedMetaverseObjectId], task.ConnectedSystemId);
                await Application.ExportEvaluation.RecordJoinChangeInCacheAsync(exportEvaluationCache, disconnectedMetaverseObjectId,
                    connectedSystemObject.TypeId, joined: false);
            }

            quietCsoDeletions.AddRange(obsoletionResult.QuietCsoDeletions);
            csoDeletions.AddRange(obsoletionResult.CsoDeletions);
            executionItems.AddRange(obsoletionResult.ExecutionItems);
            if (obsoletionResult.MvoToUpdate != null)
                changedMvos.Add(obsoletionResult.MvoToUpdate);
            if (obsoletionResult.MvoAttributeChange is { } mvoChange)
            {
                removedValueIds.AddRange(mvoChange.Removals.Where(av => av.Id != Guid.Empty).Select(av => av.Id));

                // Recalled values and re-elected survivors may be derived flows' inputs (#1750 Phase 4, FR 9).
                derivedInputMarks.Collect(mvoChange.Mvo, mvoChange.Additions.Concat(mvoChange.Removals));
            }

            // What the export rules are asked about the identity: the values the recall changed, or, where the recall changed none,
            // only the scope question, because the lost connection alone can move a connection-scoped rule, as a synchronisation
            // asks it (SyncTaskProcessorBase.QueueConnectionScopeEvaluation). An identity about to be deleted is not asked: its
            // deletion cascade stages its deprovisioning.
            var exportEvaluationQuestion = obsoletionResult.ExportEvaluation;
            if (exportEvaluationQuestion == null && joinedMetaverseObject != null && obsoletionResult.DisconnectedMetaverseObjectId != null &&
                obsoletionResult.MvoDeletionDecision?.Fate != MvoDeletionFate.DeletedImmediately &&
                exportEvaluationCache.ConnectionCriteriaObjectTypeIds.Contains(connectedSystemObject.TypeId))
            {
                exportEvaluationQuestion = (joinedMetaverseObject, [], []);
            }

            ExportEvaluationResult? exportEvaluation = null;
            if (exportEvaluationQuestion is { } exportEvaluationInput)
            {
                // Stage the resulting export changes for mapped target systems. Recall semantics: the deprovisioning updates
                // existing target objects and never provisions new ones. It does take the identity out of export scope as a
                // synchronisation's own change would, so the evaluation also hands accounts over, records coverage and clears
                // what a rule set to Recall its values wrote, exactly as synchronisation does (#3255).
                try
                {
                    exportEvaluation = await Application.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
                        exportEvaluationInput.Mvo, exportEvaluationInput.ChangedAttributes, exportEvaluationCache,
                        deferSave: true, removedAttributes: exportEvaluationInput.RemovedAttributes,
                        existingPendingExports: stagedPendingExports, recallSemantics: true, evaluatesScopeChange: true);
                }
                catch (ScopingCriterionFailedException scopingEx)
                {
                    // A backstop: the pre-flight held back every object whose export scope it could not decide on its
                    // values as they stood, but recall can change them and a pattern can then run past its time limit
                    // here. Nothing in this batch is persisted yet, so failing the run leaves everything as it was, the
                    // system fenced, for a retry; proceeding would leave this object's targets stale with nothing to
                    // revisit it.
                    Log.Error("ExecuteSynchronisedDeprovisioningAsync: Export scope of MVO {MvoId} could not be decided after recall; failing the run without persisting the batch: {Message}",
                        exportEvaluationInput.Mvo.Id, LogSanitiser.Sanitise(scopingEx.Message));
                    throw;
                }
            }

            if (exportEvaluationQuestion is { } evaluatedInput && exportEvaluation is not null)
            {
                var newlyStagedExports = exportEvaluation.PendingExports
                    .Where(pendingExport => !stagedPendingExports.Contains(pendingExport))
                    .ToList();
                stagedPendingExports.AddRange(newlyStagedExports);

                // The identity's own item records what the export evaluation did, beside its scope exits, as synchronisation
                // records them; the object's item is the one the obsoletion core opened for it (one per object).
                var outcomeItem = obsoletionResult.MvoAttributeChange?.ExecutionItem ?? obsoletionResult.ExecutionItems.FirstOrDefault()
                    ?? throw new InvalidOperationException(
                        $"ProcessDeprovisioningBatchAsync: Connected System Object {connectedSystemObject.Id} was disconnected from Metaverse Object {evaluatedInput.Mvo.Id} " +
                        "but the obsoletion core recorded no execution item for it, so the export evaluation's outcomes cannot be recorded.");

                // Evaluated after the batch persists; see Step 5.
                scopeExitCandidates.Add((evaluatedInput.Mvo, outcomeItem));

                // Changes queued for the object's targets that they no longer need were withdrawn (#2011), the values a rule
                // recalled and the accounts handed over (#3255), recorded on the object's item beside its scope exits. Not for
                // the system being deleted: its objects are deleted in this batch (Step 2), so the record would name, and its
                // snapshot reference, rows that are gone; they go with the system, as the preview says of every export to it.
                var scopeChange = await RecordExportScopeChangeAsync(outcomeItem, exportEvaluation, exportEvaluationCache, activity,
                    task.ConnectedSystemId,
                    recordOutcomes: syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None,
                    snapshotChanges: csoChangeTrackingEnabled, coverageStarted, coverageEnded);
                result.PendingExportChangesWithdrawn += scopeChange.Withdrawn;
                result.ExportRuleValuesRecalled += scopeChange.Recalled;
                result.AccountsHandedToAnotherExportRule += scopeChange.HandedOver;
            }

            result.ConnectedSystemObjectsProcessed++;
            result.AttributesReElected += obsoletionResult.MvoAttributeChange?.Additions.Count ?? 0;
            result.AttributesCleared += obsoletionResult.RecallClearedAttributeCount;
        }

        // Persist the batch in dependency order. Step 1: Metaverse Object attribute changes and grace-period
        // deletion markers (a grace-marked object with no attribute change still needs persisting), then the
        // recalled value rows.
        var mvosToPersist = changedMvos
            .Concat(graceMarkedMvos.Where(marked => changedMvos.All(changed => changed.Id != marked.Id)))
            .ToList();
        if (mvosToPersist.Count > 0)
            await Application.SyncRepo.UpdateMetaverseObjectsAsync(mvosToPersist);
        if (removedValueIds.Count > 0)
            await Application.SyncRepo.DeleteMetaverseObjectAttributeValuesByIdsAsync(removedValueIds);
        result.MetaverseObjectsMarkedForDeletion += graceMarkedMvos.Count;

        // Step 2: delete the batch's Connected System Objects (quiet deletions and per-object ones alike).
        // Deliberately WITHOUT per-object Connected System Object change records: the whole system's change
        // history is about to be deleted, or kept naming objects that are gone, by the run's final deletion, so freshly
        // minted Delete change rows would add nothing; the per-object story lives on the execution items.
        var allCsoDeletions = quietCsoDeletions.Concat(csoDeletions.Select(d => d.Cso)).ToList();
        if (allCsoDeletions.Count > 0)
            await Application.SyncRepo.DeleteConnectedSystemObjectsAsync(allCsoDeletions);

        // Step 3: flush the immediate Metaverse Object deletions: capture which other objects reference the
        // candidates BEFORE deletion nulls the reference foreign keys, ensure delete Pending Exports for
        // the deleted objects' remaining Connected System Objects (the deletion cascade), delete with
        // change records, then stage reference-recall Pending Exports so referencing targets are corrected.
        if (pendingMvoDeletions.Count > 0)
        {
            var deletionCandidateIds = pendingMvoDeletions.Select(d => d.Mvo.Id).ToList();
            var referenceRecallContext = await syncServer.CaptureReferenceRecallContextAsync(deletionCandidateIds);

            var deleteExports = await syncServer.EvaluateMvoDeletionsAsync(
                pendingMvoDeletions.Select(d => d.Mvo).ToList(), exportEvaluationCache);
            result.PendingExportsStaged += deleteExports.Count;

            await syncServer.DeleteMetaverseObjectsAsync(pendingMvoDeletions, activity);
            result.MetaverseObjectsDeleted += pendingMvoDeletions.Count;

            var referenceRecallResult = await syncServer.StageReferenceRecallExportsAsync(
                referenceRecallContext, deletionCandidateIds, exportEvaluationCache);
            result.PendingExportsStaged += referenceRecallResult.PendingExportsStaged;

            // A referencing object whose export scope could not be decided received no recall: its error.
            executionItems.AddRange(referenceRecallResult.ScopingFailureExecutionItems());
        }

        // Step 4: stage the recall/re-election Pending Exports with the same delete-then-create pattern the
        // sync flush uses. This is what makes export staging idempotent on resume: re-evaluating an object
        // processed just before a crash replaces its target's previous staging rather than duplicating it.
        // Unique Value Generation (#242, Phase 2 work package H fix): this reconciliation pass has no
        // run-scoped Unique Value Generation service to resolve a generated export mapping's marked change
        // through (unlike the sync worker's own flush), and export evaluation's conservative relevance check
        // means a generated mapping's marker is staged on ANY pass touching the object. Strip it rather than
        // throw (an earlier revision threw here, which would fail deprovisioning outright): the generating
        // Connected System's own next synchronisation resolves it normally and reasserts the value (FR 10,
        // Sticky). See StripUnresolvedGeneratedExportMarkers (ConnectedSystemServer.SyncRuleDeletionRecall.cs).
        StripUnresolvedGeneratedExportMarkers(stagedPendingExports, nameof(ProcessDeprovisioningBatchAsync));

        // The export rule coverage the batch's evaluations started and ended (#3255), written as the worker's page flush writes it.
        await PersistExportRuleCoverageAsync(coverageStarted, coverageEnded);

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

        // Step 5: the export rules the recall took objects out of, deprovisioned per each rule's Deprovisioning Action
        // exactly as synchronisation disconnecting the object would (#134; PRD FR 3). Only now, with the batch's
        // Metaverse changes and staged exports persisted, mirroring synchronisation's own order (persist the page's
        // objects, then evaluate exports): the evaluation saves what it decides as it goes, and must neither flush a
        // half-applied object nor have its Delete replaced by Step 4's delete-then-create.
        foreach (var (scopeExitMvo, scopeExitItem) in scopeExitCandidates)
        {
            var scopeExit = await DeprovisionRecallScopeExitsAsync(scopeExitMvo, exportEvaluationCache, scopeExitItem, activity,
                recordOutcomes: syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None,
                snapshotChanges: csoChangeTrackingEnabled);
            result.PendingExportsStaged += scopeExit.PendingExportsStaged;
            result.PendingExportChangesWithdrawn += scopeExit.PendingExportChangesWithdrawn;
        }

        // Step 6: every Metaverse change of the batch is persisted (and any immediately deleted object is gone, so a
        // mark on it matches nothing); mark the hosting systems of the changed derived inputs in one bulk update.
        await derivedInputMarks.FlushAsync(Application.SyncRepo);

        // Step 7: persist the per-object results. The deleted objects' rows are gone, and the items keep their ids as
        // history (#2669): an item names its object by plain id, with no foreign key, beside the display fields the core
        // snapshotted eagerly.
        await Application.Activities.AddRunProfileExecutionItemsAsync(activity, executionItems);

        activity.ObjectsProcessed += batch.Count;
        await Application.Repository.Activity.UpdateActivityAsync(activity);

        Log.Information(
            "ProcessDeprovisioningBatchAsync: Connected System {ConnectedSystemId}: batch of {BatchCount} object(s) processed: " +
            "{MvoUpdateCount} Metaverse Object(s) updated, {MvoDeleteCount} deleted, {GraceMarkedCount} marked for deletion, " +
            "{PendingExportCount} recall Pending Export(s) staged.",
            task.ConnectedSystemId, batch.Count, mvosToPersist.Count, pendingMvoDeletions.Count,
            graceMarkedMvos.Count, stagedPendingExports.Count);
    }

    /// <summary>
    /// The Connected System Object Type an import rule of the system being deprovisioned reads from, whose recall policy
    /// decides whether the residue pass may recall the rule's values. Shared by the deprovisioning run and its preview so
    /// both answer identically. The rules from <c>GetAllSyncRulesAsync</c> carry the type already; the system's types are
    /// loaded only when one does not, which is the defensive fallback rather than the ordinary path. An unresolvable type
    /// is a hard failure rather than a guess: recalling values the policy may protect cannot be undone.
    /// </summary>
    private async Task<ConnectedSystemObjectType> ResolveImportRuleObjectTypeAsync(SyncRule importRule, int connectedSystemId)
    {
        if (importRule.ConnectedSystemObjectType != null)
            return importRule.ConnectedSystemObjectType;

        var objectTypes = await Application.Repository.ConnectedSystems.GetObjectTypesAsync(connectedSystemId);
        return objectTypes.SingleOrDefault(type => type.Id == importRule.ConnectedSystemObjectTypeId)
            ?? throw new InvalidDataException($"Synchronisation Rule {importRule.Id} names Connected System Object Type {importRule.ConnectedSystemObjectTypeId}, which Connected System {connectedSystemId} does not have; refusing to recall by provenance without knowing its recall policy.");
    }

    /// <summary>
    /// The enabled rules of the systems that survive the deletion of <paramref name="connectedSystemId"/>, in the given
    /// direction, whose scope can fail to evaluate: what the deprovisioning pre-flight checks. Empty, and so free, when no
    /// such rule has criteria that can fail.
    /// </summary>
    private static List<SyncRule> FallibleSurvivingRules(IEnumerable<SyncRule> allSyncRules, int connectedSystemId, SyncRuleDirection direction) =>
        allSyncRules
            .Where(rule => rule.ConnectedSystemId != connectedSystemId && rule.Direction == direction &&
                           rule.Enabled && ScopingEvaluationServer.CanFailToEvaluate(rule))
            .ToList();

    /// <summary>
    /// Why <paramref name="connectedSystemObject"/> cannot be processed safely, or null when it can: a surviving
    /// contributor's scope for a rule in <paramref name="fallibleImportRules"/>, or its Metaverse Object's scope for a rule
    /// in <paramref name="fallibleExportRules"/>, cannot be decided. Always null when both lists are empty. Reads only, so
    /// an object it names can be held back untouched; each survivor answer is kept in <paramref name="survivorScopeAnswers"/>
    /// for re-election to use. Shared with the preview (#2336), which reads through its guard, so both hold back the same
    /// objects.
    /// </summary>
    /// <param name="syncRepository">Where survivors are read from: the run's repository, or a preview's read-only guard.</param>
    /// <param name="connections">The page's connections, from its export evaluation cache, for connection criteria (#2021).</param>
    private async Task<ScopingCriterionFailedException?> DescribeUndecidableScopeAsync(ConnectedSystemObject connectedSystemObject,
        List<SyncRule> fallibleImportRules, List<SyncRule> fallibleExportRules,
        Dictionary<(Guid CsoId, int SyncRuleId), bool> survivorScopeAnswers, ISyncRepository syncRepository,
        MetaverseObjectConnections? connections)
    {
        if (connectedSystemObject.MetaverseObjectId is not { } metaverseObjectId)
            return null;

        if (connectedSystemObject.MetaverseObject is { } mvo)
        {
            foreach (var rule in fallibleExportRules.Where(rule => rule.MetaverseObjectTypeId == mvo.Type?.Id))
            {
                try
                {
                    Application.ScopingEvaluation.IsMvoInScopeForExportRule(mvo, rule, connections: connections);
                }
                catch (ScopingCriterionFailedException scopingEx)
                {
                    return scopingEx;
                }
            }
        }

        if (fallibleImportRules.Count == 0)
            return null;

        var survivors = (await syncRepository.GetConnectedSystemObjectsByMetaverseObjectIdAsync(metaverseObjectId))
            .Where(candidate => candidate.ConnectedSystemId != connectedSystemObject.ConnectedSystemId &&
                                candidate.Status != ConnectedSystemObjectStatus.Obsolete);
        foreach (var survivor in survivors)
        {
            var rules = fallibleImportRules
                .Where(rule => rule.ConnectedSystemId == survivor.ConnectedSystemId && rule.ConnectedSystemObjectTypeId == survivor.TypeId)
                .ToList();
            if (rules.Count == 0)
                continue;

            // Evaluated on the fully loaded object (the discovery load carries no values); evaluation only reads it.
            var hydrated = await syncRepository.GetConnectedSystemObjectWithAttributeValuesAsync(survivor.ConnectedSystemId, survivor.Id) ?? survivor;
            foreach (var rule in rules.Where(rule => !survivorScopeAnswers.ContainsKey((survivor.Id, rule.Id))))
            {
                try
                {
                    survivorScopeAnswers[(survivor.Id, rule.Id)] = Application.ScopingEvaluation.IsCsoInScopeForImportRule(hydrated, rule);
                }
                catch (ScopingCriterionFailedException scopingEx)
                {
                    return scopingEx;
                }
            }
        }

        return null;
    }
}
