// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// Whether an account may already hold what export Synchronisation Rules wrote to it (#3209). An account that exists does; so
/// does one not created yet whose Create may have been sent (attempted, sent and awaiting confirmation, or sent and
/// auto-confirmed away), since coverage changes then have to travel as changes behind the Create. Only an account whose
/// Create is provably unsent holds nothing, because #3195 and #3197 deal with it by editing or cancelling the Create.
/// </summary>
[TestFixture]
public class SyncEngineAccountMayHoldExportedValuesTests
{
    private const int DisplayNameAttributeId = 11;
    private const int EmployeeIdAttributeId = 12;

    // -- MayHoldExportedValues -------------------------------------------------------------------------------------------

    [Test]
    public void MayHoldExportedValues_ANormalAccount_IsTrue() =>
        Assert.That(SyncEngine.MayHoldExportedValues(Account(ConnectedSystemObjectStatus.Normal), pendingExport: null), Is.True);

    [Test]
    public void MayHoldExportedValues_ANormalAccountWhateverItsPendingExport_IsTrue() =>
        Assert.That(SyncEngine.MayHoldExportedValues(Account(ConnectedSystemObjectStatus.Normal), UnsentCreate()), Is.True);

    [Test]
    public void MayHoldExportedValues_AnAccountNotCreatedYetWithAnUnsentCreate_IsFalse() =>
        Assert.That(SyncEngine.MayHoldExportedValues(Account(ConnectedSystemObjectStatus.PendingProvisioning), UnsentCreate()), Is.False);

    [Test]
    public void MayHoldExportedValues_AnAccountNotCreatedYetWithNoPendingExport_IsTrue() =>
        // Its Create was sent and auto-confirmed away.
        Assert.That(SyncEngine.MayHoldExportedValues(Account(ConnectedSystemObjectStatus.PendingProvisioning), pendingExport: null), Is.True);

    [TestCase(PendingExportStatus.Executing)]
    [TestCase(PendingExportStatus.Exported)]
    [TestCase(PendingExportStatus.ExportNotConfirmed)]
    public void MayHoldExportedValues_AnAccountNotCreatedYetWhoseCreateWasSent_IsTrue(PendingExportStatus status) =>
        Assert.That(SyncEngine.MayHoldExportedValues(Account(ConnectedSystemObjectStatus.PendingProvisioning), Create(status)), Is.True);

    [Test]
    public void MayHoldExportedValues_AnAccountNotCreatedYetWhoseCreateWasAttempted_IsTrue()
    {
        var create = UnsentCreate();
        create.LastAttemptedAt = DateTime.UtcNow;
        create.ErrorCount = 1;

        Assert.That(SyncEngine.MayHoldExportedValues(Account(ConnectedSystemObjectStatus.PendingProvisioning), create), Is.True);
    }

    [Test]
    public void MayHoldExportedValues_AnAccountNotCreatedYetWhoseOnlyPendingExportIsAnUpdate_IsTrue() =>
        // Its Create was confirmed away and what is queued now is an Update behind it.
        Assert.That(SyncEngine.MayHoldExportedValues(Account(ConnectedSystemObjectStatus.PendingProvisioning), Create(PendingExportStatus.Pending, PendingExportChangeType.Update)), Is.True);

    [Test]
    public void MayHoldExportedValues_AnObsoleteAccount_IsFalse() =>
        Assert.That(SyncEngine.MayHoldExportedValues(Account(ConnectedSystemObjectStatus.Obsolete), pendingExport: null), Is.False);

    // -- MayHoldValue ----------------------------------------------------------------------------------------------------

    [Test]
    public void MayHoldValue_TheAccountHoldsTheValue_IsTrue() =>
        Assert.That(SyncEngine.MayHoldValue(Account(ConnectedSystemObjectStatus.Normal), pendingExport: null, DisplayNameAttributeId, accountHoldsValue: true), Is.True);

    [Test]
    public void MayHoldValue_ANormalAccountThatHoldsNoValue_IsFalse() =>
        Assert.That(SyncEngine.MayHoldValue(Account(ConnectedSystemObjectStatus.Normal), pendingExport: null, DisplayNameAttributeId, accountHoldsValue: false), Is.False);

    [Test]
    public void MayHoldValue_AnAccountNotCreatedYetWhoseCreateCarriesAValueForTheAttribute_IsTrue()
    {
        var create = Create(PendingExportStatus.Exported);
        create.AttributeValueChanges.Add(Change(DisplayNameAttributeId, "Jane Smith"));

        Assert.That(SyncEngine.MayHoldValue(Account(ConnectedSystemObjectStatus.PendingProvisioning), create, DisplayNameAttributeId, accountHoldsValue: false), Is.True);
    }

    [Test]
    public void MayHoldValue_AnAccountNotCreatedYetWhoseCreateCarriesNoValueForTheAttribute_IsFalse()
    {
        var create = Create(PendingExportStatus.Exported);
        create.AttributeValueChanges.Add(Change(EmployeeIdAttributeId, "EMP001"));

        Assert.That(SyncEngine.MayHoldValue(Account(ConnectedSystemObjectStatus.PendingProvisioning), create, DisplayNameAttributeId, accountHoldsValue: false), Is.False);
    }

    [Test]
    public void MayHoldValue_AnAccountNotCreatedYetWhoseCreateOnlyClearsTheAttribute_IsFalse()
    {
        var create = Create(PendingExportStatus.Exported);
        create.AttributeValueChanges.Add(Change(DisplayNameAttributeId, value: null));

        Assert.That(SyncEngine.MayHoldValue(Account(ConnectedSystemObjectStatus.PendingProvisioning), create, DisplayNameAttributeId, accountHoldsValue: false), Is.False);
    }

    [Test]
    public void MayHoldValue_AnAccountNotCreatedYetWhoseCreateRemovesTheAttribute_IsFalse()
    {
        var create = Create(PendingExportStatus.Exported);
        var removal = Change(DisplayNameAttributeId, "Jane Smith");
        removal.ChangeType = PendingExportAttributeChangeType.RemoveAll;
        create.AttributeValueChanges.Add(removal);

        Assert.That(SyncEngine.MayHoldValue(Account(ConnectedSystemObjectStatus.PendingProvisioning), create, DisplayNameAttributeId, accountHoldsValue: false), Is.False);
    }

    [Test]
    public void MayHoldValue_AnAccountNotCreatedYetWithNoPendingExport_IsTrue() =>
        // The Create was sent and auto-confirmed away, so what it wrote is unknown: it is read as held.
        Assert.That(SyncEngine.MayHoldValue(Account(ConnectedSystemObjectStatus.PendingProvisioning), pendingExport: null, DisplayNameAttributeId, accountHoldsValue: false), Is.True);

    [Test]
    public void MayHoldValue_AnAccountNotCreatedYetWhoseOnlyPendingExportIsAnUpdate_IsTrue() =>
        // The Create was confirmed away and what remains is not a Create, so what the Create wrote is unknown.
        Assert.That(SyncEngine.MayHoldValue(Account(ConnectedSystemObjectStatus.PendingProvisioning),
            Create(PendingExportStatus.Pending, PendingExportChangeType.Update), DisplayNameAttributeId, accountHoldsValue: false), Is.True);

    [Test]
    public void MayHoldValue_AnAccountWithAnotherStatus_IsFalse() =>
        Assert.That(SyncEngine.MayHoldValue(Account(ConnectedSystemObjectStatus.Obsolete), pendingExport: null, DisplayNameAttributeId, accountHoldsValue: false), Is.False);

    private static ConnectedSystemObject Account(ConnectedSystemObjectStatus status) => new()
    {
        Id = Guid.NewGuid(),
        ConnectedSystemId = 1,
        TypeId = 5,
        Status = status,
        MetaverseObjectId = Guid.NewGuid()
    };

    private static PendingExport UnsentCreate() => Create(PendingExportStatus.Pending);

    private static PendingExport Create(PendingExportStatus status, PendingExportChangeType changeType = PendingExportChangeType.Create) => new()
    {
        Id = Guid.NewGuid(),
        ChangeType = changeType,
        Status = status
    };

    private static PendingExportAttributeValueChange Change(int attributeId, string? value) => new()
    {
        Id = Guid.NewGuid(),
        AttributeId = attributeId,
        StringValue = value,
        ChangeType = PendingExportAttributeChangeType.Update
    };
}
