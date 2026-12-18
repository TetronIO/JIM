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
/// Deleting one of several export Synchronisation Rules that cover an account (#2826), previewed: the values the rule wrote are
/// cleared from the account unless another enabled rule still covering it writes them. Each test previews the deletion of the
/// "AD Manager Attributes" add-on rule, then runs the real deletion on the same fixture and checks the preview said what the
/// run did.
/// </summary>
[TestFixture]
public class SyncRuleDeletionPreviewSeveralExportRulesTests : WorkflowTestBase
{
    [Test]
    public async Task PreviewSyncRuleDeletionAsync_AddOnRuleRecall_ReportsTheAttributeItWroteAndAgreesWithTheRunAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();
        var before = Snapshot();

        var deltas = await PreviewAsync(arrangement.AddOnRule.Id, keep: false);

        var recalled = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas, Has.Count.EqualTo(1), "one account, one delta");
            Assert.That(recalled.Single().OldValue, Is.EqualTo("AD Manager Attributes"), "the rule's name, as the outbound preview states it");
            Assert.That(recalled.Single().NewValue, Is.EqualTo("EmployeeId"));
            Assert.That(recalled.Single().ConnectedSystemObjectId, Is.EqualTo(AdAccount(arrangement).Id));
            Assert.That(recalled.Single().ConnectedSystemId, Is.EqualTo(arrangement.Ad.Id));
            Assert.That(Snapshot(), Is.EqualTo(before), "the preview changes nothing");
        }

        // The real deletion, on the same fixture.
        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.AddOnRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync());
        await Jim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(DbContext.DeleteSyncRuleWorkerTasks.Single());
        var runCleared = AdPendingExports(arrangement).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Attribute?.Name).ToList();
        Assert.That(runCleared, Is.EqualTo(new[] { "EmployeeId" }), "the run cleared exactly what the preview named");
    }

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_AttributeAnotherCoveringRuleStillWrites_IsKeptAndAgreesWithTheRunAsync()
    {
        // The add-on also writes DisplayName, which "AD Base Accounts" writes too, so deleting the add-on leaves DisplayName
        // alone and clears only EmployeeId.
        var arrangement = await ArrangeAsync(addOnAlsoWritesDisplayName: true);
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        HoldAdValue(arrangement, "DisplayName", "Jane Smith");
        DetachEntitiesTheSynchronisationModified();

        var deltas = await PreviewAsync(arrangement.AddOnRule.Id, keep: false);

        Assert.That(deltas.Single().NewValue, Is.EqualTo("EmployeeId"), "DisplayName stays: another covering rule still writes it");

        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.AddOnRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync());
        await Jim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(DbContext.DeleteSyncRuleWorkerTasks.Single());
        var runCleared = AdPendingExports(arrangement).SelectMany(pe => pe.AttributeValueChanges).Select(c => c.Attribute?.Name).Distinct().ToList();
        Assert.That(runCleared, Is.EqualTo(new[] { "EmployeeId" }));
    }

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_AddOnRuleKeep_ReportsNothingAndTheRunLeavesTheAccountAsync()
    {
        var arrangement = await ArrangeAsync();
        await ProvisionAndConfirmAsync(arrangement);
        HoldAdValue(arrangement, "EmployeeId", "EMP001");
        DetachEntitiesTheSynchronisationModified();

        var deltas = await PreviewAsync(arrangement.AddOnRule.Id, keep: true);

        Assert.That(deltas, Is.Empty, "keeping the values leaves the account as it is, and nothing is queued for the rule");

        var rule = await Jim.ConnectedSystems.GetSyncRuleAsync(arrangement.AddOnRule.Id) ?? throw new InvalidOperationException("arrange: the rule loads");
        await Jim.ConnectedSystems.DeleteSyncRuleAsync(rule, await AdministratorAsync(), recallContributedValues: false);
        Assert.That(AdPendingExports(arrangement), Is.Empty);
    }

    [Test]
    public async Task PreviewSyncRuleDeletionAsync_RuleDoesNotExist_ThrowsAsync()
    {
        Assert.That(async () => await PreviewAsync(987_654, keep: false), Throws.InstanceOf<InvalidDataException>());
        await Task.CompletedTask;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------------------------------------------------

    private async Task<List<PreviewDelta>> PreviewAsync(int syncRuleId, bool keep)
    {
        var deltas = new List<PreviewDelta>();
        await foreach (var delta in Jim.ConnectedSystems.PreviewSyncRuleDeletionAsync(syncRuleId, keep))
            deltas.Add(delta);
        return deltas;
    }

    private string Snapshot() =>
        string.Join("\n",
            SyncRepo.ConnectedSystemObjects.Values.OrderBy(c => c.Id).Select(c => $"{c.Id}|{c.Status}|{c.MetaverseObjectId}|" +
                string.Join(";", c.AttributeValues.OrderBy(v => v.AttributeId).Select(v => $"{v.AttributeId}={v.StringValue}"))),
            string.Join("\n", SyncRepo.PendingExports.Values.OrderBy(pe => pe.Id).Select(pe => $"{pe.Id}|{pe.AttributeValueChanges.Count}")),
            string.Join("\n", SyncRepo.SyncRules.Values.OrderBy(r => r.Id).Select(r => $"{r.Id}|{r.Enabled}")),
            string.Join("\n", SyncRepo.ExportRuleCoverages.Select(c => $"{c.ConnectedSystemObjectId}|{c.SyncRuleId}")));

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

    private sealed record Arrangement(ConnectedSystem Hr, ConnectedSystemObject JaneHrObject, ConnectedSystem Ad, SyncRule BaseRule, SyncRule AddOnRule);

    /// <summary>
    /// HR projects Jane. Both AD rules cover everyone. "AD Base Accounts" provisions and writes DisplayName; "AD Manager
    /// Attributes" writes EmployeeId (and DisplayName too, from EmployeeId, when <paramref name="addOnAlsoWritesDisplayName"/>).
    /// </summary>
    private async Task<Arrangement> ArrangeAsync(bool addOnAlsoWritesDisplayName = false)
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
        var adType = await CreateCsoTypeAsync(ad.Id, "user");
        var baseRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Base Accounts");
        AddExportFlow(baseRule, adType, "DisplayName", mvDisplayName);
        var addOnRule = await CreateExportSyncRuleAsync(ad.Id, adType, mvType, "AD Manager Attributes", enableProvisioning: false);
        AddExportFlow(addOnRule, adType, "EmployeeId", mvEmployeeId);
        if (addOnAlsoWritesDisplayName)
            AddExportFlow(addOnRule, adType, "DisplayName", mvEmployeeId);
        // A rule created since the coverage record began sends everything when it starts covering an account (#2826).
        baseRule.CoverageRecordedAt = DateTime.UtcNow;
        addOnRule.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        return new Arrangement(hr, jane, ad, baseRule, addOnRule);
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
