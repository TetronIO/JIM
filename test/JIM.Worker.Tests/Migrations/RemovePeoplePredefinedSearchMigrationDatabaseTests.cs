// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.PostgresData;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using JIM.TestSupport;
using Npgsql;

namespace JIM.Worker.Tests.Migrations;

/// <summary>
/// Proves the <c>RemovePeoplePredefinedSearch</c> migration: the built-in People search goes, with its attributes and
/// criteria, and every other search stays, including an administrator's own at the same URI.
/// <para>
/// Runs against its own scratch database, created and dropped per test, migrated in two phases exactly as
/// <see cref="AddScheduleFailureHandlingMigrationDatabaseTests"/> does. Opt-in via the same <c>JIM_TEST_RESET_*</c>
/// environment variables as the other <c>RequiresPostgres</c> fixtures.
/// </para>
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class RemovePeoplePredefinedSearchMigrationDatabaseTests
{
    private const string ScratchDatabaseName = "jim_people_search_migration_test";
    private const string PreviousMigrationId = "20261228152014_AddPredefinedSearchCriterionObjectProperty";

    private string _adminConnectionString = null!;
    private string _scratchConnectionString = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL migration data-mapping tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";

        _adminConnectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";
        // Unpooled: the database is dropped between tests, which would leave the next one a dead pooled connection.
        _scratchConnectionString = $"Host={host};Port={port};Database={ScratchDatabaseName};Username={user};Password={pass};Pooling=false";
    }

    [SetUp]
    public async Task SetUpAsync()
    {
        // WITH (FORCE) terminates any connection a previous aborted run left behind.
        await ExecuteAdminSqlAsync($"DROP DATABASE IF EXISTS {ScratchDatabaseName} WITH (FORCE)");
        await ExecuteAdminSqlAsync($"CREATE DATABASE {ScratchDatabaseName}");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDownAsync()
    {
        if (_adminConnectionString != null)
            await ExecuteAdminSqlAsync($"DROP DATABASE IF EXISTS {ScratchDatabaseName} WITH (FORCE)");
    }

    [Test]
    public async Task Migration_BuiltInPeopleSearch_IsRemovedWithWhatItHoldsAsync()
    {
        await MigrateWithSearchesAsync(("People", "people", true), ("Users", "users", true), ("Our People", "our-people", false));

        await using var verifyContext = NewScratchContext();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await verifyContext.PredefinedSearches.Select(s => s.Name).ToListAsync(),
                Is.EquivalentTo(new[] { "Users", "Our People" }));
            Assert.That(await verifyContext.PredefinedSearchAttributes.CountAsync(), Is.EqualTo(2), "one for each search left");
            Assert.That(await verifyContext.PredefinedSearchCriteriaGroups.CountAsync(), Is.EqualTo(4), "a group and its child for each search left");
            Assert.That(await verifyContext.PredefinedSearchCriteria.CountAsync(), Is.EqualTo(2), "one for each search left");
        }
    }

    [Test]
    public async Task Migration_AdministratorsOwnSearchAtTheSameUri_IsKeptAsync()
    {
        await MigrateWithSearchesAsync(("Our People", "people", false));

        await using var verifyContext = NewScratchContext();
        Assert.That(await verifyContext.PredefinedSearches.Select(s => s.Name).ToListAsync(), Is.EqualTo(new[] { "Our People" }));
    }

    /// <summary>Adds the searches to a database at the migration before this one, then applies the rest.</summary>
    private async Task MigrateWithSearchesAsync(params (string Name, string Uri, bool BuiltIn)[] searches)
    {
        await using (var priorContext = NewScratchContext())
        {
            await priorContext.GetService<IMigrator>().MigrateAsync(PreviousMigrationId);

            foreach (var (name, uri, builtIn) in searches)
                await InsertSearchAsync(priorContext, name, uri, builtIn);
        }

        await using var headContext = NewScratchContext();
        await headContext.Database.MigrateAsync();
    }

    /// <summary>
    /// Adds a search with one attribute and a criterion inside a nested group, on a Metaverse Object Type and attribute of
    /// its own. Raw SQL rather than the EF model, which later migrations may move on from this schema.
    /// </summary>
    private static Task InsertSearchAsync(JimDbContext context, string name, string uri, bool builtIn) =>
        ExecuteAsync(context,
            @"WITH type AS (
                INSERT INTO ""MetaverseObjectTypes""
                    (""Name"", ""PluralName"", ""BuiltIn"", ""Created"", ""CreatedByType"", ""LastUpdatedByType"", ""DeletionRule"", ""DeletionTriggerMode"", ""DeletionTriggerConnectedSystemIds"")
                VALUES (@name, @name || 's', false, @created, 0, 0, 0, 0, '{}') RETURNING ""Id""),
              attribute AS (
                INSERT INTO ""MetaverseAttributes""
                    (""Name"", ""BuiltIn"", ""Created"", ""CreatedByType"", ""LastUpdatedByType"", ""AttributePlurality"", ""ContributionMode"", ""RenderingHint"", ""Type"")
                VALUES (@name, false, @created, 0, 0, 0, 0, 0, 1) RETURNING ""Id""),
              search AS (
                INSERT INTO ""PredefinedSearches""
                    (""Name"", ""Uri"", ""BuiltIn"", ""Created"", ""CreatedByType"", ""LastUpdatedByType"", ""IsDefaultForMetaverseObjectType"", ""IsEnabled"", ""MetaverseObjectTypeId"")
                SELECT @name, @uri, @builtIn, @created, 0, 0, false, true, ""Id"" FROM type RETURNING ""Id""),
              searchAttribute AS (
                INSERT INTO ""PredefinedSearchAttributes"" (""PredefinedSearchId"", ""MetaverseAttributeId"", ""Position"")
                SELECT search.""Id"", attribute.""Id"", 0 FROM search, attribute),
              parentGroup AS (
                INSERT INTO ""PredefinedSearchCriteriaGroups"" (""PredefinedSearchId"", ""Position"", ""Type"")
                SELECT ""Id"", 0, 0 FROM search RETURNING ""Id""),
              childGroup AS (
                INSERT INTO ""PredefinedSearchCriteriaGroups"" (""ParentGroupId"", ""Position"", ""Type"")
                SELECT ""Id"", 0, 0 FROM parentGroup RETURNING ""Id"")
              INSERT INTO ""PredefinedSearchCriteria""
                (""PredefinedSearchCriteriaGroupId"", ""MetaverseAttributeId"", ""ComparisonType"", ""StringValue"", ""CaseSensitive"", ""ValueMode"")
              SELECT childGroup.""Id"", attribute.""Id"", 1, 'PersonEntity', true, 0 FROM childGroup, attribute",
            ("name", name), ("uri", uri), ("builtIn", builtIn));

    private static async Task ExecuteAsync(JimDbContext context, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.Add(new NpgsqlParameter(name, value));
        command.Parameters.Add(new NpgsqlParameter("created", DateTime.UtcNow));

        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();

        await command.ExecuteNonQueryAsync();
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
