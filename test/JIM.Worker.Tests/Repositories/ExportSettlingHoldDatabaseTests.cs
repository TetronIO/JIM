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
/// Real-PostgreSQL coverage for the reads a synchronisation makes to keep a change held while an eventually consistent
/// Connected System settles (#3210): which of a page's objects hold a change exported after an instant and still
/// awaiting confirmation, which Metaverse Object each object named by a held reference is joined to, and which Connector
/// Definition each target Connected System is built from. The first two are raw SQL, which the in-memory provider
/// cannot check: a wrong table, column, parameter type or comparison only shows against PostgreSQL.
/// Opt-in via <c>JIM_TEST_RESET_*</c>; ignored when absent. <c>SetUp</c> TRUNCATEs every table.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class ExportSettlingHoldDatabaseTests
{
    private static readonly DateTime ExportedAfter = new(2026, 12, 16, 9, 20, 0, DateTimeKind.Utc);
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
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL export settling hold tests.");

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
    /// Only a change awaiting confirmation that was exported strictly after the instant counts: not one exported at or
    /// before it, one with no record of its export, one already reported as not confirmed, one still queued, one on
    /// another Connected System, nor one on an object not asked about.
    /// </summary>
    [Test]
    public async Task GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync_MixedObjects_ReturnsOnlyTheAskedObjectsWithAChangeExportedSinceAsync()
    {
        var s = await SeedAsync(connectedSystemObjectCount: 8);
        var other = await SeedAsync(connectedSystemObjectCount: 1, systemName: "Panoply Directory");
        var exportedSince = Awaiting(s.SystemId, s.CsoIds[0], s.AttributeId, ExportedAfter.AddMinutes(8));
        var exportedAtTheInstant = Awaiting(s.SystemId, s.CsoIds[1], s.AttributeId, ExportedAfter);
        var exportedBefore = Awaiting(s.SystemId, s.CsoIds[2], s.AttributeId, ExportedAfter.AddMinutes(-1));
        var neverExported = Awaiting(s.SystemId, s.CsoIds[3], s.AttributeId, lastExportedAt: null);
        var reportedNotConfirmed = Awaiting(s.SystemId, s.CsoIds[4], s.AttributeId, ExportedAfter.AddMinutes(8),
            PendingExportAttributeChangeStatus.ExportedNotConfirmed);
        var stillQueued = Awaiting(s.SystemId, s.CsoIds[5], s.AttributeId, lastExportedAt: null, PendingExportAttributeChangeStatus.Pending);
        var notAsked = Awaiting(s.SystemId, s.CsoIds[6], s.AttributeId, ExportedAfter.AddMinutes(8));
        var onAnotherSystem = Awaiting(other.SystemId, other.CsoIds[0], other.AttributeId, ExportedAfter.AddMinutes(8));
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync(
                [exportedSince, exportedAtTheInstant, exportedBefore, neverExported, reportedNotConfirmed, stillQueued, notAsked, onAnotherSystem]);
        }

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(
            s.SystemId,
            [s.CsoIds[0], s.CsoIds[1], s.CsoIds[2], s.CsoIds[3], s.CsoIds[4], s.CsoIds[5], s.CsoIds[7], other.CsoIds[0]],
            ExportedAfter);

        Assert.That(found, Is.EquivalentTo(new[] { s.CsoIds[0] }));
    }

    /// <summary>
    /// One object is reported once however many of its changes qualify, and a Pending Export holding one change that
    /// qualifies beside one that does not is still found.
    /// </summary>
    [Test]
    public async Task GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync_ObjectWithSeveralChanges_IsReturnedOnceAsync()
    {
        var s = await SeedAsync();
        var pendingExport = Awaiting(s.SystemId, s.CsoIds[0], s.AttributeId, ExportedAfter.AddMinutes(8));
        pendingExport.AttributeValueChanges.Add(AwaitingChange(s.AttributeId, ExportedAfter.AddMinutes(9), PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
        pendingExport.AttributeValueChanges.Add(AwaitingChange(s.AttributeId, lastExportedAt: null, PendingExportAttributeChangeStatus.Pending));
        await using (var write = NewContext())
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync([pendingExport]);

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(
            s.SystemId, [s.CsoIds[0]], ExportedAfter);

        Assert.That(found, Is.EquivalentTo(new[] { s.CsoIds[0] }));
    }

    [Test]
    public async Task GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync_NothingAsked_ReturnsNothingAsync()
    {
        var s = await SeedAsync();
        await using (var write = NewContext())
        {
            await new PostgresDataRepository(write).Sync.CreatePendingExportsAsync(
                [Awaiting(s.SystemId, s.CsoIds[0], s.AttributeId, ExportedAfter.AddMinutes(8))]);
        }

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(s.SystemId, [], ExportedAfter);

        Assert.That(found, Is.Empty);
    }

    [Test]
    public async Task GetMetaverseObjectIdsByConnectedSystemObjectIdAsync_MixedObjects_ReturnsTheMetaverseObjectOfEachJoinedObjectAskedAsync()
    {
        var s = await SeedAsync(connectedSystemObjectCount: 3, joinedCount: 2);

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetMetaverseObjectIdsByConnectedSystemObjectIdAsync(
            [s.CsoIds[0], s.CsoIds[0], s.CsoIds[2], Guid.NewGuid()]);

        Assert.That(found, Is.EquivalentTo(new Dictionary<Guid, Guid> { [s.CsoIds[0]] = s.MetaverseObjectIds[0] }),
            "an object joined to nothing, or that does not exist, is left out, and one not asked about is not returned");
    }

    [Test]
    public async Task GetMetaverseObjectIdsByConnectedSystemObjectIdAsync_NothingAsked_ReturnsNothingAsync()
    {
        await SeedAsync(connectedSystemObjectCount: 1, joinedCount: 1);

        await using var read = NewContext();
        var found = await new PostgresDataRepository(read).Sync.GetMetaverseObjectIdsByConnectedSystemObjectIdAsync([]);

        Assert.That(found, Is.Empty);
    }

    [Test]
    public async Task GetConnectorDefinitionNamesAsync_MixedSystems_ReturnsTheDefinitionNameOfEachAskedSystemAsync()
    {
        var s = await SeedAsync();
        var other = await SeedAsync(systemName: "Panoply Directory");
        var notAsked = await SeedAsync(systemName: "Panoply HR");

        await using var read = NewContext();
        var names = await new PostgresDataRepository(read).Sync.GetConnectorDefinitionNamesAsync([s.SystemId, other.SystemId, int.MaxValue]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(names, Is.EquivalentTo(new Dictionary<int, string>
            {
                [s.SystemId] = "Panoply Cloud Connector",
                [other.SystemId] = "Panoply Directory Connector"
            }), "a Connected System that does not exist is left out");
            Assert.That(names.Keys, Has.No.Member(notAsked.SystemId));
        }
    }

    /// <summary>The object's Pending Export as an export leaves it, with one change in the given state.</summary>
    private static PendingExport Awaiting(int systemId, Guid csoId, int attributeId, DateTime? lastExportedAt,
        PendingExportAttributeChangeStatus status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation) => new()
    {
        Id = Guid.NewGuid(),
        ConnectedSystemId = systemId,
        ConnectedSystemObjectId = csoId,
        ChangeType = PendingExportChangeType.Update,
        Status = status == PendingExportAttributeChangeStatus.Pending ? PendingExportStatus.Pending : PendingExportStatus.Exported,
        CreatedAt = ExportedAfter.AddMinutes(-30),
        AttributeValueChanges = [AwaitingChange(attributeId, lastExportedAt, status)]
    };

    private static PendingExportAttributeValueChange AwaitingChange(int attributeId, DateTime? lastExportedAt, PendingExportAttributeChangeStatus status) => new()
    {
        Id = Guid.NewGuid(),
        AttributeId = attributeId,
        ChangeType = PendingExportAttributeChangeType.Update,
        StringValue = "Engineering",
        Status = status,
        ExportAttemptCount = lastExportedAt.HasValue ? 1 : 0,
        LastExportedAt = lastExportedAt
    };

    private sealed record Seeded(int SystemId, int AttributeId, List<Guid> CsoIds, List<Guid> MetaverseObjectIds);

    /// <summary>
    /// A Connected System with its Connector Definition, one object type and attribute, and the given number of objects,
    /// the first <paramref name="joinedCount"/> of them each joined to a Metaverse Object of its own.
    /// </summary>
    private async Task<Seeded> SeedAsync(int connectedSystemObjectCount = 1, string systemName = "Panoply Cloud", int joinedCount = 0)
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
        csType.Attributes.Add(attribute);
        seed.AddRange(connectorDefinition, system, csType);

        var metaverseObjects = new List<MetaverseObject>();
        if (joinedCount > 0)
        {
            var mvType = new MetaverseObjectType { Name = $"{systemName} User", PluralName = $"{systemName} Users", BuiltIn = true };
            seed.Add(mvType);
            metaverseObjects.AddRange(Enumerable.Range(0, joinedCount).Select(_ => new MetaverseObject { Type = mvType }));
            seed.AddRange(metaverseObjects);
        }

        var csos = Enumerable.Range(0, connectedSystemObjectCount)
            .Select(index => new ConnectedSystemObject
            {
                Type = csType,
                ConnectedSystem = system,
                Status = ConnectedSystemObjectStatus.Normal,
                MetaverseObject = index < joinedCount ? metaverseObjects[index] : null
            })
            .ToList();
        seed.AddRange(csos);
        await seed.SaveChangesAsync();

        return new Seeded(system.Id, attribute.Id, csos.Select(c => c.Id).ToList(), metaverseObjects.Select(m => m.Id).ToList());
    }
}
