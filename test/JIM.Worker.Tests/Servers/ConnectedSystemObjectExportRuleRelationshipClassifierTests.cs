// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Transactional;

namespace JIM.Worker.Tests.Servers;

[TestFixture]
public class ConnectedSystemObjectExportRuleRelationshipClassifierTests
{
    private const int ConnectedSystemId = 7;
    private const int ObjectTypeId = 11;
    private const int MetaverseObjectTypeId = 3;

    private static readonly DateTime Joined = new(2026, 1, 10, 9, 0, 0, DateTimeKind.Utc);

    private static ConnectedSystemObjectExportRuleSource Source(
        PendingExportChangeType? queued = null, bool joined = true, params ExportRuleCoverageEntry[] coverage) => new()
    {
        ConnectedSystemId = ConnectedSystemId,
        ConnectedSystemObjectTypeId = ObjectTypeId,
        MetaverseObjectTypeId = joined ? MetaverseObjectTypeId : null,
        DateJoined = joined ? Joined : null,
        QueuedChangeType = queued,
        Coverage = coverage.ToList()
    };

    private static SyncRuleHeader Rule(int id, string name, bool enabled = true, int objectTypeId = ObjectTypeId,
        OutboundDeprovisionAction action = OutboundDeprovisionAction.Disconnect) => new()
    {
        Id = id,
        Name = name,
        Direction = SyncRuleDirection.Export,
        Enabled = enabled,
        ConnectedSystemId = ConnectedSystemId,
        ConnectedSystemObjectTypeId = objectTypeId,
        MetaverseObjectTypeId = MetaverseObjectTypeId,
        OutboundDeprovisionAction = action
    };

    [Test]
    public void Classify_RuleManagesObject_ReportsManagesWithJoinDate()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(Source(), 1, [Rule(1, "Provision accounts", action: OutboundDeprovisionAction.Delete)]);

        Assert.That(result, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0].SyncRuleId, Is.EqualTo(1));
            Assert.That(result[0].SyncRuleName, Is.EqualTo("Provision accounts"));
            Assert.That(result[0].Relationship, Is.EqualTo(ExportRuleRelationship.Manages));
            Assert.That(result[0].Since, Is.EqualTo(Joined));
            Assert.That(result[0].DeprovisioningAction, Is.EqualTo(OutboundDeprovisionAction.Delete));
            Assert.That(result[0].QueuedDeprovisioning, Is.Null);
        }
    }

    [Test]
    public void Classify_RuleCoversObject_ReportsCoversWithRecordedDate()
    {
        var recorded = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(
            Source(coverage: new ExportRuleCoverageEntry(2, recorded)), null, [Rule(2, "Add attributes")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(result[0].Relationship, Is.EqualTo(ExportRuleRelationship.Covers));
            Assert.That(result[0].Since, Is.EqualTo(recorded));
        }
    }

    [Test]
    public void Classify_RuleNeitherManagesNorCovers_ReportsNeverCoveredWithNoSince()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(Source(), null, [Rule(3, "Unrelated")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(result[0].Relationship, Is.EqualTo(ExportRuleRelationship.NeverCovered));
            Assert.That(result[0].Since, Is.Null);
        }
    }

    [Test]
    public void Classify_ManagingRuleWithDeleteQueued_ReportsQueuedDelete()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(
            Source(PendingExportChangeType.Delete), 1, [Rule(1, "Provision accounts")]);

        Assert.That(result[0].QueuedDeprovisioning, Is.EqualTo(PendingExportChangeType.Delete));
    }

    [Test]
    public void Classify_CoveringRuleWithDeleteQueued_ReportsQueuedDelete()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(
            Source(PendingExportChangeType.Delete, coverage: new ExportRuleCoverageEntry(2, Joined)), null, [Rule(2, "Add attributes")]);

        Assert.That(result[0].QueuedDeprovisioning, Is.EqualTo(PendingExportChangeType.Delete));
    }

    [Test]
    public void Classify_CoveringRuleBesideAManagingRuleWithDeleteQueued_ReportsTheDeleteOnTheManagingRuleOnly()
    {
        var recorded = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(
            Source(PendingExportChangeType.Delete, coverage: new ExportRuleCoverageEntry(2, recorded)), 1,
            [Rule(1, "Provision accounts"), Rule(2, "Add attributes")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Single(r => r.SyncRuleId == 1).QueuedDeprovisioning, Is.EqualTo(PendingExportChangeType.Delete));
            Assert.That(result.Single(r => r.SyncRuleId == 2).QueuedDeprovisioning, Is.Null);
        }
    }

    [Test]
    public void Classify_NeverCoveredRuleWithDeleteQueued_LeavesQueuedDeprovisioningNull()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(
            Source(PendingExportChangeType.Delete), null, [Rule(3, "Unrelated")]);

        Assert.That(result[0].QueuedDeprovisioning, Is.Null);
    }

    [Test]
    public void Classify_ManagingRuleWithDisableQueued_ReportsQueuedDisable()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(
            Source(PendingExportChangeType.Disable), 1, [Rule(1, "Provision accounts")]);

        Assert.That(result[0].QueuedDeprovisioning, Is.EqualTo(PendingExportChangeType.Disable));
    }

    [Test]
    public void Classify_ManagingRuleWithUpdateQueued_ReportsNoQueuedDeprovisioning()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(
            Source(PendingExportChangeType.Update), 1, [Rule(1, "Provision accounts")]);

        Assert.That(result[0].QueuedDeprovisioning, Is.Null);
    }

    [Test]
    public void Classify_DisabledRule_IsExcluded()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(Source(), 1, [Rule(1, "Provision accounts", enabled: false)]);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void Classify_RuleForAnotherObjectType_IsExcluded()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(Source(), null, [Rule(4, "Groups", objectTypeId: ObjectTypeId + 1)]);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void Classify_ObjectNotJoined_ReturnsEmptyList()
    {
        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(Source(joined: false), null, [Rule(1, "Provision accounts")]);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void Classify_MixedRelationships_OrdersManagesThenCoversBySinceThenNeverCoveredByName()
    {
        var early = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var late = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var source = Source(coverage: [new ExportRuleCoverageEntry(2, late), new ExportRuleCoverageEntry(3, early)]);

        var result = ConnectedSystemObjectExportRuleRelationshipClassifier.Classify(source, 1,
            [Rule(6, "Zeta"), Rule(5, "Alpha"), Rule(2, "Late cover"), Rule(3, "Early cover"), Rule(1, "Manager")]);

        Assert.That(result.Select(r => r.SyncRuleId), Is.EqualTo(new[] { 1, 3, 2, 5, 6 }));
    }
}
