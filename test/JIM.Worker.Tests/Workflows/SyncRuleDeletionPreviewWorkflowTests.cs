// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers.Preview;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.TestSupport;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// The Synchronisation Rule deletion preview: a read-only dry run of what deleting a rule would do, with its contributed
/// values kept or recalled. Each test arranges a state the real deletion's workflow tests also exercise, previews the
/// deletion, then runs the real deletion on the same fixture and checks, fact by fact, that the preview said what the run
/// did, and that the preview itself changed nothing.
/// </summary>
[TestFixture]
public class SyncRuleDeletionPreviewWorkflowTests : SynchronisedDeprovisioningTestBase
{
    private SyncRuleDeletionPreviewAdapter Adapter => new(Jim);

    // -----------------------------------------------------------------------------------------------------------------
    // Adapter: surface, validation, estimate, counts
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public void Adapter_ServesTheSyncRuleDeletionSurfaceWithItsProposal()
    {
        var adapter = Adapter;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapter.Surface, Is.EqualTo(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion));
            Assert.That(adapter.ProducesDeltas, Is.True);
            Assert.That(adapter.ProposalType, Is.EqualTo(typeof(SyncRuleDeletionProposal)));
        }
    }

    [Test]
    public async Task ValidateAsync_RuleInService_FindsNothingAsync()
    {
        var ctx = await SetUpTwoContributorsWithExportTargetAsync();

        var findings = await Adapter.ValidateAsync(ContextFor(ctx.HrImportRule.Id));

        Assert.That(findings, Is.Empty);
    }

    [Test]
    public async Task ValidateAsync_RuleDoesNotExist_BlocksAsync()
    {
        var findings = await Adapter.ValidateAsync(ContextFor(987_654));

        Assert.That(findings.Select(f => f.Severity), Is.EqualTo(new[] { PreviewValidationSeverity.Blocking }));
    }

    [Test]
    public async Task ValidateAsync_RuleAlreadyBeingDeleted_BlocksAsync()
    {
        // Its recall is queued, and the rule is disabled: part of what the preview would describe has already happened.
        var ctx = await SetUpTwoContributorsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);
        await RecallRuleAsync(ctx.HrImportRule.Id, execute: false);

        var findings = await Adapter.ValidateAsync(ContextFor(ctx.HrImportRule.Id));

        Assert.That(findings.Select(f => f.Severity), Is.EqualTo(new[] { PreviewValidationSeverity.Blocking }));
    }

    [Test]
    public async Task ValidateAsync_DerivedFlowReadsAnAttributeOnlyTheRuleContributes_WarnsNamingTheAttributeAsync()
    {
        // Training hosts a derived flow reading DisplayName, which only HR contributes: the deletion leaves it without input.
        await EnableAllFeatureFlagsAsync();
        var ctx = await SetUpTwoContributorsWithExportTargetAsync();
        await AddDerivedFlowAsync(ctx.TrainingImportRuleId, "mv[\"DisplayName\"] + \"@corp.local\"");
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);

        var findings = await Adapter.ValidateAsync(ContextFor(ctx.HrImportRule.Id));

        Assert.That(findings.Where(f => f.Severity == PreviewValidationSeverity.Warning), Is.Not.Empty);
        Assert.That(findings.First(f => f.Severity == PreviewValidationSeverity.Warning).MetaverseAttributeName, Is.EqualTo("Email"),
            "the finding names the attribute the derived flow writes");
    }

    [Test]
    public async Task ValidateAsync_ExportRuleManagingAccounts_InformsOfTheUnmanagedCountAsync()
    {
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);
        var exportRule = SyncRepo.SyncRules.Values.Single(r => r.Name == "AD Export");

        var findings = await Adapter.ValidateAsync(ContextFor(exportRule.Id));

        var information = findings.Where(f => f.Severity == PreviewValidationSeverity.Information).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(information, Has.Count.EqualTo(1));
            Assert.That(information.Single().Message, Does.Contain("1"));
        }
    }

    [Test]
    public async Task ValidateAsync_ExportRuleManagingNoAccounts_FindsNothingAsync()
    {
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        var exportRule = SyncRepo.SyncRules.Values.Single(r => r.Name == "AD Export");

        var findings = await Adapter.ValidateAsync(ContextFor(exportRule.Id));

        Assert.That(findings, Is.Empty, "nothing was provisioned by the rule yet");
    }

    [Test]
    public async Task ValidateAsync_ImportRule_NeverReportsAnUnmanagedCountAsync()
    {
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);

        var findings = await Adapter.ValidateAsync(ContextFor(ctx.HrImportRule.Id));

        Assert.That(findings.Where(f => f.Severity == PreviewValidationSeverity.Information), Is.Empty);
    }

    [Test]
    public async Task EstimateCostAsync_TheMetaverseObjectsHoldingTheRulesValuesByItsMappingsAsync()
    {
        var ctx = await SetUpTwoObjectsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);

        var estimate = await Adapter.EstimateCostAsync(ContextFor(ctx.HrImportRule.Id));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(estimate.AffectedObjects, Is.EqualTo(2));
            Assert.That(estimate.DeltasPerObject, Is.EqualTo(ctx.HrImportRule.AttributeFlowRules.Count));
        }
    }

    [Test]
    public async Task CreateImpactCounterAsync_FedItsOwnDeltas_CountsAsCountImpactAsyncDoesAsync()
    {
        var ctx = await SetUpTwoObjectsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        ApplyStagedExports(ctx.Target);

        await JIM.Worker.Tests.Servers.PreviewImpactCounterEquivalence.AssertCountsFromItsOwnDeltasAsync(Adapter, ContextFor(ctx.HrImportRule.Id));
    }

    [Test]
    public async Task EvaluateDeltasAsync_Cancelled_StopsAsync()
    {
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Assert.That(async () =>
        {
            await foreach (var _ in Adapter.EvaluateDeltasAsync(ContextFor(ctx.HrImportRule.Id), cancellation.Token))
            {
            }
        }, Throws.InstanceOf<OperationCanceledException>());
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Import rule, Recall: agreement with the real run
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_ImportRuleRecallWithSurvivor_ReportsTakeoverAndClearsAndAgreesWithTheRunAsync()
    {
        var ctx = await SetUpTwoContributorsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        await RunFullSyncAsync(ctx.Training!);
        var targetCso = SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);
        var before = Snapshot();

        var deltas = await PreviewAsync(ctx.HrImportRule.Id, keep: false);

        var takeover = Of(deltas, ActivityRunProfileExecutionItemSyncOutcomeType.WouldTakeOverContributedValue).SingleOrDefault();
        var cleared = Of(deltas, ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor);
        var exports = Of(deltas, ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Snapshot(), Is.EqualTo(before), "the preview changes nothing");
            Assert.That(takeover?.AttributeName, Is.EqualTo("Description"), "Training re-elected for Description");
            Assert.That(takeover?.OldValue, Is.EqualTo(HrDescription));
            Assert.That(takeover?.NewValue, Is.EqualTo(TrainingDescription));
            Assert.That(cleared.Select(d => d.AttributeName), Is.EquivalentTo(new[] { "DisplayName", "EmployeeId" }));
            Assert.That(exports.Single(d => d.AttributeName == "Description").NewValue, Is.EqualTo(TrainingDescription));
            Assert.That(exports.Select(d => d.ConnectedSystemObjectId), Is.All.EqualTo(targetCso.Id));
        }

        // The real deletion on the same fixture.
        await RecallRuleAsync(ctx.HrImportRule.Id);

        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        var runExports = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == ctx.Target.Id).SelectMany(pe => pe.AttributeValueChanges).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetAttributeValue(mvo, ctx.MvDescriptionAttributeId)?.StringValue, Is.EqualTo(takeover?.NewValue), "the run re-elected as previewed");
            Assert.That(GetAttributeValue(mvo, ctx.MvDisplayNameAttributeId), Is.Null, "the run cleared DisplayName as previewed");
            Assert.That(runExports.Select(c => c.Attribute?.Name).Distinct(), Is.EquivalentTo(exports.Select(d => d.AttributeName).Distinct()),
                "the run staged exports for the attributes the preview named");
        }
    }

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_ImportRuleRecallSoleContributor_ClearsEverythingAndAgreesWithTheRunAsync()
    {
        var ctx = await SetUpSoleContributorWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        SimulateTargetExportExecuted(ctx, "John Smith", HrDescription);

        var deltas = await PreviewAsync(ctx.HrImportRule.Id, keep: false);

        var cleared = Of(deltas, ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor).Select(d => d.AttributeName).ToList();
        Assert.That(cleared, Is.EquivalentTo(new[] { "DisplayName", "EmployeeId", "Description" }));

        await RecallRuleAsync(ctx.HrImportRule.Id);

        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        Assert.That(mvo.AttributeValues.Where(v => !v.NullValue && v.AttributeId is var id &&
                (id == ctx.MvDescriptionAttributeId || id == ctx.MvDisplayNameAttributeId)), Is.Empty,
            "the run cleared what the preview said it would");
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Import rule, Keep
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_ImportRuleKeep_ReportsRetainedValuesOncePerObjectAndAgreesWithTheRunAsync()
    {
        var ctx = await SetUpTwoObjectsWithExportTargetAsync();
        await RunFullSyncAsync(ctx.Hr);
        var before = Snapshot();

        var deltas = await PreviewAsync(ctx.HrImportRule.Id, keep: true);

        var retained = Of(deltas, ActivityRunProfileExecutionItemSyncOutcomeType.WouldRetainContributedValues);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas, Has.Count.EqualTo(2), "one delta per Metaverse Object, and nothing else");
            Assert.That(retained.Select(d => d.MetaverseObjectId).Distinct().Count(), Is.EqualTo(2));
            Assert.That(retained.Select(d => d.NewValue), Is.All.EqualTo("3 values kept"));
            Assert.That(Snapshot(), Is.EqualTo(before), "the preview changes nothing");
        }

        // The real deletion with Keep leaves the values where they are.
        var valueCountBefore = SyncRepo.MetaverseObjects.Values.Sum(m => m.AttributeValues.Count(v => !v.NullValue));
        await QueueDeletionAsync(ctx.HrImportRule.Id, recall: false);
        Assert.That(SyncRepo.MetaverseObjects.Values.Sum(m => m.AttributeValues.Count(v => !v.NullValue)), Is.EqualTo(valueCountBefore),
            "keep clears nothing, as previewed");
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Export rule: withdrawals and recall
    // -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_ExportRuleWithQueuedChanges_ReportsWithdrawalsForBothOptionsAsync()
    {
        var (ctx, account, queued) = await ArrangeImportJoinedAccountWithAQueuedChangeAsync();
        var exportRule = SyncRepo.SyncRules.Values.Single(r => r.Name == "AD Export");

        foreach (var keep in new[] { true, false })
        {
            var deltas = await PreviewAsync(exportRule.Id, keep);

            var withdrawn = Of(deltas, ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(withdrawn, Has.Count.EqualTo(1), $"keep={keep}: the rule's queued change is withdrawn whichever option is chosen");
                Assert.That(withdrawn.Single().AttributeName, Is.EqualTo("DisplayName"));
                Assert.That(withdrawn.Single().OldValue, Is.EqualTo("Queued value"));
                Assert.That(withdrawn.Single().ConnectedSystemObjectId, Is.EqualTo(account.Id));
                Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.True, "the preview leaves the queue as it was");
            }
        }
    }

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_ExportRuleKeep_ReportsOnlyWithdrawalsAndAgreesWithTheRunAsync()
    {
        var (ctx, account, queued) = await ArrangeImportJoinedAccountWithAQueuedChangeAsync();
        var exportRule = SyncRepo.SyncRules.Values.Single(r => r.Name == "AD Export");

        var deltas = await PreviewAsync(exportRule.Id, keep: true);

        Assert.That(deltas.Select(d => d.TransitionType).Distinct(), Is.EqualTo(new[] { ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn }));

        await QueueDeletionAsync(exportRule.Id, recall: false);
        SyncRepo.RemoveSyncRule(exportRule.Id); // the in-memory sync store mirrors the configuration side's deletion
        await Jim.ExportExecution.WithdrawQueuedChangesWithoutAuthorityAsync(ctx.Target.Id); // as every export does first
        var remaining = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id).SelectMany(pe => pe.AttributeValueChanges)
            .Where(c => c.SyncRuleId == exportRule.Id).ToList();
        Assert.That(remaining, Is.Empty, "the run withdrew the change the preview named");
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------------------------------------------------

    private static PreviewContext ContextFor(int syncRuleId, bool keep = false) => new()
    {
        Surface = ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
        ActivityId = Guid.NewGuid(),
        TargetId = syncRuleId,
        ProposedConfiguration = new SyncRuleDeletionProposal(keep)
    };

    private async Task<List<PreviewDelta>> PreviewAsync(int syncRuleId, bool keep)
    {
        var deltas = new List<PreviewDelta>();
        await foreach (var delta in Jim.ConnectedSystems.PreviewSyncRuleDeletionAsync(syncRuleId, keep))
            deltas.Add(delta);
        return deltas;
    }

    private static List<PreviewDelta> Of(IEnumerable<PreviewDelta> deltas, ActivityRunProfileExecutionItemSyncOutcomeType transition) =>
        deltas.Where(d => d.TransitionType == transition).ToList();

    /// <summary>Starts the real deletion through the ordinary path.</summary>
    private async Task QueueDeletionAsync(int syncRuleId, bool recall)
    {
        // The synchronisation left entities Modified in the context that the store has not seen; the deletion saves through it.
        foreach (var entry in DbContext.ChangeTracker.Entries().Where(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Modified).ToList())
            entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;
        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(syncRuleId) ?? throw new InvalidOperationException("arrange: the rule loads");
        await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await CreateAdministratorAsync(), recallContributedValues: recall);
    }

    /// <summary>
    /// The import rule's real deletion with Recall, as the worker runs it: the rule disabled, the task built, the recall executed.
    /// The Metaverse in these fixtures lives in the in-memory sync repository, which the queueing path's value count does not
    /// read, so the task is built as the recall tests build it.
    /// </summary>
    private async Task RecallRuleAsync(int syncRuleId, bool execute = true)
    {
        foreach (var entry in DbContext.ChangeTracker.Entries().Where(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Modified).ToList())
            entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;

        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(syncRuleId) ?? throw new InvalidOperationException("arrange: the rule loads");
        rule.Enabled = false;
        rule.DisabledReason = "Deletion in progress: contributed attribute values are being recalled.";
        DbContext.Entry(rule).State = Microsoft.EntityFrameworkCore.EntityState.Modified;
        SyncRepo.SeedSyncRule(rule);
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
        if (execute)
        {
            await Jim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(task);
            return;
        }

        // Left queued, as the deletion leaves it until the worker picks it up.
        DbContext.DeleteSyncRuleWorkerTasks.Add(task);
        await DbContext.SaveChangesAsync();
    }

    private async Task EnableAllFeatureFlagsAsync()
    {
        DbContext.ServiceSettingItems.AddRange(await InMemoryServiceSettingsRepository.WithAllFeatureFlagsEnabled().GetAllSettingsAsync());
        await DbContext.SaveChangesAsync();
    }

    private async Task AddDerivedFlowAsync(int syncRuleId, string expression)
    {
        var rule = SyncRepo.SyncRules.Values.Single(r => r.Id == syncRuleId);
        var mvType = rule.MetaverseObjectType!;
        var email = new MetaverseAttribute
        {
            Name = "Email",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued,
            MetaverseObjectTypes = new List<MetaverseObjectType> { mvType },
            PredefinedSearchAttributes = new List<JIM.Models.Search.PredefinedSearchAttribute>()
        };
        DbContext.MetaverseAttributes.Add(email);
        await DbContext.SaveChangesAsync();
        mvType.Attributes.Add(email);

        rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = rule,
            SyncRuleId = rule.Id,
            TargetMetaverseAttribute = email,
            TargetMetaverseAttributeId = email.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, Expression = expression } }
        });
        await DbContext.SaveChangesAsync();
    }

    /// <summary>Everything the preview must leave alone: the Metaverse, the Connector Spaces, the Pending Exports and the systems.</summary>
    private string Snapshot()
    {
        var metaverseObjects = SyncRepo.MetaverseObjects.Values
            .OrderBy(m => m.Id)
            .Select(m => $"{m.Id}|{m.LastConnectorDisconnectedDate}|{m.DeletionEligibleDate}|" + string.Join(";", m.AttributeValues
                .OrderBy(v => v.AttributeId).ThenBy(v => v.Id)
                .Select(v => $"{v.AttributeId}={v.StringValue}@{v.ContributedBySystemId}/{v.ContributedBySyncRuleId}")));
        var connectedSystemObjects = SyncRepo.ConnectedSystemObjects.Values
            .OrderBy(c => c.Id)
            .Select(c => $"{c.Id}|{c.Status}|{c.MetaverseObjectId}|{c.JoinType}");
        var pendingExports = SyncRepo.PendingExports.Values
            .OrderBy(pe => pe.Id)
            .Select(pe => $"{pe.Id}|{pe.ChangeType}|{pe.ConnectedSystemObjectId}|{pe.AttributeValueChanges.Count}");
        var rules = SyncRepo.SyncRules.Values.OrderBy(r => r.Id).Select(r => $"{r.Id}|{r.Enabled}");
        return string.Join("\n", metaverseObjects.Concat(connectedSystemObjects).Concat(pendingExports).Concat(rules));
    }
}
