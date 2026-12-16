// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;

namespace JIM.InMemoryData.Tests;

/// <summary>
/// The in-memory twins of the reads a synchronisation makes to keep a change held while an eventually consistent
/// Connected System settles (#3210) must answer exactly as the PostgreSQL ones do, because the unit and workflow tests
/// of the synchronisation run over them: which of a page's objects hold a change exported after an instant and still
/// awaiting confirmation, which Metaverse Object each object named by a held reference is joined to, and which
/// Connector Definition each Connected System is built from.
/// </summary>
[TestFixture]
public class SyncRepositoryExportSettlingTests
{
    private const int SystemId = 3;
    private const int OtherSystemId = 4;
    private static readonly DateTime ExportedAfter = new(2026, 12, 16, 9, 20, 0, DateTimeKind.Utc);
    private SyncRepository _repo = null!;

    [SetUp]
    public void SetUp()
    {
        _repo = new SyncRepository();
    }

    [Test]
    public async Task GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync_MixedObjects_ReturnsOnlyTheAskedObjectsWithAChangeExportedSinceAsync()
    {
        var exportedSince = await AddPendingExportAsync(SystemId, ExportedAfter.AddMinutes(8));
        var exportedAtTheInstant = await AddPendingExportAsync(SystemId, ExportedAfter);
        var exportedBefore = await AddPendingExportAsync(SystemId, ExportedAfter.AddMinutes(-1));
        var neverExported = await AddPendingExportAsync(SystemId, lastExportedAt: null);
        var reportedNotConfirmed = await AddPendingExportAsync(SystemId, ExportedAfter.AddMinutes(8), PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var stillQueued = await AddPendingExportAsync(SystemId, lastExportedAt: null, PendingExportAttributeChangeStatus.Pending);
        var notAsked = await AddPendingExportAsync(SystemId, ExportedAfter.AddMinutes(8));
        var onAnotherSystem = await AddPendingExportAsync(OtherSystemId, ExportedAfter.AddMinutes(8));
        var nothingQueued = Guid.NewGuid();

        var found = await _repo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(SystemId,
            [exportedSince, exportedAtTheInstant, exportedBefore, neverExported, reportedNotConfirmed, stillQueued, onAnotherSystem, nothingQueued],
            ExportedAfter);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.EquivalentTo(new[] { exportedSince }), "only a change awaiting confirmation, exported strictly after the instant");
            Assert.That(found, Does.Not.Contain(notAsked));
        }
    }

    [Test]
    public async Task GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync_NothingAsked_ReturnsNothingAsync()
    {
        await AddPendingExportAsync(SystemId, ExportedAfter.AddMinutes(8));

        var found = await _repo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(SystemId, [], ExportedAfter);

        Assert.That(found, Is.Empty);
    }

    [Test]
    public async Task GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync_EachCall_IsCountedAsync()
    {
        await _repo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(SystemId, [Guid.NewGuid()], ExportedAfter);
        await _repo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(SystemId, [Guid.NewGuid()], ExportedAfter);

        Assert.That(_repo.GetConnectedSystemObjectIdsAwaitingConfirmationSinceCallCount, Is.EqualTo(2));
    }

    [Test]
    public async Task GetConnectorDefinitionNamesAsync_MixedSystems_ReturnsTheDefinitionNameOfEachAskedSystemAsync()
    {
        _repo.SeedConnectedSystem(new ConnectedSystem { Id = SystemId, Name = "Entra ID", ConnectorDefinition = new ConnectorDefinition { Id = 1, Name = "Cloud Directory Connector" } });
        _repo.SeedConnectedSystem(new ConnectedSystem { Id = OtherSystemId, Name = "Directory", ConnectorDefinition = new ConnectorDefinition { Id = 2, Name = "Directory Connector" } });
        _repo.SeedConnectedSystem(new ConnectedSystem { Id = 5, Name = "Not asked", ConnectorDefinition = new ConnectorDefinition { Id = 1, Name = "Cloud Directory Connector" } });

        var names = await _repo.GetConnectorDefinitionNamesAsync([SystemId, OtherSystemId, 99]);

        Assert.That(names, Is.EquivalentTo(new Dictionary<int, string>
        {
            [SystemId] = "Cloud Directory Connector",
            [OtherSystemId] = "Directory Connector"
        }), "a Connected System that does not exist is left out");
    }

    [Test]
    public async Task GetMetaverseObjectIdsByConnectedSystemObjectIdAsync_MixedObjects_ReturnsTheMetaverseObjectOfEachJoinedObjectAskedAsync()
    {
        var joined = new ConnectedSystemObject { Id = Guid.NewGuid(), ConnectedSystemId = SystemId, MetaverseObjectId = Guid.NewGuid() };
        var notJoined = new ConnectedSystemObject { Id = Guid.NewGuid(), ConnectedSystemId = SystemId };
        var notAsked = new ConnectedSystemObject { Id = Guid.NewGuid(), ConnectedSystemId = SystemId, MetaverseObjectId = Guid.NewGuid() };
        _repo.SeedConnectedSystemObject(joined);
        _repo.SeedConnectedSystemObject(notJoined);
        _repo.SeedConnectedSystemObject(notAsked);

        var metaverseObjectIds = await _repo.GetMetaverseObjectIdsByConnectedSystemObjectIdAsync([joined.Id, joined.Id, notJoined.Id, Guid.NewGuid()]);

        Assert.That(metaverseObjectIds, Is.EquivalentTo(new Dictionary<Guid, Guid> { [joined.Id] = joined.MetaverseObjectId!.Value }),
            "an object joined to nothing, or that does not exist, is left out");
    }

    private async Task<Guid> AddPendingExportAsync(int systemId, DateTime? lastExportedAt,
        PendingExportAttributeChangeStatus status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation)
    {
        var csoId = Guid.NewGuid();
        var attribute = new ConnectedSystemObjectTypeAttribute { Id = 77, Name = "department", Type = AttributeDataType.Text };
        await _repo.CreatePendingExportsAsync(
        [
            new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = systemId,
                ConnectedSystemObjectId = csoId,
                ChangeType = PendingExportChangeType.Update,
                Status = PendingExportStatus.Exported,
                AttributeValueChanges =
                [
                    new PendingExportAttributeValueChange
                    {
                        Id = Guid.NewGuid(),
                        Attribute = attribute,
                        AttributeId = attribute.Id,
                        ChangeType = PendingExportAttributeChangeType.Update,
                        StringValue = "Engineering",
                        Status = status,
                        LastExportedAt = lastExportedAt
                    }
                ]
            }
        ]);
        return csoId;
    }
}
