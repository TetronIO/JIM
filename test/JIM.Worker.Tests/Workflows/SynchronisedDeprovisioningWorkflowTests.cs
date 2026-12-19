// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Workflow tests for Connected System Synchronised Deprovisioning (#809, Phase 2). Choosing "Deprovision
/// through synchronisation" fences the system (Status = Deleting) and ALWAYS queues a
/// <see cref="DeleteConnectedSystemWorkerTask"/> with <c>SynchronisedDeprovisioning</c> set; the executor
/// processes every Connected System Object through the Phase 1 obsoletion core (recall, surviving-contributor
/// re-election, Metaverse Object deletion rules, Pending Export staging), runs a by-provenance residue pass
/// per import Synchronisation Rule, and finishes with the existing deletion. The run checkpoints per batch so
/// a worker restart resumes without double-staging exports. Immediate deletion (the flag off) keeps today's
/// behaviour bit-for-bit.
/// </summary>
[TestFixture]
public class SynchronisedDeprovisioningWorkflowTests : SynchronisedDeprovisioningTestBase
{
    // -----------------------------------------------------------------------------------------------------------------
    // Queue path (DeleteAsync with synchronisedDeprovisioning: true) and the scheduling fence
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task DeleteAsync_SynchronisedDeprovisioning_FencesSystemAndQueuesTaskAsync()
    {
        var system = await CreateConnectedSystemAsync("HR Source");
        var user = await CreateAdministratorAsync();

        var result = await Jim.ConnectedSystems.DeleteAsync(system.Id, user, deleteChangeHistory: false,
            changeReason: "decommissioning", synchronisedDeprovisioning: true);

        var persistedSystem = await DbContext.ConnectedSystems.FindAsync(system.Id);
        var queuedTask = DbContext.DeleteConnectedSystemWorkerTasks.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedSystem, Is.Not.Null);
            Assert.That(persistedSystem!.Status, Is.EqualTo(ConnectedSystemStatus.Deleting),
                "the system must be fenced at queue time");
            Assert.That(queuedTask.ConnectedSystemId, Is.EqualTo(system.Id));
            Assert.That(queuedTask.SynchronisedDeprovisioning, Is.True,
                "the queued task must carry the deprovisioning mode flag");
            Assert.That(queuedTask.EvaluateMvoDeletionRules, Is.True);
            Assert.That(result.Outcome, Is.EqualTo(DeletionOutcome.QueuedAsBackgroundJob),
                "deprovisioning must ALWAYS queue; there is no synchronous small-system path");
            Assert.That(queuedTask.Activity, Is.Not.Null);
            Assert.That(queuedTask.Activity!.TargetOperationType, Is.EqualTo(ActivityTargetOperationType.Deprovision),
                "the Activity must record that the deprovisioning mode ran, distinct from an immediate Delete");
            Assert.That(queuedTask.Activity!.ChangeReason, Is.EqualTo("decommissioning"));
        }
    }

    [Test]
    public async Task CreateWorkerTaskAsync_RunProfileForDeletingSystem_RefusesAsync()
    {
        // The fence must exclude a Deleting system from synchronisation: a run profile execution queued
        // against it mid-deprovisioning would race the run.
        var system = await CreateConnectedSystemAsync("HR Source");
        var runProfile = await CreateRunProfileAsync(system.Id, "Full Sync", ConnectedSystemRunType.FullSynchronisation);
        var persistedSystem = await DbContext.ConnectedSystems.FindAsync(system.Id);
        persistedSystem!.Status = ConnectedSystemStatus.Deleting;
        await DbContext.SaveChangesAsync();

        var result = await Jim.Tasking.CreateWorkerTaskAsync(new SynchronisationWorkerTask
        {
            ConnectedSystemId = system.Id,
            ConnectedSystemRunProfileId = runProfile.Id,
            InitiatedByType = ActivityInitiatorType.User,
            InitiatedById = Guid.NewGuid(),
            InitiatedByName = "Test Administrator"
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False, "a Deleting system must refuse run profile executions");
            Assert.That(result.ErrorMessage, Does.Contain("being deleted"));
            Assert.That(DbContext.SynchronisationWorkerTasks.Any(), Is.False, "nothing must be queued");
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Executor: Pass A per-object semantics
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_SurvivingContributor_ReElectsAndStagesExportAsync()
    {
        var ctx = await SetUpTwoContributorsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);

        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        Assert.That(GetAttributeValue(mvo, ctx.MvDescriptionAttributeId)?.StringValue, Is.EqualTo(HrDescription),
            "precondition: HR (priority 1) contributes Description");

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        mvo = SyncRepo.MetaverseObjects.Values.Single();
        var reElected = GetAttributeValue(mvo, ctx.MvDescriptionAttributeId);
        var stagedPendingExport = SyncRepo.PendingExports.Values
            .SingleOrDefault(pe => pe.ConnectedSystemObjectId == targetCso.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reElected, Is.Not.Null,
                "Description must not blank: the surviving Training contributor must be re-elected");
            Assert.That(reElected!.StringValue, Is.EqualTo(TrainingDescription));
            Assert.That(reElected!.ContributedBySyncRuleId, Is.EqualTo(ctx.TrainingImportRuleId),
                "the re-elected value must carry the surviving Training rule's provenance");
            Assert.That(reElected!.ContributedBySystemId, Is.EqualTo(ctx.Training!.Id),
                "the re-elected value's contributing system must move to the survivor");
            Assert.That(GetAttributeValue(mvo, ctx.MvDisplayNameAttributeId), Is.Null,
                "DisplayName had no surviving contributor and must be cleared");

            Assert.That(stagedPendingExport, Is.Not.Null,
                "the re-election and clears must stage a Pending Export for the mapped target system");
            Assert.That(stagedPendingExport!.AttributeValueChanges
                    .Any(c => c.AttributeId == ctx.TargetDescriptionAttribute.Id && c.StringValue == TrainingDescription),
                Is.True, "the target's Description must be staged with the surviving contributor's value");

            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Any(c => c.ConnectedSystemId == ctx.Hr.Id),
                Is.False, "every HR Connected System Object must be deleted");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Null,
                "the Connected System must be deleted as the run's final step");

            Assert.That(activity.ObjectsToProcess, Is.EqualTo(1));
            Assert.That(activity.ObjectsProcessed, Is.EqualTo(1));
            Assert.That(DbContext.ActivityRunProfileExecutionItems.Count(rpei => rpei.ActivityId == activity.Id),
                Is.EqualTo(1), "one RPEI per processed Connected System Object");
            Assert.That(activity.Message, Is.Not.Null.And.Contain("re-elected"),
                "the Activity must complete with summary statistics");

            Assert.That(result.ConnectedSystemObjectsProcessed, Is.EqualTo(1));
            Assert.That(result.AttributesReElected, Is.EqualTo(1), "Description re-elected to Training");
            Assert.That(result.PendingExportsStaged, Is.GreaterThanOrEqualTo(1));
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_SurvivorScopeCannotBeDecided_LeavesTheObjectAsItWasAndKeepsTheSystemAsync()
    {
        // The surviving Training contributor's import rule gains a pattern that runs past its time limit on its value,
        // so whether its value may be re-elected is unknown. Guessing "out of scope" would clear Description and could
        // take the identity out of an export scope, deprovisioning downstream accounts on a guess; failing the whole run
        // would leave every other object undone. Instead the object fails closed: its Connected System Object and
        // Metaverse Object are left exactly as they were, the error is recorded, every other object is deprovisioned,
        // and the Connected System stays fenced, undeleted, for a retry once the pattern is fixed.
        var ctx = await SetUpTwoContributorsWithExportTargetAsync(trainingDescription: new string('a', 5000) + "!");
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);
        var trainingRule = SyncRepo.SyncRules.Values.Single(r => r.Id == ctx.TrainingImportRuleId);
        var trainingDescriptionAttr = trainingRule.ConnectedSystemObjectType!.Attributes.First(a => a.Name == "TrainingDescription");
        trainingRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria =
            [
                new SyncRuleScopingCriteria
                {
                    ConnectedSystemAttribute = trainingDescriptionAttr,
                    ConnectedSystemAttributeId = trainingDescriptionAttr.Id,
                    ComparisonType = SearchComparisonType.MatchesPattern,
                    StringValue = "^(a+)+$"
                }
            ]
        });
        var hrCsoId = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Hr.Id).Id;

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var thrown = Assert.ThrowsAsync<SynchronisedDeprovisioningIncompleteException>(
            () => Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task));

        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        var errors = DbContext.ActivityRunProfileExecutionItems
            .Where(rpei => rpei.ActivityId == activity.Id && rpei.ErrorType == ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetAttributeValue(mvo, ctx.MvDescriptionAttributeId)?.StringValue, Is.EqualTo(HrDescription),
                "the Metaverse Object is left as it was: HR's Description neither recalled nor replaced");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(hrCsoId), Is.True, "the held-back object is kept");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Not.Null,
                "the Connected System is not deleted while an object was held back");
            Assert.That(errors, Has.Count.EqualTo(1), "the undecidable scope is reported once, as an error");
            Assert.That(errors.Single().ErrorMessage, Does.Contain("Training Import").And.Contain("time limit"));
            Assert.That(thrown!.Message, Does.Contain("1").And.Contain("not deleted"));
            Assert.That(task.CheckpointPhase, Is.Null, "a retry starts again from the first object, so it revisits the held-back one");
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_SurvivorsScopedAttributeHeldUnderAnotherType_LeavesTheObjectAsItWasAndKeepsTheSystemAsync()
    {
        // #2329: a schema refresh changed the type of the attribute the surviving Training contributor's import rule
        // scopes on, and no import has read it since, so Training holds it only under the old type. The criterion is a
        // plain "has a value", which cannot run past a time limit, yet its answer is still unknown: the object is held
        // back exactly as it is for an undecidable pattern, never recalled on a guess.
        var ctx = await SetUpTwoContributorsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);
        var trainingRule = SyncRepo.SyncRules.Values.Single(r => r.Id == ctx.TrainingImportRuleId);
        var trainingDescriptionAttr = trainingRule.ConnectedSystemObjectType!.Attributes.First(a => a.Name == "TrainingDescription");
        trainingRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria =
            [
                new SyncRuleScopingCriteria
                {
                    ConnectedSystemAttribute = trainingDescriptionAttr,
                    ConnectedSystemAttributeId = trainingDescriptionAttr.Id,
                    ComparisonType = SearchComparisonType.HasValue
                }
            ]
        });
        var trainingCso = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Training!.Id);
        var held = trainingCso.AttributeValues.Single(av => av.AttributeId == trainingDescriptionAttr.Id);
        held.StringValue = null;
        held.IntValue = 42;
        var hrCsoId = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Hr.Id).Id;

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        Assert.ThrowsAsync<SynchronisedDeprovisioningIncompleteException>(
            () => Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task));

        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        var errors = DbContext.ActivityRunProfileExecutionItems
            .Where(rpei => rpei.ActivityId == activity.Id && rpei.ErrorType == ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetAttributeValue(mvo, ctx.MvDescriptionAttributeId)?.StringValue, Is.EqualTo(HrDescription),
                "the Metaverse Object is left as it was: HR's Description neither recalled nor replaced");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(hrCsoId), Is.True, "the held-back object is kept");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Not.Null,
                "the Connected System is not deleted while an object was held back");
            Assert.That(errors, Has.Count.EqualTo(1));
            Assert.That(errors.Single().ErrorMessage, Does.Contain("Training Import").And.Contain("Number").And.Contain("Full Import"));
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_ExportScopeUndecidableBeforeRecall_HoldsTheObjectBackAsync()
    {
        // The export rule's pattern runs past its time limit on the Metaverse Object's Description as it stands. Deleting
        // the system is a one-shot run: an object whose export scope it cannot decide would keep stale values downstream
        // with nothing to revisit it, so it is held back, untouched, exactly as an undecidable survivor is.
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);
        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        GetAttributeValue(mvo, ctx.MvDescriptionAttributeId)!.StringValue = new string('a', 5000) + "!";
        ScopeExportRuleOnDescription(ctx, "^(a+)+$");
        var hrCsoId = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Hr.Id).Id;

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        Assert.ThrowsAsync<SynchronisedDeprovisioningIncompleteException>(
            () => Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task));

        mvo = SyncRepo.MetaverseObjects.Values.Single();
        var errors = DbContext.ActivityRunProfileExecutionItems
            .Where(rpei => rpei.ActivityId == activity.Id && rpei.ErrorType == ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetAttributeValue(mvo, ctx.MvDescriptionAttributeId), Is.Not.Null, "the Metaverse Object is left as it was");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(hrCsoId), Is.True, "the held-back object is kept");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Not.Null, "the Connected System is not deleted");
            Assert.That(errors.Select(e => e.ErrorMessage), Has.One.Contains("AD Export").And.Contain("time limit"));
            Assert.That(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id), Is.Empty);
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_ExportScopeUndecidableOnlyAfterRecall_FailsTheRunWithoutPersistingTheBatchAsync()
    {
        // The pre-flight sees HR's short Description and passes; recall then re-elects Training's value, on which the
        // export rule's pattern runs past its time limit. Nothing in the batch has been persisted at that point, so the
        // run fails there and leaves the stored state as it was: the system fenced, for a retry once the pattern is fixed.
        var ctx = await SetUpTwoContributorsWithExportTargetAsync(trainingDescription: new string('a', 5000) + "!");
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);
        ScopeExportRuleOnDescription(ctx, "^(a+)+$");
        var hrCsoId = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Hr.Id).Id;

        var (task, _) = await FenceSystemAndBuildTaskAsync(ctx.Hr);

        // Had the run reached the batch's persistence step, this would throw instead of the scoping failure. The in-memory
        // repository shares instances, so the Metaverse Object's values cannot show what was persisted; this can.
        FailingSyncRepo.ThrowOnUpdateMetaverseObjects = true;
        Assert.ThrowsAsync<ScopingCriterionFailedException>(() => Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task),
            "the run fails at the object, before the batch is persisted");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(task.CheckpointPhase, Is.Null, "no checkpoint is recorded for the batch");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(hrCsoId), Is.True, "the batch's objects are not deleted");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Not.Null, "the Connected System is not deleted");
            Assert.That(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id), Is.Empty,
                "nothing is exported for an object whose export scope is unknown");
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_ExportRuleScopedOnAConnection_DecidesTheScopeAndProceedsAsync()
    {
        // A connection criterion (#2021) can fail only when the object's connections are not read. The pre-flight must
        // read them, or every object would be held back and the Connected System could never be deleted.
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);
        var exportRule = SyncRepo.SyncRules.Values.Single(r => r.ConnectedSystemId == ctx.Target.Id);
        var targetType = exportRule.ConnectedSystemObjectType!;
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria { ConnectedObjectType = targetType, ConnectedObjectTypeId = targetType.Id, ComparisonType = SearchComparisonType.HasValue }]
        });

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var scopingErrors = DbContext.ActivityRunProfileExecutionItems
            .Where(rpei => rpei.ActivityId == activity.Id && rpei.ErrorType == ActivityRunProfileExecutionItemErrorType.ScopingCriterionFailed)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scopingErrors, Is.Empty, "the object's connections were read, so its scope was decided");
            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Any(c => c.ConnectedSystemId == ctx.Hr.Id), Is.False, "HR's object was deprovisioned");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(targetCso.Id), Is.True);
        }
    }

    private void ScopeExportRuleOnDescription(DeprovisioningContext ctx, string pattern)
    {
        var exportRule = SyncRepo.SyncRules.Values.Single(r => r.ConnectedSystemId == ctx.Target.Id);
        var mvDescription = exportRule.MetaverseObjectType!.Attributes.First(a => a.Id == ctx.MvDescriptionAttributeId);
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria =
            [
                new SyncRuleScopingCriteria
                {
                    MetaverseAttribute = mvDescription,
                    MetaverseAttributeId = mvDescription.Id,
                    ComparisonType = SearchComparisonType.MatchesPattern,
                    StringValue = pattern
                }
            ]
        });
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_SoleContributor_ClearsValuesAndStagesRemovalAsync()
    {
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        var stagedPendingExport = SyncRepo.PendingExports.Values
            .SingleOrDefault(pe => pe.ConnectedSystemObjectId == targetCso.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetAttributeValue(mvo, ctx.MvDescriptionAttributeId), Is.Null,
                "the sole-contributor Description must be cleared (No Contributor)");
            Assert.That(GetAttributeValue(mvo, ctx.MvDisplayNameAttributeId), Is.Null,
                "the sole-contributor DisplayName must be cleared (No Contributor)");

            Assert.That(stagedPendingExport, Is.Not.Null,
                "the clears must stage a Pending Export removing the values from the mapped target");
            Assert.That(stagedPendingExport!.AttributeValueChanges
                    .Any(c => c.AttributeId == ctx.TargetDescriptionAttribute.Id && c.StringValue == null),
                Is.True, "the target's Description must be staged as a null-clearing update");

            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Null,
                "the Connected System must be deleted as the run's final step");

            Assert.That(activity.Message, Is.Not.Null.And.Contain("cleared"),
                "the Activity must complete with summary statistics");
            Assert.That(result.ConnectedSystemObjectsProcessed, Is.EqualTo(1));
            Assert.That(result.AttributesReElected, Is.Zero);
            Assert.That(result.AttributesCleared, Is.GreaterThanOrEqualTo(3),
                "DisplayName, EmployeeId and Description all had no surviving contributor");
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_RecallTakesObjectOutOfExportScope_DeprovisionsTargetAsync()
    {
        // The export rule's scope depends on Description, which only HR contributes. Deprovisioning HR clears it,
        // taking the Metaverse Object out of that scope; a synchronisation disconnecting the HR object would
        // then deprovision the target per the rule's Outbound Deprovision Action (Delete here), so the
        // deprovisioning run must too (PRD FR 3: the state a normal synchronisation disconnect would produce).
        var ctx = await SetUpSoleContributorWithExportTargetAsync(exportScopedOnDescription: true);
        await RunFullSyncAsync(ctx.Hr);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var stagedPendingExport = SyncRepo.PendingExports.Values
            .SingleOrDefault(pe => pe.ConnectedSystemObjectId == targetCso.Id);
        var rpei = DbContext.ActivityRunProfileExecutionItems.Single(item => item.ActivityId == activity.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stagedPendingExport?.ChangeType, Is.EqualTo(PendingExportChangeType.Delete),
                "the target left the export rule's scope, so it must be staged for deletion");
            Assert.That(result.PendingExportsStaged, Is.EqualTo(1), "the deprovisioning must be counted");
            Assert.That(rpei.SyncOutcomes.Any(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.DeprovisionQueued),
                Is.True, "the deprovisioning must be recorded on the object's execution item");
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_RecallTakesObjectOutOfExportScopeWithDisconnectAction_DisconnectsTargetAsync()
    {
        // As above, under the default Outbound Deprovision Action: the target object stays in the target system
        // but is no longer joined, and nothing is exported to it.
        var ctx = await SetUpSoleContributorWithExportTargetAsync(exportScopedOnDescription: true,
            scopeExitAction: OutboundDeprovisionAction.Disconnect);
        await RunFullSyncAsync(ctx.Hr);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var rpei = DbContext.ActivityRunProfileExecutionItems.Single(item => item.ActivityId == activity.Id);
        var disconnection = rpei.SyncOutcomes.SingleOrDefault(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(targetCso.MetaverseObjectId, Is.Null, "the target left the export rule's scope, so its join must be broken");
            Assert.That(targetCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined));
            Assert.That(SyncRepo.PendingExports.Values.Any(pe => pe.ConnectedSystemObjectId == targetCso.Id), Is.False,
                "a disconnected target is left as it is, with nothing exported to it");
            Assert.That(disconnection, Is.Not.Null, "the disconnection must be recorded on the object's execution item (#1966)");
            Assert.That(disconnection?.TargetEntityId, Is.EqualTo(targetCso.Id), "naming the object it disconnected");
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_QueuedChangeTheTargetAlreadyHolds_RecordsTheWithdrawalOnTheObjectsItemAsync()
    {
        // The target holds Training's Description, and HR's revised one is queued for it, unexported. Deprovisioning HR
        // hands Description to Training, whose value the target already holds, so the queued change is withdrawn
        // (#2011). That changes what the next export does, so the run must say so on the object's item, exactly as a
        // synchronisation does (#2001), not only in the service log.
        var ctx = await SetUpTwoContributorsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", TrainingDescription);
        await QueueRevisedHrDescriptionAsync(ctx);

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var item = activity.RunProfileExecutionItems.Single();
        var withdrawal = item.SyncOutcomes
            .SingleOrDefault(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn);
        Assert.That(withdrawal, Is.Not.Null,
            "the withdrawal is recorded on the object's item: " + string.Join(", ", item.SyncOutcomes.Select(o => o.OutcomeType)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(withdrawal!.TargetEntityId, Is.EqualTo(targetCso.Id), "naming the account whose queued change was withdrawn");
            Assert.That(withdrawal!.TargetEntityDescription, Is.EqualTo("AD Target"), "and the system it is in");
            Assert.That(withdrawal!.DetailCount, Is.EqualTo(1), "counting the changes withdrawn");
            Assert.That(withdrawal!.SyncRuleName, Is.EqualTo("AD Export"), "attributed to the export rule that queued them");
            Assert.That(withdrawal!.ParentSyncOutcome, Is.Null, "at root level, where the run records the recall's other export outcomes");
            Assert.That(WithdrawnSnapshot(withdrawal!), Is.EqualTo(new[] { $"Description={RevisedHrDescription}" }),
                "showing what was withdrawn");
            Assert.That(result.PendingExportChangesWithdrawn, Is.EqualTo(1), "and the run's summary statistics");

            Assert.That(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id)
                    .SelectMany(pe => pe.AttributeValueChanges)
                    .Where(c => c.AttributeId == ctx.TargetDescriptionAttribute.Id),
                Is.Empty, "arrange check: the queued Description was withdrawn");
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_RecallKeepsAnImportJoinedAccountsJoinWhileAChangeIsQueued_RecordsTheWithdrawalBesideTheKeptJoinAsync()
    {
        // The export rule's scope depends on Description, which only HR contributes, and it Disconnects what leaves it. An import
        // rule on the target holds the account's join, so the join is kept (#3170) and the change the export rule queued while the
        // account was in scope is withdrawn. The run must say so on the object's item, beside the kept join, and count it.
        var (ctx, targetCso, queued) = await ArrangeImportJoinedAccountWithAQueuedChangeAsync();

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var item = activity.RunProfileExecutionItems.Single();
        var withdrawals = item.SyncOutcomes
            .Where(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.SyncOutcomes.Any(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept), Is.True,
                "arrange: the join is kept: " + string.Join(", ", item.SyncOutcomes.Select(o => o.OutcomeType)));
            Assert.That(targetCso.MetaverseObjectId, Is.Not.Null, "the join is kept");
            Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.False, "the queued change is withdrawn");
            Assert.That(withdrawals, Has.Count.EqualTo(1), "the withdrawal is recorded on the object's item");
            Assert.That(withdrawals.SingleOrDefault()?.TargetEntityId, Is.EqualTo(targetCso.Id));
            Assert.That(withdrawals.SingleOrDefault()?.DetailCount, Is.EqualTo(1));
            Assert.That(withdrawals.SingleOrDefault()?.SyncRuleName, Is.EqualTo("AD Export"));
            Assert.That(result.PendingExportChangesWithdrawn, Is.EqualTo(1), "and the run's summary statistics");
        }
    }

    [Test]
    public async Task ExecuteSyncRuleDeletionRecallAsync_RecallKeepsAnImportJoinedAccountsJoinWhileAChangeIsQueued_RecordsTheWithdrawalBesideTheKeptJoinAsync()
    {
        // As above, for deleting the Synchronisation Rule that contributes the value the export rule's scope depends on.
        var (ctx, targetCso, queued) = await ArrangeImportJoinedAccountWithAQueuedChangeAsync();

        var hrRule = SyncRepo.SyncRules.Values.Single(r => r.Id == ctx.HrImportRule.Id);
        foreach (var entry in DbContext.ChangeTracker.Entries().Where(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Modified).ToList())
            entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;
        hrRule.Enabled = false;
        hrRule.DisabledReason = "Deletion in progress: contributed attribute values are being recalled.";
        var activity = new Activity
        {
            TargetName = hrRule.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            TargetOperationType = ActivityTargetOperationType.Delete,
            InitiatedByType = ActivityInitiatorType.User,
            InitiatedById = Guid.NewGuid(),
            InitiatedByName = "Test Administrator",
            Status = ActivityStatus.InProgress,
            ConnectedSystemId = hrRule.ConnectedSystemId,
            Executed = DateTime.UtcNow
        };
        DbContext.Activities.Add(activity);
        await DbContext.SaveChangesAsync();
        var task = new DeleteSyncRuleWorkerTask(hrRule.Id, recallContributedValues: true)
        {
            InitiatedByType = ActivityInitiatorType.User,
            InitiatedById = Guid.NewGuid(),
            InitiatedByName = "Test Administrator",
            Activity = activity
        };

        var result = await Jim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(task);

        var outcomes = DbContext.ActivityRunProfileExecutionItems.Where(item => item.ActivityId == activity.Id)
            .SelectMany(item => item.SyncOutcomes).ToList();
        var withdrawals = outcomes
            .Where(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes.Any(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept), Is.True,
                "arrange: the join is kept: " + string.Join(", ", outcomes.Select(o => o.OutcomeType)));
            Assert.That(targetCso.MetaverseObjectId, Is.Not.Null, "the join is kept");
            Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.False, "the queued change is withdrawn");
            Assert.That(withdrawals, Has.Count.EqualTo(1), "the withdrawal is recorded on the object's item");
            Assert.That(withdrawals.SingleOrDefault()?.TargetEntityId, Is.EqualTo(targetCso.Id));
            Assert.That(withdrawals.SingleOrDefault()?.DetailCount, Is.EqualTo(1));
            Assert.That(withdrawals.SingleOrDefault()?.SyncRuleName, Is.EqualTo("AD Export"));
            Assert.That(result.PendingExportChangesWithdrawn, Is.EqualTo(1), "and the run's summary statistics");
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_QueuedChangeWithdrawnFromTheDeletedSystemsOwnObject_RecordsNothingForItAsync()
    {
        // HR also writes Description back to its own objects, and a writeback is queued for its object. The deletion
        // hands Description to Training with the value HR's object already holds, so evaluating HR's own export rule
        // withdraws that queued writeback. The object is deleted in the same batch, so recording the withdrawal would
        // name (and snapshot, by foreign key) a row that is gone; it goes with the system, as the preview says of every
        // export to it.
        var ctx = await SetUpTwoContributorsWithExportTargetAsync(trainingDescription: HrDescription);
        var hrCso = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Hr.Id);
        var hrDescriptionAttribute = hrCso.Type.Attributes.Single(a => a.Name == "HrDescription");
        var mvType = ctx.HrImportRule.MetaverseObjectType!;
        var mvDescription = mvType.Attributes.First(a => a.Id == ctx.MvDescriptionAttributeId);
        var hrExport = new SyncRule
        {
            ConnectedSystemId = ctx.Hr.Id,
            Name = "HR Writeback",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ConnectedSystemObjectTypeId = hrCso.Type.Id,
            ConnectedSystemObjectType = hrCso.Type,
            MetaverseObjectTypeId = mvType.Id,
            MetaverseObjectType = mvType
        };
        hrExport.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = hrExport,
            TargetConnectedSystemAttribute = hrDescriptionAttribute,
            TargetConnectedSystemAttributeId = hrDescriptionAttribute.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttribute = mvDescription, MetaverseAttributeId = mvDescription.Id } }
        });
        DbContext.SyncRules.Add(hrExport);
        await DbContext.SaveChangesAsync();
        SyncRepo.SeedSyncRule(hrExport);
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);
        SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);
        SyncRepo.SeedPendingExport(new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = ctx.Hr.Id,
            ConnectedSystemObjectId = hrCso.Id,
            ChangeType = PendingExportChangeType.Update,
            Status = PendingExportStatus.Pending,
            AttributeValueChanges =
            [
                new PendingExportAttributeValueChange
                {
                    Id = Guid.NewGuid(),
                    AttributeId = hrDescriptionAttribute.Id,
                    Attribute = hrDescriptionAttribute,
                    StringValue = "Queued writeback",
                    ChangeType = PendingExportAttributeChangeType.Update
                }
            ]
        });

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activity.RunProfileExecutionItems.SelectMany(item => item.SyncOutcomes)
                    .Where(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn)
                    .Select(o => o.TargetEntityId),
                Has.None.EqualTo(hrCso.Id), "the deleted system's own object goes with it");
            Assert.That(result.PendingExportChangesWithdrawn, Is.Zero);
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_QueuedChangeWithdrawnWithOutcomeTrackingOff_RecordsNoOutcomeAsync()
    {
        // The run reads the level from the service settings, as it does for the recall's other outcomes.
        DbContext.ServiceSettingItems.Add(new ServiceSetting
        {
            Key = Constants.SettingKeys.ChangeTrackingSyncOutcomesLevel,
            DisplayName = "Sync outcome tracking level",
            Category = ServiceSettingCategory.History,
            ValueType = ServiceSettingValueType.Enum,
            DefaultValue = nameof(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
        });
        await DbContext.SaveChangesAsync();
        var ctx = await SetUpTwoContributorsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);
        SimulateTargetExportExecuted(ctx, "John Smith", TrainingDescription);
        await QueueRevisedHrDescriptionAsync(ctx);

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activity.RunProfileExecutionItems.SelectMany(item => item.SyncOutcomes)
                    .Where(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn),
                Is.Empty, "outcome tracking is off");
            Assert.That(result.PendingExportChangesWithdrawn, Is.EqualTo(1), "the summary statistics still count it");
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Executor: Metaverse Object deletion rules
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_LastConnectorImmediateRule_DeletesMetaverseObjectAsync()
    {
        // Sole HR contributor, NO export target: disconnecting the HR object leaves no remaining connector,
        // and the type has no grace period, so the Metaverse Object must be deleted immediately, exactly as
        // a synchronisation disconnect would do.
        var (hrSystem, _, _, _, _) = await SetUpHrContributorAsync();
        await RunFullSyncAsync(hrSystem);
        Assert.That(SyncRepo.MetaverseObjects, Has.Count.EqualTo(1), "precondition: the HR object projected");

        var (task, _) = await FenceSystemAndBuildTaskAsync(hrSystem);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.MetaverseObjects, Is.Empty,
                "the last-connector Metaverse Object must be deleted immediately (no grace period)");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(hrSystem.Id), Is.Null,
                "the Connected System must be deleted as the run's final step");
            Assert.That(result.MetaverseObjectsDeleted, Is.EqualTo(1));
            Assert.That(result.MetaverseObjectsMarkedForDeletion, Is.Zero);
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_GracePeriodRule_MarksMetaverseObjectNotDeletedAsync()
    {
        var (hrSystem, _, mvType, mvDescriptionAttr, mvDisplayNameAttr) = await SetUpHrContributorAsync();
        await RunFullSyncAsync(hrSystem);
        // The executor evaluates the grace period off the Metaverse Object's Type instance; the harness
        // shares one instance between the DbContext and the sync store, so mutating it in place suffices.
        mvType.DeletionGracePeriod = TimeSpan.FromDays(7);

        var (task, _) = await FenceSystemAndBuildTaskAsync(hrSystem);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mvo.LastConnectorDisconnectedDate, Is.Not.Null,
                "the grace-period Metaverse Object must be marked for deferred deletion, not deleted");
            Assert.That(mvo.DeletionTriggeredBySystemId, Is.EqualTo(hrSystem.Id),
                "the deleted system must be recorded as the deletion trigger");
            Assert.That(GetAttributeValue(mvo, mvDisplayNameAttr.Id), Is.Not.Null,
                "single-source values must be frozen (preserved) for the grace window, not cleared");
            Assert.That(GetAttributeValue(mvo, mvDescriptionAttr.Id), Is.Not.Null,
                "single-source values must be frozen (preserved) for the grace window, not cleared");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(hrSystem.Id), Is.Null,
                "the Connected System must still be deleted as the run's final step");
            Assert.That(result.MetaverseObjectsDeleted, Is.Zero);
            Assert.That(result.MetaverseObjectsMarkedForDeletion, Is.EqualTo(1));
            var schedulingItem = DbContext.ActivityRunProfileExecutionItems
                .Single(item => item.ObjectChangeType == ObjectChangeType.Disconnected);
            Assert.That(mvo.DeletionScheduledByRunProfileExecutionItemId, Is.EqualTo(schedulingItem.Id),
                "the housekeeping deletion that follows names the item that scheduled it (#1811)");
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Executor: Pass B residue recall
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_ResidueValueWithNoBackingCso_RecallsByProvenanceAsync()
    {
        // A value stranded by an earlier connector-space clear: its Metaverse Object holds no Connected
        // System Object of the deleted system, so the per-object pass cannot reach it; the residue pass
        // must recall it by provenance BEFORE the system's Synchronisation Rules are deleted (deletion's
        // ON DELETE SET NULL would sever the provenance the recall selects on).
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);

        var mvType = SyncRepo.MetaverseObjects.Values.Single().Type!;
        // First, not Single: EF relationship fix-up can add the manually-appended Description attribute to
        // the type's collection a second time in the harness.
        var descriptionAttribute = mvType.Attributes.First(a => a.Id == ctx.MvDescriptionAttributeId);
        var strandedMvo = new MetaverseObject { Id = Guid.NewGuid(), Type = mvType, Created = DateTime.UtcNow };
        strandedMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = strandedMvo,
            Attribute = descriptionAttribute,
            AttributeId = descriptionAttribute.Id,
            StringValue = "Stranded value",
            ContributedBySyncRuleId = ctx.HrImportRule.Id,
            ContributedBySystemId = ctx.Hr.Id
        });
        SyncRepo.SeedMetaverseObject(strandedMvo);

        var (task, _) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var survivingStranded = SyncRepo.MetaverseObjects.Values.SingleOrDefault(m => m.Id == strandedMvo.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(survivingStranded, Is.Not.Null, "the stranded Metaverse Object itself survives");
            Assert.That(GetAttributeValue(survivingStranded!, ctx.MvDescriptionAttributeId), Is.Null,
                "the residue pass must withdraw the stranded value by provenance");
            Assert.That(result.ResidueValuesRecalled, Is.GreaterThanOrEqualTo(1),
                "the run must account for the residue recall");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Null,
                "the Connected System must be deleted as the run's final step");
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_RecallDisabledObjectType_ResiduePassKeepsContributedValuesAsync()
    {
        // The Object Type's "Remove contributed attributes on obsoletion" is off, so deprovisioning must leave
        // the values it contributed in place, exactly as disconnecting the object through a synchronisation
        // would (PRD decision 3: honour the setting unchanged). The per-object pass keeps them with their
        // provenance intact, which is precisely what the residue pass selects on; it must not then recall
        // them by provenance, overriding the policy the per-object pass just honoured.
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        var hrType = SyncRepo.ConnectedSystemObjects.Values.First(c => c.ConnectedSystemId == ctx.Hr.Id).Type;
        hrType.RemoveContributedAttributesOnObsoletion = false;
        await RunFullSyncAsync(ctx.Hr);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);

        var (task, _) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetAttributeValue(mvo, ctx.MvDescriptionAttributeId)?.StringValue, Is.EqualTo(HrDescription),
                "recall is off for the Object Type, so the contributed Description must be kept");
            Assert.That(GetAttributeValue(mvo, ctx.MvDisplayNameAttributeId)?.StringValue, Is.EqualTo("John Smith"),
                "recall is off for the Object Type, so the contributed DisplayName must be kept");
            Assert.That(result.ResidueValuesRecalled, Is.Zero,
                "the residue pass must not recall values the Object Type's policy keeps");
            Assert.That(result.AttributesCleared, Is.Zero,
                "no value may be cleared when recall is off");
            Assert.That(SyncRepo.PendingExports.Values.Any(pe => pe.ConnectedSystemObjectId == targetCso.Id), Is.False,
                "kept values change nothing downstream, so no Pending Export may be staged to the target");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Null,
                "the Connected System must be deleted as the run's final step");
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_ResidueRuleWithUnresolvableObjectType_FailsHardAndStaysFencedAsync()
    {
        // The residue pass must know an import rule's Object Type to know whether its values are protected by
        // policy. A rule naming a type the system does not have is corrupt configuration; recalling by
        // provenance regardless could withdraw values the policy protects, which cannot be undone, so the run
        // must stop and leave the system fenced for investigation rather than guess.
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);

        var (task, _) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        // Corrupt the rule only now, after the per-object pass's inputs are settled, so the failure can only come
        // from the residue pass's policy lookup.
        task.CheckpointPhase = SynchronisedDeprovisioningPhase.ResiduePass;
        ctx.HrImportRule.ConnectedSystemObjectType = null!;
        ctx.HrImportRule.ConnectedSystemObjectTypeId = int.MaxValue;

        var ex = Assert.ThrowsAsync<InvalidDataException>(() => Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task));

        var system = await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("refusing to recall by provenance"));
            Assert.That(system, Is.Not.Null, "the system must survive a failed run");
            Assert.That(system!.Status, Is.EqualTo(ConnectedSystemStatus.Deleting), "and stay fenced");
            Assert.That(GetAttributeValue(SyncRepo.MetaverseObjects.Values.Single(), ctx.MvDescriptionAttributeId), Is.Not.Null,
                "nothing may be recalled when the policy cannot be read");
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Executor: failure and resumability
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_FailurePartway_SystemStaysFencedAndConsistentAsync()
    {
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        FailingSyncRepo.ThrowOnUpdateMetaverseObjects = true;

        // The executor must fail fast and hard; the Worker's dispatch boundary then fails the Activity,
        // mirrored here (the same contract Worker.cs applies to every queued task type).
        InvalidOperationException? thrown = null;
        try
        {
            await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }
        Assert.That(thrown, Is.Not.Null, "a mid-batch persistence failure must propagate, never be swallowed");
        await Jim.Activities.FailActivityWithErrorAsync(activity, thrown!);

        var persistedSystem = await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistedSystem, Is.Not.Null, "the Connected System must survive a failed run");
            Assert.That(persistedSystem!.Status, Is.EqualTo(ConnectedSystemStatus.Deleting),
                "the fence must hold after a failure so nothing synchronises a half-deprovisioned system");
            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Any(c => c.ConnectedSystemId == ctx.Hr.Id),
                Is.True, "the unflushed batch's Connected System Objects must survive for the retry");
            Assert.That(task.CheckpointPhase, Is.Null,
                "no checkpoint may be recorded for a batch that did not complete");
            Assert.That(activity.Status, Is.EqualTo(ActivityStatus.FailedWithError));
            Assert.That(activity.ErrorMessage, Does.Contain("Simulated database failure"));
        }
    }

    [Test]
    public async Task ExecuteSynchronisedDeprovisioningAsync_ResumeFromCheckpoint_SkipsCompletedWorkWithoutDoubleStagingAsync()
    {
        // Two HR objects, each projecting its own Metaverse Object, both provisioned to the target system.
        // Simulate a worker crash after the first object's batch completed: its Connected System Object is
        // deleted, its values are recalled, its export is staged, and the checkpoint records it. The resumed
        // run must process ONLY the second object, and the first object's target must not gain a second
        // staged export.
        var ctx = await SetUpTwoObjectsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        SimulateAllTargetExportsExecuted(ctx.Target);

        var hrCsos = SyncRepo.ConnectedSystemObjects.Values
            .Where(c => c.ConnectedSystemId == ctx.Hr.Id)
            .OrderBy(c => c.Id)
            .ToList();
        Assert.That(hrCsos, Has.Count.EqualTo(2), "precondition: two HR Connected System Objects");
        var processedCso = hrCsos[0];
        var processedMvo = processedCso.MetaverseObject!;
        var processedTargetCso = SyncRepo.ConnectedSystemObjects.Values
            .Single(c => c.ConnectedSystemId == ctx.Target.Id && c.MetaverseObjectId == processedMvo.Id);

        // Simulate the first object's completed batch: values recalled, join broken, CSO deleted,
        // export staged, checkpoint persisted.
        foreach (var recalled in processedMvo.AttributeValues.Where(av => av.ContributedBySystemId == ctx.Hr.Id).ToList())
            processedMvo.AttributeValues.Remove(recalled);
        processedMvo.ConnectedSystemObjects.Remove(processedCso);
        processedCso.MetaverseObject = null;
        processedCso.MetaverseObjectId = null;
        await SyncRepo.DeleteConnectedSystemObjectsAsync(new List<ConnectedSystemObject> { processedCso });
        var preStagedExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = ctx.Target.Id,
            ConnectedSystemObjectId = processedTargetCso.Id,
            ChangeType = PendingExportChangeType.Update,
            Status = PendingExportStatus.Pending
        };
        await SyncRepo.CreatePendingExportsAsync(new List<PendingExport> { preStagedExport });

        var (task, activity) = await FenceSystemAndBuildTaskAsync(ctx.Hr);
        task.CheckpointPhase = SynchronisedDeprovisioningPhase.ObjectPass;
        task.CheckpointConnectedSystemObjectId = processedCso.Id;

        var result = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);

        var exportsForProcessedTarget = SyncRepo.PendingExports.Values
            .Where(pe => pe.ConnectedSystemObjectId == processedTargetCso.Id)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConnectedSystemObjectsProcessed, Is.EqualTo(1),
                "the resumed run must process only the object after the checkpoint");
            Assert.That(exportsForProcessedTarget, Has.Count.EqualTo(1),
                "the already-processed object's target must not gain a second staged export");
            Assert.That(DbContext.ActivityRunProfileExecutionItems.Count(rpei => rpei.ActivityId == activity.Id),
                Is.EqualTo(1), "only the resumed object gets a per-object result");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Null,
                "the resumed run must still complete the deletion");
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Immediate mode characterisation
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task DeleteAsync_ImmediateMode_DoesNotQueueDeprovisioningTaskAsync()
    {
        // Characterisation: the flag left at its default keeps today's decision shape. The in-memory
        // harness cannot execute the full raw-SQL bulk delete, so this pins the decision plumbing: no
        // worker task carries the deprovisioning flag, and small systems stay on the synchronous path
        // (asserted via the absence of any queued task).
        var system = await CreateConnectedSystemAsync("HR Source");
        var user = await CreateAdministratorAsync();

        await Jim.ConnectedSystems.DeleteAsync(system.Id, user);

        Assert.That(DbContext.DeleteConnectedSystemWorkerTasks.Any(t => t.SynchronisedDeprovisioning), Is.False,
            "immediate mode must never queue a deprovisioning task");
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Failed-run exits (#809, Phase 3): retry (re-issue the deprovisioning delete on a fenced system) and
    // finish-immediately (issue the immediate delete on a fenced system). There is deliberately no
    // un-fencing abort: a half-deprovisioned system never returns to service.
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task DeleteAsync_DeprovisioningModeOnFencedSystemWithPersistedTask_AttachesToItWithoutQueuingASecondAsync()
    {
        // A worker crash leaves the deprovisioning task persisted with its checkpoint; startup recovery
        // re-queues it. A retry issued then must attach to that task (reporting its ids) rather than
        // queue a second run against the same system.
        var system = await CreateConnectedSystemAsync("HR Source");
        var user = await CreateAdministratorAsync();
        var (task, activity) = await FenceSystemAndBuildTaskAsync(system);
        var checkpointCsoId = Guid.NewGuid();
        task.CheckpointPhase = SynchronisedDeprovisioningPhase.ObjectPass;
        task.CheckpointConnectedSystemObjectId = checkpointCsoId;
        DbContext.DeleteConnectedSystemWorkerTasks.Add(task);
        await DbContext.SaveChangesAsync();

        var result = await Jim.ConnectedSystems.DeleteAsync(system.Id, user, synchronisedDeprovisioning: true);

        var persistedTask = DbContext.DeleteConnectedSystemWorkerTasks.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True, "the retry must be accepted, not refused");
            Assert.That(result.Outcome, Is.EqualTo(DeletionOutcome.QueuedAsBackgroundJob));
            Assert.That(result.WorkerTaskId, Is.EqualTo(task.Id), "the retry must report the persisted task, not a new one");
            Assert.That(result.ActivityId, Is.EqualTo(activity.Id));
            Assert.That(persistedTask.Id, Is.EqualTo(task.Id), "no second task may be queued");
            Assert.That(persistedTask.CheckpointPhase, Is.EqualTo(SynchronisedDeprovisioningPhase.ObjectPass),
                "the persisted checkpoint must be left intact for the resumed run");
            Assert.That(persistedTask.CheckpointConnectedSystemObjectId, Is.EqualTo(checkpointCsoId));
        }
    }

    [Test]
    public async Task DeleteAsync_DeprovisioningModeOnFencedSystemAfterFailedRun_QueuesRetryThatResumesAsync()
    {
        // A failed run's task row is deleted at the worker's dispatch boundary, so the retry queues a
        // fresh deprovisioning task. The run still resumes from where the data stands rather than
        // re-running in full: completed batches deleted their Connected System Objects, so only the
        // remainder is processed, and the already-processed object's target gains no second export.
        var ctx = await SetUpTwoObjectsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        SimulateAllTargetExportsExecuted(ctx.Target);

        var hrCsos = SyncRepo.ConnectedSystemObjects.Values
            .Where(c => c.ConnectedSystemId == ctx.Hr.Id)
            .OrderBy(c => c.Id)
            .ToList();
        Assert.That(hrCsos, Has.Count.EqualTo(2), "precondition: two HR Connected System Objects");
        var processedCso = hrCsos[0];
        var processedMvo = processedCso.MetaverseObject!;
        var processedTargetCso = SyncRepo.ConnectedSystemObjects.Values
            .Single(c => c.ConnectedSystemId == ctx.Target.Id && c.MetaverseObjectId == processedMvo.Id);

        // Simulate the first object's completed batch (as the failed run left it): values recalled, join
        // broken, Connected System Object deleted, export staged.
        foreach (var recalled in processedMvo.AttributeValues.Where(av => av.ContributedBySystemId == ctx.Hr.Id).ToList())
            processedMvo.AttributeValues.Remove(recalled);
        processedMvo.ConnectedSystemObjects.Remove(processedCso);
        processedCso.MetaverseObject = null;
        processedCso.MetaverseObjectId = null;
        await SyncRepo.DeleteConnectedSystemObjectsAsync(new List<ConnectedSystemObject> { processedCso });
        var preStagedExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = ctx.Target.Id,
            ConnectedSystemObjectId = processedTargetCso.Id,
            ChangeType = PendingExportChangeType.Update,
            Status = PendingExportStatus.Pending
        };
        await SyncRepo.CreatePendingExportsAsync(new List<PendingExport> { preStagedExport });

        // Fence the system with no persisted task, exactly as a failed run leaves it.
        await FenceSystemAsync(ctx.Hr);
        var user = await CreateAdministratorAsync();

        var result = await Jim.ConnectedSystems.DeleteAsync(ctx.Hr.Id, user, synchronisedDeprovisioning: true);

        var retryTask = DbContext.DeleteConnectedSystemWorkerTasks.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True, "the retry must re-queue, not refuse");
            Assert.That(result.Outcome, Is.EqualTo(DeletionOutcome.QueuedAsBackgroundJob));
            Assert.That(retryTask.SynchronisedDeprovisioning, Is.True);
        }

        var runResult = await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(retryTask);

        var exportsForProcessedTarget = SyncRepo.PendingExports.Values
            .Where(pe => pe.ConnectedSystemObjectId == processedTargetCso.Id)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runResult.ConnectedSystemObjectsProcessed, Is.EqualTo(1),
                "the retried run must process only the remaining object, not re-run in full");
            Assert.That(exportsForProcessedTarget, Has.Count.EqualTo(1),
                "the already-processed object's target must not gain a second staged export");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Null,
                "the retried run must complete the deletion");
        }
    }

    [Test]
    public async Task DeleteAsync_ImmediateModeOnFencedSystem_FinishesDeletionAndRecordsAbandonmentAsync()
    {
        // Finish-immediately: the immediate delete on a fenced system abandons the remaining
        // deprovisioning work and completes the deletion, keeping the remaining contributed data
        // (unrecallable) and recording the abandonment on the Activity.
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        var hrCso = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Hr.Id);
        var mvo = hrCso.MetaverseObject!;
        Assert.That(GetAttributeValue(mvo, ctx.MvDescriptionAttributeId), Is.Not.Null,
            "precondition: HR contributed the description value");

        await FenceSystemAsync(ctx.Hr);
        var user = await CreateAdministratorAsync();

        var result = await Jim.ConnectedSystems.DeleteAsync(ctx.Hr.Id, user, synchronisedDeprovisioning: false);

        var deleteActivity = DbContext.Activities.Single(a =>
            a.TargetType == ActivityTargetType.ConnectedSystem && a.TargetOperationType == ActivityTargetOperationType.Delete);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True, "finish-immediately must proceed, not refuse");
            Assert.That(result.Outcome, Is.EqualTo(DeletionOutcome.CompletedImmediately));
            Assert.That(await DbContext.ConnectedSystems.FindAsync(ctx.Hr.Id), Is.Null,
                "the deletion must complete");
            Assert.That(deleteActivity.Message, Does.Contain("abandoned"),
                "the Activity must record that a deprovisioning run was abandoned partway");
            Assert.That(GetAttributeValue(mvo, ctx.MvDescriptionAttributeId), Is.Not.Null,
                "the remaining contributed value must be kept, not recalled");
        }
    }

    [Test]
    public async Task DeleteAsync_ImmediateModeOnFencedSystemWithQueuedTask_CancelsTheQueuedRunAndFinishesAsync()
    {
        // Finish-immediately issued while the deprovisioning task is still queued (not yet started):
        // the queued run is cancelled and the deletion completed.
        var system = await CreateConnectedSystemAsync("HR Source");
        var user = await CreateAdministratorAsync();
        var queued = await Jim.ConnectedSystems.DeleteAsync(system.Id, user, synchronisedDeprovisioning: true);
        Assert.That(queued.Outcome, Is.EqualTo(DeletionOutcome.QueuedAsBackgroundJob), "precondition: a deprovisioning run queued");

        var result = await Jim.ConnectedSystems.DeleteAsync(system.Id, user, synchronisedDeprovisioning: false);

        var cancelledActivity = await DbContext.Activities.FindAsync(queued.ActivityId!.Value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.Outcome, Is.EqualTo(DeletionOutcome.CompletedImmediately));
            Assert.That(DbContext.DeleteConnectedSystemWorkerTasks.Any(), Is.False,
                "the queued deprovisioning task must be cancelled and removed");
            Assert.That(cancelledActivity, Is.Not.Null);
            Assert.That(cancelledActivity!.Status, Is.EqualTo(ActivityStatus.Cancelled),
                "the abandoned run's Activity must be cancelled, never left in progress");
            Assert.That(await DbContext.ConnectedSystems.FindAsync(system.Id), Is.Null,
                "the deletion must complete");
        }
    }

    [Test]
    public async Task DeleteAsync_ImmediateModeOnFencedSystemWithProcessingTask_RefusesAsync()
    {
        // A deprovisioning run actively executing cannot be raced by an immediate bulk delete; the
        // finish-immediately exit applies to a failed or queued run, not a live one.
        var system = await CreateConnectedSystemAsync("HR Source");
        var user = await CreateAdministratorAsync();
        var (task, _) = await FenceSystemAndBuildTaskAsync(system);
        task.Status = WorkerTaskStatus.Processing;
        DbContext.DeleteConnectedSystemWorkerTasks.Add(task);
        await DbContext.SaveChangesAsync();

        var result = await Jim.ConnectedSystems.DeleteAsync(system.Id, user, synchronisedDeprovisioning: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("currently executing"));
            Assert.That(await DbContext.ConnectedSystems.FindAsync(system.Id), Is.Not.Null, "the system must survive");
        }
    }

    [Test]
    public async Task DeleteAsync_DeprovisioningModeOnFencedSystemWithQueuedImmediateTask_RefusesAsync()
    {
        // A queued immediate deletion will complete without deprovisioning; a deprovisioning retry
        // cannot supersede it, and silently attaching to it would misreport the mode.
        var system = await CreateConnectedSystemAsync("HR Source");
        var user = await CreateAdministratorAsync();
        var (task, _) = await FenceSystemAndBuildTaskAsync(system);
        task.SynchronisedDeprovisioning = false;
        DbContext.DeleteConnectedSystemWorkerTasks.Add(task);
        await DbContext.SaveChangesAsync();

        var result = await Jim.ConnectedSystems.DeleteAsync(system.Id, user, synchronisedDeprovisioning: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("immediate deletion is already queued"));
            Assert.That(DbContext.DeleteConnectedSystemWorkerTasks.Count(), Is.EqualTo(1), "nothing new may be queued");
        }
    }
}
