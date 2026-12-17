// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// An export Synchronisation Rule on a SURVIVING Connected System loses a Metaverse Object from its scope because another
/// Connected System is deleted through Synchronised Deprovisioning (the deleted system's values are recalled, or its
/// connection to the Metaverse Object is lost). Each test pairs the deletion with an ordinary synchronisation for the same scope
/// exit (the control), so a red deletion test is a divergence from synchronisation, not a wrong expectation: the rule's
/// Out-of-Scope Action "Recall this rule's values" must stage the clears on the surviving account's Pending Export and record
/// them on the Activity, and whatever the rule had queued and not exported must be withdrawn. The deletion preview must agree
/// with the run.
/// </summary>
/// <remarks>
/// State is produced by real synchronisation runs (HR projects, the survivors' rules provision and write the account, the
/// Pending Exports are applied to the account as the target's export would). Nothing is hand-seeded.
/// </remarks>
[TestFixture]
public class ConnectedSystemDeletionExportRuleScopeExitWorkflowTests : SynchronisedDeprovisioningTestBase
{
    private enum AddOnScope
    {
        /// <summary>The add-on rule covers everyone, so only the base rule's scope can move.</summary>
        None,

        /// <summary>In scope while the Metaverse Object's EmployeeId starts with "EMP".</summary>
        EmployeeIdStartsWithEmp,

        /// <summary>In scope while the identity holds a Connected System Object of the HR Object Type (a connection criterion).</summary>
        ConnectionToHr
    }

    private sealed record Arrangement(ConnectedSystem Hr, ConnectedSystemObject JaneHrObject, ConnectedSystem Ad, SyncRule Base, SyncRule AddOn,
        ConnectedSystemObjectType HrType, SyncRule HrImport);

    // ------------------------------------------------------------------------------------------------------------------
    // Variant A: attribute scope. The add-on rule (writes EmployeeId) leaves scope because HR's EmployeeId is recalled; the
    // base rule keeps managing the account.
    // ------------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Control_FullSync_AddOnRuleSetToRecallLeavesScopeOnAttributeChange_StagesClearAndRecordsRecallAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp);
        SetHrValue(a, "EmployeeId", "XYZ9");
        await ModifyCsoAsync(a.JaneHrObject);

        var activity = await RunSyncAsync(a.Hr, "Out of scope");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClearedAttributeNames(a), Does.Contain("EmployeeId"), "precondition (control): synchronisation stages the clear");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled),
                "precondition (control): synchronisation records Values recalled");
        }
    }

    [Test]
    public async Task Deletion_AddOnRuleOnSurvivingSystemSetToRecallLeavesScopeBecauseTheDeletedSystemsValueIsRecalled_StagesTheClearAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp);
        await ExecuteDeletionAsync(a);

        Assert.That(ClearedAttributeNames(a), Does.Contain("EmployeeId"),
            "the account's EmployeeId, which only the departed add-on rule wrote, is cleared on its Pending Export as synchronisation does");
    }

    [Test]
    public async Task Deletion_AddOnRuleOnSurvivingSystemSetToRecallLeavesScope_RecordsValuesRecalledOnTheActivityAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp);
        var activity = await ExecuteDeletionAsync(a);

        Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled),
            "the run records Values recalled, naming the rule, as a synchronisation does");
    }

    [Test]
    public async Task Deletion_AddOnRuleSetToLeaveValuesLeavesScope_StagesNoClearAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.EmployeeIdStartsWithEmp);
        await ExecuteDeletionAsync(a);

        Assert.That(ClearedAttributeNames(a), Does.Not.Contain("EmployeeId"),
            "Leave the values in place stages no clear for the add-on rule's attribute (guard: the other variants are not red for the wrong reason)");
    }

    [Test]
    public async Task PreviewEqualsExecution_AddOnRuleSetToRecallLeavesScopeBecauseTheDeletedSystemsValueIsRecalledAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp);
        var account = AdAccount(a);

        var previewed = UpdatedAttributes(await PreviewAsync(a.Hr), account.Id);
        await ExecuteDeletionAsync(a);
        var executed = StagedAttributeNames(a);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(previewed, Is.EquivalentTo(executed), "the preview and the run stage the same attributes on the account");
            Assert.That(previewed, Does.Contain("EmployeeId"), "and the preview says the recall's clear would be staged");
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // Variant A2: what the departing rule had queued and not exported.
    // ------------------------------------------------------------------------------------------------------------------

    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    public async Task Control_FullSync_AddOnRuleLeavesScopeWithAQueuedChange_NoChangeOfTheRuleStaysQueuedAsync(OutboundOutOfScopeAction action)
    {
        var a = await ArrangeAsync(action, AddOnScope.EmployeeIdStartsWithEmp);
        await QueueAddOnChangeAsync(a);
        Assert.That(QueuedAddOnChanges(a), Is.Not.Empty, "arrange: the add-on rule has an unexported change queued, by a real synchronisation");

        SetHrValue(a, "EmployeeId", "XYZ9");
        await ModifyCsoAsync(a.JaneHrObject);
        await RunSyncAsync(a.Hr, "Out of scope");

        Assert.That(QueuedAddOnChanges(a).Select(Describe), Is.Empty, "precondition (control): synchronisation withdraws the departed rule's queued change");
    }

    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    public async Task Deletion_AddOnRuleOnSurvivingSystemLeavesScopeWithAQueuedChange_NoChangeOfTheRuleStaysQueuedAsync(OutboundOutOfScopeAction action)
    {
        var a = await ArrangeAsync(action, AddOnScope.EmployeeIdStartsWithEmp);
        await QueueAddOnChangeAsync(a);
        Assert.That(QueuedAddOnChanges(a), Is.Not.Empty, "arrange: the add-on rule has an unexported change queued, by a real synchronisation");

        await ExecuteDeletionAsync(a);

        Assert.That(QueuedAddOnChanges(a).Where(c => c.StringValue == "EMP002").Select(Describe), Is.Empty,
            "the value the add-on rule queued is withdrawn when the deletion takes the identity out of its scope");
    }

    [Test]
    public async Task Deletion_AddOnRuleOnSurvivingSystemLeavesScopeWithAQueuedChange_RecordsTheWithdrawalOnTheActivityAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.EmployeeIdStartsWithEmp);
        await QueueAddOnChangeAsync(a);

        var activity = await ExecuteDeletionAsync(a);

        Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn),
            "the run records Pending Export changes withdrawn for the departing rule");
    }

    [Test]
    public async Task PreviewEqualsExecution_AddOnRuleLeavesScopeWithAQueuedChange_PreviewStatesTheWithdrawalAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.EmployeeIdStartsWithEmp);
        await QueueAddOnChangeAsync(a);
        var account = AdAccount(a);

        var deltas = await PreviewAsync(a.Hr);
        var previewedWithdrawn = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn &&
                                                   d.ConnectedSystemObjectId == account.Id).Select(d => d.AttributeName).ToList();
        var activity = await ExecuteDeletionAsync(a);
        var executedWithdrawn = OutcomeTypes(activity).Contains(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(executedWithdrawn, Is.EqualTo(previewedWithdrawn.Count > 0), "the preview states a withdrawal exactly when the run records one");
            Assert.That(previewedWithdrawn, Does.Contain("EmployeeId"), "the preview names the withdrawn change");
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // Variant B: connection scope. The identity's only connection to HR's Object Type goes; no attribute is recalled
    // (the Object Type keeps its contributed values), so scope moves with no Metaverse attribute change at all.
    // ------------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Control_FullSync_AddOnRuleSetToRecallLeavesScopeBecauseTheConnectionIsLost_StagesClearAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.ConnectionToHr, recallOnObsoletion: false);
        a.JaneHrObject.Status = ConnectedSystemObjectStatus.Obsolete;
        await ModifyCsoAsync(a.JaneHrObject);

        await RunSyncAsync(a.Hr, "Obsolete");

        Assert.That(ClearedAttributeNames(a), Does.Contain("EmployeeId"), "precondition (control): synchronisation stages the clear when the connection is lost");
    }

    [Test]
    public async Task Control_FullSync_AddOnRuleLeavesScopeBecauseTheConnectionIsLostWithAQueuedChange_NoChangeOfTheRuleStaysQueuedAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.ConnectionToHr, recallOnObsoletion: false);
        await QueueAddOnChangeAsync(a);
        Assert.That(QueuedAddOnChanges(a), Is.Not.Empty, "arrange: the add-on rule has an unexported change queued, by a real synchronisation");

        a.JaneHrObject.Status = ConnectedSystemObjectStatus.Obsolete;
        await ModifyCsoAsync(a.JaneHrObject);
        await RunSyncAsync(a.Hr, "Obsolete");

        Assert.That(QueuedAddOnChanges(a).Select(Describe), Is.Empty, "precondition (control): synchronisation withdraws the departed rule's queued change");
    }

    [Test]
    public async Task Deletion_AddOnRuleSetToRecallLeavesScopeBecauseTheConnectionIsLost_StagesTheClearAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.ConnectionToHr, recallOnObsoletion: false);
        var activity = await ExecuteDeletionAsync(a);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClearedAttributeNames(a), Does.Contain("EmployeeId"), "the clear is staged");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "and recorded");
        }
    }

    [Test]
    public async Task Deletion_AddOnRuleLeavesScopeBecauseTheConnectionIsLostWithAQueuedChange_NoChangeOfTheRuleStaysQueuedAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.ConnectionToHr, recallOnObsoletion: false);
        await QueueAddOnChangeAsync(a);
        Assert.That(QueuedAddOnChanges(a), Is.Not.Empty, "arrange: the add-on rule has an unexported change queued, by a real synchronisation");

        await ExecuteDeletionAsync(a);

        Assert.That(QueuedAddOnChanges(a).Select(Describe), Is.Empty, "the departed rule's queued change is withdrawn");
    }

    // ------------------------------------------------------------------------------------------------------------------
    // Variant D: hand-off. The base rule that manages the account leaves scope (its DisplayName scope fails once HR's DisplayName
    // is recalled); the add-on rule, which also provisions, takes the account over.
    // ------------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Control_FullSync_ManagingRuleSetToRecallHandsTheAccountOver_ClearsWhatOnlyItWroteAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true);
        SetHrValue(a, "DisplayName", "Jane Doe");
        await ModifyCsoAsync(a.JaneHrObject);

        await RunSyncAsync(a.Hr, "Out of scope");

        Assert.That(AdAccount(a).JoinSyncRuleId, Is.EqualTo(a.AddOn.Id), "precondition (control): the account was handed over");
        Assert.That(ClearedAttributeNames(a), Does.Contain("DisplayName"), "precondition (control): synchronisation clears what only the departed managing rule wrote");
    }

    [Test]
    public async Task Deletion_ManagingRuleOnSurvivingSystemSetToRecallHandsTheAccountOver_ClearsWhatOnlyItWroteAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true);
        var activity = await ExecuteDeletionAsync(a);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(a).JoinSyncRuleId, Is.EqualTo(a.AddOn.Id), "the account is handed to the rule still covering the identity");
            Assert.That(ClearedAttributeNames(a), Does.Contain("DisplayName"), "what only the departed managing rule wrote is cleared");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // Fair controls: the object leaves through an ordinary synchronisation as it does in real life (it is deleted in the source,
    // so its Connected System Object is obsoleted, imported and synchronised), which recalls what it contributed. The deletion
    // must produce what these produce. (An obsoleted object's own item does not carry the export outcomes in a synchronisation,
    // which records them only on an item registered for the Metaverse Object, so these controls assert the staged state.)
    // ------------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Control_FullSync_ObsoletedHrObjectRecallsEmployeeIdAndTheAddOnRuleSetToRecallLeavesScope_StagesClearAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        a.JaneHrObject.Status = ConnectedSystemObjectStatus.Obsolete;
        await ModifyCsoAsync(a.JaneHrObject);

        await RunSyncAsync(a.Hr, "Obsolete");

        Assert.That(ClearedAttributeNames(a), Does.Contain("EmployeeId"), "precondition (control): synchronisation stages the clear");
    }

    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    public async Task Control_FullSync_ObsoletedHrObjectTakesTheAddOnRuleOutOfScopeWithAQueuedChange_WithdrawsItAsync(OutboundOutOfScopeAction action)
    {
        var a = await ArrangeAsync(action, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await QueueAddOnChangeAsync(a);
        Assert.That(QueuedAddOnChanges(a), Is.Not.Empty, "arrange: the add-on rule has an unexported change queued, by a real synchronisation");

        a.JaneHrObject.Status = ConnectedSystemObjectStatus.Obsolete;
        await ModifyCsoAsync(a.JaneHrObject);
        await RunSyncAsync(a.Hr, "Obsolete");

        Assert.That(QueuedAddOnChanges(a).Where(c => c.StringValue == "EMP002").Select(Describe), Is.Empty,
            "precondition (control): synchronisation withdraws the departed rule's queued change");
    }

    [Test]
    public async Task Control_FullSync_ObsoletedHrObjectTakesTheManagingRuleOutOfScope_HandsTheAccountOverAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true, adHasImportRule: true);
        a.JaneHrObject.Status = ConnectedSystemObjectStatus.Obsolete;
        await ModifyCsoAsync(a.JaneHrObject);

        await RunSyncAsync(a.Hr, "Obsolete");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(a).JoinSyncRuleId, Is.EqualTo(a.AddOn.Id), "precondition (control): the account was handed over");
            Assert.That(ClearedAttributeNames(a), Does.Contain("DisplayName"), "precondition (control): synchronisation clears what only the departed managing rule wrote");
        }
    }

    [Test]
    public async Task Deletion_ManagingRuleOnSurvivingSystemLeavesScope_RecordsTheHandOverOnTheActivityAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true);
        var activity = await ExecuteDeletionAsync(a);

        Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule),
            "the run records the hand-over, naming the rule that took the account over, as a synchronisation does");
    }

    [Test]
    public async Task PreviewEqualsExecution_ManagingRuleLeavesScope_PreviewStatesTheHandOverAndTheClearAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true);
        var account = AdAccount(a);

        var deltas = await PreviewAsync(a.Hr);
        var previewedHandOver = deltas.Any(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule &&
                                                d.ConnectedSystemObjectId == account.Id);
        var previewedRecall = deltas.Any(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled &&
                                              d.ConnectedSystemObjectId == account.Id);
        var activity = await ExecuteDeletionAsync(a);
        var executed = OutcomeTypes(activity);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(previewedHandOver, Is.EqualTo(executed.Contains(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule)),
                "the preview states a hand-over exactly when the run records one");
            Assert.That(previewedRecall, Is.EqualTo(executed.Contains(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled)),
                "the preview states a recall exactly when the run records one");
            Assert.That(previewedHandOver, Is.True, "and the run does hand the account over");
        }
    }

    [Test]
    public async Task PreviewEqualsExecution_AddOnRuleLeavesScopeBecauseTheConnectionIsLost_PreviewStatesTheClearAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.ConnectionToHr, recallOnObsoletion: false);
        var account = AdAccount(a);

        var previewed = UpdatedAttributes(await PreviewAsync(a.Hr), account.Id);
        await ExecuteDeletionAsync(a);
        var executed = StagedAttributeNames(a);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(previewed, Is.EquivalentTo(executed), "the preview and the run stage the same attributes on the account");
            Assert.That(previewed, Does.Contain("EmployeeId"), "and the preview says the recall's clear would be staged");
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // Arrangement and helpers
    // ------------------------------------------------------------------------------------------------------------------

    private async Task<Arrangement> ArrangeAsync(OutboundOutOfScopeAction action, AddOnScope addOnScope, bool recallOnObsoletion = true,
        bool addOnProvisions = false, bool baseScopedOnDisplayName = false, bool adHasImportRule = false)
    {
        var mvType = await CreateMvObjectTypeAsync("Person");
        var mvDisplayName = mvType.Attributes.First(x => x.Name == "DisplayName");
        var mvEmployeeId = mvType.Attributes.First(x => x.Name == "EmployeeId");

        var hr = await CreateConnectedSystemAsync("HR");
        var hrType = await CreateCsoTypeAsync(hr.Id, "User",
        [
            new ConnectedSystemObjectTypeAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true }
        ]);
        hrType.RemoveContributedAttributesOnObsoletion = recallOnObsoletion;
        var hrImport = await CreateImportSyncRuleAsync(hr.Id, hrType, mvType, "HR Import");
        hrImport.AttributeFlowRules.Add(BuildDirectImportMapping(hrImport, mvDisplayName, hrType.Attributes.Single(x => x.Name == "DisplayName")));
        hrImport.AttributeFlowRules.Add(BuildDirectImportMapping(hrImport, mvEmployeeId, hrType.Attributes.Single(x => x.Name == "EmployeeId")));
        var jane = await CreateCsoAsync(hr.Id, hrType, "Jane Smith", "EMP001");

        var ad = await CreateConnectedSystemAsync("AD");
        var adType = await CreateCsoTypeAsync(ad.Id, "user",
        [
            new ConnectedSystemObjectTypeAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true }
        ]);
        // A second import source for the Person type: while one remains, a synchronisation recalls what an obsoleted object
        // contributed (#1570); with HR the only source it keeps the values as last known state, which is not what a deletion does.
        if (adHasImportRule)
            await CreateImportSyncRuleAsync(ad.Id, adType, mvType, "AD Import");
        var baseRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Base Accounts");
        AddExportFlow(baseRule, adType, "DisplayName", mvDisplayName);
        var addOn = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Manager Attributes", enableProvisioning: addOnProvisions);
        AddExportFlow(addOn, adType, "EmployeeId", mvEmployeeId);
        addOn.OutboundOutOfScopeAction = action;
        baseRule.OutboundOutOfScopeAction = action;

        switch (addOnScope)
        {
            case AddOnScope.EmployeeIdStartsWithEmp:
                addOn.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria { MetaverseAttribute = mvEmployeeId, ComparisonType = SearchComparisonType.StartsWith, StringValue = "EMP", CaseSensitive = true }]
                });
                break;
            case AddOnScope.ConnectionToHr:
                addOn.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria { ConnectedObjectType = hrType, ConnectedObjectTypeId = hrType.Id, ComparisonType = SearchComparisonType.HasValue }]
                });
                break;
        }

        if (baseScopedOnDisplayName)
        {
            baseRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
            {
                Type = SearchGroupType.All,
                Criteria = [new SyncRuleScopingCriteria { MetaverseAttribute = mvDisplayName, ComparisonType = SearchComparisonType.Equals, StringValue = "Jane Smith", CaseSensitive = true }]
            });
        }

        // Rules created since coverage recording began; each sends everything when it starts covering an account.
        baseRule.CoverageRecordedAt = DateTime.UtcNow;
        addOn.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        var arrangement = new Arrangement(hr, jane, ad, baseRule, addOn, hrType, hrImport);

        // Real synchronisation provisions the account; applying its Pending Exports is what the target's export does.
        await RunSyncAsync(hr, "Joiner");
        ApplyStagedExports(ad);
        return arrangement;
    }

    /// <summary>
    /// A real synchronisation in which the add-on rule, still in scope, queues an Update for the account that is not exported:
    /// HR's EmployeeId moves from EMP001 to EMP002.
    /// </summary>
    private async Task QueueAddOnChangeAsync(Arrangement a)
    {
        SetHrValue(a, "EmployeeId", "EMP002");
        await ModifyCsoAsync(a.JaneHrObject);
        await RunSyncAsync(a.Hr, "Queue a change");
    }

    private void SetHrValue(Arrangement a, string attributeName, string value) =>
        a.JaneHrObject.AttributeValues.Single(v => v.Attribute?.Name == attributeName).StringValue = value;

    private async Task<Activity> RunSyncAsync(ConnectedSystem system, string label)
    {
        var profile = await CreateRunProfileAsync(system.Id, label, ConnectedSystemRunType.FullSynchronisation);
        var reloaded = await ReloadEntityAsync(system);
        var activity = await CreateActivityAsync(reloaded.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, reloaded, profile, activity, new CancellationTokenSource())
            .PerformFullSyncAsync();
        return activity;
    }

    private async Task<Activity> ExecuteDeletionAsync(Arrangement a)
    {
        var (task, activity) = await FenceSystemAndBuildTaskAsync(a.Hr);
        await Jim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(task);
        return activity;
    }

    private async Task<List<PreviewDelta>> PreviewAsync(ConnectedSystem system)
    {
        var deltas = new List<PreviewDelta>();
        await foreach (var delta in Jim.ConnectedSystems.PreviewSynchronisedDeprovisioningAsync(system.Id))
            deltas.Add(delta);
        return deltas;
    }

    private static HashSet<string?> UpdatedAttributes(IEnumerable<PreviewDelta> deltas, Guid accountId) =>
        deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport && d.ConnectedSystemObjectId == accountId)
            .Select(d => d.AttributeName).ToHashSet();

    private ConnectedSystemObject AdAccount(Arrangement a) =>
        SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == a.Ad.Id);

    private IEnumerable<PendingExportAttributeValueChange> PendingChanges(Arrangement a) =>
        SyncRepo.PendingExports.Values
            .Where(pe => pe.ConnectedSystemObjectId == AdAccount(a).Id && pe.ChangeType == PendingExportChangeType.Update)
            .SelectMany(pe => pe.AttributeValueChanges);

    private HashSet<string?> StagedAttributeNames(Arrangement a) => PendingChanges(a).Select(c => c.Attribute?.Name).ToHashSet();

    /// <summary>The attributes a Pending Export on the account clears: a RemoveAll, or an all-null Update (how a single-valued attribute is cleared).</summary>
    private HashSet<string?> ClearedAttributeNames(Arrangement a) =>
        PendingChanges(a).Where(c => c.ChangeType == PendingExportAttributeChangeType.RemoveAll ||
                                     (c.ChangeType == PendingExportAttributeChangeType.Update && c.StringValue == null))
            .Select(c => c.Attribute?.Name).ToHashSet();

    private List<PendingExportAttributeValueChange> QueuedAddOnChanges(Arrangement a) =>
        PendingChanges(a)
            .Where(c => c.SyncRuleId == a.AddOn.Id && c.Status is PendingExportAttributeChangeStatus.Pending or PendingExportAttributeChangeStatus.ExportedNotConfirmed
                        && c.ChangeType is PendingExportAttributeChangeType.Add or PendingExportAttributeChangeType.Update
                        && c.StringValue != null)
            .ToList();

    private static string Describe(PendingExportAttributeValueChange change) =>
        $"{change.Attribute?.Name}={change.StringValue ?? "(null)"} [{change.ChangeType}, {change.Status}, rule {change.SyncRuleId}]";

    private static List<ActivityRunProfileExecutionItemSyncOutcomeType> OutcomeTypes(Activity activity)
    {
        var types = new List<ActivityRunProfileExecutionItemSyncOutcomeType>();
        void Walk(IEnumerable<ActivityRunProfileExecutionItemSyncOutcome> outcomes)
        {
            foreach (var outcome in outcomes)
            {
                types.Add(outcome.OutcomeType);
                Walk(outcome.Children);
            }
        }
        foreach (var item in activity.RunProfileExecutionItems)
            Walk(item.SyncOutcomes);
        return types;
    }

    private static void AddExportFlow(SyncRule rule, ConnectedSystemObjectType csoType, string csAttributeName, MetaverseAttribute source)
    {
        var target = csoType.Attributes.Single(x => x.Name == csAttributeName);
        rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = rule,
            SyncRuleId = rule.Id,
            TargetConnectedSystemAttribute = target,
            TargetConnectedSystemAttributeId = target.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttribute = source, MetaverseAttributeId = source.Id } }
        });
    }
}
