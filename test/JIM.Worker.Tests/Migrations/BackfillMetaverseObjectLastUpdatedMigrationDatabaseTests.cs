// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Enums;
using JIM.PostgresData;
using JIM.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace JIM.Worker.Tests.Migrations;

/// <summary>
/// Proves the <c>BackfillMetaverseObjectLastUpdated</c> migration (#3403): an object that has never had its last updated
/// date recorded takes the time of its newest recorded change; the record of its creation is not a change; an object with
/// no history stays empty; and a date already recorded is left alone.
/// <para>
/// Runs against its own scratch database, migrated in two phases as
/// <see cref="RepairApiKeyInitiatorsRecordedAsUserMigrationDatabaseTests"/> does. Opt-in via the
/// <c>JIM_TEST_RESET_*</c> environment variables.
/// </para>
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class BackfillMetaverseObjectLastUpdatedMigrationDatabaseTests
{
    private const string ScratchDatabaseName = "jim_3403_last_updated_test";
    private const string PreviousMigrationId = "20261227081231_RemoveServicePrincipalsPredefinedSearch";

    private static readonly DateTime CreatedAt = new(2026, 1, 1, 9, 0, 0, DateTimeKind.Utc);

    private readonly Guid _changedTwice = Guid.NewGuid();
    private readonly Guid _onlyProjected = Guid.NewGuid();
    private readonly Guid _onlyCreated = Guid.NewGuid();
    private readonly Guid _noHistory = Guid.NewGuid();
    private readonly Guid _alreadyDated = Guid.NewGuid();

    private string _adminConnectionString = null!;
    private string _scratchConnectionString = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUpAsync()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL migration data tests.");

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

        await using (var headContext = NewScratchContext())
        {
            await headContext.Database.MigrateAsync();
        }
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDownAsync()
    {
        if (_adminConnectionString != null)
            await ExecuteAdminSqlAsync($"DROP DATABASE IF EXISTS {ScratchDatabaseName} WITH (FORCE)");
    }

    [Test]
    public async Task Migration_ObjectWithRecordedChanges_TakesTheNewestAsync()
    {
        Assert.That(await LastUpdatedAsync(_changedTwice), Is.EqualTo(CreatedAt.AddDays(20)));
    }

    [Test]
    public async Task Migration_ObjectWithNoChangeSinceItsCreation_StaysEmptyAsync()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await LastUpdatedAsync(_onlyProjected), Is.Null);
            Assert.That(await LastUpdatedAsync(_onlyCreated), Is.Null);
            Assert.That(await LastUpdatedAsync(_noHistory), Is.Null);
        }
    }

    [Test]
    public async Task Migration_ObjectWithADateAlready_KeepsItAsync()
    {
        Assert.That(await LastUpdatedAsync(_alreadyDated), Is.EqualTo(CreatedAt.AddDays(30)));
    }

    private async Task SeedAsync()
    {
        await using var connection = await OpenAsync();

        var typeId = (int)(await ScalarAsync(connection, """
            INSERT INTO "MetaverseObjectTypes"
                ("Name", "PluralName", "Created", "CreatedByType", "LastUpdatedByType", "BuiltIn", "DeletionRule",
                 "DeletionTriggerConnectedSystemIds")
            VALUES ('3403 Person', '3403 People', now(), 0, 0, false, 0, '{}')
            RETURNING "Id"
            """))!;

        foreach (var id in new[] { _changedTwice, _onlyProjected, _onlyCreated, _noHistory, _alreadyDated })
            await ExecuteAsync(connection, """
                INSERT INTO "MetaverseObjects" ("Id", "Created", "TypeId", "Status", "DeletionInitiatedByType", "Origin", "ScopeReviewPending")
                VALUES (@id, @created, @typeId, 0, 0, 0, false)
                """, ("id", id), ("created", CreatedAt), ("typeId", typeId));
        await ExecuteAsync(connection, @"UPDATE ""MetaverseObjects"" SET ""LastUpdated"" = @date WHERE ""Id"" = @id",
            ("date", CreatedAt.AddDays(30)), ("id", _alreadyDated));

        await InsertChangeAsync(connection, _changedTwice, ObjectChangeType.Projected, CreatedAt);
        await InsertChangeAsync(connection, _changedTwice, ObjectChangeType.AttributeFlow, CreatedAt.AddDays(20));
        await InsertChangeAsync(connection, _changedTwice, ObjectChangeType.Disconnected, CreatedAt.AddDays(10));
        await InsertChangeAsync(connection, _onlyProjected, ObjectChangeType.Projected, CreatedAt);
        await InsertChangeAsync(connection, _onlyCreated, ObjectChangeType.Created, CreatedAt);
        await InsertChangeAsync(connection, _alreadyDated, ObjectChangeType.AttributeFlow, CreatedAt.AddDays(20));
    }

    private static Task InsertChangeAsync(NpgsqlConnection connection, Guid metaverseObjectId, ObjectChangeType changeType, DateTime changedAt) =>
        ExecuteAsync(connection, """
            INSERT INTO "MetaverseObjectChanges" ("Id", "MetaverseObjectId", "ChangeTime", "InitiatedByType", "ChangeInitiatorType", "ChangeType")
            VALUES (@id, @objectId, @changedAt, 0, 0, @changeType)
            """, ("id", Guid.NewGuid()), ("objectId", metaverseObjectId), ("changedAt", changedAt), ("changeType", (int)changeType));

    private async Task<DateTime?> LastUpdatedAsync(Guid id)
    {
        await using var connection = await OpenAsync();
        return await ScalarAsync(connection, @"SELECT ""LastUpdated"" FROM ""MetaverseObjects"" WHERE ""Id"" = @id", ("id", id)) as DateTime?;
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = BuildCommand(connection, sql, parameters);
        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = BuildCommand(connection, sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static NpgsqlCommand BuildCommand(NpgsqlConnection connection, string sql, (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(_scratchConnectionString);
        await connection.OpenAsync();
        return connection;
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
