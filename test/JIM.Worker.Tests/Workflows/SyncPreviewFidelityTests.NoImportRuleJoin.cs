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
/// Preview fidelity for the joins the run makes through a Connected System Object Type's own Object Matching Rules
/// (#2176). In simple matching mode the run joins an unjoined object through its type's rules even when no import
/// Synchronisation Rule applies to it, which is the usual shape of a target directory whose accounts already exist; in
/// advanced mode the type's rules are kept but never consulted. The preview must make the same decision in both.
/// </summary>
public partial class SyncPreviewFidelityTests
{
    [Test]
    public async Task PreviewSyncForCsoAsync_SimpleModeJoinWithNoImportRule_PredictsTheJoinTheRunMakesAsync()
    {
        var (target, targetCso, matchingRule) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: false);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        Assert.That(DescribeTree(realTree), Does.StartWith(nameof(ActivityRunProfileExecutionItemSyncOutcomeType.Joined)),
            "precondition: the run joins the account through its type's rule although no import rule applies");
        Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)),
            "The preview's outcome tree must have the same shape as the tree the real synchronisation recorded (PRD requirement 9)");

        var joined = preview.OutcomeTree.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preview.Inbound!.WouldJoinMetaverseObjectId, Is.EqualTo((await ReloadEntityAsync(targetCso)).MetaverseObjectId));
            Assert.That(joined.ObjectMatchingRuleId, Is.EqualTo(matchingRule.Id));
            Assert.That(joined.ObjectMatchingRuleDescriptionSnapshot, Is.EqualTo(realTree.Single().ObjectMatchingRuleDescriptionSnapshot));
            Assert.That(joined.MatchedValue, Is.EqualTo("EMP001"));
            Assert.That(preview.Warnings.Select(w => w.Code), Has.No.Member(SyncPreviewMessageCode.NoApplicableSyncRule),
                "the object is processed inbound: it joins, though nothing flows in");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_AdvancedModeWithRulesKeptOnTheType_PredictsNoJoinAsTheRunMakesNoneAsync()
    {
        // Switching to advanced mode keeps the type's rules for a later switch back, but the run no longer consults them,
        // so an import rule without rules of its own joins nothing.
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: false, importRule: true);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await ReloadEntityAsync(targetCso)).MetaverseObjectId, Is.Null, "precondition: the run makes no join");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(MapRealOutcomeTree(activity))),
                "The preview's outcome tree must have the same shape as the tree the real synchronisation recorded (PRD requirement 9)");
            Assert.That(preview.Inbound!.WouldJoinMetaverseObjectId, Is.Null, "the preview predicts no join the run does not make");
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_SimpleModeJoinWithNoImportRuleAndADriftedValue_ProposesTheCorrectionTheRunMakesAsync()
    {
        // The target directory's own shape: an existing account joins by its type's rule, nothing flows in, and an export
        // rule enforcing state corrects the display name it holds.
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: false, enforcingExport: true);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        Assert.That(DescribeTree(realTree), Does.Contain(nameof(ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection)),
            "precondition: the run corrects the drifted display name of the account it joins");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)),
                "The preview's outcome tree must have the same shape as the tree the real synchronisation recorded (PRD requirement 9)");
            Assert.That(preview.DriftCorrections.Select(c => c.CorrectedValue), Is.EqualTo(new[] { "Jane Smith" }));
        }
    }

    [Test]
    public async Task PreviewSyncForCsoAsync_JoinOfAnAccountAnExportRuleWritesTo_PredictsTheFullSendTheRunMakesAsync()
    {
        // #3170: the join contributes no attribute change, but the export rule writing to the joined account's own type
        // covers it and sends everything it writes. The account is joined only in memory in the preview, so the preview
        // must put it in front of the evaluation as the account it is, not as a missing one to provision.
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: false,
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
        var staged = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == targetCso.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(staged.SelectMany(pe => pe.AttributeValueChanges).Select(c => c.StringValue), Does.Contain("Jane Smith"),
                "precondition: the run sends the account the display name the rule writes");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)),
                "The preview's outcome tree must have the same shape as the tree the real synchronisation recorded (PRD requirement 9)");
            Assert.That(preview.OutboundDecisions!.Entries.Where(e => e.SyncRuleName == "AD Export").Select(e => e.EffectiveChangeType),
                Is.EqualTo(new PendingExportChangeType?[] { PendingExportChangeType.Update }),
                "the preview proposes the Update the run stages for the account it joins, not a Create for a missing one");
        }
    }

    [TestCase(PendingExportStatus.Pending, 1)]
    [TestCase(PendingExportStatus.Parked, 0)]
    public async Task PreviewSyncForCsoAsync_JoinInPlaceOfAnObjectWaitingForACreateNeverAccepted_PredictsTheReplacementTheRunMakesAsync(
        PendingExportStatus createStatus, int refusals)
    {
        // #3318: the person's object in the directory waits for a Create the directory never accepted (refused because the
        // account it would make is already there, or Parked). The run joins the account in its place and records the
        // replacement beneath the join; the preview must predict the join, not a refusal, and record the same.
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: false);
        var person = SyncRepo.MetaverseObjects.Values.Single();
        var waiting = await CreateCsoAsync(target.Id, targetCso.Type, "Jane Smith");
        waiting.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        waiting.JoinType = ConnectedSystemObjectJoinType.Provisioned;
        waiting.MetaverseObject = person;
        waiting.MetaverseObjectId = person.Id;
        person.ConnectedSystemObjects.Add(waiting);
        var create = new PendingExport
        {
            Id = Guid.NewGuid(), ConnectedSystemId = target.Id, ConnectedSystemObject = waiting, ConnectedSystemObjectId = waiting.Id,
            ChangeType = PendingExportChangeType.Create, Status = createStatus, ErrorCount = refusals,
            LastAttemptedAt = refusals > 0 ? DateTime.UtcNow : null
        };
        SyncRepo.SeedPendingExport(create);

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, targetCso.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = activity.RunProfileExecutionItems
            .Where(rpei => rpei.ConnectedSystemObjectId == targetCso.Id || rpei.ConnectedSystemObject?.Id == targetCso.Id)
            .SelectMany(rpei => rpei.SyncOutcomes)
            .Where(o => o.ParentSyncOutcome == null && !o.ParentSyncOutcomeId.HasValue)
            .OrderBy(o => o.Ordinal)
            .Select(SyncOutcomeNode.FromSyncOutcome)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await ReloadEntityAsync(targetCso)).MetaverseObjectId, Is.EqualTo(person.Id), "precondition: the run joins the account");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(waiting.Id), Is.False, "precondition: the run removes the waiting object");
            Assert.That(SyncRepo.PendingExports.ContainsKey(create.Id), Is.False, "precondition: and its Create");
            Assert.That(DescribeTree(realTree), Does.Contain(nameof(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled)),
                "precondition: the run records the replacement");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)),
                "The preview's outcome tree must have the same shape as the tree the real synchronisation recorded (PRD requirement 9)");
            Assert.That(preview.Inbound!.WouldJoinMetaverseObjectId, Is.EqualTo(person.Id));
            Assert.That(preview.OutcomeTree.Single().Children.Single(c => c.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled).TargetEntityDescription,
                Is.EqualTo(target.Name), "the preview names the Connected System the waiting object is removed from");
        }
    }

    /// <summary>
    /// HR projects Jane Smith with her Employee ID and display name; a directory holds an unjoined account for her,
    /// "Edited in AD", which its Object Type's own Object Matching Rule matches on Employee ID. Nothing in the directory
    /// flows in. Returns the directory, its account and the type's rule. <paramref name="configureBeforeSync"/> adds
    /// configuration while it can still be saved, before HR's synchronisation.
    /// </summary>
    private async Task<(ConnectedSystem Target, ConnectedSystemObject TargetCso, ObjectMatchingRule MatchingRule)> ArrangeDirectoryAccountMatchedByItsTypeAsync(
        bool simpleMode, bool importRule, bool enforcingExport = false,
        Func<MetaverseObjectType, ConnectedSystemObjectType, Task>? configureBeforeSync = null)
    {
        var mvType = await CreateMvObjectTypeAsync("Person");
        mvType.Attributes.First(a => a.Name == "DisplayName").Name = Constants.BuiltInAttributes.DisplayName;
        await DbContext.SaveChangesAsync();
        var mvDisplayName = mvType.Attributes.First(a => a.Name == Constants.BuiltInAttributes.DisplayName);
        var mvEmployeeId = mvType.Attributes.First(a => a.Name == "EmployeeId");

        var source = await CreateConnectedSystemAsync("HR Source");
        var sourceType = await CreateCsoTypeAsync(source.Id, "User");
        var hrImport = await CreateImportSyncRuleWithDisplayNameFlowAsync(source, sourceType, mvType);
        var hrEmployeeId = sourceType.Attributes.First(a => a.Name == "EmployeeId");
        hrImport.AttributeFlowRules.Add(new SyncRuleMapping
        {
            SyncRule = hrImport, TargetMetaverseAttribute = mvEmployeeId, TargetMetaverseAttributeId = mvEmployeeId.Id,
            Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = hrEmployeeId, ConnectedSystemAttributeId = hrEmployeeId.Id } }
        });

        var target = await CreateConnectedSystemAsync("AD Target");
        target.ObjectMatchingRuleMode = simpleMode ? ObjectMatchingRuleMode.ConnectedSystem : ObjectMatchingRuleMode.SyncRule;
        var targetType = await CreateCsoTypeAsync(target.Id, "user");
        var adEmployeeId = targetType.Attributes.First(a => a.Name == "EmployeeId");
        var matchingRule = new ObjectMatchingRule
        {
            Order = 0, CaseSensitive = true,
            ConnectedSystemObjectType = targetType, ConnectedSystemObjectTypeId = targetType.Id,
            MetaverseObjectType = mvType, MetaverseObjectTypeId = mvType.Id,
            TargetMetaverseAttribute = mvEmployeeId, TargetMetaverseAttributeId = mvEmployeeId.Id,
            Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = adEmployeeId, ConnectedSystemAttributeId = adEmployeeId.Id }]
        };
        targetType.ObjectMatchingRules.Add(matchingRule);
        if (importRule)
            await CreateImportSyncRuleAsync(target.Id, targetType, mvType, "AD Import", enableProjection: false);
        if (enforcingExport)
        {
            var adExport = await CreateExportSyncRuleAsync(target.Id, targetType, mvType, "AD Export", enableProvisioning: false);
            adExport.EnforceState = true;
            FlowToAttribute(adExport, targetType.Attributes.First(a => a.Name == "DisplayName"), mvDisplayName);
        }
        await DbContext.SaveChangesAsync();
        if (configureBeforeSync != null)
            await configureBeforeSync(mvType, targetType);

        await CreateCsoAsync(source.Id, sourceType, "Jane Smith", "EMP001");
        var targetCso = await CreateCsoAsync(target.Id, targetType, "Edited in AD", "EMP001");
        await RunFullSyncAsync(source);
        SyncRepo.ClearAllPendingExports();
        Assert.That((await ReloadEntityAsync(targetCso)).MetaverseObjectId, Is.Null, "arrange: the directory account is not joined yet");

        return (target, targetCso, matchingRule);
    }
}
