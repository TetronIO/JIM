// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Sync;

namespace JIM.InMemoryData.Tests;

/// <summary>
/// Parity of the in-memory provider with PostgreSQL for the synchronisation-pending mark (#2092) and the selections
/// it feeds: the Delta Synchronisation predicate is strict, as the production query is; the mark selects an object
/// whatever its timestamps; the Full Synchronisation loader flags unchanged objects exactly as the production loader
/// does; the writers set the mark, the system-wide reference pass among them (#3205); and the clear honours the
/// row-version guard. Without these, workflow tests run against selections production never makes.
/// </summary>
[TestFixture]
public class SyncRepositorySynchronisationPendingTests
{
    private SyncRepository _repo = null!;

    private const int CsId = 1;

    [SetUp]
    public void SetUp()
    {
        _repo = new SyncRepository();
    }

    private static ConnectedSystemObject Cso(DateTime created, DateTime? lastUpdated = null, Guid? metaverseObjectId = null,
        bool synchronisationPending = false) => new()
    {
        Id = Guid.NewGuid(),
        ConnectedSystemId = CsId,
        TypeId = 100,
        ExternalIdAttributeId = 10,
        Status = ConnectedSystemObjectStatus.Normal,
        Created = created,
        LastUpdated = lastUpdated,
        MetaverseObjectId = metaverseObjectId,
        SynchronisationPending = synchronisationPending,
        AttributeValues = []
    };

    /// <summary>
    /// As the production statement (#3334): the objects sharing a record with an object the Delta Synchronisation selects
    /// are marked, and only they; the selected object, an object whose record no selected object shares, and an object
    /// with no record are left as they are. Marking a partner draws in no partner of its own.
    /// </summary>
    [Test]
    public async Task MarkSharedMatchPartnersSynchronisationPendingAsync_MarksOnlyThePartnersOfASelectedObjectAsync()
    {
        var watermark = DateTime.UtcNow.AddMinutes(-5);
        var person = Guid.NewGuid();
        var otherPerson = Guid.NewGuid();
        ConnectedSystemObject WithRecord(Guid? record, DateTime? lastUpdated)
        {
            var cso = Cso(created: watermark.AddHours(-1), lastUpdated: lastUpdated);
            cso.SharedMatchMetaverseObjectId = record;
            _repo.SeedConnectedSystemObject(cso);
            return cso;
        }

        var trigger = WithRecord(person, DateTime.UtcNow);
        var partner = WithRecord(person, null);
        var unrelated = WithRecord(otherPerson, watermark.AddHours(-1));
        var unrelatedPartner = WithRecord(otherPerson, watermark.AddHours(-1));
        var noRecord = WithRecord(null, watermark.AddHours(-1));

        var marked = await _repo.MarkSharedMatchPartnersSynchronisationPendingAsync(CsId, watermark);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(marked, Is.EqualTo(1));
            Assert.That(partner.SynchronisationPending, Is.True, "the partner of the selected object");
            Assert.That(trigger.SynchronisationPending, Is.False, "the selected object is left as it is");
            Assert.That(unrelated.SynchronisationPending || unrelatedPartner.SynchronisationPending, Is.False, "no selected object shares their record");
            Assert.That(noRecord.SynchronisationPending, Is.False);
            Assert.That(await _repo.MarkSharedMatchPartnersSynchronisationPendingAsync(CsId, watermark), Is.Zero,
                "a partner marked already is selected, so nothing is marked again");
        }
    }

    /// <summary>The shared-match record (#3334) is set and cleared per object, and the write moves the row version.</summary>
    [Test]
    public async Task UpdateConnectedSystemObjectSharedMatchesAsync_SetsAndClearsTheRecordAsync()
    {
        var a = Cso(created: DateTime.UtcNow.AddHours(-1));
        var b = Cso(created: DateTime.UtcNow.AddHours(-1));
        b.SharedMatchMetaverseObjectId = Guid.NewGuid();
        _repo.SeedConnectedSystemObject(a);
        _repo.SeedConnectedSystemObject(b);
        var person = Guid.NewGuid();
        var versionBefore = a.xmin;

        await _repo.UpdateConnectedSystemObjectSharedMatchesAsync(new Dictionary<Guid, Guid?> { [a.Id] = person, [b.Id] = null, [Guid.NewGuid()] = person });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(a.SharedMatchMetaverseObjectId, Is.EqualTo(person));
            Assert.That(b.SharedMatchMetaverseObjectId, Is.Null);
            Assert.That(a.xmin, Is.Not.EqualTo(versionBefore), "the write moves the row version, as PostgreSQL's does");
        }
    }

    /// <summary>
    /// Deleting an object clears every other object's link to it and marks the object left holding the value (#3205),
    /// as <c>ConnectedSystemObjectDeletionSql</c> does: a group whose member the source deleted without reporting the
    /// group is then selected by the next Delta Synchronisation, which nothing else would make it.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task DeleteConnectedSystemObjects_ObjectHoldingAReferenceToTheDeletedObject_IsMarkedAndSelectedAsync(bool byId)
    {
        var watermark = DateTime.UtcNow.AddMinutes(-5);
        var member = Cso(created: watermark.AddHours(-1));
        var group = Cso(created: watermark.AddHours(-1));
        var memberValue = new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), AttributeId = 20, ReferenceValueId = member.Id, UnresolvedReferenceValue = "member-identifier",
            ResolvedReferenceMetaverseObjectId = Guid.NewGuid()
        };
        group.AttributeValues.Add(memberValue);
        var bystander = Cso(created: watermark.AddHours(-1));
        _repo.SeedConnectedSystemObject(member);
        _repo.SeedConnectedSystemObject(group);
        _repo.SeedConnectedSystemObject(bystander);
        var versionBefore = group.xmin;

        if (byId)
            await _repo.DeleteConnectedSystemObjectsByIdsAsync([member.Id]);
        else
            await _repo.DeleteConnectedSystemObjectsAsync([member]);

        var page = await _repo.GetConnectedSystemObjectsModifiedSinceAsync(CsId, watermark, 1, 10, afterId: Guid.Empty);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(memberValue.ReferenceValueId, Is.Null, "the link to the deleted object is cleared");
            Assert.That(memberValue.ResolvedReferenceMetaverseObjectId, Is.Null, "with what a page load resolved for it");
            Assert.That(memberValue.UnresolvedReferenceValue, Is.EqualTo("member-identifier"), "the identifier it was imported as stays");
            Assert.That(group.SynchronisationPending, Is.True, "the object left holding the value is marked");
            Assert.That(group.xmin, Is.Not.EqualTo(versionBefore), "and its row version moves, so a clear guarded by an earlier read leaves the mark");
            Assert.That(bystander.SynchronisationPending, Is.False, "an object holding no reference to it is not");
            Assert.That(page.Results.Select(cso => cso.Id), Is.EquivalentTo(new[] { group.Id }), "so the next Delta Synchronisation selects it");
        }
    }

    /// <summary>
    /// Objects deleted together that refer to each other are not marked: there is nothing left of them to process.
    /// </summary>
    [Test]
    public async Task DeleteConnectedSystemObjects_DeletedObjectsReferringToEachOther_MarksNeitherAsync()
    {
        var watermark = DateTime.UtcNow.AddMinutes(-5);
        var manager = Cso(created: watermark.AddHours(-1));
        var report = Cso(created: watermark.AddHours(-1));
        report.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = 21, ReferenceValueId = manager.Id, UnresolvedReferenceValue = "manager-identifier" });
        _repo.SeedConnectedSystemObject(manager);
        _repo.SeedConnectedSystemObject(report);

        await _repo.DeleteConnectedSystemObjectsAsync([manager, report]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.SynchronisationPending, Is.False);
            Assert.That(await _repo.GetConnectedSystemObjectModifiedSinceCountAsync(CsId, watermark), Is.Zero);
        }
    }

    #region The reference pass links a kept identifier and marks its holder (#3205)

    private const int UserTypeId = 100;
    private const int GroupTypeId = 101;
    private const int UserExternalIdAttributeId = 10;
    private const int GroupExternalIdAttributeId = 30;
    private const int GroupDnAttributeId = 31;
    private const int MemberAttributeId = 20;

    /// <summary>
    /// A user and a group Object Type, each identified by an External ID of the given data type; the group has a member
    /// reference, which declares its target Object Type only where one is given.
    /// </summary>
    private void SeedUserAndGroupTypes(AttributeDataType externalIdType, int? memberReferencesTypeId = null, bool groupHasTextSecondaryExternalId = false)
    {
        _repo.SeedObjectType(new ConnectedSystemObjectType
        {
            Id = UserTypeId,
            Name = "user",
            ConnectedSystemId = CsId,
            Attributes = [new ConnectedSystemObjectTypeAttribute { Id = UserExternalIdAttributeId, Name = "id", Type = externalIdType, IsExternalId = true }]
        });

        var group = new ConnectedSystemObjectType
        {
            Id = GroupTypeId,
            Name = "group",
            ConnectedSystemId = CsId,
            Attributes =
            [
                new ConnectedSystemObjectTypeAttribute { Id = GroupExternalIdAttributeId, Name = "id", Type = externalIdType, IsExternalId = true },
                new ConnectedSystemObjectTypeAttribute { Id = MemberAttributeId, Name = "member", Type = AttributeDataType.Reference, ReferencedObjectTypeId = memberReferencesTypeId }
            ]
        };
        if (groupHasTextSecondaryExternalId)
            group.Attributes.Add(new ConnectedSystemObjectTypeAttribute { Id = GroupDnAttributeId, Name = "dn", Type = AttributeDataType.Text, IsSecondaryExternalId = true });
        _repo.SeedObjectType(group);
    }

    /// <summary>An unmarked object of the given type, holding the External ID given in the column its data type is stored in.</summary>
    private static ConnectedSystemObject Identified(int typeId, int externalIdAttributeId, AttributeDataType externalIdType, string externalId)
    {
        var cso = Cso(created: DateTime.UtcNow.AddHours(-1));
        cso.TypeId = typeId;
        cso.ExternalIdAttributeId = externalIdAttributeId;
        var value = new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = externalIdAttributeId };
        switch (externalIdType)
        {
            case AttributeDataType.Guid:
                value.GuidValue = Guid.Parse(externalId);
                break;
            case AttributeDataType.Number:
                value.IntValue = int.Parse(externalId, CultureInfo.InvariantCulture);
                break;
            case AttributeDataType.LongNumber:
                value.LongValue = long.Parse(externalId, CultureInfo.InvariantCulture);
                break;
            case AttributeDataType.Decimal:
                value.DecimalValue = decimal.Parse(externalId, CultureInfo.InvariantCulture);
                break;
            default:
                value.StringValue = externalId;
                break;
        }

        cso.AttributeValues.Add(value);
        return cso;
    }

    private static ConnectedSystemObjectAttributeValue Member(string heldAs, Guid? referenceValueId = null) => new()
    {
        Id = Guid.NewGuid(),
        AttributeId = MemberAttributeId,
        UnresolvedReferenceValue = heldAs,
        ReferenceValueId = referenceValueId
    };

    /// <summary>
    /// A group keeps the identifier of a member whose object was deleted. When an object carrying that External ID
    /// exists again, the system-wide reference pass links the kept identifier to it and marks the group, as the
    /// PostgreSQL pass does: the import that creates the restored member saves nothing of the group, so nothing else
    /// would link the value or have a Delta Synchronisation select the group. The identifier is compared as its
    /// External ID's data type compares, and a value that already holds a link is left pointing where it points.
    /// </summary>
    [TestCase(AttributeDataType.Guid, "5f0c3a8e-2f0b-4f55-9d55-6a4f6f1f1c01", "5F0C3A8E-2F0B-4F55-9D55-6A4F6F1F1C01", "7a1d9c2e-0b3f-4c66-8e77-1b2c3d4e5f02", "9b2e0d3f-1c4a-4d77-9f88-2c3d4e5f6a03")]
    [TestCase(AttributeDataType.Text, "Leaver-01", "leaver-01", "stayer-01", "group-01")]
    [TestCase(AttributeDataType.Number, "42", " 42 ", "43", "44")]
    [TestCase(AttributeDataType.LongNumber, "9000000042", "9000000042", "9000000043", "9000000044")]
    [TestCase(AttributeDataType.Decimal, "12.50", "12.5", "13.5", "14.5")]
    public async Task FixupCrossBatchReferenceIds_KeptIdentifierNamingAnObjectByExternalId_IsLinkedAndItsHolderMarkedAsync(
        AttributeDataType externalIdType, string externalId, string heldAs, string otherExternalId, string groupExternalId)
    {
        SeedUserAndGroupTypes(externalIdType);
        var watermark = DateTime.UtcNow.AddMinutes(-5);
        var restored = Identified(UserTypeId, UserExternalIdAttributeId, externalIdType, externalId);
        var other = Identified(UserTypeId, UserExternalIdAttributeId, externalIdType, otherExternalId);
        var group = Identified(GroupTypeId, GroupExternalIdAttributeId, externalIdType, groupExternalId);
        var kept = Member(heldAs);
        var alreadyLinked = Member(heldAs, referenceValueId: other.Id);
        group.AttributeValues.Add(kept);
        group.AttributeValues.Add(alreadyLinked);
        var bystander = Cso(created: watermark.AddHours(-1));
        foreach (var cso in new[] { restored, other, group, bystander })
            _repo.SeedConnectedSystemObject(cso);
        var groupVersion = group.xmin;
        var bystanderVersion = bystander.xmin;

        var resolved = await _repo.FixupCrossBatchReferenceIdsAsync(CsId);

        var page = await _repo.GetConnectedSystemObjectsModifiedSinceAsync(CsId, watermark, 1, 10, afterId: Guid.Empty);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(1));
            Assert.That(kept.ReferenceValueId, Is.EqualTo(restored.Id), "the kept identifier is linked to the object carrying that External ID");
            Assert.That(kept.UnresolvedReferenceValue, Is.EqualTo(heldAs), "and stays as it was imported");
            Assert.That(alreadyLinked.ReferenceValueId, Is.EqualTo(other.Id), "a value already holding a link is never re-pointed");
            Assert.That(group.SynchronisationPending, Is.True, "the object holding the linked value is marked");
            Assert.That(group.xmin, Is.Not.EqualTo(groupVersion), "and its row version moves, so a clear guarded by an earlier read leaves the mark");
            Assert.That(bystander.SynchronisationPending, Is.False, "an object holding no such value is not");
            Assert.That(bystander.xmin, Is.EqualTo(bystanderVersion));
            Assert.That(page.Results.Select(cso => cso.Id), Is.EquivalentTo(new[] { group.Id }), "so the next Delta Synchronisation selects the holder");
        }
    }

    /// <summary>
    /// An identifier objects of two Object Types carry is ambiguous unless the reference declares its target Object
    /// Type (#1285): the pass does not guess between them, as the import does not, and marks nothing it did not link.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task FixupCrossBatchReferenceIds_ExternalIdCarriedByTwoObjectTypes_IsLinkedOnlyWhereTheTargetIsDeclaredAsync(bool targetDeclared)
    {
        SeedUserAndGroupTypes(AttributeDataType.Text, memberReferencesTypeId: targetDeclared ? UserTypeId : null);
        var user = Identified(UserTypeId, UserExternalIdAttributeId, AttributeDataType.Text, "shared-01");
        var namesake = Identified(GroupTypeId, GroupExternalIdAttributeId, AttributeDataType.Text, "shared-01");
        var group = Identified(GroupTypeId, GroupExternalIdAttributeId, AttributeDataType.Text, "group-01");
        var member = Member("shared-01");
        group.AttributeValues.Add(member);
        foreach (var cso in new[] { user, namesake, group })
            _repo.SeedConnectedSystemObject(cso);
        var groupVersion = group.xmin;

        var resolved = await _repo.FixupCrossBatchReferenceIdsAsync(CsId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(targetDeclared ? 1 : 0));
            Assert.That(member.ReferenceValueId, Is.EqualTo(targetDeclared ? user.Id : (Guid?)null));
            Assert.That(group.SynchronisationPending, Is.EqualTo(targetDeclared));
            Assert.That(group.xmin != groupVersion, Is.EqualTo(targetDeclared), "the row version moves only with the mark");
        }
    }

    /// <summary>
    /// A reference whose Object Type is resolved by Secondary External ID (a text one, and no declared target) is not
    /// looked up by External ID, as the import does not look it up that way: a DN that happens to equal some object's
    /// External ID names nothing.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIds_ReferenceResolvedBySecondaryExternalId_IsNotLookedUpByExternalIdAsync()
    {
        SeedUserAndGroupTypes(AttributeDataType.Text, groupHasTextSecondaryExternalId: true);
        var user = Identified(UserTypeId, UserExternalIdAttributeId, AttributeDataType.Text, "user-01");
        var group = Identified(GroupTypeId, GroupExternalIdAttributeId, AttributeDataType.Text, "group-01");
        var member = Member("user-01");
        group.AttributeValues.Add(member);
        _repo.SeedConnectedSystemObject(user);
        _repo.SeedConnectedSystemObject(group);

        var resolved = await _repo.FixupCrossBatchReferenceIdsAsync(CsId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.Zero);
            Assert.That(member.ReferenceValueId, Is.Null);
            Assert.That(group.SynchronisationPending, Is.False);
        }
    }

    /// <summary>
    /// The holder is marked however its value was linked: a kept DN linked by Secondary External ID changes what the
    /// object flows just as much.
    /// </summary>
    [Test]
    public async Task FixupCrossBatchReferenceIds_KeptIdentifierLinkedBySecondaryExternalId_MarksItsHolderAsync()
    {
        const int userDnAttributeId = 11;
        const string dn = "CN=Leaver,OU=People,DC=test";
        SeedUserAndGroupTypes(AttributeDataType.Guid, groupHasTextSecondaryExternalId: true);
        _repo.ObjectTypes[UserTypeId].Attributes.Add(
            new ConnectedSystemObjectTypeAttribute { Id = userDnAttributeId, Name = "dn", Type = AttributeDataType.Text, IsSecondaryExternalId = true });
        var restored = Identified(UserTypeId, UserExternalIdAttributeId, AttributeDataType.Guid, Guid.NewGuid().ToString());
        restored.SecondaryExternalIdAttributeId = userDnAttributeId;
        restored.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { Id = Guid.NewGuid(), AttributeId = userDnAttributeId, StringValue = dn });
        var group = Identified(GroupTypeId, GroupExternalIdAttributeId, AttributeDataType.Guid, Guid.NewGuid().ToString());
        var member = Member(dn.ToUpperInvariant());
        group.AttributeValues.Add(member);
        _repo.SeedConnectedSystemObject(restored);
        _repo.SeedConnectedSystemObject(group);
        var groupVersion = group.xmin;

        var resolved = await _repo.FixupCrossBatchReferenceIdsAsync(CsId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(1));
            Assert.That(member.ReferenceValueId, Is.EqualTo(restored.Id));
            Assert.That(group.SynchronisationPending, Is.True);
            Assert.That(group.xmin, Is.Not.EqualTo(groupVersion));
            Assert.That(restored.SynchronisationPending, Is.False, "the object named is not marked by the link");
        }
    }

    #endregion

    [Test]
    public async Task GetConnectedSystemObjectModifiedSinceCountAsync_TimestampEqualToTheWatermark_IsNotCountedAsync()
    {
        // PostgreSQL selects Created > watermark OR LastUpdated > watermark: an object last written at the instant the
        // watermark records was processed by the run that wrote it.
        var watermark = DateTime.UtcNow.AddMinutes(-5);
        _repo.SeedConnectedSystemObject(Cso(created: watermark.AddHours(-1), lastUpdated: watermark));
        _repo.SeedConnectedSystemObject(Cso(created: watermark));

        var count = await _repo.GetConnectedSystemObjectModifiedSinceCountAsync(CsId, watermark);
        var page = await _repo.GetConnectedSystemObjectsModifiedSinceAsync(CsId, watermark, 1, 10, afterId: Guid.Empty);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(count, Is.Zero);
            Assert.That(page.Results, Is.Empty);
        }
    }

    [Test]
    public async Task GetConnectedSystemObjectsModifiedSinceAsync_MarkedObjectWithOldTimestamps_IsSelectedAsync()
    {
        var watermark = DateTime.UtcNow.AddMinutes(-5);
        var marked = Cso(created: watermark.AddHours(-2), lastUpdated: watermark.AddHours(-1), synchronisationPending: true);
        _repo.SeedConnectedSystemObject(marked);
        _repo.SeedConnectedSystemObject(Cso(created: watermark.AddHours(-2)));

        var count = await _repo.GetConnectedSystemObjectModifiedSinceCountAsync(CsId, watermark);
        var page = await _repo.GetConnectedSystemObjectsModifiedSinceAsync(CsId, watermark, 1, 10, afterId: Guid.Empty);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(count, Is.EqualTo(1));
            Assert.That(page.Results.Select(c => c.Id), Is.EqualTo(new[] { marked.Id }));
        }
    }

    [Test]
    public async Task CreateConnectedSystemObjectsAsync_MarksEveryCreatedObjectAsync()
    {
        var cso = Cso(created: DateTime.UtcNow);

        await _repo.CreateConnectedSystemObjectsAsync([cso]);

        Assert.That(_repo.ConnectedSystemObjects[cso.Id].SynchronisationPending, Is.True);
    }

    [Test]
    public async Task UpdateConnectedSystemObjectsAsync_MarksEveryUpdatedObjectWhateverTheEntityHoldsAsync()
    {
        var stored = Cso(created: DateTime.UtcNow.AddHours(-1));
        _repo.SeedConnectedSystemObject(stored);
        // An import holds its own copy of the object, as the production writer's callers do.
        var importCopy = Cso(created: stored.Created, lastUpdated: DateTime.UtcNow);
        importCopy.Id = stored.Id;

        await _repo.UpdateConnectedSystemObjectsAsync([importCopy]);

        Assert.That(_repo.ConnectedSystemObjects[stored.Id].SynchronisationPending, Is.True);
    }

    [Test]
    public async Task ClearConnectedSystemObjectMarksAsync_HonoursTheRowVersionGuardAsync()
    {
        var unchanged = Cso(created: DateTime.UtcNow.AddHours(-1), synchronisationPending: true);
        var rewritten = Cso(created: DateTime.UtcNow.AddHours(-1), synchronisationPending: true);
        await _repo.CreateConnectedSystemObjectsAsync([unchanged, rewritten]);
        var seenUnchanged = unchanged.xmin;
        var seenRewritten = rewritten.xmin;

        // An import commits a further change to one of them after the synchronisation loaded both.
        await _repo.UpdateConnectedSystemObjectsAsync([rewritten]);

        var result = await _repo.ClearConnectedSystemObjectMarksAsync(
        [
            new ConnectedSystemObjectMarkClear(unchanged.Id, seenUnchanged, SynchronisationPending: true, DerivedInputChangePending: false),
            new ConnectedSystemObjectMarkClear(rewritten.Id, seenRewritten, SynchronisationPending: true, DerivedInputChangePending: false)
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SynchronisationPendingCleared, Is.EqualTo(1));
            Assert.That(_repo.ConnectedSystemObjects[unchanged.Id].SynchronisationPending, Is.False);
            Assert.That(_repo.ConnectedSystemObjects[rewritten.Id].SynchronisationPending, Is.True,
                "a change committed after the load keeps its mark");
        }
    }

    [Test]
    public async Task UpdateConnectedSystemObjectJoinStatesAsync_WithSeenRowVersions_ClearsTheMarkWithTheJoinAsync()
    {
        var cso = Cso(created: DateTime.UtcNow.AddHours(-1));
        await _repo.CreateConnectedSystemObjectsAsync([cso]);
        var seen = new Dictionary<Guid, uint> { [cso.Id] = cso.xmin };

        cso.MetaverseObjectId = Guid.NewGuid();
        cso.JoinType = ConnectedSystemObjectJoinType.Projected;
        var cleared = await _repo.UpdateConnectedSystemObjectJoinStatesAsync([cso], seen);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cleared, Is.EqualTo(1));
            Assert.That(_repo.ConnectedSystemObjects[cso.Id].SynchronisationPending, Is.False);
        }
    }
}
