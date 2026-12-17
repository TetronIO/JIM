// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL coverage for the read every import makes before its Connector reads anything: every object of the
/// Connected System with an exported change an import found not confirmed (#3247) and, for an eventually consistent
/// Connected System, with one no import has judged since it was sent (#3224), with its Object Type and its External ID.
/// It is raw SQL, which the in-memory provider cannot check: a wrong table, column, parameter type or join only shows
/// against PostgreSQL.
/// Opt-in via <c>JIM_TEST_RESET_*</c>; ignored when absent. <c>SetUp</c> TRUNCATEs every table.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class ExportAwaitingConfirmationDatabaseTests
{
    private static readonly DateTime ExportedAt = new(2026, 12, 16, 9, 20, 0, DateTimeKind.Utc);
    private string _connectionString = null!;

    private JimDbContext NewContext()
    {
        var builder = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
        return new JimDbContext(builder.Options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL export awaiting confirmation tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUpAsync()
    {
        await PostgresTestDatabase.ResetAsync(_connectionString);
    }

    /// <summary>
    /// For an eventually consistent Connected System, an object with a change awaiting its first judgement counts, and so
    /// does one whose change an import already found not confirmed (#3247), each marked for what it holds: not one whose
    /// change is still queued, held until an Initial Password is delivered or while Exchange may still owe it, nor one on
    /// another Connected System.
    /// </summary>
    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_MixedObjects_ReturnsThoseWithAChangeStillToBeConfirmedAsync()
    {
        var s = await SeedAsync(connectedSystemObjectCount: 6);
        var other = await SeedAsync(connectedSystemObjectCount: 1, systemName: "Panoply Directory");
        var awaiting = Exported(s.SystemId, s.CsoIds[0], s.AttributeId);
        var reportedNotConfirmed = Exported(s.SystemId, s.CsoIds[1], s.AttributeId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var stillQueued = Exported(s.SystemId, s.CsoIds[2], s.AttributeId, PendingExportAttributeChangeStatus.Pending);
        var heldForAPassword = Exported(s.SystemId, s.CsoIds[3], s.AttributeId);
        heldForAPassword.AttributeValueChanges[0].AwaitsInitialPassword = true;
        var heldForExchange = Exported(s.SystemId, s.CsoIds[4], s.AttributeId);
        heldForExchange.AttributeValueChanges[0].AwaitsExchange = true;
        var onAnotherSystem = Exported(other.SystemId, other.CsoIds[0], other.AttributeId);
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync(
                [awaiting, reportedNotConfirmed, stillQueued, heldForAPassword, heldForExchange, onAnotherSystem]);
        }

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetExportAwaitingConfirmationSummariesAsync(s.SystemId, includeChangesAwaitingFirstJudgement: true);

        var byObject = found.ToDictionary(summary => summary.ConnectedSystemObjectId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(byObject.Keys, Is.EquivalentTo(new[] { s.CsoIds[0], s.CsoIds[1] }),
                "one row for each object with a change still to be confirmed");
            Assert.That(found.Select(summary => summary.ObjectTypeId), Is.All.EqualTo(s.ObjectTypeId));
            Assert.That(byObject[s.CsoIds[0]].AwaitsFirstJudgement, Is.True);
            Assert.That(byObject[s.CsoIds[1]].AwaitsFirstJudgement, Is.False, "an import already found its change not confirmed");
        }
    }

    /// <summary>
    /// For a Connected System whose Connector declares no settling window, only an object whose change an import already
    /// found not confirmed counts (#3247): a change awaiting its first judgement is judged when an import returns its
    /// object, as it always was. One held for an Initial Password or for Exchange has a judge of its own.
    /// </summary>
    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_WithoutChangesAwaitingFirstJudgement_ReturnsOnlyThoseFoundNotConfirmedAsync()
    {
        var s = await SeedAsync(connectedSystemObjectCount: 5);
        var other = await SeedAsync(connectedSystemObjectCount: 1, systemName: "Panoply Directory");
        var awaiting = Exported(s.SystemId, s.CsoIds[0], s.AttributeId);
        var reportedNotConfirmed = Exported(s.SystemId, s.CsoIds[1], s.AttributeId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var notConfirmedHeldForAPassword = Exported(s.SystemId, s.CsoIds[2], s.AttributeId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        notConfirmedHeldForAPassword.AttributeValueChanges[0].AwaitsInitialPassword = true;
        var notConfirmedHeldForExchange = Exported(s.SystemId, s.CsoIds[3], s.AttributeId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        notConfirmedHeldForExchange.AttributeValueChanges[0].AwaitsExchange = true;
        var both = Exported(s.SystemId, s.CsoIds[4], s.AttributeId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        both.AttributeValueChanges.Add(Change(s.ExternalIdAttributeId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
        var onAnotherSystem = Exported(other.SystemId, other.CsoIds[0], other.AttributeId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync(
                [awaiting, reportedNotConfirmed, notConfirmedHeldForAPassword, notConfirmedHeldForExchange, both, onAnotherSystem]);
        }

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetExportAwaitingConfirmationSummariesAsync(s.SystemId, includeChangesAwaitingFirstJudgement: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.Select(summary => summary.ConnectedSystemObjectId), Is.EquivalentTo(new[] { s.CsoIds[1], s.CsoIds[4] }));
            Assert.That(found.Select(summary => summary.AwaitsFirstJudgement), Is.All.False,
                "the changes awaiting their first judgement were not asked about");
        }
    }

    /// <summary>
    /// An object with a change found not confirmed and another awaiting its first judgement is returned once, marked as
    /// awaiting its first judgement, so a Delta Import of an eventually consistent Connected System still has it read again.
    /// </summary>
    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_ObjectWithAChangeFoundNotConfirmedAndOneAwaiting_IsReturnedOnceAsync()
    {
        var s = await SeedAsync(connectedSystemObjectCount: 1);
        var pendingExport = Exported(s.SystemId, s.CsoIds[0], s.AttributeId, PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        pendingExport.AttributeValueChanges.Add(Change(s.ExternalIdAttributeId, PendingExportAttributeChangeStatus.ExportedNotConfirmed));
        pendingExport.AttributeValueChanges.Add(Change(s.AttributeId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync([pendingExport]);
        }

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetExportAwaitingConfirmationSummariesAsync(s.SystemId, includeChangesAwaitingFirstJudgement: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.Select(summary => summary.ConnectedSystemObjectId), Is.EqualTo(new[] { s.CsoIds[0] }));
            Assert.That(found.Single().AwaitsFirstJudgement, Is.True);
        }
    }

    /// <summary>
    /// An object with one change held for an Initial Password and another awaiting confirmation is returned, once.
    /// </summary>
    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_ObjectWithAHeldAndAnAwaitingChange_IsReturnedOnceAsync()
    {
        var s = await SeedAsync(connectedSystemObjectCount: 1);
        var pendingExport = Exported(s.SystemId, s.CsoIds[0], s.AttributeId);
        pendingExport.AttributeValueChanges[0].AwaitsInitialPassword = true;
        pendingExport.AttributeValueChanges.Add(Change(s.ExternalIdAttributeId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
        pendingExport.AttributeValueChanges.Add(Change(s.AttributeId, PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync([pendingExport]);
        }

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetExportAwaitingConfirmationSummariesAsync(s.SystemId, includeChangesAwaitingFirstJudgement: true);

        Assert.That(found.Select(summary => summary.ConnectedSystemObjectId), Is.EqualTo(new[] { s.CsoIds[0] }));
    }

    /// <summary>
    /// Each row carries the object's own External ID from the column its type is stored in, and nothing for an object
    /// JIM created that has no External ID yet, which is still returned.
    /// </summary>
    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_CarriesTheExternalIdFromTheColumnItIsStoredInAsync()
    {
        var guid = Guid.NewGuid();
        var s = await SeedAsync(connectedSystemObjectCount: 4, externalIds:
        [
            value => value.StringValue = "a1b2",
            value => value.GuidValue = guid,
            value => value.LongValue = 9_000_000_001,
            null
        ]);
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync(
                s.CsoIds.Select(csoId => Exported(s.SystemId, csoId, s.AttributeId)).ToList());
        }

        await using var read = NewContext();
        var found = (await new PostgresDataRepository(read).Sync.GetExportAwaitingConfirmationSummariesAsync(s.SystemId, includeChangesAwaitingFirstJudgement: true))
            .ToDictionary(summary => summary.ConnectedSystemObjectId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.Keys, Is.EquivalentTo(s.CsoIds));
            Assert.That(found[s.CsoIds[0]].ExternalIdStringValue, Is.EqualTo("a1b2"));
            Assert.That(found[s.CsoIds[0]].ExternalIdAsText(), Is.EqualTo("a1b2"));
            Assert.That(found[s.CsoIds[1]].ExternalIdGuidValue, Is.EqualTo(guid));
            Assert.That(found[s.CsoIds[1]].ExternalIdAsText(), Is.EqualTo(guid.ToString()));
            Assert.That(found[s.CsoIds[2]].ExternalIdLongValue, Is.EqualTo(9_000_000_001));
            Assert.That(found[s.CsoIds[2]].ExternalIdAsText(), Is.EqualTo("9000000001"));
            Assert.That(found[s.CsoIds[3]].ExternalIdAsText(), Is.Null);
        }
    }

    /// <summary>
    /// An import of one Partition is told only of that Partition's objects; an import of the whole Connected System is
    /// told of them all, those in no Partition included.
    /// </summary>
    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_ScopedToAPartition_ReturnsOnlyThatPartitionsObjectsAsync()
    {
        var s = await SeedAsync(connectedSystemObjectCount: 3, partitionCount: 2);
        await using (var place = NewContext())
        {
            var csos = await place.ConnectedSystemObjects.AsTracking().Where(cso => s.CsoIds.Contains(cso.Id)).ToListAsync();
            csos.Single(cso => cso.Id == s.CsoIds[0]).PartitionId = s.PartitionIds[0];
            csos.Single(cso => cso.Id == s.CsoIds[1]).PartitionId = s.PartitionIds[1];
            await place.SaveChangesAsync();
        }

        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync(
                s.CsoIds.Select(csoId => Exported(s.SystemId, csoId, s.AttributeId)).ToList());
        }

        await using var read = NewContext();
        var scoped = await new PostgresDataRepository(read).Sync.GetExportAwaitingConfirmationSummariesAsync(s.SystemId, includeChangesAwaitingFirstJudgement: true, s.PartitionIds[0]);
        var whole = await new PostgresDataRepository(read).Sync.GetExportAwaitingConfirmationSummariesAsync(s.SystemId, includeChangesAwaitingFirstJudgement: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scoped.Select(summary => summary.ConnectedSystemObjectId), Is.EqualTo(new[] { s.CsoIds[0] }));
            Assert.That(whole.Select(summary => summary.ConnectedSystemObjectId), Is.EquivalentTo(s.CsoIds));
        }
    }

    [Test]
    public async Task GetExportAwaitingConfirmationSummariesAsync_NothingAwaitingConfirmation_ReturnsNothingAsync()
    {
        var s = await SeedAsync(connectedSystemObjectCount: 1);
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync(
                [Exported(s.SystemId, s.CsoIds[0], s.AttributeId, PendingExportAttributeChangeStatus.Pending)]);
        }

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetExportAwaitingConfirmationSummariesAsync(s.SystemId, includeChangesAwaitingFirstJudgement: true);

        Assert.That(found, Is.Empty);
    }

    private static PendingExport Exported(int systemId, Guid csoId, int attributeId,
        PendingExportAttributeChangeStatus status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation) => new()
    {
        Id = Guid.NewGuid(),
        ConnectedSystemId = systemId,
        ConnectedSystemObjectId = csoId,
        ChangeType = PendingExportChangeType.Update,
        Status = status == PendingExportAttributeChangeStatus.Pending ? PendingExportStatus.Pending : PendingExportStatus.Exported,
        CreatedAt = ExportedAt.AddMinutes(-30),
        AttributeValueChanges = [Change(attributeId, status)]
    };

    private static PendingExportAttributeValueChange Change(int attributeId, PendingExportAttributeChangeStatus status) => new()
    {
        Id = Guid.NewGuid(),
        AttributeId = attributeId,
        ChangeType = PendingExportAttributeChangeType.Update,
        StringValue = "Engineering",
        Status = status,
        ExportAttemptCount = status == PendingExportAttributeChangeStatus.Pending ? 0 : 1,
        LastExportedAt = status == PendingExportAttributeChangeStatus.Pending ? null : ExportedAt
    };

    private sealed record Seeded(int SystemId, int ObjectTypeId, int AttributeId, int ExternalIdAttributeId, List<Guid> CsoIds, List<int> PartitionIds);

    /// <summary>
    /// A Connected System with its Connector Definition, one Object Type with an External ID attribute and one other
    /// attribute, the given number of Partitions, and the given number of objects in no Partition. Each object holds
    /// the External ID value <paramref name="externalIds"/> gives it by position; an object given none, or a null,
    /// holds no External ID value.
    /// </summary>
    private async Task<Seeded> SeedAsync(int connectedSystemObjectCount = 1, string systemName = "Panoply Cloud", int partitionCount = 0,
        IReadOnlyList<Action<ConnectedSystemObjectAttributeValue>?>? externalIds = null)
    {
        await using var seed = NewContext();

        var connectorDefinition = new ConnectorDefinition { Name = $"{systemName} Connector", BuiltIn = true };
        var system = new ConnectedSystem { Name = systemName, ConnectorDefinition = connectorDefinition };
        var csType = new ConnectedSystemObjectType { Name = "user", ConnectedSystem = system, Selected = true };
        var attribute = new ConnectedSystemObjectTypeAttribute
        {
            Name = "department", ConnectedSystemObjectType = csType, Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued, Selected = true
        };
        var externalIdAttribute = new ConnectedSystemObjectTypeAttribute
        {
            Name = "id", ConnectedSystemObjectType = csType, Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued, Selected = true, IsExternalId = true
        };
        csType.Attributes.Add(attribute);
        csType.Attributes.Add(externalIdAttribute);
        seed.AddRange(connectorDefinition, system, csType);

        var partitions = Enumerable.Range(0, partitionCount)
            .Select(index => new ConnectedSystemPartition
            {
                ConnectedSystem = system, ExternalId = $"DC=panoply{index},DC=local", Name = $"panoply{index}.local", Selected = true
            })
            .ToList();
        seed.AddRange(partitions);
        await seed.SaveChangesAsync();

        var csos = Enumerable.Range(0, connectedSystemObjectCount)
            .Select(index =>
            {
                var cso = new ConnectedSystemObject
                {
                    Type = csType,
                    ConnectedSystem = system,
                    Status = ConnectedSystemObjectStatus.Normal,
                    ExternalIdAttributeId = externalIdAttribute.Id
                };
                if (externalIds != null && index < externalIds.Count && externalIds[index] is { } setExternalId)
                {
                    var value = new ConnectedSystemObjectAttributeValue { AttributeId = externalIdAttribute.Id, ConnectedSystemObject = cso };
                    setExternalId(value);
                    cso.AttributeValues.Add(value);
                }

                return cso;
            })
            .ToList();
        seed.AddRange(csos);
        await seed.SaveChangesAsync();

        return new Seeded(system.Id, csType.Id, attribute.Id, externalIdAttribute.Id, csos.Select(c => c.Id).ToList(), partitions.Select(p => p.Id).ToList());
    }
}
