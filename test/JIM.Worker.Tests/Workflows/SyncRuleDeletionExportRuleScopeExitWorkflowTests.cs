// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Enums;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// An export Synchronisation Rule on another Connected System loses a Metaverse Object from its scope because an import
/// Synchronisation Rule is deleted with value recall (#3256): the values the import rule contributed are recalled, which can
/// take the identity out of the export rule's scope. The deletion must handle the scope exit as a synchronisation does: a rule
/// set to Recall its values clears what it wrote on the account, the changes the departing rule had queued are withdrawn, an
/// account another rule still covers is handed to it, and the coverage record is kept current. Each test pairs the deletion with
/// an ordinary synchronisation for the same scope exit (the control) where one is available, so a red deletion test is a
/// divergence from synchronisation and not a wrong expectation.
/// </summary>
[TestFixture]
public class SyncRuleDeletionExportRuleScopeExitWorkflowTests : ExportRuleScopeExitWorkflowTestBase
{
    [Test]
    public async Task SyncRuleDeletion_AddOnRuleSetToRecallLeavesScopeBecauseTheRulesValueIsRecalled_StagesTheClearAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp);

        await ExecuteRuleDeletionAsync(a);

        Assert.That(ClearedAttributeNames(a), Does.Contain("EmployeeId"),
            "the account's EmployeeId, which only the add-on rule wrote, is cleared on its Pending Export as synchronisation does");
    }

    [Test]
    public async Task SyncRuleDeletion_AddOnRuleSetToRecallLeavesScope_RecordsValuesRecalledOnTheActivityAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp);

        var activity = await ExecuteRuleDeletionAsync(a);

        Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled),
            "the run records Values recalled, naming the rule, as a synchronisation does");
    }

    [Test]
    public async Task SyncRuleDeletion_AddOnRuleSetToLeaveValuesLeavesScope_StagesNoClearAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.EmployeeIdStartsWithEmp);

        var activity = await ExecuteRuleDeletionAsync(a);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClearedAttributeNames(a), Does.Not.Contain("EmployeeId"), "Leave the values in place stages no clear for the add-on rule's attribute");
            Assert.That(OutcomeTypes(activity), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "and records no recall");
        }
    }

    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    public async Task SyncRuleDeletion_AddOnRuleLeavesScopeWithAQueuedChange_NoChangeOfTheRuleStaysQueuedAsync(OutboundOutOfScopeAction action)
    {
        var a = await ArrangeAsync(action, AddOnScope.EmployeeIdStartsWithEmp);
        await QueueAddOnChangeAsync(a);
        Assert.That(QueuedAddOnChanges(a), Is.Not.Empty, "arrange: the add-on rule has an unexported change queued, by a real synchronisation");

        await ExecuteRuleDeletionAsync(a);

        Assert.That(QueuedAddOnChanges(a).Where(c => c.StringValue == "EMP002").Select(Describe), Is.Empty,
            "the value the add-on rule queued is withdrawn when the deletion takes the identity out of its scope");
    }

    [Test]
    public async Task SyncRuleDeletion_AddOnRuleLeavesScopeWithAQueuedChange_RecordsTheWithdrawalOnTheActivityAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.EmployeeIdStartsWithEmp);
        await QueueAddOnChangeAsync(a);

        var activity = await ExecuteRuleDeletionAsync(a);

        Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn),
            "the run records Pending Export changes withdrawn for the departing rule");
    }

    [Test]
    public async Task SyncRuleDeletion_ManagingRuleSetToRecallHandsTheAccountOver_ClearsWhatOnlyItWroteAndRecordsBothAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true);

        var activity = await ExecuteRuleDeletionAsync(a);

        var outcomes = OutcomeTypes(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(a).JoinSyncRuleId, Is.EqualTo(a.AddOn.Id), "the account is handed to the rule still covering the identity");
            Assert.That(ClearedAttributeNames(a), Does.Contain("DisplayName"), "what only the departed managing rule wrote is cleared");
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule), "the hand-over is recorded");
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "and so is the recall");
        }
    }

    [Test]
    public async Task SyncRuleDeletion_ManagingRuleHandsTheAccountOver_EndsTheCoverageOfTheRuleThatTookItOverAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true);
        var accountId = AdAccount(a).Id;
        Assert.That(CoveringRuleIds(a, accountId), Is.EquivalentTo(new[] { a.AddOn.Id }), "arrange: the add-on rule covers the account the base rule manages");

        await ExecuteRuleDeletionAsync(a);

        Assert.That(CoveringRuleIds(a, accountId), Is.Empty,
            "the add-on rule manages the account now, so it is no longer recorded as covering it (the coverage record is persisted)");
    }

    [Test]
    public async Task SyncRuleDeletion_IdentityStaysInScopeOfEveryExportRule_RecordsNoScopeExitOutcomesAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None);

        var activity = await ExecuteRuleDeletionAsync(a);

        var outcomes = OutcomeTypes(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
            Assert.That(AdAccount(a).JoinSyncRuleId, Is.Not.EqualTo(a.AddOn.Id), "no hand-over");
            Assert.That(CoveringRuleIds(a, AdAccount(a).Id), Is.EquivalentTo(new[] { a.AddOn.Id }), "the coverage record is unchanged");
        }
    }

    [Test]
    public async Task SyncRuleDeletion_KeepingTheValues_ChangesNoExportRuleScopeAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp);

        var activity = await ExecuteRuleDeletionAsync(a, recallContributedValues: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClearedAttributeNames(a), Does.Not.Contain("EmployeeId"), "values kept, so the add-on rule is still in scope and nothing is cleared");
            Assert.That(OutcomeTypes(activity), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------------------------------------------------------

    private List<int> CoveringRuleIds(Arrangement a, Guid accountId) =>
        SyncRepo.ExportRuleCoverages.Where(c => c.ConnectedSystemObjectId == accountId).Select(c => c.SyncRuleId).ToList();

    /// <summary>
    /// Deletes HR's import rule as the worker does once the administrator chose to recall (or keep) its values: the rule is
    /// disabled at queue time and the task's executor recalls, then deletes it.
    /// </summary>
    private async Task<Activity> ExecuteRuleDeletionAsync(Arrangement a, bool recallContributedValues = true)
    {
        DetachModifiedEntries();
        a.HrImport.Enabled = false;
        DbContext.Entry(a.HrImport).State = Microsoft.EntityFrameworkCore.EntityState.Modified;
        var activity = new Activity
        {
            TargetName = a.HrImport.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            TargetOperationType = ActivityTargetOperationType.Delete,
            InitiatedByType = ActivityInitiatorType.User,
            InitiatedById = Guid.NewGuid(),
            InitiatedByName = "Test Administrator",
            Status = ActivityStatus.InProgress,
            ConnectedSystemId = a.HrImport.ConnectedSystemId,
            Executed = DateTime.UtcNow
        };
        DbContext.Activities.Add(activity);
        await DbContext.SaveChangesAsync();
        var task = new DeleteSyncRuleWorkerTask(a.HrImport.Id, recallContributedValues)
        {
            InitiatedByType = ActivityInitiatorType.User,
            InitiatedById = Guid.NewGuid(),
            InitiatedByName = "Test Administrator",
            Activity = activity
        };

        await Jim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(task);
        return activity;
    }
}
