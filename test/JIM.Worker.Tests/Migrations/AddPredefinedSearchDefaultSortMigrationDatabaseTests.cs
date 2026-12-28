// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Search;
using JIM.PostgresData;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using NUnit.Framework;

namespace JIM.Worker.Tests.Migrations;

/// <summary>
/// The AddPredefinedSearchDefaultSort migration's data step: an upgraded deployment's built-in joiner and leaver
/// searches receive their sorts, and nothing else does.
/// </summary>
/// <remarks>
/// Runs against its own scratch database, migrated to the previous migration, seeded with raw SQL, then to head.
/// Opt-in via the same <c>JIM_TEST_RESET_*</c> environment variables as the other <c>RequiresPostgres</c> fixtures.
/// </remarks>
[TestFixture]
[Category("RequiresPostgres")]
public class AddPredefinedSearchDefaultSortMigrationDatabaseTests
{
    private const string ScratchDatabaseName = "jim_3402_migration_test";
    private const string MigrationId = "20261228091827_AddPredefinedSearchDefaultSort";
    private const string PreviousMigrationId = "20261227081231_RemoveServicePrincipalsPredefinedSearch";

    private string _adminConnectionString = null!;
    private string _scratchConnectionString = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUpAsync()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL migration data-mapping tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";

        _adminConnectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";
        _scratchConnectionString = $"Host={host};Port={port};Database={ScratchDatabaseName};Username={user};Password={pass}";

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
    public async Task Migration_SortsTheExistingBuiltInSearchesAndLeavesTheOthersAsync()
    {
        await using (var priorContext = NewScratchContext())
        {
            await priorContext.GetService<IMigrator>().MigrateAsync(PreviousMigrationId);

            var user = new MetaverseObjectType { Name = "User", PluralName = "Users", BuiltIn = true };
            var start = new MetaverseAttribute { Name = Constants.BuiltInAttributes.EmployeeStartDate, Type = AttributeDataType.DateTime, BuiltIn = true };
            var end = new MetaverseAttribute { Name = Constants.BuiltInAttributes.EmployeeEndDate, Type = AttributeDataType.DateTime, BuiltIn = true };
            priorContext.AddRange(user, start, end);
            await priorContext.SaveChangesAsync();

            await InsertSearchAsync(priorContext, user.Id, PredefinedSearch.JoiningSoonUri, builtIn: true, start.Id);
            await InsertSearchAsync(priorContext, user.Id, PredefinedSearch.LeavingSoonUri, builtIn: true, end.Id);
            await InsertSearchAsync(priorContext, user.Id, PredefinedSearch.LeftButStillEnabledUri, builtIn: true, end.Id);
            await InsertSearchAsync(priorContext, user.Id, PredefinedSearch.HaveLeftUri, builtIn: true, end.Id);
            await InsertSearchAsync(priorContext, user.Id, "users", builtIn: true, end.Id);
            // An administrator's own search that happens to be named like a built-in one, and one without the column.
            await InsertSearchAsync(priorContext, user.Id, "Leaving-Soon", builtIn: false, end.Id);
        }

        await using (var headContext = NewScratchContext())
        {
            // The migration under test, not the latest: the unique index on URIs added after it (#3401) refuses the pair
            // below that differ only in case, which this migration must still tell apart.
            await headContext.GetService<IMigrator>().MigrateAsync(MigrationId);
        }

        await using var verifyContext = NewScratchContext();
        var sorts = (await verifyContext.PredefinedSearches.Include(s => s.DefaultSortAttribute).ToListAsync())
            .ToDictionary(s => s.Uri, s => s.GetDefaultSort());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sorts[PredefinedSearch.JoiningSoonUri], Is.EqualTo((Constants.BuiltInAttributes.EmployeeStartDate, false)));
            Assert.That(sorts[PredefinedSearch.LeavingSoonUri], Is.EqualTo((Constants.BuiltInAttributes.EmployeeEndDate, false)));
            Assert.That(sorts[PredefinedSearch.LeftButStillEnabledUri], Is.EqualTo((Constants.BuiltInAttributes.EmployeeEndDate, false)));
            Assert.That(sorts[PredefinedSearch.HaveLeftUri], Is.EqualTo((Constants.BuiltInAttributes.EmployeeEndDate, true)));
            Assert.That(sorts["users"], Is.EqualTo((Constants.BuiltInAttributes.DisplayName, false)));
            Assert.That(sorts["Leaving-Soon"], Is.EqualTo((Constants.BuiltInAttributes.DisplayName, false)));
        }
    }

    // Raw SQL: at this point in the phased migration the model declares columns the table does not have yet.
    private static async Task InsertSearchAsync(JimDbContext context, int typeId, string uri, bool builtIn, int columnAttributeId)
    {
        await context.Database.OpenConnectionAsync();
        await using var command = (NpgsqlCommand)context.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            WITH search AS (
                INSERT INTO "PredefinedSearches"
                    ("Name", "Uri", "BuiltIn", "IsEnabled", "IsDefaultForMetaverseObjectType", "MetaverseObjectTypeId",
                     "Created", "CreatedByType", "LastUpdatedByType")
                VALUES (@uri, @uri, @builtIn, true, false, @typeId, now(), 0, 0)
                RETURNING "Id")
            INSERT INTO "PredefinedSearchAttributes" ("PredefinedSearchId", "MetaverseAttributeId", "Position")
            SELECT "Id", @attributeId, 0 FROM search
            """;
        command.Parameters.AddWithValue("uri", uri);
        command.Parameters.AddWithValue("builtIn", builtIn);
        command.Parameters.AddWithValue("typeId", typeId);
        command.Parameters.AddWithValue("attributeId", columnAttributeId);
        await command.ExecuteNonQueryAsync();
    }

    private JimDbContext NewScratchContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_scratchConnectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.TrackAll)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    private async Task ExecuteAdminSqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
