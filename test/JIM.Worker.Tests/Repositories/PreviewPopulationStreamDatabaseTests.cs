// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Staging;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL verification of the whole-population reads the configuration change previews walk (#1115, #1436): the
/// reader of each stream runs further statements on the same connection while it walks (the export rules covering a batch's
/// accounts, the preview engine for the objects it has gathered), which a connection cannot do while a result set is still open
/// on it. The in-memory provider has no connection to hold, so only a real database shows it.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class PreviewPopulationStreamDatabaseTests
{
    private string _connectionString = null!;

    private JimDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUp() => await PostgresTestDatabase.ResetAsync(_connectionString);

    [Test]
    public async Task StreamMetaverseObjectsOfType_AnotherStatementRunsOnTheConnectionMidStream_KeepsStreamingAsync()
    {
        // Arrange - three objects of the type, so the walk is part-way through when the second statement runs
        var (userTypeId, users) = await SeedAsync(userCount: 3);

        // Act - a second read on the same context after each object, as the previews run between their batches
        await using var readContext = NewContext();
        var metaverse = new PostgresDataRepository(readContext).Metaverse;
        var streamed = new List<Guid>();
        var readMidStream = new List<int>();
        await foreach (var mvo in metaverse.StreamMetaverseObjectsOfType(userTypeId))
        {
            streamed.Add(mvo.Id);
            readMidStream.Add((await metaverse.GetMetaverseObjectIdsOfTypeAsync(userTypeId)).Count);
        }

        // Assert - every object arrives, and every read made part-way through answers
        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamed, Is.EquivalentTo(users));
            Assert.That(readMidStream, Is.EqualTo(new[] { 3, 3, 3 }));
        }
    }

    [Test]
    public async Task StreamMetaverseObjectsOfType_MoreObjectsThanOneRead_ReturnsEachOnceInIdOrderWithItsValuesAndJoinsAsync()
    {
        // Arrange - enough objects that the walk reads more than twice, and an object of another type it must leave out
        var userCount = PagedByIdStream.PageSize * 2 + 7;
        var (userTypeId, users) = await SeedAsync(userCount);

        // Act
        await using var readContext = NewContext();
        var streamed = new List<MetaverseObject>();
        await foreach (var mvo in new PostgresDataRepository(readContext).Metaverse.StreamMetaverseObjectsOfType(userTypeId))
            streamed.Add(mvo);

        // Assert - each object once, in the id order the database gives, carrying what an export scope evaluation reads
        await using var orderContext = NewContext();
        var idsInDatabaseOrder = await orderContext.MetaverseObjects
            .Where(mvo => mvo.Type.Id == userTypeId)
            .OrderBy(mvo => mvo.Id)
            .Select(mvo => mvo.Id)
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamed, Has.Count.EqualTo(userCount));
            Assert.That(streamed.Select(mvo => mvo.Id), Is.EqualTo(idsInDatabaseOrder));
            Assert.That(streamed.Select(mvo => mvo.Id), Is.EquivalentTo(users));
            Assert.That(streamed.All(mvo => mvo.Type is { Name: "User" }), Is.True, "the type comes with each object");
            Assert.That(streamed.All(mvo => mvo.AttributeValues.Count == 1), Is.True, "each object's values come with it");
        }
    }

    [TestCase(false, TestName = "{m}(EveryObjectOfTheType)")]
    [TestCase(true, TestName = "{m}(JoinedObjectsOnly)")]
    public async Task StreamConnectedSystemObjects_AnotherStatementRunsOnTheConnectionMidStream_KeepsStreamingAsync(bool joinedOnly)
    {
        // Arrange - three joined objects of the type, so the walk is part-way through when the second statement runs
        var seeded = await SeedConnectedSystemAsync(joinedCount: 3, unjoinedCount: 0);

        // Act - a second read on the same context after each object, as the previews run between their batches
        await using var readContext = NewContext();
        var connectedSystems = new PostgresDataRepository(readContext).ConnectedSystems;
        var stream = joinedOnly
            ? connectedSystems.StreamJoinedConnectedSystemObjects(seeded.ConnectedSystemId, seeded.UserTypeId)
            : connectedSystems.StreamConnectedSystemObjectsOfType(seeded.ConnectedSystemId, seeded.UserTypeId);
        var streamed = new List<Guid>();
        var readMidStream = new List<int>();
        await foreach (var cso in stream)
        {
            streamed.Add(cso.Id);
            readMidStream.Add(await connectedSystems.GetConnectedSystemObjectCountOfTypeAsync(seeded.ConnectedSystemId, seeded.UserTypeId));
        }

        // Assert - every object arrives, and every read made part-way through answers
        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamed, Is.EquivalentTo(seeded.Joined));
            Assert.That(readMidStream, Is.EqualTo(new[] { 3, 3, 3 }));
        }
    }

    [Test]
    public async Task StreamConnectedSystemObjectsOfType_MoreObjectsThanOneRead_ReturnsEachOnceInIdOrderWithItsValuesAsync()
    {
        // Arrange - enough objects that the walk reads more than twice, joined and not, and an object of another type
        var seeded = await SeedConnectedSystemAsync(joinedCount: PagedByIdStream.PageSize + 3, unjoinedCount: PagedByIdStream.PageSize + 4);

        // Act
        await using var readContext = NewContext();
        var streamed = new List<ConnectedSystemObject>();
        await foreach (var cso in new PostgresDataRepository(readContext).ConnectedSystems
                           .StreamConnectedSystemObjectsOfType(seeded.ConnectedSystemId, seeded.UserTypeId))
            streamed.Add(cso);

        // Assert - each object once, in the id order the database gives, carrying what a scope evaluation and a drill-down read
        var idsInDatabaseOrder = await IdsInDatabaseOrderAsync(seeded.Joined.Concat(seeded.Unjoined));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamed.Select(cso => cso.Id), Is.EqualTo(idsInDatabaseOrder));
            Assert.That(streamed.All(cso => cso.Type is { Name: "User" }), Is.True, "the type comes with each object");
            Assert.That(streamed.All(cso => cso.AttributeValues.Count == 1), Is.True, "each object's values come with it");
            Assert.That(streamed.All(cso => cso.AttributeValues.All(value => value.Attribute is { Name: "mail" })), Is.True,
                "the attribute behind each value comes with it");
        }
    }

    [Test]
    public async Task StreamJoinedConnectedSystemObjects_MoreObjectsThanOneRead_ReturnsEachJoinedObjectOnceInIdOrderWithItsValuesAsync()
    {
        // Arrange - enough joined objects that the walk reads more than twice, among unjoined ones it must leave out
        var seeded = await SeedConnectedSystemAsync(joinedCount: PagedByIdStream.PageSize * 2 + 7, unjoinedCount: 5);

        // Act
        await using var readContext = NewContext();
        var streamed = new List<ConnectedSystemObject>();
        await foreach (var cso in new PostgresDataRepository(readContext).ConnectedSystems
                           .StreamJoinedConnectedSystemObjects(seeded.ConnectedSystemId, seeded.UserTypeId))
            streamed.Add(cso);

        // Assert
        var idsInDatabaseOrder = await IdsInDatabaseOrderAsync(seeded.Joined);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamed.Select(cso => cso.Id), Is.EqualTo(idsInDatabaseOrder));
            Assert.That(streamed.All(cso => cso.MetaverseObjectId.HasValue), Is.True, "only joined objects are streamed");
            Assert.That(streamed.All(cso => cso.Type is { Name: "User" }), Is.True, "the type comes with each object");
            Assert.That(streamed.All(cso => cso.AttributeValues.Count == 1), Is.True, "each object's values come with it");
        }
    }

    /// <summary>The given Connected System Objects' ids, in the order the database gives ids.</summary>
    private async Task<List<Guid>> IdsInDatabaseOrderAsync(IEnumerable<Guid> ids)
    {
        var wanted = ids.ToList();
        await using var ctx = NewContext();
        return await ctx.ConnectedSystemObjects
            .Where(cso => wanted.Contains(cso.Id))
            .OrderBy(cso => cso.Id)
            .Select(cso => cso.Id)
            .ToListAsync();
    }

    private sealed record SeededConnectedSystem(int ConnectedSystemId, int UserTypeId, List<Guid> Joined, List<Guid> Unjoined);

    /// <summary>
    /// Seeds a Connected System with a User type holding one text attribute, <paramref name="joinedCount"/> objects of it each
    /// joined to a Metaverse Object of its own, <paramref name="unjoinedCount"/> that are not, and one joined object of another
    /// type. Every object holds a value.
    /// </summary>
    private async Task<SeededConnectedSystem> SeedConnectedSystemAsync(int joinedCount, int unjoinedCount)
    {
        await using var ctx = NewContext();
        var connectorDefinition = new ConnectorDefinition { Name = "Stream Test Connector", BuiltIn = false };
        var connectedSystem = new ConnectedSystem { Name = "Stream Test System", ConnectorDefinition = connectorDefinition };
        ctx.ConnectorDefinitions.Add(connectorDefinition);
        ctx.ConnectedSystems.Add(connectedSystem);
        await ctx.SaveChangesAsync();

        var userType = NewObjectType(connectedSystem.Id, "User");
        var groupType = NewObjectType(connectedSystem.Id, "Group");
        ctx.ConnectedSystemObjectTypes.AddRange(userType, groupType);
        var metaverseType = new MetaverseObjectType { Name = "Person", PluralName = "People" };
        ctx.MetaverseObjectTypes.Add(metaverseType);
        await ctx.SaveChangesAsync();

        ConnectedSystemObject NewObject(ConnectedSystemObjectType type, bool joined)
        {
            var cso = new ConnectedSystemObject
            {
                ConnectedSystemId = connectedSystem.Id,
                TypeId = type.Id,
                Status = ConnectedSystemObjectStatus.Normal
            };
            if (joined)
            {
                cso.MetaverseObject = new MetaverseObject { Type = metaverseType };
                cso.JoinType = ConnectedSystemObjectJoinType.Joined;
            }

            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { AttributeId = type.Attributes.Single().Id, StringValue = "ada@corp.local" });
            return cso;
        }

        var joined = Enumerable.Range(0, joinedCount).Select(_ => NewObject(userType, joined: true)).ToList();
        var unjoined = Enumerable.Range(0, unjoinedCount).Select(_ => NewObject(userType, joined: false)).ToList();
        ctx.ConnectedSystemObjects.AddRange(joined);
        ctx.ConnectedSystemObjects.AddRange(unjoined);
        ctx.ConnectedSystemObjects.Add(NewObject(groupType, joined: true));
        await ctx.SaveChangesAsync();

        return new SeededConnectedSystem(connectedSystem.Id, userType.Id,
            joined.Select(cso => cso.Id).ToList(), unjoined.Select(cso => cso.Id).ToList());
    }

    private static ConnectedSystemObjectType NewObjectType(int connectedSystemId, string name) => new()
    {
        ConnectedSystemId = connectedSystemId,
        Name = name,
        Selected = true,
        Attributes = [new ConnectedSystemObjectTypeAttribute { Name = "mail", Type = AttributeDataType.Text, Selected = true }]
    };

    /// <summary>
    /// Seeds a User type with one text attribute, <paramref name="userCount"/> objects of it each holding a value, and one
    /// object of another type. Returns the User type's id and its objects' ids.
    /// </summary>
    private async Task<(int UserTypeId, List<Guid> Users)> SeedAsync(int userCount)
    {
        await using var ctx = NewContext();
        var user = new MetaverseObjectType { Name = "User", PluralName = "Users" };
        var group = new MetaverseObjectType { Name = "Group", PluralName = "Groups" };
        var department = new MetaverseAttribute { Name = "Department", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued };
        ctx.MetaverseObjectTypes.AddRange(user, group);
        ctx.MetaverseAttributes.Add(department);

        var userObjects = Enumerable.Range(0, userCount)
            .Select(_ =>
            {
                var mvo = new MetaverseObject { Type = user };
                mvo.AttributeValues.Add(new MetaverseObjectAttributeValue { MetaverseObject = mvo, Attribute = department, StringValue = "Sales" });
                return mvo;
            })
            .ToList();
        ctx.MetaverseObjects.AddRange(userObjects);
        ctx.MetaverseObjects.Add(new MetaverseObject { Type = group });
        await ctx.SaveChangesAsync();

        return (user.Id, userObjects.Select(mvo => mvo.Id).ToList());
    }
}
