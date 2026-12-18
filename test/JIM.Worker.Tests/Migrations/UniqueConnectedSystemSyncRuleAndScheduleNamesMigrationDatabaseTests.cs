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
/// Proves the <c>UniqueConnectedSystemSyncRuleAndScheduleNames</c> migration (#3271, #3272): Connected Systems,
/// Synchronisation Rules and Schedules whose names clash, ignoring case and leading or trailing spaces, are renamed so
/// one keeps its name (the oldest, or for Schedules a built-in one first) and each later one takes the next free " (n)";
/// nothing else changes; and the unique indexes then hold.
/// <para>
/// Runs against its own scratch database, created and dropped per fixture, migrated in two phases as
/// <see cref="UniqueRunProfileNamesPerConnectedSystemMigrationDatabaseTests"/> does: first to the previous migration,
/// where the duplicates are seeded as an upgrading customer's database holds them, then to head. Opt-in via the same
/// <c>JIM_TEST_RESET_*</c> environment variables as the other <c>RequiresPostgres</c> fixtures.
/// </para>
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class UniqueConnectedSystemSyncRuleAndScheduleNamesMigrationDatabaseTests
{
    private const string ScratchDatabaseName = "jim_3271_unique_names_test";
    private const string PreviousMigrationId = "20261217212144_ConfigurationChangePreviewSyncRule";

    private static readonly Guid BuiltInRetention = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid TheirRetention = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid Nightly = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly Guid NightlyUpper = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly Guid NightlySpaced = Guid.Parse("00000000-0000-0000-0000-000000000005");
    private static readonly Guid Hourly = Guid.Parse("00000000-0000-0000-0000-000000000006");

    private string _adminConnectionString = null!;
    private string _scratchConnectionString = null!;

    private Dictionary<int, string> _connectedSystems = new();
    private Dictionary<int, string> _syncRules = new();
    private Dictionary<Guid, string> _schedules = new();

    [OneTimeSetUp]
    public async Task OneTimeSetUpAsync()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL unique name migration tests.");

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

        _connectedSystems = await ReadNamesAsync<int>("ConnectedSystems");
        _syncRules = await ReadNamesAsync<int>("SyncRules");
        _schedules = await ReadNamesAsync<Guid>("Schedules");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDownAsync()
    {
        if (_adminConnectionString != null)
            await ExecuteAdminSqlAsync($"DROP DATABASE IF EXISTS {ScratchDatabaseName} WITH (FORCE)");
    }

    /// <summary>
    /// Connected Systems: a clashing group of three (1, 2, 4), one already named as the first rename would be (3), and one
    /// nothing shares (5). Synchronisation Rules, on two Connected Systems, clash across them (10, 11, 12), since rule names
    /// are unique across JIM. Schedules: an administrator's Schedule older than the built-in one it clashes with (2, 1), a
    /// clashing group of three that only an exact-match index allowed (3, 4, 5), and one nothing shares (6).
    /// </summary>
    private async Task SeedAsync()
    {
        await using var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO "ConnectorDefinitions" ("Id", "Name", "Created", "CreatedByType", "LastUpdatedByType", "BuiltIn",
                "SupportsFullImport", "SupportsDeltaImport", "SupportsExport", "SupportsPartitions",
                "SupportsPartitionContainers", "SupportsSecondaryExternalId", "SupportsUserSelectedExternalId",
                "SupportsUserSelectedAttributeTypes", "SupportsAutoConfirmExport", "SupportsParallelExport")
            VALUES (1, 'Test Connector', now(), 0, 0, false, true, true, true, false, false, false, false, false, false, false);
            INSERT INTO "ConnectedSystems" ("Id", "Name", "Created", "CreatedByType", "LastUpdatedByType", "Status",
                "ConnectorDefinitionId", "SettingValuesValid", "ObjectMatchingRuleMode")
            VALUES (1, 'Panoply Directory', now(), 0, 0, 0, 1, true, 0),
                   (2, 'panoply directory', now(), 0, 0, 0, 1, true, 0),
                   (3, 'Panoply Directory (2)', now(), 0, 0, 0, 1, true, 0),
                   (4, ' PANOPLY DIRECTORY ', now(), 0, 0, 0, 1, true, 0),
                   (5, 'Glitterband Finance', now(), 0, 0, 0, 1, true, 0);
            INSERT INTO "ConnectedSystemObjectTypes" ("Id", "ConnectedSystemId", "Created", "Name",
                "RemoveContributedAttributesOnObsoletion", "Selected")
            VALUES (1, 1, now(), 'user', false, true),
                   (2, 5, now(), 'user', false, true);
            INSERT INTO "MetaverseObjectTypes" ("Id", "BuiltIn", "Created", "CreatedByType", "DeletionRule",
                "DeletionTriggerMode", "LastUpdatedByType", "Name", "PluralName", "DeletionTriggerConnectedSystemIds")
            VALUES (1, false, now(), 0, 0, 0, 0, 'Person', 'People', ARRAY[]::integer[]);
            INSERT INTO "SyncRules" ("Id", "Name", "ConnectedSystemId", "ConnectedSystemObjectTypeId", "Created",
                "CreatedByType", "Direction", "Enabled", "EnforceState", "InboundOutOfScopeAction", "LastUpdatedByType",
                "MetaverseObjectTypeId", "OutboundDeprovisionAction", "OutboundOutOfScopeAction")
            VALUES (10, 'Users In', 1, 1, now(), 0, 1, false, false, 0, 0, 1, 0, 0),
                   (11, 'users in', 5, 2, now(), 0, 1, false, false, 0, 0, 1, 0, 0),
                   (12, ' USERS IN', 5, 2, now(), 0, 1, false, false, 0, 0, 1, 0, 0),
                   (13, 'Users Out', 5, 2, now(), 0, 2, false, false, 0, 0, 1, 0, 0);
            INSERT INTO "Schedules" ("Id", "Name", "BuiltIn", "Created", "CreatedByType", "IsEnabled", "LastUpdatedByType",
                "OnStepFailure", "PatternType", "TriggerType")
            VALUES ('{BuiltInRetention}', 'History Retention Cleanup', true, now() - interval '1 day', 0, true, 0, 0, 0, 0),
                   ('{TheirRetention}', 'history retention cleanup', false, now() - interval '10 days', 0, true, 0, 0, 0, 0),
                   ('{Nightly}', 'Nightly', false, now() - interval '5 days', 0, true, 0, 0, 0, 0),
                   ('{NightlyUpper}', 'NIGHTLY', false, now() - interval '3 days', 0, true, 0, 0, 0, 0),
                   ('{NightlySpaced}', ' nightly ', false, now() - interval '2 days', 0, true, 0, 0, 0, 0),
                   ('{Hourly}', 'Hourly', false, now(), 0, true, 0, 0, 0, 0);
            """;
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public void Upgrade_ConnectedSystems_OldestKeepsItsNameAndLaterDuplicatesTakeTheNextFreeNumber()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_connectedSystems[1], Is.EqualTo("Panoply Directory"));
            // Second of its group, so " (2)", but "Panoply Directory (2)" is taken: the next free number.
            Assert.That(_connectedSystems[2], Is.EqualTo("panoply directory (3)"));
            Assert.That(_connectedSystems[3], Is.EqualTo("Panoply Directory (2)"));
            // Third of its group, so " (3)", now taken by the rename above; its own spelling, without the spaces, is kept.
            Assert.That(_connectedSystems[4], Is.EqualTo("PANOPLY DIRECTORY (4)"));
            Assert.That(_connectedSystems[5], Is.EqualTo("Glitterband Finance"));
        }
    }

    [Test]
    public void Upgrade_SyncRules_ClashesAcrossConnectedSystemsAreRenamed()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_syncRules[10], Is.EqualTo("Users In"));
            Assert.That(_syncRules[11], Is.EqualTo("users in (2)"), "names are unique across JIM, not per Connected System");
            Assert.That(_syncRules[12], Is.EqualTo("USERS IN (3)"));
            Assert.That(_syncRules[13], Is.EqualTo("Users Out"));
        }
    }

    [Test]
    public void Upgrade_Schedules_ABuiltInScheduleKeepsItsNameOverAnOlderOneAndOtherwiseTheOldestDoes()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_schedules[BuiltInRetention], Is.EqualTo("History Retention Cleanup"), "a built-in Schedule's name belongs to JIM");
            Assert.That(_schedules[TheirRetention], Is.EqualTo("history retention cleanup (2)"));
            Assert.That(_schedules[Nightly], Is.EqualTo("Nightly"));
            Assert.That(_schedules[NightlyUpper], Is.EqualTo("NIGHTLY (2)"));
            Assert.That(_schedules[NightlySpaced], Is.EqualTo("nightly (3)"));
            Assert.That(_schedules[Hourly], Is.EqualTo("Hourly"));
        }
    }

    [TestCase("ConnectedSystems", NameIndexes.ConnectedSystems)]
    [TestCase("SyncRules", NameIndexes.SyncRules)]
    [TestCase("Schedules", NameIndexes.Schedules)]
    public async Task AfterUpgrade_TheIndexExistsAndTheExactMatchScheduleIndexIsGoneAsync(string table, string index)
    {
        await using var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT indexname FROM pg_indexes WHERE tablename = @table""";
        command.Parameters.AddWithValue("table", table);
        var indexes = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                indexes.Add(reader.GetString(0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(indexes, Does.Contain(index));
            Assert.That(indexes, Does.Not.Contain("IX_Schedules_Name"));
        }
    }

    [Test]
    public void AfterUpgrade_AConnectedSystemDifferingOnlyByCaseOrSpaces_IsRefusedByTheIndex()
    {
        var ex = Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("""
            INSERT INTO "ConnectedSystems" ("Id", "Name", "Created", "CreatedByType", "LastUpdatedByType", "Status",
                "ConnectorDefinitionId", "SettingValuesValid", "ObjectMatchingRuleMode")
            VALUES (900, ' glitterband FINANCE ', now(), 0, 0, 0, 1, true, 0)
            """));

        Assert.That(ex!.ConstraintName, Is.EqualTo(NameIndexes.ConnectedSystems));
    }

    [Test]
    public void AfterUpgrade_ASyncRuleDifferingOnlyByCaseOrSpaces_IsRefusedByTheIndex()
    {
        var ex = Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("""
            INSERT INTO "SyncRules" ("Id", "Name", "ConnectedSystemId", "ConnectedSystemObjectTypeId", "Created",
                "CreatedByType", "Direction", "Enabled", "EnforceState", "InboundOutOfScopeAction", "LastUpdatedByType",
                "MetaverseObjectTypeId", "OutboundDeprovisionAction", "OutboundOutOfScopeAction")
            VALUES (900, 'USERS OUT ', 1, 1, now(), 0, 2, false, false, 0, 0, 1, 0, 0)
            """));

        Assert.That(ex!.ConstraintName, Is.EqualTo(NameIndexes.SyncRules));
    }

    [Test]
    public void AfterUpgrade_AScheduleDifferingOnlyByCaseOrSpaces_IsRefusedByTheIndex()
    {
        var ex = Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync($"""
            INSERT INTO "Schedules" ("Id", "Name", "BuiltIn", "Created", "CreatedByType", "IsEnabled", "LastUpdatedByType",
                "OnStepFailure", "PatternType", "TriggerType")
            VALUES ('{Guid.NewGuid()}', ' hourly', false, now(), 0, true, 0, 0, 0, 0)
            """));

        Assert.That(ex!.ConstraintName, Is.EqualTo(NameIndexes.Schedules));
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Dictionary<TId, string>> ReadNamesAsync<TId>(string table) where TId : notnull
    {
        var names = new Dictionary<TId, string>();
        await using var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        // The table name is a constant from this fixture, never input.
        command.CommandText = $"""SELECT "Id", "Name" FROM "{table}" """;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names[reader.GetFieldValue<TId>(0)] = reader.GetString(1);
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
