// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace JIM.Worker.Tests.Migrations;

/// <summary>
/// Proves the <c>UniqueRunProfileNamesPerConnectedSystem</c> migration (#3269): Run Profiles whose names clash on a
/// Connected System, ignoring case and leading or trailing spaces, are renamed so the oldest keeps its name and each
/// later one takes the next free " (n)"; nothing else changes; and the unique index then holds.
/// <para>
/// Runs against its own scratch database, created and dropped per fixture, migrated in two phases as
/// <see cref="RepairApiKeyInitiatorsRecordedAsUserMigrationDatabaseTests"/> does: first to the previous migration, where
/// the duplicates are seeded as an upgrading customer's database holds them (raw SQL against that schema), then to head,
/// so the migration under test runs. Opt-in via the same <c>JIM_TEST_RESET_*</c> environment variables as the other
/// <c>RequiresPostgres</c> fixtures.
/// </para>
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class UniqueRunProfileNamesPerConnectedSystemMigrationDatabaseTests
{
    private const string ScratchDatabaseName = "jim_3269_unique_run_profile_names_test";
    private const string PreviousMigrationId = "20261217104922_PendingExportNotConfirmedRun";

    private const int Panoply = 1;
    private const int Glitterband = 2;

    private string _adminConnectionString = null!;
    private string _scratchConnectionString = null!;

    /// <summary>Every seeded Run Profile's name straight after the upgrade, by Id.</summary>
    private Dictionary<int, string> _afterUpgrade = new();

    [OneTimeSetUp]
    public async Task OneTimeSetUpAsync()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL Run Profile name migration tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";

        _adminConnectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";
        _scratchConnectionString = $"Host={host};Port={port};Database={ScratchDatabaseName};Username={user};Password={pass}";

        // WITH (FORCE) terminates any connection a previous aborted run left behind.
        await ExecuteAdminSqlAsync($"DROP DATABASE IF EXISTS {ScratchDatabaseName} WITH (FORCE)");
        await ExecuteAdminSqlAsync($"CREATE DATABASE {ScratchDatabaseName}");

        await using (var priorContext = NewScratchContext())
        {
            await priorContext.GetService<IMigrator>().MigrateAsync(PreviousMigrationId);
        }

        await SeedAsync();

        // A fresh context (a new app process, as an upgrade is) applies the migration under test.
        await using (var headContext = NewScratchContext())
        {
            await headContext.Database.MigrateAsync();
        }

        _afterUpgrade = await ReadNamesAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDownAsync()
    {
        if (_adminConnectionString != null)
            await ExecuteAdminSqlAsync($"DROP DATABASE IF EXISTS {ScratchDatabaseName} WITH (FORCE)");
    }

    /// <summary>
    /// Panoply Directory holds a clashing group of three (10, 11, 13), a Run Profile already named as the first rename
    /// would be (12), and a name nothing shares (14). Glitterband Finance shares Panoply's "Full Import" (20), which is no
    /// clash, and holds its own duplicate of it (21).
    /// </summary>
    private async Task SeedAsync()
    {
        await using var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO "ConnectorDefinitions" ("Id", "Name", "Created", "CreatedByType", "LastUpdatedByType", "BuiltIn",
                "SupportsFullImport", "SupportsDeltaImport", "SupportsExport", "SupportsPartitions",
                "SupportsPartitionContainers", "SupportsSecondaryExternalId", "SupportsUserSelectedExternalId",
                "SupportsUserSelectedAttributeTypes", "SupportsAutoConfirmExport", "SupportsParallelExport")
            VALUES (1, 'Test Connector', now(), 0, 0, false, true, true, true, false, false, false, false, false, false, false);
            INSERT INTO "ConnectedSystems" ("Id", "Name", "Created", "CreatedByType", "LastUpdatedByType", "Status",
                "ConnectorDefinitionId", "SettingValuesValid", "ObjectMatchingRuleMode")
            VALUES (1, 'Panoply Directory', now(), 0, 0, 0, 1, true, 0),
                   (2, 'Glitterband Finance', now(), 0, 0, 0, 1, true, 0);
            INSERT INTO "ConnectedSystemRunProfiles" ("Id", "Name", "Created", "CreatedByType", "LastUpdatedByType",
                "ConnectedSystemId", "RunType", "PageSize")
            VALUES (10, 'Full Import', now(), 0, 0, 1, 1, 100),
                   (11, 'full import', now(), 0, 0, 1, 1, 100),
                   (12, 'Full Import (2)', now(), 0, 0, 1, 1, 100),
                   (13, ' FULL IMPORT ', now(), 0, 0, 1, 1, 100),
                   (14, 'Delta Import', now(), 0, 0, 1, 2, 100),
                   (20, 'Full Import', now(), 0, 0, 2, 1, 100),
                   (21, 'Full Import', now(), 0, 0, 2, 1, 100);
            """;
        await command.ExecuteNonQueryAsync();
    }

    [TestCase(10, "Full Import")]
    [TestCase(20, "Full Import")]
    public void Upgrade_OldestOfEachClashingGroup_KeepsItsName(int runProfileId, string expected)
    {
        Assert.That(_afterUpgrade[runProfileId], Is.EqualTo(expected));
    }

    [TestCase(12, "Full Import (2)")]
    [TestCase(14, "Delta Import")]
    public void Upgrade_NameNothingElseShares_IsUntouched(int runProfileId, string expected)
    {
        Assert.That(_afterUpgrade[runProfileId], Is.EqualTo(expected));
    }

    [Test]
    public void Upgrade_LaterDuplicates_TakeTheNextFreeNumber()
    {
        using (Assert.EnterMultipleScope())
        {
            // Second of its group, so " (2)", but "Full Import (2)" is taken: the next free number.
            Assert.That(_afterUpgrade[11], Is.EqualTo("full import (3)"));
            // Third of its group, so " (3)", now taken by the rename above; its own name, without the spaces, is kept.
            Assert.That(_afterUpgrade[13], Is.EqualTo("FULL IMPORT (4)"));
            // Names only clash within a Connected System, so Glitterband's numbering starts afresh.
            Assert.That(_afterUpgrade[21], Is.EqualTo("Full Import (2)"));
        }
    }

    [Test]
    public void Upgrade_EveryRunProfileName_IsUniqueWithinItsConnectedSystem()
    {
        var clashing = _afterUpgrade
            .GroupBy(rp => (ConnectedSystemOf(rp.Key), rp.Value.Trim(' ').ToLowerInvariant()))
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        Assert.That(clashing, Is.Empty);
    }

    [Test]
    public async Task AfterUpgrade_ADuplicateDifferingOnlyByCaseOrSpaces_IsRefusedByTheIndexAsync()
    {
        var ex = Assert.ThrowsAsync<PostgresException>(() => InsertAsync(900, Panoply, " delta IMPORT "));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.SqlState, Is.EqualTo(PostgresErrorCodes.UniqueViolation));
            Assert.That(ex.ConstraintName, Is.EqualTo("IX_ConnectedSystemRunProfiles_ConnectedSystemId_LowerTrimName_Unique"));
            Assert.That((await ReadNamesAsync()).Keys, Does.Not.Contain(900));
        }
    }

    [Test]
    public void AfterUpgrade_TheSameNameOnAnotherConnectedSystem_IsAllowed()
    {
        Assert.That(() => InsertAsync(901, Glitterband, "Delta Import"), Throws.Nothing);
    }

    private static int ConnectedSystemOf(int runProfileId) => runProfileId < 20 ? Panoply : Glitterband;

    private async Task InsertAsync(int id, int connectedSystemId, string name)
    {
        await using var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO "ConnectedSystemRunProfiles" ("Id", "Name", "Created", "CreatedByType", "LastUpdatedByType",
                "ConnectedSystemId", "RunType", "PageSize")
            VALUES (@id, @name, now(), 0, 0, @connectedSystemId, 2, 100);
            """;
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("connectedSystemId", connectedSystemId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Dictionary<int, string>> ReadNamesAsync()
    {
        var names = new Dictionary<int, string>();
        await using var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT "Id", "Name" FROM "ConnectedSystemRunProfiles" WHERE "Id" < 900""";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names[reader.GetInt32(0)] = reader.GetString(1);
        return names;
    }

    private JimDbContext NewScratchContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_scratchConnectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    // CREATE/DROP DATABASE cannot be parameterised or run in a transaction; the name is a constant above, never input.
    private Task ExecuteAdminSqlAsync(string sql) => PostgresTestDatabase.ExecuteDatabaseCreateDropAsync(_adminConnectionString, sql);
}
