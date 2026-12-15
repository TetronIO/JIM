// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// An add-on export Synchronisation Rule stops covering an account while another rule keeps it (#3192). The run withdraws the
/// add-on rule's queued, unsent changes and records a Pending Export changes withdrawn outcome; the preview must propose the
/// same tree and must itself withdraw nothing. The same holds when the account has not been created yet and the add-on rule's
/// value is in its unsent Create (#3195).
/// </summary>
public partial class SyncPreviewFidelityTests
{
    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    public async Task PreviewSyncForCsoAsync_AddOnExportRuleStopsCoveringWithAQueuedChange_TreeMatchesTheRealSyncAndWritesNothingAsync(OutboundOutOfScopeAction action)
    {
        var (source, sourceObject, target, addOnRule, queued) = await SetUpAddOnRuleLeavingWithAQueuedChangeAsync(action);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);
        var changesAfterPreview = queued.AttributeValueChanges.Count;
        var stillThereAfterPreview = SyncRepo.PendingExports.ContainsKey(queued.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        var previewed = Flatten(preview.OutcomeTree).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        var real = Flatten(MapRealOutcomeTree(activity)).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(real, Has.Count.EqualTo(1), "arrange: the run withdraws the add-on rule's queued change");
            Assert.That(real.Single().SyncRuleId, Is.EqualTo(addOnRule.Id), "arrange: naming the rule that left");
            Assert.That(stillThereAfterPreview && changesAfterPreview == 1, Is.True, "a preview withdraws nothing");
            Assert.That(previewed, Has.Count.EqualTo(1), "the preview proposes the withdrawal once");
            Assert.That(previewed.Single().SyncRuleId, Is.EqualTo(real.Single().SyncRuleId));
            Assert.That(previewed.Single().DetailCount, Is.EqualTo(real.Single().DetailCount));
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))), "and the tree is the real run's");
            Assert.That(target.Id, Is.Not.Zero);
        }
    }

    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    public async Task PreviewSyncForCsoAsync_AddOnExportRuleStopsCoveringWhileTheAccountIsAnUnsentCreate_TreeMatchesTheRealSyncAndWritesNothingAsync(OutboundOutOfScopeAction action)
    {
        var (source, sourceObject, _, addOnRule, create) = await SetUpAddOnRuleLeavingWithAQueuedChangeAsync(action, unsentCreate: true);
        var changesBefore = create.AttributeValueChanges.Select(c => c.Id).ToList();
        Assert.That(create.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "arrange: the account's first export is an unsent Create");
        Assert.That(create.AttributeValueChanges.Count(c => c.SyncRuleId == addOnRule.Id), Is.EqualTo(1), "arrange: carrying the add-on rule's value");

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);
        var changesAfterPreview = SyncRepo.PendingExports.Values.Single().AttributeValueChanges.Select(c => c.Id).ToList();
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        var previewed = Flatten(preview.OutcomeTree).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        var real = Flatten(MapRealOutcomeTree(activity)).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(real, Has.Count.EqualTo(1), "arrange: the run withdraws the add-on rule's value from the Create");
            Assert.That(real.Single().SyncRuleId, Is.EqualTo(addOnRule.Id), "arrange: naming the rule that left");
            Assert.That(changesAfterPreview, Is.EqualTo(changesBefore), "a preview withdraws nothing");
            Assert.That(previewed, Has.Count.EqualTo(1), "the preview proposes the withdrawal once");
            Assert.That(previewed.Single().SyncRuleId, Is.EqualTo(real.Single().SyncRuleId));
            Assert.That(previewed.Single().DetailCount, Is.EqualTo(real.Single().DetailCount));
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))), "and the tree is the real run's");
        }
    }

    private async Task<(ConnectedSystem Source, ConnectedSystemObject SourceObject, ConnectedSystem Target, SyncRule AddOnRule, PendingExport Queued)>
        SetUpAddOnRuleLeavingWithAQueuedChangeAsync(OutboundOutOfScopeAction action, bool unsentCreate = false)
    {
        var source = await CreateConnectedSystemAsync("HR Source");
        var sourceType = await CreateCsoTypeAsync(source.Id, "User");
        var target = await CreateConnectedSystemAsync("AD Target");
        var targetType = await CreateCsoTypeAsync(target.Id, "user");
        var mvType = await CreateMvObjectTypeAsync("Person");
        mvType.Attributes.First(a => a.Name == "DisplayName").Name = Constants.BuiltInAttributes.DisplayName;
        await DbContext.SaveChangesAsync();
        var mvDisplayName = mvType.Attributes.First(a => a.Name == Constants.BuiltInAttributes.DisplayName);
        var mvEmployeeId = mvType.Attributes.First(a => a.Name == "EmployeeId");

        var hrImport = await CreateImportSyncRuleWithDisplayNameFlowAsync(source, sourceType, mvType);
        var hrEmployeeId = sourceType.Attributes.First(a => a.Name == "EmployeeId");
        hrImport.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = hrImport, TargetMetaverseAttribute = mvEmployeeId, TargetMetaverseAttributeId = mvEmployeeId.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = hrEmployeeId, ConnectedSystemAttributeId = hrEmployeeId.Id } }
        });

        var baseRule = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Base Accounts");
        FlowToAttribute(baseRule, targetType.Attributes.First(a => a.Name == "DisplayName"), mvDisplayName);
        var addOnRule = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Manager Attributes", enableProvisioning: false);
        FlowToAttribute(addOnRule, targetType.Attributes.First(a => a.Name == "EmployeeId"), mvEmployeeId);
        addOnRule.OutboundOutOfScopeAction = action;
        baseRule.OutboundOutOfScopeAction = action;
        addOnRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria
            {
                MetaverseAttribute = mvEmployeeId, MetaverseAttributeId = mvEmployeeId.Id,
                ComparisonType = SearchComparisonType.Equals, StringValue = "EMP001", CaseSensitive = true
            }]
        });
        baseRule.CoverageRecordedAt = DateTime.UtcNow;
        addOnRule.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        var sourceObject = await CreateCsoAsync(source.Id, sourceType, "John Smith", "EMP001");
        await RunFullSyncAsync(source);
        var account = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == target.Id);
        if (unsentCreate)
        {
            // The account is still Pending Provisioning: its Create is the queued Pending Export, as the first run left it.
            var create = SyncRepo.PendingExports.Values.Single(pe => pe.ConnectedSystemObjectId == account.Id);
            sourceObject = await ReloadEntityAsync(sourceObject);
            sourceObject.AttributeValues.Single(av => av.Attribute?.Name == "EmployeeId").StringValue = "EMP009";
            sourceObject.LastUpdated = DateTime.UtcNow;
            return (source, sourceObject, target, addOnRule, create);
        }

        account.Status = ConnectedSystemObjectStatus.Normal;
        SyncRepo.ClearAllPendingExports();

        var employeeId = account.Type.Attributes.First(a => a.Name == "EmployeeId");
        var queued = new PendingExport
        {
            Id = Guid.NewGuid(), ConnectedSystemId = target.Id, ConnectedSystemObjectId = account.Id, ConnectedSystemObject = account,
            ChangeType = PendingExportChangeType.Update, Status = PendingExportStatus.Pending, SourceMetaverseObjectId = account.MetaverseObjectId
        };
        queued.AttributeValueChanges.Add(new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(), PendingExportId = queued.Id, Attribute = employeeId, AttributeId = employeeId.Id, StringValue = "Queued value",
            ChangeType = PendingExportAttributeChangeType.Update, SyncRuleId = addOnRule.Id, Status = PendingExportAttributeChangeStatus.Pending
        });
        SyncRepo.SeedPendingExport(queued);

        sourceObject = await ReloadEntityAsync(sourceObject);
        sourceObject.AttributeValues.Single(av => av.Attribute?.Name == "EmployeeId").StringValue = "EMP009";
        sourceObject.LastUpdated = DateTime.UtcNow;

        return (source, sourceObject, target, addOnRule, queued);
    }
}
