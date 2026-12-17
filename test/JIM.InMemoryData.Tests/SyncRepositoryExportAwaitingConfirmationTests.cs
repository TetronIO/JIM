// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;

namespace JIM.InMemoryData.Tests;

/// <summary>
/// The in-memory twin of the read every import makes before its Connector reads anything must answer exactly as the
/// PostgreSQL one does, because the unit and workflow tests of the import run over it: every object of the Connected
/// System with an exported change an import found not confirmed (#3247) and, for an eventually consistent Connected
/// System, with one no import has judged since it was sent (#3224), with its Object Type and its External ID.
/// </summary>
[TestFixture]
public class SyncRepositoryExportAwaitingConfirmationTests
{
    private const int SystemId = 3;
    private const int OtherSystemId = 4;
    private const int UserTypeId = 11;
    private const int ExternalIdAttributeId = 70;
    private SyncRepository _repo = null!;

    [SetUp]
    public void SetUp()
    {
        _repo = new SyncRepository();
    }

    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_MixedObjects_ReturnsThoseWithAChangeStillToBeConfirmedAsync()
    {
        var awaiting = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation);
        var reportedNotConfirmed = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var stillQueued = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.Pending);
        var heldForAPassword = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation, awaitsInitialPassword: true);
        var heldForExchange = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation, awaitsExchange: true);
        var onAnotherSystem = await AddPendingExportAsync(OtherSystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation);
        var objectGone = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation, seedObject: false);

        var found = (await _repo.GetExportAwaitingConfirmationSummariesAsync(SystemId, includeChangesAwaitingFirstJudgement: true))
            .ToDictionary(summary => summary.ConnectedSystemObjectId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.Keys, Is.EquivalentTo(new[] { awaiting, reportedNotConfirmed }), "one row for each object with a change still to be confirmed");
            Assert.That(found[awaiting].AwaitsFirstJudgement, Is.True);
            Assert.That(found[reportedNotConfirmed].AwaitsFirstJudgement, Is.False, "an import already found its change not confirmed (#3247)");
            Assert.That(found.Keys, Does.Not.Contain(stillQueued));
            Assert.That(found.Keys, Does.Not.Contain(heldForAPassword), "a change held for an Initial Password has a judge of its own");
            Assert.That(found.Keys, Does.Not.Contain(heldForExchange), "a change awaiting Exchange has a judge of its own");
            Assert.That(found.Keys, Does.Not.Contain(onAnotherSystem));
            Assert.That(found.Keys, Does.Not.Contain(objectGone), "a Pending Export whose object is gone has nothing to read");
        }
    }

    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_WithoutChangesAwaitingFirstJudgement_ReturnsOnlyThoseFoundNotConfirmedAsync()
    {
        await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation);
        var reportedNotConfirmed = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedNotConfirmed, awaitsInitialPassword: true);
        await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedNotConfirmed, awaitsExchange: true);
        await AddPendingExportAsync(OtherSystemId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);

        var found = await _repo.GetExportAwaitingConfirmationSummariesAsync(SystemId, includeChangesAwaitingFirstJudgement: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.Select(summary => summary.ConnectedSystemObjectId), Is.EqualTo(new[] { reportedNotConfirmed }),
                "a Connector with no settling window has only the changes found not confirmed judged again (#3247)");
            Assert.That(found.Single().AwaitsFirstJudgement, Is.False);
        }
    }

    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_ObjectWithAHeldAndAnAwaitingChange_IsReturnedOnceAsync()
    {
        var csoId = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation, awaitsInitialPassword: true);
        _repo.PendingExports.Values.Single(pe => pe.ConnectedSystemObjectId == csoId).AttributeValueChanges.Add(new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            AttributeId = 78,
            ChangeType = PendingExportAttributeChangeType.Update,
            StringValue = "Analyst",
            Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation
        });

        var found = await _repo.GetExportAwaitingConfirmationSummariesAsync(SystemId, includeChangesAwaitingFirstJudgement: true);

        Assert.That(found.Select(summary => summary.ConnectedSystemObjectId), Is.EqualTo(new[] { csoId }));
    }

    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_CarriesTheObjectTypeAndTheExternalIdAsync()
    {
        var withTextId = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
            externalId: value => value.StringValue = "a1b2");
        var guid = Guid.NewGuid();
        var withGuidId = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
            externalId: value => value.GuidValue = guid);
        var withNumberId = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
            externalId: value => value.LongValue = 9_000_000_001);
        var withNoIdYet = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation, externalId: null);

        var found = (await _repo.GetExportAwaitingConfirmationSummariesAsync(SystemId, includeChangesAwaitingFirstJudgement: true)).ToDictionary(summary => summary.ConnectedSystemObjectId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.Values.Select(summary => summary.ObjectTypeId), Is.All.EqualTo(UserTypeId));
            Assert.That(found[withTextId].ExternalIdAsText(), Is.EqualTo("a1b2"));
            Assert.That(found[withGuidId].ExternalIdGuidValue, Is.EqualTo(guid));
            Assert.That(found[withGuidId].ExternalIdAsText(), Is.EqualTo(guid.ToString()));
            Assert.That(found[withNumberId].ExternalIdAsText(), Is.EqualTo("9000000001"));
            Assert.That(found[withNoIdYet].ExternalIdAsText(), Is.Null, "an object JIM created that has no External ID yet is still returned, with none");
        }
    }

    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_ScopedToAPartition_ReturnsOnlyThatPartitionsObjectsAsync()
    {
        var inThePartition = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation, partitionId: 5);
        var inAnotherPartition = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation, partitionId: 6);
        var inNoPartition = await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation);

        var scoped = (await _repo.GetExportAwaitingConfirmationSummariesAsync(SystemId, includeChangesAwaitingFirstJudgement: true, partitionId: 5)).Select(summary => summary.ConnectedSystemObjectId);
        var whole = (await _repo.GetExportAwaitingConfirmationSummariesAsync(SystemId, includeChangesAwaitingFirstJudgement: true)).Select(summary => summary.ConnectedSystemObjectId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scoped, Is.EqualTo(new[] { inThePartition }), "an import of one Partition says nothing of another's objects");
            Assert.That(whole, Is.EquivalentTo(new[] { inThePartition, inAnotherPartition, inNoPartition }));
        }
    }

    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_NothingAwaitingConfirmation_ReturnsNothingAsync()
    {
        await AddPendingExportAsync(SystemId, PendingExportAttributeChangeStatus.Pending);

        Assert.That(await _repo.GetExportAwaitingConfirmationSummariesAsync(SystemId, includeChangesAwaitingFirstJudgement: true), Is.Empty);
    }

    private async Task<Guid> AddPendingExportAsync(int systemId, PendingExportAttributeChangeStatus status, bool awaitsInitialPassword = false,
        bool awaitsExchange = false, bool seedObject = true, int? partitionId = null, Action<ConnectedSystemObjectAttributeValue>? externalId = null)
    {
        var csoId = Guid.NewGuid();
        if (seedObject)
        {
            var cso = new ConnectedSystemObject
            {
                Id = csoId, ConnectedSystemId = systemId, TypeId = UserTypeId, ExternalIdAttributeId = ExternalIdAttributeId, PartitionId = partitionId
            };
            if (externalId != null)
            {
                var value = new ConnectedSystemObjectAttributeValue { AttributeId = ExternalIdAttributeId };
                externalId(value);
                cso.AttributeValues.Add(value);
            }

            _repo.SeedConnectedSystemObject(cso);
        }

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
                        AwaitsInitialPassword = awaitsInitialPassword,
                        AwaitsExchange = awaitsExchange,
                        LastExportedAt = new DateTime(2026, 12, 16, 9, 20, 0, DateTimeKind.Utc)
                    }
                ]
            }
        ]);
        return csoId;
    }
}
