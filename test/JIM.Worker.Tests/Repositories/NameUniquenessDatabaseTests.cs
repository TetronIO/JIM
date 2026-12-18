// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Exceptions;
using JIM.Models.Activities;
using JIM.Models.Exceptions;
using JIM.Models.Scheduling;
using JIM.Models.Staging;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL verification that Connected System and Schedule names are unique (#3271, #3272): the unique expression
/// indexes on lower(btrim("Name")) refuse a name that differs only by case or surrounding spaces, <see cref="JimDbContext"/>
/// reports that refusal as a <see cref="NameNotUniqueException"/> and leaves a refused insert out of the next save, and
/// the servers refuse the clash before it reaches the database.
/// </summary>
/// <remarks>
/// The indexes are raw SQL in a migration, which neither the EF model nor the in-memory provider knows about, so only a
/// real database can show they hold. Opt-in via <c>JIM_TEST_RESET_*</c>; ignored when absent.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class NameUniquenessDatabaseTests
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
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL name uniqueness tests.");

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

    [TestCase("Panoply Directory")]
    [TestCase("panoply directory")]
    [TestCase(" PANOPLY DIRECTORY ")]
    public async Task CreateConnectedSystemAsync_NameTaken_ThrowsNameNotUniqueAndLeavesTheContextUsableAsync(string name)
    {
        var connectorDefinitionId = await SeedConnectorDefinitionAsync();
        await SeedConnectedSystemAsync("Panoply Directory", connectorDefinitionId);

        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var repository = new PostgresDataRepository(ctx);

        Assert.ThrowsAsync<NameNotUniqueException>(() => repository.ConnectedSystems.CreateConnectedSystemAsync(
            new ConnectedSystem { Name = name, ConnectorDefinitionId = connectorDefinitionId }));

        // Left tracked, the refused insert would be retried, and refused again, by the next save on this context.
        await repository.ConnectedSystems.CreateConnectedSystemAsync(
            new ConnectedSystem { Name = "Glitterband Finance", ConnectorDefinitionId = connectorDefinitionId });

        Assert.That(await ConnectedSystemNamesAsync(), Is.EquivalentTo(new[] { "Panoply Directory", "Glitterband Finance" }));
    }

    [Test]
    public async Task GetConnectedSystemIdsAndNamesAsync_ReadsEveryConnectedSystemAsync()
    {
        var connectorDefinitionId = await SeedConnectorDefinitionAsync();
        var panoplyId = await SeedConnectedSystemAsync("Panoply Directory", connectorDefinitionId);
        var glitterbandId = await SeedConnectedSystemAsync("Glitterband Finance", connectorDefinitionId);

        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var names = await new PostgresDataRepository(ctx).ConnectedSystems.GetConnectedSystemIdsAndNamesAsync();

        Assert.That(names.Select(n => (n.Id, n.Name)), Is.EquivalentTo(new[] { (panoplyId, "Panoply Directory"), (glitterbandId, "Glitterband Finance") }));
    }

    [Test]
    public async Task CreateScheduleAsync_NameDiffersOnlyByCase_ThrowsNameNotUniqueAsync()
    {
        await SeedScheduleAsync("Nightly Sync");

        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll);
        var repository = new PostgresDataRepository(ctx);

        Assert.ThrowsAsync<NameNotUniqueException>(() => repository.Scheduling.CreateScheduleAsync(NewSchedule("NIGHTLY SYNC")));
        Assert.That(await ScheduleNamesAsync(), Is.EquivalentTo(new[] { "Nightly Sync" }));
    }

    [Test]
    public async Task UpdateScheduleAsync_RenamedToATakenName_ThrowsNameNotUniqueAndSavesNothingAsync()
    {
        await SeedScheduleAsync("Nightly Sync");
        var hourlyId = await SeedScheduleAsync("Hourly Delta");

        await using (var ctx = NewContext())
        {
            var repository = new PostgresDataRepository(ctx);
            var hourly = (await repository.Scheduling.GetScheduleAsync(hourlyId))!;
            hourly.Name = " nightly sync";

            Assert.ThrowsAsync<NameNotUniqueException>(() => repository.Scheduling.UpdateScheduleAsync(hourly));
        }

        Assert.That(await ScheduleNamesAsync(), Is.EquivalentTo(new[] { "Nightly Sync", "Hourly Delta" }));
    }

    [Test]
    public async Task UpdateScheduleAsync_ChangingOnlyTheCaseOfItsOwnName_SavesAsync()
    {
        var nightlyId = await SeedScheduleAsync("Nightly Sync");

        await using (var ctx = NewContext())
        {
            var repository = new PostgresDataRepository(ctx);
            var nightly = (await repository.Scheduling.GetScheduleAsync(nightlyId))!;
            nightly.Name = "NIGHTLY SYNC";
            await repository.Scheduling.UpdateScheduleAsync(nightly);
        }

        Assert.That(await ScheduleNamesAsync(), Is.EquivalentTo(new[] { "NIGHTLY SYNC" }));
    }

    [Test]
    public async Task CreateScheduleAsync_ThroughTheServer_RefusesTheClashBeforeTheDatabaseAsync()
    {
        await SeedScheduleAsync("Nightly Sync");

        await using var ctx = NewContext();
        var jim = new JIM.Application.JimApplication(new PostgresDataRepository(ctx));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => jim.Scheduler.CreateScheduleAsync(
            NewSchedule("nightly sync "), ActivityInitiatorType.User, Guid.NewGuid(), "Test Administrator"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith("There is already a Schedule named 'Nightly Sync'."));
            Assert.That(ex.InnerException, Is.Null, "refused by the server's check, not the index");
            Assert.That(await ScheduleNamesAsync(), Is.EquivalentTo(new[] { "Nightly Sync" }));
        }
    }

    private static Schedule NewSchedule(string name) => new()
    {
        Name = name,
        TriggerType = ScheduleTriggerType.Manual,
        CreatedByType = ActivityInitiatorType.System,
        CreatedByName = "System"
    };

    private async Task<Guid> SeedScheduleAsync(string name)
    {
        await using var seed = NewContext();
        var schedule = NewSchedule(name);
        seed.Schedules.Add(schedule);
        await seed.SaveChangesAsync();
        return schedule.Id;
    }

    private async Task<int> SeedConnectorDefinitionAsync()
    {
        await using var seed = NewContext();
        var connectorDefinition = new ConnectorDefinition { Name = "Test Connector", SupportsFullImport = true, SupportsExport = true };
        seed.Add(connectorDefinition);
        await seed.SaveChangesAsync();
        return connectorDefinition.Id;
    }

    private async Task<int> SeedConnectedSystemAsync(string name, int connectorDefinitionId)
    {
        await using var seed = NewContext();
        var system = new ConnectedSystem { Name = name, ConnectorDefinitionId = connectorDefinitionId };
        seed.Add(system);
        await seed.SaveChangesAsync();
        return system.Id;
    }

    private async Task<List<string>> ConnectedSystemNamesAsync()
    {
        await using var verify = NewContext();
        return await verify.ConnectedSystems.Select(cs => cs.Name).ToListAsync();
    }

    private async Task<List<string>> ScheduleNamesAsync()
    {
        await using var verify = NewContext();
        return await verify.Schedules.Select(s => s.Name).ToListAsync();
    }
}
