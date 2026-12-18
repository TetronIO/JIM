// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Exceptions;
using JIM.Models.Exceptions;
using JIM.Models.Staging;
using JIM.PostgresData;
using JIM.PostgresData.Repositories;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL verification that Run Profile names are unique within a Connected System (#3269): the unique
/// expression index on ("ConnectedSystemId", lower(btrim("Name"))) refuses a second Run Profile whose name differs only by
/// case or surrounding spaces, the repository reports that refusal as a <see cref="RunProfileNameNotUniqueException"/>
/// and leaves its context usable, and the server refuses the clash before it reaches the database.
/// </summary>
/// <remarks>
/// The index is raw SQL in a migration, which neither the EF model nor the in-memory provider knows about, so only a real
/// database can show it holds. Opt-in via <c>JIM_TEST_RESET_*</c>; ignored when absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class RunProfileNameUniquenessDatabaseTests
{
    private string _connectionString = null!;

    private JimDbContext NewContext(QueryTrackingBehavior tracking = QueryTrackingBehavior.NoTracking)
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .UseQueryTrackingBehavior(tracking)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL Run Profile name uniqueness tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUp()
    {
        await PostgresTestDatabase.ResetAsync(_connectionString);
    }

    [TestCase("Full Import")]
    [TestCase("full import")]
    [TestCase(" FULL IMPORT ")]
    public async Task Index_SecondRunProfileWithTheSameNameIgnoringCaseAndSpaces_IsRefusedAsync(string name)
    {
        var systemId = await SeedConnectedSystemAsync("Panoply Directory");
        await InsertRawAsync(systemId, "Full Import");

        var ex = Assert.ThrowsAsync<PostgresException>(() => InsertRawAsync(systemId, name));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.SqlState, Is.EqualTo(PostgresErrorCodes.UniqueViolation));
            Assert.That(ex.ConstraintName, Is.EqualTo(ConnectedSystemRepository.RunProfileNameUniqueIndexName),
                "the repository recognises the clash by this name");
        }
    }

    [Test]
    public async Task Index_SameNameOnAnotherConnectedSystem_IsAllowedAsync()
    {
        var panoply = await SeedConnectedSystemAsync("Panoply Directory");
        var glitterband = await SeedConnectedSystemAsync("Glitterband Finance");
        await InsertRawAsync(panoply, "Full Import");

        Assert.That(() => InsertRawAsync(glitterband, "Full Import"), Throws.Nothing);
    }

    [Test]
    public async Task Index_NameThatDiffersOtherwise_IsAllowedAsync()
    {
        var systemId = await SeedConnectedSystemAsync("Panoply Directory");
        await InsertRawAsync(systemId, "Full Import");

        Assert.That(() => InsertRawAsync(systemId, "Full Import (2)"), Throws.Nothing);
    }

    [Test]
    public async Task CreateConnectedSystemRunProfileAsync_NameTaken_ThrowsRunProfileNameNotUniqueAndLeavesTheContextUsableAsync()
    {
        var systemId = await SeedConnectedSystemAsync("Panoply Directory");
        await InsertRawAsync(systemId, "Full Import");

        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var repository = new PostgresDataRepository(ctx);

        Assert.ThrowsAsync<RunProfileNameNotUniqueException>(() => repository.ConnectedSystems.CreateConnectedSystemRunProfileAsync(
            new ConnectedSystemRunProfile { Name = "FULL IMPORT", ConnectedSystemId = systemId, RunType = ConnectedSystemRunType.FullImport }));

        // Left tracked, the refused insert would be retried, and refused again, by the next save on this context.
        await repository.ConnectedSystems.CreateConnectedSystemRunProfileAsync(
            new ConnectedSystemRunProfile { Name = "Delta Import", ConnectedSystemId = systemId, RunType = ConnectedSystemRunType.DeltaImport });

        Assert.That(await NamesAsync(systemId), Is.EquivalentTo(new[] { "Full Import", "Delta Import" }));
    }

    [Test]
    public async Task UpdateConnectedSystemRunProfileAsync_RenamedToATakenName_ThrowsRunProfileNameNotUniqueAndSavesNothingAsync()
    {
        var systemId = await SeedConnectedSystemAsync("Panoply Directory");
        await InsertRawAsync(systemId, "Full Import");
        var deltaImportId = await InsertRawAsync(systemId, "Delta Import");

        await using (var ctx = NewContext())
        {
            var repository = new PostgresDataRepository(ctx);
            var deltaImport = (await repository.ConnectedSystems.GetConnectedSystemRunProfilesAsync(systemId)).Single(rp => rp.Id == deltaImportId);
            deltaImport.Name = "full import ";

            Assert.ThrowsAsync<RunProfileNameNotUniqueException>(() => repository.ConnectedSystems.UpdateConnectedSystemRunProfileAsync(deltaImport));
        }

        Assert.That(await NamesAsync(systemId), Is.EquivalentTo(new[] { "Full Import", "Delta Import" }));
    }

    [Test]
    public async Task UpdateConnectedSystemRunProfileAsync_ChangingOnlyTheCaseOfItsOwnName_SavesAsync()
    {
        var systemId = await SeedConnectedSystemAsync("Panoply Directory");
        var fullImportId = await InsertRawAsync(systemId, "Full Import");

        await using (var ctx = NewContext())
        {
            var repository = new PostgresDataRepository(ctx);
            var fullImport = (await repository.ConnectedSystems.GetConnectedSystemRunProfilesAsync(systemId)).Single(rp => rp.Id == fullImportId);
            fullImport.Name = "FULL IMPORT";
            await repository.ConnectedSystems.UpdateConnectedSystemRunProfileAsync(fullImport);
        }

        Assert.That(await NamesAsync(systemId), Is.EquivalentTo(new[] { "FULL IMPORT" }));
    }

    [Test]
    public async Task GetConnectedSystemRunProfileNamesAsync_ReadsOnlyThatConnectedSystemsRunProfilesAsync()
    {
        var panoply = await SeedConnectedSystemAsync("Panoply Directory");
        var glitterband = await SeedConnectedSystemAsync("Glitterband Finance");
        var fullImportId = await InsertRawAsync(panoply, "Full Import");
        await InsertRawAsync(glitterband, "Export");

        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var names = (await new PostgresDataRepository(ctx).ConnectedSystems.GetConnectedSystemRunProfileNamesAsync(panoply)).ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(names, Has.Count.EqualTo(1));
            Assert.That(names[0].Id, Is.EqualTo(fullImportId));
            Assert.That(names[0].Name, Is.EqualTo("Full Import"));
        }
    }

    [Test]
    public async Task CreateConnectedSystemRunProfileAsync_ThroughTheServer_RefusesTheClashBeforeTheDatabaseAsync()
    {
        var systemId = await SeedConnectedSystemAsync("Panoply Directory");
        await InsertRawAsync(systemId, "Full Import");
        var initiatorId = await SeedInitiatorAsync();

        await using var ctx = NewContext();
        var jim = new JIM.Application.JimApplication(new PostgresDataRepository(ctx));
        var initiator = await ctx.MetaverseObjects.SingleAsync(o => o.Id == initiatorId);

        var ex = Assert.ThrowsAsync<RunProfileNameConflictException>(() => jim.ConnectedSystems.CreateConnectedSystemRunProfileAsync(
            new ConnectedSystemRunProfile { Name = " full import", ConnectedSystemId = systemId, RunType = ConnectedSystemRunType.FullImport }, initiator));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith("'Panoply Directory' already has a Run Profile named 'Full Import'."));
            Assert.That(ex.InnerException, Is.Null, "refused by the server's check, not the index");
            Assert.That(await NamesAsync(systemId), Is.EquivalentTo(new[] { "Full Import" }));
        }
    }

    private async Task<int> InsertRawAsync(int systemId, string name)
    {
        // Written as raw SQL so the index, not the server's check, is what decides. Not composed (no LINQ operator on the
        // query), since PostgreSQL cannot select from an INSERT ... RETURNING written as a subquery.
        await using var ctx = NewContext();
        var ids = await ctx.Database.SqlQuery<int>($@"
            INSERT INTO ""ConnectedSystemRunProfiles"" (""Name"", ""Created"", ""CreatedByType"", ""LastUpdatedByType"", ""ConnectedSystemId"", ""RunType"", ""PageSize"")
            VALUES ({name}, now(), 0, 0, {systemId}, 1, 100)
            RETURNING ""Id"" AS ""Value""").ToListAsync();
        return ids.Single();
    }

    private async Task<List<string>> NamesAsync(int systemId)
    {
        await using var verify = NewContext();
        return await verify.ConnectedSystemRunProfiles.Where(rp => rp.ConnectedSystemId == systemId).Select(rp => rp.Name).ToListAsync();
    }

    private async Task<Guid> SeedInitiatorAsync()
    {
        await using var seed = NewContext();
        // A change to configuration is recorded against a security principal or not at all.
        var userType = new JIM.Models.Core.MetaverseObjectType { Name = "User", PluralName = "Users", BuiltIn = true };
        var initiator = new JIM.Models.Core.MetaverseObject { Type = userType, CachedDisplayName = "Test Administrator" };
        seed.AddRange(userType, initiator);
        await seed.SaveChangesAsync();
        return initiator.Id;
    }

    private async Task<int> SeedConnectedSystemAsync(string name)
    {
        await using var seed = NewContext();
        var connectorDefinition = new ConnectorDefinition { Name = $"{name} Connector", SupportsFullImport = true, SupportsDeltaImport = true, SupportsExport = true };
        var system = new ConnectedSystem { Name = name, ConnectorDefinition = connectorDefinition };
        seed.AddRange(connectorDefinition, system);
        await seed.SaveChangesAsync();
        return system.Id;
    }
}
