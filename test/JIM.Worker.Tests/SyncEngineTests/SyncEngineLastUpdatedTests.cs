// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// When applying what a synchronisation staged moves a Metaverse Object's <see cref="MetaverseObject.LastUpdated"/>
/// (#3403): when a value was added, removed or replaced, and not when only the bookkeeping around a value moved.
/// </summary>
[TestFixture]
public class SyncEngineLastUpdatedTests
{
    private static readonly DateTime Earlier = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly MetaverseAttribute JobTitle = new() { Id = 1, Name = "Job Title", Type = AttributeDataType.Text };
    private static readonly MetaverseAttribute Department = new() { Id = 2, Name = "Department", Type = AttributeDataType.Text };
    private static readonly MetaverseAttribute Manager = new() { Id = 3, Name = "Manager", Type = AttributeDataType.Reference };

    private static MetaverseObjectAttributeValue Text(MetaverseAttribute attribute, string value, int syncRuleId = 1) =>
        new() { Id = Guid.NewGuid(), Attribute = attribute, AttributeId = attribute.Id, StringValue = value, ContributedBySyncRuleId = syncRuleId };

    private static MetaverseObjectAttributeValue AssertedNull(MetaverseAttribute attribute) =>
        new() { Id = Guid.NewGuid(), Attribute = attribute, AttributeId = attribute.Id, NullValue = true };

    /// <summary>Applies the given changes to an existing object last updated at <see cref="Earlier"/>; returns its date.</summary>
    private static DateTime? Apply(MetaverseObjectAttributeValue[] removals, MetaverseObjectAttributeValue[] additions, Guid? id = null)
    {
        var mvo = new MetaverseObject { Id = id ?? Guid.NewGuid(), LastUpdated = Earlier };
        mvo.AttributeValues.AddRange(removals);
        mvo.PendingAttributeValueRemovals.AddRange(removals);
        mvo.PendingAttributeValueAdditions.AddRange(additions);
        new SyncEngine().ApplyPendingAttributeChanges(mvo);
        return mvo.LastUpdated;
    }

    [Test]
    public void ApplyPendingAttributeChanges_ValueAdded_MovesTheDate() =>
        Assert.That(Apply([], [Text(JobTitle, "Engineer")]), Is.GreaterThan(Earlier));

    [Test]
    public void ApplyPendingAttributeChanges_ValueRemoved_MovesTheDate() =>
        Assert.That(Apply([Text(JobTitle, "Engineer")], []), Is.GreaterThan(Earlier));

    [TestCase("Engineer", "Director")]
    [TestCase("Engineer", "ENGINEER")]
    public void ApplyPendingAttributeChanges_ValueReplaced_MovesTheDate(string from, string to) =>
        Assert.That(Apply([Text(JobTitle, from)], [Text(JobTitle, to)]), Is.GreaterThan(Earlier));

    [Test]
    public void ApplyPendingAttributeChanges_ValueClearedToAnAssertedNull_MovesTheDate() =>
        Assert.That(Apply([Text(JobTitle, "Engineer")], [AssertedNull(JobTitle)]), Is.GreaterThan(Earlier));

    [Test]
    public void ApplyPendingAttributeChanges_SameTextMovedToAnotherAttribute_MovesTheDate() =>
        Assert.That(Apply([Text(JobTitle, "Finance")], [Text(Department, "Finance")]), Is.GreaterThan(Earlier));

    [Test]
    public void ApplyPendingAttributeChanges_ReferenceReplaced_MovesTheDate() =>
        Assert.That(Apply([ManagerIs(Guid.NewGuid())], [ManagerIs(Guid.NewGuid())]), Is.GreaterThan(Earlier));

    [Test]
    public void ApplyPendingAttributeChanges_NothingStaged_LeavesTheDate() =>
        Assert.That(Apply([], []), Is.EqualTo(Earlier));

    [Test]
    public void ApplyPendingAttributeChanges_SameValueFromAnotherContributor_LeavesTheDate()
    {
        var manager = Guid.NewGuid();

        Assert.That(Apply(
            [Text(JobTitle, "Engineer", syncRuleId: 1), Text(Department, "Finance", syncRuleId: 1), ManagerIs(manager)],
            [new MetaverseObjectAttributeValue { Attribute = Manager, AttributeId = Manager.Id, ReferenceValue = new MetaverseObject { Id = manager } },
                Text(Department, "Finance", syncRuleId: 2), Text(JobTitle, "Engineer", syncRuleId: 2)]),
            Is.EqualTo(Earlier), "a contributor leaving and the next supplying the same values changes nothing about the person");
    }

    [Test]
    public void ApplyPendingAttributeChanges_AssertedNullOnAnAttributeWithNoValue_LeavesTheDate() =>
        Assert.That(Apply([], [AssertedNull(JobTitle)]), Is.EqualTo(Earlier));

    [Test]
    public void ApplyPendingAttributeChanges_ObjectNotYetCreated_LeavesTheDate() =>
        Assert.That(Apply([], [Text(JobTitle, "Engineer")], id: Guid.Empty), Is.EqualTo(Earlier), "projection creates the object; it does not update it");

    private static MetaverseObjectAttributeValue ManagerIs(Guid id) =>
        new() { Id = Guid.NewGuid(), Attribute = Manager, AttributeId = Manager.Id, ReferenceValueId = id };
}
