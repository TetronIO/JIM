// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// The rule for a change exported to an eventually consistent Connected System whose object the import did not return, or
/// whose attribute the import could not read (#3224). Every import judges every change held for settling: inside the
/// Connector's window it is held, and the first import after the window marks it not confirmed, to be reported and sent
/// again. A change the import did not read is never confirmed, since what JIM holds for it is what the export wrote.
/// <para>
/// Pure engine tests: the instant the window is measured back from is the caller's to supply, as a cutoff.
/// </para>
/// </summary>
[TestFixture]
public class SyncEngineExportSettlingNotReturnedTests
{
    private const int DepartmentAttributeId = 7;
    private const int TitleAttributeId = 8;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private static readonly DateTime ImportStartedAt = new(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc);

    private SyncEngine _engine = null!;

    [SetUp]
    public void SetUp()
    {
        _engine = new SyncEngine();
    }

    // -- An object the import did not return --------------------------------------------------------------------------

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeExportedInsideTheWindow_HoldsItUnchanged()
    {
        var (pendingExport, change) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HeldForSettlingChanges, Is.EqualTo(new[] { change }));
            Assert.That(result.RetryChanges, Is.Empty, "a change still inside the window is not queued to be sent again");
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(change.ExportAttemptCount, Is.EqualTo(1), "a hold consumes no attempt");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported), "the Pending Export keeps its status, so nothing is sent");
            Assert.That(result.PendingExportToUpdate, Is.Null, "a hold changes nothing, so there is nothing to persist");
            Assert.That(result.HasChanges, Is.False);
        }
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeExportedBeforeTheWindow_MarksItNotConfirmedToBeSentAgain()
    {
        var (pendingExport, change) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(11));
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.EqualTo(new[] { change }));
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
            Assert.That(result.ConfirmedChanges, Is.Empty);
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(change.LastImportedValue, Is.Null, "the import read no value of the object, so none is recorded as the last imported");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(result.PendingExportToUpdate, Is.SameAs(pendingExport));
            Assert.That(result.HasChanges, Is.True);
        }
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeExportedExactlyOneWindowAgo_MarksItNotConfirmed()
    {
        var (pendingExport, change) = Arrange(exportedBeforeImport: Window);
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        Assert.That(result.RetryChanges, Is.EqualTo(new[] { change }), "the hold lasts for the window and no longer");
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ConnectorDeclaresNoWindow_JudgesNothing()
    {
        // Absence from the import of a Connector with no window says nothing, as it always has.
        var (pendingExport, change) = Arrange(exportedBeforeImport: TimeSpan.FromHours(3));
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, exportSettlingCutoff: null);

        AssertLeftAlone(result, pendingExport, change);
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeNeverConfirmed_EvenWhenTheObjectHoldsTheExportedValue()
    {
        // What JIM holds for the object includes the value the export itself wrote there, so it proves nothing. The
        // method is not even given the object.
        var (pendingExport, change) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConfirmedChanges, Is.Empty);
            Assert.That(result.PendingExportToDelete, Is.Null);
            Assert.That(pendingExport.AttributeValueChanges, Does.Contain(change));
        }
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_OneChangeInsideTheWindowAndOneOutside_HoldsTheOneAndRetriesTheOther()
    {
        var (pendingExport, department) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(11));
        var title = AddChange(pendingExport, TitleAttributeId, "title", exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.EqualTo(new[] { department }));
            Assert.That(result.HeldForSettlingChanges, Is.EqualTo(new[] { title }));
            Assert.That(title.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(result.PendingExportToUpdate, Is.SameAs(pendingExport));
        }
    }

    [TestCase(PendingExportStatus.Parked)]
    [TestCase(PendingExportStatus.Executing)]
    public void JudgeChangesAwaitingConfirmationNotReconciled_PendingExportReconciliationLeavesAlone_IsLeftAlone(PendingExportStatus status)
    {
        var (pendingExport, change) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(11));
        pendingExport.Status = status;
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.Empty);
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(pendingExport.Status, Is.EqualTo(status));
            Assert.That(result.PendingExportToUpdate, Is.Null);
        }
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeHeldUntilAnInitialPasswordIsDelivered_IsLeftToItsOwnJudge()
    {
        var (pendingExport, change) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(11));
        change.AwaitsInitialPassword = true;
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        AssertLeftAlone(result, pendingExport, change);
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeAwaitingExchange_IsLeftToItsOwnJudge()
    {
        var (pendingExport, change) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(11));
        change.AwaitsExchange = true;
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        AssertLeftAlone(result, pendingExport, change);
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeNotSentYet_IsLeftAlone()
    {
        // A change an import found not confirmed is judged again by every import (#3247; SyncEngineNotConfirmedRunTests).
        const PendingExportAttributeChangeStatus status = PendingExportAttributeChangeStatus.Pending;
        var (pendingExport, change) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(11));
        change.Status = status;
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.Empty);
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
            Assert.That(change.Status, Is.EqualTo(status));
            Assert.That(result.PendingExportToUpdate, Is.Null);
        }
    }

    // -- A Create no import has confirmed is judged whole -------------------------------------------------------------

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_CreateWithAnyChangeInsideTheWindow_HoldsEveryChange()
    {
        // The object was created by the latest of them, so one change sent inside the window holds the creation.
        var (pendingExport, department) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(11));
        pendingExport.ChangeType = PendingExportChangeType.Create;
        var title = AddChange(pendingExport, TitleAttributeId, "title", exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HeldForSettlingChanges, Is.EqualTo(new[] { department, title }));
            Assert.That(result.RetryChanges, Is.Empty);
            Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported));
            Assert.That(result.PendingExportToUpdate, Is.Null);
        }
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_CreateSentBeforeTheWindow_MarksEveryChangeToBeSentAgainStillAsACreate()
    {
        var (pendingExport, department) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(11));
        pendingExport.ChangeType = PendingExportChangeType.Create;
        var title = AddChange(pendingExport, TitleAttributeId, "title", exportedBeforeImport: TimeSpan.FromMinutes(12));
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.EqualTo(new[] { department, title }));
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
            Assert.That(pendingExport.AttributeValueChanges.Select(c => c.Status), Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "nothing shows the object exists, so the retry goes out as a Create");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(result.PendingExportToUpdate, Is.SameAs(pendingExport));
        }
    }

    // -- An attribute the import could not read -----------------------------------------------------------------------

    [Test]
    public void ReconcileCsoAgainstPendingExport_ChangeToAnAttributeTheImportCouldNotRead_InsideTheWindow_IsHeldNotConfirmed()
    {
        // The object holds the exported value only because the export wrote it there: the import read nothing of it.
        var (cso, pendingExport, change) = ArrangeWithObject(heldValue: "Engineering", exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff(),
            unreadableAttributeIds: new HashSet<int> { DepartmentAttributeId });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConfirmedChanges, Is.Empty, "what JIM already held is not what the import read");
            Assert.That(result.HeldForSettlingChanges, Is.EqualTo(new[] { change }));
            Assert.That(result.RetryChanges, Is.Empty);
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported));
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ChangeToAnAttributeTheImportCouldNotRead_OutsideTheWindow_IsNotConfirmedAndSentAgain()
    {
        var (cso, pendingExport, change) = ArrangeWithObject(heldValue: "Engineering", exportedBeforeImport: TimeSpan.FromMinutes(11));
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff(),
            unreadableAttributeIds: new HashSet<int> { DepartmentAttributeId });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConfirmedChanges, Is.Empty);
            Assert.That(result.RetryChanges, Is.EqualTo(new[] { change }));
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_AnotherAttributeCouldNotBeRead_ChangeTheImportShowsIsConfirmed()
    {
        var (cso, pendingExport, change) = ArrangeWithObject(heldValue: "Engineering", exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff(),
            unreadableAttributeIds: new HashSet<int> { TitleAttributeId });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConfirmedChanges, Is.EqualTo(new[] { change }));
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
            Assert.That(result.PendingExportDeleted, Is.True);
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_EveryAttributeWasRead_ChangeTheObjectHoldsIsConfirmedAsToday()
    {
        var (cso, pendingExport, change) = ArrangeWithObject(heldValue: "Engineering", exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff(), unreadableAttributeIds: null);

        Assert.That(result.ConfirmedChanges, Is.EqualTo(new[] { change }));
    }

    // -- Which changes an import judges for settling ------------------------------------------------------------------

    [Test]
    public void IsAwaitingConfirmationForSettling_ExportedChangeNoImportHasJudged_IsTrue()
    {
        var (_, change) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(2));

        Assert.That(SyncEngine.IsAwaitingConfirmationForSettling(change), Is.True);
    }

    [Test]
    public void IsAwaitingConfirmationForSettling_ChangeWithAJudgeOfItsOwnOrNotAwaiting_IsFalse()
    {
        var (_, password) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(2));
        password.AwaitsInitialPassword = true;
        var (_, exchange) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(2));
        exchange.AwaitsExchange = true;
        var (_, reported) = Arrange(exportedBeforeImport: TimeSpan.FromMinutes(2));
        reported.Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncEngine.IsAwaitingConfirmationForSettling(password), Is.False);
            Assert.That(SyncEngine.IsAwaitingConfirmationForSettling(exchange), Is.False);
            Assert.That(SyncEngine.IsAwaitingConfirmationForSettling(reported), Is.False);
        }
    }

    private static void AssertLeftAlone(PendingExportReconciliationResult result, PendingExport pendingExport, PendingExportAttributeValueChange change)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.Empty);
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported));
            Assert.That(result.PendingExportToUpdate, Is.Null);
            Assert.That(result.HasChanges, Is.False);
        }
    }

    /// <summary>The cutoff an import that began reading at <see cref="ImportStartedAt"/> judges with.</summary>
    private static DateTime? Cutoff() => SyncEngine.GetExportSettlingCutoff(Window, ImportStartedAt);

    /// <summary>
    /// A Pending Export asserting "Engineering" for <c>department</c>, last exported
    /// <paramref name="exportedBeforeImport"/> before the import began reading, on an object the import did not return.
    /// </summary>
    private static (PendingExport PendingExport, PendingExportAttributeValueChange Change) Arrange(TimeSpan exportedBeforeImport)
    {
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = 1,
            ConnectedSystemObjectId = Guid.NewGuid(),
            ChangeType = PendingExportChangeType.Update,
            Status = PendingExportStatus.Exported
        };
        return (pendingExport, AddChange(pendingExport, DepartmentAttributeId, "department", exportedBeforeImport));
    }

    /// <summary>The same Pending Export with its object, which holds <paramref name="heldValue"/> for <c>department</c>.</summary>
    private static (ConnectedSystemObject Cso, PendingExport PendingExport, PendingExportAttributeValueChange Change) ArrangeWithObject(
        string heldValue, TimeSpan exportedBeforeImport)
    {
        var (pendingExport, change) = Arrange(exportedBeforeImport);
        var cso = new ConnectedSystemObject { Id = pendingExport.ConnectedSystemObjectId!.Value, ConnectedSystemId = 1 };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            AttributeId = DepartmentAttributeId, Attribute = change.Attribute!, StringValue = heldValue
        });
        return (cso, pendingExport, change);
    }

    private static PendingExportAttributeValueChange AddChange(PendingExport pendingExport, int attributeId, string attributeName, TimeSpan exportedBeforeImport)
    {
        var change = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            AttributeId = attributeId,
            Attribute = new ConnectedSystemObjectTypeAttribute
            {
                Id = attributeId, Name = attributeName, Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued
            },
            ChangeType = PendingExportAttributeChangeType.Update,
            StringValue = "Engineering",
            Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
            ExportAttemptCount = 1,
            LastExportedAt = ImportStartedAt - exportedBeforeImport
        };
        pendingExport.AttributeValueChanges.Add(change);
        return change;
    }
}
