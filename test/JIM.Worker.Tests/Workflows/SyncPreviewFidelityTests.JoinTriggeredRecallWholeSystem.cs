// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;
using Transition = JIM.Models.Activities.ActivityRunProfileExecutionItemSyncOutcomeType;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// Whole-system preview fidelity for an export rule's value recall that a join made in the same synchronisation
/// triggers. The single-object tests in <c>JoinTriggeredRecall.cs</c> prove one object; these prove that the Full
/// Synchronisation preview's rows and impact counts state the join, the values recalled and the export queued that the
/// real run records, including when several objects join and recall in one run (cross-object cache state).
/// </summary>
public partial class SyncPreviewFidelityTests
{
    private const string BadgeSystemName = "Badge";

    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    public async Task FullSynchronisationAdapter_JoinTakesTheIdentityOutOfAConnectionScopedRule_StatesWhatTheRunRecordsAsync(OutboundOutOfScopeAction action)
    {
        var (target, _, badge, _) = await ArrangeBadgeRecallAfterJoinAsync(action);

        var (deltas, counts, activity) = await PreviewThenRunWholeSystemAsync(target);

        var outcomes = activity.RunProfileExecutionItems.SelectMany(r => r.SyncOutcomes).Select(o => o.OutcomeType).ToList();
        if (action == OutboundOutOfScopeAction.RecallValues)
            Assert.That(outcomes, Does.Contain(Transition.ExportRuleValuesRecalled), "arrange: the run recalls the values the rule wrote");
        AssertWholeSystemStatesTheRun(deltas, counts, outcomes, badge.Id, expectedJoins: 1);
    }

    [TestCase(OutboundOutOfScopeAction.RecallValues)]
    [TestCase(OutboundOutOfScopeAction.LeaveValues)]
    public async Task FullSynchronisationAdapter_JoinTakesTheIdentityOutOfTheRuleManagingAnAccountAndAnotherRuleTakesOver_StatesWhatTheRunRecordsAsync(OutboundOutOfScopeAction action)
    {
        var (target, _, badge) = await ArrangeBadgeHandOverAfterJoinAsync(action);

        var (deltas, counts, activity) = await PreviewThenRunWholeSystemAsync(target);

        var outcomes = activity.RunProfileExecutionItems.SelectMany(r => r.SyncOutcomes).Select(o => o.OutcomeType).ToList();
        Assert.That(outcomes, Does.Contain(Transition.HandedToAnotherExportRule), "arrange: the run hands the account to the other rule");
        AssertWholeSystemStatesTheRun(deltas, counts, outcomes, badge.Id, expectedJoins: 1);
    }

    [Test]
    public async Task FullSynchronisationAdapter_SeveralObjectsJoinAndRecallInOneRun_EachObjectIsStatedAsTheRunRecordsItAsync()
    {
        var (target, janesAccount, badge, directoryType) = await ArrangeBadgeRecallAfterJoinAsync(OutboundOutOfScopeAction.RecallValues);
        var hr = SyncRepo.ConnectedSystems.Values.Single(c => c.Name == "HR Source");
        var hrType = SyncRepo.ConnectedSystemObjects.Values.First(c => c.ConnectedSystemId == hr.Id).Type;
        var holderType = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == badge.Id).Type;
        var employeeIdAttribute = holderType.Attributes.First(a => a.Name == "EmployeeId");

        // Two more people, each with an unjoined directory account the type's rule matches, then a control: an account
        // that matches nobody. HR's synchronisation projects them and provisions their badges.
        var accounts = new List<(string EmployeeId, ConnectedSystemObject Account)> { ("EMP001", janesAccount) };
        foreach (var n in new[] { 2, 3 })
        {
            var id = $"EMP00{n}";
            await CreateCsoAsync(hr.Id, hrType, $"Person {n}", id);
            accounts.Add((id, await CreateCsoAsync(target.Id, directoryType, $"Edited {n}", id)));
        }
        var stranger = await CreateCsoAsync(target.Id, directoryType, "Edited stranger", "EMP999");
        await RunFullSyncAsync(await ReloadEntityAsync(hr));
        SyncRepo.ClearAllPendingExports();

        // Every person's badge was provisioned while they had no directory account, and holds the value the add-on rule wrote.
        var holders = SyncRepo.ConnectedSystemObjects.Values.Where(c => c.ConnectedSystemId == badge.Id).ToList();
        Assert.That(holders, Has.Count.EqualTo(3), "arrange: a badge for each person");
        foreach (var holder in holders)
        {
            holder.Status = ConnectedSystemObjectStatus.Normal;
            if (holder.AttributeValues.All(v => v.AttributeId != employeeIdAttribute.Id))
                holder.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                {
                    Id = Guid.NewGuid(), ConnectedSystemObject = holder, Attribute = employeeIdAttribute, AttributeId = employeeIdAttribute.Id,
                    StringValue = SyncRepo.MetaverseObjects[holder.MetaverseObjectId!.Value].AttributeValues.Single(v => v.Attribute.Name == "EmployeeId").StringValue
                });
        }

        var (deltas, counts, activity) = await PreviewThenRunWholeSystemAsync(target);

        var objects = accounts.Append(("EMP999", stranger)).ToList();
        var outcomes = activity.RunProfileExecutionItems.SelectMany(r => r.SyncOutcomes).Select(o => o.OutcomeType).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes.Count(o => o == Transition.ExportRuleValuesRecalled), Is.EqualTo(3), "arrange: the run recalls each joined person's badge values");
            foreach (var (employeeId, account) in objects)
            {
                var item = activity.RunProfileExecutionItems.SingleOrDefault(r => (r.ConnectedSystemObjectId ?? r.ConnectedSystemObject?.Id) == account.Id);
                var holder = holders.SingleOrDefault(h => h.MetaverseObjectId != null && h.MetaverseObjectId == SyncRepo.ConnectedSystemObjects[account.Id].MetaverseObjectId);
                var real = $"joined={(item?.SyncOutcomes ?? []).Count(o => o.OutcomeType == Transition.Joined)}; " +
                    $"updates=[{string.Join(", ", RealStagedUpdates(holder?.Id))}]";
                var previewed = $"joined={deltas.Count(d => d.TransitionType == Transition.Joined && d.ConnectedSystemObjectId == account.Id)}; " +
                    $"updates=[{string.Join(", ", PreviewedStagedUpdates(deltas, badge.Id, holder?.Id))}]";
                Assert.That(previewed, Is.EqualTo(real), $"the preview states {employeeId}'s join and the badge update as the run records them");
            }
            AssertWholeSystemStatesTheRun(deltas, counts, outcomes, badge.Id, expectedJoins: 3);
        }
    }

    /// <summary>
    /// The reported arrangement, built from state a real synchronisation produced: the join takes the identity out of the
    /// add-on rule's scope through a Metaverse attribute (Type) that the same synchronisation flows from the account's
    /// Title. A coverage row never outlives a join (#3170), so an account that is unjoined holds none, and the run has
    /// nothing to recall for it; the preview must say the same. (Hand-seeding a coverage row on the unjoined account, as
    /// the report did, builds a state the product cannot reach.)
    /// </summary>
    [Test]
    public async Task PreviewSyncForCsoAsync_JoinFlowsTheAttributeTheAddOnRuleIsScopedOnAfterARealEarlierSync_TreeMatchesTheRealSyncAsync()
    {
        var (target, account, _) = await ArrangeAddOnScopedOnAFlowedAttributeAsync();

        var preview = await Jim.SyncPreview.PreviewSyncForCsoAsync(target.Id, account.Id);
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));

        var realTree = MapRealOutcomeTree(activity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Flatten(realTree).Select(n => n.OutcomeType), Does.Contain(Transition.Joined), "arrange: the run joins the account");
            Assert.That(Flatten(realTree).Select(n => n.OutcomeType), Does.Contain(Transition.AttributeFlow), "arrange: the run flows the Title to the Type");
            Assert.That(DescribeTree(preview.OutcomeTree), Is.EqualTo(DescribeTree(realTree)),
                "The preview's outcome tree must have the same shape as the tree the real synchronisation recorded (PRD requirement 9)");
        }
    }

    [Test]
    public async Task FullSynchronisationAdapter_JoinFlowsTheAttributeTheAddOnRuleIsScopedOnAfterARealEarlierSync_StatesWhatTheRunRecordsAsync()
    {
        var (target, _, _) = await ArrangeAddOnScopedOnAFlowedAttributeAsync();

        var (deltas, counts, activity) = await PreviewThenRunWholeSystemAsync(target);

        var realUpdates = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == target.Id)
            .SelectMany(pe => RealStagedUpdates(pe.ConnectedSystemObjectId)).Order().Distinct().ToList();
        var previewedUpdates = deltas.Where(d => d.TransitionType is Transition.WouldStageUpdateExport or Transition.DriftCorrection && d.ConnectedSystemId == target.Id)
            .Select(d => $"{d.AttributeName}={d.NewValue ?? "(cleared)"}").Order().Distinct().ToList();
        var outcomes = activity.RunProfileExecutionItems.SelectMany(r => r.SyncOutcomes).Select(o => o.OutcomeType).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes.Count(o => o == Transition.Joined), Is.EqualTo(1), "the run's joins");
            Assert.That(deltas.Count(d => d.TransitionType == Transition.Joined), Is.EqualTo(1), "the preview's join rows");
            Assert.That(counts.Single(c => c.TransitionType == Transition.Joined).ObjectCount, Is.EqualTo(1), "the impact count of joins");
            Assert.That(previewedUpdates, Is.EqualTo(realUpdates), "the attribute changes the preview says are sent are the ones the run stages");
            Assert.That(outcomes.Count(o => o == Transition.ExportRuleValuesRecalled), Is.EqualTo(deltas.Count(d => d.TransitionType == Transition.WouldStageUpdateExport && d.NewValue == null)),
                "values recalled in the run are the values the preview says it clears");
        }
    }

    /// <summary>
    /// The Metaverse Object an account joins is already connected to another Object Type (HR's), and the export rule that
    /// covers the account is scoped on that existing connection. The join is to a type no rule's criterion names, so the
    /// preview records nothing about connections for it; the rule must still be decided by the connection the identity
    /// already has, as the run decides it, and so send the account what it writes.
    /// </summary>
    [TestCase(SearchComparisonType.HasValue, true)]
    [TestCase(SearchComparisonType.HasNoValue, false)]
    public async Task FullSynchronisationAdapter_JoinedIdentityAlreadyConnectedToAnotherTypeTheExportRuleIsScopedOn_StatesWhatTheRunRecordsAsync(
        SearchComparisonType comparison, bool runSendsTheDisplayName)
    {
        var (target, account, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: false, enforcingExport: true,
            configureBeforeSync: (_, _) =>
            {
                var hrType = DbContext.ConnectedSystemObjectTypes.First(t => t.Name == "User");
                var adExport = SyncRepo.SyncRules.Values.Single(r => r.Name == "AD Export");
                adExport.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
                {
                    Type = SearchGroupType.All,
                    Criteria = [new SyncRuleScopingCriteria { ConnectedObjectType = hrType, ConnectedObjectTypeId = hrType.Id, ComparisonType = comparison }]
                });
                return DbContext.SaveChangesAsync();
            });

        var (deltas, counts, activity) = await PreviewThenRunWholeSystemAsync(target);

        var sent = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == account.Id)
            .SelectMany(pe => pe.AttributeValueChanges).Any(c => c.StringValue == "Jane Smith");
        var previewedSend = deltas.Any(d => d.ConnectedSystemId == target.Id && d.ConnectedSystemObjectId == account.Id
            && d.TransitionType is Transition.WouldStageUpdateExport or Transition.DriftCorrection && d.NewValue == "Jane Smith");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(activity.RunProfileExecutionItems.SelectMany(r => r.SyncOutcomes).Select(o => o.OutcomeType), Does.Contain(Transition.Joined),
                "arrange: the run joins the account");
            Assert.That(sent, Is.EqualTo(runSendsTheDisplayName), "arrange: the run's decision follows the identity's existing HR connection");
            Assert.That(previewedSend, Is.EqualTo(sent), "the preview decides the rule by the same connection");
            Assert.That(counts.Single(c => c.TransitionType == Transition.Joined).ObjectCount, Is.EqualTo(1));
        }
    }

    #region helpers

    private async Task<(List<PreviewDelta> Deltas, List<PreviewImpactCount> Counts, Activity Activity)> PreviewThenRunWholeSystemAsync(ConnectedSystem target)
    {
        var deltas = await FullSynchronisationDeltasAsync(target.Id);
        var counts = await FullSynchronisationAdapter.CountImpactAsync(FullSynchronisationContext(target.Id));
        var activity = await RunFullSyncAsync(await ReloadEntityAsync(target));
        return (deltas, counts, activity);
    }

    /// <summary>
    /// What the whole-system preview states for the join and the export queued, against what the run recorded: the same
    /// number of joins, the same objects with an export queued, and the same attribute changes in those exports.
    /// </summary>
    private void AssertWholeSystemStatesTheRun(List<PreviewDelta> deltas, List<PreviewImpactCount> counts, List<Transition> outcomes,
        int exportSystemId, int expectedJoins)
    {
        int Counted(Transition transition) => counts.SingleOrDefault(c => c.TransitionType == transition)?.ObjectCount ?? 0;
        var stagedObjects = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == exportSystemId)
            .Where(pe => pe.AttributeValueChanges.Count > 0 && pe.ChangeType == PendingExportChangeType.Update)
            .Select(pe => pe.ConnectedSystemObjectId).Distinct().Count();
        var realUpdates = SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemId == exportSystemId && pe.ChangeType == PendingExportChangeType.Update)
            .SelectMany(pe => RealStagedUpdates(pe.ConnectedSystemObjectId)).Order().ToList();
        var previewedUpdates = deltas.Where(d => d.TransitionType == Transition.WouldStageUpdateExport && d.ConnectedSystemId == exportSystemId)
            .Select(d => $"{d.AttributeName}={d.NewValue ?? "(cleared)"}").Order().ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes.Count(o => o == Transition.Joined), Is.EqualTo(expectedJoins), "the run's joins");
            Assert.That(deltas.Count(d => d.TransitionType == Transition.Joined), Is.EqualTo(expectedJoins), "the preview's join rows");
            Assert.That(Counted(Transition.Joined), Is.EqualTo(expectedJoins), "the impact count of joins");
            Assert.That(previewedUpdates, Is.EqualTo(realUpdates), "the attribute changes the preview says are exported are the ones the run stages");
            Assert.That(Counted(Transition.WouldStageUpdateExport), Is.EqualTo(stagedObjects), "the impact count of objects with an export queued");
        }
    }

    private List<string> RealStagedUpdates(Guid? holderId) =>
        holderId == null ? [] :
        [.. SyncRepo.PendingExports.Values.Where(pe => pe.ConnectedSystemObjectId == holderId && pe.ChangeType == PendingExportChangeType.Update)
            .SelectMany(pe => pe.AttributeValueChanges)
            .Select(c => $"{c.Attribute.Name}={(c.ChangeType is PendingExportAttributeChangeType.Remove or PendingExportAttributeChangeType.RemoveAll || string.IsNullOrEmpty(c.StringValue) ? "(cleared)" : c.StringValue)}")
            .Order()];

    private static List<string> PreviewedStagedUpdates(List<PreviewDelta> deltas, int systemId, Guid? holderId) =>
        holderId == null ? [] :
        [.. deltas.Where(d => d.TransitionType == Transition.WouldStageUpdateExport && d.ConnectedSystemId == systemId && d.ConnectedSystemObjectId == holderId)
            .Select(d => $"{d.AttributeName}={d.NewValue ?? "(cleared)"}").Order()];

    /// <summary>
    /// The add-on arrangement of <c>JoinTriggeredRecall.cs</c>: a directory account joins Jane's Metaverse Object, which
    /// takes her out of a connection-scoped, non-provisioning badge rule; a base rule keeps the badge.
    /// </summary>
    private async Task<(ConnectedSystem Target, ConnectedSystemObject TargetCso, ConnectedSystem Badge, ConnectedSystemObjectType DirectoryType)> ArrangeBadgeRecallAfterJoinAsync(
        OutboundOutOfScopeAction action)
    {
        ConnectedSystem badge = null!;
        ConnectedSystemObjectType directory = null!;
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: false,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                directory = directoryType;
                badge = await CreateConnectedSystemAsync(BadgeSystemName);
                var badgeType = await CreateCsoTypeAsync(badge.Id, "Holder");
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

        var holder = SyncRepo.ConnectedSystemObjects.Values.Single(c => c.ConnectedSystemId == badge.Id);
        holder.Status = ConnectedSystemObjectStatus.Normal;
        var employeeId = holder.Type.Attributes.First(a => a.Name == "EmployeeId");
        holder.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), ConnectedSystemObject = holder, Attribute = employeeId, AttributeId = employeeId.Id, StringValue = "EMP001"
        });
        return (target, targetCso, badge, directory);
    }

    /// <summary>
    /// The hand-over arrangement of <c>JoinTriggeredRecall.cs</c>: the join takes Jane out of the rule managing her badge,
    /// and another provisioning rule that always covers her takes over.
    /// </summary>
    private async Task<(ConnectedSystem Target, ConnectedSystemObject TargetCso, ConnectedSystem Badge)> ArrangeBadgeHandOverAfterJoinAsync(OutboundOutOfScopeAction action)
    {
        ConnectedSystem badge = null!;
        var (target, targetCso, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: false,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                badge = await CreateConnectedSystemAsync(BadgeSystemName);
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
        return (target, targetCso, badge);
    }

    /// <summary>
    /// The reported arrangement: an unjoined directory account that joins through the type's Object Matching Rule on
    /// EmployeeId; "AD Type Import" flows its Title to the Metaverse Type (no projection); "AD Export" enforces the
    /// display name; "AD Add-on" (no provisioning, no enforcement, recalls) writes EmployeeId for Metaverse Type
    /// "Employee". A real earlier synchronisation joins the account as an "Employee" and covers it; the join is then
    /// broken as the product breaks one (clearing its coverage), and the account's Title becomes "Contractor", so the
    /// next join and the flow of Title to Type take the identity out of the add-on's scope in one synchronisation.
    /// </summary>
    private async Task<(ConnectedSystem Target, ConnectedSystemObject Account, SyncRule AddOn)> ArrangeAddOnScopedOnAFlowedAttributeAsync()
    {
        SyncRule addOn = null!;
        MetaverseAttribute mvTypeAttribute = null!;
        ConnectedSystemObjectTypeAttribute title = null!;
        var (target, account, _) = await ArrangeDirectoryAccountMatchedByItsTypeAsync(simpleMode: true, importRule: true, enforcingExport: true,
            configureBeforeSync: async (mvType, directoryType) =>
            {
                mvTypeAttribute = mvType.Attributes.First(a => a.Name == "Type");
                title = new ConnectedSystemObjectTypeAttribute
                {
                    Name = "Title", Type = AttributeDataType.Text, Selected = true,
                    ConnectedSystemObjectType = directoryType
                };
                directoryType.Attributes.Add(title);
                await DbContext.SaveChangesAsync();

                var typeImport = SyncRepo.SyncRules.Values.Single(r => r.Name == "AD Import");
                typeImport.Name = "AD Type Import";
                typeImport.AttributeFlowRules.Add(new SyncRuleMapping
                {
                    SyncRule = typeImport, TargetMetaverseAttribute = mvTypeAttribute, TargetMetaverseAttributeId = mvTypeAttribute.Id,
                    Sources = { new SyncRuleMappingSource { Order = 0, ConnectedSystemAttribute = title, ConnectedSystemAttributeId = title.Id } }
                });

                addOn = await CreateExportSyncRuleAsync(directoryType.ConnectedSystemId, directoryType, mvType, "AD Add-on", enableProvisioning: false);
                addOn.EnforceState = false;
                addOn.OutboundOutOfScopeAction = OutboundOutOfScopeAction.RecallValues;
                FlowToAttribute(addOn, directoryType.Attributes.First(a => a.Name == "EmployeeId"), mvType.Attributes.First(a => a.Name == "EmployeeId"));
                ScopeToEmployeeId(addOn, mvTypeAttribute, "Employee");
                addOn.CoverageRecordedAt = DateTime.UtcNow;
                await DbContext.SaveChangesAsync();
            });

        {
            // A real earlier synchronisation: the account joined as an "Employee", the add-on rule covered it (recording its
            // coverage) and wrote its values. Then the join is broken as the product breaks one, which clears the account's
            // coverage with it, the account is unjoined again, and its title changes to "Contractor".
            account.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(), ConnectedSystemObject = account, Attribute = title, AttributeId = title.Id, StringValue = "Employee"
            });
            await RunFullSyncAsync(await ReloadEntityAsync(target));
            Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == account.Id && c.SyncRuleId == addOn.Id), Is.True,
                "arrange: the earlier synchronisation recorded the add-on rule's coverage of the account");
            SyncRepo.ClearAllPendingExports();
            await SyncRepo.DeleteExportRuleCoveragesAsync([(account.Id, addOn.Id)]);
            var joined = SyncRepo.ConnectedSystemObjects[account.Id];
            joined.MetaverseObjectId = null;
            joined.MetaverseObject = null;
            joined.AttributeValues.Single(v => v.AttributeId == title.Id).StringValue = "Contractor";
            Assert.That(SyncRepo.MetaverseObjects.Values.Single().AttributeValues.Single(v => v.AttributeId == mvTypeAttribute.Id).StringValue, Is.EqualTo("Employee"),
                "arrange: the earlier synchronisation established the Metaverse Type");
            return (target, joined, addOn);
        }
    }

    #endregion
}
