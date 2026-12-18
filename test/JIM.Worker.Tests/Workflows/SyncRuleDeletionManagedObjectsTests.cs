// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Worker.Processors;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Deleting an export Synchronisation Rule with Recall reaches the Connected System Objects the rule MANAGES (it provisioned them
/// or joined them by export matching), not only the ones it covers (#3293), and under either option hands a managed Connected
/// System Object to another enabled provisioning export rule that covers it (#3293, #3294) rather than leaving it managed by none.
/// </summary>
[TestFixture]
public class SyncRuleDeletionManagedObjectsTests : WorkflowTestBase
{
    [Test]
    public async Task ExecuteSyncRuleDeletionRecallAsync_OnlyExportRuleManagesTheObject_ClearsWhatItWroteButNotTheAnchorAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        HoldAdValue(arrangement, "DisplayName", "Jane Smith");
        HoldAdValue(arrangement, "ExternalId", Guid.NewGuid().ToString());
        DetachEntitiesTheSynchronisationModified();

        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.BaseRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        var queued = await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync());
        var task = DbContext.DeleteSyncRuleWorkerTasks.Single();
        var recall = await Jim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(task);

        var cleared = AdPendingExports(arrangement).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Attribute?.Name).OrderBy(n => n).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued.RecallQueued, Is.True, "the rule's own objects hold values, so Recall has something to do");
            Assert.That(cleared, Is.EqualTo(new[] { "DisplayName", "EmployeeId" }), "what it wrote is cleared; the anchor is never");
            Assert.That(recall.MetaverseObjectsProcessed, Is.EqualTo(1));
            Assert.That(recall.ManagedConnectedSystemObjectsRecalled, Is.EqualTo(1));
            Assert.That(await DbContext.SyncRules.FindAsync(arrangement.BaseRule.Id), Is.Null);
        }
    }

    [Test]
    public async Task GetSyncRuleContributedValuesSummaryAsync_RuleManagingTheObject_CountsItWhetherOrNotCoverageWasRecordedAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var tracked = DbContext.SyncRules.Single(r => r.Id == arrangement.BaseRule.Id);
        tracked.CoverageRecordedAt = null;
        await DbContext.SaveChangesAsync();

        var summary = await Jim.ConnectedSystems.GetSyncRuleContributedValuesSummaryAsync(arrangement.BaseRule.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.TotalObjects, Is.EqualTo(1));
            Assert.That(summary.ManagedObjects, Is.EqualTo(1));
            Assert.That(summary.ObjectsToHandOver, Is.Zero);
            Assert.That(summary.Attributes.Select(a => a.AttributeName), Is.EqualTo(new[] { "EmployeeId" }));
        }
    }

    [Test]
    public async Task GetSyncRuleContributedValuesSummaryAsync_AnotherProvisioningRuleCoversTheObject_CountsTheHandOverAsync()
    {
        var arrangement = await ArrangeAsync(("AD Second", true));
        await ProvisionAndConfirmAsync(arrangement);

        var summary = await Jim.ConnectedSystems.GetSyncRuleContributedValuesSummaryAsync(arrangement.BaseRule.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.ManagedObjects, Is.EqualTo(1));
            Assert.That(summary.ObjectsToHandOver, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ExecuteSyncRuleDeletionRecallAsync_AnotherProvisioningRuleCoversTheObject_HandsItOverAndKeepsWhatItWritesAsync()
    {
        var arrangement = await ArrangeAsync(("AD Second", true));
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        HoldAdValue(arrangement, "DisplayName", "Jane Smith");
        DetachEntitiesTheSynchronisationModified();
        var second = arrangement.Others.Single();
        Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == AdAccount(arrangement).Id && c.SyncRuleId == second.Id), Is.True,
            "arrange: the second rule covers the object");

        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.BaseRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync());
        var task = DbContext.DeleteSyncRuleWorkerTasks.Single();
        var recall = await Jim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(task);

        var account = AdAccount(arrangement);
        var cleared = AdPendingExports(arrangement).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Attribute?.Name).Distinct().ToList();
        var outcomes = DbContext.ActivityRunProfileExecutionItems.Where(i => i.ActivityId == task.Activity.Id).SelectMany(i => i.SyncOutcomes).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.JoinSyncRuleId, Is.EqualTo(second.Id), "the second rule manages the object now");
            Assert.That(account.JoinSyncRuleName, Is.EqualTo(second.Name));
            Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == account.Id && c.SyncRuleId == second.Id), Is.False,
                "it manages the object rather than covering it");
            Assert.That(cleared, Is.EqualTo(new[] { "EmployeeId" }), "DisplayName is kept: the second rule writes it too");
            Assert.That(recall.AccountsHandedToAnotherExportRule, Is.EqualTo(1));
            var handedOver = outcomes.Single(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule);
            Assert.That(handedOver.TargetEntityId, Is.EqualTo(account.Id));
            Assert.That(handedOver.SyncRuleId, Is.EqualTo(second.Id));
            Assert.That(handedOver.DetailMessage, Does.Contain(second.Name));
            Assert.That(task.Activity.MessageDetail!.Key, Is.EqualTo(nameof(JIM.Application.Resources.ActivityMessages.ExportRuleDeletionRecalledWithHandOver)));
        }
    }

    [Test]
    public async Task DeleteSyncRuleAsync_KeepWithAnotherProvisioningRuleCoveringTheObject_HandsItOverAndLeavesTheValuesAsync()
    {
        var arrangement = await ArrangeAsync(("AD Second", true));
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var second = arrangement.Others.Single();

        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.BaseRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        var result = await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync(), recallContributedValues: false);

        var account = AdAccount(arrangement);
        var deleteActivity = DbContext.Activities.Single(a => a.TargetOperationType == ActivityTargetOperationType.Delete && a.TargetName == arrangement.BaseRule.Name);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RecallQueued, Is.False);
            Assert.That(account.JoinSyncRuleId, Is.EqualTo(second.Id));
            Assert.That(AdPendingExports(arrangement), Is.Empty, "Keep clears nothing");
            Assert.That(deleteActivity.MessageDetail!.Key, Is.EqualTo(nameof(JIM.Application.Resources.ActivityMessages.ExportValuesKeptWithHandOver)));
            Assert.That(DbContext.ActivityRunProfileExecutionItems.Where(i => i.ActivityId == deleteActivity.Id).SelectMany(i => i.SyncOutcomes)
                .Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task DeleteSyncRuleAsync_NothingHeldButAnotherRuleCoversTheObject_HandsItOverAndSaysSoAsync()
    {
        var arrangement = await ArrangeAsync(("AD Second", true));
        await ProvisionAndConfirmAsync(arrangement);
        DetachEntitiesTheSynchronisationModified();

        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.BaseRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync());

        var deleteActivity = DbContext.Activities.Single(a => a.TargetOperationType == ActivityTargetOperationType.Delete && a.TargetName == arrangement.BaseRule.Name);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(arrangement).JoinSyncRuleId, Is.EqualTo(arrangement.Others.Single().Id));
            Assert.That(deleteActivity.MessageDetail!.Key, Is.EqualTo(nameof(JIM.Application.Resources.ActivityMessages.ExportRuleObjectsHandedOverOnDeletion)));
        }
    }

    [Test]
    public async Task DeleteSyncRuleAsync_TheCoveringRuleDoesNotProvision_LeavesTheObjectManagedByNoRuleAsync()
    {
        var arrangement = await ArrangeAsync(("AD Add-on", false));
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();

        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.BaseRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        var summary = await Jim.ConnectedSystems.GetSyncRuleContributedValuesSummaryAsync(arrangement.BaseRule.Id);
        await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync(), recallContributedValues: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.ObjectsToHandOver, Is.Zero);
            Assert.That(AdAccount(arrangement).JoinSyncRuleId, Is.EqualTo(arrangement.BaseRule.Id), "an add-on rule never takes an object over (the store has no foreign key to clear the join)");
        }
    }

    [Test]
    public async Task DeleteSyncRuleAsync_SeveralRulesCoverTheObject_TheLowestIdWinsAsync()
    {
        var arrangement = await ArrangeAsync(("AD Second", true), ("AD Third", true));
        await ProvisionAndConfirmAsync(arrangement);
        DetachEntitiesTheSynchronisationModified();

        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.BaseRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync(), recallContributedValues: false);

        var lowest = arrangement.Others.Min(r => r.Id);
        var other = arrangement.Others.Single(r => r.Id != lowest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdAccount(arrangement).JoinSyncRuleId, Is.EqualTo(lowest));
            Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.SyncRuleId == other.Id), Is.True, "the other rule still covers it");
        }
    }

    [Test]
    public void ExportRuleHandOverCandidates_KeepsOnlyEnabledProvisioningRulesOnTheSameSystemAndType()
    {
        SyncRule Rule(int id, bool enabled = true, bool? provisions = true, int system = 1, int type = 1, SyncRuleDirection direction = SyncRuleDirection.Export) =>
            new() { Id = id, Enabled = enabled, ProvisionToConnectedSystem = provisions, ConnectedSystemId = system, ConnectedSystemObjectTypeId = type, Direction = direction };
        var departing = Rule(1);

        var candidates = ConnectedSystemServer.ExportRuleHandOverCandidates(
            [departing, Rule(2), Rule(3, enabled: false), Rule(4, provisions: false), Rule(5, provisions: null), Rule(6, system: 2), Rule(7, type: 2),
             Rule(8, direction: SyncRuleDirection.Import)], departing);

        Assert.That(candidates.Select(r => r.Id), Is.EqualTo(new[] { 2 }));
    }

    [Test]
    public async Task ExecuteSyncRuleDeletionRecallAsync_ManagedObjectsMetaverseObjectIsGone_AddsAWarningAndCountsItAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.BaseRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync());
        var task = DbContext.DeleteSyncRuleWorkerTasks.Single();
        ((Dictionary<Guid, MetaverseObject>)SyncRepo.MetaverseObjects).Remove(JaneMvoId());

        var recall = await Jim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(task);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recall.ConnectedSystemObjectsNotFound, Is.EqualTo(1));
            Assert.That(task.Activity.WarningMessageDetail!.Key, Is.EqualTo(nameof(JIM.Application.Resources.ActivityMessages.ExportRuleRecallObjectsNotFound)));
        }
    }

    [Test]
    public async Task ExecuteExportMappingRecallAsync_RuleManagesTheObject_ClearsTheAttributeFromItAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var mappingId = arrangement.BaseRule.AttributeFlowRules.Single(m => m.TargetConnectedSystemAttribute!.Name == "EmployeeId").Id;
        var mapping = await Jim.ConnectedSystems.GetSyncRuleMappingAsync(mappingId) ?? throw new InvalidOperationException("arrange: the mapping loads");

        await Jim.ConnectedSystems.DeleteSyncRuleMappingAsync(mapping, await AdministratorAsync());
        await Jim.ConnectedSystems.ExecuteExportMappingRecallAsync(DbContext.RecallExportMappingValuesWorkerTasks.Single());

        var cleared = AdPendingExports(arrangement).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Attribute?.Name).ToList();
        Assert.That(cleared, Is.EqualTo(new[] { "EmployeeId" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PreviewSyncRuleDeletionAsync_ManagedObjectWithAnotherRuleCovering_ReportsTheHandOverUnderBothOptionsAsync(bool keep)
    {
        var arrangement = await ArrangeAsync(("AD Second", true));
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var before = Snapshot();

        var deltas = new List<PreviewDelta>();
        await foreach (var delta in Jim.ConnectedSystems.PreviewSyncRuleDeletionAsync(arrangement.BaseRule.Id, keep))
            deltas.Add(delta);

        var handOver = deltas.Single(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule);
        var recalls = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handOver.ConnectedSystemObjectId, Is.EqualTo(AdAccount(arrangement).Id));
            Assert.That(handOver.OldValue, Is.EqualTo(arrangement.BaseRule.Name));
            Assert.That(handOver.NewValue, Is.EqualTo(arrangement.Others.Single().Name));
            Assert.That(handOver.SyncRuleId, Is.EqualTo(arrangement.Others.Single().Id));
            Assert.That(recalls.Select(r => r.NewValue), keep ? Is.Empty : Is.EqualTo(new[] { "EmployeeId" }), "Recall clears what the managing rule wrote");
            Assert.That(Snapshot(), Is.EqualTo(before), "the preview changes nothing");
        }
    }

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_OnlyExportRuleManagesTheObject_RecallReportsTheClearsAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();

        var deltas = new List<PreviewDelta>();
        await foreach (var delta in Jim.ConnectedSystems.PreviewSyncRuleDeletionAsync(arrangement.BaseRule.Id, keepContributedValues: false))
            deltas.Add(delta);

        Assert.That(deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled).Select(d => d.NewValue),
            Is.EqualTo(new[] { "EmployeeId" }));
    }

    [Test]
    public async Task EstimateSyncRuleDeletionPreviewAsync_ExportRule_CountsManagedObjectsAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);

        var estimate = await Jim.ConnectedSystems.EstimateSyncRuleDeletionPreviewAsync(arrangement.BaseRule.Id);

        Assert.That(estimate.AffectedObjects, Is.EqualTo(1));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------------------------------------------------

    private string Snapshot() =>
        string.Join("\n",
            SyncRepo.ConnectedSystemObjects.Values.OrderBy(c => c.Id).Select(c => $"{c.Id}|{c.Status}|{c.MetaverseObjectId}|{c.JoinSyncRuleId}|" +
                string.Join(";", c.AttributeValues.OrderBy(v => v.AttributeId).Select(v => $"{v.AttributeId}={v.StringValue}"))),
            string.Join("\n", SyncRepo.PendingExports.Values.OrderBy(pe => pe.Id).Select(pe => $"{pe.Id}|{pe.AttributeValueChanges.Count}")),
            string.Join("\n", SyncRepo.SyncRules.Values.OrderBy(r => r.Id).Select(r => $"{r.Id}|{r.Enabled}")),
            string.Join("\n", SyncRepo.ExportRuleCoverages.OrderBy(c => c.SyncRuleId).Select(c => $"{c.ConnectedSystemObjectId}|{c.SyncRuleId}")));

    private void DetachEntitiesTheSynchronisationModified()
    {
        foreach (var entry in DbContext.ChangeTracker.Entries().Where(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Modified).ToList())
            entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;
    }

    private async Task<MetaverseObject> AdministratorAsync()
    {
        var administrator = new MetaverseObject
        {
            Id = Guid.NewGuid(), Type = DbContext.MetaverseObjectTypes.First(), Created = DateTime.UtcNow, CachedDisplayName = "Test Administrator"
        };
        DbContext.MetaverseObjects.Add(administrator);
        await DbContext.SaveChangesAsync();
        return administrator;
    }

    private sealed record Arrangement(ConnectedSystem Hr, ConnectedSystem Ad, SyncRule BaseRule, List<SyncRule> Others);

    /// <summary>
    /// HR projects Jane. "AD Base Accounts" provisions and writes DisplayName and EmployeeId (and the anchor, which Recall never
    /// clears); each of <paramref name="others"/> covers everyone and writes DisplayName.
    /// </summary>
    private async Task<Arrangement> ArrangeAsync(params (string Name, bool Provisions)[] others)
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
        await CreateCsoAsync(hr.Id, hrType, "Jane Smith", "EMP001");

        var ad = await CreateConnectedSystemAsync("AD");
        var adType = await CreateCsoTypeAsync(ad.Id, "user");
        var baseRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Base Accounts");
        AddExportFlow(baseRule, adType, "DisplayName", mvDisplayName);
        AddExportFlow(baseRule, adType, "EmployeeId", mvEmployeeId);
        AddExportFlow(baseRule, adType, "ExternalId", mvDisplayName);
        baseRule.CoverageRecordedAt = DateTime.UtcNow;

        var otherRules = new List<SyncRule>();
        foreach (var (name, provisions) in others)
        {
            var other = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, name, enableProvisioning: provisions);
            AddExportFlow(other, adType, "DisplayName", mvDisplayName);
            other.CoverageRecordedAt = DateTime.UtcNow;
            otherRules.Add(other);
        }
        await DbContext.SaveChangesAsync();

        return new Arrangement(hr, ad, baseRule, otherRules);
    }

    private async Task ProvisionAndConfirmAsync(Arrangement arrangement)
    {
        var profile = await CreateRunProfileAsync(arrangement.Hr.Id, "Joiner", ConnectedSystemRunType.FullSynchronisation);
        var hr = await ReloadEntityAsync(arrangement.Hr);
        var activity = await CreateActivityAsync(hr.Id, profile, ConnectedSystemRunType.FullSynchronisation);
        await new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, hr, profile, activity, new CancellationTokenSource())
            .PerformFullSyncAsync();

        var account = AdAccount(arrangement);
        account.Status = ConnectedSystemObjectStatus.Normal;
        await SyncRepo.DeletePendingExportsAsync(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id).ToList());
    }

    private void HoldAdValue(Arrangement arrangement, string attributeName, string value)
    {
        var account = AdAccount(arrangement);
        var attribute = arrangement.BaseRule.ConnectedSystemObjectType!.Attributes.Single(a => a.Name == attributeName);
        account.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            ConnectedSystemObject = account,
            Attribute = attribute,
            AttributeId = attribute.Id,
            StringValue = value
        });
    }

    private Guid JaneMvoId() => SyncRepo.MetaverseObjects.Values.Single(m => m.Type?.Name == "Person").Id;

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
}
