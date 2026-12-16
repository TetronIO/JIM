// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Preview fidelity for an export rule's value recall that a join made in the same synchronisation triggers. A directory
/// account joining Jane's Metaverse Object gives her a connection to the directory's Object Type, which takes her out of
/// the scope of a badge rule that wants people with no directory account; the rule's Out-of-Scope Action then decides
/// whether the run recalls the values it wrote. The preview joins only in memory, so it must evaluate as the run does.
/// </summary>
public partial class SyncPreviewFidelityTests
{
    [TestCase(false, OutboundOutOfScopeAction.RecallValues, TestName = "PreviewSyncForCsoAsync_NoImportRuleJoinTakesTheIdentityOutOfAConnectionScopedRuleThatRecalls_TreeMatchesTheRealSyncAsync")]
    [TestCase(false, OutboundOutOfScopeAction.LeaveValues, TestName = "PreviewSyncForCsoAsync_NoImportRuleJoinTakesTheIdentityOutOfAConnectionScopedRuleThatLeaves_TreeMatchesTheRealSyncAsync")]
    [TestCase(true, OutboundOutOfScopeAction.RecallValues, TestName = "PreviewSyncForCsoAsync_ImportRuleJoinTakesTheIdentityOutOfAConnectionScopedRuleThatRecalls_TreeMatchesTheRealSyncAsync")]
    [TestCase(true, OutboundOutOfScopeAction.LeaveValues, TestName = "PreviewSyncForCsoAsync_ImportRuleJoinTakesTheIdentityOutOfAConnectionScopedRuleThatLeaves_TreeMatchesTheRealSyncAsync")]
    public async Task PreviewSyncForCsoAsync_JoinTakesTheIdentityOutOfAConnectionScopedRule_TreeMatchesTheRealSyncAsync(bool importRule, OutboundOutOfScopeAction action)
    {
        ConnectedSystem badge = null!;
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: importRule,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                badge = await CreateConnectedSystemAsync("Badge");
                var badgeType = await CreateCsoTypeAsync(badge.Id, "Holder");
                // A base rule keeps the badge provisioned throughout, so the add-on rule leaving scope is a recall, not a deprovision.
                var badgeBase = await CreateExportSyncRuleAsync(badge.Id, badgeType, mvType, "Badge Base");
                FlowToAttribute(badgeBase, badgeType.Attributes.First(a => a.Name == "DisplayName"), mvType.Attributes.First(a => a.Name == Constants.BuiltInAttributes.DisplayName));
                badgeBase.CoverageRecordedAt = DateTime.UtcNow;
                var badgeExport = await CreateExportSyncRuleAsync(badge.Id, badgeType, mvType, "Badge Export", enableProvisioning: false);
                FlowToAttribute(badgeExport, badgeType.Attributes.First(a => a.Name == "EmployeeId"), mvType.Attributes.First(a => a.Name == "EmployeeId"));
                badgeExport.OutboundOutOfScopeAction = action;
                badgeExport.CoverageRecordedAt = DateTime.UtcNow;
                badgeExport.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria { ConnectedObjectType = directoryType, ConnectedObjectTypeId = directoryType.Id, ComparisonType = SearchComparisonType.HasNoValue }]
                });
                await DbContext.SaveChangesAsync();
            });

        // The badge was provisioned while Jane had no directory account; its holder now carries the value the rule wrote.
        var holder = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == badge.Id);
        holder.Status = ConnectedSystemObjectStatus.Normal;
        var employeeId = holder.Type.Attributes.First(a => a.Name == "EmployeeId");
        holder.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), ConnectedSystemObject = holder, Attribute = employeeId, AttributeId = employeeId.Id, StringValue = "EMP001"
        });

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        var realTypes = Flatten(realTree).Select(n => n.OutcomeType).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(realTypes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.Joined), "arrange: the run joins the account");
            if (action == OutboundOutOfScopeAction.RecallValues)
                Assert.That(realTypes, Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled),
                    "arrange: the join takes Jane out of the badge rule's scope and the run recalls its values");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)),
                "The preview's outcome tree must have the same shape as the tree the real synchronisation recorded (PRD requirement 9)");
        }
    }

    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    public async Task PreviewSyncForCsoAsync_JoinTakesTheIdentityOutOfTheRuleManagingAnAccountAndAnotherRuleTakesOver_TreeMatchesTheRealSyncAsync(OutboundOutOfScopeAction action)
    {
        // The managing badge rule wants people with no directory account; the other provisioning rule always covers Jane.
        ConnectedSystem badge = null!;
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: false,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                badge = await CreateConnectedSystemAsync("Badge");
                var badgeType = await CreateCsoTypeAsync(badge.Id, "Holder");
                var managing = await CreateExportSyncRuleAsync(badge.Id, badgeType, mvType, "Badge Managing");
                FlowToAttribute(managing, badgeType.Attributes.First(a => a.Name == "DisplayName"), mvType.Attributes.First(a => a.Name == Constants.BuiltInAttributes.DisplayName));
                managing.OutboundOutOfScopeAction = action;
                managing.CoverageRecordedAt = DateTime.UtcNow;
                managing.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria { ConnectedObjectType = directoryType, ConnectedObjectTypeId = directoryType.Id, ComparisonType = SearchComparisonType.HasNoValue }]
                });
                var remaining = await CreateExportSyncRuleAsync(badge.Id, badgeType, mvType, "Badge Remaining");
                FlowToAttribute(remaining, badgeType.Attributes.First(a => a.Name == "EmployeeId"), mvType.Attributes.First(a => a.Name == "EmployeeId"));
                remaining.CoverageRecordedAt = DateTime.UtcNow;
                await DbContext.SaveChangesAsync();
            });

        var holder = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == badge.Id);
        holder.Status = ConnectedSystemObjectStatus.Normal;
        var displayName = holder.Type.Attributes.First(a => a.Name == "DisplayName");
        holder.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), ConnectedSystemObject = holder, Attribute = displayName, AttributeId = displayName.Id, StringValue = "Jane Smith"
        });

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Flatten(realTree).Select(n => n.OutcomeType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule),
                "arrange: the join takes Jane out of the managing rule's scope and the run hands the account to the other rule");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)),
                "The preview's outcome tree must have the same shape as the tree the real synchronisation recorded (PRD requirement 9)");
        }
    }
}
