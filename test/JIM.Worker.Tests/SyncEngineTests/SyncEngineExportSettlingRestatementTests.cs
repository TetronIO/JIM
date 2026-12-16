// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// A change held while an eventually consistent Connected System settles (#3210) has to survive what runs after the
/// import that held it. That import wrote the value from before the export back onto the Connected System Object, so the
/// next export evaluation, and the next Drift Detection, find the change outstanding and state it again. Merged in, the
/// restatement would supersede the held change and be sent a second time, inside the window. These tests pin the rule
/// both of them apply: inside the window a restatement of a change still awaiting confirmation is dropped; a genuinely
/// different change is not; and outside the window, or with no window declared, nothing is dropped.
/// <para>
/// Pure engine tests: the instant the window is measured back from is the caller's to supply, as a cutoff.
/// </para>
/// </summary>
[TestFixture]
public class SyncEngineExportSettlingRestatementTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private static readonly DateTime SynchronisationStartedAt = new(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc);

    private static readonly ConnectedSystemObjectTypeAttribute Department = new()
    {
        Id = 7, Name = "department", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued
    };

    private static readonly ConnectedSystemObjectTypeAttribute Title = new()
    {
        Id = 8, Name = "title", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued
    };

    private static readonly ConnectedSystemObjectTypeAttribute Member = new()
    {
        Id = 9, Name = "member", Type = AttributeDataType.Reference, AttributePlurality = AttributePlurality.MultiValued
    };

    [Test]
    public void WithoutChangesRestatingAHeldChange_RestatementOfAChangeExportedInsideTheWindow_IsDropped()
    {
        var held = Exported(Department, "Engineering", TimeSpan.FromMinutes(2));
        var restatement = Evaluated(Department, "Engineering");
        var genuine = Evaluated(Title, "Engineer");

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(new List<PendingExportAttributeValueChange> { restatement, genuine }, [held], Cutoff());

        Assert.That(kept, Is.EqualTo(new[] { genuine }), "the restatement is no change at all; the other change is staged");
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_DifferentValueForAChangeExportedInsideTheWindow_IsKept()
    {
        var held = Exported(Department, "Engineering", TimeSpan.FromMinutes(2));
        var newer = Evaluated(Department, "Research");

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(new List<PendingExportAttributeValueChange> { newer }, [held], Cutoff());

        Assert.That(kept, Is.EqualTo(new[] { newer }), "a genuinely new value supersedes the held one and is sent");
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_RestatementOfAMemberAdditionExportedInsideTheWindow_IsDropped()
    {
        var grace = Guid.NewGuid().ToString();
        var held = Exported(Member, null, TimeSpan.FromMinutes(2), PendingExportAttributeChangeType.Add, grace);
        var restatement = Evaluated(Member, null, PendingExportAttributeChangeType.Add, grace);
        var anotherMember = Evaluated(Member, null, PendingExportAttributeChangeType.Add, Guid.NewGuid().ToString());

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(new List<PendingExportAttributeValueChange> { restatement, anotherMember }, [held], Cutoff());

        Assert.That(kept, Is.EqualTo(new[] { anotherMember }), "the member already sent is not added again; another member is");
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_RemovalOfAMemberWhoseAdditionIsHeld_IsKept()
    {
        var grace = Guid.NewGuid().ToString();
        var held = Exported(Member, null, TimeSpan.FromMinutes(2), PendingExportAttributeChangeType.Add, grace);
        var removal = Evaluated(Member, null, PendingExportAttributeChangeType.Remove, grace);

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(new List<PendingExportAttributeValueChange> { removal }, [held], Cutoff());

        Assert.That(kept, Is.EqualTo(new[] { removal }), "the opposite change is a change, not a restatement");
    }

    [TestCase(11, TestName = "WithoutChangesRestatingAHeldChange_RestatementOfAChangeExportedBeforeTheWindow_IsKept")]
    [TestCase(10, TestName = "WithoutChangesRestatingAHeldChange_RestatementOfAChangeExportedExactlyOneWindowAgo_IsKept")]
    public void WithoutChangesRestatingAHeldChange_RestatementOfAChangeNoLongerInsideTheWindow_IsKept(int exportedMinutesAgo)
    {
        var existing = Exported(Department, "Engineering", TimeSpan.FromMinutes(exportedMinutesAgo));
        var incoming = new List<PendingExportAttributeValueChange> { Evaluated(Department, "Engineering") };

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(incoming, [existing], Cutoff());

        Assert.That(kept, Is.SameAs(incoming), "once the window has passed the change is judged as it always was, and may be staged again");
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_ConnectorDeclaresNoWindow_KeepsTheRestatement()
    {
        var existing = Exported(Department, "Engineering", TimeSpan.FromMinutes(2));
        var incoming = new List<PendingExportAttributeValueChange> { Evaluated(Department, "Engineering") };

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(incoming, [existing], exportSettlingCutoff: null);

        Assert.That(kept, Is.SameAs(incoming), "no window, no hold: every other Connector behaves as before");
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_ChangeAlreadyReportedNotConfirmed_KeepsTheRestatement()
    {
        // An import outside the window reported it and queued it to be sent again; that verdict stands.
        var existing = Exported(Department, "Engineering", TimeSpan.FromMinutes(2));
        existing.Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;
        var incoming = new List<PendingExportAttributeValueChange> { Evaluated(Department, "Engineering") };

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(incoming, [existing], Cutoff());

        Assert.That(kept, Is.SameAs(incoming));
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_ChangeWithNoRecordOfWhenItWasExported_KeepsTheRestatement()
    {
        var existing = Exported(Department, "Engineering", exportedBeforeSynchronisation: null);
        var incoming = new List<PendingExportAttributeValueChange> { Evaluated(Department, "Engineering") };

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(incoming, [existing], Cutoff());

        Assert.That(kept, Is.SameAs(incoming), "a change that cannot be shown to be inside the window is not held");
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_ChangeNotYetExported_KeepsTheRestatement()
    {
        var existing = Evaluated(Department, "Engineering");
        var incoming = new List<PendingExportAttributeValueChange> { Evaluated(Department, "Engineering") };

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(incoming, [existing], Cutoff());

        Assert.That(kept, Is.SameAs(incoming), "a change still queued is merged as it always was");
    }

    /// <summary>
    /// The holds that came before this one do not depend on a window, and gain nothing from one being declared: a change
    /// awaiting an Initial Password is held however long ago it was written.
    /// </summary>
    [Test]
    public void WithoutChangesRestatingAHeldChange_ChangeAwaitingAnInitialPasswordExportedBeforeTheWindow_IsStillHeld()
    {
        var held = Exported(Department, "Engineering", TimeSpan.FromHours(3));
        held.AwaitsInitialPassword = true;
        var restatement = Evaluated(Department, "Engineering");

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(new List<PendingExportAttributeValueChange> { restatement }, [held], Cutoff());

        Assert.That(kept, Is.Empty);
    }

    /// <summary>
    /// A reference is resolved when it is exported: from then on the change names the object in the Connected System,
    /// and carries its anchor as text. An evaluation names the Metaverse Object. They are the same reference once the
    /// caller says which Metaverse Object the named object is joined to.
    /// </summary>
    [Test]
    public void WithoutChangesRestatingAHeldChange_RestatementOfAMemberAdditionResolvedAtExport_IsDroppedByTheMetaverseObjectItsObjectIsJoinedTo()
    {
        var graceInTheTarget = Guid.NewGuid();
        var graceInTheMetaverse = Guid.NewGuid();
        var held = ExportedResolved(Member, graceInTheTarget, "CN=Grace,OU=Users,DC=target,DC=local");
        var restatement = Evaluated(Member, null, PendingExportAttributeChangeType.Add, graceInTheMetaverse.ToString());
        var anotherMember = Evaluated(Member, null, PendingExportAttributeChangeType.Add, Guid.NewGuid().ToString());
        var joins = new Dictionary<Guid, Guid> { [graceInTheTarget] = graceInTheMetaverse };

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(
            new List<PendingExportAttributeValueChange> { restatement, anotherMember }, [held], Cutoff(), joins);

        Assert.That(kept, Is.EqualTo(new[] { anotherMember }), "the member already sent is not added again; another member is");
    }

    /// <summary>Drift Detection states a correction by attribute id alone, with no attribute to say it is multi-valued.</summary>
    [Test]
    public void WithoutChangesRestatingAHeldChange_CorrectionNamingItsAttributeByIdAlone_IsDroppedAsARestatement()
    {
        var graceInTheTarget = Guid.NewGuid();
        var graceInTheMetaverse = Guid.NewGuid();
        var held = ExportedResolved(Member, graceInTheTarget, "CN=Grace,OU=Users,DC=target,DC=local");
        var correction = Evaluated(Member, null, PendingExportAttributeChangeType.Add, graceInTheMetaverse.ToString());
        correction.Attribute = null!;
        var joins = new Dictionary<Guid, Guid> { [graceInTheTarget] = graceInTheMetaverse };

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(new List<PendingExportAttributeValueChange> { correction }, [held], Cutoff(), joins);

        Assert.That(kept, Is.Empty);
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_RemovalOfAMemberWhoseResolvedAdditionIsHeld_IsKept()
    {
        var graceInTheTarget = Guid.NewGuid();
        var graceInTheMetaverse = Guid.NewGuid();
        var held = ExportedResolved(Member, graceInTheTarget, "CN=Grace,OU=Users,DC=target,DC=local");
        var removal = Evaluated(Member, null, PendingExportAttributeChangeType.Remove, graceInTheMetaverse.ToString());
        var joins = new Dictionary<Guid, Guid> { [graceInTheTarget] = graceInTheMetaverse };

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(new List<PendingExportAttributeValueChange> { removal }, [held], Cutoff(), joins);

        Assert.That(kept, Is.EqualTo(new[] { removal }), "the opposite change is a change, not a restatement");
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_ResolvedReferenceWhoseJoinIsNotKnown_KeepsTheChange()
    {
        var held = ExportedResolved(Member, Guid.NewGuid(), "CN=Grace,OU=Users,DC=target,DC=local");
        var incoming = new List<PendingExportAttributeValueChange>
        {
            Evaluated(Member, null, PendingExportAttributeChangeType.Add, Guid.NewGuid().ToString())
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncEngine.WithoutChangesRestatingAHeldChange(incoming, [held], Cutoff()), Is.EqualTo(incoming),
                "with no joins given, a change naming a Metaverse Object is not taken for the held reference");
            Assert.That(SyncEngine.WithoutChangesRestatingAHeldChange(incoming, [held], Cutoff(), new Dictionary<Guid, Guid>()), Is.EqualTo(incoming),
                "nor when the referenced object is joined to nothing");
        }
    }

    [Test]
    public void WithoutChangesRestatingAHeldChange_ReferenceAwaitingAnInitialPassword_IsNotMatchedThroughTheJoins()
    {
        // The joins serve the settling hold alone: the earlier holds compare exactly as they always did.
        var graceInTheTarget = Guid.NewGuid();
        var graceInTheMetaverse = Guid.NewGuid();
        var held = ExportedResolved(Member, graceInTheTarget, "CN=Grace,OU=Users,DC=target,DC=local", TimeSpan.FromHours(3));
        held.AwaitsInitialPassword = true;
        var incoming = new List<PendingExportAttributeValueChange>
        {
            Evaluated(Member, null, PendingExportAttributeChangeType.Add, graceInTheMetaverse.ToString())
        };

        var kept = SyncEngine.WithoutChangesRestatingAHeldChange(incoming, [held], Cutoff(),
            new Dictionary<Guid, Guid> { [graceInTheTarget] = graceInTheMetaverse });

        Assert.That(kept, Is.EqualTo(incoming));
    }

    [Test]
    public void GetReferencedObjectsHeldForSettling_ListsTheObjectsNamedByReferencesExportedInsideTheWindow()
    {
        var insideTheWindow = Guid.NewGuid();
        var beforeTheWindow = Guid.NewGuid();
        var reported = ExportedResolved(Member, Guid.NewGuid(), "CN=Linus,OU=Users,DC=target,DC=local");
        reported.Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed;
        PendingExportAttributeValueChange[] existing =
        [
            ExportedResolved(Member, insideTheWindow, "CN=Grace,OU=Users,DC=target,DC=local"),
            ExportedResolved(Member, beforeTheWindow, "CN=Ada,OU=Users,DC=target,DC=local", TimeSpan.FromMinutes(11)),
            reported,
            Exported(Department, "Engineering", TimeSpan.FromMinutes(2))
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncEngine.GetReferencedObjectsHeldForSettling(existing, Cutoff()), Is.EquivalentTo(new[] { insideTheWindow }));
            Assert.That(SyncEngine.GetReferencedObjectsHeldForSettling(existing, exportSettlingCutoff: null), Is.Empty,
                "a Connector that declares no window holds nothing, so nothing is asked");
        }
    }

    [Test]
    public void GetReferencedObjectsHeldForSettling_GivenTheIncomingChanges_ListsOnlyReferencesTheyCouldRestate()
    {
        var grace = Guid.NewGuid();
        PendingExportAttributeValueChange[] existing = [ExportedResolved(Member, grace, "CN=Grace,OU=Users,DC=target,DC=local")];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncEngine.GetReferencedObjectsHeldForSettling(existing, Cutoff(), [Evaluated(Department, "Engineering")]), Is.Empty,
                "no incoming change names a Metaverse Object for the attribute, so there is nothing to compare");
            Assert.That(SyncEngine.GetReferencedObjectsHeldForSettling(existing, Cutoff(),
                    [Evaluated(Member, null, PendingExportAttributeChangeType.Add, Guid.NewGuid().ToString())]),
                Is.EquivalentTo(new[] { grace }));
        }
    }

    /// <summary>The cutoff a synchronisation that started at <see cref="SynchronisationStartedAt"/> judges with.</summary>
    private static DateTime? Cutoff() => SyncEngine.GetExportSettlingCutoff(Window, SynchronisationStartedAt);

    /// <summary>A change already sent and awaiting its confirming import, last exported that long before the synchronisation.</summary>
    private static PendingExportAttributeValueChange Exported(ConnectedSystemObjectTypeAttribute attribute, string? value,
        TimeSpan? exportedBeforeSynchronisation, PendingExportAttributeChangeType changeType = PendingExportAttributeChangeType.Update,
        string? reference = null)
    {
        var change = Evaluated(attribute, value, changeType, reference);
        change.Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation;
        change.ExportAttemptCount = 1;
        change.LastExportedAt = exportedBeforeSynchronisation.HasValue ? SynchronisationStartedAt - exportedBeforeSynchronisation.Value : null;
        return change;
    }

    /// <summary>
    /// A reference change as export resolution leaves it: naming the referenced object in the Connected System, carrying
    /// that object's anchor as text, and no longer naming the Metaverse Object.
    /// </summary>
    private static PendingExportAttributeValueChange ExportedResolved(ConnectedSystemObjectTypeAttribute attribute, Guid referencedObjectId,
        string anchor, TimeSpan? exportedBeforeSynchronisation = null)
    {
        var change = Exported(attribute, anchor, exportedBeforeSynchronisation ?? TimeSpan.FromMinutes(2), PendingExportAttributeChangeType.Add);
        change.ResolvedReferenceCsoId = referencedObjectId;
        return change;
    }

    /// <summary>A change as an evaluation states it: queued, never sent.</summary>
    private static PendingExportAttributeValueChange Evaluated(ConnectedSystemObjectTypeAttribute attribute, string? value,
        PendingExportAttributeChangeType changeType = PendingExportAttributeChangeType.Update, string? reference = null) => new()
    {
        Id = Guid.NewGuid(),
        AttributeId = attribute.Id,
        Attribute = attribute,
        ChangeType = changeType,
        StringValue = value,
        UnresolvedReferenceValue = reference,
        Status = PendingExportAttributeChangeStatus.Pending
    };
}
