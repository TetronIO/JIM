// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Connectors.Mock;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using JIM.Worker.Tests.Support;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// An export Synchronisation Rule deprovisions only the accounts it covered or manages (#3170). An account an import rule
/// joined or projected is managed by no export rule, so an export rule on its Connected System whose scope its Metaverse
/// Object was never in has no claim on it: the rule's Deprovisioning Action must not apply. An account the rule did cover
/// (its Export Rule Coverage record lists the rule) is still deprovisioned when its Metaverse Object leaves the rule's scope.
/// </summary>
[TestFixture]
public class ExportRuleNeverCoveredDeprovisioningTests : WorkflowTestBase
{
    private const string Staff = "Staff";
    private const string Intern = "Intern";
    private const string AliceEmployeeId = "EMP001";
    private const string BobEmployeeId = "EMP002";
    private const string CarolEmployeeId = "EMP003";

    // -- Never covered: the rule's Deprovisioning Action does not apply (#3170) ----------------------------------------

    [Test]
    public async Task FullSync_ObjectsAnImportRuleProjectedOutsideASameSystemExportRulesScope_StayJoinedToTheirMetaverseObjectsAsync()
    {
        // One Connected System projects Alice, Bob and Carol; an export rule on the same system covers Alice only, does
        // not provision, and is set to Disconnect. It never had Bob or Carol in scope, so it must leave their joins alone.
        var arrangement = await ArrangeSameSystemAsync(OutboundDeprovisionAction.Disconnect);

        await RunFullSyncAsync(arrangement.Directory, "Full Sync 1");
        var projected = PeopleByEmployeeId();
        await RunFullSyncAsync(arrangement.Directory, "Full Sync 2");

        var people = PeopleByEmployeeId();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(projected[BobEmployeeId], Has.Count.EqualTo(1), "arrange: the first synchronisation projects Bob once");
            Assert.That(projected[CarolEmployeeId], Has.Count.EqualTo(1), "arrange: the first synchronisation projects Carol once");
            Assert.That(arrangement.Alice.MetaverseObjectId, Is.EqualTo(projected[AliceEmployeeId].Single()), "Alice is in the rule's scope and stays joined");
            Assert.That(arrangement.Bob.MetaverseObjectId, Is.EqualTo(projected[BobEmployeeId].Single()),
                "the export rule never had Bob in scope, so its Disconnect does not break the join the import rule made");
            Assert.That(arrangement.Carol.MetaverseObjectId, Is.EqualTo(projected[CarolEmployeeId].Single()),
                "the export rule never had Carol in scope, so its Disconnect does not break the join the import rule made");
            Assert.That(people[BobEmployeeId], Has.Count.EqualTo(1), "Bob is not projected a second time as a new Metaverse Object");
            Assert.That(people[CarolEmployeeId], Has.Count.EqualTo(1), "Carol is not projected a second time as a new Metaverse Object");
            Assert.That(SyncRepo.MetaverseObjects, Has.Count.EqualTo(3), "three people, three Metaverse Objects");
            Assert.That(CoverageOf(arrangement.Bob).Concat(CoverageOf(arrangement.Carol)), Is.Empty, "the rule is never recorded as covering them");
        }
    }

    [Test]
    public async Task FullSync_ObjectsAnImportRuleProjectedOutsideASameSystemExportRulesScopeSetToDelete_StageNoDeleteAsync()
    {
        var arrangement = await ArrangeSameSystemAsync(OutboundDeprovisionAction.Delete);

        await RunFullSyncAsync(arrangement.Directory, "Full Sync 1");
        await RunFullSyncAsync(arrangement.Directory, "Full Sync 2");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingDeletesFor(arrangement.Bob), Is.Empty,
                "the export rule never had Bob in scope, so its Delete is not staged for the object the import rule projected");
            Assert.That(PendingDeletesFor(arrangement.Carol), Is.Empty,
                "the export rule never had Carol in scope, so its Delete is not staged for the object the import rule projected");
            Assert.That(PendingDeletesFor(arrangement.Alice), Is.Empty, "Alice is in the rule's scope");
            Assert.That(CoverageOf(arrangement.Bob).Concat(CoverageOf(arrangement.Carol)), Is.Empty, "the rule is never recorded as covering them");
        }
    }

    // -- Covered, then leaves: the rule's Deprovisioning Action still applies (guards against over-fixing #3170) -------

    [TestCase(true, TestName = "FullSync_AnImportJoinedAccountLeavesTheScopeOfAProvisioningRuleThatCoveredIt_WhileAnImportRuleHoldsIt_KeepsTheJoinAsync")]
    [TestCase(false, TestName = "FullSync_AnImportJoinedAccountLeavesTheScopeOfANonProvisioningRuleThatCoveredIt_WhileAnImportRuleHoldsIt_KeepsTheJoinAsync")]
    public async Task FullSync_AnImportJoinedAccountLeavesTheScopeOfARuleThatCoveredIt_WhileAnImportRuleHoldsIt_KeepsTheJoinAsync(bool ruleProvisions)
    {
        // #3170: AD's import rule made the join and still has the account in scope, so the export rule's Disconnect cannot end
        // it. (These two tests were guards that the Disconnect applied; their arrangement has an enabled import rule holding
        // the account, which since #3170 keeps the join.)
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions);

        await MoveJaneToAsync(arrangement, Intern);
        var activity = await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");
        var kept = activity.RunProfileExecutionItems.SelectMany(i => i.SyncOutcomes)
            .Where(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept).ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arrangement.Account.MetaverseObjectId, Is.EqualTo(arrangement.JaneMvoId), "the import rule still holds the join");
            Assert.That(PendingDeletesFor(arrangement.Account), Is.Empty, "nothing is staged");
            Assert.That(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == arrangement.Ad.Id), Is.Empty, "no Pending Export of any kind");
            Assert.That(CoverageOf(arrangement.Account), Is.Empty, "the rule's coverage of the account has ended");
            Assert.That(kept, Has.Count.EqualTo(1), "the kept join is recorded once");
            Assert.That(kept.SingleOrDefault()?.SyncRuleId, Is.EqualTo(arrangement.ExportRule.Id), "naming the export rule");
            Assert.That(kept.SingleOrDefault()?.DetailMessage, Does.Contain("AD Import"), "and the import rule that holds the join");
            Assert.That(arrangement.JaneHrObject.MetaverseObjectId, Is.EqualTo(arrangement.JaneMvoId), "Jane stays joined to HR");
        }

        var further = await RunFullSyncAsync(arrangement.Hr, "A further synchronisation");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(further.RunProfileExecutionItems.SelectMany(i => i.SyncOutcomes)
                .Where(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept), Is.Empty,
                "the rule no longer covers the account, so a further synchronisation records nothing more");
            Assert.That(arrangement.Account.MetaverseObjectId, Is.EqualTo(arrangement.JaneMvoId));
        }
    }

    // -- A kept join exports nothing: the departing rule's queued changes are withdrawn (#3170) -------------------------

    [Test]
    public async Task FullSync_KeptJoinWhileTheDepartingRuleHasAQueuedUpdate_WithdrawsItAndRemovesThePendingExportAsync()
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, (arrangement.ExportRule.Id, "DisplayName"));

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arrangement.Account.MetaverseObjectId, Is.EqualTo(arrangement.JaneMvoId), "the join is kept");
            Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.False,
                "a kept join exports nothing: the change the departing rule queued while Jane was in scope is withdrawn, and the Pending Export with it");
        }
    }

    [Test]
    public async Task FullSync_KeptJoinWhileTheDepartingRuleHasAQueuedUpdate_WithdrawsAChangeAwaitingARetryTooAsync()
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Exported, (arrangement.ExportRule.Id, "DisplayName"));
        queued.AttributeValueChanges.Single().Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");

        Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.False, "an unconfirmed change is queued work too");
    }

    [Test]
    public async Task FullSync_KeptJoinWhileThePendingExportAlsoHoldsOtherRulesChanges_WithdrawsOnlyTheDepartingRulesChangeAsync()
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending,
            (arrangement.ExportRule.Id, "DisplayName"), (arrangement.ExportRule.Id + 1000, "EmployeeId"), (null, "ExternalId"));
        var ownedByOtherRule = queued.AttributeValueChanges.Single(c => c.SyncRuleId == arrangement.ExportRule.Id + 1000);
        var unattributed = queued.AttributeValueChanges.Single(c => c.SyncRuleId == null);

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arrangement.Account.MetaverseObjectId, Is.EqualTo(arrangement.JaneMvoId), "the join is kept");
            Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.True, "the Pending Export survives with the other changes");
            Assert.That(SyncRepo.PendingExports[queued.Id].AttributeValueChanges.Select(c => c.Id),
                Is.EquivalentTo(new[] { ownedByOtherRule.Id, unattributed.Id }), "only the departing rule's change went");
        }
    }

    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_KeptJoinWhileTheDepartingRulesChangeSitsOnAStagedInMemoryPendingExport_WithdrawsItAndRecordsItAsync()
    {
        // The page's staged Pending Exports (a drift correction, or a merge replacement) are not in the database yet, so a lookup
        // there cannot find the change. A sibling rule on the same system and Object Type cannot stage in the same evaluation: its
        // being in scope keeps the account before the departing rule's Disconnect is reached.
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        var mvo = SyncRepo.MetaverseObjects[arrangement.JaneMvoId];
        mvo.AttributeValues.Single(v => v.Attribute?.Name == "Type").StringValue = Intern;
        var staged = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending,
            (arrangement.ExportRule.Id, "DisplayName"), (arrangement.ExportRule.Id + 1000, "EmployeeId"));
        SyncRepo.ClearAllPendingExports();
        var stagedList = new List<PendingExport> { staged };
        var workingSet = new ExportEvaluationWorkingSet();

        await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo, workingSet, stagedList);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(workingSet.JoinsKept, Has.Count.EqualTo(1), "arrange: the join is kept");
            Assert.That(staged.AttributeValueChanges.Select(c => c.SyncRuleId), Is.EqualTo(new int?[] { arrangement.ExportRule.Id + 1000 }),
                "only the departing rule's staged change went");
            Assert.That(stagedList, Does.Contain(staged), "the staged Pending Export survives with the other rule's change");
            Assert.That(workingSet.Withdrawals.SingleOrDefault()?.Changes, Has.Count.EqualTo(1), "and the withdrawal is recorded for the run to report");
            Assert.That(workingSet.Withdrawals.SingleOrDefault()?.SyncRuleId, Is.EqualTo(arrangement.ExportRule.Id));
        }
    }

    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_KeptJoinWhileTheStagedInMemoryPendingExportHoldsOnlyTheDepartingRulesChange_RemovesItFromTheListAsync()
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        var mvo = SyncRepo.MetaverseObjects[arrangement.JaneMvoId];
        mvo.AttributeValues.Single(v => v.Attribute?.Name == "Type").StringValue = Intern;
        var staged = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, (arrangement.ExportRule.Id, "DisplayName"));
        SyncRepo.ClearAllPendingExports();
        var stagedList = new List<PendingExport> { staged };

        await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo, new ExportEvaluationWorkingSet(), stagedList);

        Assert.That(stagedList, Is.Empty, "a staged Pending Export left with no changes is not persisted at the page flush");
    }

    [Test]
    public async Task FullSync_KeptJoinWhileTheDepartingRuleHasAQueuedUpdate_ReportsTheWithdrawalBesideTheKeptJoinAsync()
    {
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, (arrangement.ExportRule.Id, "DisplayName"));

        await MoveJaneToAsync(arrangement, Intern);
        var activity = await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");
        var outcomes = activity.RunProfileExecutionItems.SelectMany(i => i.SyncOutcomes).ToList();
        var withdrawn = outcomes.Where(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept), Is.EqualTo(1), "the kept join is recorded");
            Assert.That(withdrawn, Has.Count.EqualTo(1), "and so is the withdrawal");
            Assert.That(withdrawn.SingleOrDefault()?.SyncRuleId, Is.EqualTo(arrangement.ExportRule.Id), "naming the departing rule");
            Assert.That(withdrawn.SingleOrDefault()?.DetailCount, Is.EqualTo(1), "counting the change");
            Assert.That(withdrawn.SingleOrDefault()?.TargetEntityId, Is.EqualTo(arrangement.Account.Id), "for the account");
        }
    }

    [Test]
    public async Task FullSync_KeptJoinWhoseImportRuleScopeCannotBeDecided_WithdrawsTheDepartingRulesQueuedChangeAsync()
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        MakeAdImportRuleScopeUndecidable(arrangement);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Pending, (arrangement.ExportRule.Id, "DisplayName"));

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arrangement.Account.MetaverseObjectId, Is.EqualTo(arrangement.JaneMvoId), "arrange: an undecided scope keeps the join");
            Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.False,
                "a later break unjoins the account and a later keep is the kept-join case, so the change is exported in neither");
        }
    }

    [Test]
    public async Task FullSync_KeptJoinWhileAConnectorIsExecutingTheDepartingRulesUpdate_LeavesItAloneAsync()
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        var queued = SeedQueuedUpdate(arrangement, PendingExportStatus.Executing, (arrangement.ExportRule.Id, "DisplayName"));

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.True, "an export in flight is never touched");
            Assert.That(SyncRepo.PendingExports[queued.Id].AttributeValueChanges, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task FullSync_AnImportJoinedAccountLeavesTheScopeOfADisconnectRuleThatCoveredIt_WhileTheImportRuleHasItOutOfScope_BreaksTheJoinAsync()
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        ScopeAdImportRuleOutOfTheAccount(arrangement);

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(arrangement.Account.MetaverseObjectId, Is.Null, "no import rule has the account in scope, so the Disconnect applies");
            Assert.That(CoverageOf(arrangement.Account), Is.Empty, "and the join takes the coverage with it");
        }
    }

    [Test]
    public async Task FullSync_AnImportJoinedAccountLeavesTheScopeOfADisconnectRuleThatCoveredIt_WhileTheImportRuleIsDisabled_BreaksTheJoinAsync()
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: false);
        DisableAdImportRule(arrangement);

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");

        Assert.That(arrangement.Account.MetaverseObjectId, Is.Null, "a disabled import rule holds nothing, so the Disconnect applies");
    }

    [Test]
    public async Task FullSync_AnAccountTheDepartingRuleProvisionedLeavesTheScopeOfADisconnectRule_BreaksTheJoinWhateverImportRulesExistAsync()
    {
        // The join is the export rule's (it created the account), so no import rule's scope can keep it.
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disconnect, ruleProvisions: true);
        arrangement.Account.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, arrangement.ExportRule, DateTime.UtcNow);

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");

        Assert.That(arrangement.Account.MetaverseObjectId, Is.Null, "the export rule made the join, so only export rules decide it");
    }

    [TestCase(true, TestName = "FullSync_AnImportJoinedAccountLeavesTheScopeOfAProvisioningRuleSetToDeleteThatCoveredIt_StagesADeleteAsync")]
    [TestCase(false, TestName = "FullSync_AnImportJoinedAccountLeavesTheScopeOfANonProvisioningRuleSetToDeleteThatCoveredIt_StagesADeleteAsync")]
    public async Task FullSync_AnImportJoinedAccountLeavesTheScopeOfARuleSetToDeleteThatCoveredIt_StagesADeleteAsync(bool ruleProvisions)
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Delete, ruleProvisions);

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Out of the rule's scope");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingDeletesFor(arrangement.Account), Has.Count.EqualTo(1),
                "the rule covered the account, so its Delete is staged once Jane leaves its scope");
            Assert.That(arrangement.Account.MetaverseObjectId, Is.EqualTo(arrangement.JaneMvoId),
                "the join stays until the confirming import finishes the Delete");
        }
    }

    // -- Deleting the Metaverse Object (#3170) -------------------------------------------------------------------------

    [Test]
    public async Task FullSync_MetaverseObjectDeletedWhileAnImportJoinedAccountWasNeverCoveredByADeleteRule_StagesNoDeleteAndLeavesTheAccountUnjoinedAsync()
    {
        var arrangement = await ArrangeDeletionOfAnImportJoinedAccountAsync(OutboundDeprovisionAction.Delete, ruleCoveredTheAccount: false);

        await DeleteTheMetaverseObjectAsync(arrangement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.MetaverseObjects.ContainsKey(arrangement.MvoId), Is.False, "arrange: the deletion rule deleted the Metaverse Object");
            Assert.That(PendingDeletesFor(arrangement.Account), Is.Empty,
                "the export rule never covered the account and no export rule manages it, so its Delete does not reach it");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(arrangement.Account.Id), Is.True, "the account stays in the Connected System");
            Assert.That(arrangement.Account.MetaverseObjectId, Is.Null, "the account is left unjoined, as for a Disconnect");
        }
    }

    [Test]
    public async Task FullSync_MetaverseObjectDeletedWhileAnImportJoinedAccountWasCoveredByADeleteRule_StagesTheDeleteAsync()
    {
        var arrangement = await ArrangeDeletionOfAnImportJoinedAccountAsync(OutboundDeprovisionAction.Delete, ruleCoveredTheAccount: true);

        await DeleteTheMetaverseObjectAsync(arrangement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.MetaverseObjects.ContainsKey(arrangement.MvoId), Is.False, "arrange: the deletion rule deleted the Metaverse Object");
            Assert.That(PendingDeletesFor(arrangement.Account), Has.Count.EqualTo(1), "the rule covered the account, so its Delete applies");
        }
    }

    private sealed record DeletionArrangement(ConnectedSystem Hr, ConnectedSystemObject HrObject, ConnectedSystemObject Account, Guid MvoId);

    /// <summary>
    /// HR is the authoritative source for a Person whose Metaverse Object is deleted at once when HR lets go of it. AD holds an
    /// account an import rule joined to the person, so no export rule manages it, and an export rule on AD carries the given
    /// Deprovisioning Action. The rule has, or has not, covered the account.
    /// </summary>
    private async Task<DeletionArrangement> ArrangeDeletionOfAnImportJoinedAccountAsync(OutboundDeprovisionAction deprovisionAction, bool ruleCoveredTheAccount)
    {
        var hr = await CreateConnectedSystemAsync("HR");
        var hrType = await CreateCsoTypeAsync(hr.Id, "User");
        var ad = await CreateConnectedSystemAsync("AD");
        var adType = await CreateCsoTypeAsync(ad.Id, "user");
        var mvType = await CreateMvObjectTypeAsync("Person");
        mvType.DeletionRule = MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected;
        mvType.DeletionGracePeriod = TimeSpan.Zero;
        mvType.DeletionTriggerConnectedSystemIds = [hr.Id];
        await DbContext.SaveChangesAsync();

        await CreateImportSyncRuleAsync(hr.Id, hrType, mvType, "HR Import");
        var exportRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Accounts", enableProvisioning: false,
            deprovisionAction: deprovisionAction);
        exportRule.CoverageRecordedAt = DateTime.UtcNow; // a rule created since the coverage record began (#2826)
        await DbContext.SaveChangesAsync();

        var hrObject = await CreateCsoAsync(hr.Id, hrType, "Jane Smith", AliceEmployeeId);
        await RunFullSyncAsync(hr, "HR Joiner");
        hrObject = await ReloadEntityAsync(hrObject);
        var mvoId = hrObject.MetaverseObjectId ?? throw new InvalidOperationException("arrange: HR projects Jane");

        // AD's import rule joined the account: no export rule manages it
        var account = await CreateCsoAsync(ad.Id, adType, "Jane Smith", AliceEmployeeId);
        account.MetaverseObjectId = mvoId;
        account.JoinType = ConnectedSystemObjectJoinType.Joined;
        account.DateJoined = DateTime.UtcNow;
        SyncRepo.RefreshCsoMvoIndex(account);
        if (ruleCoveredTheAccount)
            SyncRepo.RecordCoverage(exportRule, account);
        Assert.That(SyncEngine.ManagingExportRuleId(account), Is.Null, "arrange: no export rule manages the account");

        return new DeletionArrangement(hr, hrObject, account, mvoId);
    }

    private async Task DeleteTheMetaverseObjectAsync(DeletionArrangement arrangement)
    {
        arrangement.HrObject.Status = ConnectedSystemObjectStatus.Obsolete;
        arrangement.HrObject.LastUpdated = DateTime.UtcNow;
        var profile = await CreateRunProfileAsync(arrangement.Hr.Id, "HR Delta Sync", ConnectedSystemRunType.DeltaSynchronisation);
        var system = await ReloadEntityAsync(arrangement.Hr);
        var activity = await CreateActivityAsync(system.Id, profile, ConnectedSystemRunType.DeltaSynchronisation);
        await new SyncDeltaSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, system, profile, activity, new CancellationTokenSource())
            .PerformDeltaSyncAsync();
    }

    // -- A returning person's account is re-enabled (#3356) -------------------------------------------------------------

    [Test]
    public async Task Return_ImportRuleKeptTheJoin_ReEnablesTheAccountThoughNothingElseChangedAsync()
    {
        var (arrangement, connector) = await ArrangeDisabledLeaverAsync(reEnable: true, joinKept: true);

        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        await MoveJaneToAsync(arrangement, Staff);
        var activity = await RunFullSyncAsync(arrangement.Hr, "Jane returns");
        Assert.That(activity.RunProfileExecutionItems.SelectMany(i => i.SyncOutcomes).Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.AccountReEnableQueued),
            Is.EqualTo(1), "the run says the account will be re-enabled");
        await AssertReEnableQueuedThenSentAsync(arrangement, connector);
    }

    [Test]
    public async Task Return_RejoinedByExportMatching_ReEnablesTheAccountAsync()
    {
        var (arrangement, connector) = await ArrangeDisabledLeaverAsync(reEnable: true, joinKept: false);

        await MoveJaneToAsync(arrangement, Staff);
        await RunFullSyncAsync(arrangement.Hr, "Jane returns");

        Assert.That(Stored(arrangement).JoinMethod, Is.EqualTo(ConnectedSystemObjectJoinMethod.ExportMatching), "the account is rejoined, not provisioned again");
        await AssertReEnableQueuedThenSentAsync(arrangement, connector);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Return_SettingIsOff_LeavesTheAccountDisabledAsync(bool joinKept)
    {
        var (arrangement, _) = await ArrangeDisabledLeaverAsync(reEnable: false, joinKept);

        await MoveJaneToAsync(arrangement, Staff);
        await RunFullSyncAsync(arrangement.Hr, "Jane returns");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsOf(arrangement).Where(pe => pe.ReEnablesAccount), Is.Empty, "the rule does not re-enable");
            Assert.That(Stored(arrangement).DisabledByJimAt, Is.Not.Null, "JIM still knows it disabled the account");
        }
    }

    [Test]
    public async Task Return_AnAdministratorDisabledTheAccount_LeavesItAloneAsync()
    {
        var (arrangement, _) = await ArrangeDisabledLeaverAsync(reEnable: true, joinKept: true);
        Stored(arrangement).DisabledByJimAt = null; // the account JIM holds no mark for

        await MoveJaneToAsync(arrangement, Staff);
        await RunFullSyncAsync(arrangement.Hr, "Jane returns");

        Assert.That(PendingExportsOf(arrangement), Is.Empty);
    }

    [Test]
    public async Task Return_ThenLeavesAgainBeforeTheExport_DisablesRatherThanReEnablesAsync()
    {
        var (arrangement, _) = await ArrangeDisabledLeaverAsync(reEnable: true, joinKept: true);
        await MoveJaneToAsync(arrangement, Staff);
        await RunFullSyncAsync(arrangement.Hr, "Jane returns");

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Jane leaves again");

        var queued = PendingExportsOf(arrangement).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.ChangeType, Is.EqualTo(PendingExportChangeType.Disable));
            Assert.That(queued.ReEnablesAccount, Is.False);
        }
    }

    [Test]
    public async Task Return_SynchronisedAgainBeforeTheExport_KeepsTheOneQueuedReEnableAsync()
    {
        var (arrangement, connector) = await ArrangeDisabledLeaverAsync(reEnable: true, joinKept: true);
        await MoveJaneToAsync(arrangement, Staff);
        await RunFullSyncAsync(arrangement.Hr, "Jane returns");
        var queuedId = PendingExportsOf(arrangement).Single().Id;

        await ModifyCsoAsync(arrangement.JaneHrObject);
        await RunFullSyncAsync(arrangement.Hr, "Nothing further changed");

        Assert.That(PendingExportsOf(arrangement).Single().Id, Is.EqualTo(queuedId));
        await AssertReEnableQueuedThenSentAsync(arrangement, connector);
    }

    /// <summary>
    /// Jane's AD account, covered by "AD Accounts" set to Disable, has been disabled by an export after she left the rule's
    /// scope: still joined to her where AD's import rule holds it, otherwise disconnected.
    /// </summary>
    private async Task<(CoveredAccountArrangement Arrangement, MockCallConnector Connector)> ArrangeDisabledLeaverAsync(bool reEnable, bool joinKept)
    {
        var arrangement = await ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction.Disable, ruleProvisions: true);
        var exportRule = SyncRepo.SyncRules.Values.Single(r => r.Id == arrangement.ExportRule.Id);
        exportRule.ReEnableOnReturn = reEnable;
        SyncRepo.ConnectedSystems[arrangement.Ad.Id].ConnectorDefinition.SupportsDisable = true;
        if (!joinKept)
        {
            DisableAdImportRule(arrangement);
            var employeeId = arrangement.Account.Type.Attributes.Single(a => a.Name == "EmployeeId");
            var mvEmployeeId = SyncRepo.MetaverseObjects[arrangement.JaneMvoId].AttributeValues.Single(v => v.Attribute.Name == "EmployeeId").Attribute;
            exportRule.ObjectMatchingRules.Add(new ObjectMatchingRule
            {
                Order = 0, CaseSensitive = true, SyncRule = exportRule,
                TargetMetaverseAttribute = mvEmployeeId, TargetMetaverseAttributeId = mvEmployeeId.Id,
                Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = employeeId, ConnectedSystemAttributeId = employeeId.Id }]
            });
        }

        await MoveJaneToAsync(arrangement, Intern);
        await RunFullSyncAsync(arrangement.Hr, "Jane leaves");
        var connector = new MockCallConnector();
        Assert.That(PendingExportsOf(arrangement).Select(pe => pe.ChangeType), Is.EqualTo(new[] { PendingExportChangeType.Disable }), "arrange: her leaving queued a Disable");
        await ExportToAdAsync(arrangement, connector);
        Assert.That(PendingExportsOf(arrangement).Select(pe => pe.LastErrorMessage), Is.Empty, "arrange: the Disable was sent and completed");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connector.ExportedItems.Single().ChangeType, Is.EqualTo(PendingExportChangeType.Disable), "arrange: the account was disabled");
            Assert.That(PendingExportsOf(arrangement), Is.Empty, "arrange: the Disable is complete");
            Assert.That(Stored(arrangement).DisabledByJimAt, Is.Not.Null, "arrange: JIM recorded that it disabled the account");
            Assert.That(Stored(arrangement).MetaverseObjectId, joinKept ? Is.EqualTo(arrangement.JaneMvoId) : Is.Null, "arrange: the join is kept or broken as asked");
        }

        return (arrangement, connector);
    }

    private async Task AssertReEnableQueuedThenSentAsync(CoveredAccountArrangement arrangement, MockCallConnector connector)
    {
        var queued = PendingExportsOf(arrangement).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(queued.ReEnablesAccount, Is.True, "the Update re-enables the account");
            Assert.That(queued.AttributeValueChanges, Is.Empty, "arrange: nothing else about Jane differs, the case an empty Update is dropped in");
        }

        var sentBefore = connector.ExportedItems.Count;
        await ExportToAdAsync(arrangement, connector);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(connector.ExportedItems, Has.Count.EqualTo(sentBefore + 1), "the re-enable is sent");
            Assert.That(PendingExportsOf(arrangement), Is.Empty, "it is complete once sent: no value waits for an import");
            Assert.That(Stored(arrangement).DisabledByJimAt, Is.Null, "the account is no longer one JIM disabled");
            Assert.That(Stored(arrangement).MetaverseObjectId, Is.EqualTo(arrangement.JaneMvoId));
        }
    }

    private ConnectedSystemObject Stored(CoveredAccountArrangement arrangement) => SyncRepo.ConnectedSystemObjects[arrangement.Account.Id];

    private List<PendingExport> PendingExportsOf(CoveredAccountArrangement arrangement) =>
        SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == arrangement.Ad.Id).ToList();

    private async Task ExportToAdAsync(CoveredAccountArrangement arrangement, MockCallConnector connector)
    {
        var profile = await CreateRunProfileAsync(arrangement.Ad.Id, "AD Export", ConnectedSystemRunType.Export);
        var system = await ReloadEntityAsync(arrangement.Ad);
        var activity = await CreateActivityAsync(system.Id, profile, ConnectedSystemRunType.Export);
        var task = new JIM.Models.Tasking.SynchronisationWorkerTask(system.Id, profile.Id) { Activity = activity };
        await new SyncExportTaskProcessor(new SyncServer(Jim), SyncRepo, connector, system, profile, task, new CancellationTokenSource()).PerformExportAsync();
        DbContext.ChangeTracker.Clear();
    }

    // -- Arrangements ---------------------------------------------------------------------------------------------------

    private sealed record SameSystemArrangement(ConnectedSystem Directory, SyncRule ExportRule, ConnectedSystemObject Alice,
        ConnectedSystemObject Bob, ConnectedSystemObject Carol);

    /// <summary>
    /// The shape #3170 was found in: one Connected System whose import rule projects Alice, Bob and Carol, and an export rule
    /// on the same system and Object Type that covers Alice only and does not provision. The export rule writes DisplayName
    /// back, which every object already holds, so it stages nothing and the tests are about scope alone.
    /// </summary>
    private async Task<SameSystemArrangement> ArrangeSameSystemAsync(OutboundDeprovisionAction deprovisionAction)
    {
        var mvType = await CreateMvObjectTypeAsync("Person");
        var mvDisplayName = mvType.Attributes.First(a => a.Name == "DisplayName");
        var mvEmployeeId = mvType.Attributes.First(a => a.Name == "EmployeeId");

        var directory = await CreateConnectedSystemAsync("Directory");
        var directoryType = await CreateCsoTypeAsync(directory.Id, "user");
        var importRule = await CreateImportSyncRuleAsync(directory.Id, directoryType, mvType, "Directory Import");
        AddImportFlow(importRule, directoryType, "DisplayName", mvDisplayName);
        AddImportFlow(importRule, directoryType, "EmployeeId", mvEmployeeId);

        var exportRule = await CreateExportSyncRuleAsync(directory.Id, directoryType, mvType, "Directory Writeback", enableProvisioning: false,
            deprovisionAction: deprovisionAction);
        AddExportFlow(exportRule, directoryType, "DisplayName", mvDisplayName);
        ScopeTo(exportRule, mvEmployeeId, AliceEmployeeId);
        exportRule.CoverageRecordedAt = DateTime.UtcNow; // a rule created since the coverage record began (#2826)
        await DbContext.SaveChangesAsync();

        var alice = await CreateCsoAsync(directory.Id, directoryType, "Alice Adams", AliceEmployeeId);
        var bob = await CreateCsoAsync(directory.Id, directoryType, "Bob Brown", BobEmployeeId);
        var carol = await CreateCsoAsync(directory.Id, directoryType, "Carol Clark", CarolEmployeeId);

        return new SameSystemArrangement(directory, exportRule, alice, bob, carol);
    }

    private sealed record CoveredAccountArrangement(ConnectedSystem Hr, ConnectedSystemObject JaneHrObject, ConnectedSystem Ad,
        SyncRule ExportRule, ConnectedSystemObject Account, Guid JaneMvoId, int AdImportRuleId);

    /// <summary>
    /// HR projects Jane as an Intern. Her AD <c>user</c> already exists and AD's import rule joins it to her on Employee ID,
    /// so no export rule manages it. "AD Accounts" covers Staff: Jane is then made Staff, and the synchronisation that
    /// evaluates her in the rule's scope records the rule as covering the account. The arrangement ends there, with the
    /// coverage asserted, so each test is about an account the rule covered and then stops covering.
    /// </summary>
    private async Task<CoveredAccountArrangement> ArrangeCoveredImportJoinedAccountAsync(OutboundDeprovisionAction deprovisionAction, bool ruleProvisions)
    {
        var mvType = await CreateMvObjectTypeAsync("Person");
        var mvDisplayName = mvType.Attributes.First(a => a.Name == "DisplayName");
        var mvEmployeeId = mvType.Attributes.First(a => a.Name == "EmployeeId");
        var mvTypeAttribute = mvType.Attributes.First(a => a.Name == "Type");

        var hr = await CreateConnectedSystemAsync("HR");
        var hrType = await CreateCsoTypeAsync(hr.Id, "User",
        [
            new ConnectedSystemObjectTypeAttribute { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true },
            new ConnectedSystemObjectTypeAttribute { Name = "EmployeeType", Type = AttributeDataType.Text, Selected = true }
        ]);
        var hrImport = await CreateImportSyncRuleAsync(hr.Id, hrType, mvType, "HR Import");
        AddImportFlow(hrImport, hrType, "DisplayName", mvDisplayName);
        AddImportFlow(hrImport, hrType, "EmployeeId", mvEmployeeId);
        AddImportFlow(hrImport, hrType, "EmployeeType", mvTypeAttribute);
        var jane = await CreateCsoAsync(hr.Id, hrType, "Jane Smith", AliceEmployeeId);
        var employeeType = hrType.Attributes.Single(a => a.Name == "EmployeeType");
        jane.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), AttributeId = employeeType.Id, Attribute = employeeType, StringValue = Intern, ConnectedSystemObject = jane
        });

        var ad = await CreateConnectedSystemAsync("AD");
        var adType = await CreateCsoTypeAsync(ad.Id, "user");
        var adImport = await CreateImportSyncRuleAsync(ad.Id, adType, mvType, "AD Import", enableProjection: false);
        var adEmployeeId = adType.Attributes.Single(a => a.Name == "EmployeeId");
        adImport.ObjectMatchingRules.Add(new ObjectMatchingRule
        {
            Order = 0,
            CaseSensitive = true,
            SyncRule = adImport,
            MetaverseObjectType = mvType,
            MetaverseObjectTypeId = mvType.Id,
            TargetMetaverseAttribute = mvEmployeeId,
            TargetMetaverseAttributeId = mvEmployeeId.Id,
            Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = adEmployeeId, ConnectedSystemAttributeId = adEmployeeId.Id }]
        });

        var exportRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Accounts", enableProvisioning: ruleProvisions,
            deprovisionAction: deprovisionAction);
        AddExportFlow(exportRule, adType, "DisplayName", mvDisplayName);
        ScopeTo(exportRule, mvTypeAttribute, Staff);
        exportRule.CoverageRecordedAt = DateTime.UtcNow; // a rule created since the coverage record began (#2826)

        await DbContext.SaveChangesAsync();

        var account = await CreateCsoAsync(ad.Id, adType, "Jane Smith", AliceEmployeeId);

        await RunFullSyncAsync(hr, "HR Joiner");
        await RunFullSyncAsync(ad, "AD Join");
        var janeMvoId = PeopleByEmployeeId()[AliceEmployeeId].Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.MetaverseObjectId, Is.EqualTo(janeMvoId), "arrange: AD's import rule joined the account to Jane");
            Assert.That(account.JoinMethod, Is.EqualTo(ConnectedSystemObjectJoinMethod.InboundMatching), "arrange: an import rule made the join");
            Assert.That(SyncEngine.ManagingExportRuleId(account), Is.Null, "arrange: no export rule manages the account");
            Assert.That(CoverageOf(account), Is.Empty, "arrange: Jane has not been in the rule's scope yet");
        }

        var arrangement = new CoveredAccountArrangement(hr, jane, ad, exportRule, account, janeMvoId, adImport.Id);
        await MoveJaneToAsync(arrangement, Staff);
        await RunFullSyncAsync(hr, "Into the rule's scope");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CoverageOf(account), Is.EquivalentTo(new[] { exportRule.Id }),
                "arrange: the synchronisation that evaluated Jane in the rule's scope recorded the rule as covering the account");
            Assert.That(account.MetaverseObjectId, Is.EqualTo(janeMvoId), "arrange: the account is still joined to Jane");
            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Count(c => c.ConnectedSystemId == ad.Id), Is.EqualTo(1),
                "arrange: the rule provisioned no second account");
            Assert.That(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == ad.Id), Is.Empty,
                "arrange: the account already holds what the rule writes, so nothing is queued for it");
        }

        return arrangement;
    }

    /// <summary>AD's import rule now takes only accounts whose EmployeeId is "NOBODY": it joined this account before it was scoped.</summary>
    private void ScopeAdImportRuleOutOfTheAccount(CoveredAccountArrangement arrangement)
    {
        var rule = SyncRepo.SyncRules.Values.Single(r => r.Id == arrangement.AdImportRuleId);
        var employeeId = rule.ConnectedSystemObjectType!.Attributes.Single(a => a.Name == "EmployeeId");
        rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria =
            [
                new SyncRuleScopingCriteria
                {
                    ConnectedSystemAttribute = employeeId, ConnectedSystemAttributeId = employeeId.Id,
                    ComparisonType = SearchComparisonType.Equals, StringValue = "NOBODY", CaseSensitive = true
                }
            ]
        });
    }

    /// <summary>AD's import rule compares a text attribute with an operator that cannot apply to it, so its scope cannot be decided.</summary>
    private void MakeAdImportRuleScopeUndecidable(CoveredAccountArrangement arrangement)
    {
        var rule = SyncRepo.SyncRules.Values.Single(r => r.Id == arrangement.AdImportRuleId);
        var employeeId = rule.ConnectedSystemObjectType!.Attributes.Single(a => a.Name == "EmployeeId");
        rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria =
            [
                new SyncRuleScopingCriteria
                {
                    ConnectedSystemAttribute = employeeId, ConnectedSystemAttributeId = employeeId.Id,
                    ComparisonType = SearchComparisonType.LessThan, StringValue = "NOBODY", CaseSensitive = true
                }
            ]
        });
    }

    /// <summary>
    /// An Update Pending Export for the account holding one queued change per (rule id, AD attribute name) pair, as the
    /// departing rule queued them while the object was in scope. A null rule id is a change attributed to no rule.
    /// </summary>
    private PendingExport SeedQueuedUpdate(CoveredAccountArrangement arrangement, PendingExportStatus status,
        params (int? SyncRuleId, string AttributeName)[] changes)
    {
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = arrangement.Ad.Id,
            ConnectedSystemObjectId = arrangement.Account.Id,
            ConnectedSystemObject = arrangement.Account,
            ChangeType = PendingExportChangeType.Update,
            Status = status,
            SourceMetaverseObjectId = arrangement.JaneMvoId
        };
        foreach (var (syncRuleId, attributeName) in changes)
        {
            var attribute = arrangement.Account.Type.Attributes.Single(a => a.Name == attributeName);
            pendingExport.AttributeValueChanges.Add(new PendingExportAttributeValueChange
            {
                Id = Guid.NewGuid(),
                PendingExportId = pendingExport.Id,
                Attribute = attribute,
                AttributeId = attribute.Id,
                StringValue = "Queued value",
                ChangeType = PendingExportAttributeChangeType.Update,
                SyncRuleId = syncRuleId,
                Status = PendingExportAttributeChangeStatus.Pending
            });
        }

        SyncRepo.SeedPendingExport(pendingExport);
        return pendingExport;
    }

    private void DisableAdImportRule(CoveredAccountArrangement arrangement)
    {
        var rule = SyncRepo.SyncRules.Values.Single(r => r.Id == arrangement.AdImportRuleId);
        rule.Enabled = false;
    }

    private async Task MoveJaneToAsync(CoveredAccountArrangement arrangement, string type)
    {
        arrangement.JaneHrObject.AttributeValues.Single(v => v.Attribute?.Name == "EmployeeType").StringValue = type;
        await ModifyCsoAsync(arrangement.JaneHrObject);
    }

    // -- Helpers --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The ids of the Metaverse Objects holding each Employee ID: more than one for a person projected a second time.
    /// </summary>
    private Dictionary<string, List<Guid>> PeopleByEmployeeId() =>
        SyncRepo.MetaverseObjects.Values
            .Select(mvo => (mvo.Id, EmployeeId: mvo.AttributeValues.FirstOrDefault(v => v.Attribute?.Name == "EmployeeId")?.StringValue))
            .Where(person => person.EmployeeId != null)
            .GroupBy(person => person.EmployeeId!)
            .ToDictionary(group => group.Key, group => group.Select(person => person.Id).ToList());

    private HashSet<int> CoverageOf(ConnectedSystemObject account) =>
        SyncRepo.ExportRuleCoverages.Where(c => c.ConnectedSystemObjectId == account.Id).Select(c => c.SyncRuleId).ToHashSet();

    private List<PendingExport> PendingDeletesFor(ConnectedSystemObject account) =>
        SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id && pe.ChangeType == PendingExportChangeType.Delete).ToList();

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

    private async Task<Activity> RunFullSyncAsync(ConnectedSystem connectedSystem, string profileName)
    {
        var profile = await CreateRunProfileAsync(connectedSystem.Id, profileName, ConnectedSystemRunType.FullSynchronisation);
        var system = await ReloadEntityAsync(connectedSystem);
        var activity = await CreateActivityAsync(system.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, system, profile, activity, new CancellationTokenSource())
            .PerformFullSyncAsync();
        return activity;
    }
}
