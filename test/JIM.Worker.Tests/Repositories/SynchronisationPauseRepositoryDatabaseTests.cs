// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Tasking;
using JIM.PostgresData;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NUnit.Framework;

namespace JIM.Worker.Tests.Repositories;

/// <summary>
/// Real-PostgreSQL verification of the Synchronisation Pause repository methods (#1619). The pause row is a singleton
/// guarded by its key and a check constraint, resumed by one atomic <c>DELETE ... RETURNING</c>, counted by raw
/// <c>ExecuteUpdate</c> statements and announced by a trigger, and the "runs under way" count is derived from the EF
/// model's discriminators, so only a real database can prove any of it, including the races. Opt-in via
/// JIM_TEST_RESET_*; ignored when absent.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class SynchronisationPauseRepositoryDatabaseTests
{
    private static readonly DateTime PausedAt = new(2026, 12, 9, 9, 30, 0, DateTimeKind.Utc);
    private static readonly TimeSpan NotificationTimeout = TimeSpan.FromSeconds(10);

    private string _connectionString = null!;

    private JimDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    private PostgresDataRepository NewRepository() => new(NewContext());

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL synchronisation pause tests.");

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
        await using var ctx = NewContext();
        await ctx.Database.ExecuteSqlRawAsync(@"DELETE FROM ""SynchronisationPauses"";");
        await ctx.Database.ExecuteSqlRawAsync(@"DELETE FROM ""WorkerTasks"";");
    }

    private static SynchronisationPause FullPause() => new()
    {
        PausedAt = PausedAt,
        PausedByType = ActivityInitiatorType.User,
        PausedById = Guid.Parse("b7d1f4a2-0c63-4f0e-9d55-3a1e8c2b7f10"),
        PausedByName = "Ada Admin",
        Reason = "Changing the matching rules",
        WarnAfter = TimeSpan.FromHours(4),
        PauseActivityId = Guid.Parse("2f6c9a10-5d3b-4e8a-8c47-91b0d6e3a5c2"),
        SkippedScheduleRuns = 4,
        RunsStartedByAdministrators = 2
    };

    private async Task<SynchronisationPause?> ReadRowAsync()
    {
        await using var read = NewContext();
        return await read.SynchronisationPauses.AsNoTracking().SingleOrDefaultAsync();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Get and create
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task GetSynchronisationPauseAsync_SynchronisationOn_ReturnsNullAsync()
    {
        using var repository = NewRepository();

        var pause = await repository.Tasking.GetSynchronisationPauseAsync();

        Assert.That(pause, Is.Null);
    }

    [Test]
    public async Task TryCreateSynchronisationPauseAsync_ThenGet_RoundTripsEveryPropertyAsync()
    {
        using var repository = NewRepository();
        var created = await repository.Tasking.TryCreateSynchronisationPauseAsync(FullPause());

        using var readRepository = NewRepository();
        var stored = await readRepository.Tasking.GetSynchronisationPauseAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created, Is.True);
            Assert.That(stored, Is.Not.Null);
            Assert.That(stored!.Id, Is.EqualTo(SynchronisationPause.SingletonId));
            Assert.That(stored.PausedAt, Is.EqualTo(PausedAt));
            Assert.That(stored.PausedByType, Is.EqualTo(ActivityInitiatorType.User));
            Assert.That(stored.PausedById, Is.EqualTo(Guid.Parse("b7d1f4a2-0c63-4f0e-9d55-3a1e8c2b7f10")));
            Assert.That(stored.PausedByName, Is.EqualTo("Ada Admin"));
            Assert.That(stored.Reason, Is.EqualTo("Changing the matching rules"));
            Assert.That(stored.WarnAfter, Is.EqualTo(TimeSpan.FromHours(4)));
            Assert.That(stored.PauseActivityId, Is.EqualTo(Guid.Parse("2f6c9a10-5d3b-4e8a-8c47-91b0d6e3a5c2")));
            Assert.That(stored.SkippedScheduleRuns, Is.EqualTo(4));
            Assert.That(stored.RunsStartedByAdministrators, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task TryCreateSynchronisationPauseAsync_NullOptionals_RoundTripsNullsAsync()
    {
        using var repository = NewRepository();
        var pause = new SynchronisationPause { PausedAt = PausedAt, PausedByType = ActivityInitiatorType.ApiKey, Reason = "Maintenance" };

        await repository.Tasking.TryCreateSynchronisationPauseAsync(pause);

        var stored = await ReadRowAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored!.PausedById, Is.Null);
            Assert.That(stored.PausedByName, Is.Null);
            Assert.That(stored.WarnAfter, Is.Null);
            Assert.That(stored.PauseActivityId, Is.Null);
        }
    }

    [Test]
    public async Task TryCreateSynchronisationPauseAsync_Succeeds_LeavesTheInstanceDetachedAsync()
    {
        await using var context = NewContext();
        using var repository = new PostgresDataRepository(context);
        var pause = FullPause();

        await repository.Tasking.TryCreateSynchronisationPauseAsync(pause);

        Assert.That(context.Entry(pause).State, Is.EqualTo(EntityState.Detached));
    }

    [Test]
    public async Task TryCreateSynchronisationPauseAsync_AlreadyPaused_ReturnsFalseAndKeepsTheFirstRowAsync()
    {
        await using var context = NewContext();
        using var repository = new PostgresDataRepository(context);
        await repository.Tasking.TryCreateSynchronisationPauseAsync(FullPause());

        var second = new SynchronisationPause { PausedAt = PausedAt.AddHours(1), PausedByType = ActivityInitiatorType.System, Reason = "Second" };
        var created = await repository.Tasking.TryCreateSynchronisationPauseAsync(second);

        var stored = await ReadRowAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created, Is.False);
            Assert.That(context.Entry(second).State, Is.EqualTo(EntityState.Detached));
            Assert.That(stored!.Reason, Is.EqualTo("Changing the matching rules"));
            Assert.That(stored.PausedByName, Is.EqualTo("Ada Admin"));
            Assert.That(stored.SkippedScheduleRuns, Is.EqualTo(4));
        }

        // The same context must still be able to save other work: the refused insert must not be left pending on it.
        Assert.That(await repository.Tasking.IncrementSkippedScheduleRunsAsync(), Is.True);
        context.WorkerTasks.Add(NewTask(typeof(HistoryRetentionCleanupWorkerTask), WorkerTaskStatus.Queued));
        await context.SaveChangesAsync();
        Assert.That(await context.WorkerTasks.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task TryCreateSynchronisationPauseAsync_RacedFromTwoContexts_ExactlyOneWinsAsync()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await using (var clear = NewContext())
                await clear.Database.ExecuteSqlRawAsync(@"DELETE FROM ""SynchronisationPauses"";");

            using var first = NewRepository();
            using var second = NewRepository();
            var gate = new TaskCompletionSource();

            async Task<bool> RaceAsync(PostgresDataRepository repository, string who)
            {
                await gate.Task;
                return await repository.Tasking.TryCreateSynchronisationPauseAsync(
                    new SynchronisationPause { PausedAt = PausedAt, PausedByType = ActivityInitiatorType.User, Reason = who });
            }

            var a = RaceAsync(first, "first");
            var b = RaceAsync(second, "second");
            gate.SetResult();
            var results = await Task.WhenAll(a, b);

            Assert.That(results.Count(r => r), Is.EqualTo(1), $"attempt {attempt}: exactly one create must win");
            Assert.That(await ReadRowAsync(), Is.Not.Null);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Delete
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task DeleteSynchronisationPauseAsync_Paused_ReturnsTheRowWithItsFinalCountersAndRemovesItAsync()
    {
        using var repository = NewRepository();
        await repository.Tasking.TryCreateSynchronisationPauseAsync(FullPause());
        await repository.Tasking.IncrementSkippedScheduleRunsAsync();
        await repository.Tasking.IncrementRunsStartedByAdministratorsAsync();
        await repository.Tasking.IncrementRunsStartedByAdministratorsAsync();

        var deleted = await repository.Tasking.DeleteSynchronisationPauseAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.Not.Null);
            Assert.That(deleted!.Reason, Is.EqualTo("Changing the matching rules"));
            Assert.That(deleted.PausedByName, Is.EqualTo("Ada Admin"));
            Assert.That(deleted.PausedAt, Is.EqualTo(PausedAt));
            Assert.That(deleted.SkippedScheduleRuns, Is.EqualTo(5));
            Assert.That(deleted.RunsStartedByAdministrators, Is.EqualTo(4));
            Assert.That(await ReadRowAsync(), Is.Null);
        }
    }

    [Test]
    public async Task DeleteSynchronisationPauseAsync_SynchronisationOn_ReturnsNullAsync()
    {
        using var repository = NewRepository();

        var deleted = await repository.Tasking.DeleteSynchronisationPauseAsync();

        Assert.That(deleted, Is.Null);
    }

    [Test]
    public async Task DeleteSynchronisationPauseAsync_RacedFromTwoContexts_ExactlyOneGetsTheRowAsync()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            using (var seed = NewRepository())
                await seed.Tasking.TryCreateSynchronisationPauseAsync(FullPause());

            using var first = NewRepository();
            using var second = NewRepository();
            var gate = new TaskCompletionSource();

            async Task<SynchronisationPause?> RaceAsync(PostgresDataRepository repository)
            {
                await gate.Task;
                return await repository.Tasking.DeleteSynchronisationPauseAsync();
            }

            var a = RaceAsync(first);
            var b = RaceAsync(second);
            gate.SetResult();
            var results = await Task.WhenAll(a, b);

            Assert.That(results.Count(r => r != null), Is.EqualTo(1), $"attempt {attempt}: exactly one delete must get the row");
            Assert.That(await ReadRowAsync(), Is.Null);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Counters
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task IncrementSkippedScheduleRunsAsync_Paused_AddsOneAndReturnsTrueAsync()
    {
        using var repository = NewRepository();
        await repository.Tasking.TryCreateSynchronisationPauseAsync(FullPause());

        var first = await repository.Tasking.IncrementSkippedScheduleRunsAsync();
        var second = await repository.Tasking.IncrementSkippedScheduleRunsAsync();

        var stored = await ReadRowAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.True);
            Assert.That(second, Is.True);
            Assert.That(stored!.SkippedScheduleRuns, Is.EqualTo(6));
            Assert.That(stored.RunsStartedByAdministrators, Is.EqualTo(2), "the other counter must not move");
        }
    }

    [Test]
    public async Task IncrementRunsStartedByAdministratorsAsync_Paused_AddsOneAndReturnsTrueAsync()
    {
        using var repository = NewRepository();
        await repository.Tasking.TryCreateSynchronisationPauseAsync(FullPause());

        var updated = await repository.Tasking.IncrementRunsStartedByAdministratorsAsync();

        var stored = await ReadRowAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated, Is.True);
            Assert.That(stored!.RunsStartedByAdministrators, Is.EqualTo(3));
            Assert.That(stored.SkippedScheduleRuns, Is.EqualTo(4), "the other counter must not move");
        }
    }

    [Test]
    public async Task Increments_SynchronisationOn_ReturnFalseAndCreateNothingAsync()
    {
        using var repository = NewRepository();

        var skipped = await repository.Tasking.IncrementSkippedScheduleRunsAsync();
        var started = await repository.Tasking.IncrementRunsStartedByAdministratorsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(skipped, Is.False);
            Assert.That(started, Is.False);
            Assert.That(await ReadRowAsync(), Is.Null);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The single-row guard
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task SynchronisationPauses_RowWithAnotherId_IsRefusedByTheCheckConstraintAsync()
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            @"INSERT INTO ""SynchronisationPauses"" (""Id"", ""PausedAt"", ""PausedByType"", ""Reason"", ""SkippedScheduleRuns"", ""RunsStartedByAdministrators"")
              VALUES (2, now(), 1, 'second row', 0, 0)", connection);

        var ex = Assert.ThrowsAsync<PostgresException>(async () => await command.ExecuteNonQueryAsync());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.SqlState, Is.EqualTo(PostgresErrorCodes.CheckViolation));
            Assert.That(ex.ConstraintName, Is.EqualTo("CK_SynchronisationPauses_SingleRow"));
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Runs under way
    // ---------------------------------------------------------------------------------------------------------------

    private static IEnumerable<Type> ConcreteWorkerTaskTypes() =>
        typeof(WorkerTask).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(WorkerTask)))
            .OrderBy(t => t.Name, StringComparer.Ordinal);

    private static WorkerTask NewTask(Type type, WorkerTaskStatus status)
    {
        var task = (WorkerTask)Activator.CreateInstance(type)!;
        task.Status = status;
        task.InitiatedByType = ActivityInitiatorType.System;
        task.InitiatedByName = "Synchronisation pause test";
        task.Activity = new Activity
        {
            InitiatedByType = ActivityInitiatorType.System,
            InitiatedByName = "Synchronisation pause test",
            TargetType = ActivityTargetType.ConnectedSystemRunProfile
        };
        if (task is ConfigurationChangePreviewWorkerTask preview)
            preview.ProposedConfigurationPayload = "{}";
        return task;
    }

    [Test]
    public async Task GetSynchronisationRunsUnderWayCountAsync_NoTasks_ReturnsZeroAsync()
    {
        using var repository = NewRepository();

        Assert.That(await repository.Tasking.GetSynchronisationRunsUnderWayCountAsync(), Is.EqualTo(0));
    }

    [Test]
    public async Task GetSynchronisationRunsUnderWayCountAsync_OneTaskOfEveryTypeInMixedStatuses_CountsExactlyTheClassifiedOnesAsync()
    {
        var statuses = Enum.GetValues<WorkerTaskStatus>();
        var types = ConcreteWorkerTaskTypes().ToList();

        // Two tasks of every concrete subtype, cycling through every status, so a type is seen in more than one
        // status and no status is only ever paired with a counted (or an uncounted) type.
        var seeded = new List<WorkerTask>();
        for (var i = 0; i < types.Count; i++)
        {
            seeded.Add(NewTask(types[i], statuses[i % statuses.Length]));
            seeded.Add(NewTask(types[i], statuses[(i + 1) % statuses.Length]));
        }

        await using (var seed = NewContext())
        {
            seed.WorkerTasks.AddRange(seeded);
            await seed.SaveChangesAsync();
        }

        using var repository = NewRepository();
        var count = await repository.Tasking.GetSynchronisationRunsUnderWayCountAsync();

        var expected = seeded.Count(t => SynchronisationWork.Includes(t));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(types, Is.Not.Empty);
            Assert.That(expected, Is.GreaterThan(0).And.LessThan(seeded.Count), "the seed must mix counted and uncounted types");
            Assert.That(count, Is.EqualTo(expected));
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Notification trigger
    // ---------------------------------------------------------------------------------------------------------------

    private async Task<NpgsqlConnection> OpenListeningConnectionAsync(List<string> payloads)
    {
        var connection = new NpgsqlConnection(_connectionString + ";Pooling=false");
        connection.Notification += (_, args) =>
        {
            if (args.Channel == Constants.NotificationChannels.SynchronisationStateChange)
            {
                lock (payloads)
                    payloads.Add(args.Payload);
            }
        };
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"LISTEN \"{Constants.NotificationChannels.SynchronisationStateChange}\"", connection);
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    private static async Task WaitForPayloadsAsync(NpgsqlConnection connection, List<string> payloads, int count)
    {
        using var cts = new CancellationTokenSource(NotificationTimeout);
        while (true)
        {
            lock (payloads)
            {
                if (payloads.Count >= count)
                    return;
            }
            await connection.WaitAsync(cts.Token);
        }
    }

    [Test]
    public async Task Trigger_InsertCounterUpdateAndDelete_NotifiesWithTheOperationAsync()
    {
        var payloads = new List<string>();
        await using var listening = await OpenListeningConnectionAsync(payloads);
        using var repository = NewRepository();

        await repository.Tasking.TryCreateSynchronisationPauseAsync(FullPause());
        await WaitForPayloadsAsync(listening, payloads, 1);

        await repository.Tasking.IncrementSkippedScheduleRunsAsync();
        await WaitForPayloadsAsync(listening, payloads, 2);

        await repository.Tasking.DeleteSynchronisationPauseAsync();
        await WaitForPayloadsAsync(listening, payloads, 3);

        lock (payloads)
            Assert.That(payloads, Is.EqualTo(new[] { "insert", "update", "delete" }));
    }
}
