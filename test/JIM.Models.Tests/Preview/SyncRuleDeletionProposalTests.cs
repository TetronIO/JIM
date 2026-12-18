// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.Json;
using JIM.Models.Activities;
using JIM.Models.Preview;
using NUnit.Framework;

namespace JIM.Models.Tests.Preview;

[TestFixture]
public class SyncRuleDeletionProposalTests
{
    [Test]
    public void Default_RecallsTheContributedValues()
    {
        Assert.That(new SyncRuleDeletionProposal().KeepContributedValues, Is.False, "Recall is the deletion's default");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void RoundTripsThroughJson_KeepingTheOption(bool keep)
    {
        var json = JsonSerializer.Serialize(new SyncRuleDeletionProposal(keep));

        Assert.That(JsonSerializer.Deserialize<SyncRuleDeletionProposal>(json)?.KeepContributedValues, Is.EqualTo(keep));
    }

    [Test]
    public void ToActivityTargetType_SynchronisationRuleDeletion_IsTheSynchronisationRuleTarget()
    {
        Assert.That(ConfigurationChangePreviewSurfaces.ToActivityTargetType(ConfigurationChangePreviewSurface.SynchronisationRuleDeletion),
            Is.EqualTo(ActivityTargetType.SynchronisationRule));
    }
}
