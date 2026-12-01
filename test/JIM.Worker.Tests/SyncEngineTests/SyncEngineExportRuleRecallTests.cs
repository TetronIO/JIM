// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// What an export rule set to Recall its values clears when it stops covering an account that stays (#2826): each attribute
/// it wrote, except one another covering rule still writes, one the target cannot have cleared (naming, anchor, create-only,
/// Initial Export Only, connector-defined), and one the account holds no value for.
/// </summary>
[TestFixture]
public class SyncEngineExportRuleRecallTests
{
    private static readonly ConnectedSystemObjectType AccountType = new() { Id = 1, Name = "user" };

    private static ConnectedSystemObjectTypeAttribute Attribute(int id, string name, AttributePlurality plurality = AttributePlurality.SingleValued,
        bool isExternalId = false, bool isSecondaryExternalId = false, bool isConnectorDefined = false,
        AttributeWritability writability = AttributeWritability.Writable) => new()
    {
        Id = id,
        Name = name,
        Type = AttributeDataType.Text,
        AttributePlurality = plurality,
        IsExternalId = isExternalId,
        IsSecondaryExternalId = isSecondaryExternalId,
        IsConnectorDefined = isConnectorDefined,
        Writability = writability
    };

    private static SyncRule Rule(int id, string name, params (ConnectedSystemObjectTypeAttribute Target, bool InitialExportOnly)[] flows)
    {
        var rule = new SyncRule { Id = id, Name = name, Direction = SyncRuleDirection.Export, ConnectedSystemObjectType = AccountType };
        foreach (var (target, initialExportOnly) in flows)
            rule.AttributeFlowRules.Add(new SyncRuleMapping
            {
                SyncRule = rule,
                TargetConnectedSystemAttribute = target,
                TargetConnectedSystemAttributeId = target.Id,
                InitialExportOnly = initialExportOnly
            });
        return rule;
    }

    private static readonly Func<int, bool> HoldsEverything = _ => true;

    [Test]
    public void PlanExportRuleRecall_AnAttributeOnlyTheDepartingRuleWrote_ClearsIt()
    {
        var extensionAttribute10 = Attribute(10, "extensionAttribute10");
        var departing = Rule(2, "AD Manager Attributes", (extensionAttribute10, false));

        var changes = SyncEngine.PlanExportRuleRecall(departing, stillCovering: [], HoldsEverything);

        var change = changes.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(change.AttributeId, Is.EqualTo(10));
            Assert.That(change.ChangeType, Is.EqualTo(PendingExportAttributeChangeType.Update), "a single-valued attribute is cleared by an all-null Update");
            Assert.That(change.StringValue, Is.Null);
            Assert.That(change.SyncRuleId, Is.EqualTo(2), "the clear is attributed to the rule whose values it recalls");
            Assert.That(change.SyncRuleName, Is.EqualTo("AD Manager Attributes"));
        }
    }

    [Test]
    public void PlanExportRuleRecall_AMultiValuedAttribute_ClearsItWithRemoveAll()
    {
        var departing = Rule(2, "AD Manager Attributes", (Attribute(11, "departmentNumber", AttributePlurality.MultiValued), false));

        var change = SyncEngine.PlanExportRuleRecall(departing, stillCovering: [], HoldsEverything).Single();

        Assert.That(change.ChangeType, Is.EqualTo(PendingExportAttributeChangeType.RemoveAll));
    }

    [Test]
    public void PlanExportRuleRecall_AnAttributeAnotherCoveringRuleStillWrites_LeavesIt()
    {
        var displayName = Attribute(12, "displayName");
        var departing = Rule(2, "AD Manager Attributes", (displayName, false), (Attribute(10, "extensionAttribute10"), false));
        var staying = Rule(1, "AD Base Accounts", (displayName, false));

        var changes = SyncEngine.PlanExportRuleRecall(departing, [staying], HoldsEverything);

        Assert.That(changes.Select(c => c.AttributeId), Is.EqualTo(new[] { 10 }), "the staying rule's value stands");
    }

    [Test]
    public void PlanExportRuleRecall_AnAttributeTheAccountHoldsNoValueFor_StagesNothingForIt()
    {
        var departing = Rule(2, "AD Manager Attributes", (Attribute(10, "extensionAttribute10"), false), (Attribute(11, "departmentNumber"), false));

        var changes = SyncEngine.PlanExportRuleRecall(departing, stillCovering: [], attributeId => attributeId == 11);

        Assert.That(changes.Select(c => c.AttributeId), Is.EqualTo(new[] { 11 }), "there is nothing to clear");
    }

    [TestCase(true, false, false, AttributeWritability.Writable, false, TestName = "PlanExportRuleRecall_TheAnchor_IsNeverCleared")]
    [TestCase(false, true, false, AttributeWritability.Writable, false, TestName = "PlanExportRuleRecall_TheNamingAttribute_IsNeverCleared")]
    [TestCase(false, false, true, AttributeWritability.Writable, false, TestName = "PlanExportRuleRecall_AConnectorDefinedAttribute_IsNeverCleared")]
    [TestCase(false, false, false, AttributeWritability.WritableOnCreate, false, TestName = "PlanExportRuleRecall_ACreateOnlyAttribute_IsNeverCleared")]
    [TestCase(false, false, false, AttributeWritability.Writable, true, TestName = "PlanExportRuleRecall_AnInitialExportOnlyMapping_IsNeverCleared")]
    public void PlanExportRuleRecall_AnAttributeTheTargetCannotHaveCleared_IsNeverCleared(bool isExternalId, bool isSecondaryExternalId,
        bool isConnectorDefined, AttributeWritability writability, bool initialExportOnly)
    {
        var target = Attribute(20, "protected", isExternalId: isExternalId, isSecondaryExternalId: isSecondaryExternalId,
            isConnectorDefined: isConnectorDefined, writability: writability);
        var departing = Rule(2, "AD Manager Attributes", (target, initialExportOnly));

        Assert.That(SyncEngine.PlanExportRuleRecall(departing, stillCovering: [], HoldsEverything), Is.Empty);
    }
}
