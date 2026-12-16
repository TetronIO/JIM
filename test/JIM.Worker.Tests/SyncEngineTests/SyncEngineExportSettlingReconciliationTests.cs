// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// The confirming-import rule for a change exported to an eventually consistent Connected System (#3210): its Connector
/// declares a settling window, and an import that does not show a change last exported inside that window holds it,
/// neither reporting it as unconfirmed nor queuing it to be sent again. Outside the window, and for every Connector that
/// declares none, the change is judged exactly as it always was (#2119).
/// <para>
/// Pure engine tests: the instant the window is measured back from is the caller's to supply, as a cutoff.
/// </para>
/// </summary>
[TestFixture]
public class SyncEngineExportSettlingReconciliationTests
{
    private const int DepartmentAttributeId = 7;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private static readonly DateTime ImportStartedAt = new(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc);

    private SyncEngine _engine = null!;

    [SetUp]
    public void SetUp()
    {
        _engine = new SyncEngine();
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_UnconfirmedChangeExportedInsideTheWindow_HoldsItUnchanged()
    {
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HeldForSettlingChanges, Is.EqualTo(new[] { change }));
            Assert.That(result.RetryChanges, Is.Empty, "a change still inside the window is not queued to be sent again");
            Assert.That(result.ConfirmedChanges, Is.Empty);
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
            Assert.That(change.LastImportedValue, Is.Null, "nothing about a held change is rewritten");
            Assert.That(change.ExportAttemptCount, Is.EqualTo(1), "a hold consumes no attempt");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported), "the Pending Export keeps its status, so nothing is sent");
            Assert.That(pendingExport.AttributeValueChanges, Does.Contain(change));
            Assert.That(result.PendingExportDeleted, Is.False);
            Assert.That(result.HasChanges, Is.False, "a hold changes nothing, so there is nothing to persist");
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_UnconfirmedChangeExportedBeforeTheWindow_RetriesAsToday()
    {
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromMinutes(11));
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff());

        AssertRetriedAsToday(result, pendingExport, change);
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_UnconfirmedChangeExportedExactlyOneWindowAgo_RetriesIt()
    {
        // A real mismatch is reported one window later than it was before the hold existed, and no later.
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: Window);
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff());

        AssertRetriedAsToday(result, pendingExport, change);
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ConnectorDeclaresNoWindow_RetriesAsToday()
    {
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromSeconds(5));
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: null);

        AssertRetriedAsToday(result, pendingExport, change);
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_CallerPassesNoCutoff_RetriesAsToday()
    {
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromSeconds(5));
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result);

        AssertRetriedAsToday(result, pendingExport, change);
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ChangeWithNoRecordOfWhenItWasExported_RetriesAsToday()
    {
        // With no time to measure from, the change cannot be shown to be inside the window, so it is not held.
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: null);
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff());

        AssertRetriedAsToday(result, pendingExport, change);
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ChangeInsideTheWindowTheImportShows_ConfirmsIt()
    {
        var (cso, pendingExport, change) = Arrange(importedValue: "Engineering", exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConfirmedChanges, Is.EqualTo(new[] { change }));
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
            Assert.That(result.PendingExportDeleted, Is.True, "the only change is confirmed, so the Pending Export is done");
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_HeldChangeALaterImportInsideTheWindowShows_ConfirmsIt()
    {
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromMinutes(2));
        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, new PendingExportReconciliationResult(), exportSettlingCutoff: Cutoff());

        // Three minutes on, still inside the window, the Connected System has caught up.
        cso.AttributeValues.Single().StringValue = "Engineering";
        var later = new PendingExportReconciliationResult();
        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, later, exportSettlingCutoff: Cutoff(ImportStartedAt.AddMinutes(3)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(later.ConfirmedChanges, Is.EqualTo(new[] { change }));
            Assert.That(later.HeldForSettlingChanges, Is.Empty);
            Assert.That(later.PendingExportDeleted, Is.True);
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_HeldChangeStillMissingAfterTheWindow_IsReportedAndRetried()
    {
        // The hold never gives a change up (#2119): once the window has passed, an import that still does not show it
        // reports it and queues it to be sent again.
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromMinutes(2));
        var held = new PendingExportReconciliationResult();
        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, held, exportSettlingCutoff: Cutoff());
        Assert.That(held.HeldForSettlingChanges, Is.EqualTo(new[] { change }));

        var afterTheWindow = new PendingExportReconciliationResult();
        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, afterTheWindow, exportSettlingCutoff: Cutoff(ImportStartedAt.AddMinutes(9)));

        AssertRetriedAsToday(afterTheWindow, pendingExport, change);
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ChangeAlreadyReportedAsNotConfirmed_IsNotPutBackOnHold()
    {
        // The hold keeps a change awaiting confirmation; it does not withdraw a report an earlier import made.
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromMinutes(2));
        change.Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;
        pendingExport.Status = PendingExportStatus.ExportNotConfirmed;
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff());

        AssertRetriedAsToday(result, pendingExport, change);
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_HeldChangeBesideAConfirmedOne_PersistsTheConfirmationAndKeepsTheHold()
    {
        var (cso, pendingExport, held) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromMinutes(2));
        var titleAttribute = new ConnectedSystemObjectTypeAttribute { Id = 8, Name = "jobTitle", Type = AttributeDataType.Text };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { AttributeId = 8, Attribute = titleAttribute, StringValue = "Engineer" });
        var confirmed = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(), AttributeId = 8, Attribute = titleAttribute, ChangeType = PendingExportAttributeChangeType.Update,
            StringValue = "Engineer", Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation, ExportAttemptCount = 1,
            LastExportedAt = held.LastExportedAt
        };
        pendingExport.AttributeValueChanges.Add(confirmed);
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, exportSettlingCutoff: Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConfirmedChanges, Is.EqualTo(new[] { confirmed }));
            Assert.That(result.HeldForSettlingChanges, Is.EqualTo(new[] { held }));
            Assert.That(result.RetryChanges, Is.Empty);
            Assert.That(pendingExport.AttributeValueChanges, Is.EqualTo(new[] { held }));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported), "nothing is left to send while the change is held");
            Assert.That(result.PendingExportToUpdate, Is.SameAs(pendingExport));
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ChangeAwaitingInitialPasswordInsideTheWindow_IsHeldForThePassword()
    {
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromMinutes(2));
        change.AwaitsInitialPassword = true;
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result,
            metaverseObjectIdsOwedPassword: new HashSet<Guid> { cso.MetaverseObjectId!.Value }, exportSettlingCutoff: Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HeldChanges, Is.EqualTo(new[] { change }), "the Initial Password hold keeps its precedence");
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ChangeAwaitingInitialPasswordNoLongerOwedInsideTheWindow_IsReleasedAsToday()
    {
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromMinutes(2));
        change.AwaitsInitialPassword = true;
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result,
            metaverseObjectIdsOwedPassword: new HashSet<Guid>(), exportSettlingCutoff: Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ReleasedChanges, Is.EqualTo(new[] { change }));
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.Pending));
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ChangeAwaitingExchangeInsideTheWindow_IsHeldForExchange()
    {
        var (cso, pendingExport, change) = Arrange(importedValue: "Sales", exportedBeforeImport: TimeSpan.FromMinutes(2));
        change.AwaitsExchange = true;
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result,
            connectedSystemObjectIdsWithExchangeChange: new HashSet<Guid> { cso.Id }, exportSettlingCutoff: Cutoff());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HeldForExchangeChanges, Is.EqualTo(new[] { change }), "the Exchange hold keeps its precedence");
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
        }
    }

    [TestCase(null)]
    [TestCase(0)]
    [TestCase(-5)]
    public void GetExportSettlingCutoff_NoWindowToSpeakOf_IsNull(int? windowMinutes)
    {
        var window = windowMinutes.HasValue ? TimeSpan.FromMinutes(windowMinutes.Value) : (TimeSpan?)null;

        Assert.That(SyncEngine.GetExportSettlingCutoff(window, ImportStartedAt), Is.Null);
    }

    [Test]
    public void GetExportSettlingCutoff_DeclaredWindow_IsThatLongBeforeTheInstantGiven()
    {
        Assert.That(SyncEngine.GetExportSettlingCutoff(Window, ImportStartedAt), Is.EqualTo(ImportStartedAt.AddMinutes(-10)));
    }

    // An exported Create a complete read did not list is judged by when it was last sent: the latest LastExportedAt of
    // its changes awaiting confirmation.
    [TestCase(2, true)]
    [TestCase(11, false)]
    public void IsExportedCreateInsideExportSettlingWindow_FollowsWhenTheCreateWasLastSent(int sentMinutesBeforeImport, bool expected)
    {
        var (_, pendingExport, _) = Arrange("Sales", TimeSpan.FromMinutes(sentMinutesBeforeImport));
        pendingExport.ChangeType = PendingExportChangeType.Create;

        Assert.That(SyncEngine.IsExportedCreateInsideExportSettlingWindow(pendingExport, Cutoff()), Is.EqualTo(expected));
    }

    [Test]
    public void IsExportedCreateInsideExportSettlingWindow_NoRecordOfWhenItWasSent_IsFalse()
    {
        var (_, pendingExport, _) = Arrange("Sales", exportedBeforeImport: null);
        pendingExport.ChangeType = PendingExportChangeType.Create;

        Assert.That(SyncEngine.IsExportedCreateInsideExportSettlingWindow(pendingExport, Cutoff()), Is.False);
    }

    [Test]
    public void IsExportedCreateInsideExportSettlingWindow_ConnectorDeclaresNoWindow_IsFalse()
    {
        var (_, pendingExport, _) = Arrange("Sales", TimeSpan.FromSeconds(5));
        pendingExport.ChangeType = PendingExportChangeType.Create;

        Assert.That(SyncEngine.IsExportedCreateInsideExportSettlingWindow(pendingExport, exportSettlingCutoff: null), Is.False);
    }

    [Test]
    public void IsExportedCreateInsideExportSettlingWindow_ChangeAlreadyReportedNotConfirmed_DoesNotHoldTheCreate()
    {
        // A change an earlier import reported keeps that report; only a change still awaiting its first verdict can hold.
        var (_, pendingExport, change) = Arrange("Sales", TimeSpan.FromMinutes(2));
        pendingExport.ChangeType = PendingExportChangeType.Create;
        change.Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;

        Assert.That(SyncEngine.IsExportedCreateInsideExportSettlingWindow(pendingExport, Cutoff()), Is.False);
    }

    private static void AssertRetriedAsToday(PendingExportReconciliationResult result, PendingExport pendingExport,
        PendingExportAttributeValueChange change)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.EqualTo(new[] { change }));
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(change.LastImportedValue, Is.EqualTo("Sales"));
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(result.PendingExportToUpdate, Is.SameAs(pendingExport));
            Assert.That(result.HasChanges, Is.True);
        }
    }

    /// <summary>The cutoff an import that began reading at <paramref name="importStartedAt"/> judges with.</summary>
    private static DateTime? Cutoff(DateTime? importStartedAt = null) =>
        SyncEngine.GetExportSettlingCutoff(Window, importStartedAt ?? ImportStartedAt);

    /// <summary>
    /// A Connected System Object whose confirming import returned <paramref name="importedValue"/> for <c>department</c>,
    /// and its Pending Export asserting "Engineering", last exported <paramref name="exportedBeforeImport"/> before the
    /// import began reading (null for a change with no record of when it was exported).
    /// </summary>
    private static (ConnectedSystemObject Cso, PendingExport PendingExport, PendingExportAttributeValueChange Change) Arrange(
        string importedValue, TimeSpan? exportedBeforeImport)
    {
        var attribute = new ConnectedSystemObjectTypeAttribute
        {
            Id = DepartmentAttributeId, Name = "department", Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        };
        var cso = new ConnectedSystemObject { Id = Guid.NewGuid(), ConnectedSystemId = 1, MetaverseObjectId = Guid.NewGuid() };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            AttributeId = DepartmentAttributeId, Attribute = attribute, StringValue = importedValue
        });

        var change = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            AttributeId = DepartmentAttributeId,
            Attribute = attribute,
            ChangeType = PendingExportAttributeChangeType.Update,
            StringValue = "Engineering",
            Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
            ExportAttemptCount = 1,
            LastExportedAt = exportedBeforeImport.HasValue ? ImportStartedAt - exportedBeforeImport.Value : null
        };
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = 1,
            ConnectedSystemObjectId = cso.Id,
            ChangeType = PendingExportChangeType.Update,
            Status = PendingExportStatus.Exported,
            AttributeValueChanges = [change]
        };
        return (cso, pendingExport, change);
    }
}
