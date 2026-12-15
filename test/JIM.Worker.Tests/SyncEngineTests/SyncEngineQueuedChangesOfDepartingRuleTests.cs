// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// Which queued changes an export Synchronisation Rule leaves behind when its account leaves the rule's scope and the join is
/// kept (#3170). A kept join exports nothing, so the departing rule's own awaiting changes are withdrawn and nobody else's.
/// </summary>
[TestFixture]
public class SyncEngineQueuedChangesOfDepartingRuleTests
{
    private const int DepartingRuleId = 10;
    private const int OtherRuleId = 11;

    [Test]
    public void SelectQueuedChangesOfDepartingRule_PendingAndExportedNotConfirmedChangesOfTheRule_AreSelected()
    {
        var pending = Change(DepartingRuleId, PendingExportAttributeChangeStatus.Pending);
        var unconfirmed = Change(DepartingRuleId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending, pending, unconfirmed);

        var selected = new SyncEngine().SelectQueuedChangesOfDepartingRule(export, DepartingRuleId);

        Assert.That(selected, Is.EquivalentTo(new[] { pending, unconfirmed }));
    }

    [Test]
    public void SelectQueuedChangesOfDepartingRule_ChangesOfAnotherRuleOrNoRule_AreNotSelected()
    {
        var mine = Change(DepartingRuleId, PendingExportAttributeChangeStatus.Pending);
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending,
            mine, Change(OtherRuleId, PendingExportAttributeChangeStatus.Pending), Change(null, PendingExportAttributeChangeStatus.Pending));

        var selected = new SyncEngine().SelectQueuedChangesOfDepartingRule(export, DepartingRuleId);

        Assert.That(selected, Is.EqualTo(new[] { mine }));
    }

    [Test]
    public void SelectQueuedChangesOfDepartingRule_ChangeAlreadyAwaitingConfirmationOfExport_IsNotSelected()
    {
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending,
            Change(DepartingRuleId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation));

        Assert.That(new SyncEngine().SelectQueuedChangesOfDepartingRule(export, DepartingRuleId), Is.Empty);
    }

    [Test]
    public void SelectQueuedChangesOfDepartingRule_ExecutingExport_SelectsNothing()
    {
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Executing,
            Change(DepartingRuleId, PendingExportAttributeChangeStatus.Pending));

        Assert.That(new SyncEngine().SelectQueuedChangesOfDepartingRule(export, DepartingRuleId), Is.Empty);
    }

    [TestCase(PendingExportChangeType.Create)]
    [TestCase(PendingExportChangeType.Delete)]
    public void SelectQueuedChangesOfDepartingRule_CreateOrDeleteExport_SelectsNothing(PendingExportChangeType changeType)
    {
        var export = Export(changeType, PendingExportStatus.Pending, Change(DepartingRuleId, PendingExportAttributeChangeStatus.Pending));

        Assert.That(new SyncEngine().SelectQueuedChangesOfDepartingRule(export, DepartingRuleId), Is.Empty);
    }

    private static PendingExport Export(PendingExportChangeType changeType, PendingExportStatus status, params PendingExportAttributeValueChange[] changes)
    {
        var export = new PendingExport { Id = Guid.NewGuid(), ChangeType = changeType, Status = status };
        foreach (var change in changes)
            export.AttributeValueChanges.Add(change);
        return export;
    }

    private static PendingExportAttributeValueChange Change(int? syncRuleId, PendingExportAttributeChangeStatus status) =>
        new() { Id = Guid.NewGuid(), SyncRuleId = syncRuleId, Status = status };
}
