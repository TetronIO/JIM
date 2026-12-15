// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// Which queued changes are withdrawn when an export Synchronisation Rule stops covering an account while another rule keeps
/// it (#3192): the rule's own awaiting changes, less any that the rule's own recall clear replaces on the same attribute.
/// </summary>
[TestFixture]
public class SyncEngineQueuedChangesWithdrawnForDepartedRuleTests
{
    private const int DepartedRuleId = 10;
    private const int OtherRuleId = 11;
    private const int EmployeeIdAttribute = 1;
    private const int DepartmentAttribute = 2;

    [Test]
    public void SelectQueuedChangesWithdrawnForDepartedRule_NoIncomingChanges_SelectsEveryAwaitingChangeOfTheRule()
    {
        var pending = Change(DepartedRuleId, EmployeeIdAttribute, "a", PendingExportAttributeChangeStatus.Pending);
        var unconfirmed = Change(DepartedRuleId, DepartmentAttribute, "b", PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending, pending, unconfirmed, Change(OtherRuleId, 3, "c", PendingExportAttributeChangeStatus.Pending));

        var withdrawn = SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(export, DepartedRuleId, []);

        Assert.That(withdrawn, Is.EqualTo(new[] { pending, unconfirmed }));
    }

    [Test]
    public void SelectQueuedChangesWithdrawnForDepartedRule_EmptyPendingExport_SelectsNothing()
    {
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending);

        Assert.That(SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(export, DepartedRuleId, []), Is.Empty);
    }

    [Test]
    public void SelectQueuedChangesWithdrawnForDepartedRule_SingleChange_IsSelected()
    {
        var only = Change(DepartedRuleId, EmployeeIdAttribute, "a", PendingExportAttributeChangeStatus.Pending);
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending, only);

        Assert.That(SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(export, DepartedRuleId, []), Is.EqualTo(new[] { only }));
    }

    [Test]
    public void SelectQueuedChangesWithdrawnForDepartedRule_ChangesOfOtherRulesOrNoRule_AreNotSelected()
    {
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending,
            Change(OtherRuleId, EmployeeIdAttribute, "a", PendingExportAttributeChangeStatus.Pending),
            Change(null, DepartmentAttribute, "b", PendingExportAttributeChangeStatus.Pending));

        Assert.That(SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(export, DepartedRuleId, []), Is.Empty);
    }

    [TestCase(PendingExportChangeType.Create, PendingExportStatus.Pending)]
    [TestCase(PendingExportChangeType.Delete, PendingExportStatus.Pending)]
    [TestCase(PendingExportChangeType.Update, PendingExportStatus.Executing)]
    public void SelectQueuedChangesWithdrawnForDepartedRule_CreateDeleteOrExecutingExport_SelectsNothing(PendingExportChangeType changeType, PendingExportStatus status)
    {
        var export = Export(changeType, status, Change(DepartedRuleId, EmployeeIdAttribute, "a", PendingExportAttributeChangeStatus.Pending));

        Assert.That(SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(export, DepartedRuleId, []), Is.Empty);
    }

    [Test]
    public void SelectQueuedChangesWithdrawnForDepartedRule_ChangeAwaitingConfirmation_IsNotSelected()
    {
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending,
            Change(DepartedRuleId, EmployeeIdAttribute, "a", PendingExportAttributeChangeStatus.ExportedPendingConfirmation));

        Assert.That(SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(export, DepartedRuleId, []), Is.Empty);
    }

    [Test]
    public void SelectQueuedChangesWithdrawnForDepartedRule_IncomingClearOnTheSameAttribute_IsSupersededNotWithdrawn()
    {
        var replacedByClear = Change(DepartedRuleId, EmployeeIdAttribute, "a", PendingExportAttributeChangeStatus.Pending);
        var firstTimeValue = Change(DepartedRuleId, DepartmentAttribute, "b", PendingExportAttributeChangeStatus.Pending);
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending, replacedByClear, firstTimeValue);
        var clear = Change(DepartedRuleId, EmployeeIdAttribute, null, PendingExportAttributeChangeStatus.Pending, PendingExportAttributeChangeType.RemoveAll);

        var withdrawn = SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(export, DepartedRuleId, [clear]);

        Assert.That(withdrawn, Is.EqualTo(new[] { firstTimeValue }), "the clear replaces the first change; only the other attribute's value is withdrawn");
    }

    [Test]
    public void SelectQueuedChangesWithdrawnForDepartedRule_IncomingChangeOnAnotherAttribute_DoesNotExcludeAnything()
    {
        var queued = Change(DepartedRuleId, EmployeeIdAttribute, "a", PendingExportAttributeChangeStatus.Pending);
        var export = Export(PendingExportChangeType.Update, PendingExportStatus.Pending, queued);
        var incoming = Change(DepartedRuleId, DepartmentAttribute, null, PendingExportAttributeChangeStatus.Pending, PendingExportAttributeChangeType.RemoveAll);

        Assert.That(SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(export, DepartedRuleId, [incoming]), Is.EqualTo(new[] { queued }));
    }

    [Test]
    public void SelectQueuedChangesWithdrawnForDepartedRule_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(null!, DepartedRuleId, []));
        Assert.Throws<ArgumentNullException>(() => SyncEngine.SelectQueuedChangesWithdrawnForDepartedRule(
            Export(PendingExportChangeType.Update, PendingExportStatus.Pending), DepartedRuleId, null!));
    }

    private static PendingExport Export(PendingExportChangeType changeType, PendingExportStatus status, params PendingExportAttributeValueChange[] changes)
    {
        var export = new PendingExport { Id = Guid.NewGuid(), ChangeType = changeType, Status = status };
        foreach (var change in changes)
            export.AttributeValueChanges.Add(change);
        return export;
    }

    private static PendingExportAttributeValueChange Change(int? syncRuleId, int attributeId, string? value, PendingExportAttributeChangeStatus status,
        PendingExportAttributeChangeType changeType = PendingExportAttributeChangeType.Update) =>
        new() { Id = Guid.NewGuid(), SyncRuleId = syncRuleId, AttributeId = attributeId, StringValue = value, Status = status, ChangeType = changeType };
}
