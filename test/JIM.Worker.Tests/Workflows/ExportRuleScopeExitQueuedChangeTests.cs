// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// A Metaverse Object leaves export rule A's scope while another export rule keeps the account (#2826): either A is an
/// add-on rule and the managing rule B stays, or A managed the account and B, another provisioning rule, takes it over.
/// Whatever A had queued for the account before the exit (Pending, or sent and awaiting confirmation) must not be exported
/// after A stopped covering the object: with Leave the values in place nothing is staged, and with Recall the only change
/// tagged with A that may remain queued is the clear the recall itself stages. B's changes, and an Executing Pending Export,
/// are untouched.
/// </summary>
[TestFixture]
public class ExportRuleScopeExitQueuedChangeTests : WorkflowTestBase
{
    private const string QueuedValue = "Queued value";

    // -- 1 and 2: add-on rule A leaves, managing rule B stays; the account holds no value for A's attribute ----------------

    [Test]
    public async Task FullSync_AddOnRuleSetToLeaveStopsCoveringWithAQueuedFirstValue_NoChangeOfTheRuleStaysQueuedAsync()
    {
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        AssertNothingOfTheDepartingRuleStaysQueued(arrangement, queued);
    }

    [Test]
    public async Task FullSync_AddOnRuleSetToRecallStopsCoveringWithAQueuedFirstValue_NoChangeOfTheRuleStaysQueuedAsync()
    {
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.RecallValues);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        AssertNothingOfTheDepartingRuleStaysQueued(arrangement, queued);
    }

    // -- 3: the account already holds a value the queued change replaces ----------------------------------------------------

    [Test]
    public async Task FullSync_AddOnRuleSetToLeaveStopsCoveringWithAQueuedReplacement_NoChangeOfTheRuleStaysQueuedAsync()
    {
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues);
        HoldAdValue(arrangement, arrangement.DepartingAttribute, "EMP001");
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        AssertNothingOfTheDepartingRuleStaysQueued(arrangement, queued);
    }

    [Test]
    public async Task FullSync_AddOnRuleSetToRecallStopsCoveringWithAQueuedReplacement_OnlyTheRecallsClearStaysQueuedAsync()
    {
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.RecallValues);
        HoldAdValue(arrangement, arrangement.DepartingAttribute, "EMP001");
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        AssertOnlyTheRecallsClearOfTheDepartingRuleStaysQueued(arrangement, queued, expectClear: true);
    }

    // -- 4: A manages the account and B, another provisioning rule, takes it over (handoff) -----------------------------------

    [Test]
    public async Task FullSync_ManagingRuleSetToLeaveHandsTheAccountOverWithAQueuedChange_NoChangeOfTheRuleStaysQueuedAsync()
    {
        var arrangement = await ArrangeHandOffAsync(OutboundOutOfScopeAction.LeaveValues);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(arrangement).JoinSyncRuleId, Is.EqualTo(arrangement.Remaining.Id), "precondition: the account was handed over");
            AssertNothingOfTheDepartingRuleStaysQueued(arrangement, queued);
        }
    }

    [Test]
    public async Task FullSync_ManagingRuleSetToRecallHandsTheAccountOverWithAQueuedChange_OnlyTheRecallsClearStaysQueuedAsync()
    {
        var arrangement = await ArrangeHandOffAsync(OutboundOutOfScopeAction.RecallValues);
        HoldAdValue(arrangement, arrangement.DepartingAttribute, "Jane Smith");
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(arrangement).JoinSyncRuleId, Is.EqualTo(arrangement.Remaining.Id), "precondition: the account was handed over");
            AssertOnlyTheRecallsClearOfTheDepartingRuleStaysQueued(arrangement, queued, expectClear: true);
        }
    }

    [Test]
    public async Task FullSync_ManagingRuleSetToRecallHandsTheAccountOverWithAQueuedFirstValue_NoChangeOfTheRuleStaysQueuedAsync()
    {
        var arrangement = await ArrangeHandOffAsync(OutboundOutOfScopeAction.RecallValues);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        AssertNothingOfTheDepartingRuleStaysQueued(arrangement, queued);
    }

    // -- 5: the queued change was sent and awaits confirmation --------------------------------------------------------------

    [Test]
    public async Task FullSync_AddOnRuleSetToLeaveStopsCoveringWithAnExportedNotConfirmedChange_NoChangeOfTheRuleStaysQueuedAsync()
    {
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Exported, PendingExportAttributeChangeStatus.ExportedNotConfirmed, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        AssertNothingOfTheDepartingRuleStaysQueued(arrangement, queued);
    }

    [Test]
    public async Task FullSync_AddOnRuleSetToRecallStopsCoveringWithAnExportedNotConfirmedChange_NoChangeOfTheRuleStaysQueuedAsync()
    {
        // At synchronisation time a change still ExportedNotConfirmed is one the confirming import did not confirm, so keeping it would
        // retry a write for a rule that has left (#3192). The account holds no value for the attribute, so Recall stages no clear.
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.RecallValues);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Exported, PendingExportAttributeChangeStatus.ExportedNotConfirmed, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        AssertNothingOfTheDepartingRuleStaysQueued(arrangement, queued);
    }

    // -- 6: the Pending Export also carries a change staged by the remaining rule -------------------------------------------

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_AddOnRuleSetToLeaveStopsCovering_TheRemainingRulesQueuedChangeIsUntouchedAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_AddOnRuleSetToRecallStopsCovering_TheRemainingRulesQueuedChangeIsUntouchedAsync")]
    public async Task FullSync_AddOnRuleStopsCovering_TheRemainingRulesQueuedChangeIsUntouchedAsync(OutboundOutOfScopeAction action)
    {
        var arrangement = await ArrangeAddOnLeavesAsync(action);
        // What the remaining rule writes from the Metaverse Object, so its change is still wanted after the exit.
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending,
            (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue), (arrangement.Remaining, arrangement.RemainingAttribute, arrangement.RemainingValue));
        var remainingChange = queued.AttributeValueChanges.Single(c => c.SyncRuleId == arrangement.Remaining.Id);
        var departingChangeId = queued.AttributeValueChanges.Single(c => c.SyncRuleId == arrangement.Departing.Id).Id;

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        var survivors = QueuedChangesOf(arrangement, arrangement.Remaining);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(survivors.Select(c => c.Id), Does.Contain(remainingChange.Id), "the remaining rule's own queued change is not withdrawn");
            Assert.That(survivors.Single(c => c.Id == remainingChange.Id).StringValue, Is.EqualTo(arrangement.RemainingValue));
            Assert.That(QueuedChangesOf(arrangement, arrangement.Departing).Select(c => c.Id), Does.Not.Contain(departingChangeId),
                "while the departing rule's is");
        }
    }

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_ManagingRuleSetToLeaveHandsTheAccountOver_TheNewManagersQueuedChangeIsUntouchedAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_ManagingRuleSetToRecallHandsTheAccountOver_TheNewManagersQueuedChangeIsUntouchedAsync")]
    public async Task FullSync_ManagingRuleHandsTheAccountOver_TheNewManagersQueuedChangeIsUntouchedAsync(OutboundOutOfScopeAction action)
    {
        var arrangement = await ArrangeHandOffAsync(action);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending,
            (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue), (arrangement.Remaining, arrangement.RemainingAttribute, arrangement.RemainingValue));
        Assert.That(queued.AttributeValueChanges, Has.Count.EqualTo(2), "arrange");

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        var survivors = QueuedChangesOf(arrangement, arrangement.Remaining);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(survivors.Any(c => c.StringValue == arrangement.RemainingValue), Is.True, "the new manager's value is still queued");
            Assert.That(QueuedChangesOf(arrangement, arrangement.Departing).Select(Describe).Where(d => d.Contains(QueuedValue)), Is.Empty,
                "the departing rule's is not (checked by value, since a merge can give a carried change a new id)");
        }
    }

    // -- 7: a Pending Export a connector is executing is left alone ---------------------------------------------------------

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_AddOnRuleSetToLeaveStopsCoveringWhileTheExportIsExecuting_LeavesTheExportAloneAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_AddOnRuleSetToRecallStopsCoveringWhileTheExportIsExecuting_LeavesTheExportAloneAsync")]
    public async Task FullSync_AddOnRuleStopsCoveringWhileTheExportIsExecuting_LeavesTheExportAloneAsync(OutboundOutOfScopeAction action)
    {
        var arrangement = await ArrangeAddOnLeavesAsync(action);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Executing, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));
        var change = queued.AttributeValueChanges.Single();

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.True, "the executing Pending Export is not removed");
            Assert.That(SyncRepo.PendingExports[queued.Id].Status, Is.EqualTo(PendingExportStatus.Executing));
            Assert.That(SyncRepo.PendingExports[queued.Id].AttributeValueChanges.Select(c => c.Id), Does.Contain(change.Id), "and keeps its change");
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.Pending));
        }
    }

    // -- The Pending Export left with nothing, and a recall's clear beside a withdrawn first-time value ----------------------------

    [Test]
    public async Task FullSync_AddOnRuleStopsCoveringAndItsChangeWasTheOnlyOneQueued_RemovesThePendingExportOnceAndDoesNotRecreateItEmptyAsync()
    {
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.False, "the Pending Export the withdrawal emptied is deleted");
            Assert.That(AdPendingExports(arrangement), Is.Empty, "and none is created in its place, empty or otherwise");
        }
    }

    [Test]
    public async Task FullSync_AddOnRuleSetToRecallStopsCoveringWithAClearAndAFirstTimeValueQueued_KeepsTheClearAndWithdrawsTheFirstTimeValueAsync()
    {
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.RecallValues, addOnAlsoWritesDepartment: true);
        HoldAdValue(arrangement, "EmployeeId", "EMP001"); // Recall clears what the account holds; it holds nothing for Department
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending,
            (arrangement.Departing, "Department", QueuedValue));

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        var queuedOfRule = QueuedChangesOf(arrangement, arrangement.Departing);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queuedOfRule.Select(c => c.Attribute?.Name), Is.EqualTo(new[] { "EmployeeId" }), "only the recall's clear of the held value stays");
            Assert.That(queuedOfRule.All(IsClear), Is.True, "and it is a clear");
            Assert.That(queuedOfRule.Select(c => c.Id), Does.Not.Contain(queued.AttributeValueChanges.Single().Id), "the first-time Department value is withdrawn");
        }
    }

    // -- A Pending Export staged earlier on the same page (drift detection), never persisted ------------------------------------

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_DepartingRulesChangeSitsOnAPendingExportStagedEarlierOnThePage_WithdrawsItFromThatOneAndRecordsItAsync()
    {
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues);
        HoldAdValue(arrangement, "DisplayName", "Jane Smith"); // the remaining rule has nothing new to stage
        var staged = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending,
            (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue), (arrangement.Remaining, "DisplayName", "Drifted value"));
        SyncRepo.ClearAllPendingExports();
        var stagedList = new List<PendingExport> { staged };
        var departingChange = staged.AttributeValueChanges.Single(c => c.SyncRuleId == arrangement.Departing.Id);

        var (mvo, result) = await EvaluateJaneLeavingTheDepartingRuleAsync(arrangement, stagedList);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(staged.AttributeValueChanges, Does.Not.Contain(departingChange), "the staged Pending Export no longer carries the departing rule's change");
            Assert.That(staged.AttributeValueChanges.Select(c => c.SyncRuleId), Is.EqualTo(new int?[] { arrangement.Remaining.Id }), "and keeps the remaining rule's change");
            Assert.That(stagedList, Does.Contain(staged), "it stays in the page's batch with what is left");
            Assert.That(result.Withdrawals.Select(w => (w.SyncRuleId, w.ConnectedSystemObjectId, w.Changes.Count)),
                Is.EqualTo(new[] { (arrangement.Departing.Id, AdAccount(arrangement).Id, 1) }), "the withdrawal is reported, naming the departing rule");
            Assert.That(mvo.Id, Is.EqualTo(JaneMvoId()));
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_DepartingRulesChangeIsTheOnlyOneOnAPendingExportStagedEarlierOnThePage_RemovesItFromThePageAsync()
    {
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.RecallValues);
        HoldAdValue(arrangement, "DisplayName", "Jane Smith");
        var staged = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));
        SyncRepo.ClearAllPendingExports();
        var stagedList = new List<PendingExport> { staged };

        var (_, result) = await EvaluateJaneLeavingTheDepartingRuleAsync(arrangement, stagedList);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stagedList, Is.Empty, "a staged Pending Export the withdrawal empties is dropped from the page's batch");
            Assert.That(SyncRepo.PendingExports, Is.Empty, "nothing was persisted for it");
            Assert.That(result.Withdrawals.Single().Changes, Has.Count.EqualTo(1));
        }
    }

    private async Task<(MetaverseObject Mvo, ExportEvaluationResult Result)> EvaluateJaneLeavingTheDepartingRuleAsync(
        Arrangement arrangement, List<PendingExport> staged)
    {
        var mvo = SyncRepo.MetaverseObjects[JaneMvoId()];
        mvo.AttributeValues.Single(v => v.Attribute?.Name == arrangement.LeaveAttribute).StringValue = arrangement.LeaveValue;
        var cache = await Jim.ExportEvaluation.BuildExportEvaluationCacheAsync();
        await Jim.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(cache, [mvo.Id]);
        var changed = mvo.AttributeValues.Where(v => v.Attribute?.Name == arrangement.LeaveAttribute).ToList();

        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changed, cache, deferSave: true, existingPendingExports: staged);
        return (mvo, result);
    }

    // -- A Create that was never exported -------------------------------------------------------------------------------------

    [Test]
    public async Task FullSync_AddOnRuleStopsCoveringWhileTheAccountIsStillAnUnsentCreate_Characterisation_TheCreateKeepsTheRulesValueAsync()
    {
        // Characterisation (#3192): an account still PendingProvisioning has a Create Pending Export whose changes provision it.
        // The rule's value is part of that Create, and nothing withdraws a Create's changes (only Update exports are touched), so
        // the account is created carrying a value from a rule that no longer covers the object.
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false);
        var createBefore = AdPendingExports(arrangement).Single();
        Assert.That(createBefore.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "arrange: the account's first export is an unsent Create");
        Assert.That(createBefore.AttributeValueChanges.Any(c => c.SyncRuleId == arrangement.Departing.Id), Is.True, "arrange: it carries the add-on rule's value");

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        var create = AdPendingExports(arrangement).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(create.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Departing.Id).Select(Describe), Is.Not.Empty,
                "today the Create still carries the departed rule's value");
        }
    }

    // -- Reported on the Activity -----------------------------------------------------------------------------------------------

    [TestCase(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Standard, TestName = "FullSync_AddOnRuleStopsCovering_RecordsOnePendingExportChangesWithdrawnOutcomeAtStandardAsync")]
    [TestCase(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed, TestName = "FullSync_AddOnRuleStopsCovering_RecordsOnePendingExportChangesWithdrawnOutcomeAtDetailedAsync")]
    public async Task FullSync_AddOnRuleStopsCovering_RecordsOnePendingExportChangesWithdrawnOutcomeAsync(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel level)
    {
        SyncRepo.SetSyncOutcomeTrackingLevel(level);
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues);
        SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));

        var activity = await LeaveTheDepartingRuleScopeAsync(arrangement);

        var outcomes = activity.RunProfileExecutionItems
            .SelectMany(item => item.SyncOutcomes)
            .Where(outcome => outcome.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes, Has.Count.EqualTo(1), "the withdrawal is recorded once, on the object's item");
            Assert.That(outcomes.SingleOrDefault()?.SyncRuleId, Is.EqualTo(arrangement.Departing.Id), "naming the rule that left");
            Assert.That(outcomes.SingleOrDefault()?.TargetEntityId, Is.EqualTo(AdAccount(arrangement).Id), "for the account");
            Assert.That(outcomes.SingleOrDefault()?.DetailCount, Is.EqualTo(1), "with the number of changes withdrawn");
        }
    }

    // -- The export run's own sweep ------------------------------------------------------------------------------------------

    [Test]
    public async Task WithdrawQueuedChangesWithoutAuthorityAsync_AfterAnAddOnRuleLeftScope_HasNothingLeftToWithdrawAndNothingForTheExportToSendAsync()
    {
        // The sweep every export runs first judges authority by rule enabled, join and mapping, not by scope (so it could never have
        // removed this change); the synchronisation that moved the object out of the rule's scope is what withdraws it (#3192).
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues);
        SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, (arrangement.Departing, arrangement.DepartingAttribute, QueuedValue));
        await LeaveTheDepartingRuleScopeAsync(arrangement);

        var (withdrawn, _) = await Jim.ExportExecution.WithdrawQueuedChangesWithoutAuthorityAsync(arrangement.Ad.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withdrawn, Is.Zero, "the sweep has nothing to withdraw");
            Assert.That(AdPendingExports(arrangement), Is.Empty, "and no Pending Export is left for the export to send");
        }
    }

    // -- Assertions ---------------------------------------------------------------------------------------------------------

    private void AssertNothingOfTheDepartingRuleStaysQueued(Arrangement arrangement, PendingExport seeded)
    {
        var seededIds = seeded.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Departing.Id).Select(c => c.Id).ToHashSet();
        var queued = QueuedChangesOf(arrangement, arrangement.Departing);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.Where(c => seededIds.Contains(c.Id)).Select(Describe), Is.Empty,
                "a change the departing rule queued before the object left its scope must not stay queued for export");
            Assert.That(queued.Select(Describe), Is.Empty, "and nothing else of the departing rule is queued (no value held, so Recall stages no clear)");
        }
    }

    private void AssertOnlyTheRecallsClearOfTheDepartingRuleStaysQueued(Arrangement arrangement, PendingExport seeded, bool expectClear)
    {
        var seededIds = seeded.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Departing.Id).Select(c => c.Id).ToHashSet();
        var queued = QueuedChangesOf(arrangement, arrangement.Departing);
        var notClears = queued.Where(c => !IsClear(c)).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.Where(c => seededIds.Contains(c.Id) && !IsClear(c)).Select(Describe), Is.Empty,
                "a change the departing rule queued before the object left its scope must not stay queued for export");
            Assert.That(notClears.Select(Describe), Is.Empty, "only the clear the recall stages may remain queued under the departing rule");
            if (expectClear)
                Assert.That(queued.Count(IsClear), Is.EqualTo(1), "the account holds a value, so the recall stages its clear");
        }
    }

    private static bool IsClear(PendingExportAttributeValueChange change) =>
        change.StringValue == null && change.ChangeType is PendingExportAttributeChangeType.Update or PendingExportAttributeChangeType.RemoveAll;

    private static string Describe(PendingExportAttributeValueChange change) =>
        $"{change.Attribute?.Name}={change.StringValue ?? "(null)"} [{change.ChangeType}, {change.Status}, rule {change.SyncRuleId}, id {change.Id}]";

    private static bool IsQueued(PendingExportAttributeValueChange change) =>
        change.Status is PendingExportAttributeChangeStatus.Pending or PendingExportAttributeChangeStatus.ExportedNotConfirmed;

    private List<PendingExportAttributeValueChange> QueuedChangesOf(Arrangement arrangement, SyncRule rule) =>
        AdPendingExports(arrangement)
            .Where(pe => pe.ConnectedSystemObjectId == AdAccount(arrangement).Id && pe.ChangeType == PendingExportChangeType.Update)
            .SelectMany(pe => pe.AttributeValueChanges)
            .Where(c => c.SyncRuleId == rule.Id && IsQueued(c))
            .ToList();

    // -- Arrangements -------------------------------------------------------------------------------------------------------

    private sealed record Arrangement(ConnectedSystem Hr, ConnectedSystemObject JaneHrObject, ConnectedSystem Ad, SyncRule Departing, SyncRule Remaining,
        string DepartingAttribute, string RemainingAttribute, string RemainingValue, string LeaveAttribute, string LeaveValue);

    /// <summary>
    /// Add-on rule "AD Manager Attributes" (writes EmployeeId, in scope while EmployeeId is EMP001) departs; "AD Base Accounts"
    /// (provisions, writes DisplayName) manages the account and stays.
    /// </summary>
    private async Task<Arrangement> ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction action, bool confirmAccount = true, bool addOnAlsoWritesDepartment = false)
    {
        var (hr, jane, ad, baseRule, addOnRule) = await ArrangeRulesAsync(addOnProvisions: false, addOnScope: "EMP001", baseDisplayNameScope: null,
            addOnDisplayNameScope: null, addOnAction: action, baseAction: action, addOnAlsoWritesDepartment);
        var arrangement = new Arrangement(hr, jane, ad, addOnRule, baseRule, "EmployeeId", "DisplayName", "Jane Smith", "EmployeeId", "EMP009");
        await ProvisionAndConfirmAsync(arrangement, confirmAccount);
        return arrangement;
    }

    /// <summary>
    /// "AD Base Accounts" (provisions, writes DisplayName, in scope while it is "Jane Smith") manages the account and departs;
    /// "AD Manager Attributes" (provisions, writes EmployeeId, in scope while it is "Jane Doe") takes the account over.
    /// </summary>
    private async Task<Arrangement> ArrangeHandOffAsync(OutboundOutOfScopeAction action)
    {
        var (hr, jane, ad, baseRule, addOnRule) = await ArrangeRulesAsync(addOnProvisions: true, addOnScope: null, baseDisplayNameScope: "Jane Smith",
            addOnDisplayNameScope: "Jane Doe", addOnAction: action, baseAction: action);
        var arrangement = new Arrangement(hr, jane, ad, baseRule, addOnRule, "DisplayName", "EmployeeId", "EMP001", "DisplayName", "Jane Doe");
        await ProvisionAndConfirmAsync(arrangement);
        return arrangement;
    }

    private async Task<(ConnectedSystem Hr, ConnectedSystemObject Jane, ConnectedSystem Ad, SyncRule BaseRule, SyncRule AddOnRule)> ArrangeRulesAsync(
        bool addOnProvisions, string? addOnScope, string? baseDisplayNameScope, string? addOnDisplayNameScope,
        OutboundOutOfScopeAction addOnAction, OutboundOutOfScopeAction baseAction, bool addOnAlsoWritesDepartment = false)
    {
        var mvType = await CreateMvObjectTypeAsync("Person");
        var mvDisplayName = mvType.Attributes.First(a => a.Name == "DisplayName");
        var mvEmployeeId = mvType.Attributes.First(a => a.Name == "EmployeeId");

        var hr = await CreateConnectedSystemAsync("HR");
        var hrType = await CreateCsoTypeAsync(hr.Id, "User",
        [
            new ConnectedSystemObjectTypeAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true }
        ]);
        var hrImport = await CreateImportSyncRuleAsync(hr.Id, hrType, mvType, "HR Import");
        AddImportFlow(hrImport, hrType, "DisplayName", mvDisplayName);
        AddImportFlow(hrImport, hrType, "EmployeeId", mvEmployeeId);
        var jane = await CreateCsoAsync(hr.Id, hrType, "Jane Smith", "EMP001");

        var ad = await CreateConnectedSystemAsync("AD");
        var adType = await CreateCsoTypeAsync(ad.Id, "user", addOnAlsoWritesDepartment
        ? new List<ConnectedSystemObjectTypeAttribute>
        {
            new ConnectedSystemObjectTypeAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "Department", Type = AttributeDataType.Text, Selected = true }
        } : null);
        var baseRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Base Accounts");
        AddExportFlow(baseRule, adType, "DisplayName", mvDisplayName);
        var addOnRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Manager Attributes", enableProvisioning: addOnProvisions);
        AddExportFlow(addOnRule, adType, "EmployeeId", mvEmployeeId);
        if (addOnAlsoWritesDepartment)
            AddExportFlow(addOnRule, adType, "Department", mvEmployeeId);
        addOnRule.OutboundOutOfScopeAction = addOnAction;
        baseRule.OutboundOutOfScopeAction = baseAction;
        if (addOnScope != null)
            ScopeTo(addOnRule, mvEmployeeId, addOnScope);
        if (addOnDisplayNameScope != null)
            ScopeTo(addOnRule, mvDisplayName, addOnDisplayNameScope);
        if (baseDisplayNameScope != null)
            ScopeTo(baseRule, mvDisplayName, baseDisplayNameScope);
        // A rule created since the coverage record began sends everything when it starts covering an account (#2826).
        baseRule.CoverageRecordedAt = DateTime.UtcNow;
        addOnRule.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        return (hr, jane, ad, baseRule, addOnRule);
    }

    private async Task ProvisionAndConfirmAsync(Arrangement arrangement, bool confirmAccount = true)
    {
        await RunHrFullSyncAsync(arrangement, "Joiner");
        if (!confirmAccount)
            return;

        var account = AdAccount(arrangement);
        account.Status = ConnectedSystemObjectStatus.Normal;
        await SyncRepo.DeletePendingExportsAsync(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id).ToList());
    }

    private async Task<Activity> LeaveTheDepartingRuleScopeAsync(Arrangement arrangement)
    {
        arrangement.JaneHrObject.AttributeValues.Single(v => v.Attribute?.Name == arrangement.LeaveAttribute).StringValue = arrangement.LeaveValue;
        await ModifyCsoAsync(arrangement.JaneHrObject);
        return await RunHrFullSyncAsync(arrangement, "Out of the departing rule's scope");
    }

    /// <summary>
    /// An Update Pending Export for the account holding one queued change per (rule, AD attribute name, value), as the rules
    /// queued them in an earlier run, while the object was in their scope.
    /// </summary>
    private PendingExport SeedQueuedUpdate(Arrangement arrangement, PendingExportStatus status, PendingExportAttributeChangeStatus changeStatus,
        params (SyncRule Rule, string AttributeName, string Value)[] changes)
    {
        var account = AdAccount(arrangement);
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = arrangement.Ad.Id,
            ConnectedSystemObjectId = account.Id,
            ConnectedSystemObject = account,
            ChangeType = PendingExportChangeType.Update,
            Status = status,
            SourceMetaverseObjectId = JaneMvoId()
        };
        foreach (var (rule, attributeName, value) in changes)
        {
            var attribute = account.Type.Attributes.Single(a => a.Name == attributeName);
            pendingExport.AttributeValueChanges.Add(new PendingExportAttributeValueChange
            {
                Id = Guid.NewGuid(),
                PendingExportId = pendingExport.Id,
                Attribute = attribute,
                AttributeId = attribute.Id,
                StringValue = value,
                ChangeType = PendingExportAttributeChangeType.Update,
                SyncRuleId = rule.Id,
                SyncRuleName = rule.Name,
                Status = changeStatus
            });
        }

        SyncRepo.SeedPendingExport(pendingExport);
        return pendingExport;
    }

    private void HoldAdValue(Arrangement arrangement, string attributeName, string value)
    {
        var account = AdAccount(arrangement);
        var attribute = account.Type.Attributes.Single(a => a.Name == attributeName);
        account.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            ConnectedSystemObject = account,
            Attribute = attribute,
            AttributeId = attribute.Id,
            StringValue = value
        });
    }

    private static void ScopeTo(SyncRule rule, MetaverseAttribute attribute, string value) =>
        rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria =
            [
                new SyncRuleScopingCriteria
                {
                    MetaverseAttribute = attribute,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = value,
                    CaseSensitive = true
                }
            ]
        });

    private Guid JaneMvoId() =>
        SyncRepo.MetaverseObjects.Values.Single(m => m.Type?.Name == "Person").Id;

    private ConnectedSystemObject AdAccount(Arrangement arrangement) =>
        SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == arrangement.Ad.Id && c.MetaverseObjectId == JaneMvoId());

    private List<PendingExport> AdPendingExports(Arrangement arrangement) =>
        SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == arrangement.Ad.Id).ToList();

    private static void AddImportFlow(SyncRule rule, ConnectedSystemObjectType csoType, string csAttributeName, MetaverseAttribute target)
    {
        var source = csoType.Attributes.Single(a => a.Name == csAttributeName);
        rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = rule,
            SyncRuleId = rule.Id,
            TargetMetaverseAttribute = target,
            TargetMetaverseAttributeId = target.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = source, ConnectedSystemAttributeId = source.Id } }
        });
    }

    private static void AddExportFlow(SyncRule rule, ConnectedSystemObjectType csoType, string csAttributeName, MetaverseAttribute source)
    {
        var target = csoType.Attributes.Single(a => a.Name == csAttributeName);
        rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = rule,
            SyncRuleId = rule.Id,
            TargetConnectedSystemAttribute = target,
            TargetConnectedSystemAttributeId = target.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttribute = source, MetaverseAttributeId = source.Id } }
        });
    }

    private async Task<Activity> RunHrFullSyncAsync(Arrangement arrangement, string profileName)
    {
        var profile = await CreateRunProfileAsync(arrangement.Hr.Id, profileName, ConnectedSystemRunType.FullSynchronisation);
        var hr = await ReloadEntityAsync(arrangement.Hr);
        var activity = await CreateActivityAsync(hr.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, hr, profile, activity, new CancellationTokenSource())
            .PerformFullSyncAsync();
        return activity;
    }
}
