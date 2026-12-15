// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Worker.Tests.Support;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// An export Synchronisation Rule set to Disconnect cannot end a join an enabled import rule made and still holds (#3170). The
/// run keeps the join, stages nothing and records an Export Join Kept outcome; the preview of the same synchronisation must
/// propose the same tree, and must propose nothing for the kept account.
/// </summary>
public partial class SyncPreviewFidelityTests
{
    private async Task ForgetCoverageAsync(int syncRuleId) =>
        await SyncRepo.DeleteExportRuleCoveragesAsync([.. SyncRepo.ExportRuleCoverages
            .Where(c => c.SyncRuleId == syncRuleId)
            .Select(c => (c.ConnectedSystemObjectId, c.SyncRuleId))]);

    [Test]
    public async Task PreviewSyncForCsoAsync_ExportRuleLeavingScopeWhileAnImportRuleHoldsTheJoin_TreeMatchesTheRealSyncOutcomeTreeAsync()
    {
        var ctx = await SetUpExportScopeExitOfAnImportJoinedAccountAsync();

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.SourceObject.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(ctx.Source));

        var realKept = Flatten(MapRealOutcomeTree(activity)).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept).ToList();
        var previewed = Flatten(preview.OutcomeTree).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(realKept, Has.Count.EqualTo(1), "arrange: the run keeps the join the import rule holds");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))),
                "the preview's tree records the kept join where the run records it");
            Assert.That(previewed, Has.Count.EqualTo(1), "the kept join is proposed once");
            Assert.That(previewed.SingleOrDefault()?.SyncRuleId, Is.EqualTo(realKept.SingleOrDefault()?.SyncRuleId), "naming the export rule, as the run does");
            Assert.That(previewed.SingleOrDefault()?.SyncRuleName, Is.EqualTo(realKept.SingleOrDefault()?.SyncRuleName));
            Assert.That(previewed.SingleOrDefault()?.TargetEntityId, Is.EqualTo(realKept.SingleOrDefault()?.TargetEntityId), "for the same account");
            Assert.That(previewed.SingleOrDefault()?.TargetEntityDescription, Is.EqualTo(realKept.SingleOrDefault()?.TargetEntityDescription));
            Assert.That(previewed.SingleOrDefault()?.DetailMessage, Is.EqualTo(realKept.SingleOrDefault()?.DetailMessage), "with the run's explanation");
            Assert.That(preview.Outbound.ProposedExports.Where(pe => pe.ConnectedSystemId == ctx.Target.Id), Is.Empty,
                "nothing is proposed for a kept join");
            Assert.That(Flatten(preview.OutcomeTree).Select(n => n.OutcomeType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected), "and the account is not disconnected");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_ExportRuleLeavingScopeWhileAnImportRuleHoldsTheJoinAndAChangeIsQueued_TreeMatchesTheRealSyncAndWritesNothingAsync()
    {
        var ctx = await SetUpExportScopeExitOfAnImportJoinedAccountAsync();
        var account = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Target.Id);
        var displayName = account.Type.Attributes.First(a => a.Name == "DisplayName");
        var queued = new PendingExport
        {
            Id = Guid.NewGuid(), ConnectedSystemId = ctx.Target.Id, ConnectedSystemObjectId = account.Id, ConnectedSystemObject = account,
            ChangeType = PendingExportChangeType.Update, Status = PendingExportStatus.Pending, SourceMetaverseObjectId = account.MetaverseObjectId
        };
        queued.AttributeValueChanges.Add(new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(), PendingExportId = queued.Id, Attribute = displayName, AttributeId = displayName.Id, StringValue = "Queued value",
            ChangeType = PendingExportAttributeChangeType.Update, SyncRuleId = ctx.TargetExportRule.Id, Status = PendingExportAttributeChangeStatus.Pending
        });
        SyncRepo.SeedPendingExport(queued);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.SourceObject.Id);
        var stillQueuedAfterPreview = SyncRepo.PendingExports.ContainsKey(queued.Id) && queued.AttributeValueChanges.Count == 1;
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(ctx.Source));

        var previewed = Flatten(preview.OutcomeTree).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stillQueuedAfterPreview, Is.True, "a preview withdraws nothing");
            Assert.That(previewed, Has.Count.EqualTo(1), "the preview proposes the withdrawal");
            Assert.That(previewed.SingleOrDefault()?.DetailCount, Is.EqualTo(1));
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))), "and the tree is the real run's");
            Assert.That(SyncRepo.PendingExports.ContainsKey(queued.Id), Is.False, "the real run withdrew it");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_ExportRuleLeavingScopeWhileTheImportRuleIsDisabled_TreeMatchesTheRealSyncOutcomeTreeAsync()
    {
        var ctx = await SetUpExportScopeExitOfAnImportJoinedAccountAsync();
        ctx.TargetImportRule.Enabled = false;

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.SourceObject.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(ctx.Source));

        var describedReal = DescribeTree(MapRealOutcomeTree(activity));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(describedReal, Does.Contain("TargetDisconnected"), "arrange: no enabled import rule holds the join, so the run disconnects it");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(describedReal));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_ExportRuleThatNeverCoveredTheAccount_LeavesItAloneAndSaysSoWithoutChangingTheTreeAsync()
    {
        var ctx = await SetUpExportScopeExitOfAnImportJoinedAccountAsync();
        await ForgetCoverageAsync(ctx.TargetExportRule.Id);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.SourceObject.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(ctx.Source));

        var note = preview.Notices.SingleOrDefault(n => n.Code == SyncPreviewMessageCode.ExportRuleNeverCovered);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(note, Is.Not.Null, "the preview says the rule left the account alone");
            Assert.That(note?.SyncRuleId, Is.EqualTo(ctx.TargetExportRule.Id));
            Assert.That(note?.ConnectedSystemId, Is.EqualTo(ctx.Target.Id));
            Assert.That(preview.Warnings.Select(w => w.Code), Does.Not.Contain(SyncPreviewMessageCode.ExportRuleNeverCovered), "informational, not a warning");
            Assert.That(preview.Errors, Is.Empty);
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))),
                "no outcome node: the run records none for an account the rule never covered");
            Assert.That(Flatten(MapRealOutcomeTree(activity)).Select(n => n.OutcomeType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept), "arrange: and the run left it alone");
        }
    }

    [Test]
    public async Task PreviewFullSyncAsync_ExportRuleThatNeverCoveredTheAccount_DoesNotMoveTheObjectIntoAProblemCategoryAsync()
    {
        var ctx = await SetUpExportScopeExitOfAnImportJoinedAccountAsync();

        var withCoverage = await Jim.SyncPreview.PreviewFullSyncAsync(ctx.Source.Id);
        await ForgetCoverageAsync(ctx.TargetExportRule.Id);
        var withoutCoverage = await Jim.SyncPreview.PreviewFullSyncAsync(ctx.Source.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withoutCoverage.Counts.BlockedByErrors, Is.EqualTo(withCoverage.Counts.BlockedByErrors));
            Assert.That(withoutCoverage.Counts.OutOfScope, Is.EqualTo(withCoverage.Counts.OutOfScope));
            Assert.That(withoutCoverage.Counts.AttributeFlow, Is.EqualTo(withCoverage.Counts.AttributeFlow));
            Assert.That(withoutCoverage.Counts.ObjectsToDelete, Is.EqualTo(withCoverage.Counts.ObjectsToDelete));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_ExportRuleWhoseCoverageIsNotRecorded_WarnsThatThePreviewMayLeaveOutADeprovisioningAsync()
    {
        var ctx = await SetUpExportScopeExitOfAnImportJoinedAccountAsync();
        await ForgetCoverageAsync(ctx.TargetExportRule.Id);
        ctx.TargetExportRule.CoverageRecordedAt = null;

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.SourceObject.Id);

        var warning = preview.Warnings.SingleOrDefault(w => w.Code == SyncPreviewMessageCode.ExportRuleCoverageNotRecorded);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning, Is.Not.Null);
            Assert.That(warning?.SyncRuleId, Is.EqualTo(ctx.TargetExportRule.Id));
            Assert.That(preview.Notices.Select(n => n.Code), Does.Not.Contain(SyncPreviewMessageCode.ExportRuleNeverCovered),
                "not also reported as never covered: JIM does not know yet");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_ExportRuleThatCoveredTheAccountAndNowDisconnectsIt_SaysSinceWhenItCoveredItAsync()
    {
        var ctx = await SetUpExportScopeExitOfAnImportJoinedAccountAsync();
        ctx.TargetImportRule.Enabled = false;

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.SourceObject.Id);

        var recorded = SyncRepo.ExportRuleCoverages.Single(c => c.SyncRuleId == ctx.TargetExportRule.Id).Recorded;
        var note = preview.Notices.SingleOrDefault(n => n.Code == SyncPreviewMessageCode.ExportRuleCoveredSince);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(note, Is.Not.Null);
            Assert.That(note?.SyncRuleId, Is.EqualTo(ctx.TargetExportRule.Id));
            Assert.That(note?.LocalisedDetail?.Arguments.Any(a => a.Utc == recorded), Is.True, "carrying the date the coverage was first recorded");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_DeleteAlreadySentForTheCoveredAccount_SaysNothingAboutCoverageBecauseNothingMoreIsDoneAsync()
    {
        var ctx = await SetUpExportScopeExitOfAnImportJoinedAccountAsync();
        ctx.TargetImportRule.Enabled = false;
        var account = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == ctx.Target.Id);
        SyncRepo.SeedPendingExport(new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = ctx.Target.Id,
            ConnectedSystemObjectId = account.Id,
            SourceMetaverseObjectId = account.MetaverseObjectId,
            ChangeType = PendingExportChangeType.Delete,
            Status = PendingExportStatus.Exported
        });

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(ctx.Source.Id, ctx.SourceObject.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Flatten(preview.OutcomeTree).Select(n => n.OutcomeType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected),
                "arrange: the Delete sent under an earlier action finishes the deprovisioning, so nothing more would be done");
            Assert.That(preview.Notices.Select(n => n.Code), Does.Not.Contain(SyncPreviewMessageCode.ExportRuleCoveredSince),
                "a note saying the Deprovisioning Action applies belongs beside an outcome, never on its own");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_ExportRuleThatManagesTheAccountAndNowDisconnectsIt_SaysSinceWhenItWasJoinedAsync()
    {
        var sourceSystem = await CreateConnectedSystemAsync("HR Source");
        var sourceType = await CreateCsoTypeAsync(sourceSystem.Id, "User");
        var targetSystem = await CreateConnectedSystemAsync("AD Target");
        var targetType = await CreateCsoTypeAsync(targetSystem.Id, "user");
        var mvType = await CreateMvObjectTypeAsync("Person");
        mvType.Attributes.First(a => a.Name == "DisplayName").Name = Constants.BuiltInAttributes.DisplayName;
        await DbContext.SaveChangesAsync();
        var mvDisplayNameAttr = mvType.Attributes.First(a => a.Name == Constants.BuiltInAttributes.DisplayName);
        await CreateImportSyncRuleWithDisplayNameFlowAsync(sourceSystem, sourceType, mvType);
        var exportRule = await CreateExportSyncRuleAsync(targetSystem.Id, targetType, mvType, "AD Export", deprovisionAction: OutboundDeprovisionAction.Disconnect);
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria
            {
                MetaverseAttribute = mvDisplayNameAttr, MetaverseAttributeId = mvDisplayNameAttr.Id,
                ComparisonType = SearchComparisonType.NotEquals, StringValue = "Leaver", CaseSensitive = true
            }]
        });
        await DbContext.SaveChangesAsync();
        var cso = await CreateCsoAsync(sourceSystem.Id, sourceType, "John Smith", "EMP001");
        await RunFullSyncAsync(sourceSystem);
        cso = await ReloadEntityAsync(cso);
        var targetCso = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.MetaverseObjectId == cso.MetaverseObjectId && c.Id != cso.Id);
        targetCso.Status = ConnectedSystemObjectStatus.Normal;
        SyncRepo.ClearAllPendingExports();
        cso.AttributeValues.Single(av => av.Attribute?.Name == "DisplayName").StringValue = "Leaver";
        cso.LastUpdated = DateTime.UtcNow;

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(sourceSystem.Id, cso.Id);

        var note = preview.Notices.SingleOrDefault(n => n.Code == SyncPreviewMessageCode.ExportRuleManagedSince);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(note, Is.Not.Null, "the rule provisioned the account, so it manages it");
            Assert.That(note?.SyncRuleId, Is.EqualTo(exportRule.Id));
            Assert.That(targetCso.DateJoined, Is.Not.Null, "arrange");
            Assert.That(note?.LocalisedDetail?.Arguments.Any(a => a.Utc == targetCso.DateJoined), Is.True, "carrying the date the account was joined");
        }
    }

    /// <summary>
    /// HR projects John Smith; Active Directory's import rule joins its existing account to him on Employee ID, and its export
    /// rule (Disconnect, does not provision) takes people whose display name is not "Leaver" and has recorded covering the
    /// account. HR then changes his display name to "Leaver", taking him out of the export rule's scope.
    /// </summary>
    private async Task<ScopeExitContext> SetUpExportScopeExitOfAnImportJoinedAccountAsync()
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

        var adImport = await CreateImportSyncRuleAsync(target.Id, targetType, mvType, "AD Import", enableProjection: false);
        var adEmployeeId = targetType.Attributes.First(a => a.Name == "EmployeeId");
        adImport.ObjectMatchingRules.Add(new ObjectMatchingRule
        {
            SyncRule = adImport, SyncRuleId = adImport.Id, Order = 0, CaseSensitive = true,
            TargetMetaverseAttribute = mvEmployeeId, TargetMetaverseAttributeId = mvEmployeeId.Id,
            Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = adEmployeeId, ConnectedSystemAttributeId = adEmployeeId.Id }]
        });
        var adExport = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Export", enableProvisioning: false,
            deprovisionAction: OutboundDeprovisionAction.Disconnect);
        FlowToAttribute(adExport, targetType.Attributes.First(a => a.Name == "DisplayName"), mvDisplayName);
        adExport.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria
            {
                MetaverseAttribute = mvDisplayName, MetaverseAttributeId = mvDisplayName.Id,
                ComparisonType = SearchComparisonType.NotEquals, StringValue = "Leaver", CaseSensitive = true
            }]
        });
        adExport.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        var sourceObject = await CreateCsoAsync(source.Id, sourceType, "John Smith", "EMP001");
        var account = await CreateCsoAsync(target.Id, targetType, "John Smith", "EMP001");
        await RunFullSyncAsync(source);
        await RunFullSyncAsync(await ReloadEntityAsync(target));
        account = await ReloadEntityAsync(account);
        Assert.That(account.MetaverseObjectId, Is.Not.Null, "arrange: Active Directory's import rule joins John Smith's account");
        SyncRepo.ClearAllPendingExports();
        if (!SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == account.Id && c.SyncRuleId == adExport.Id))
            SyncRepo.RecordCoverage(adExport, account);

        sourceObject = await ReloadEntityAsync(sourceObject);
        sourceObject.AttributeValues.Single(av => av.Attribute?.Name == "DisplayName").StringValue = "Leaver";
        sourceObject.LastUpdated = DateTime.UtcNow;

        return new ScopeExitContext(source, target, sourceObject, adImport, adExport);
    }
}
