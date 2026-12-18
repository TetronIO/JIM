// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Preview;
using JIM.Models.Tasking;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Deleting the only enabled export Synchronisation Rule that targets a Connected System, with Recall (#3285): the rule covers
/// Connected System Objects an import rule joined, and the recall must still find them although the departing rule is disabled
/// before the recall runs, so no enabled export rule targets the system any more. The preview must say what the run does.
/// </summary>
[TestFixture]
public class SyncRuleDeletionImportJoinedAccountRecallTests : SynchronisedDeprovisioningTestBase
{
    [Test]
    public async Task SyncRuleDeletion_OnlyExportRuleOnTheSystemCoversAnImportJoinedAccount_StagesTheClearAndRecordsItAsync()
    {
        var (_, account, _) = await ArrangeAsync();

        var activity = await DeleteExportRuleWithRecallAsync();

        var cleared = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id)
            .SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Attribute?.Name).ToList();
        var outcomes = DbContext.ActivityRunProfileExecutionItems.Where(item => item.ActivityId == activity.Id)
            .SelectMany(item => item.SyncOutcomes).Select(o => o.OutcomeType).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cleared, Does.Contain("DisplayName"), "what only the departing rule wrote is cleared from the account it covered");
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "and the Activity records it");
        }
    }

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_OnlyExportRuleOnTheSystemCoversAnImportJoinedAccount_AgreesWithTheRunAsync()
    {
        var (_, account, _) = await ArrangeAsync();
        var exportRule = SyncRepo.SyncRules.Values.Single(r => r.Name == "AD Export");

        var deltas = new List<PreviewDelta>();
        await foreach (var delta in Jim.ConnectedSystems.PreviewSyncRuleDeletionAsync(exportRule.Id, keepContributedValues: false))
            deltas.Add(delta);
        var previewed = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled).ToList();

        await DeleteExportRuleWithRecallAsync();
        var runCleared = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id)
            .SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Attribute?.Name).Distinct().ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(previewed, Has.Count.EqualTo(1), "the preview names the covered account");
            Assert.That(previewed.SingleOrDefault()?.ConnectedSystemObjectId, Is.EqualTo(account.Id));
            Assert.That(previewed.SingleOrDefault()?.NewValue?.Split(", ").OrderBy(n => n), Is.EqualTo(runCleared.OfType<string>().OrderBy(n => n)),
                "the preview names exactly the attributes the run cleared");
        }
    }

    private async Task<(DeprovisioningContext Ctx, JIM.Models.Staging.ConnectedSystemObject Account, JIM.Models.Transactional.PendingExport Queued)> ArrangeAsync()
    {
        var arranged = await ArrangeImportJoinedAccountWithAQueuedChangeAsync();
        // Only the clears the deletion stages are under test, not the change the fixture queued.
        SyncRepo.ClearAllPendingExports();
        return arranged;
    }

    /// <summary>The export rule's real deletion with Recall, as the worker runs it: the rule is disabled when the task queues.</summary>
    private async Task<Activity> DeleteExportRuleWithRecallAsync()
    {
        foreach (var entry in DbContext.ChangeTracker.Entries().Where(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Modified).ToList())
            entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;
        var rule = SyncRepo.SyncRules.Values.Single(r => r.Name == "AD Export");
        rule.Enabled = false;
        rule.DisabledReason = "Deletion in progress: contributed attribute values are being recalled.";
        var activity = new Activity
        {
            TargetName = rule.Name,
            TargetType = ActivityTargetType.SynchronisationRule,
            TargetOperationType = ActivityTargetOperationType.Delete,
            InitiatedByType = ActivityInitiatorType.User,
            InitiatedById = Guid.NewGuid(),
            InitiatedByName = "Test Administrator",
            Status = ActivityStatus.InProgress,
            ConnectedSystemId = rule.ConnectedSystemId,
            Executed = DateTime.UtcNow
        };
        DbContext.Activities.Add(activity);
        await DbContext.SaveChangesAsync();
        var task = new DeleteSyncRuleWorkerTask(rule.Id, recallContributedValues: true)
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
