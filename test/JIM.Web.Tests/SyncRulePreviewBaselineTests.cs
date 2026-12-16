// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The Synchronisation Rule editor offers a preview only where the administrator has edited what that preview
/// answers. A preview evaluates the form against the stored rule, so where the two agree the only answer it can give
/// is that nothing changes, and a row of four buttons that all say so is noise beside the save button. The baseline
/// is what "edited" is measured from: the rule as the editor loaded it, or as it last saved it.
/// </summary>
[TestFixture]
public class SyncRulePreviewBaselineTests
{
    private static SyncRule ExportRule()
    {
        var rule = new SyncRule
        {
            Id = 7,
            Name = "Cross-Domain Export Users",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ProvisionToConnectedSystem = true,
            OutboundDeprovisionAction = OutboundDeprovisionAction.Delete,
            InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect
        };
        rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria =
            [
                new SyncRuleScopingCriteria
                {
                    MetaverseAttributeId = 3,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "Active"
                }
            ]
        });
        var mapping = new SyncRuleMapping { TargetConnectedSystemAttributeId = 11 };
        mapping.Sources.Add(new SyncRuleMappingSource { Order = 0, MetaverseAttributeId = 5 });
        rule.AttributeFlowRules.Add(mapping);
        return rule;
    }

    private static ObjectMatchingRule MatchingRule(int order, int sourceAttributeId, int targetAttributeId, bool caseSensitive = false)
    {
        var rule = new ObjectMatchingRule
        {
            Order = order,
            SyncRuleId = 7,
            MetaverseObjectTypeId = 2,
            TargetMetaverseAttributeId = targetAttributeId,
            CaseSensitive = caseSensitive
        };
        rule.Sources.Add(new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttributeId = sourceAttributeId });
        return rule;
    }

    private static SyncRule ImportRuleWithMatching()
    {
        var rule = new SyncRule { Id = 7, Name = "Import Users", Direction = SyncRuleDirection.Import, Enabled = true };
        rule.ObjectMatchingRules.Add(MatchingRule(0, 21, 31));
        rule.ObjectMatchingRules.Add(MatchingRule(1, 22, 32));
        return rule;
    }

    private static void AssertOffers(SyncRulePreviewBaseline baseline, SyncRule rule,
        bool destructiveToggles = false, bool scope = false, bool attributeFlow = false, bool behaviour = false, bool matching = false)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseline.DestructiveTogglesEdited(rule), Is.EqualTo(destructiveToggles), "Deprovisioning Impact");
            Assert.That(baseline.ScopeEdited(rule), Is.EqualTo(scope), "Scope Impact");
            Assert.That(baseline.AttributeFlowEdited(rule), Is.EqualTo(attributeFlow), "Attribute Flow Impact");
            Assert.That(baseline.BehaviourEdited(rule), Is.EqualTo(behaviour), "Behaviour Impact");
            Assert.That(baseline.MatchingEdited(rule), Is.EqualTo(matching), "Matching Impact");
        }
    }

    [Test]
    public void AnyLiveDataEdited_UneditedRule_IsFalse()
    {
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        Assert.That(baseline.AnyLiveDataEdited(rule), Is.False);
    }

    [Test]
    public void AnyLiveDataEdited_DeprovisioningActionChanged_IsTrue()
    {
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;

        Assert.That(baseline.AnyLiveDataEdited(rule), Is.True);
    }

    [Test]
    public void AnyLiveDataEdited_ScopeCriterionAdded_IsTrue()
    {
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.ObjectScopingCriteriaGroups[0].Criteria.Add(new SyncRuleScopingCriteria
        {
            MetaverseAttribute = new JIM.Models.Core.MetaverseAttribute { Id = 4, Name = "Dept" },
            ComparisonType = SearchComparisonType.Equals,
            StringValue = "IT"
        });

        Assert.That(baseline.AnyLiveDataEdited(rule), Is.True);
    }

    [Test]
    public void AnyLiveDataEdited_MatchingOrderSwapped_IsTrue()
    {
        var rule = ImportRuleWithMatching();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.ObjectMatchingRules[0].Order = 1;
        rule.ObjectMatchingRules[1].Order = 0;

        Assert.That(baseline.AnyLiveDataEdited(rule), Is.True);
    }

    [Test]
    public void AnyLiveDataEdited_EditReverted_IsFalseAgain()
    {
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);
        rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;

        Assert.That(baseline.AnyLiveDataEdited(rule), Is.False);
    }

    [Test]
    public void Capture_UneditedRule_OffersNoPreview()
    {
        var rule = ExportRule();

        var baseline = SyncRulePreviewBaseline.Capture(rule);

        AssertOffers(baseline, rule);
    }

    [Test]
    public void DestructiveTogglesEdited_DeprovisioningActionChanged_OffersThatPreviewAlone()
    {
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;

        AssertOffers(baseline, rule, destructiveToggles: true);
    }

    [Test]
    public void DestructiveTogglesEdited_EditReverted_OffersNothingAgain()
    {
        // The buttons follow the form, not the history of the sitting: an edit put back is no edit.
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);
        rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;

        rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;

        AssertOffers(baseline, rule);
    }

    [Test]
    public void ScopeEdited_UnsavedCriterionAdded_OffersThatPreviewAlone()
    {
        // The Scope editor adds a criterion with its navigation set and the foreign key unassigned until the rule
        // is saved (#1450); an edit of that shape must still count as one.
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.ObjectScopingCriteriaGroups[0].Criteria.Add(new SyncRuleScopingCriteria
        {
            MetaverseAttribute = new MetaverseAttribute { Id = 9, Name = "Department" },
            ComparisonType = SearchComparisonType.Equals,
            StringValue = "Finance"
        });

        AssertOffers(baseline, rule, scope: true);
    }

    [Test]
    public void AttributeFlowEdited_MappingDisabled_OffersThatPreviewAlone()
    {
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.AttributeFlowRules[0].Enabled = false;

        AssertOffers(baseline, rule, attributeFlow: true);
    }

    [Test]
    public void AttributeFlowEdited_MappingRemoved_OffersThatPreviewAlone()
    {
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.AttributeFlowRules.Clear();

        AssertOffers(baseline, rule, attributeFlow: true);
    }

    [Test]
    public void BehaviourEdited_RuleDisabled_OffersThatPreviewAlone()
    {
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.Enabled = false;

        AssertOffers(baseline, rule, behaviour: true);
    }

    [Test]
    public void Capture_AfterTheEditIsSaved_MeasuresFromTheSavedSettings()
    {
        // A successful save keeps the same tracked rule on the page rather than reloading it, so the editor
        // captures again; the saved toggle is now the stored one and has nothing left to preview.
        var rule = ExportRule();
        rule.Enabled = false;

        var baseline = SyncRulePreviewBaseline.Capture(rule);

        AssertOffers(baseline, rule);
    }

    [Test]
    public void Capture_SnapshotsRatherThanReferencesTheRule()
    {
        // The editor mutates the loaded rule in place, tab by tab. A baseline holding references into it would
        // move with every edit and never report one.
        var rule = ExportRule();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.ObjectScopingCriteriaGroups[0].Criteria[0].StringValue = "Leaver";
        rule.AttributeFlowRules[0].Sources[0].MetaverseAttributeId = 6;

        AssertOffers(baseline, rule, scope: true, attributeFlow: true);
    }

    [Test]
    public void MatchingEdited_UneditedRule_OffersNothing()
    {
        var rule = ImportRuleWithMatching();

        var baseline = SyncRulePreviewBaseline.Capture(rule);

        AssertOffers(baseline, rule);
    }

    [Test]
    public void MatchingEdited_RuleAdded_OffersThatPreviewAlone()
    {
        var rule = ImportRuleWithMatching();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.ObjectMatchingRules.Add(MatchingRule(2, 23, 33));

        AssertOffers(baseline, rule, matching: true);
    }

    [Test]
    public void MatchingEdited_RuleRemoved_OffersThatPreviewAlone()
    {
        var rule = ImportRuleWithMatching();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.ObjectMatchingRules.RemoveAt(1);

        AssertOffers(baseline, rule, matching: true);
    }

    [Test]
    public void MatchingEdited_OrderSwapped_OffersThatPreviewAlone()
    {
        // Matching stops at the first rule that matches, so the order is part of what the rule does.
        var rule = ImportRuleWithMatching();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.ObjectMatchingRules[0].Order = 1;
        rule.ObjectMatchingRules[1].Order = 0;

        AssertOffers(baseline, rule, matching: true);
    }

    [Test]
    public void MatchingEdited_CaseSensitivityToggled_OffersThatPreviewAlone()
    {
        var rule = ImportRuleWithMatching();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.ObjectMatchingRules[0].CaseSensitive = true;

        AssertOffers(baseline, rule, matching: true);
    }

    [Test]
    public void MatchingEdited_SourceChanged_OffersThatPreviewAlone()
    {
        var rule = ImportRuleWithMatching();
        var baseline = SyncRulePreviewBaseline.Capture(rule);

        rule.ObjectMatchingRules[0].Sources[0].ConnectedSystemAttributeId = 99;

        AssertOffers(baseline, rule, matching: true);
    }

    [Test]
    public void MatchingEdited_EditReverted_OffersNothingAgain()
    {
        var rule = ImportRuleWithMatching();
        var baseline = SyncRulePreviewBaseline.Capture(rule);
        rule.ObjectMatchingRules[0].CaseSensitive = true;

        rule.ObjectMatchingRules[0].CaseSensitive = false;

        AssertOffers(baseline, rule);
    }

    [Test]
    public void Capture_AfterMatchingEditIsSaved_MeasuresFromTheSavedRules()
    {
        var rule = ImportRuleWithMatching();
        rule.ObjectMatchingRules.Add(MatchingRule(2, 23, 33));

        var baseline = SyncRulePreviewBaseline.Capture(rule);

        AssertOffers(baseline, rule);
    }
}
