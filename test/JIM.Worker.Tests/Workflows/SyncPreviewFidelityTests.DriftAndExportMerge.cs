// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// A run that has already staged a drift correction for an account, and whose export evaluation then merges further changes into
/// that Pending Export, records those changes as an Export queued outcome beside the Drift Correction (#3227); one that only
/// restates the correction records nothing. Sync Preview proposes the same.
/// </summary>
public partial class SyncPreviewFidelityTests
{
    [Test]
    public async Task PreviewSyncForCsoAsync_ExportEvaluationAddsAChangeToTheDriftCorrectionsPendingExport_RunAndPreviewRecordTheAddedChangeAsync()
    {
        // The enforcing rule's DisplayName has drifted (one drift correction). A second rule, not enforcing state, starting to cover the account sends
        // the display name to its Employee ID (a change the correction does not carry). One Pending Export carries both.
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: true,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                var mvDisplayName = mvType.Attributes.First(a => a.Name == Constants.BuiltInAttributes.DisplayName);
                var adExport = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Export", enableProvisioning: false);
                adExport.CoverageRecordedAt = DateTime.UtcNow;
                FlowToAttribute(adExport, directoryType.Attributes.First(a => a.Name == "DisplayName"), mvDisplayName);
                var adExtra = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Extra", enableProvisioning: false);
                adExtra.CoverageRecordedAt = DateTime.UtcNow;
                adExtra.EnforceState = false;
                FlowToAttribute(adExtra, directoryType.Attributes.First(a => a.Name == "EmployeeId"), mvDisplayName);
                await DbContext.SaveChangesAsync();
            });

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        var real = Flatten(realTree).ToList();
        var staged = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id).ToList();
        var drift = real.Single(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection);
        var queued = real.Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(drift.DetailCount, Is.EqualTo(1), "arrange: one drifted attribute is corrected");
            Assert.That(staged, Has.Count.EqualTo(1), "one Pending Export for the account");
            Assert.That(staged.Single().AttributeValueChanges.Select(c => c.Attribute?.Name), Is.EquivalentTo(new[] { "DisplayName", "EmployeeId" }),
                "carrying the correction and the change export evaluation merged into it");
            Assert.That(queued, Has.Count.EqualTo(1), "the change merged into the correction's Pending Export is recorded as queued");
            Assert.That(queued.Single().StagedChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(queued.Single().DetailCount, Is.EqualTo(1), "counting only what the correction did not carry");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)), "the preview proposes the real run's tree");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_ExportEvaluationOnlyRestatesTheDriftCorrection_RunAndPreviewRecordNoExportQueuedAsync()
    {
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
            Assert.That(Flatten(realTree).Select(n => n.OutcomeType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection), "arrange: the run corrects the drift");
            Assert.That(Flatten(realTree).Select(n => n.OutcomeType), Has.No.Member(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated),
                "a merge that only restates the correction queues nothing new");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_TwoRulesWriteDifferentAttributesOfOneAccountAndNothingDrifts_RunAndPreviewRecordOneExportQueuedWithBothAsync()
    {
        // The second rule merges into the Pending Export the first staged in this same evaluation, which is reported in full once.
        var (target, targetCso) = await ArrangeAccountWithAddOnRulesAsync(enforcingFirstRule: false, addOnRuleCount: 1);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        var queued = Flatten(realTree).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Flatten(realTree).Select(n => n.OutcomeType), Has.No.Member(ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection), "arrange: nothing drifts");
            Assert.That(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id).SelectMany(pe => pe.AttributeValueChanges)
                .Select(c => c.Attribute?.Name), Is.EquivalentTo(new[] { "DisplayName", "Mail" }), "arrange: one Pending Export carries both rules' changes");
            Assert.That(queued, Has.Count.EqualTo(1), "one Export queued outcome for the account");
            Assert.That(queued.Single().DetailCount, Is.EqualTo(2), "counting both rules' changes");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_DriftCorrectionAndTwoFurtherRulesEachAddingAnAttribute_RunAndPreviewRecordOneExportQueuedCountingBothAsync()
    {
        // The first further rule merges into the correction's Pending Export; the second finds it already merged into once.
        var (target, targetCso) = await ArrangeAccountWithAddOnRulesAsync(enforcingFirstRule: true, addOnRuleCount: 2);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        var queued = Flatten(realTree).Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Flatten(realTree).Single(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection).DetailCount, Is.EqualTo(1), "arrange: DisplayName drifts");
            Assert.That(SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id).SelectMany(pe => pe.AttributeValueChanges)
                .Select(c => c.Attribute?.Name), Is.EquivalentTo(new[] { "DisplayName", "Mail", "Title" }), "arrange: one Pending Export carries all three");
            Assert.That(queued, Has.Count.EqualTo(1), "one Export queued outcome, grouped by Pending Export");
            Assert.That(queued.Single().DetailCount, Is.EqualTo(2), "counting what the two rules added to the correction");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_AddOnRuleRecallsItsValuesWhileADriftCorrectionIsStaged_RunAndPreviewRecordTheDriftTheRecallAndTheClearsAsync()
    {
        // The directory account's own Title flows into the Metaverse Type, moving it out of the add-on rule's scope. The enforcing rule
        // corrects the drifted DisplayName, and the add-on rule, set to Recall, clears its EmployeeId into the same Pending Export.
        var (target, targetCso, addOn) = await ArrangeAddOnRuleRecallingWhileTheAccountDriftsAsync();

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        var real = Flatten(realTree).ToList();
        var exportQueued = real.Where(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated).ToList();
        var staged = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(real.Select(n => n.OutcomeType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection), "arrange: the run corrects the drift");
            Assert.That(real.Select(n => n.OutcomeType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled), "arrange: and recalls the add-on rule's values");
            Assert.That(staged, Has.Count.EqualTo(1), "one Pending Export for the account");
            Assert.That(staged.Single().AttributeValueChanges.Select(c => c.Attribute?.Name), Is.EquivalentTo(new[] { "DisplayName", "EmployeeId" }), "carrying the correction and the clear");
            Assert.That(staged.Single().AttributeValueChanges.Single(c => c.SyncRuleId == addOn.Id).StringValue, Is.Null, "the add-on rule's change is a clear");
            Assert.That(exportQueued, Has.Count.EqualTo(1), "the clears are recorded as queued");
            Assert.That(exportQueued.Single().DetailCount, Is.EqualTo(1), "counting the clears");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)), "the preview proposes the real run's tree");
        }
    }

    [Test]
    public async Task FullSync_DriftCorrectionAndFullSendBothFlowAMergedClassesAttribute_PendingExportAddsTheClassOnceAsync()
    {
        // Scenario 019's join: the account first joins in the synchronisation that also finds its merged auxiliary class's attribute
        // drifted, so the correction adds the class with the value; the enforcing rule, starting to cover the account, sends the same
        // value and the same class add. Merged with the class add twice, the modify was refused ("objectClass: value #0 provided more
        // than once"), and the connector's fallback in parts then sent the class apart from the attribute its MUST requires.
        ConnectedSystemObjectTypeAttribute? objectClass = null;
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: true,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                objectClass = new ConnectedSystemObjectTypeAttribute
                {
                    Name = "objectClass", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.MultiValued, Selected = true,
                    ConnectedSystemObjectType = directoryType
                };
                var badgeNumber = new ConnectedSystemObjectTypeAttribute
                {
                    Name = "BadgeNumber", Type = AttributeDataType.Text, Selected = true, ClassName = "badgeHolder", Required = true,
                    ConnectedSystemObjectType = directoryType
                };
                directoryType.Attributes.Add(objectClass);
                directoryType.Attributes.Add(badgeNumber);
                var badgeHolder = await CreateCsoTypeAsync(directoryType.ConnectedSystemId, "badgeHolder", []);
                badgeHolder.Selected = false;
                directoryType.Tags.Add(new ConnectedSystemObjectTypeTag { Key = ObjectTypeTags.Keys.ClassMembershipAttribute, Value = "objectClass" });
                directoryType.Extensions.Add(new ConnectedSystemObjectTypeExtension
                {
                    BaseObjectTypeId = directoryType.Id,
                    ExtensionObjectTypeId = badgeHolder.Id,
                    ExtensionObjectType = badgeHolder
                });
                await DbContext.SaveChangesAsync();

                var adExport = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Export", enableProvisioning: false);
                adExport.CoverageRecordedAt = DateTime.UtcNow;
                FlowToAttribute(adExport, badgeNumber, mvType.Attributes.First(a => a.Name == "EmployeeId"));
                await DbContext.SaveChangesAsync();
            });

        // The account carries its structural class and no badge yet.
        var account = SyncRepo.ConnectedSystemObjects[targetCso.Id];
        account.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), ConnectedSystemObject = account, Attribute = objectClass!, AttributeId = objectClass!.Id, StringValue = "user"
        });

        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var real = Flatten(MapRealOutcomeTree(activity)).ToList();
        var staged = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id).ToList();
        var classChanges = staged.SelectMany(pe => pe.AttributeValueChanges).Where(c => c.AttributeId == objectClass.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(real.Select(n => n.OutcomeType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection),
                "arrange: the run corrects the badge the account lacks");
            Assert.That(staged, Has.Count.EqualTo(1), "one Pending Export for the account");
            Assert.That(classChanges.Select(c => (c.ChangeType, c.StringValue)),
                Is.EqualTo(new[] { (PendingExportAttributeChangeType.Add, (string?)"badgeHolder") }),
                "the class the badge obliges is added once, however many of the run's stagings obliged it");
            Assert.That(staged.Single().AttributeValueChanges.Count(c => c.AttributeId != objectClass.Id), Is.EqualTo(1),
                "with the badge itself, once");
        }
    }

    /// <summary>
    /// A directory account, already joined to its Metaverse Object, that holds a drifted display name (an enforcing rule corrects it) and the
    /// Employee ID an add-on rule, set to Recall its values, wrote. Synchronising it flows its Title into the Metaverse Type, which
    /// moves the Metaverse Object out of that add-on rule's scope.
    /// </summary>
    private async Task<(ConnectedSystem Target, ConnectedSystemObject TargetCso, SyncRule AddOn)> ArrangeAddOnRuleRecallingWhileTheAccountDriftsAsync()
    {
        SyncRule? addOn = null;
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: true,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                var mvDisplayName = mvType.Attributes.First(a => a.Name == Constants.BuiltInAttributes.DisplayName);
                var mvEmployeeId = mvType.Attributes.First(a => a.Name == "EmployeeId");
                var mvType2 = mvType.Attributes.First(a => a.Name == "Type");
                var title = new ConnectedSystemObjectTypeAttribute { Name = "Title", Type = AttributeDataType.Text, Selected = true, ConnectedSystemObjectType = directoryType };
                directoryType.Attributes.Add(title);
                await DbContext.SaveChangesAsync();

                var typeImport = await CreateImportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Type Import", enableProjection: false);
                typeImport.AttributeFlowRules.Add(new SyncRuleMapping
                {
                    SyncRule = typeImport, TargetMetaverseAttribute = mvType2, TargetMetaverseAttributeId = mvType2.Id,
                    Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = title, ConnectedSystemAttributeId = title.Id } }
                });

                var enforcing = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Export", enableProvisioning: false);
                enforcing.CoverageRecordedAt = DateTime.UtcNow;
                FlowToAttribute(enforcing, directoryType.Attributes.First(a => a.Name == "DisplayName"), mvDisplayName);

                addOn = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Add-on", enableProvisioning: false);
                addOn.CoverageRecordedAt = DateTime.UtcNow;
                addOn.EnforceState = false;
                addOn.OutboundOutOfScopeAction = OutboundOutOfScopeAction.RecallValues;
                FlowToAttribute(addOn, directoryType.Attributes.First(a => a.Name == "EmployeeId"), mvEmployeeId);
                addOn.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria
                    {
                        MetaverseAttribute = mvType2, MetaverseAttributeId = mvType2.Id,
                        ComparisonType = SearchComparisonType.Equals, StringValue = "Employee", CaseSensitive = true
                    }]
                });
                await DbContext.SaveChangesAsync();
            });

        // The Metaverse Object is an Employee until the account's Title says otherwise, and the add-on rule is recorded as covering the account.
        var mvo = SyncRepo.MetaverseObjects.Values.Single();
        var typeAttribute = mvo.Type.Attributes.First(a => a.Name == "Type");
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = typeAttribute, AttributeId = typeAttribute.Id, StringValue = "Employee"
        });
        var account = SyncRepo.ConnectedSystemObjects[targetCso.Id];
        account.MetaverseObject = mvo;
        account.MetaverseObjectId = mvo.Id;
        account.JoinType = ConnectedSystemObjectJoinType.Joined;
        account.DateJoined = DateTime.UtcNow;
        mvo.ConnectedSystemObjects.Add(account);
        var titleAttribute = account.Type.Attributes.First(a => a.Name == "Title");
        account.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), ConnectedSystemObject = account, Attribute = titleAttribute, AttributeId = titleAttribute.Id, StringValue = "Contractor"
        });
        await SyncRepo.AddExportRuleCoveragesAsync([new ExportRuleCoverage { ConnectedSystemObjectId = account.Id, SyncRuleId = addOn!.Id, Recorded = DateTime.UtcNow }]);
        return (target, targetCso, addOn!);
    }

    /// <summary>
    /// A directory account joined by its type's rule, with an enforcing rule writing its display name and
    /// <paramref name="addOnRuleCount"/> further rules (not enforcing state) writing its Mail (from the display name) and, for a
    /// second, its Title (from the Employee ID). With <paramref name="enforcingFirstRule"/> false nothing is drift.
    /// </summary>
    private async Task<(ConnectedSystem Target, ConnectedSystemObject TargetCso)> ArrangeAccountWithAddOnRulesAsync(bool enforcingFirstRule, int addOnRuleCount)
    {
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: true,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                var mvDisplayName = mvType.Attributes.First(a => a.Name == Constants.BuiltInAttributes.DisplayName);
                var mvEmployeeId = mvType.Attributes.First(a => a.Name == "EmployeeId");
                directoryType.Attributes.Add(new ConnectedSystemObjectTypeAttribute { Name = "Mail", Type = AttributeDataType.Text, Selected = true, ConnectedSystemObjectType = directoryType });
                directoryType.Attributes.Add(new ConnectedSystemObjectTypeAttribute { Name = "Title", Type = AttributeDataType.Text, Selected = true, ConnectedSystemObjectType = directoryType });
                await DbContext.SaveChangesAsync();

                var first = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Export", enableProvisioning: false);
                first.CoverageRecordedAt = DateTime.UtcNow;
                first.EnforceState = enforcingFirstRule;
                FlowToAttribute(first, directoryType.Attributes.First(a => a.Name == "DisplayName"), mvDisplayName);

                var mail = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Mail", enableProvisioning: false);
                mail.CoverageRecordedAt = DateTime.UtcNow;
                mail.EnforceState = false;
                FlowToAttribute(mail, directoryType.Attributes.First(a => a.Name == "Mail"), mvDisplayName);

                if (addOnRuleCount > 1)
                {
                    var title = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Title", enableProvisioning: false);
                    title.CoverageRecordedAt = DateTime.UtcNow;
                    title.EnforceState = false;
                    FlowToAttribute(title, directoryType.Attributes.First(a => a.Name == "Title"), mvEmployeeId);
                }

                await DbContext.SaveChangesAsync();
            });
        return (target, targetCso);
    }
}
