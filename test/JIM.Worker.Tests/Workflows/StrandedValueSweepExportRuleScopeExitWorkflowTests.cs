// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Staging;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// An export Synchronisation Rule on another Connected System loses a Metaverse Object from its scope because the stranded
/// value sweep (#1549) recalls the values an earlier Connector Space clear left behind (#3256). The sweep recalls what an
/// obsoleted object would have had recalled, so it must handle the scope exit as the synchronisation that processed that
/// obsoletion does: a rule set to Recall its values clears what it wrote, the departing rule's queued changes are withdrawn,
/// an account another rule still covers is handed to it, and the coverage record is kept current.
/// </summary>
[TestFixture]
public class StrandedValueSweepExportRuleScopeExitWorkflowTests : ExportRuleScopeExitWorkflowTestBase
{
    [Test]
    public async Task Sweep_AddOnRuleSetToRecallLeavesScopeBecauseTheStrandedValueIsRecalled_StagesTheClearAndRecordsItAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await StrandHrContributionAsync(a);

        var activity = await SweepAsync(a);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ClearedAttributeNames(a), Does.Contain("EmployeeId"), "the account's EmployeeId, which only the add-on rule wrote, is cleared");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "and the clear is recorded");
        }
    }

    [Test]
    public async Task Sweep_AddOnRuleLeavesScopeWithAQueuedChange_WithdrawsItAndRecordsTheWithdrawalAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.LeaveValues, AddOnScope.EmployeeIdStartsWithEmp, adHasImportRule: true);
        await QueueAddOnChangeAsync(a);
        Assert.That(QueuedAddOnChanges(a), Is.Not.Empty, "arrange: the add-on rule has an unexported change queued, by a real synchronisation");
        await StrandHrContributionAsync(a);

        var activity = await SweepAsync(a);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(QueuedAddOnChanges(a).Where(c => c.StringValue == "EMP002").Select(Describe), Is.Empty, "the departed rule's queued change is withdrawn");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
        }
    }

    [Test]
    public async Task Sweep_ManagingRuleLeavesScope_HandsTheAccountOverAndEndsTheCoverageAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, addOnProvisions: true, baseScopedOnDisplayName: true, adHasImportRule: true);
        var accountId = AdAccount(a).Id;
        await StrandHrContributionAsync(a);

        var activity = await SweepAsync(a);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(a).JoinSyncRuleId, Is.EqualTo(a.AddOn.Id), "the account is handed to the rule still covering the identity");
            Assert.That(OutcomeTypes(activity), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
            Assert.That(SyncRepo.ExportRuleCoverages.Where(c => c.ConnectedSystemObjectId == accountId), Is.Empty, "the rule that took the account over no longer counts as covering it");
        }
    }

    [Test]
    public async Task Sweep_IdentityStaysInScopeOfEveryExportRule_RecordsNoScopeExitOutcomesAsync()
    {
        var a = await ArrangeAsync(OutboundOutOfScopeAction.RecallValues, AddOnScope.None, adHasImportRule: true);
        await StrandHrContributionAsync(a);

        var activity = await SweepAsync(a);

        var outcomes = OutcomeTypes(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
        }
    }

    /// <summary>
    /// What clearing HR's Connector Space does without obsoletion: the Connected System Object goes, and the Metaverse Object
    /// keeps the values it contributed, with their provenance, and no joined object of HR.
    /// </summary>
    private async Task StrandHrContributionAsync(Arrangement a)
    {
        a.JaneHrObject.MetaverseObjectId = null;
        a.JaneHrObject.MetaverseObject = null;
        a.JaneHrObject.JoinType = ConnectedSystemObjectJoinType.NotJoined;
        await ModifyCsoAsync(a.JaneHrObject);
    }

    private async Task<Activity> SweepAsync(Arrangement a)
    {
        DetachModifiedEntries();
        a.Hr.StrandedValueSweepArmedAt = DateTime.UtcNow.AddMinutes(-10);
        a.Hr.LastSuccessfulFullImportCompletedAt = DateTime.UtcNow.AddMinutes(-5);
        DbContext.Entry(a.Hr).State = Microsoft.EntityFrameworkCore.EntityState.Modified;
        await DbContext.SaveChangesAsync();
        var profile = await CreateRunProfileAsync(a.Hr.Id, "Full Sync", ConnectedSystemRunType.FullSynchronisation);
        var activity = await CreateActivityAsync(a.Hr.Id, profile, ConnectedSystemRunType.FullSynchronisation);

        await Jim.ConnectedSystems.ExecuteStrandedValueSweepAsync(a.Hr, activity);
        return activity;
    }
}
