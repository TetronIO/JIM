// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using NUnit.Framework;

namespace JIM.Worker.Tests.Workflows;

/// <summary>
/// A Full Synchronisation preview can join hundreds of accounts in one page (a group with many members). Putting each in front
/// of the export evaluation must cost the values it adds, not the values the page already holds (#3170).
/// </summary>
[TestFixture]
public class PreviewedAccountJoinCacheTests : WorkflowTestBase
{
    [Test]
    public async Task RecordPreviewedAccountJoinAsync_ManyAccounts_AppendsTheirValuesWithoutRebuildingTheLookupAsync()
    {
        var system = await CreateConnectedSystemAsync("AD Target");
        var type = await CreateCsoTypeAsync(system.Id, "user");
        var first = await CreateCsoAsync(system.Id, type, "First Person", "EMP001");
        var second = await CreateCsoAsync(system.Id, type, "Second Person", "EMP002");
        var cache = new ExportEvaluationCache([], [], Array.Empty<ConnectedSystemObjectAttributeValue>()
            .ToLookup(av => (av.ConnectedSystemObject.Id, av.AttributeId)), [system.Id])
        {
            ExportTargetObjectTypeIds = new HashSet<int> { type.Id }
        };

        var firstJoined = await Jim.ExportEvaluation.RecordPreviewedAccountJoinAsync(cache, first, Guid.NewGuid(), ConnectedSystemObjectJoinMethod.InboundMatching);
        var afterFirst = cache.CsoAttributeValues;
        var secondJoined = await Jim.ExportEvaluation.RecordPreviewedAccountJoinAsync(cache, second, Guid.NewGuid(), ConnectedSystemObjectJoinMethod.InboundMatching);

        var displayNameId = type.Attributes.Single(a => a.Name == "DisplayName").Id;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstJoined && secondJoined, Is.True, "arrange: both accounts are of a type an export rule writes to");
            Assert.That(cache.CsoAttributeValues, Is.SameAs(afterFirst), "the second join adds to the lookup the first made");
            Assert.That(cache.CsoAttributeValues, Is.InstanceOf<AppendableLookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue>>());
            Assert.That(cache.CsoAttributeValues[(first.Id, displayNameId)].Select(v => v.StringValue), Is.EqualTo(new[] { "First Person" }));
            Assert.That(cache.CsoAttributeValues[(second.Id, displayNameId)].Select(v => v.StringValue), Is.EqualTo(new[] { "Second Person" }));
        }
    }
}
