// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Scheduling;
using JIM.Models.Staging;
using JIM.TestSupport;
using JIM.Models.Tasking;
using JIM.PostgresData;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Real-PostgreSQL verification of pausing and resuming synchronisation (#1619) through <c>SynchronisationStateServer</c>:
/// the refusal counter's atomic increment, the pause row and its one Activity under a race, the rollback of a pause made
/// together with a refused task, and the three Activity columns that mark a run started while paused. The in-memory
/// provider has no unique key, no transaction and no <c>ExecuteUpdate</c>, so none of this can be shown without a database.
/// Opt-in via JIM_TEST_RESET_*; ignored when absent.
/// </summary>
[TestFixture]
[Category("RequiresPostgres")]
public class SynchronisationStateDatabaseTests
{
    private static readonly DateTime PausedAt = new(2026, 12, 9, 9, 30, 0, DateTimeKind.Utc);
    private static readonly Guid AdminId = Guid.Parse("b7d1f4a2-0c63-4f0e-9d55-3a1e8c2b7f10");

    private string _connectionString = null!;
    private int _connectedSystemId;
    private int _runProfileId;
    private Guid _scheduleId;

    private JimDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<JimDbContext>()
            .UseNpgsql(_connectionString)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;
        return new JimDbContext(options);
    }

    private JimApplication NewApplication()
    {
        var repository = new PostgresDataRepository(NewContext());
        return new JimApplication(repository, syncRepository: repository.Sync);
    }

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        var dbName = Environment.GetEnvironmentVariable("JIM_TEST_RESET_DB");
        if (string.IsNullOrEmpty(dbName))
            Assert.Ignore("JIM_TEST_RESET_DB not set; skipping real-PostgreSQL synchronisation state tests.");

        var host = Environment.GetEnvironmentVariable("JIM_TEST_RESET_HOST") ?? "localhost";
        var user = Environment.GetEnvironmentVariable("JIM_TEST_RESET_USER") ?? "postgres";
        var pass = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PASSWORD") ?? "postgres";
        var port = Environment.GetEnvironmentVariable("JIM_TEST_RESET_PORT") ?? "5432";
        _connectionString = $"Host={host};Port={port};Database={dbName};Username={user};Password={pass}";

        TestUtilities.SetEnvironmentVariables();
        using var ctx = NewContext();
        ctx.Database.Migrate();
    }

    [SetUp]
    public async Task SetUpAsync()
    {
        await PostgresTestDatabase.ResetAsync(_connectionString);

        // The refusal rows name a Run Profile or a Schedule by a real foreign key, so both must exist.
        await using var seed = NewContext();
        var system = new ConnectedSystem
        {
            Name = "Directory", ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule,
            ConnectorDefinition = new ConnectorDefinition { Name = "JIM Test Connector", BuiltIn = true }
        };
        seed.ConnectedSystems.Add(system);
        await seed.SaveChangesAsync();
        var runProfile = new ConnectedSystemRunProfile
            { ConnectedSystemId = system.Id, Name = "Full Synchronisation", RunType = ConnectedSystemRunType.FullSynchronisation };
        var schedule = new Schedule { Id = Guid.NewGuid(), Name = "Nightly" };
        seed.ConnectedSystemRunProfiles.Add(runProfile);
        seed.Schedules.Add(schedule);
        await seed.SaveChangesAsync();
        _connectedSystemId = system.Id;
        _runProfileId = runProfile.Id;
        _scheduleId = schedule.Id;
    }

    private async Task<List<Activity>> ReadSynchronisationActivitiesAsync()
    {
        await using var read = NewContext();
        return await read.Activities.AsNoTracking().Where(a => a.TargetType == ActivityTargetType.Synchronisation).ToListAsync();
    }

    private async Task<int> CountPauseRowsAsync()
    {
        await using var read = NewContext();
        return await read.SynchronisationPauses.AsNoTracking().CountAsync();
    }

    private static Activity RefusalRow(DateTime pausedAt, Guid? initiatedById, int? runProfileId, Guid? scheduleId, ActivityInitiatorType initiatorType = ActivityInitiatorType.User,
        ActivityTargetType targetType = ActivityTargetType.Synchronisation, ActivityTargetOperationType operation = ActivityTargetOperationType.RefuseRun) => new()
    {
        Id = Guid.NewGuid(),
        Created = DateTime.UtcNow,
        Status = ActivityStatus.CompleteWithWarning,
        TargetType = targetType,
        TargetOperationType = operation,
        TargetName = "Synchronisation",
        InitiatedByType = initiatorType,
        InitiatedById = initiatedById,
        InitiatedByName = "Ada Admin",
        ConnectedSystemRunProfileId = runProfileId,
        ScheduleId = scheduleId,
        AggregationWindowStart = pausedAt,
        AttemptCount = 1,
        FirstSeen = pausedAt,
        LastSeen = pausedAt
    };

    private async Task<Guid> SeedAsync(Activity activity)
    {
        await using var ctx = NewContext();
        ctx.Activities.Add(activity);
        await ctx.SaveChangesAsync();
        return activity.Id;
    }

    private async Task<Activity> ReloadAsync(Guid id)
    {
        await using var read = NewContext();
        return await read.Activities.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The refusal counter
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task IncrementAggregatedSynchronisationRefusalAsync_MatchingRow_AddsOneAndMovesLastSeenAsync()
    {
        var id = await SeedAsync(RefusalRow(PausedAt, AdminId, runProfileId: _runProfileId, scheduleId: null));
        var later = PausedAt.AddMinutes(5);
        var repository = new PostgresDataRepository(NewContext());

        var incremented = await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(
            PausedAt, ActivityInitiatorType.User, AdminId, _runProfileId, null, later);

        var row = await ReloadAsync(id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(incremented, Is.True);
            Assert.That(row.AttemptCount, Is.EqualTo(2));
            Assert.That(row.LastSeen, Is.EqualTo(later));
            Assert.That(row.FirstSeen, Is.EqualTo(PausedAt));
        }
    }

    [Test]
    public async Task IncrementAggregatedSynchronisationRefusalAsync_ScheduleRow_MatchesOnScheduleAsync()
    {
        var scheduleId = _scheduleId;
        var id = await SeedAsync(RefusalRow(PausedAt, null, runProfileId: null, scheduleId, ActivityInitiatorType.System));
        var repository = new PostgresDataRepository(NewContext());

        var incremented = await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(
            PausedAt, ActivityInitiatorType.System, null, null, scheduleId, PausedAt.AddMinutes(1));

        Assert.That(incremented, Is.True);
        Assert.That((await ReloadAsync(id)).AttemptCount, Is.EqualTo(2));
    }

    [Test]
    public async Task IncrementAggregatedSynchronisationRefusalAsync_DifferentPauseInitiatorOrTarget_MatchesNothingAsync()
    {
        var id = await SeedAsync(RefusalRow(PausedAt, AdminId, runProfileId: _runProfileId, scheduleId: null));
        var repository = new PostgresDataRepository(NewContext());
        var later = PausedAt.AddMinutes(5);

        var results = new[]
        {
            // A different pause (its start differs).
            await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(PausedAt.AddHours(1), ActivityInitiatorType.User, AdminId, _runProfileId, null, later),
            // A different person.
            await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(PausedAt, ActivityInitiatorType.User, Guid.NewGuid(), _runProfileId, null, later),
            // A different kind of initiator.
            await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(PausedAt, ActivityInitiatorType.ApiKey, AdminId, _runProfileId, null, later),
            // A different Run Profile.
            await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(PausedAt, ActivityInitiatorType.User, AdminId, _runProfileId + 1, null, later),
            // A Schedule where the row is a Run Profile.
            await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(PausedAt, ActivityInitiatorType.User, AdminId, null, Guid.NewGuid(), later),
            // No initiator id where the row has one.
            await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(PausedAt, ActivityInitiatorType.User, null, _runProfileId, null, later)
        };

        var row = await ReloadAsync(id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Is.All.False);
            Assert.That(row.AttemptCount, Is.EqualTo(1));
            Assert.That(row.LastSeen, Is.EqualTo(PausedAt));
        }
    }

    [Test]
    public async Task IncrementAggregatedSynchronisationRefusalAsync_RowOfAnotherTargetType_MatchesNothingAsync()
    {
        var other = RefusalRow(PausedAt, AdminId, runProfileId: _runProfileId, scheduleId: null,
            targetType: ActivityTargetType.Authentication, operation: ActivityTargetOperationType.Create);
        var id = await SeedAsync(other);
        var repository = new PostgresDataRepository(NewContext());

        var incremented = await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(
            PausedAt, ActivityInitiatorType.User, AdminId, _runProfileId, null, PausedAt.AddMinutes(5));

        Assert.That(incremented, Is.False);
        Assert.That((await ReloadAsync(id)).AttemptCount, Is.EqualTo(1));
    }

    [Test]
    public async Task IncrementAggregatedSynchronisationRefusalAsync_ConcurrentIncrements_AllCountAsync()
    {
        var id = await SeedAsync(RefusalRow(PausedAt, AdminId, runProfileId: _runProfileId, scheduleId: null));

        await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            var repository = new PostgresDataRepository(NewContext());
            await repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(
                PausedAt, ActivityInitiatorType.User, AdminId, _runProfileId, null, PausedAt.AddSeconds(i));
        }));

        Assert.That((await ReloadAsync(id)).AttemptCount, Is.EqualTo(21));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Pause and resume
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task PauseAsync_ThenResumeAsync_LeavesOnePauseAndOneResumeActivityAsync()
    {
        using var jim = NewApplication();

        var paused = await jim.SynchronisationState.PauseAsync("Rework matching", null, ActivityInitiatorType.User, AdminId, "Ada Admin");
        var resumed = await jim.SynchronisationState.ResumeAsync("Done", ActivityInitiatorType.User, AdminId, "Ada Admin");

        var activities = await ReadSynchronisationActivitiesAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paused.Paused, Is.True);
            Assert.That(paused.Pause.PauseActivityId, Is.Not.Null);
            Assert.That(resumed.Resumed, Is.True);
            Assert.That(await CountPauseRowsAsync(), Is.Zero);
            Assert.That(activities.Count(a => a.TargetOperationType == ActivityTargetOperationType.Pause), Is.EqualTo(1));
            Assert.That(activities.Count(a => a.TargetOperationType == ActivityTargetOperationType.Resume), Is.EqualTo(1));
            Assert.That(activities.Single(a => a.TargetOperationType == ActivityTargetOperationType.Pause).Id, Is.EqualTo(paused.Pause.PauseActivityId));
        }
    }

    [Test]
    public async Task PauseAsync_RacedFromTwoApplications_LeavesExactlyOnePauseRowAndOnePauseActivityAsync()
    {
        using var first = NewApplication();
        using var second = NewApplication();

        var results = await Task.WhenAll(
            first.SynchronisationState.PauseAsync("First", null, ActivityInitiatorType.User, AdminId, "Ada Admin"),
            second.SynchronisationState.PauseAsync("Second", null, ActivityInitiatorType.User, AdminId, "Ada Admin"));

        var activities = await ReadSynchronisationActivitiesAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await CountPauseRowsAsync(), Is.EqualTo(1));
            Assert.That(activities.Count(a => a.TargetOperationType == ActivityTargetOperationType.Pause), Is.EqualTo(1));
            Assert.That(results.Count(r => r.Paused), Is.EqualTo(1));
            Assert.That(results.Select(r => r.Pause.PausedAt).Distinct().Count(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task PauseAndQueueAsync_TaskRefused_LeavesNoPauseRowAndNoPauseActivityAsync()
    {
        using var jim = NewApplication();
        // A configuration change preview must carry the Activity it was started under, so this task is refused.
        var refused = new ConfigurationChangePreviewWorkerTask();

        var result = await jim.SynchronisationState.PauseAndQueueAsync(
            "Delete everything", null, refused, ActivityInitiatorType.User, AdminId, "Ada Admin");

        var activities = await ReadSynchronisationActivitiesAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Task.Success, Is.False);
            Assert.That(result.Pause, Is.Null);
            Assert.That(await CountPauseRowsAsync(), Is.Zero);
            Assert.That(activities.Where(a => a.TargetOperationType == ActivityTargetOperationType.Pause), Is.Empty);
        }
    }

    [Test]
    public async Task PauseAndQueueAsync_TaskQueued_CommitsThePauseItsActivityAndTheTaskTogetherAsync()
    {
        using var jim = NewApplication();
        var task = ClearConnectedSystemObjectsWorkerTask.ForUser(_connectedSystemId, AdminId, "Ada Admin");

        var result = await jim.SynchronisationState.PauseAndQueueAsync(
            "Delete everything", null, task, ActivityInitiatorType.User, AdminId, "Ada Admin");

        var activities = await ReadSynchronisationActivitiesAsync();
        await using var read = NewContext();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Task.Success, Is.True, result.Task.ErrorMessage);
            Assert.That(result.Pause?.Paused, Is.True);
            Assert.That(await CountPauseRowsAsync(), Is.EqualTo(1));
            Assert.That(activities.Count(a => a.TargetOperationType == ActivityTargetOperationType.Pause), Is.EqualTo(1));
            Assert.That(await read.WorkerTasks.AsNoTracking().CountAsync(t => t.Id == result.Task.WorkerTaskId), Is.EqualTo(1),
                "the task was committed with the pause");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // A run requested by hand while paused, end to end
    // ---------------------------------------------------------------------------------------------------------------

    private SynchronisationWorkerTask RunRequest(bool runWhilePaused = false) => new(_connectedSystemId, _runProfileId)
    {
        InitiatedByType = ActivityInitiatorType.User,
        InitiatedById = AdminId,
        InitiatedByName = "Ada Admin",
        RunWhilePaused = runWhilePaused
    };

    [Test]
    public async Task CreateWorkerTaskAsync_RefusedTwiceWhilePaused_CountsBothOnOneRefusalActivityAndNoRunActivityAsync()
    {
        using var jim = NewApplication();
        await jim.SynchronisationState.PauseAsync("Rework matching", null, ActivityInitiatorType.User, AdminId, "Ada Admin");

        // Each request reads the pause back from the database, so this shows the refusal row is found again by the pause's
        // start as the database stores it, which the in-memory provider cannot.
        var first = await jim.Tasking.CreateWorkerTaskAsync(RunRequest());
        using var another = NewApplication();
        var second = await another.Tasking.CreateWorkerTaskAsync(RunRequest());

        await using var read = NewContext();
        var refusals = (await ReadSynchronisationActivitiesAsync()).Where(a => a.TargetOperationType == ActivityTargetOperationType.RefuseRun).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Refusal, Is.EqualTo(WorkerTaskRefusal.SynchronisationPaused));
            Assert.That(second.Refusal, Is.EqualTo(WorkerTaskRefusal.SynchronisationPaused));
            Assert.That(refusals, Has.Count.EqualTo(1));
            Assert.That(refusals.Single().AttemptCount, Is.EqualTo(2));
            Assert.That(refusals.Single().ConnectedSystemRunProfileId, Is.EqualTo(_runProfileId));
            Assert.That(await read.Activities.AsNoTracking().CountAsync(a => a.TargetType == ActivityTargetType.ConnectedSystemRunProfile), Is.Zero,
                "a refused run leaves nothing that run history could read as a run");
            Assert.That(await read.WorkerTasks.AsNoTracking().CountAsync(), Is.Zero);
        }
    }

    [Test]
    public async Task CreateWorkerTaskAsync_FlaggedToRunWhilePaused_QueuesMarksTheRunAndCountsItAsync()
    {
        using var jim = NewApplication();
        var paused = await jim.SynchronisationState.PauseAsync("Rework matching", null, ActivityInitiatorType.User, AdminId, "Ada Admin");

        var result = await jim.Tasking.CreateWorkerTaskAsync(RunRequest(runWhilePaused: true));

        await using var read = NewContext();
        var run = await read.Activities.AsNoTracking().SingleAsync(a => a.TargetType == ActivityTargetType.ConnectedSystemRunProfile);
        var pause = await read.SynchronisationPauses.AsNoTracking().SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True, result.ErrorMessage);
            Assert.That(run.StartedWhilePausedBy, Is.EqualTo("Ada Admin"));
            Assert.That(run.StartedWhilePausedReason, Is.EqualTo("Rework matching"));
            Assert.That(run.StartedWhilePausedActivityId, Is.EqualTo(paused.Pause.PauseActivityId));
            Assert.That(pause.RunsStartedByAdministrators, Is.EqualTo(1));
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The "started while paused" columns
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Activity_StartedWhilePausedColumns_RoundTripAsync()
    {
        var pauseActivityId = Guid.NewGuid();
        var activity = RefusalRow(PausedAt, AdminId, _runProfileId, null, operation: ActivityTargetOperationType.Execute);
        activity.StartedWhilePausedBy = "Ada Admin";
        activity.StartedWhilePausedReason = new string('r', SynchronisationPause.ReasonMaxLength);
        activity.StartedWhilePausedActivityId = pauseActivityId;
        var id = await SeedAsync(activity);

        var row = await ReloadAsync(id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.StartedWhilePausedBy, Is.EqualTo("Ada Admin"));
            Assert.That(row.StartedWhilePausedReason, Has.Length.EqualTo(SynchronisationPause.ReasonMaxLength));
            Assert.That(row.StartedWhilePausedActivityId, Is.EqualTo(pauseActivityId));
        }
    }
}
