// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

using JIM.Worker.Tests.Support;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Issue #1925: a change to an export Synchronisation Rule's configuration must reach the Metaverse Objects it now
/// covers, or no longer covers, at the next synchronisation, even when none of their own values has changed. Export
/// evaluation used to be queued only by an inbound Attribute Flow changing a Metaverse Object, so a rule created,
/// re-enabled, switched to provisioning or re-scoped never reached a stable population, and the configuration
/// previews (which predict exactly this) disagreed with what synchronisation then did.
///
/// Every change here is saved through the application layer, the path the portal, REST API and PowerShell share, and
/// then an ordinary synchronisation of the source runs. Topology: an "HR" source projecting a Person (EmployeeId,
/// DisplayName, Department, and Title into the Metaverse's Type attribute) for Alice and Bob (Employees) and Carol
/// (a Contractor), and a "Directory" target.
/// </summary>
[TestFixture]
public class ExportRuleConfigurationChangeWorkflowTests : WorkflowTestBase
{
    #region Provisioning

    [Test]
    public async Task FullSync_AfterProvisioningIsSwitchedOn_ProvisionsObjectsAlreadyInScopeAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: false, provisioning: false);
        Assert.That(PendingExportsFor(ctx.Directory), Is.Empty, "arrange: the rule does not provision yet");

        ctx.ExportRule.ProvisionToConnectedSystem = true;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        Assert.That(CreatesFor(ctx), Is.EquivalentTo(new[] { "Alice", "Bob", "Carol" }));
    }

    [Test]
    public async Task DeltaSync_WithNothingNewAfterProvisioningIsSwitchedOn_ProvisionsObjectsAlreadyInScopeAsync()
    {
        // Any synchronisation applies it, not only a Full Synchronisation of the system the objects came from: a
        // Delta Synchronisation with nothing new to process is the cheapest synchronisation there is, and the one a
        // schedule runs most.
        var ctx = await SetUpAsync(directoryAccounts: false, provisioning: false);
        // Nothing changes in HR after this, so the Delta Synchronisation below finds nothing new to process.
        await Task.Delay(5);
        SyncRepo.ConnectedSystems[ctx.Hr.Id].LastSyncCompletedAt = DateTime.UtcNow;

        ctx.ExportRule.ProvisionToConnectedSystem = true;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunDeltaSyncAsync(ctx.Hr);

        Assert.That(CreatesFor(ctx), Is.EquivalentTo(new[] { "Alice", "Bob", "Carol" }));
    }

    [Test]
    public async Task FullSync_AfterTheExportRuleIsReEnabled_ProvisionsObjectsAlreadyInScopeAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: false, provisioning: true, ruleEnabled: false);
        Assert.That(PendingExportsFor(ctx.Directory), Is.Empty, "arrange: a disabled rule provisions nothing");

        ctx.ExportRule.Enabled = true;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        Assert.That(CreatesFor(ctx), Is.EquivalentTo(new[] { "Alice", "Bob", "Carol" }));
    }

    [Test]
    public async Task FullSync_AfterAProvisioningExportRuleIsCreated_ProvisionsObjectsAlreadyInScopeAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: false, provisioning: false, withExportRule: false);

        var rule = new SyncRule
        {
            Name = "Directory Provisioning",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ConnectedSystemId = ctx.Directory.Id,
            ConnectedSystem = await DbContext.ConnectedSystems.SingleAsync(cs => cs.Id == ctx.Directory.Id),
            ConnectedSystemObjectTypeId = ctx.DirectoryType.Id,
            ConnectedSystemObjectType = await DbContext.ConnectedSystemObjectTypes.SingleAsync(t => t.Id == ctx.DirectoryType.Id),
            MetaverseObjectTypeId = ctx.MvType.Id,
            MetaverseObjectType = await DbContext.MetaverseObjectTypes.SingleAsync(t => t.Id == ctx.MvType.Id),
            ProvisionToConnectedSystem = true,
            OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect
        };
        AddExportFlow(rule, ctx.DirectoryType, "EmployeeId", ctx.MvEmployeeId);
        AddExportFlow(rule, ctx.DirectoryType, "DisplayName", ctx.MvDisplayName);
        Assert.That(await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(rule, ctx.Administrator), Is.True, "arrange: the rule saves");
        SyncRepo.SeedSyncRule(await Jim.ConnectedSystems.GetSyncRuleAsync(rule.Id) ?? throw new InvalidOperationException("the rule saves"));
        await RunFullSyncAsync(ctx.Hr);

        Assert.That(CreatesFor(ctx), Is.EquivalentTo(new[] { "Alice", "Bob", "Carol" }));
    }

    [Test]
    public async Task FullSync_AfterScopingCriteriaAreWidened_ProvisionsObjectsNowInScopeAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: false, provisioning: true, scopedToEmployees: true);
        Assert.That(CreatesFor(ctx), Is.EquivalentTo(new[] { "Alice", "Bob" }), "arrange: only Employees are provisioned");

        ctx.ExportRule.ObjectScopingCriteriaGroups.Clear();
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        Assert.That(CreatesFor(ctx), Is.EquivalentTo(new[] { "Alice", "Bob", "Carol" }), "Carol is now in scope");
    }

    #endregion

    #region Deprovisioning

    [Test]
    public async Task FullSync_AfterScopingCriteriaAreNarrowed_DeprovisionsObjectsNoLongerInScopeAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);
        Assert.That(PendingExportsFor(ctx.Directory), Is.Empty, "arrange: every joined account is current");

        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        Assert.That(DeletesFor(ctx), Is.EqualTo(new[] { "Carol" }), "Carol left the rule's scope, and its Deprovisioning Action is Delete");
    }

    [TestCase(OutboundDeprovisionAction.Delete)]
    [TestCase(OutboundDeprovisionAction.Disconnect)]
    public async Task FullSync_AfterScopingCriteriaAreNarrowed_DeprovisionsWithChangeDetectionOffAsync(OutboundDeprovisionAction action)
    {
        // Deprovisioning saves through EF one object at a time (the Delete Pending Export, the disconnected object).
        // With automatic change detection on, that save also inserts every execution item the review batch has
        // queued on its Activity, and the batch's own bulk insert then fails on a duplicate key, failing the run.
        // The page flush has always switched detection off for exactly this; the review must too. Only PostgreSQL
        // enforces the key, so this store fails the write instead.
        var syncRepository = new ChangeDetectionAwareSyncRepository();
        SyncRepo = syncRepository;
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        Jim = new JimApplication(Repository, syncRepository: SyncRepo);

        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, deprovisionAction: action);
        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(syncRepository.SavesWithChangeDetectionOn, Is.Empty);
            Assert.That(FlaggedForReview(ctx), Is.Empty, "the review completed");
        }
    }

    /// <summary>Records each single-object EF save the engine makes while automatic change detection is on.</summary>
    private sealed class ChangeDetectionAwareSyncRepository : JIM.InMemoryData.SyncRepository
    {
        private bool _autoDetectChanges = true;

        public List<string> SavesWithChangeDetectionOn { get; } = [];

        public override void SetAutoDetectChangesEnabled(bool enabled) => _autoDetectChanges = enabled;

        public override Task CreatePendingExportAsync(PendingExport pendingExport)
        {
            if (_autoDetectChanges)
                SavesWithChangeDetectionOn.Add($"{nameof(CreatePendingExportAsync)} ({pendingExport.ChangeType})");
            return base.CreatePendingExportAsync(pendingExport);
        }

        public override Task UpdateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject)
        {
            if (_autoDetectChanges)
                SavesWithChangeDetectionOn.Add(nameof(UpdateConnectedSystemObjectAsync));
            return base.UpdateConnectedSystemObjectAsync(connectedSystemObject);
        }
    }

    [TestCase(PendingExportStatus.Pending)]
    [TestCase(PendingExportStatus.ExportNotConfirmed)]
    [TestCase(PendingExportStatus.Parked)]
    public async Task FullSync_AfterTheDeprovisioningActionSwitchesToDisconnect_WithdrawsTheQueuedDeleteAndDisconnectsAsync(PendingExportStatus deleteStatus)
    {
        // #1970: Carol's Delete was queued while the rule said Delete. Switching to Disconnect before it is carried out
        // must keep her account, not delete it at the next export while reporting it disconnected.
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");
        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);
        Assert.That(DeletesFor(ctx), Is.EqualTo(new[] { "Carol" }), "arrange: Carol's Delete is queued");
        PendingExportsFor(ctx.Directory).Single().Status = deleteStatus;

        SettleSynchronisationChanges();
        ctx.ExportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        var activity = await RunFullSyncAsync(ctx.Hr);

        var item = activity.RunProfileExecutionItems.SingleOrDefault();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(DeletesFor(ctx), Is.Empty, "the Delete is withdrawn");
            Assert.That(carolsAccount.MetaverseObjectId, Is.Null, "Carol's account is disconnected instead");
            Assert.That(item?.SyncOutcomes.Select(o => o.OutcomeType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected), DescribeItems(activity));
        }
    }

    [TestCase(PendingExportStatus.Executing)]
    [TestCase(PendingExportStatus.Exported)]
    public async Task FullSync_AfterTheDeprovisioningActionSwitchesToDisconnect_LeavesADeleteAlreadySentAsync(PendingExportStatus deleteStatus)
    {
        // The Delete has reached the Directory (or is reaching it): Carol's account is gone or going, so disconnecting
        // it and reporting it kept would be false. The confirming import finishes the Delete as it would have.
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");
        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);
        PendingExportsFor(ctx.Directory).Single().Status = deleteStatus;

        SettleSynchronisationChanges();
        ctx.ExportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        var activity = await RunFullSyncAsync(ctx.Hr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DeletesFor(ctx), Is.EqualTo(new[] { "Carol" }), "the Delete stands");
            Assert.That(carolsAccount.MetaverseObjectId, Is.Not.Null, "Carol's account stays joined until the Delete is confirmed");
            Assert.That(activity.RunProfileExecutionItems.SelectMany(i => i.SyncOutcomes).Select(o => o.OutcomeType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected), DescribeItems(activity));
            Assert.That(FlaggedForReview(ctx), Is.Empty, "the review completed");
        }
    }

    [Test]
    public async Task FullSync_AfterAnAccountLeavesADeleteRulesScope_KeepsTheDeleteAndItsCoverageThroughLaterSynchronisationsAsync()
    {
        // #3170: coverage lasts until the deprovisioning is settled, not until the object first leaves scope. Carol's Delete is
        // queued; a second synchronisation that changes her again (she is still out of scope) must neither withdraw the Delete
        // nor forget the rule covered her, or a later return to scope could not cancel the stale Delete.
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");
        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);
        Assert.That(DeletesFor(ctx), Is.EqualTo(new[] { "Carol" }), "arrange: Carol's Delete is queued");
        Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.EqualTo(1), "the rule still covers Carol's account while the Delete is outstanding");

        await Task.Delay(5);
        var carolInHr = HrObjectOf(ctx, "Carol");
        carolInHr.AttributeValues.Single(av => av.Attribute?.Name == "Department").StringValue = "Legal";
        carolInHr.LastUpdated = DateTime.UtcNow;
        await RunFullSyncAsync(ctx.Hr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DeletesFor(ctx), Is.EqualTo(new[] { "Carol" }), "the Delete is still queued after a further change");
            Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.EqualTo(1), "and the rule still covers the account");
        }

        // Carol returns to scope: the stale Delete is cancelled, and the coverage is one row, not two.
        await Task.Delay(5);
        carolInHr.AttributeValues.Single(av => av.Attribute?.Name == "Title").StringValue = "Employee";
        carolInHr.LastUpdated = DateTime.UtcNow;
        await RunFullSyncAsync(ctx.Hr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DeletesFor(ctx), Is.Empty, "the stale Delete is cancelled when she returns to scope");
            Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.EqualTo(1), "and the rule covers her account exactly once");
        }
    }

    [Test]
    public async Task FullSync_AfterAnAccountLeavesADisconnectRulesScope_WhileTheDirectoryImportRuleStillHasItInScope_KeepsTheJoinAsync()
    {
        // #3170: the Directory's import rule joined the account and still has it in scope, so the export rule's Disconnect
        // leaves the join alone; the rule's coverage of the account ends, and nothing is exported.
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, deprovisionAction: OutboundDeprovisionAction.Disconnect,
            keepDirectoryImportRuleEnabled: true);
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");

        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(carolsAccount.MetaverseObjectId, Is.Not.Null, "the import rule holds the join");
            Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.Zero, "the export rule's coverage of the account has ended");
            Assert.That(PendingExportsFor(ctx.Directory), Is.Empty);
        }
    }

    [Test]
    public async Task FullSync_AfterAnImportRuleJoinsAnExistingAccount_TheExportRuleCoversItAndDeprovisionsItOnScopeExitAsync()
    {
        // #3170, join-only coverage: the Directory Import rule joins each pre-existing account to the person HR projected and
        // contributes no attribute change. The join must still put the Metaverse Object through export evaluation, so the
        // export rule covers the account and a later scope exit deprovisions it according to the rule's action.
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, recordCoverageByHand: false, keepDirectoryImportRuleEnabled: true);
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");
        Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.EqualTo(1), "the join alone covered the account");

        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        Assert.That(DeletesFor(ctx), Is.EqualTo(new[] { "Carol" }), "the covered account is deprovisioned when she leaves scope");
    }

    [Test]
    public async Task FullSync_AfterAnImportRuleJoinsAnAccountTheRuleDoesNotHaveInScope_RecordsNoCoverageForItAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, scopedToEmployees: true, recordCoverageByHand: false, keepDirectoryImportRuleEnabled: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CoverageRowsOf(ctx, DirectoryAccountOf(ctx, "Alice")), Is.EqualTo(1), "an account of someone in scope is covered");
            Assert.That(CoverageRowsOf(ctx, DirectoryAccountOf(ctx, "Bob")), Is.EqualTo(1), "an account of someone in scope is covered");
            Assert.That(CoverageRowsOf(ctx, DirectoryAccountOf(ctx, "Carol")), Is.Zero, "Carol is not in the rule's scope, so it does not cover her account");
        }
    }

    [Test]
    public async Task FullSync_AfterAnImportRuleJoinsAnAccountWhoseValuesDiffer_TheRuleSendsTheFullSetAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, recordCoverageByHand: false, keepDirectoryImportRuleEnabled: true, directoryDisplayNamesDiffer: true);

        var changes = PendingExportsFor(ctx.Directory)
            .SelectMany(pe => pe.AttributeValueChanges.Select(c => (Account: pe.ConnectedSystemObjectId, Attribute: c.Attribute?.Name, Value: c.StringValue)))
            .ToList();
        var alice = DirectoryAccountOf(ctx, "Alice (old)");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CoverageRowsOf(ctx, alice), Is.EqualTo(1), "the join covered the account");
            Assert.That(changes.Where(c => c.Account == alice.Id && c.Attribute == "DisplayName").Select(c => c.Value), Is.EqualTo(new[] { "Alice" }),
                "the rule sends the value it writes, which differs from the account's");
        }
    }

    [Test]
    public async Task FullSync_AfterAnImportRuleJoinsAnAccountWhoseValuesMatch_TheRuleCoversItWithoutSendingAnythingAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, recordCoverageByHand: false, keepDirectoryImportRuleEnabled: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingExportsFor(ctx.Directory), Is.Empty, "the accounts already hold what the rule writes");
            Assert.That(new[] { "Alice", "Bob", "Carol" }.Select(n => CoverageRowsOf(ctx, DirectoryAccountOf(ctx, n))), Has.All.EqualTo(1), "yet every account is covered");
        }
    }

    [Test]
    public async Task FullSync_AfterAnAccountLeavesADisconnectRulesScope_BreaksTheJoinAndLeavesNoCoverageAsync()
    {
        // #3170: a coverage row never outlives the join it was recorded under. No import rule holds the account in scope here,
        // so the Disconnect breaks the join and the rule's coverage of the account goes with it.
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, deprovisionAction: OutboundDeprovisionAction.Disconnect);
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");
        Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.EqualTo(1), "arrange: the rule covers Carol's account");

        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(carolsAccount.MetaverseObjectId, Is.Null, "the join is broken");
            Assert.That(SyncRepo.ExportRuleCoverages.Where(c => c.ConnectedSystemObjectId == carolsAccount.Id), Is.Empty, "no coverage row remains for the account");
        }
    }

    [Test]
    public async Task FullSync_WhenAnAccountWasDisconnectedByAnotherRouteAndRejoinsOutOfScope_TheRuleNeverCoveredItAndStagesNothingAsync()
    {
        // #3170: the rule covered Carol's account in an earlier life of the join. The account was disconnected by another
        // route (not by this rule); while it was unjoined, Carol left the rule's scope. The account then rejoins her: the rule
        // does not have her in scope, so it never covers the rejoined account and has no say over it.
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, keepDirectoryImportRuleEnabled: true);
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");
        Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.EqualTo(1), "arrange: the rule covers Carol's account");

        // Another route breaks the join: through the repository, as the obsolescence and Out-of-Scope Action paths do.
        carolsAccount.MetaverseObjectId = null;
        carolsAccount.MetaverseObject = null;
        carolsAccount.ClearJoinRecord();
        await SyncRepo.UpdateConnectedSystemObjectJoinStatesAsync([carolsAccount]);
        Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.Zero, "the break took the coverage with it");

        // Carol leaves the rule's scope while her account is unjoined, then the account rejoins her.
        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);
        SettleSynchronisationChanges();
        await RunFullSyncAsync(ctx.Directory);
        Assert.That(carolsAccount.MetaverseObjectId, Is.Not.Null, "arrange: the account rejoined");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.Zero, "the rule does not have Carol in scope, so it does not cover the account");
            Assert.That(DeletesFor(ctx), Is.Empty, "and stages nothing for it");
            Assert.That(carolsAccount.MetaverseObjectId, Is.Not.Null, "the account stays joined");
        }
    }

    [Test]
    public async Task FullSync_WhenAnAccountWasDisconnectedByAnotherRouteAndRejoinsInScope_TheRuleCoversItAndDeprovisionsItOnScopeExitAsync()
    {
        // The mirror: the account rejoins Carol while she is in the rule's scope, so the rule covers the rejoined account and
        // deprovisions it when she leaves.
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, keepDirectoryImportRuleEnabled: true);
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");

        carolsAccount.MetaverseObjectId = null;
        carolsAccount.MetaverseObject = null;
        carolsAccount.ClearJoinRecord();
        await SyncRepo.UpdateConnectedSystemObjectJoinStatesAsync([carolsAccount]);
        Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.Zero, "arrange: the break took the coverage with it");

        await RunFullSyncAsync(ctx.Directory);
        Assert.That(carolsAccount.MetaverseObjectId, Is.Not.Null, "arrange: the account rejoined");
        Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.EqualTo(1), "the rejoin, with Carol in scope, covered the account again");

        SettleSynchronisationChanges();
        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        Assert.That(DeletesFor(ctx), Is.EqualTo(new[] { "Carol" }), "the rule covered the rejoined account, so it deprovisions it");
    }

    [Test]
    public async Task FullSync_AfterTheExportRuleIsDisabled_DeprovisionsNothingAsync()
    {
        // Disabling a rule stops it; it does not deprovision what it created (docs: "Nothing existing is destroyed").
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);

        ctx.ExportRule.Enabled = false;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        Assert.That(PendingExportsFor(ctx.Directory), Is.Empty);
    }


    #region Finishing the coverage record before a scope exit (#3170)

    /// <summary>A Worker over the fixture's JimApplication, as a synchronisation run's coverage step uses.</summary>
    private Worker WorkerOver(JimApplication jim)
    {
        // Each Create is a JimApplication of its own over the same stores, as in the Worker, and disposing one leaves the
        // fixture's context alone.
        var factory = new Moq.Mock<JIM.Application.Interfaces.IJimApplicationFactory>();
        factory.Setup(f => f.Create()).Returns(() => new JimApplication(new NonDisposingRepository(Repository), syncRepository: SyncRepo));
        return new Worker(factory.Object, new Moq.Mock<JIM.Connectors.IConnectorFactory>().Object,
            new Moq.Mock<IDbContextFactory<JIM.PostgresData.JimDbContext>>().Object);
    }

    /// <summary>
    /// A deployment upgraded from before coverage was recorded: the export rule is scoped to Employees, has not recorded the
    /// accounts it covers, and no coverage row exists. Carol is an Employee when the baseline looks, and has become a
    /// Contractor in HR by the time the first Full Synchronisation reads her.
    /// </summary>
    private async Task<Context> SetUpUpgradedDeploymentAsync(OutboundDeprovisionAction action = OutboundDeprovisionAction.Delete)
    {
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, scopedToEmployees: true, recordCoverageByHand: false,
            keepDirectoryImportRuleEnabled: true, exportRuleCoverageRecorded: false, deprovisionAction: action);

        // Carol is an Employee, so the rule has her account in scope; then the coverage the synchronisations recorded is
        // taken away, as it never existed before the upgrade.
        SetHrTitle(ctx, "Carol", "Employee");
        await RunFullSyncAsync(ctx.Hr);
        await SyncRepo.DeleteExportRuleCoveragesAsync([.. SyncRepo.ExportRuleCoverages.Select(c => (c.ConnectedSystemObjectId, c.SyncRuleId))]);
        ctx.ExportRule.CoverageRecordedAt = null;
        SetHrTitle(ctx, "Carol", "Contractor");
        Assert.That(SyncRepo.ExportRuleCoverages, Is.Empty, "arrange: nothing is recorded, as before the upgrade");
        return ctx;
    }

    private void SetHrTitle(Context ctx, string displayName, string title) =>
        HrObjectOf(ctx, displayName).AttributeValues.Single(av => av.Attribute?.Name == "Title").StringValue = title;

    [Test]
    public async Task FullSync_FirstRunAfterUpgrade_RecordsTheCoverageFirstSoTheLeaverIsDeprovisionedAsync()
    {
        var ctx = await SetUpUpgradedDeploymentAsync();
        var worker = WorkerOver(Jim);
        var hr = await ReloadEntityAsync(ctx.Hr);
        var profile = await CreateRunProfileAsync(hr.Id, "HR Full Sync", ConnectedSystemRunType.FullSynchronisation);
        var activity = await CreateActivityAsync(hr.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        var phases = await JIM.Worker.ActivityPhaseReporter.StartAsync(SyncRepo, activity, null, hr, profile);

        var sink = new LogSink();
        var original = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        try
        {
            await worker.EnsureExportRuleCoverageForSynchronisationAsync(SyncRepo, activity, phases, CancellationToken.None);
            await RunFullSyncAsync(ctx.Hr);
        }
        finally
        {
            Serilog.Log.Logger = original;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(phases.Phases!.Select(p => p.Key), Does.Contain(RunPhaseKeys.SyncRecordCoverage), "the step was declared, because a rule was waiting");
            Assert.That(ctx.ExportRule.CoverageRecordedAt, Is.Not.Null, "the rule ends the run having recorded its coverage");
            Assert.That(DeletesFor(ctx), Is.EqualTo(new[] { "Carol" }), "Carol left scope in the first run, and her account is deprovisioned");
            Assert.That(sink.Warnings.Where(w => w.Contains("not finished recording")), Is.Empty, "no rule is reported as unrecorded");
        }
    }

    [Test]
    public async Task FullSync_FirstRunAfterUpgrade_AnAccountTheRuleDoesNotHaveInScopeIsStillLeftAloneAsync()
    {
        // Carol is a Contractor when the baseline looks, so the rule never had her account in scope and records nothing for it.
        var ctx = await SetUpUpgradedDeploymentAsync();
        SetHrTitle(ctx, "Carol", "Contractor");
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");
        var carolsPerson = MetaverseObjectOf(ctx, "Carol");
        carolsPerson.AttributeValues.Single(av => av.AttributeId == ctx.MvTitle.Id).StringValue = "Contractor";

        await WorkerOver(Jim).EnsureExportRuleCoverageForSynchronisationAsync(SyncRepo, new Activity(), JIM.Worker.ActivityPhaseReporter.None, CancellationToken.None);
        await RunFullSyncAsync(ctx.Hr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.ExportRule.CoverageRecordedAt, Is.Not.Null);
            Assert.That(CoverageRowsOf(ctx, carolsAccount), Is.Zero, "the rule did not have Carol in scope when it recorded");
            Assert.That(DeletesFor(ctx), Is.Empty, "so her account is left alone");
        }
    }

    [Test]
    public async Task Ensure_NothingWaiting_RecordsNothingAndDeclaresNoStepAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);
        var hr = await ReloadEntityAsync(ctx.Hr);
        var profile = await CreateRunProfileAsync(hr.Id, "HR Full Sync", ConnectedSystemRunType.FullSynchronisation);
        var activity = await CreateActivityAsync(hr.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        var coverageRowsBefore = SyncRepo.ExportRuleCoverages.Count();
        var phases = await JIM.Worker.ActivityPhaseReporter.StartAsync(SyncRepo, activity, null, hr, profile);

        var recording = await Jim.ExportEvaluation.EnsureExportRuleCoverageRecordedAsync();
        await WorkerOver(Jim).EnsureExportRuleCoverageForSynchronisationAsync(SyncRepo, activity, phases, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recording.NothingRecorded, Is.True);
            Assert.That(phases.Phases!.Select(p => p.Key), Does.Not.Contain(RunPhaseKeys.SyncRecordCoverage), "no step is shown when nothing is waiting");
            Assert.That(SyncRepo.ExportRuleCoverages.Count(), Is.EqualTo(coverageRowsBefore), "and no page of accounts was recorded");
        }
    }

    [Test]
    public async Task Ensure_WhenTheRecordingFails_FailsTheCallerAndLeavesTheRuleUnrecordedAsync()
    {
        var failing = new FailingJoinedPageSyncRepository();
        SyncRepo = failing;
        Jim = new JimApplication(Repository, syncRepository: SyncRepo);
        var ctx = await SetUpUpgradedDeploymentAsync();
        failing.Fail = true;

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await WorkerOver(Jim).EnsureExportRuleCoverageForSynchronisationAsync(SyncRepo, new Activity(), JIM.Worker.ActivityPhaseReporter.None, CancellationToken.None),
            "the synchronisation's Activity fails with the error rather than running on with the record unfinished");
        Assert.That(ctx.ExportRule.CoverageRecordedAt, Is.Null);
    }

    /// <summary>
    /// Shares the fixture's repository with a second JimApplication without letting that one's disposal dispose the
    /// DbContext underneath both, as a Worker unit of work created per call would.
    /// </summary>
    private sealed class NonDisposingRepository(JIM.Data.IRepository inner) : JIM.Data.IRepository
    {
        public JIM.Data.Repositories.IActivityRepository Activity => inner.Activity;
        public JIM.Data.Repositories.IApiKeyRepository ApiKeys => inner.ApiKeys;
        public JIM.Data.Repositories.IChangeHistoryRepository ChangeHistory => inner.ChangeHistory;
        public JIM.Data.Repositories.IConfigurationChangePreviewRepository ConfigurationChangePreviews => inner.ConfigurationChangePreviews;
        public JIM.Data.Repositories.IConfigurationTestRepository ConfigurationTests => inner.ConfigurationTests;
        public JIM.Data.Repositories.IConnectedSystemRepository ConnectedSystems => inner.ConnectedSystems;
        public JIM.Data.Repositories.IExampleDataRepository ExampleData => inner.ExampleData;
        public JIM.Data.Repositories.IMetaverseRepository Metaverse => inner.Metaverse;
        public JIM.Data.Repositories.ISchedulingRepository Scheduling => inner.Scheduling;
        public JIM.Data.Repositories.IScimStoreRepository ScimStore => inner.ScimStore;
        public JIM.Data.Repositories.ISearchRepository Search => inner.Search;
        public JIM.Data.Repositories.ISecurityRepository Security => inner.Security;
        public JIM.Data.Repositories.ISeedingRepository Seeding => inner.Seeding;
        public JIM.Data.Repositories.IServiceSettingsRepository ServiceSettings => inner.ServiceSettings;
        public JIM.Data.Repositories.ISystemRepository System => inner.System;
        public JIM.Data.Repositories.ITaskingRepository Tasking => inner.Tasking;
        public JIM.Data.Repositories.ITrustedCertificateRepository TrustedCertificates => inner.TrustedCertificates;
        public JIM.Data.Repositories.ISyncRepository Sync => inner.Sync;

        public Task<JIM.Models.Operations.DatabaseConnectionResult> TryConnectAsync(CancellationToken cancellationToken) => inner.TryConnectAsync(cancellationToken);
        public Task<JIM.Models.Operations.DatabaseServerCertificateReading> ReadDatabaseServerCertificateAsync(CancellationToken cancellationToken) => inner.ReadDatabaseServerCertificateAsync(cancellationToken);

        public Task InitialiseDatabaseAsync() => inner.InitialiseDatabaseAsync();

        public Task InitialisationCompleteAsync() => inner.InitialisationCompleteAsync();

        public Task<bool> HasPendingMigrationsAsync() => inner.HasPendingMigrationsAsync();

        public void ClearChangeTracker() => inner.ClearChangeTracker();

        public void SetAutoDetectChangesEnabled(bool enabled) => inner.SetAutoDetectChangesEnabled(enabled);

        public void Dispose()
        {
        }
    }

    private sealed class FailingJoinedPageSyncRepository : JIM.InMemoryData.SyncRepository
    {
        public bool Fail { get; set; }

        public override Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetJoinedConnectedSystemObjectPageAsync(
            int connectedSystemId, int connectedSystemObjectTypeId, Guid afterId, int take) =>
            Fail ? throw new InvalidOperationException("the page could not be read")
                : base.GetJoinedConnectedSystemObjectPageAsync(connectedSystemId, connectedSystemObjectTypeId, afterId, take);
    }

    private sealed class LogSink : Serilog.Core.ILogEventSink
    {
        private readonly List<string> _warnings = [];

        public List<string> Warnings
        {
            get
            {
                lock (_warnings)
                    return [.. _warnings];
            }
        }

        public void Emit(Serilog.Events.LogEvent logEvent)
        {
            if (logEvent.Level < Serilog.Events.LogEventLevel.Warning)
                return;
            lock (_warnings)
                _warnings.Add(logEvent.RenderMessage());
        }
    }

    #endregion


    #endregion

    #region What is not reviewed

    [Test]
    public async Task Save_ThatLeavesScopeAlone_FlagsNothingForReviewAsync()
    {
        // A review re-evaluates every object of the type, so a save that cannot move any object (a rename here) must
        // not cost one.
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);

        ctx.ExportRule.Name = "Directory Export (renamed)";
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);

        Assert.That(FlaggedForReview(ctx), Is.Empty);
    }

    [Test]
    public async Task Save_ThatChangesTheDeprovisioningAction_FlagsObjectsForReviewAsync()
    {
        // The new action applies to objects already out of scope only when something reviews them (#1970).
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);

        ctx.ExportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);

        Assert.That(FlaggedForReview(ctx), Is.EquivalentTo(new[] { "Alice", "Bob", "Carol" }));
    }

    [Test]
    public async Task Save_ThatSwitchesProvisioningOff_FlagsNothingForReviewAsync()
    {
        var ctx = await SetUpAsync(directoryAccounts: false, provisioning: true);

        ctx.ExportRule.ProvisionToConnectedSystem = false;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);

        Assert.That(FlaggedForReview(ctx), Is.Empty);
    }

    #endregion

    #region A change made while a synchronisation runs

    [Test]
    public async Task FullSync_WhenTheRuleChangesWhileItRuns_LeavesTheReviewForTheNextSynchronisationAsync()
    {
        // A synchronisation evaluates against the rules it read at its start. Bob and his colleagues are flagged when
        // provisioning is switched on, then a further change lands while a run is reviewing them: clearing their flags
        // would leave that change applied to no one. The run keeps them, and the next one reviews and clears them.
        var syncRepository = new SaveDuringClearSyncRepository();
        SyncRepo = syncRepository;
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        Jim = new JimApplication(Repository, syncRepository: SyncRepo);

        var ctx = await SetUpAsync(directoryAccounts: false, provisioning: false);
        ctx.ExportRule.ProvisionToConnectedSystem = true;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        Assert.That(FlaggedForReview(ctx), Has.Count.EqualTo(3), "arrange: switching provisioning on flags everyone");

        syncRepository.BeforeNextClear = async () =>
        {
            SettleSynchronisationChanges();
            ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
            await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        };
        await RunFullSyncAsync(ctx.Hr);

        Assert.That(FlaggedForReview(ctx), Has.Count.EqualTo(3), "the change landed mid-run, so the review is left for the next run");

        await RunDeltaSyncAsync(ctx.Hr);

        Assert.That(FlaggedForReview(ctx), Is.Empty, "the next run reviews against the rule as it now stands, and clears");
    }

    /// <summary>Runs a configuration change at the moment the scope review drain is about to clear its batch.</summary>
    private sealed class SaveDuringClearSyncRepository : JIM.InMemoryData.SyncRepository
    {
        public Func<Task>? BeforeNextClear { get; set; }

        public override async Task<bool> ClearMetaverseObjectScopeReviewPendingAsync(IReadOnlyDictionary<Guid, uint> seenRowVersions, DateTime? exportRulesReadWatermark)
        {
            var beforeClear = BeforeNextClear;
            BeforeNextClear = null;
            if (beforeClear != null)
                await beforeClear();

            return await base.ClearMetaverseObjectScopeReviewPendingAsync(seenRowVersions, exportRulesReadWatermark);
        }
    }

    #endregion

    #region What the review records

    [Test]
    public async Task FullSync_AfterScopingCriteriaAreWidened_RecordsAnItemOnlyForTheObjectItProvisionedAsync()
    {
        // The review evaluates every object of the type (Alice and Bob are already provisioned), so an item per
        // object reviewed would bury the one that changed among a type's whole population.
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var ctx = await SetUpAsync(directoryAccounts: false, provisioning: true, scopedToEmployees: true);

        ctx.ExportRule.ObjectScopingCriteriaGroups.Clear();
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        var activity = await RunFullSyncAsync(ctx.Hr);

        var item = activity.RunProfileExecutionItems.SingleOrDefault();
        Assert.That(item, Is.Not.Null, "one item, for Carol: " + DescribeItems(activity));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item!.DisplayNameSnapshot, Is.EqualTo(ItemNameOf(ctx, "Carol")), "the item names the object it is for");
            Assert.That(item!.ObjectTypeSnapshot, Is.EqualTo("Person"));
            Assert.That(item!.SyncOutcomes.Select(o => o.OutcomeType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned));
        }
    }

    [Test]
    public async Task FullSync_AfterScopingCriteriaAreNarrowed_RecordsTheDeleteOnTheObjectsItemAsync()
    {
        // Deprovisioning is the most consequential thing a run stages, so the review must say whose account it is
        // removing, not only queue the Delete.
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);

        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        var activity = await RunFullSyncAsync(ctx.Hr);

        var item = activity.RunProfileExecutionItems.SingleOrDefault();
        Assert.That(item, Is.Not.Null, "one item, for Carol: " + DescribeItems(activity));
        var delete = PendingExportsFor(ctx.Directory).Single(pe => pe.ChangeType == PendingExportChangeType.Delete);
        var deprovision = item!.SyncOutcomes.SingleOrDefault(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.DeprovisionQueued);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item!.DisplayNameSnapshot, Is.EqualTo(ItemNameOf(ctx, "Carol")));
            Assert.That(deprovision, Is.Not.Null, "the Delete is recorded on Carol's item");
            Assert.That(deprovision?.TargetEntityDescription, Is.EqualTo("Directory"), "naming the system it is removed from");
            Assert.That(delete.QueuedByRunProfileExecutionItemId, Is.EqualTo(item!.Id), "the export run can say what queued it");
        }
    }

    [TestCase(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed)]
    [TestCase(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)]
    public async Task FullSync_AfterScopingCriteriaAreNarrowed_RecordsTheItemAsAReviewOfTheMetaverseObjectAsync(
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel trackingLevel)
    {
        // The review's item has no Connected System Object of its own, so unless it says what it is and whose it is,
        // the item page reads it as an unclassified operation on an object that has been deleted (#1971).
        SyncRepo.SetSyncOutcomeTrackingLevel(trackingLevel);
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);
        var carol = MetaverseObjectOf(ctx, "Carol");

        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        var activity = await RunFullSyncAsync(ctx.Hr);

        var item = activity.RunProfileExecutionItems.SingleOrDefault();
        Assert.That(item, Is.Not.Null, "one item, for Carol: " + DescribeItems(activity));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item!.ObjectChangeType, Is.EqualTo(ObjectChangeType.ExportScopeReview));
            Assert.That(item!.MetaverseObjectId, Is.EqualTo(carol.Id), "the item names the Metaverse Object it reviewed");
            Assert.That(item!.ConnectedSystemObjectId, Is.Null);
        }
    }

    [Test]
    public async Task FullSync_AfterScopingCriteriaAreNarrowedWithOutcomeTrackingOff_StillRecordsAnItemForTheDisconnectedObjectAsync()
    {
        // Whether an object gets an item turns on what the review did to it, not on how much outcome detail the run
        // records: with tracking off there are no outcomes to go by at all.
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None);
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, deprovisionAction: OutboundDeprovisionAction.Disconnect);

        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        var activity = await RunFullSyncAsync(ctx.Hr);

        Assert.That(activity.RunProfileExecutionItems.Select(i => i.DisplayNameSnapshot).ToList(), Is.EqualTo(new[] { ItemNameOf(ctx, "Carol") }),
            DescribeItems(activity));
    }

    [Test]
    public async Task FullSync_AfterScopingCriteriaAreNarrowedWithDisconnect_RecordsTheDisconnectionOnTheObjectsItemAsync()
    {
        // A Disconnect leaves the account in the target system and queues nothing, so without its own outcome the item
        // says nothing about what happened to it (#1966).
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, deprovisionAction: OutboundDeprovisionAction.Disconnect);
        var carolsAccount = DirectoryAccountOf(ctx, "Carol");

        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        var activity = await RunFullSyncAsync(ctx.Hr);

        var item = activity.RunProfileExecutionItems.SingleOrDefault();
        Assert.That(item, Is.Not.Null, "one item, for Carol: " + DescribeItems(activity));
        var disconnection = item!.SyncOutcomes.SingleOrDefault(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(carolsAccount.MetaverseObjectId, Is.Null, "arrange check: Carol's account was disconnected");
            Assert.That(disconnection, Is.Not.Null, "the disconnection is recorded on Carol's item: " + DescribeItems(activity));
            Assert.That(disconnection?.TargetEntityId, Is.EqualTo(carolsAccount.Id), "naming the account it disconnected");
            Assert.That(disconnection?.TargetEntityDescription, Is.EqualTo("Directory"), "and the system it is in");
            Assert.That(disconnection?.SyncRuleId, Is.EqualTo(ctx.ExportRule.Id), "and the rule whose Deprovisioning Action left it in place (#1811)");
            Assert.That(disconnection?.SyncRuleName, Is.EqualTo(ctx.ExportRule.Name));
            Assert.That(PendingExportsFor(ctx.Directory), Is.Empty, "a disconnection exports nothing");
        }
    }

    [TestCase(OutboundDeprovisionAction.Delete, ActivityRunProfileExecutionItemSyncOutcomeType.DeprovisionQueued)]
    [TestCase(OutboundDeprovisionAction.Disconnect, ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected)]
    public async Task FullSync_WhenAnObjectsOwnChangeTakesItOutOfScope_RecordsTheDeprovisioningOnItsItemAsync(
        OutboundDeprovisionAction action, ActivityRunProfileExecutionItemSyncOutcomeType expectedOutcome)
    {
        // Not the review: Bob's own data changes. The deprovisioning his scope exit causes belongs on the item recording
        // that change, as a provisioning does, so the Activity shows why his account is going.
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false, deprovisionAction: action);
        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);

        await Task.Delay(5);
        var bobInHr = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Hr.Id &&
            c.AttributeValues.Any(av => av.Attribute?.Name == "DisplayName" && av.StringValue == "Bob"));
        bobInHr.AttributeValues.Single(av => av.Attribute?.Name == "Title").StringValue = "Contractor";
        bobInHr.LastUpdated = DateTime.UtcNow;
        var activity = await RunFullSyncAsync(ctx.Hr);

        var bobsItem = activity.RunProfileExecutionItems.SingleOrDefault(i => i.ConnectedSystemObjectId == bobInHr.Id);
        Assert.That(bobsItem, Is.Not.Null, DescribeItems(activity));
        Assert.That(bobsItem!.SyncOutcomes.Select(o => o.OutcomeType), Does.Contain(expectedOutcome), DescribeItems(activity));

        // Whichever way it went, the outcome names the rule whose Deprovisioning Action decided it (#1811).
        var deprovisioning = bobsItem.SyncOutcomes.First(o => o.OutcomeType == expectedOutcome);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deprovisioning.SyncRuleId, Is.EqualTo(ctx.ExportRule.Id));
            Assert.That(deprovisioning.SyncRuleName, Is.EqualTo(ctx.ExportRule.Name));
        }
    }

    [Test]
    public async Task FullSync_WhenAnObjectsOwnChangeTakesItOutOfScope_RecordsTheDeleteOnItsItemAsync()
    {
        // Not the review: Bob's own data changes. The Delete his scope exit stages belongs on the item recording that
        // change, as a provisioning does, so the Activity shows why his account is going.
        SyncRepo.SetSyncOutcomeTrackingLevel(ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed);
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);
        ctx.ExportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(ctx));
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(ctx.ExportRule, ctx.Administrator);
        await RunFullSyncAsync(ctx.Hr);
        Assert.That(DeletesFor(ctx), Is.EqualTo(new[] { "Carol" }), "arrange: Carol is deprovisioned by the review");

        await Task.Delay(5);
        var bobInHr = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Hr.Id &&
            c.AttributeValues.Any(av => av.Attribute?.Name == "DisplayName" && av.StringValue == "Bob"));
        bobInHr.AttributeValues.Single(av => av.Attribute?.Name == "Title").StringValue = "Contractor";
        bobInHr.LastUpdated = DateTime.UtcNow;
        var activity = await RunFullSyncAsync(ctx.Hr);

        var bobsItem = activity.RunProfileExecutionItems.SingleOrDefault(i => i.ConnectedSystemObjectId == bobInHr.Id);
        Assert.That(bobsItem, Is.Not.Null, DescribeItems(activity));
        var delete = PendingExportsFor(ctx.Directory).Single(pe => pe.ChangeType == PendingExportChangeType.Delete &&
            SyncRepo.ConnectedSystemObjects[pe.ConnectedSystemObjectId!.Value].MetaverseObjectId == bobInHr.MetaverseObjectId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bobsItem!.SyncOutcomes.Select(o => o.OutcomeType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.DeprovisionQueued));
            Assert.That(delete.QueuedByRunProfileExecutionItemId, Is.EqualTo(bobsItem!.Id));
        }
    }

    /// <summary>
    /// How an item names a person's Metaverse Object. The fixture's attribute is "DisplayName" rather than the
    /// built-in "Display Name", so the object has no name of its own here and is named by its id instead.
    /// </summary>
    private string ItemNameOf(Context ctx, string displayName) => MetaverseObjectOf(ctx, displayName).NameOrId;

    /// <summary>A person's Metaverse Object, by the DisplayName it holds.</summary>
    private MetaverseObject MetaverseObjectOf(Context ctx, string displayName) => SyncRepo.MetaverseObjects.Values
        .Single(mvo => mvo.Type?.Id == ctx.MvType.Id &&
            mvo.AttributeValues.Any(av => av.AttributeId == ctx.MvDisplayName.Id && av.StringValue == displayName));

    private static string DescribeItems(Activity activity) => "items: [" + string.Join("; ", activity.RunProfileExecutionItems.Select(i =>
        $"{i.DisplayNameSnapshot ?? "(unnamed)"} {i.ObjectChangeType} {i.ErrorType} [{string.Join(", ", i.SyncOutcomes.Select(o => o.OutcomeType))}]")) + "]";

    #endregion

    #region Attribute Flow

    [Test]
    public async Task FullSync_OfTheTargetAfterAnExportAttributeFlowIsAdded_FlowsItToExistingObjectsAsync()
    {
        // A guard rather than a fix: a changed mapping already reaches every object the rule manages at the target's
        // next Full Synchronisation, through drift detection, with Enforce State on (the default). Scope review only
        // decides who is in and out of scope, so it is not what carries a mapping change; this pins the path that is.
        // The Directory accounts hold Department "Sales"; HR says Finance.
        var ctx = await SetUpAsync(directoryAccounts: true, provisioning: false);

        var directoryDepartment = ctx.DirectoryType.Attributes.Single(a => a.Name == "Department");
        await Jim.ConnectedSystems.CreateSyncRuleMappingAsync(new SyncRuleMapping
        {
            SyncRule = ctx.ExportRule,
            SyncRuleId = ctx.ExportRule.Id,
            TargetConnectedSystemAttribute = directoryDepartment,
            TargetConnectedSystemAttributeId = directoryDepartment.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, MetaverseAttribute = ctx.MvDepartment, MetaverseAttributeId = ctx.MvDepartment.Id } }
        }, ctx.Administrator);
        await RunFullSyncAsync(ctx.Directory);

        Assert.That(PendingExportsFor(ctx.Directory).SelectMany(pe => pe.AttributeValueChanges)
                .Where(c => c.AttributeId == directoryDepartment.Id).Select(c => c.StringValue).ToList(),
            Is.EqualTo(new[] { "Finance", "Finance", "Finance" }), "every account the rule manages gets the newly flowed value");
    }

    #endregion

    #region Topology

    private sealed record Context(
        ConnectedSystem Hr,
        ConnectedSystem Directory,
        ConnectedSystemObjectType DirectoryType,
        MetaverseObjectType MvType,
        MetaverseAttribute MvEmployeeId,
        MetaverseAttribute MvDisplayName,
        MetaverseAttribute MvTitle,
        MetaverseAttribute MvDepartment,
        SyncRule ExportRule,
        MetaverseObject Administrator,
        int DirectoryImportRuleId = 0);

    /// <param name="directoryAccounts">Seed a joined, current Directory account for each person (no provisioning needed).</param>
    /// <param name="provisioning">Whether the export rule provisions.</param>
    /// <param name="ruleEnabled">Whether the export rule starts enabled.</param>
    /// <param name="scopedToEmployees">Whether the export rule starts scoped to Type = Employee.</param>
    /// <param name="withExportRule">False to build the topology with no export rule at all.</param>
    /// <param name="deprovisionAction">The export rule's Deprovisioning Action.</param>
    /// <param name="keepDirectoryImportRuleEnabled">The Directory's import rule exists to join the seeded accounts. By default it is
    /// disabled once they are joined, so no import rule holds them and an export rule's Disconnect breaks the join (#3170); true
    /// leaves it enabled, as a deployment that keeps importing the Directory has it.</param>
    /// <param name="exportRuleCoverageRecorded">False for a rule from before JIM recorded coverage, which has not yet recorded the accounts it covers (#3170).</param>
    /// <param name="recordCoverageByHand">False to leave the rule's coverage of the seeded accounts to whatever the synchronisations recorded.</param>
    private async Task<Context> SetUpAsync(bool directoryAccounts, bool provisioning, bool ruleEnabled = true,
        bool scopedToEmployees = false, bool withExportRule = true, OutboundDeprovisionAction deprovisionAction = OutboundDeprovisionAction.Delete,
        bool recordCoverageByHand = true, bool keepDirectoryImportRuleEnabled = false, bool directoryDisplayNamesDiffer = false, bool exportRuleCoverageRecorded = true)
    {
        var mvType = await CreateMvObjectTypeAsync("Person");
        var mvEmployeeId = mvType.Attributes.First(a => a.Name == "EmployeeId");
        var mvDisplayName = mvType.Attributes.First(a => a.Name == "DisplayName");
        var mvTitle = mvType.Attributes.First(a => a.Name == "Type");
        var mvDepartment = new MetaverseAttribute
        {
            Name = "Department",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued,
            MetaverseObjectTypes = new List<MetaverseObjectType> { mvType },
            PredefinedSearchAttributes = new List<PredefinedSearchAttribute>()
        };
        DbContext.MetaverseAttributes.Add(mvDepartment);
        await DbContext.SaveChangesAsync();
        mvType.Attributes.Add(mvDepartment);

        var hr = await CreateConnectedSystemAsync("HR");
        var hrType = await CreateCsoTypeAsync(hr.Id, "User", Attributes());
        var directory = await CreateConnectedSystemAsync("Directory");
        var directoryType = await CreateCsoTypeAsync(directory.Id, "User", Attributes());

        var hrImport = await CreateImportSyncRuleAsync(hr.Id, hrType, mvType, "HR Import");
        AddImportFlow(hrImport, hrType, "EmployeeId", mvEmployeeId);
        AddImportFlow(hrImport, hrType, "DisplayName", mvDisplayName);
        AddImportFlow(hrImport, hrType, "Title", mvTitle);
        AddImportFlow(hrImport, hrType, "Department", mvDepartment);

        var directoryImport = await CreateImportSyncRuleAsync(directory.Id, directoryType, mvType, "Directory Import", enableProjection: false);
        AddImportFlow(directoryImport, directoryType, "EmployeeId", mvEmployeeId);
        var directoryEmployeeId = directoryType.Attributes.Single(a => a.Name == "EmployeeId");
        directoryImport.ObjectMatchingRules.Add(new ObjectMatchingRule
        {
            SyncRule = directoryImport,
            SyncRuleId = directoryImport.Id,
            Order = 0,
            CaseSensitive = true,
            TargetMetaverseAttribute = mvEmployeeId,
            TargetMetaverseAttributeId = mvEmployeeId.Id,
            Sources = { new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = directoryEmployeeId, ConnectedSystemAttributeId = directoryEmployeeId.Id } }
        });

        SyncRule? exportRule = null;
        if (withExportRule)
        {
            exportRule = await CreateExportSyncRuleAsync(directory.Id, directoryType, mvType, "Directory Export",
                enableProvisioning: provisioning, deprovisionAction: deprovisionAction);
            exportRule.Enabled = ruleEnabled;
            // A rule created since JIM began recording coverage (#2826); the synchronisations below record the accounts it covers (#3170)
            exportRule.CoverageRecordedAt = exportRuleCoverageRecorded ? DateTime.UtcNow : null;
            AddExportFlow(exportRule, directoryType, "EmployeeId", mvEmployeeId);
            AddExportFlow(exportRule, directoryType, "DisplayName", mvDisplayName);
        }

        await DbContext.SaveChangesAsync();

        SeedCso(hr, hrType, "E1", "Alice", "Employee", "Finance");
        SeedCso(hr, hrType, "E2", "Bob", "Employee", "Finance");
        SeedCso(hr, hrType, "E3", "Carol", "Contractor", "Finance");
        if (directoryAccounts)
        {
            SeedCso(directory, directoryType, "E1", directoryDisplayNamesDiffer ? "Alice (old)" : "Alice", "Employee", "Sales");
            SeedCso(directory, directoryType, "E2", directoryDisplayNamesDiffer ? "Bob (old)" : "Bob", "Employee", "Sales");
            SeedCso(directory, directoryType, "E3", directoryDisplayNamesDiffer ? "Carol (old)" : "Carol", "Contractor", "Sales");
        }

        var context = new Context(hr, directory, directoryType, mvType, mvEmployeeId, mvDisplayName, mvTitle, mvDepartment, null!, null!);
        if (exportRule != null && scopedToEmployees)
            exportRule.ObjectScopingCriteriaGroups.Add(EmployeesOnly(context));
        await DbContext.SaveChangesAsync();

        await RunFullSyncAsync(hr);
        if (directoryAccounts)
        {
            await RunFullSyncAsync(directory);
            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Where(c => c.ConnectedSystemId == directory.Id).Select(c => c.MetaverseObjectId),
                Has.All.Not.Null, "arrange: every Directory account is joined");
        }

        var administrator = await NewAdministratorAsync();

        // The export rule has covered every account that was joined to its objects when it was created, as a rule that has
        // evaluated them in scope records; an account no export rule manages is only deprovisioned by a rule that covered it (#3170).
        if (exportRule != null && directoryAccounts && recordCoverageByHand)
            SyncRepo.RecordCoverage(exportRule, [.. SyncRepo.ConnectedSystemObjects.Values.Where(c => c.ConnectedSystemId == directory.Id)]);

        // The harness detaches what the synchronisations modified, the export rule included, so the DbContext and the
        // in-memory synchronisation store would each hold their own copy. Load it back through the configuration side
        // and hand that tracked instance to the synchronisation store too: one rule, as in production.
        SyncRule trackedExportRule = null!;
        if (exportRule != null)
        {
            trackedExportRule = await Jim.ConnectedSystems.GetSyncRuleAsync(exportRule.Id)
                ?? throw new InvalidOperationException("arrange: the export rule reloads");
            SyncRepo.SeedSyncRule(trackedExportRule);
        }

        context = context with { ExportRule = trackedExportRule, Administrator = administrator, DirectoryImportRuleId = directoryImport.Id };
        if (directoryAccounts && !keepDirectoryImportRuleEnabled)
            await DisableDirectoryImportRuleAsync(context);

        return context;
    }

    private static SyncRuleScopingCriteriaGroup EmployeesOnly(Context ctx) => new()
    {
        Type = SearchGroupType.All,
        Criteria = new List<SyncRuleScopingCriteria>
        {
            new() { MetaverseAttribute = ctx.MvTitle, MetaverseAttributeId = ctx.MvTitle.Id, ComparisonType = SearchComparisonType.Equals, StringValue = "Employee", CaseSensitive = true }
        }
    };

    /// <summary>
    /// The initiating user the audited configuration paths need. Created after the synchronisations, so it first
    /// settles what they modified.
    /// </summary>
    private async Task<MetaverseObject> NewAdministratorAsync()
    {
        SettleSynchronisationChanges();

        var administrator = new MetaverseObject
        {
            Id = Guid.NewGuid(), Type = DbContext.MetaverseObjectTypes.First(), Created = DateTime.UtcNow, CachedDisplayName = "Test Administrator"
        };
        DbContext.MetaverseObjects.Add(administrator);
        await DbContext.SaveChangesAsync();
        return administrator;
    }

    /// <summary>
    /// Settles what the synchronisation processors modified on instances shared with the DbContext, so a configuration
    /// save does not try to write them (the pattern of <c>StalePendingExportLifecycleWorkflowTests</c>).
    /// </summary>
    private void SettleSynchronisationChanges()
    {
        foreach (var entry in DbContext.ChangeTracker.Entries().Where(e => e.State == EntityState.Modified).ToList())
            entry.State = entry.Entity is SyncRule or SyncRuleMapping or SyncRuleMappingSource or ConnectedSystem
                or ConnectedSystemObjectType or ConnectedSystemObjectTypeAttribute or ConnectedSystemRunProfile
                ? EntityState.Unchanged
                : EntityState.Detached;
    }

    private static List<ConnectedSystemObjectTypeAttribute> Attributes() =>
    [
        new() { Name = "ExternalId", Type = AttributeDataType.Guid, IsExternalId = true, Selected = true },
        new() { Name = "EmployeeId", Type = AttributeDataType.Text, Selected = true },
        new() { Name = "DisplayName", Type = AttributeDataType.Text, Selected = true },
        new() { Name = "Title", Type = AttributeDataType.Text, Selected = true },
        new() { Name = "Department", Type = AttributeDataType.Text, Selected = true }
    ];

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

    private void SeedCso(ConnectedSystem system, ConnectedSystemObjectType type, string employeeId, string displayName, string title, string department)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = system.Id,
            TypeId = type.Id,
            Type = type,
            ConnectedSystem = SyncRepo.ConnectedSystems[system.Id],
            Status = ConnectedSystemObjectStatus.Normal,
            Created = DateTime.UtcNow
        };
        var externalId = type.Attributes.Single(a => a.IsExternalId);
        cso.ExternalIdAttributeId = externalId.Id;
        AddValue(cso, externalId, guidValue: Guid.NewGuid());
        AddValue(cso, type.Attributes.Single(a => a.Name == "EmployeeId"), employeeId);
        AddValue(cso, type.Attributes.Single(a => a.Name == "DisplayName"), displayName);
        AddValue(cso, type.Attributes.Single(a => a.Name == "Title"), title);
        AddValue(cso, type.Attributes.Single(a => a.Name == "Department"), department);
        SyncRepo.SeedConnectedSystemObject(cso);
    }

    private static void AddValue(ConnectedSystemObject cso, ConnectedSystemObjectTypeAttribute attribute, string? stringValue = null, Guid? guidValue = null) =>
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), ConnectedSystemObject = cso, AttributeId = attribute.Id, Attribute = attribute,
            StringValue = stringValue, GuidValue = guidValue
        });

    /// <summary>The people flagged for export scope review, by display name.</summary>
    private List<string?> FlaggedForReview(Context ctx) => SyncRepo.MetaverseObjects.Values
        .Where(mvo => mvo.Type?.Id == ctx.MvType.Id && mvo.ScopeReviewPending)
        .Select(mvo => mvo.AttributeValues.SingleOrDefault(av => av.AttributeId == ctx.MvDisplayName.Id)?.StringValue)
        .ToList();

    /// <summary>A person's account in the Directory, by the DisplayName it holds.</summary>
    private ConnectedSystemObject DirectoryAccountOf(Context ctx, string displayName) => SyncRepo.ConnectedSystemObjects.Values
        .Single(c => c.ConnectedSystemId == ctx.Directory.Id &&
            c.AttributeValues.Any(av => av.Attribute?.Name == "DisplayName" && av.StringValue == displayName));

    /// <summary>How many export rules have a coverage row for the account.</summary>
    private int CoverageRowsOf(Context ctx, ConnectedSystemObject account) =>
        SyncRepo.ExportRuleCoverages.Count(c => c.ConnectedSystemObjectId == account.Id);

    /// <summary>A person's object in the HR source, by the DisplayName it holds.</summary>
    private ConnectedSystemObject HrObjectOf(Context ctx, string displayName) => SyncRepo.ConnectedSystemObjects.Values
        .Single(c => c.ConnectedSystemId == ctx.Hr.Id &&
            c.AttributeValues.Any(av => av.Attribute?.Name == "DisplayName" && av.StringValue == displayName));

    /// <summary>Disables the Directory's import rule, so no import rule holds a Directory account in scope.</summary>
    private async Task DisableDirectoryImportRuleAsync(Context ctx)
    {
        SettleSynchronisationChanges();
        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(ctx.DirectoryImportRuleId)
            ?? throw new InvalidOperationException("arrange: the Directory import rule reloads");
        rule.Enabled = false;
        await Jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(rule, ctx.Administrator);
        SyncRepo.SeedSyncRule(rule);
    }

    private List<PendingExport> PendingExportsFor(ConnectedSystem system) =>
        SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == system.Id).ToList();

    /// <summary>The people a Create is staged for in the Directory, by the DisplayName it would write.</summary>
    private List<string?> CreatesFor(Context ctx) => PendingExportsFor(ctx.Directory)
        .Where(pe => pe.ChangeType == PendingExportChangeType.Create)
        .Select(pe => pe.AttributeValueChanges.SingleOrDefault(c => c.Attribute?.Name == "DisplayName")?.StringValue)
        .ToList();

    /// <summary>The people a Delete is staged for in the Directory, by their account's DisplayName.</summary>
    private List<string?> DeletesFor(Context ctx) => PendingExportsFor(ctx.Directory)
        .Where(pe => pe.ChangeType == PendingExportChangeType.Delete)
        .Select(pe => SyncRepo.ConnectedSystemObjects[pe.ConnectedSystemObjectId!.Value].AttributeValues
            .SingleOrDefault(av => av.Attribute?.Name == "DisplayName")?.StringValue)
        .ToList();

    private async Task<Activity> RunFullSyncAsync(ConnectedSystem connectedSystem)
    {
        var reloaded = await ReloadEntityAsync(connectedSystem);
        var profile = await CreateRunProfileAsync(reloaded.Id, $"{reloaded.Name} Full Sync", ConnectedSystemRunType.FullSynchronisation);
        var activity = await CreateActivityAsync(reloaded.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, reloaded, profile, activity, new CancellationTokenSource())
            .PerformFullSyncAsync();
        return activity;
    }

    private async Task RunDeltaSyncAsync(ConnectedSystem connectedSystem)
    {
        var reloaded = await ReloadEntityAsync(connectedSystem);
        var profile = await CreateRunProfileAsync(reloaded.Id, $"{reloaded.Name} Delta Sync", ConnectedSystemRunType.DeltaSynchronisation);
        var activity = await CreateActivityAsync(reloaded.Id, profile, ConnectedSystemRunType.DeltaSynchronisation);
        await new SyncDeltaSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, reloaded, profile, activity, new CancellationTokenSource())
            .PerformDeltaSyncAsync();
    }

    #endregion
}
