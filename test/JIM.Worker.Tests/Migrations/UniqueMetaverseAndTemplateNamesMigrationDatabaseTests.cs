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
/// Proves the <c>UniqueMetaverseAndTemplateNames</c> migration (#3298): Metaverse Attributes, Metaverse Object Types (by
/// name and by plural name) and Data Generation Templates whose names clash, ignoring case and leading or trailing
/// spaces, are renamed so one keeps its name (a built-in one first, otherwise the oldest) and each later one takes the
/// next free " (n)"; nothing else changes; and the unique indexes then hold.
/// <para>
/// Runs against its own scratch database, created and dropped per fixture, migrated in two phases as
/// <see cref="UniqueConnectedSystemSyncRuleAndScheduleNamesMigrationDatabaseTests"/> does: first to the previous
/// migration, where the duplicates are seeded as an upgrading customer's database holds them, then to head. Opt-in via
/// the same <c>JIM_TEST_RESET_*</c> environment variables as the other <c>RequiresPostgres</c> fixtures.
/// </para>
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class UniqueMetaverseAndTemplateNamesMigrationDatabaseTests
{
    private const string ScratchDatabaseName = "jim_3298_unique_names_test";
    private const string PreviousMigrationId = "20261218103246_UniqueConnectedSystemSyncRuleAndScheduleNames";

    private string _adminConnectionString = null!;
    private string _scratchConnectionString = null!;

    private Dictionary<int, string> _attributes = new();
    private Dictionary<int, string> _objectTypeNames = new();
    private Dictionary<int, string> _objectTypePluralNames = new();
    private Dictionary<int, string> _templates = new();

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

        _attributes = await ReadNamesAsync("MetaverseAttributes", "Name");
        _objectTypeNames = await ReadNamesAsync("MetaverseObjectTypes", "Name");
        _objectTypePluralNames = await ReadNamesAsync("MetaverseObjectTypes", "PluralName");
        _templates = await ReadNamesAsync("ExampleDataTemplates", "Name");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDownAsync()
    {
        if (_adminConnectionString != null)
            await ExecuteAdminSqlAsync($"DROP DATABASE IF EXISTS {ScratchDatabaseName} WITH (FORCE)");
    }

    /// <summary>
    /// Metaverse Attributes: an administrator's attribute older than the built-in one it clashes with (1, 2), a clashing
    /// group of two with an attribute already named as the first rename would be (3, 4, 5), and one nothing shares (6).
    /// Metaverse Object Types: an administrator's type whose name clashes with a built-in one's but whose plural name does
    /// not (1, 2), and a type whose plural name alone clashes with another's (3, 4). Data Generation Templates: an
    /// administrator's copy of the built-in template under the same name in capitals (1, 2), and one nothing shares (3).
    /// </summary>
    private async Task SeedAsync()
    {
        await ExecuteAsync("""
            INSERT INTO "MetaverseAttributes" ("Id", "Name", "BuiltIn", "AttributePlurality", "ContributionMode", "Created",
                "CreatedByType", "LastUpdatedByType", "RenderingHint", "Type")
            VALUES (1, 'cost centre', false, 0, 0, now(), 0, 0, 0, 1),
                   (2, 'Cost Centre', true, 0, 0, now(), 0, 0, 0, 1),
                   (3, 'Department', false, 0, 0, now(), 0, 0, 0, 1),
                   (4, ' DEPARTMENT ', false, 0, 0, now(), 0, 0, 0, 1),
                   (5, 'Department (2)', false, 0, 0, now(), 0, 0, 0, 1),
                   (6, 'Mail', false, 0, 0, now(), 0, 0, 0, 1);
            INSERT INTO "MetaverseObjectTypes" ("Id", "BuiltIn", "Created", "CreatedByType", "DeletionRule",
                "DeletionTriggerMode", "LastUpdatedByType", "Name", "PluralName", "DeletionTriggerConnectedSystemIds")
            VALUES (1, false, now(), 0, 0, 0, 0, 'user ', 'Accounts', ARRAY[]::integer[]),
                   (2, true, now(), 0, 0, 0, 0, 'User', 'Users', ARRAY[]::integer[]),
                   (3, false, now(), 0, 0, 0, 0, 'Device', 'Devices', ARRAY[]::integer[]),
                   (4, false, now(), 0, 0, 0, 0, 'Gadget', 'DEVICES', ARRAY[]::integer[]);
            INSERT INTO "ExampleDataTemplates" ("Id", "Name", "BuiltIn", "Created", "CreatedByType", "LastUpdatedByType")
            VALUES (1, 'USERS & GROUPS', false, now(), 0, 0),
                   (2, 'Users & Groups', true, now(), 0, 0),
                   (3, 'HR Demo Data', false, now(), 0, 0);
            """);
    }

    [Test]
    public void Upgrade_MetaverseAttributes_ABuiltInAttributeKeepsItsNameAndLaterDuplicatesTakeTheNextFreeNumber()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_attributes[2], Is.EqualTo("Cost Centre"), "a built-in attribute's name belongs to JIM, even over an older one");
            Assert.That(_attributes[1], Is.EqualTo("cost centre (2)"));
            Assert.That(_attributes[3], Is.EqualTo("Department"));
            // Second of its group, so " (2)", but "Department (2)" is taken: the next free number, its own spelling kept.
            Assert.That(_attributes[4], Is.EqualTo("DEPARTMENT (3)"));
            Assert.That(_attributes[5], Is.EqualTo("Department (2)"));
            Assert.That(_attributes[6], Is.EqualTo("Mail"));
        }
    }

    [Test]
    public void Upgrade_MetaverseObjectTypes_NamesAndPluralNamesAreSettledSeparately()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_objectTypeNames[2], Is.EqualTo("User"));
            Assert.That(_objectTypeNames[1], Is.EqualTo("user (2)"));
            Assert.That(_objectTypePluralNames[1], Is.EqualTo("Accounts"), "its plural name clashed with nothing");
            Assert.That(_objectTypeNames[3], Is.EqualTo("Device"));
            Assert.That(_objectTypeNames[4], Is.EqualTo("Gadget"), "its name clashed with nothing");
            Assert.That(_objectTypePluralNames[3], Is.EqualTo("Devices"));
            Assert.That(_objectTypePluralNames[4], Is.EqualTo("DEVICES (2)"));
        }
    }

    [Test]
    public void Upgrade_DataGenerationTemplates_TheBuiltInTemplateKeepsItsName()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_templates[2], Is.EqualTo("Users & Groups"));
            Assert.That(_templates[1], Is.EqualTo("USERS & GROUPS (2)"));
            Assert.That(_templates[3], Is.EqualTo("HR Demo Data"));
        }
    }

    [TestCase("MetaverseAttributes", NameIndexes.MetaverseAttributes)]
    [TestCase("MetaverseObjectTypes", NameIndexes.MetaverseObjectTypes)]
    [TestCase("MetaverseObjectTypes", NameIndexes.MetaverseObjectTypePluralNames)]
    [TestCase("ExampleDataTemplates", NameIndexes.ExampleDataTemplates)]
    public async Task AfterUpgrade_TheIndexExistsAsync(string table, string index)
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

        Assert.That(indexes, Does.Contain(index));
    }

    [Test]
    public void AfterUpgrade_AMetaverseAttributeDifferingOnlyByCaseOrSpaces_IsRefusedByTheIndex()
    {
        var ex = Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("""
            INSERT INTO "MetaverseAttributes" ("Id", "Name", "BuiltIn", "AttributePlurality", "ContributionMode", "Created",
                "CreatedByType", "LastUpdatedByType", "RenderingHint", "Type")
            VALUES (900, ' mail', false, 0, 0, now(), 0, 0, 0, 1)
            """));

        Assert.That(ex!.ConstraintName, Is.EqualTo(NameIndexes.MetaverseAttributes));
    }

    [TestCase(" GADGET", "Widgets", NameIndexes.MetaverseObjectTypes)]
    [TestCase("Widget", "accounts ", NameIndexes.MetaverseObjectTypePluralNames)]
    public void AfterUpgrade_AMetaverseObjectTypeDifferingOnlyByCaseOrSpaces_IsRefusedByTheIndex(string name, string pluralName, string index)
    {
        var ex = Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync($"""
            INSERT INTO "MetaverseObjectTypes" ("Id", "BuiltIn", "Created", "CreatedByType", "DeletionRule",
                "DeletionTriggerMode", "LastUpdatedByType", "Name", "PluralName", "DeletionTriggerConnectedSystemIds")
            VALUES (900, false, now(), 0, 0, 0, 0, '{name}', '{pluralName}', ARRAY[]::integer[])
            """));

        Assert.That(ex!.ConstraintName, Is.EqualTo(index));
    }

    [Test]
    public void AfterUpgrade_ADataGenerationTemplateDifferingOnlyByCaseOrSpaces_IsRefusedByTheIndex()
    {
        var ex = Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync("""
            INSERT INTO "ExampleDataTemplates" ("Id", "Name", "BuiltIn", "Created", "CreatedByType", "LastUpdatedByType")
            VALUES (900, 'hr demo data ', false, now(), 0, 0)
            """));

        Assert.That(ex!.ConstraintName, Is.EqualTo(NameIndexes.ExampleDataTemplates));
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Dictionary<int, string>> ReadNamesAsync(string table, string column)
    {
        var names = new Dictionary<int, string>();
        await using var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        // The table and column names are constants from this fixture, never input.
        command.CommandText = $"""SELECT "Id", "{column}" FROM "{table}" """;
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
