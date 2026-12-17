// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// The rule for an exported change an import found not confirmed (#3247): every import that still does not show it
/// reports it again, whichever Connector, whether or not the import returns its object, and the Pending Export counts how
/// many imports in a row have done so and since when. The count ends when an import confirms what was exported or a new
/// value supersedes it; a hold neither counts nor ends it, and nothing here sends anything.
/// <para>
/// Pure engine and model tests: the instant an import began reading is the caller's to supply.
/// </para>
/// </summary>
[TestFixture]
public class SyncEngineNotConfirmedRunTests
{
    private const int DepartmentAttributeId = 7;
    private const int TitleAttributeId = 8;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private static readonly DateTime FirstImport = new(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime SecondImport = FirstImport.AddHours(1);
    private static readonly DateTime ThirdImport = FirstImport.AddHours(2);

    private SyncEngine _engine = null!;

    [SetUp]
    public void SetUp()
    {
        _engine = new SyncEngine();
    }

    // -- An object the import did not return ---------------------------------------------------------------------------

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeFoundNotConfirmed_ConnectorDeclaresNoWindow_ReportsItAgain()
    {
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, exportSettlingCutoff: null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.EqualTo(new[] { change }), "every import that does not show it reports it again");
            Assert.That(result.ConfirmedChanges, Is.Empty, "the import did not read the object, so it confirms nothing");
            Assert.That(change.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(change.ExportAttemptCount, Is.EqualTo(1), "reporting it again consumes no attempt");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(result.PendingExportToUpdate, Is.SameAs(pendingExport), "the Pending Export is persisted with its count");
        }
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeFoundNotConfirmed_ConnectorDeclaresAWindow_ReportsItAgainNotHeld()
    {
        // A change an import already found not confirmed is past any settling window: only a change no import has judged
        // since it was sent is held.
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed, exportedBeforeImport: TimeSpan.FromMinutes(2));
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, SyncEngine.GetExportSettlingCutoff(Window, FirstImport));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.EqualTo(new[] { change }));
            Assert.That(result.HeldForSettlingChanges, Is.Empty);
        }
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ConnectorDeclaresNoWindow_ReportsTheChangeFoundNotConfirmedAndLeavesTheOneAwaitingAlone()
    {
        var (pendingExport, notConfirmed) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var awaiting = AddChange(pendingExport, TitleAttributeId, "title", PendingExportAttributeChangeStatus.ExportedPendingConfirmation);
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, exportSettlingCutoff: null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.EqualTo(new[] { notConfirmed }));
            Assert.That(awaiting.Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation),
                "absence from an import of a Connector with no window says nothing of a change no import has judged");
        }
    }

    [Test]
    public void JudgeChangesAwaitingConfirmationNotReconciled_ChangeFoundNotConfirmedHeldForAnInitialPassword_IsLeftToItsOwnJudge()
    {
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        change.AwaitsInitialPassword = true;
        var result = new PendingExportReconciliationResult();

        _engine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, exportSettlingCutoff: null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.Empty);
            Assert.That(result.PendingExportToUpdate, Is.Null);
        }
    }

    [Test]
    public void IsFoundNotConfirmed_OnlyAChangeFoundNotConfirmedWithNoJudgeOfItsOwn_IsTrue()
    {
        var (_, notConfirmed) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var (_, awaiting) = Arrange(PendingExportAttributeChangeStatus.ExportedPendingConfirmation);
        var (_, password) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        password.AwaitsInitialPassword = true;
        var (_, exchange) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        exchange.AwaitsExchange = true;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncEngine.IsFoundNotConfirmed(notConfirmed), Is.True);
            Assert.That(SyncEngine.IsFoundNotConfirmed(awaiting), Is.False);
            Assert.That(SyncEngine.IsFoundNotConfirmed(password), Is.False);
            Assert.That(SyncEngine.IsFoundNotConfirmed(exchange), Is.False);
        }
    }

    // -- Counting the run --------------------------------------------------------------------------------------------

    [Test]
    public void TrackNotConfirmedRun_ImportsInARowReportTheChange_CountsEachAndKeepsTheFirstDate()
    {
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);

        foreach (var importStartedAt in new[] { FirstImport, SecondImport, ThirdImport })
            SyncEngine.TrackNotConfirmedRun(pendingExport, Retried(change), importStartedAt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExport.NotConfirmedCount, Is.EqualTo(3));
            Assert.That(pendingExport.NotConfirmedSince, Is.EqualTo(FirstImport));
            Assert.That(pendingExport.LastNotConfirmedAt, Is.EqualTo(ThirdImport));
        }
    }

    [Test]
    public void TrackNotConfirmedRun_AnImportConfirmsTheChangeAndThePendingExportStays_EndsTheRun()
    {
        // The confirmed change is gone; what is left has not been sent yet, so nothing exported is unconfirmed.
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        AddChange(pendingExport, TitleAttributeId, "title", PendingExportAttributeChangeStatus.Pending);
        SyncEngine.TrackNotConfirmedRun(pendingExport, Retried(change), FirstImport);
        SyncEngine.TrackNotConfirmedRun(pendingExport, Retried(change), SecondImport);
        pendingExport.AttributeValueChanges.Remove(change);
        var confirmed = new PendingExportReconciliationResult { PendingExportToUpdate = pendingExport };
        confirmed.ConfirmedChanges.Add(change);

        var changed = SyncEngine.TrackNotConfirmedRun(pendingExport, confirmed, ThirdImport);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.True);
            Assert.That(pendingExport.NotConfirmedCount, Is.Zero);
            Assert.That(pendingExport.NotConfirmedSince, Is.Null);
            Assert.That(pendingExport.LastNotConfirmedAt, Is.Null);
        }
    }

    [Test]
    public void TrackNotConfirmedRun_EveryUnconfirmedChangeIsHeld_NeitherCountsNorEndsTheRun()
    {
        // Sent again, the change awaits its first judgement once more, and an import inside the settling window holds it.
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        SyncEngine.TrackNotConfirmedRun(pendingExport, Retried(change), FirstImport);
        change.Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation;
        var held = new PendingExportReconciliationResult();
        held.HeldForSettlingChanges.Add(change);

        var changed = SyncEngine.TrackNotConfirmedRun(pendingExport, held, SecondImport);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.False);
            Assert.That(pendingExport.NotConfirmedCount, Is.EqualTo(1));
            Assert.That(pendingExport.NotConfirmedSince, Is.EqualTo(FirstImport));
            Assert.That(pendingExport.LastNotConfirmedAt, Is.EqualTo(FirstImport));
        }
    }

    [Test]
    public void TrackNotConfirmedRun_NothingReportedAndNoRun_ChangesNothing()
    {
        var (pendingExport, _) = Arrange(PendingExportAttributeChangeStatus.Pending);

        Assert.That(SyncEngine.TrackNotConfirmedRun(pendingExport, new PendingExportReconciliationResult(), FirstImport), Is.False);
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ThenTrackNotConfirmedRun_AFurtherImportThatStillDoesNotShowTheChange_CountsAgain()
    {
        // The object the import returned still holds the earlier value, so the change an import already found not
        // confirmed is reported again, with one more import in the run.
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        pendingExport.Status = PendingExportStatus.ExportNotConfirmed;
        pendingExport.RecordNotConfirmedImport(FirstImport);
        var cso = new ConnectedSystemObject { Id = pendingExport.ConnectedSystemObjectId!.Value, ConnectedSystemId = 1 };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { AttributeId = DepartmentAttributeId, Attribute = change.Attribute!, StringValue = "Research" });
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result);
        SyncEngine.TrackNotConfirmedRun(pendingExport, result, SecondImport);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RetryChanges, Is.EqualTo(new[] { change }));
            Assert.That(pendingExport.NotConfirmedCount, Is.EqualTo(2));
            Assert.That(pendingExport.NotConfirmedSince, Is.EqualTo(FirstImport));
            Assert.That(result.PendingExportToUpdate, Is.SameAs(pendingExport));
        }
    }

    [Test]
    public void ReconcileCsoAgainstPendingExport_ThenTrackNotConfirmedRun_AnImportShowsTheChange_ConfirmsItWithTheRun()
    {
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        pendingExport.Status = PendingExportStatus.ExportNotConfirmed;
        pendingExport.RecordNotConfirmedImport(FirstImport);
        var cso = new ConnectedSystemObject { Id = pendingExport.ConnectedSystemObjectId!.Value, ConnectedSystemId = 1 };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { AttributeId = DepartmentAttributeId, Attribute = change.Attribute!, StringValue = "Engineering" });
        var result = new PendingExportReconciliationResult();

        _engine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result);
        SyncEngine.TrackNotConfirmedRun(pendingExport, result, SecondImport);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConfirmedChanges, Is.EqualTo(new[] { change }), "confirmed without being sent again");
            Assert.That(result.PendingExportDeleted, Is.True);
            Assert.That(pendingExport.NotConfirmedCount, Is.Zero);
        }
    }

    // -- A new value supersedes the change ---------------------------------------------------------------------------

    [Test]
    public void MergeAttributeChangesIntoPendingExport_ANewValueSupersedesTheOnlyChangeFoundNotConfirmed_EndsTheRun()
    {
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        pendingExport.RecordNotConfirmedImport(FirstImport);
        var newValue = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(), AttributeId = DepartmentAttributeId, Attribute = change.Attribute, ChangeType = PendingExportAttributeChangeType.Update,
            StringValue = "Finance", Status = PendingExportAttributeChangeStatus.Pending
        };

        _engine.MergeAttributeChangesIntoPendingExport(pendingExport, [newValue]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExport.AttributeValueChanges, Is.EqualTo(new[] { newValue }));
            Assert.That(pendingExport.NotConfirmedCount, Is.Zero, "the run described a change that is gone");
            Assert.That(pendingExport.NotConfirmedSince, Is.Null);
        }
    }

    [Test]
    public void MergeAttributeChangesIntoPendingExport_AnotherChangeFoundNotConfirmedSurvives_KeepsTheRun()
    {
        var (pendingExport, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        AddChange(pendingExport, TitleAttributeId, "title", PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        pendingExport.RecordNotConfirmedImport(FirstImport);
        var newValue = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(), AttributeId = DepartmentAttributeId, Attribute = change.Attribute, ChangeType = PendingExportAttributeChangeType.Update,
            StringValue = "Finance", Status = PendingExportAttributeChangeStatus.Pending
        };

        _engine.MergeAttributeChangesIntoPendingExport(pendingExport, [newValue]);

        Assert.That(pendingExport.NotConfirmedCount, Is.EqualTo(1), "the title still awaits an import that shows it");
    }

    [Test]
    public void ContinueNotConfirmedRunOf_TheReplacementCarriesAChangeFoundNotConfirmed_ContinuesTheRun()
    {
        var (replaced, change) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        replaced.RecordNotConfirmedImport(FirstImport);
        replaced.RecordNotConfirmedImport(SecondImport);
        var replacement = new PendingExport { Id = Guid.NewGuid(), AttributeValueChanges = [SyncEngine.CarryOverSurvivingChange(change)] };

        replacement.ContinueNotConfirmedRunOf(replaced);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacement.NotConfirmedCount, Is.EqualTo(2));
            Assert.That(replacement.NotConfirmedSince, Is.EqualTo(FirstImport));
            Assert.That(replacement.LastNotConfirmedAt, Is.EqualTo(SecondImport));
        }
    }

    [Test]
    public void ContinueNotConfirmedRunOf_TheReplacementCarriesOnlyNewValues_StartsWithNoRun()
    {
        var (replaced, _) = Arrange(PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        replaced.RecordNotConfirmedImport(FirstImport);
        var replacement = new PendingExport { Id = Guid.NewGuid() };
        AddChange(replacement, DepartmentAttributeId, "department", PendingExportAttributeChangeStatus.Pending);

        replacement.ContinueNotConfirmedRunOf(replaced);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacement.NotConfirmedCount, Is.Zero);
            Assert.That(replacement.NotConfirmedSince, Is.Null);
        }
    }

    private static PendingExportReconciliationResult Retried(PendingExportAttributeValueChange change)
    {
        var result = new PendingExportReconciliationResult();
        result.RetryChanges.Add(change);
        return result;
    }

    /// <summary>
    /// A Pending Export asserting "Engineering" for <c>department</c>, in the given status, last exported
    /// <paramref name="exportedBeforeImport"/> (default an hour) before the first import began reading.
    /// </summary>
    private static (PendingExport PendingExport, PendingExportAttributeValueChange Change) Arrange(PendingExportAttributeChangeStatus status,
        TimeSpan? exportedBeforeImport = null)
    {
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = 1,
            ConnectedSystemObjectId = Guid.NewGuid(),
            ChangeType = PendingExportChangeType.Update,
            Status = status == PendingExportAttributeChangeStatus.Pending ? PendingExportStatus.Pending : PendingExportStatus.Exported
        };
        return (pendingExport, AddChange(pendingExport, DepartmentAttributeId, "department", status, exportedBeforeImport));
    }

    private static PendingExportAttributeValueChange AddChange(PendingExport pendingExport, int attributeId, string attributeName,
        PendingExportAttributeChangeStatus status, TimeSpan? exportedBeforeImport = null)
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
            Status = status,
            ExportAttemptCount = status == PendingExportAttributeChangeStatus.Pending ? 0 : 1,
            LastExportedAt = status == PendingExportAttributeChangeStatus.Pending ? null : FirstImport - (exportedBeforeImport ?? TimeSpan.FromHours(1))
        };
        pendingExport.AttributeValueChanges.Add(change);
        return change;
    }
}
