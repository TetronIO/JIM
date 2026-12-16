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

    /// <summary>The add-on rule <see cref="ArrangeHandOffAsync"/> creates when asked, which writes Department and covers the person throughout.</summary>
    private SyncRule? _departmentAddOn;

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

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_DepartingRulesValueSitsInACreateStagedEarlierOnThePage_WithdrawsItFromThatCreateAndRecordsItAsync()
    {
        // #3195: an account created on this page has its Create only in the page's batch until the flush; the withdrawal finds it there.
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false);
        var staged = AdPendingExports(arrangement).Single();
        SyncRepo.ClearAllPendingExports();
        var stagedList = new List<PendingExport> { staged };
        var departingChange = staged.AttributeValueChanges.Single(c => c.SyncRuleId == arrangement.Departing.Id);
        var othersBefore = staged.AttributeValueChanges.Where(c => c.SyncRuleId != arrangement.Departing.Id).Select(Describe).ToList();

        var (_, result) = await EvaluateJaneLeavingTheDepartingRuleAsync(arrangement, stagedList);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(staged.AttributeValueChanges, Does.Not.Contain(departingChange), "the staged Create no longer carries the departing rule's value");
            Assert.That(staged.AttributeValueChanges.Select(Describe), Is.EqualTo(othersBefore), "and keeps every other change");
            Assert.That(staged.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(stagedList, Does.Contain(staged), "it stays in the page's batch");
            Assert.That(SyncRepo.PendingExports, Is.Empty, "nothing was read from or written to the store for it");
            Assert.That(result.Withdrawals.Select(w => (w.SyncRuleId, w.ConnectedSystemObjectId, w.Changes.Count)),
                Is.EqualTo(new[] { (arrangement.Departing.Id, AdAccount(arrangement).Id, 1) }), "the withdrawal is reported, naming the departing rule");
        }
    }

    [Test]
    public async Task FullSync_AddOnRuleStopsCoveringWhileTheAccountIsAnUnsentCreateAndTheCacheListsNoPersistedPendingExport_DoesNotReadOrTouchTheStoredCreateAsync()
    {
        // The page's cache says which accounts have a persisted Pending Export; one it does not list is not read, as for an Update.
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false);
        var create = AdPendingExports(arrangement).Single();
        var before = create.AttributeValueChanges.Select(Describe).ToList();
        var mvo = SyncRepo.MetaverseObjects[JaneMvoId()];
        mvo.AttributeValues.Single(v => v.Attribute?.Name == arrangement.LeaveAttribute).StringValue = arrangement.LeaveValue;
        var cache = await Jim.ExportEvaluation.BuildExportEvaluationCacheAsync();
        await Jim.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(cache, [mvo.Id]);
        cache.CsoIdsWithPersistedPendingExports = [];

        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, mvo.AttributeValues.Where(v => v.Attribute?.Name == arrangement.LeaveAttribute).ToList(), cache, deferSave: true, existingPendingExports: []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.AttributeValueChanges.Select(Describe), Is.EqualTo(before));
            Assert.That(result.Withdrawals, Is.Empty);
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

    // -- A Create that was never exported (#3195) ---------------------------------------------------------------------------

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_AddOnRuleSetToLeaveStopsCoveringWhileTheAccountIsAnUnsentCreate_WithdrawsTheRulesChangesFromTheCreateAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_AddOnRuleSetToRecallStopsCoveringWhileTheAccountIsAnUnsentCreate_WithdrawsTheRulesChangesFromTheCreateAsync")]
    public async Task FullSync_AddOnRuleStopsCoveringWhileTheAccountIsAnUnsentCreate_WithdrawsTheRulesChangesFromTheCreateAsync(OutboundOutOfScopeAction action)
    {
        // The account does not exist yet: its Create carries the creating rule's values and the add-on rule's. Once the object
        // has left the add-on rule's scope the account must not be created with a value from a rule that no longer covers it,
        // and nothing could recall it afterwards (Recall never clears what the account does not hold).
        var arrangement = await ArrangeAddOnLeavesAsync(action, confirmAccount: false);
        var createBefore = AdPendingExports(arrangement).Single();
        var otherChangesBefore = createBefore.AttributeValueChanges.Where(c => c.SyncRuleId != arrangement.Departing.Id).Select(Describe).ToList();
        Assert.That(createBefore.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "arrange: the account's first export is an unsent Create");
        Assert.That(createBefore.AttributeValueChanges.Any(c => c.SyncRuleId == arrangement.Departing.Id), Is.True, "arrange: it carries the add-on rule's value");
        Assert.That(otherChangesBefore, Is.Not.Empty, "arrange: and the creating rule's");

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        var create = AdPendingExports(arrangement).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.Id, Is.EqualTo(createBefore.Id), "the same Pending Export, not a replacement");
            Assert.That(create.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "still a Create");
            Assert.That(create.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Departing.Id).Select(Describe), Is.Empty,
                "the departed rule's changes are gone from it");
            Assert.That(create.AttributeValueChanges.Where(c => c.SyncRuleId != arrangement.Departing.Id).Select(Describe), Is.EqualTo(otherChangesBefore),
                "and every change of the creating rule, and of any other rule, is still there, unchanged");
        }
    }

    [TestCase(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Standard, TestName = "FullSync_AddOnRuleStopsCoveringWhileTheAccountIsAnUnsentCreate_RecordsOnePendingExportChangesWithdrawnOutcomeAtStandardAsync")]
    [TestCase(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed, TestName = "FullSync_AddOnRuleStopsCoveringWhileTheAccountIsAnUnsentCreate_RecordsOnePendingExportChangesWithdrawnOutcomeAtDetailedAsync")]
    public async Task FullSync_AddOnRuleStopsCoveringWhileTheAccountIsAnUnsentCreate_RecordsOnePendingExportChangesWithdrawnOutcomeAsync(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel level)
    {
        SyncRepo.SetSyncOutcomeTrackingLevel(level);
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false);
        var withdrawnCount = AdPendingExports(arrangement).Single().AttributeValueChanges.Count(c => c.SyncRuleId == arrangement.Departing.Id);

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
            Assert.That(outcomes.SingleOrDefault()?.DetailCount, Is.EqualTo(withdrawnCount), "with the number of changes withdrawn");
        }
    }

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_AddOnRuleSetToLeaveStopsCoveringWhileTheCreateIsExecuting_LeavesTheCreateAloneAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_AddOnRuleSetToRecallStopsCoveringWhileTheCreateIsExecuting_AppendsTheClearBehindTheCreateAsync")]
    public async Task FullSync_AddOnRuleStopsCoveringWhileTheCreateIsExecuting_NeverWithdrawsFromItAndRecallsBehindItAsync(OutboundOutOfScopeAction action)
    {
        // A Pending Export a connector is executing is never withdrawn from (as an executing Update is not). What a recall adds is
        // appended behind the Create, as for an Update that is not executing, and the Create's own status is untouched.
        var arrangement = await ArrangeAddOnLeavesAsync(action, confirmAccount: false);
        var create = AdPendingExports(arrangement).Single();
        create.Status = PendingExportStatus.Executing;
        var before = create.AttributeValueChanges.Select(Describe).ToList();

        var activity = await LeaveTheDepartingRuleScopeAsync(arrangement);

        var after = AdPendingExports(arrangement).Single();
        var recalled = activity.RunProfileExecutionItems.SelectMany(item => item.SyncOutcomes)
            .Any(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.Status, Is.EqualTo(PendingExportStatus.Executing));
            Assert.That(after.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            if (action == OutboundOutOfScopeAction.LeaveValues)
            {
                Assert.That(after.AttributeValueChanges.Select(Describe), Is.EqualTo(before), "a connector is sending it, so none of its changes is touched");
                Assert.That(recalled, Is.False);
            }
            else
            {
                Assert.That(after.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Departing.Id).Select(c => (c.Attribute?.Name, IsClear(c))),
                    Is.EqualTo(new[] { ("EmployeeId", true) }), "the add-on rule's value is replaced by its clear");
                Assert.That(after.AttributeValueChanges.Where(c => c.SyncRuleId != arrangement.Departing.Id).Select(Describe),
                    Is.EqualTo(before.Where(d => !d.StartsWith("EmployeeId=", StringComparison.Ordinal)).ToList()), "and the creating rule's changes are untouched");
                Assert.That(recalled, Is.True);
            }
        }
    }

    // The value has already been sent: a connector exported the Create (awaiting its confirming import, or attempted and retrying),
    // so the account may already hold it, and withdrawing the change from the Pending Export would not stop it being written.
    // Under Leave nothing happens; under Recall the add-on rule's value in the Create is replaced by its clear (#3209).
    [TestCase(PendingExportStatus.Exported, PendingExportAttributeChangeStatus.ExportedPendingConfirmation, false, OutboundOutOfScopeAction.LeaveValues,
        TestName = "FullSync_AddOnRuleSetToLeaveStopsCoveringWhileTheCreateAwaitsItsConfirmingImport_LeavesTheCreateAloneAsync")]
    [TestCase(PendingExportStatus.ExportNotConfirmed, PendingExportAttributeChangeStatus.ExportedNotConfirmed, false, OutboundOutOfScopeAction.LeaveValues,
        TestName = "FullSync_AddOnRuleSetToLeaveStopsCoveringWhileTheCreateWasExportedButNotConfirmed_LeavesTheCreateAloneAsync")]
    [TestCase(PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, true, OutboundOutOfScopeAction.LeaveValues,
        TestName = "FullSync_AddOnRuleSetToLeaveStopsCoveringWhileTheCreateWasAttemptedAndIsRetrying_LeavesTheCreateAloneAsync")]
    [TestCase(PendingExportStatus.Exported, PendingExportAttributeChangeStatus.ExportedPendingConfirmation, false, OutboundOutOfScopeAction.RecallValues,
        TestName = "FullSync_AddOnRuleSetToRecallStopsCoveringWhileTheCreateAwaitsItsConfirmingImport_ReplacesTheRulesValueWithItsClearAsync")]
    [TestCase(PendingExportStatus.ExportNotConfirmed, PendingExportAttributeChangeStatus.ExportedNotConfirmed, false, OutboundOutOfScopeAction.RecallValues,
        TestName = "FullSync_AddOnRuleSetToRecallStopsCoveringWhileTheCreateWasExportedButNotConfirmed_ReplacesTheRulesValueWithItsClearAsync")]
    [TestCase(PendingExportStatus.Pending, PendingExportAttributeChangeStatus.Pending, true, OutboundOutOfScopeAction.RecallValues,
        TestName = "FullSync_AddOnRuleSetToRecallStopsCoveringWhileTheCreateWasAttemptedAndIsRetrying_ReplacesTheRulesValueWithItsClearAsync")]
    public async Task FullSync_AddOnRuleStopsCoveringWhileTheCreateWasAlreadySent_LeavesItsOtherChangesAndRecallsBehindItAsync(
        PendingExportStatus status, PendingExportAttributeChangeStatus changeStatus, bool attempted, OutboundOutOfScopeAction action)
    {
        var arrangement = await ArrangeAddOnLeavesAsync(action, confirmAccount: false);
        var create = AdPendingExports(arrangement).Single();
        create.Status = status;
        if (attempted)
        {
            create.LastAttemptedAt = DateTime.UtcNow;
            create.ErrorCount = 1;
        }

        foreach (var change in create.AttributeValueChanges)
            change.Status = changeStatus;
        var before = create.AttributeValueChanges.Select(Describe).ToList();

        var activity = await LeaveTheDepartingRuleScopeAsync(arrangement);

        var after = AdPendingExports(arrangement).Single();
        var recalled = activity.RunProfileExecutionItems.SelectMany(item => item.SyncOutcomes)
            .Any(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.Id, Is.EqualTo(create.Id));
            Assert.That(after.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            if (action == OutboundOutOfScopeAction.LeaveValues)
            {
                Assert.That(after.AttributeValueChanges.Select(Describe), Is.EqualTo(before), "every change of the Create the connector has already sent stays on it");
                Assert.That(recalled, Is.False);
            }
            else
            {
                Assert.That(after.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Departing.Id).Select(c => (c.Attribute?.Name, IsClear(c))),
                    Is.EqualTo(new[] { ("EmployeeId", true) }), "the add-on rule's value is replaced by its clear");
                Assert.That(after.AttributeValueChanges.Where(c => c.SyncRuleId != arrangement.Departing.Id).Select(Describe),
                    Is.EqualTo(before.Where(d => !d.StartsWith("EmployeeId=", StringComparison.Ordinal)).ToList()), "and every other change of the Create stays on it");
                Assert.That(recalled, Is.True, "and the recall is recorded");
            }
        }
    }

    // -- A rule starts covering an account that is not created yet (#3209) --------------------------------------------------------

    [TestCase(PendingExportStatus.Pending, false, TestName = "FullSync_AddOnRuleStartsCoveringWhileTheCreateIsUnsent_ContributesEveryAttributeItWritesToTheCreateAsync")]
    [TestCase(PendingExportStatus.Pending, true, TestName = "FullSync_AddOnRuleStartsCoveringWhileTheCreateWasAttemptedAndIsRetrying_AppendsEveryAttributeItWritesBehindTheCreateAsync")]
    [TestCase(PendingExportStatus.Exported, false, TestName = "FullSync_AddOnRuleStartsCoveringWhileTheCreateAwaitsItsConfirmingImport_AppendsEveryAttributeItWritesBehindTheCreateAsync")]
    [TestCase(PendingExportStatus.Executing, false, TestName = "FullSync_AddOnRuleStartsCoveringWhileTheCreateIsExecuting_AppendsEveryAttributeItWritesBehindTheCreateAsync")]
    public async Task FullSync_AddOnRuleStartsCoveringAnAccountNotCreatedYet_SendsEveryAttributeItWritesWhateverChangedAsync(PendingExportStatus status, bool attempted)
    {
        // What brings the add-on rule into scope (the display name) is not an attribute it maps, so only a full send can carry its
        // value (EmployeeId) to the account.
        var arrangement = await ArrangeAddOnStartsCoveringAsync();
        var account = AdAccount(arrangement);
        var create = AdPendingExports(arrangement).Single();
        create.Status = status;
        if (attempted)
        {
            create.LastAttemptedAt = DateTime.UtcNow;
            create.ErrorCount = 1;
        }

        Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == account.Id && c.SyncRuleId == arrangement.Remaining.Id), Is.False,
            "arrange: the add-on rule has never covered the account");

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        var after = AdPendingExports(arrangement).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.Id, Is.EqualTo(create.Id), "the same Pending Export");
            Assert.That(after.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "still a Create");
            Assert.That(after.Status, Is.EqualTo(status));
            Assert.That(after.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Remaining.Id).Select(c => (c.Attribute?.Name, c.StringValue, c.Status)),
                Is.EqualTo(new[] { ("EmployeeId", (string?)"EMP001", PendingExportAttributeChangeStatus.Pending) }),
                "carrying the add-on rule's value, tagged with the rule");
            Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == account.Id && c.SyncRuleId == arrangement.Remaining.Id), Is.True,
                "and the add-on rule's coverage is recorded");
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_AddOnRuleStartsCoveringWhileTheCreateIsUnsentAndNothingItOrTheLeadMapsChanged_ContributesEveryAttributeItWritesToTheCreateAsync()
    {
        // The change that brought the add-on rule into scope maps to neither rule, so neither is restaged for what changed: the add-on's
        // value reaches the unsent Create only because the rule starting to cover the account sends everything it writes (#3209).
        var arrangement = await ArrangeAddOnStartsCoveringAsync();
        var account = AdAccount(arrangement);
        var create = AdPendingExports(arrangement).Single();
        var mvo = SyncRepo.MetaverseObjects[JaneMvoId()];
        mvo.AttributeValues.Single(v => v.Attribute?.Name == arrangement.LeaveAttribute).StringValue = arrangement.LeaveValue;
        var cache = await Jim.ExportEvaluation.BuildExportEvaluationCacheAsync();
        await Jim.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(cache, [mvo.Id]);

        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes: [], cache, deferSave: true, existingPendingExports: []);

        var staged = result.PendingExports.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(staged.ConnectedSystemObjectId, Is.EqualTo(account.Id));
            Assert.That(staged.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "still a Create");
            Assert.That(staged.Id, Is.EqualTo(create.Id), "the same Pending Export");
            Assert.That(staged.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Remaining.Id).Select(c => (c.Attribute?.Name, c.StringValue)),
                Is.EqualTo(new[] { ("EmployeeId", (string?)"EMP001") }), "carrying the add-on rule's value");
            Assert.That(result.CoverageStarted.Select(c => (c.ConnectedSystemObjectId, c.SyncRuleId)),
                Is.EqualTo(new[] { (account.Id, arrangement.Remaining.Id) }), "and the add-on rule's coverage is recorded");
        }
    }

    // -- Changes appended behind a Create that may have been sent are reported (#3213) ---------------------------------------------

    /// <summary>The outcomes recording a Pending Export staged as an Update, which is how an append behind a Create is recorded.</summary>
    private static List<ActivityRunProfileExecutionItemSyncOutcome> StagedUpdateOutcomes(Activity activity) =>
        [.. activity.RunProfileExecutionItems
            .SelectMany(item => item.SyncOutcomes)
            .Where(outcome => outcome.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated &&
                outcome.StagedChangeType == PendingExportChangeType.Update)];

    private static void MarkAttempted(PendingExport create, PendingExportStatus status, bool attempted)
    {
        create.Status = status;
        if (!attempted)
            return;

        create.LastAttemptedAt = DateTime.UtcNow;
        create.ErrorCount = 1;
    }

    [TestCase(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed, PendingExportStatus.Pending, true, TestName = "FullSync_AddOnRuleStartsCoveringWhileTheCreateWasAttempted_RecordsOneStagedUpdateOutcomeAtDetailedAsync")]
    [TestCase(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed, PendingExportStatus.Exported, false, TestName = "FullSync_AddOnRuleStartsCoveringWhileTheCreateWasSent_RecordsOneStagedUpdateOutcomeAtDetailedAsync")]
    [TestCase(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Standard, PendingExportStatus.Pending, true, TestName = "FullSync_AddOnRuleStartsCoveringWhileTheCreateWasAttempted_RecordsOneStagedUpdateOutcomeAtStandardAsync")]
    public async Task FullSync_AddOnRuleStartsCoveringWhileTheCreateMayHaveBeenSent_RecordsOneStagedUpdateOutcomeForTheAppendedChangesAsync(
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel level, PendingExportStatus status, bool attempted)
    {
        SyncRepo.SetSyncOutcomeTrackingLevel(level);
        var arrangement = await ArrangeAddOnStartsCoveringAsync();
        var create = AdPendingExports(arrangement).Single();
        MarkAttempted(create, status, attempted);

        var activity = await LeaveTheDepartingRuleScopeAsync(arrangement);

        var outcomes = StagedUpdateOutcomes(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes, Has.Count.EqualTo(1), "the append is recorded once, as an Update staged for the account");
            Assert.That(outcomes.SingleOrDefault()?.TargetEntityId, Is.EqualTo(create.Id), "naming the Create it was appended onto");
            Assert.That(outcomes.SingleOrDefault()?.DetailCount, Is.EqualTo(2), "with the two changes appended: the base rule's changed DisplayName and the add-on rule's full send (EmployeeId), combined into the one node");
        }
    }

    [Test]
    public async Task FullSync_AddOnRuleStartsCoveringWhileTheCreateIsUnsent_RecordsNoStagedUpdateOutcomeAsync()
    {
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var arrangement = await ArrangeAddOnStartsCoveringAsync();

        var activity = await LeaveTheDepartingRuleScopeAsync(arrangement);

        Assert.That(StagedUpdateOutcomes(activity), Is.Empty, "the changes join the unsent Create in place, so nothing is staged as an Update");
    }

    [TestCase(PendingExportStatus.Pending, true, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileTheCreateWasAttempted_RecordsOneStagedUpdateOutcomeCountingTheFullSendAndTheClearAsync")]
    [TestCase(PendingExportStatus.Exported, false, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileTheCreateWasSent_RecordsOneStagedUpdateOutcomeCountingTheFullSendAndTheClearAsync")]
    public async Task FullSync_CreatingRuleSetToRecallLeavesWhileTheCreateMayHaveBeenSent_RecordsOneStagedUpdateOutcomeCountingTheFullSendAndTheClearAsync(
        PendingExportStatus status, bool attempted)
    {
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var arrangement = await ArrangeHandOffAsync(OutboundOutOfScopeAction.RecallValues, confirmAccount: false);
        var create = AdPendingExports(arrangement).Single();
        MarkAttempted(create, status, attempted);

        var activity = await LeaveTheDepartingRuleScopeAsync(arrangement);

        var outcomes = StagedUpdateOutcomes(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes, Has.Count.EqualTo(1), "the new manager's full send and the departed rule's clear are one node, as the run records one per Pending Export");
            Assert.That(outcomes.SingleOrDefault()?.TargetEntityId, Is.EqualTo(create.Id));
            Assert.That(outcomes.SingleOrDefault()?.DetailCount, Is.EqualTo(2), "counting the full send (EmployeeId) and the clear (DisplayName)");
        }
    }

    [TestCase(PendingExportStatus.Pending, true, TestName = "FullSync_AMappedAttributeChangesWhileTheCreateWasAttempted_RecordsOneStagedUpdateOutcomeAsync")]
    [TestCase(PendingExportStatus.Exported, false, TestName = "FullSync_AMappedAttributeChangesWhileTheCreateWasSent_RecordsOneStagedUpdateOutcomeAsync")]
    public async Task FullSync_AMappedAttributeChangesWhileTheCreateMayHaveBeenSent_RecordsOneStagedUpdateOutcomeAsync(PendingExportStatus status, bool attempted)
    {
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false);
        var create = AdPendingExports(arrangement).Single();
        MarkAttempted(create, status, attempted);

        // The base rule's mapped attribute changes at the source while the Create awaits confirmation; the add-on rule stays in scope.
        arrangement.JaneHrObject.AttributeValues.Single(v => v.Attribute?.Name == "DisplayName").StringValue = "Jane Jones";
        await ModifyCsoAsync(arrangement.JaneHrObject);
        var activity = await RunHrFullSyncAsync(arrangement, "Display name changed");

        var outcomes = StagedUpdateOutcomes(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes, Has.Count.EqualTo(1), "the change appended behind the Create is recorded once");
            Assert.That(outcomes.SingleOrDefault()?.TargetEntityId, Is.EqualTo(create.Id));
            Assert.That(outcomes.SingleOrDefault()?.DetailCount, Is.EqualTo(1), "the one changed attribute");
        }
    }

    [Test]
    public async Task FullSync_AMappedAttributeChangesWhileTheCreateWasAttempted_DoesNotCountAValueTheCreateAlreadyCarriesAsync()
    {
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false, addOnAlsoWritesDepartment: true);
        var create = AdPendingExports(arrangement).Single();
        MarkAttempted(create, PendingExportStatus.Pending, attempted: true);
        // An expression mapping is evaluated again on any change to the person, so it restates the value the Create already carries.
        var departmentSource = arrangement.Departing.AttributeFlowRules
            .Single(mapping => mapping.TargetConnectedSystemAttribute?.Name == "Department").Sources.Single();
        departmentSource.MetaverseAttribute = null;
        departmentSource.MetaverseAttributeId = null;
        departmentSource.Expression = "mv[\"EmployeeId\"]";

        arrangement.JaneHrObject.AttributeValues.Single(v => v.Attribute?.Name == "DisplayName").StringValue = "Jane Jones";
        await ModifyCsoAsync(arrangement.JaneHrObject);
        var activity = await RunHrFullSyncAsync(arrangement, "Display name changed");

        var outcomes = StagedUpdateOutcomes(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes, Has.Count.EqualTo(1), "the changed attribute is recorded");
            Assert.That(outcomes.SingleOrDefault()?.DetailCount, Is.EqualTo(1), "and not the Department the Create already carries with the same value");
            Assert.That(AdPendingExports(arrangement).Single().AttributeValueChanges.Count(c => c.Attribute?.Name == "Department"), Is.EqualTo(1),
                "which the Create still carries once");
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_AddOnRuleStartsCoveringWhileTheCreateWasAttempted_ReturnsTheAppendedChangesAsync()
    {
        var arrangement = await ArrangeAddOnStartsCoveringAsync();
        var account = AdAccount(arrangement);
        var create = AdPendingExports(arrangement).Single();
        MarkAttempted(create, PendingExportStatus.Pending, attempted: true);
        var mvo = SyncRepo.MetaverseObjects[JaneMvoId()];
        mvo.AttributeValues.Single(v => v.Attribute?.Name == arrangement.LeaveAttribute).StringValue = arrangement.LeaveValue;
        var cache = await Jim.ExportEvaluation.BuildExportEvaluationCacheAsync();
        await Jim.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(cache, [mvo.Id]);

        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes: [], cache, deferSave: true, existingPendingExports: []);

        var appended = result.AppendedChanges.SingleOrDefault();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.PendingExports, Is.Empty, "the Create is never re-staged");
            Assert.That(result.AppendedChanges, Has.Count.EqualTo(1));
            Assert.That(appended?.PendingExportId, Is.EqualTo(create.Id), "naming the Create");
            Assert.That(appended?.ConnectedSystemObjectId, Is.EqualTo(account.Id), "and the account");
            Assert.That(appended?.SyncRuleId, Is.EqualTo(arrangement.Remaining.Id), "and the rule");
            Assert.That(appended?.Changes.Select(c => (c.Attribute?.Name, c.StringValue)), Is.EqualTo(new[] { ("EmployeeId", (string?)"EMP001") }),
                "and the change appended");
        }
    }

    [TestCase(false, TestName = "FindAccountsNotCreatedYetToRecallFrom_EveryRecordedRuleStillCovers_NamesNoAccountAsync")]
    [TestCase(true, TestName = "FindAccountsNotCreatedYetToRecallFrom_ARecordedRuleNoLongerCovers_NamesTheAccountAsync")]
    public async Task FindAccountsNotCreatedYetToRecallFrom_AnAccountNotCreatedYet_IsNamedOnlyWhenARuleStoppedCoveringItAsync(bool addOnLeaves)
    {
        // The recall plan reads an account's Pending Export from the database for each account this names, on every evaluation of
        // its Metaverse Object. An account whose rules all still cover it has nothing to recall, so it must cost no read (#3209).
        var arrangement = await ArrangeAddOnLeavesAsync(OutboundOutOfScopeAction.RecallValues, confirmAccount: false);
        var account = AdAccount(arrangement);
        Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == account.Id && c.SyncRuleId == arrangement.Departing.Id), Is.True,
            "arrange: the add-on rule's coverage of the account not created yet is recorded");
        var mvo = SyncRepo.MetaverseObjects[JaneMvoId()];
        var cache = await Jim.ExportEvaluation.BuildExportEvaluationCacheAsync();
        await Jim.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(cache, [mvo.Id]);
        var exportRules = cache.ExportRulesByMvoTypeId[mvo.Type!.Id];
        var covering = exportRules.Where(rule => !addOnLeaves || rule.Id != arrangement.Departing.Id).ToList();
        var groups = SyncEngine.PlanExportGroups(covering, systemId => cache.CsoLookup.GetValueOrDefault((mvo.Id, systemId)));

        var named = ExportEvaluationServer.FindAccountsNotCreatedYetToRecallFrom(mvo, cache, exportRules, groups, handOvers: []);

        Assert.That(named.Select(a => a.Id), Is.EqualTo(addOnLeaves ? [account.Id] : Array.Empty<Guid>()));
    }

    // -- The creating rule leaves while its Create is unsent and another provisioning rule covers the object (#3197) ----------------

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_CreatingRuleSetToLeaveLeavesWhileItsCreateIsUnsent_CancelsItAndProvisionsAfreshAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileItsCreateIsUnsent_CancelsItAndProvisionsAfreshAsync")]
    public async Task FullSync_CreatingRuleLeavesWhileItsCreateIsUnsent_CancelsItAndProvisionsAfreshAsync(OutboundOutOfScopeAction action)
    {
        // The account was never created: there is nothing to hand over. The unsent Create and its placeholder account (which still
        // carries the departed rule's identifier) are cancelled, and the rule that still covers the object provisions the account
        // with its own values, whatever the departed rule's Out-of-Scope Action says.
        var arrangement = await ArrangeHandOffAsync(action, confirmAccount: false);
        var oldAccountId = AdAccount(arrangement).Id;
        var oldCreate = AdPendingExports(arrangement).Single();
        Assert.That(oldCreate.ProvisioningSyncRuleId, Is.EqualTo(arrangement.Departing.Id), "arrange: the departing rule creates the account");

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        var account = AdAccount(arrangement);
        var create = AdPendingExports(arrangement).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(oldAccountId), Is.False, "the placeholder account is gone");
            Assert.That(SyncRepo.PendingExports.ContainsKey(oldCreate.Id), Is.False, "and so is the old Create");
            Assert.That(account.Id, Is.Not.EqualTo(oldAccountId), "the account is a new one");
            Assert.That(account.Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning));
            Assert.That(SyncEngine.ManagingExportRuleId(account), Is.EqualTo(arrangement.Remaining.Id), "managed by the rule that still covers the object");
            Assert.That(create.ConnectedSystemObjectId, Is.EqualTo(account.Id), "the one Pending Export is for the new account");
            Assert.That(create.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(create.ProvisioningSyncRuleId, Is.EqualTo(arrangement.Remaining.Id), "created by the remaining rule");
            Assert.That(create.AttributeValueChanges.Select(c => (c.SyncRuleId, c.Attribute?.Name, c.StringValue)),
                Is.EqualTo(new[] { ((int?)arrangement.Remaining.Id, (string?)"EmployeeId", (string?)"EMP001") }),
                "it carries the remaining rule's value and nothing of the departed rule's");
        }
    }

    [TestCase(OutboundOutOfScopeAction.LeaveValues, ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Standard, TestName = "FullSync_CreatingRuleSetToLeaveLeavesWhileItsCreateIsUnsent_RecordsTheCancellationAndTheNewProvisioningAtStandardAsync")]
    [TestCase(OutboundOutOfScopeAction.LeaveValues, ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed, TestName = "FullSync_CreatingRuleSetToLeaveLeavesWhileItsCreateIsUnsent_RecordsTheCancellationAndTheNewProvisioningAtDetailedAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Standard, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileItsCreateIsUnsent_RecordsTheCancellationAndTheNewProvisioningAtStandardAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileItsCreateIsUnsent_RecordsTheCancellationAndTheNewProvisioningAtDetailedAsync")]
    public async Task FullSync_CreatingRuleLeavesWhileItsCreateIsUnsent_RecordsTheCancellationAndTheNewProvisioningAsync(
        OutboundOutOfScopeAction action, ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel level)
    {
        SyncRepo.SetSyncOutcomeTrackingLevel(level);
        var arrangement = await ArrangeHandOffAsync(action, confirmAccount: false);

        var activity = await LeaveTheDepartingRuleScopeAsync(arrangement);

        var outcomes = activity.RunProfileExecutionItems.SelectMany(item => item.SyncOutcomes).ToList();
        var provisioned = outcomes.Where(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled), Is.EqualTo(1),
                "the cancellation is recorded once");
            Assert.That(provisioned, Has.Count.EqualTo(1), "and so is the provisioning of the new account");
            Assert.That(provisioned.SingleOrDefault()?.SyncRuleId, Is.EqualTo(arrangement.Remaining.Id), "by the remaining rule");
            Assert.That(outcomes.Select(o => o.OutcomeType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule),
                "nothing was handed over");
            Assert.That(outcomes.Select(o => o.OutcomeType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn),
                "and nothing was withdrawn from a Create that no longer exists");
        }
    }

    [Test]
    public async Task FullSync_CreatingRuleLeavesWhileItsCreateIsUnsentAndAnAddOnRuleCovers_TheAddOnsValuesAndCoverageMoveToTheNewAccountAsync()
    {
        var arrangement = await ArrangeHandOffAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false, withDepartmentAddOn: true);
        var oldAccountId = AdAccount(arrangement).Id;
        var addOn = _departmentAddOn!;
        Assert.That(AdPendingExports(arrangement).Single().AttributeValueChanges.Any(c => c.SyncRuleId == addOn.Id), Is.True,
            "arrange: the add-on rule's value is in the old Create");
        Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == oldAccountId && c.SyncRuleId == addOn.Id), Is.True,
            "arrange: and its coverage is recorded against the old account");

        await LeaveTheDepartingRuleScopeAsync(arrangement);

        var account = AdAccount(arrangement);
        var create = AdPendingExports(arrangement).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.ConnectedSystemObjectId, Is.EqualTo(account.Id));
            Assert.That(create.ProvisioningSyncRuleId, Is.EqualTo(arrangement.Remaining.Id));
            Assert.That(create.AttributeValueChanges.Select(c => (c.SyncRuleId, c.Attribute?.Name, c.StringValue)).OrderBy(c => c.Name),
                Is.EqualTo(new[]
                {
                    ((int?)addOn.Id, (string?)"Department", (string?)"EMP001"),
                    ((int?)arrangement.Remaining.Id, (string?)"EmployeeId", (string?)"EMP001")
                }),
                "the new Create carries the add-on rule's value beside the remaining rule's");
            Assert.That(SyncRepo.ExportRuleCoverages.Where(c => c.ConnectedSystemObjectId == account.Id).Select(c => c.SyncRuleId), Is.EqualTo(new[] { addOn.Id }),
                "the add-on rule's coverage is recorded against the new account");
            Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == oldAccountId), Is.False,
                "and no coverage survives for the deleted one");
        }
    }

    [TestCase(PendingExportStatus.Executing, false, OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_CreatingRuleSetToLeaveLeavesWhileTheCreateIsExecuting_HandsTheAccountOverAndSendsTheNewManagersValuesBehindTheCreateAsync")]
    [TestCase(PendingExportStatus.Exported, false, OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_CreatingRuleSetToLeaveLeavesWhileTheCreateAwaitsItsConfirmingImport_HandsTheAccountOverAndSendsTheNewManagersValuesBehindTheCreateAsync")]
    [TestCase(PendingExportStatus.ExportNotConfirmed, false, OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_CreatingRuleSetToLeaveLeavesWhileTheCreateWasExportedButNotConfirmed_HandsTheAccountOverAndSendsTheNewManagersValuesBehindTheCreateAsync")]
    [TestCase(PendingExportStatus.Pending, true, OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_CreatingRuleSetToLeaveLeavesWhileTheCreateWasAttemptedAndIsRetrying_HandsTheAccountOverAndSendsTheNewManagersValuesBehindTheCreateAsync")]
    [TestCase(PendingExportStatus.Executing, false, OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileTheCreateIsExecuting_HandsTheAccountOverSendsTheNewManagersValuesAndRecallsTheDepartedRulesBehindTheCreateAsync")]
    [TestCase(PendingExportStatus.Exported, false, OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileTheCreateAwaitsItsConfirmingImport_HandsTheAccountOverSendsTheNewManagersValuesAndRecallsTheDepartedRulesBehindTheCreateAsync")]
    [TestCase(PendingExportStatus.ExportNotConfirmed, false, OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileTheCreateWasExportedButNotConfirmed_HandsTheAccountOverSendsTheNewManagersValuesAndRecallsTheDepartedRulesBehindTheCreateAsync")]
    [TestCase(PendingExportStatus.Pending, true, OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileTheCreateWasAttemptedAndIsRetrying_HandsTheAccountOverSendsTheNewManagersValuesAndRecallsTheDepartedRulesBehindTheCreateAsync")]
    public async Task FullSync_CreatingRuleLeavesWhileTheCreateMayHaveBeenSent_HandsTheAccountOverAndStagesTheFollowUpBehindTheCreateAsync(
        PendingExportStatus status, bool attempted, OutboundOutOfScopeAction action)
    {
        // A Connector may already have created the account, so it is not cancelled: the covering rule takes it over (#2822), and
        // the follow-up work (its full send, the departed rule's recall) is appended behind the Create (#3209), as for an account
        // that exists. What the Create carries is not withdrawn: it may already have been written.
        var arrangement = await ArrangeHandOffAsync(action, confirmAccount: false);
        var accountId = AdAccount(arrangement).Id;
        var create = AdPendingExports(arrangement).Single();
        create.Status = status;
        if (attempted)
        {
            create.LastAttemptedAt = DateTime.UtcNow;
            create.ErrorCount = 1;
        }

        var departedChangeBefore = create.AttributeValueChanges.Single(c => c.SyncRuleId == arrangement.Departing.Id);

        var activity = await LeaveTheDepartingRuleScopeAsync(arrangement);

        var outcomes = activity.RunProfileExecutionItems.SelectMany(item => item.SyncOutcomes).Select(o => o.OutcomeType).ToList();
        var after = AdPendingExports(arrangement).Single();
        var newManagersChanges = after.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Remaining.Id).ToList();
        var departedChanges = after.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Departing.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(arrangement).Id, Is.EqualTo(accountId), "the same account");
            Assert.That(SyncEngine.ManagingExportRuleId(AdAccount(arrangement)), Is.EqualTo(arrangement.Remaining.Id), "now managed by the covering rule");
            Assert.That(after.Id, Is.EqualTo(create.Id), "the same Create row");
            Assert.That(after.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "still a Create");
            Assert.That(after.Status, Is.EqualTo(status), "in the same state");
            Assert.That(newManagersChanges.Select(c => (c.Attribute?.Name, c.StringValue, c.Status)),
                Is.EqualTo(new[] { ("EmployeeId", (string?)"EMP001", PendingExportAttributeChangeStatus.Pending) }),
                "the new managing rule's every value is appended behind the Create");
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled));
            if (action == OutboundOutOfScopeAction.RecallValues)
            {
                Assert.That(departedChanges.Select(c => (c.Attribute?.Name, IsClear(c))), Is.EqualTo(new[] { ("DisplayName", true) }),
                    "the departed rule's value in the Create is replaced by its clear");
                Assert.That(departedChanges.Single().Id, Is.Not.EqualTo(departedChangeBefore.Id));
                Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "and the recall is recorded");
            }
            else
            {
                Assert.That(departedChanges.Select(c => c.Id), Is.EqualTo(new[] { departedChangeBefore.Id }), "the departed rule's value in the Create is left as it is");
                Assert.That(departedChanges.Single().StringValue, Is.EqualTo("Jane Smith"));
                Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            }
        }
    }

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "FullSync_CreatingRuleSetToLeaveLeavesWhileTheAccountHasNoPersistedPendingExport_HandsTheAccountOverAndStagesAnUpdateWithTheNewManagersValuesAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "FullSync_CreatingRuleSetToRecallLeavesWhileTheAccountHasNoPersistedPendingExport_HandsTheAccountOverAndStagesAnUpdateWithTheNewManagersValuesAndTheRecallAsync")]
    public async Task FullSync_CreatingRuleLeavesWhileTheAccountHasNoPersistedPendingExport_HandsTheAccountOverAndStagesAnUpdateAsync(OutboundOutOfScopeAction action)
    {
        // A Pending Provisioning account with no persisted Pending Export is one whose Create was sent and auto-confirmed away, or one
        // created earlier on the page: neither is provably unsent, so the covering rule takes it over and what follows is staged as an
        // Update for the account (#3209), which the export holds back until the Create is confirmed.
        var arrangement = await ArrangeHandOffAsync(action, confirmAccount: false);
        var accountId = AdAccount(arrangement).Id;
        SyncRepo.ClearAllPendingExports();

        var activity = await LeaveTheDepartingRuleScopeAsync(arrangement);

        var outcomes = activity.RunProfileExecutionItems.SelectMany(item => item.SyncOutcomes).Select(o => o.OutcomeType).ToList();
        var staged = AdPendingExports(arrangement).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(arrangement).Id, Is.EqualTo(accountId));
            Assert.That(AdAccount(arrangement).Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning), "the account is still not confirmed");
            Assert.That(SyncEngine.ManagingExportRuleId(AdAccount(arrangement)), Is.EqualTo(arrangement.Remaining.Id));
            Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
            Assert.That(outcomes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled));
            Assert.That(staged.ConnectedSystemObjectId, Is.EqualTo(accountId));
            Assert.That(staged.ChangeType, Is.EqualTo(PendingExportChangeType.Update), "an Update, never a second Create");
            Assert.That(staged.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Remaining.Id).Select(c => (c.Attribute?.Name, c.StringValue)),
                Is.EqualTo(new[] { ("EmployeeId", (string?)"EMP001") }), "carrying the new managing rule's values");
            if (action == OutboundOutOfScopeAction.RecallValues)
            {
                Assert.That(staged.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Departing.Id).Select(c => (c.Attribute?.Name, IsClear(c))),
                    Is.EqualTo(new[] { ("DisplayName", true) }), "and the departed rule's clear");
                Assert.That(outcomes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            }
            else
            {
                Assert.That(staged.AttributeValueChanges.Where(c => c.SyncRuleId == arrangement.Departing.Id), Is.Empty);
            }
        }
    }

    [TestCase(true, TestName = "EvaluateExportRulesWithNoNetChangeDetectionAsync_CreatingRuleLeavesWhileItsCreateIsUnsentOnAPageThatDefersItsSavesAsync")]
    [TestCase(false, TestName = "EvaluateExportRulesWithNoNetChangeDetectionAsync_CreatingRuleLeavesWhileItsCreateIsUnsentAndTheSavesAreImmediateAsync")]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_CreatingRuleLeavesWhileItsCreateIsUnsent_CancelsAndProvisionsAfreshAndTheDepartedRulesExitLeavesTheNewAccountAloneAsync(bool deferSave)
    {
        // The in-scope evaluation runs before the out-of-scope one for the same object. The departed rule's exit must then find an
        // account another rule manages, and leave it alone: not cancel it, not deprovision it, not disconnect it.
        var arrangement = await ArrangeHandOffAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false);
        var oldAccountId = AdAccount(arrangement).Id;
        var oldCreate = AdPendingExports(arrangement).Single();
        var mvo = SyncRepo.MetaverseObjects[JaneMvoId()];
        mvo.AttributeValues.Single(v => v.Attribute?.Name == arrangement.LeaveAttribute).StringValue = arrangement.LeaveValue;
        var cache = await Jim.ExportEvaluation.BuildExportEvaluationCacheAsync();
        await Jim.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(cache, [mvo.Id]);
        var changed = mvo.AttributeValues.Where(v => v.Attribute?.Name == arrangement.LeaveAttribute).ToList();
        var page = new List<PendingExport>();

        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changed, cache, deferSave: deferSave, existingPendingExports: page);
        page.AddRange(result.PendingExports);

        var workingSet = new ExportEvaluationWorkingSet();
        var deprovisioning = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo, cache, workingSet, page);

        var freshAccount = cache.CsoLookup[(mvo.Id, arrangement.Ad.Id)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HandOvers, Is.Empty, "nothing is handed over");
            Assert.That(result.CancelledProvisionings.Select(c => c.ConnectedSystemObjectId), Is.EqualTo(new[] { oldAccountId }), "the old account's provisioning is cancelled");
            Assert.That(result.ProvisioningCsosToCreate.Select(c => c.Id), Is.EqualTo(new[] { freshAccount.Id }), "and a new account is provisioned");
            Assert.That(freshAccount.Id, Is.Not.EqualTo(oldAccountId));
            Assert.That(result.PendingExports.Single().ProvisioningSyncRuleId, Is.EqualTo(arrangement.Remaining.Id));
            Assert.That(SyncRepo.PendingExports.ContainsKey(oldCreate.Id), Is.False, "the old Create is deleted from the store");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(oldAccountId), Is.False, "and so is the old account");
            Assert.That(deprovisioning, Is.Empty, "the departed rule's exit stages nothing for the new account");
            Assert.That(workingSet.CancelledProvisionings, Is.Empty, "it does not cancel it");
            Assert.That(workingSet.Disconnections, Is.Empty, "or disconnect it");
            Assert.That(workingSet.JoinsKept, Is.Empty);
            Assert.That(cache.CsoLookup[(mvo.Id, arrangement.Ad.Id)].Id, Is.EqualTo(freshAccount.Id), "the new account is still the page's account for the object");
            Assert.That(SyncEngine.ManagingExportRuleId(freshAccount), Is.EqualTo(arrangement.Remaining.Id));
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_CancelledCreateAlsoSitsInThePagesBatch_DropsItFromTheBatchAsync()
    {
        var arrangement = await ArrangeHandOffAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false);
        var oldCreate = AdPendingExports(arrangement).Single();
        var page = new List<PendingExport> { oldCreate };

        var (_, result) = await EvaluateJaneLeavingTheDepartingRuleAsync(arrangement, page);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page, Does.Not.Contain(oldCreate), "the cancelled Create is no longer in the page's batch, so the flush cannot write it back");
            Assert.That(result.CancelledProvisionings, Has.Count.EqualTo(1));
            Assert.That(result.PendingExports.Single().ConnectedSystemObjectId, Is.Not.EqualTo(oldCreate.ConnectedSystemObjectId));
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_CreatingRuleLeavesWhileItsCreateExistsOnlyInThePagesBatch_HandsTheAccountOverAsync()
    {
        // As an account created earlier on the same page: its Create is only in the batch, so nothing was persisted to cancel.
        var arrangement = await ArrangeHandOffAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false);
        var staged = AdPendingExports(arrangement).Single();
        SyncRepo.ClearAllPendingExports();
        var page = new List<PendingExport> { staged };

        var (_, result) = await EvaluateJaneLeavingTheDepartingRuleAsync(arrangement, page);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HandOvers, Has.Count.EqualTo(1));
            Assert.That(result.CancelledProvisionings, Is.Empty);
            Assert.That(page, Does.Contain(staged), "the staged Create stays in the batch");
            Assert.That(result.ProvisioningCsosToCreate, Is.Empty);
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_CreatingRuleLeavesUnderRecallSemantics_HandsNothingOverAndCancelsNothingAsync()
    {
        // Reference recall asserts nothing about who manages an object, so it neither takes an account over nor cancels one.
        var arrangement = await ArrangeHandOffAsync(OutboundOutOfScopeAction.LeaveValues, confirmAccount: false);
        var oldAccountId = AdAccount(arrangement).Id;
        var mvo = SyncRepo.MetaverseObjects[JaneMvoId()];
        mvo.AttributeValues.Single(v => v.Attribute?.Name == arrangement.LeaveAttribute).StringValue = arrangement.LeaveValue;
        var cache = await Jim.ExportEvaluation.BuildExportEvaluationCacheAsync();
        await Jim.ExportEvaluation.RefreshExportEvaluationCacheForPageAsync(cache, [mvo.Id]);

        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, mvo.AttributeValues.Where(v => v.Attribute?.Name == arrangement.LeaveAttribute).ToList(), cache, deferSave: true,
            existingPendingExports: [], recallSemantics: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HandOvers, Is.Empty);
            Assert.That(result.CancelledProvisionings, Is.Empty);
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(oldAccountId), Is.True);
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
    private async Task<Arrangement> ArrangeHandOffAsync(OutboundOutOfScopeAction action, bool confirmAccount = true, bool withDepartmentAddOn = false)
    {
        var (hr, jane, ad, baseRule, addOnRule) = await ArrangeRulesAsync(addOnProvisions: true, addOnScope: null, baseDisplayNameScope: "Jane Smith",
            addOnDisplayNameScope: "Jane Doe", addOnAction: action, baseAction: action, withDepartmentAddOn: withDepartmentAddOn);
        var arrangement = new Arrangement(hr, jane, ad, baseRule, addOnRule, "DisplayName", "EmployeeId", "EMP001", "DisplayName", "Jane Doe");
        await ProvisionAndConfirmAsync(arrangement, confirmAccount);
        return arrangement;
    }

    /// <summary>
    /// "AD Base Accounts" (provisions, writes DisplayName) manages the account throughout; the add-on rule "AD Manager Attributes"
    /// (writes EmployeeId, in scope only while the display name is "Jane Doe") starts covering it when the display name changes.
    /// In the arrangement's terms the base rule is "Departing" (the one whose attribute the change moves) and the add-on "Remaining".
    /// </summary>
    private async Task<Arrangement> ArrangeAddOnStartsCoveringAsync()
    {
        var (hr, jane, ad, baseRule, addOnRule) = await ArrangeRulesAsync(addOnProvisions: false, addOnScope: null, baseDisplayNameScope: null,
            addOnDisplayNameScope: "Jane Doe", addOnAction: OutboundOutOfScopeAction.LeaveValues, baseAction: OutboundOutOfScopeAction.LeaveValues);
        var arrangement = new Arrangement(hr, jane, ad, baseRule, addOnRule, "DisplayName", "EmployeeId", "EMP001", "DisplayName", "Jane Doe");
        await ProvisionAndConfirmAsync(arrangement, confirmAccount: false);
        return arrangement;
    }

    private async Task<(ConnectedSystem Hr, ConnectedSystemObject Jane, ConnectedSystem Ad, SyncRule BaseRule, SyncRule AddOnRule)> ArrangeRulesAsync(
        bool addOnProvisions, string? addOnScope, string? baseDisplayNameScope, string? addOnDisplayNameScope,
        OutboundOutOfScopeAction addOnAction, OutboundOutOfScopeAction baseAction, bool addOnAlsoWritesDepartment = false, bool withDepartmentAddOn = false)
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
        var adType = await CreateCsoTypeAsync(ad.Id, "user", addOnAlsoWritesDepartment || withDepartmentAddOn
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
        if (withDepartmentAddOn)
        {
            // A third rule that only adds an attribute and covers the person throughout.
            _departmentAddOn = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Department Add-On", enableProvisioning: false);
            AddExportFlow(_departmentAddOn, adType, "Department", mvEmployeeId);
            _departmentAddOn.CoverageRecordedAt = DateTime.UtcNow;
        }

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
