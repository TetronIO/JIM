// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Enums;
using JIM.Models.Preview;
using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using JIM.Application.Servers;
using JIM.Application;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// An object deleted at its source (its Connected System Object goes Obsolete on import, then a synchronisation processes the
/// obsoletion and breaks its join) takes the identity out of an export Synchronisation Rule's scope on another system while
/// another rule keeps the account. The synchronisation stages the scope-exit work; the Activity must also record what it did
/// (the rule's values recalled, its queued changes withdrawn, the account handed to a covering rule) on the obsoleted object's
/// own item, exactly as it does for an ordinary attribute-change scope exit.
/// </summary>
[TestFixture]
public class ObsoletedObjectExportRuleScopeExitWorkflowTests : ExportRuleScopeExitWorkflowTestBase
{
    public enum SyncKind
    {
        Full,
        Delta
    }

    [Test]
    public async Task ObsoletedHrObject_AddOnRuleSetToRecallLeavesScope_RecordsValuesRecalledOnTheActivityAsync([Values] SyncKind kind)
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await ObsoleteAsync(a);

        var activity = await RunAsync(a, kind);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClearedAttributeNames(a), Does.Contain("EmployeeId"), "precondition: the clear is staged");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
        }
    }

    [Test]
    public async Task Control_AttributeChange_AddOnRuleSetToRecallLeavesScopeWithAQueuedChange_RecordsNoWithdrawalAsync()
    {
        // The established behaviour the obsoletion must match: a recalling rule's queued change is replaced by the clear
        // it stages, not reported as withdrawn.
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp);
        await QueueAddOnChangeAsync(a);
        SetHrValue(a, "EmployeeId", "XYZ9");
        await ModifyCsoAsync(a.JaneHrObject);

        var activity = await RunSyncAsync(a.Hr, "Out of scope");

        Assert.That(OutcomeTypes(activity), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
    }

    [Test]
    public async Task ObsoletedHrObject_AddOnRuleSetToRecallLeavesScopeWithAQueuedChange_RecordsWhatAnAttributeChangeScopeExitRecordsAsync(
        [Values] SyncKind kind)
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await QueueAddOnChangeAsync(a);
        await ObsoleteAsync(a);

        var activity = await RunAsync(a, kind);

        var types = OutcomeTypes(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(QueuedAddOnChanges(a).Where(c => c.StringValue == "EMP002"), Is.Empty, "precondition: the queued change is gone");
            Assert.That(types, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            Assert.That(types, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
        }
    }

    [Test]
    public async Task ObsoletedHrObject_AddOnRuleSetToLeaveValuesLeavesScopeWithAQueuedChange_RecordsTheWithdrawalOnTheActivityAsync(
        [Values] SyncKind kind)
    {
        var action = OutboundOutOfScopeAction.LeaveValues;
        var a = await ArrangeAsync(action, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await QueueAddOnChangeAsync(a);
        Assert.That(QueuedAddOnChanges(a), Is.Not.Empty, "arrange: the add-on rule has an unexported change queued");
        await ObsoleteAsync(a);

        var activity = await RunAsync(a, kind);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(QueuedAddOnChanges(a).Where(c => c.StringValue == "EMP002"), Is.Empty, "precondition: the queued change is withdrawn");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
        }
    }

    [Test]
    public async Task ObsoletedHrObject_AddOnRuleLeavesScopeBecauseTheConnectionIsLost_RecordsValuesRecalledOnTheActivityAsync([Values] SyncKind kind)
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.ConnectionToHr, recallOnObsoletion: false);
        await ObsoleteAsync(a);

        var activity = await RunAsync(a, kind);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClearedAttributeNames(a), Does.Contain("EmployeeId"), "precondition: the clear is staged");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
        }
    }

    [Test]
    public async Task ObsoletedHrObject_ManagingRuleLeavesScope_RecordsTheHandOverOnTheActivityAsync([Values] SyncKind kind)
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true, adHasImportRule: true);
        await ObsoleteAsync(a);

        var activity = await RunAsync(a, kind);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(a).JoinSyncRuleId, Is.EqualTo(a.AddOn.Id), "precondition: the account was handed over");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
        }
    }

    [Test]
    public async Task ObsoletedHrObject_NoExportRuleLeavesScope_RecordsNoScopeExitOutcomesAsync([Values] SyncKind kind)
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, adHasImportRule: true);
        await ObsoleteAsync(a);

        var activity = await RunAsync(a, kind);

        var types = OutcomeTypes(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(types, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            Assert.That(types, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
            Assert.That(types, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
        }
    }

    [Test]
    public async Task ObsoletedHrObject_ScopeExitOutcomes_AreRecordedOnOneItemForTheObsoletedObjectAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await ObsoleteAsync(a);

        var activity = await RunAsync(a, SyncKind.Full);

        var itemsForObject = activity.RunProfileExecutionItems.Where(i => i.ConnectedSystemObjectId == a.JaneHrObject.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(itemsForObject, Has.Count.EqualTo(1), "one item per object, not a second item for the scope exit");
            Assert.That(itemsForObject.SelectMany(i => i.SyncOutcomes).Select(o => o.OutcomeType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
        }
    }

    [Test]
    public async Task PreviewEqualsExecution_ObsoletedHrObjectTakesAddOnRuleOutOfScope_PreviewStatesTheRecallAsTheRunRecordsItAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await ObsoleteAsync(a);

        var previewed = await PreviewedScopeExitOutcomesAsync(a);
        var recorded = ScopeExitOutcomes(OutcomeTypes(await RunAsync(a, SyncKind.Full)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "arrange: the run records the recall");
            Assert.That(previewed, Is.EquivalentTo(recorded), "the preview states the scope-exit outcomes exactly as the run records them");
        }
    }

    [Test]
    public async Task PreviewEqualsExecution_ObsoletedHrObjectTakesManagingRuleOutOfScope_PreviewStatesTheHandOverAsTheRunRecordsItAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true, adHasImportRule: true);
        await ObsoleteAsync(a);

        var previewed = await PreviewedScopeExitOutcomesAsync(a);
        var recorded = ScopeExitOutcomes(OutcomeTypes(await RunAsync(a, SyncKind.Full)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule), "arrange: the run records the hand-over");
            Assert.That(previewed, Is.EquivalentTo(recorded), "the preview states the scope-exit outcomes exactly as the run records them");
        }
    }

    [Test]
    public async Task PreviewEqualsExecution_ObsoletedHrObjectTakesAddOnRuleOutOfScopeWithAQueuedChange_PreviewStatesTheWithdrawalAsTheRunRecordsItAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await QueueAddOnChangeAsync(a);
        await ObsoleteAsync(a);

        var previewed = await PreviewedScopeExitOutcomesAsync(a);
        var recorded = ScopeExitOutcomes(OutcomeTypes(await RunAsync(a, SyncKind.Full)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn), "arrange: the run records the withdrawal");
            Assert.That(previewed, Is.EquivalentTo(recorded), "the preview states the scope-exit outcomes exactly as the run records them");
        }
    }

    [Test]
    public async Task PreviewEqualsExecution_ObsoletedHrObjectTakesAddOnRuleOutOfScope_PreviewTreeMatchesTheRunsOutcomeTreeAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await ObsoleteAsync(a);

        var items = new List<FullSyncPreviewItem>();
        await foreach (var item in Jim.SyncPreview.StreamFullSyncPreviewAsync(a.Hr.Id))
            items.Add(item);
        var previewTree = items.Single(i => i.Kind == FullSyncPreviewItemKind.Obsolete).Preview!.OutcomeTree;
        var activity = await RunAsync(a, SyncKind.Full);

        Assert.That(SyncPreviewFidelityTests.DescribeTree(previewTree),
            Is.EqualTo(SyncPreviewFidelityTests.DescribeTree(SyncPreviewFidelityTests.MapRealOutcomeTree(activity))));
    }

    private static List<ActivityRunProfileExecutionItemSyncOutcomeType> ScopeExitOutcomes(IEnumerable<ActivityRunProfileExecutionItemSyncOutcomeType> types) =>
        types.Where(t => t is ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled
                or ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn
                or ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule)
            .Distinct().OrderBy(t => t).ToList();

    private async Task<List<ActivityRunProfileExecutionItemSyncOutcomeType>> PreviewedScopeExitOutcomesAsync(Arrangement a)
    {
        var items = new List<FullSyncPreviewItem>();
        await foreach (var item in Jim.SyncPreview.StreamFullSyncPreviewAsync(a.Hr.Id))
            items.Add(item);

        var obsolete = items.Single(i => i.Kind == FullSyncPreviewItemKind.Obsolete);
        return ScopeExitOutcomes(Flatten(obsolete.Preview!.OutcomeTree).Select(n => n.OutcomeType));
    }

    private static IEnumerable<SyncOutcomeNode> Flatten(IEnumerable<SyncOutcomeNode> nodes) =>
        nodes.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));

    private async Task ObsoleteAsync(Arrangement a)
    {
        a.JaneHrObject.Status = ConnectedSystemObjectStatus.Obsolete;
        await ModifyCsoAsync(a.JaneHrObject);
    }

    private async Task<Activity> RunAsync(Arrangement a, SyncKind kind)
    {
        if (kind == SyncKind.Full)
            return await RunSyncAsync(a.Hr, "Obsolete");

        var profile = await CreateRunProfileAsync(a.Hr.Id, "Obsolete delta", ConnectedSystemRunType.DeltaSynchronisation);
        var reloaded = await ReloadEntityAsync(a.Hr);
        var activity = await CreateActivityAsync(reloaded.Id, profile, ConnectedSystemRunType.DeltaSynchronisation);
        await new SyncDeltaSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, reloaded, profile, activity, new CancellationTokenSource())
            .PerformDeltaSyncAsync();
        return activity;
    }
}
