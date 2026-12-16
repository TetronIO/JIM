// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// Which of the changes merged into a Pending Export say something it did not already say (#3213). A merge replaces a
/// queued change with an identical incoming one, so the changes it added are not all new; only the new ones are reported
/// on the Activity as queued.
/// </summary>
[TestFixture]
public class SyncEngineChangesNotAlreadyQueuedTests
{
    private static readonly ConnectedSystemObjectTypeAttribute Department = new() { Id = 21, Name = "Department", AttributePlurality = AttributePlurality.SingleValued };
    private static readonly ConnectedSystemObjectTypeAttribute Member = new() { Id = 22, Name = "member", AttributePlurality = AttributePlurality.MultiValued };

    [Test]
    public void ChangesNotAlreadyQueued_NothingQueued_ReturnsEveryChange()
    {
        var incoming = new[] { Change(Department, PendingExportAttributeChangeType.Update, "Sales") };

        Assert.That(SyncEngine.ChangesNotAlreadyQueued(incoming, []), Is.EqualTo(incoming));
    }

    [Test]
    public void ChangesNotAlreadyQueued_TheSameValueIsQueued_LeavesTheChangeOut()
    {
        var incoming = new[] { Change(Department, PendingExportAttributeChangeType.Update, "Sales") };
        var queued = new[] { Change(Department, PendingExportAttributeChangeType.Update, "Sales") };

        Assert.That(SyncEngine.ChangesNotAlreadyQueued(incoming, queued), Is.Empty);
    }

    [Test]
    public void ChangesNotAlreadyQueued_ASingleValuedAttributeQueuedAsAnAddOfTheSameValue_LeavesTheChangeOut()
    {
        // Adding the value of a single-valued attribute and replacing with it leave the target the same.
        var incoming = new[] { Change(Department, PendingExportAttributeChangeType.Update, "Sales") };
        var queued = new[] { Change(Department, PendingExportAttributeChangeType.Add, "Sales") };

        Assert.That(SyncEngine.ChangesNotAlreadyQueued(incoming, queued), Is.Empty);
    }

    [Test]
    public void ChangesNotAlreadyQueued_ADifferentValueIsQueued_KeepsTheChange()
    {
        var incoming = new[] { Change(Department, PendingExportAttributeChangeType.Update, "Finance") };
        var queued = new[] { Change(Department, PendingExportAttributeChangeType.Update, "Sales") };

        Assert.That(SyncEngine.ChangesNotAlreadyQueued(incoming, queued), Is.EqualTo(incoming));
    }

    [Test]
    public void ChangesNotAlreadyQueued_AClearWhereAValueIsQueued_KeepsTheChange()
    {
        var incoming = new[] { Change(Department, PendingExportAttributeChangeType.Update, value: null) };
        var queued = new[] { Change(Department, PendingExportAttributeChangeType.Update, "Sales") };

        Assert.That(SyncEngine.ChangesNotAlreadyQueued(incoming, queued), Is.EqualTo(incoming));
    }

    [Test]
    public void ChangesNotAlreadyQueued_AClearWhereAClearIsQueued_LeavesTheChangeOut()
    {
        var incoming = new[] { Change(Department, PendingExportAttributeChangeType.Update, value: null) };
        var queued = new[] { Change(Department, PendingExportAttributeChangeType.Update, value: null) };

        Assert.That(SyncEngine.ChangesNotAlreadyQueued(incoming, queued), Is.Empty);
    }

    [Test]
    public void ChangesNotAlreadyQueued_AMultiValuedAddOfAQueuedValue_LeavesItOutAndKeepsTheOtherValue()
    {
        var alice = Change(Member, PendingExportAttributeChangeType.Add, "cn=alice");
        var bob = Change(Member, PendingExportAttributeChangeType.Add, "cn=bob");
        var queued = new[] { Change(Member, PendingExportAttributeChangeType.Add, "cn=alice") };

        Assert.That(SyncEngine.ChangesNotAlreadyQueued([alice, bob], queued), Is.EqualTo(new[] { bob }));
    }

    [Test]
    public void ChangesNotAlreadyQueued_AMultiValuedRemoveOfAValueQueuedAsAnAdd_KeepsTheChange()
    {
        var incoming = new[] { Change(Member, PendingExportAttributeChangeType.Remove, "cn=alice") };
        var queued = new[] { Change(Member, PendingExportAttributeChangeType.Add, "cn=alice") };

        Assert.That(SyncEngine.ChangesNotAlreadyQueued(incoming, queued), Is.EqualTo(incoming));
    }

    [Test]
    public void ChangesNotAlreadyQueued_AMultiValuedReplaceWithAValueQueuedAsAnAdd_KeepsTheChange()
    {
        // A replace drops every other value the attribute holds, which an Add of the same value does not.
        var incoming = new[] { Change(Member, PendingExportAttributeChangeType.Update, "cn=alice") };
        var queued = new[] { Change(Member, PendingExportAttributeChangeType.Add, "cn=alice") };

        Assert.That(SyncEngine.ChangesNotAlreadyQueued(incoming, queued), Is.EqualTo(incoming));
    }

    private static PendingExportAttributeValueChange Change(ConnectedSystemObjectTypeAttribute attribute, PendingExportAttributeChangeType changeType, string? value) =>
        new()
        {
            Id = Guid.NewGuid(),
            Attribute = attribute,
            AttributeId = attribute.Id,
            ChangeType = changeType,
            StringValue = value
        };
}
