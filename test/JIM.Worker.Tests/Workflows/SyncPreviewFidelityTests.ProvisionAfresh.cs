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
/// The export rule that is creating an account leaves the object's scope while the account is still an unsent Create and another
/// rule that provisions still covers the object (#3197). The run cancels the Create and provisions the account afresh from the
/// remaining rule; the preview must propose the same outcome tree, naming no hand-over, and must itself change nothing.
/// </summary>
public partial class SyncPreviewFidelityTests
{
    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    public async Task PreviewSyncForCsoAsync_CreatingExportRuleLeavesWhileItsCreateIsUnsent_TreeMatchesTheRealSyncAndWritesNothingAsync(OutboundOutOfScopeAction action)
    {
        var (source, sourceObject, target, creatingRule, remainingRule) = await SetUpCreatingRuleLeavingWhileItsCreateIsUnsentAsync(action);
        var account = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == target.Id);
        var create = SyncRepo.PendingExports.Values.Single();
        var changesBefore = create.AttributeValueChanges.Select(c => c.Id).ToList();
        Assert.That(create.ProvisioningSyncRuleId, Is.EqualTo(creatingRule.Id), "arrange: the departing rule creates the account");

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(account.Id), Is.True, "a preview deletes nothing");
            Assert.That(SyncRepo.PendingExports.Values.Single().AttributeValueChanges.Select(c => c.Id), Is.EqualTo(changesBefore), "and changes nothing");
        }

        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        var previewedTypes = Flatten(preview.OutcomeTree).Select(n => n.OutcomeType).ToList();
        var realTypes = Flatten(MapRealOutcomeTree(activity)).Select(n => n.OutcomeType).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(realTypes.Count(t => t == ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled), Is.EqualTo(1), "arrange: the run cancels the provisioning");
            Assert.That(realTypes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule), "arrange: and hands nothing over");
            Assert.That(previewedTypes.Count(t => t == ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled), Is.EqualTo(1), "the preview proposes the cancellation");
            Assert.That(previewedTypes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule), "and no hand-over");
            Assert.That(previewedTypes.Count(t => t == ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned), Is.EqualTo(1), "and the provisioning of the new account");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))), "the tree is the real run's");
            Assert.That(SyncRepo.PendingExports.Values.Single().ProvisioningSyncRuleId, Is.EqualTo(remainingRule.Id), "arrange: the run's Create is the remaining rule's");
        }
    }

    /// <summary>
    /// The creating rule leaves while its Create may already have been sent (#3209). The account is handed to the covering rule, and a
    /// departed rule set to Recall its values has them cleared behind the Create; the preview must propose the same recall the run
    /// stages, and change nothing.
    /// </summary>
    [Test]
    public async Task PreviewSyncForCsoAsync_CreatingExportRuleSetToRecallLeavesWhileItsCreateWasAttempted_ProposesTheRecallTheRealSyncStagesAndWritesNothingAsync()
    {
        var (source, sourceObject, target, creatingRule, remainingRule) = await SetUpCreatingRuleLeavingWhileItsCreateIsUnsentAsync(OutboundOutOfScopeAction.RecallValues);
        var account = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == target.Id);
        var create = SyncRepo.PendingExports.Values.Single();
        create.LastAttemptedAt = DateTime.UtcNow;
        create.ErrorCount = 1;
        var changesBefore = create.AttributeValueChanges.Select(c => c.Id).ToList();

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(account.Id), Is.True, "a preview deletes nothing");
            Assert.That(SyncRepo.PendingExports.Values.Single().AttributeValueChanges.Select(c => c.Id), Is.EqualTo(changesBefore), "and changes nothing");
        }

        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        var previewedTypes = Flatten(preview.OutcomeTree).Select(n => n.OutcomeType).ToList();
        var realTypes = Flatten(MapRealOutcomeTree(activity)).Select(n => n.OutcomeType).ToList();
        var after = SyncRepo.PendingExports.Values.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(realTypes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "arrange: the run recalls the departed rule's value");
            Assert.That(realTypes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule), "arrange: and hands the account over");
            Assert.That(after.Id, Is.EqualTo(create.Id), "arrange: behind the same Create");
            Assert.That(after.AttributeValueChanges.Where(c => c.SyncRuleId == creatingRule.Id && c.StringValue == null).Select(c => c.Attribute?.Name),
                Is.EqualTo(new[] { "DisplayName" }), "arrange: as a clear of what it wrote");
            Assert.That(previewedTypes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "the preview proposes the recall");
            Assert.That(previewedTypes, Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled));
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))),
                "the tree is the real run's, the hand-over, the recall and the covering rule's full send alike");
            Assert.That(RecallAndHandOverNodes(preview.OutcomeTree), Is.EqualTo(RecallAndHandOverNodes(MapRealOutcomeTree(activity))),
                "the preview names the hand-over and the recall as the real run does, down to the rule and the message");
            Assert.That(remainingRule.Id, Is.Not.EqualTo(creatingRule.Id));
        }
    }

    /// <summary>
    /// An add-on rule set to Recall its values stops covering an account whose Create was attempted (#3213). The clear is appended
    /// behind the Create, and the run records it as a Pending Export staged as an Update, as the preview proposes it: the whole tree
    /// is the same.
    /// </summary>
    [Test]
    public async Task PreviewSyncForCsoAsync_AddOnRuleSetToRecallStopsCoveringWhileTheCreateWasAttempted_TreeMatchesTheRealSyncAsync()
    {
        var (source, sourceObject, target) = await SetUpAddOnRuleLeavingWhileTheCreateWasAttemptedAsync();
        var create = SyncRepo.PendingExports.Values.Single();
        create.LastAttemptedAt = DateTime.UtcNow;
        create.ErrorCount = 1;
        var changesBefore = create.AttributeValueChanges.Select(c => c.Id).ToList();

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);

        Assert.That(SyncRepo.PendingExports.Values.Single().AttributeValueChanges.Select(c => c.Id), Is.EqualTo(changesBefore), "a preview changes nothing");

        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        var after = SyncRepo.PendingExports.Values.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.Id, Is.EqualTo(create.Id), "arrange: the clear is appended behind the same Create");
            Assert.That(after.AttributeValueChanges.Count(c => c.StringValue == null && c.Attribute?.Name == "EmployeeId"), Is.EqualTo(1), "arrange: as a clear of what the add-on rule wrote");
            Assert.That(Flatten(MapRealOutcomeTree(activity)).Count(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated), Is.EqualTo(1),
                "arrange: the run records the append");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))), "the tree is the real run's");
            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Count(c => c.ConnectedSystemId == target.Id), Is.EqualTo(1));
        }
    }

    private async Task<(ConnectedSystem Source, ConnectedSystemObject SourceObject, ConnectedSystem Target)> SetUpAddOnRuleLeavingWhileTheCreateWasAttemptedAsync()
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

        // The base rule provisions and manages the account; the add-on rule, in scope while EmployeeId is EMP001, adds EmployeeId and
        // is set to Recall it when the person leaves its scope.
        var baseRule = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Base Accounts");
        FlowToAttribute(baseRule, targetType.Attributes.First(a => a.Name == "DisplayName"), mvDisplayName);
        var addOnRule = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Manager Attributes", enableProvisioning: false);
        FlowToAttribute(addOnRule, targetType.Attributes.First(a => a.Name == "EmployeeId"), mvEmployeeId);
        baseRule.OutboundOutOfScopeAction = OutboundOutOfScopeAction.RecallValues;
        addOnRule.OutboundOutOfScopeAction = OutboundOutOfScopeAction.RecallValues;
        ScopeToEmployeeId(addOnRule, mvEmployeeId, "EMP001");
        baseRule.CoverageRecordedAt = DateTime.UtcNow;
        addOnRule.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        var sourceObject = await CreateCsoAsync(source.Id, sourceType, "John Smith", "EMP001");
        await RunFullSyncAsync(source);

        sourceObject = await ReloadEntityAsync(sourceObject);
        sourceObject.AttributeValues.Single(av => av.Attribute?.Name == "EmployeeId").StringValue = "EMP009";
        sourceObject.LastUpdated = DateTime.UtcNow;
        return (source, sourceObject, target);
    }

    /// <summary>
    /// A mapped attribute changes while the account's Create was attempted, and the rule also writes an attribute by an expression,
    /// which is evaluated again and restates the value the Create already carries (#3213). The run records only the change the
    /// Create did not carry, and the preview proposes the same.
    /// </summary>
    [Test]
    public async Task PreviewSyncForCsoAsync_AMappedAttributeChangesWhileTheCreateWasAttemptedAndAnExpressionRestatesItsValue_TreeMatchesTheRealSyncAsync()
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

        var exportRule = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Accounts");
        FlowToAttribute(exportRule, targetType.Attributes.First(a => a.Name == "DisplayName"), mvDisplayName);
        var adEmployeeId = targetType.Attributes.First(a => a.Name == "EmployeeId");
        exportRule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = exportRule, SyncRuleId = exportRule.Id, TargetConnectedSystemAttribute = adEmployeeId, TargetConnectedSystemAttributeId = adEmployeeId.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, Expression = "mv[\"EmployeeId\"]" } }
        });
        exportRule.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        var sourceObject = await CreateCsoAsync(source.Id, sourceType, "John Smith", "EMP001");
        await RunFullSyncAsync(source);
        var create = SyncRepo.PendingExports.Values.Single();
        create.LastAttemptedAt = DateTime.UtcNow;
        create.ErrorCount = 1;

        sourceObject = await ReloadEntityAsync(sourceObject);
        sourceObject.AttributeValues.Single(av => av.Attribute?.Name == "DisplayName").StringValue = "John Jones";
        sourceObject.LastUpdated = DateTime.UtcNow;

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        var queued = Flatten(MapRealOutcomeTree(activity)).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.Values.Single().Id, Is.EqualTo(create.Id), "arrange: the change is appended behind the same Create");
            Assert.That(queued, Has.Count.EqualTo(1), "arrange: the run records the append");
            Assert.That(queued.SingleOrDefault()?.DetailCount, Is.EqualTo(1), "arrange: counting the changed display name and not the restated EmployeeId");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))), "the tree is the real run's");
        }
    }

    // The rule and the message of the recall and hand-over nodes, which the tree's shape does not compare.
    private static List<(ActivityRunProfileExecutionItemSyncOutcomeType Type, int? SyncRuleId, string? Message)> RecallAndHandOverNodes(
        IEnumerable<SyncOutcomeNode> tree) =>
        [.. Flatten(tree)
            .Where(n => n.OutcomeType is ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled or ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule)
            .Select(n => (n.OutcomeType, n.SyncRuleId, n.DetailMessage))];

    private async Task<(ConnectedSystem Source, ConnectedSystemObject SourceObject, ConnectedSystem Target, SyncRule CreatingRule, SyncRule RemainingRule)>
        SetUpCreatingRuleLeavingWhileItsCreateIsUnsentAsync(OutboundOutOfScopeAction action)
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

        // Two rules that provision for the same system and type, with disjoint scopes: the person moves from the first to the second.
        var creatingRule = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Contractor Accounts");
        FlowToAttribute(creatingRule, targetType.Attributes.First(a => a.Name == "DisplayName"), mvDisplayName);
        var remainingRule = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Staff Accounts");
        FlowToAttribute(remainingRule, targetType.Attributes.First(a => a.Name == "EmployeeId"), mvEmployeeId);
        creatingRule.OutboundOutOfScopeAction = action;
        remainingRule.OutboundOutOfScopeAction = action;
        ScopeToEmployeeId(creatingRule, mvEmployeeId, "EMP001");
        ScopeToEmployeeId(remainingRule, mvEmployeeId, "EMP009");
        creatingRule.CoverageRecordedAt = DateTime.UtcNow;
        remainingRule.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        var sourceObject = await CreateCsoAsync(source.Id, sourceType, "John Smith", "EMP001");
        await RunFullSyncAsync(source);

        sourceObject = await ReloadEntityAsync(sourceObject);
        sourceObject.AttributeValues.Single(av => av.Attribute?.Name == "EmployeeId").StringValue = "EMP009";
        sourceObject.LastUpdated = DateTime.UtcNow;
        return (source, sourceObject, target, creatingRule, remainingRule);
    }

    private static void ScopeToEmployeeId(SyncRule rule, MetaverseAttribute attribute, string value) =>
        rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria
            {
                MetaverseAttribute = attribute, MetaverseAttributeId = attribute.Id,
                ComparisonType = SearchComparisonType.Equals, StringValue = value, CaseSensitive = true
            }]
        });
}
