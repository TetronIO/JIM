// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// An export rule that starts covering an account sends every attribute it writes, once (#2826), and so does the rule that takes
/// an account over when the rule managing it leaves (#2822). Sync Preview must propose the same full send as the run, while
/// recording no coverage and writing nothing (#3214).
/// </summary>
public partial class SyncPreviewFidelityTests
{
    [Test]
    public async Task PreviewSyncForCsoAsync_AddOnRuleStartsCoveringAnExistingAccount_TreeMatchesTheRealSyncAndRecordsNoCoverageAsync()
    {
        var (source, sourceObject, target, addOn) = await SetUpAddOnStartingToCoverAnAccountAsync(confirmAccount: true);
        var coverageBefore = CoverageRows();

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);

        Assert.That(CoverageRows(), Is.EqualTo(coverageBefore), "a preview records no coverage");

        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.Values.Single().AttributeValueChanges.Any(c => c.SyncRuleId == addOn.Id && c.Attribute?.Name == "EmployeeId"), Is.True,
                "arrange: the run sends the add-on rule's whole mapping, which no changed value of its own prompted");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))), "the tree is the real run's");
            Assert.That(SyncRepo.ConnectedSystemObjects.Values.Count(c => c.ConnectedSystemId == target.Id), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_AddOnRuleStartsCoveringAnAccountWhoseCreateWasAttempted_TreeMatchesTheRealSyncAsync()
    {
        var (source, sourceObject, _, addOn) = await SetUpAddOnStartingToCoverAnAccountAsync(confirmAccount: false);
        var create = SyncRepo.PendingExports.Values.Single();
        create.LastAttemptedAt = DateTime.UtcNow;
        create.ErrorCount = 1;
        var changesBefore = create.AttributeValueChanges.Select(c => c.Id).ToList();

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);

        Assert.That(SyncRepo.PendingExports.Values.Single().AttributeValueChanges.Select(c => c.Id), Is.EqualTo(changesBefore), "a preview changes nothing");

        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        var queued = Flatten(MapRealOutcomeTree(activity)).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.Values.Single().Id, Is.EqualTo(create.Id), "arrange: appended behind the same Create");
            Assert.That(SyncRepo.PendingExports.Values.Single().AttributeValueChanges.Any(c => c.SyncRuleId == addOn.Id), Is.True, "arrange: with the add-on rule's full send");
            Assert.That(queued, Has.Count.EqualTo(1), "arrange: the run records one Export queued node");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))), "the tree is the real run's");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_AddOnRuleWasAlreadyRecordedAsCoveringTheAccount_NeitherTheRunNorThePreviewSendsEverythingAsync()
    {
        var (source, sourceObject, target, addOn) = await SetUpAddOnStartingToCoverAnAccountAsync(confirmAccount: true);
        var account = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == target.Id);
        await SyncRepo.AddExportRuleCoveragesAsync([new ExportRuleCoverage { ConnectedSystemObjectId = account.Id, SyncRuleId = addOn.Id, Recorded = DateTime.UtcNow }]);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.Values.SelectMany(pe => pe.AttributeValueChanges).Any(c => c.SyncRuleId == addOn.Id), Is.False,
                "arrange: the run sends nothing for the add-on rule, whose coverage was already recorded");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))), "the tree is the real run's");
        }
    }

    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    public async Task PreviewSyncForCsoAsync_ManagingRuleLeavesAndAnotherRuleTakesAnExistingAccountOver_TreeMatchesTheRealSyncAsync(OutboundOutOfScopeAction action)
    {
        var (source, sourceObject, target, creatingRule, remainingRule) = await SetUpCreatingRuleLeavingWhileItsCreateIsUnsentAsync(action);
        var account = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == target.Id);
        account.Status = ConnectedSystemObjectStatus.Normal;
        await SyncRepo.DeletePendingExportsAsync([.. SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id)]);
        var displayName = account.Type.Attributes.Single(a => a.Name == "DisplayName");
        account.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), ConnectedSystemObject = account, Attribute = displayName, AttributeId = displayName.Id, StringValue = "John Smith"
        });
        var coverageBefore = CoverageRows();

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(source.Id, sourceObject.Id);

        Assert.That(CoverageRows(), Is.EqualTo(coverageBefore), "a preview records no coverage");

        var activity = await RunFullSyncAsync(await ReloadEntityAsync(source));

        var realTree = MapRealOutcomeTree(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Flatten(realTree).Select(n => n.OutcomeType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule), "arrange: the run hands the account over");
            Assert.That(SyncRepo.PendingExports.Values.SelectMany(pe => pe.AttributeValueChanges).Any(c => c.SyncRuleId == remainingRule.Id && c.Attribute?.Name == "EmployeeId"),
                Is.True, "arrange: and the rule taking it over sends everything it writes");
            Assert.That(creatingRule.Id, Is.Not.EqualTo(remainingRule.Id));
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)), "the tree is the real run's");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_ImportRuleJoinsAnAccountAnExportRuleStartsCoveringAndCorrectsForDrift_TreeMatchesTheRealSyncAsync()
    {
        // The directory's own import rule joins the account, the export rule writing to it starts covering it and sends
        // everything, and the same value is a drift correction. The run stages the correction first and merges the full send
        // into it, so it records the Drift Correction and no Export queued outcome for the account.
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: true,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                var adExport = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Export", enableProvisioning: false);
                adExport.CoverageRecordedAt = DateTime.UtcNow;
                FlowToAttribute(adExport, directoryType.Attributes.First(a => a.Name == "DisplayName"),
                    mvType.Attributes.First(a => a.Name == Constants.BuiltInAttributes.DisplayName));
                await DbContext.SaveChangesAsync();
            });

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Flatten(realTree).Select(n => n.OutcomeType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.Joined), "arrange: the run joins the account");
            Assert.That(Flatten(realTree).Select(n => n.OutcomeType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection), "arrange: and corrects its drifted value");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)), "the tree is the real run's");
        }
    }

    private List<(Guid AccountId, int RuleId)> CoverageRows() =>
        [.. SyncRepo.ExportRuleCoverages.Select(c => (c.ConnectedSystemObjectId, c.SyncRuleId)).OrderBy(c => c.ConnectedSystemObjectId).ThenBy(c => c.SyncRuleId)];

    /// <summary>
    /// "AD Base Accounts" (provisions, writes DisplayName) manages the account throughout. The add-on rule (writes EmployeeId, which
    /// its scope does not read) comes into scope when the display name becomes "John Jones", so it starts covering the account and
    /// nothing the add-on maps changes. The returned object carries that pending change.
    /// </summary>
    private async Task<(ConnectedSystem Source, ConnectedSystemObject SourceObject, ConnectedSystem Target, SyncRule AddOn)> SetUpAddOnStartingToCoverAnAccountAsync(bool confirmAccount)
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
        var addOn = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Manager Attributes", enableProvisioning: false);
        FlowToAttribute(addOn, targetType.Attributes.First(a => a.Name == "EmployeeId"), mvEmployeeId);
        ScopeToEmployeeId(addOn, mvDisplayName, "John Jones");
        baseRule.CoverageRecordedAt = DateTime.UtcNow;
        addOn.CoverageRecordedAt = DateTime.UtcNow;
        await DbContext.SaveChangesAsync();

        var sourceObject = await CreateCsoAsync(source.Id, sourceType, "John Smith", "EMP001");
        await RunFullSyncAsync(source);
        if (confirmAccount)
        {
            var account = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == target.Id);
            account.Status = ConnectedSystemObjectStatus.Normal;
            await SyncRepo.DeletePendingExportsAsync([.. SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id)]);
        }

        sourceObject = await ReloadEntityAsync(sourceObject);
        sourceObject.AttributeValues.Single(av => av.Attribute?.Name == "DisplayName").StringValue = "John Jones";
        sourceObject.LastUpdated = DateTime.UtcNow;
        return (source, sourceObject, target, addOn);
    }
}
