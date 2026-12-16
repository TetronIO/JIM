// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JIM.Application;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Scheduling;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// Check 1 of Pause Synchronisation (#1619): where a Schedule starts. The Scheduler records a due Schedule as Skipped while
/// synchronisation is paused and advances its next run time; "Run now" is refused without the option to run while paused and
/// starts with it; and a Schedule that started before the pause finishes every step.
/// </summary>
[TestFixture]
public class SchedulerServerSynchronisationPauseTests
{
    private const int ConnectedSystemId = 1;

    private Mock<IRepository> _mockRepository = null!;
    private Mock<ISchedulingRepository> _mockSchedulingRepository = null!;
    private Mock<ITaskingRepository> _mockTaskingRepository = null!;
    private Mock<IActivityRepository> _mockActivityRepository = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepository = null!;
    private Mock<IServiceSettingsRepository> _mockServiceSettingsRepository = null!;
    private JimApplication _application = null!;

    private SynchronisationPause? _pause;
    private Dictionary<Guid, List<DateTime?>> _savedNextRunTimes = null!;
    private List<DateTime?> _savedLastRunTimes = null!;
    private List<ScheduleExecution> _createdExecutions = null!;
    private List<WorkerTask> _createdTasks = null!;
    private List<Activity> _createdActivities = null!;

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockSchedulingRepository = new Mock<ISchedulingRepository>();
        _mockTaskingRepository = new Mock<ITaskingRepository>();
        _mockActivityRepository = new Mock<IActivityRepository>();
        _mockConnectedSystemRepository = new Mock<IConnectedSystemRepository>();
        _mockServiceSettingsRepository = new Mock<IServiceSettingsRepository>();

        _mockRepository.Setup(r => r.Scheduling).Returns(_mockSchedulingRepository.Object);
        _mockRepository.Setup(r => r.Tasking).Returns(_mockTaskingRepository.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepository.Object);
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepository.Object);
        _mockRepository.Setup(r => r.ServiceSettings).Returns(_mockServiceSettingsRepository.Object);

        _application = new JimApplication(_mockRepository.Object);

        _pause = new SynchronisationPause
        {
            PausedAt = new DateTime(2026, 12, 9, 14, 2, 0, DateTimeKind.Utc),
            PausedByType = ActivityInitiatorType.User,
            PausedById = Guid.NewGuid(),
            PausedByName = "Alex Morgan",
            Reason = "Reworking attribute precedence for the HR import.",
            PauseActivityId = Guid.NewGuid()
        };
        _savedNextRunTimes = new Dictionary<Guid, List<DateTime?>>();
        _savedLastRunTimes = [];
        _createdExecutions = [];
        _createdTasks = [];
        _createdActivities = [];

        _mockTaskingRepository.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _pause);
        _mockSchedulingRepository.Setup(r => r.GetActiveScheduleExecutionsAsync()).ReturnsAsync(new List<ScheduleExecution>());
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s =>
            {
                if (!_savedNextRunTimes.TryGetValue(s.Id, out var times))
                    _savedNextRunTimes[s.Id] = times = [];
                times.Add(s.NextRunTime);
                _savedLastRunTimes.Add(s.LastRunTime);
            })
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.EmulateConditionalTransitions();
        _mockSchedulingRepository.Setup(r => r.CreateScheduleExecutionAsync(It.IsAny<ScheduleExecution>()))
            .Callback<ScheduleExecution>(e => _createdExecutions.Add(e))
            .Returns(Task.CompletedTask);
        _mockTaskingRepository.Setup(r => r.CreateWorkerTaskAsync(It.IsAny<WorkerTask>()))
            .Callback<WorkerTask>(t => _createdTasks.Add(t))
            .Returns(Task.CompletedTask);
        _mockActivityRepository.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _createdActivities.Add(a))
            .Returns(Task.CompletedTask);

        var connectedSystem = new ConnectedSystem
        {
            Id = ConnectedSystemId,
            Name = "System 1",
            ConnectorDefinition = new ConnectorDefinition { Id = 1, Name = "Test Connector", SupportsPartitions = false },
            Status = ConnectedSystemStatus.Active,
            RunProfiles =
            [
                new ConnectedSystemRunProfile { Id = 100, Name = "Full Import", RunType = ConnectedSystemRunType.FullImport },
                new ConnectedSystemRunProfile { Id = 101, Name = "Full Synchronisation", RunType = ConnectedSystemRunType.FullSynchronisation }
            ]
        };
        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemCoreAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemRunProfilesAsync(It.IsAny<int>())).ReturnsAsync(connectedSystem.RunProfiles.ToList());
    }

    [TearDown]
    public void TearDown()
    {
        _application?.Dispose();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The Scheduler service
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task StartDueSchedulesAsync_Paused_RecordsASkippedExecutionAndAdvancesWithoutStartingAnythingAsync()
    {
        var schedule = CreateSchedule("Hourly HR Import", steps: 2);
        var lastRun = schedule.LastRunTime;
        SetDueSchedules(schedule);

        await _application.Scheduler.StartDueSchedulesAsync();

        var skipped = _createdExecutions.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(skipped.Status, Is.EqualTo(ScheduleExecutionStatus.Skipped));
            Assert.That(skipped.ScheduleId, Is.EqualTo(schedule.Id));
            Assert.That(skipped.ScheduleName, Is.EqualTo("Hourly HR Import"));
            Assert.That(skipped.TotalSteps, Is.EqualTo(2));
            Assert.That(skipped.InitiatedByType, Is.EqualTo(ActivityInitiatorType.System));
            Assert.That(skipped.InitiatedByName, Is.EqualTo("Scheduler Service"));
            Assert.That(skipped.CompletedAt, Is.Not.Null);
            Assert.That(skipped.StartedAt, Is.Null);
            Assert.That(skipped.ErrorMessage, Does.StartWith("Synchronisation is paused by Alex Morgan since "));
            Assert.That(skipped.ErrorMessage, Does.EndWith("Reworking attribute precedence for the HR import."));

            Assert.That(_createdTasks, Is.Empty, "no Worker Tasks");
            Assert.That(_createdActivities, Is.Empty, "no step Activities");
            Assert.That(schedule.LastRunTime, Is.EqualTo(lastRun), "the Schedule did not run, so its last run time stands");
            Assert.That(_savedLastRunTimes.Distinct(), Is.EquivalentTo(new[] { lastRun }));
            Assert.That(_savedNextRunTimes[schedule.Id].Last(), Is.GreaterThan(DateTime.UtcNow), "next run time advanced");
        }

        _mockTaskingRepository.Verify(r => r.IncrementSkippedScheduleRunsAsync(), Times.Once);
    }

    [Test]
    public async Task StartDueSchedulesAsync_PausedAndTheScheduleAlreadyHasAnActiveExecution_IsSkippedForThePauseAndAdvancedAsync()
    {
        var schedule = CreateSchedule("Running Schedule");
        SetDueSchedules(schedule);
        _mockSchedulingRepository.Setup(r => r.GetActiveScheduleExecutionsAsync())
            .ReturnsAsync(new List<ScheduleExecution>
            {
                new() { Id = Guid.NewGuid(), ScheduleId = schedule.Id, Status = ScheduleExecutionStatus.InProgress }
            });

        await _application.Scheduler.StartDueSchedulesAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_createdExecutions.Single().Status, Is.EqualTo(ScheduleExecutionStatus.Skipped));
            Assert.That(_savedNextRunTimes[schedule.Id].Last(), Is.GreaterThan(DateTime.UtcNow));
        }

        _mockTaskingRepository.Verify(r => r.IncrementSkippedScheduleRunsAsync(), Times.Once);
    }

    [Test]
    public async Task StartDueSchedulesAsync_PausedWithSeveralDueSchedules_SkipsEachAndCountsEachAsync()
    {
        var first = CreateSchedule("First");
        var second = CreateSchedule("Second");
        SetDueSchedules(first, second);

        await _application.Scheduler.StartDueSchedulesAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_createdExecutions.Select(e => e.ScheduleName), Is.EquivalentTo(new[] { "First", "Second" }));
            Assert.That(_savedNextRunTimes.Keys, Is.EquivalentTo(new[] { first.Id, second.Id }));
        }

        _mockTaskingRepository.Verify(r => r.IncrementSkippedScheduleRunsAsync(), Times.Exactly(2));
    }

    [Test]
    public async Task StartDueSchedulesAsync_PausedAndRecordingTheSkipFails_StillAdvancesAndProcessesTheOthersAsync()
    {
        var first = CreateSchedule("First");
        var second = CreateSchedule("Second");
        SetDueSchedules(first, second);
        var attempts = 0;
        _mockSchedulingRepository.Setup(r => r.CreateScheduleExecutionAsync(It.IsAny<ScheduleExecution>()))
            .Returns((ScheduleExecution e) =>
            {
                if (++attempts == 1)
                    return Task.FromException(new InvalidOperationException("Simulated database failure"));
                _createdExecutions.Add(e);
                return Task.CompletedTask;
            });

        await _application.Scheduler.StartDueSchedulesAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_savedNextRunTimes[first.Id].Last(), Is.GreaterThan(DateTime.UtcNow), "the failed record does not stop the advance");
            Assert.That(_savedNextRunTimes[second.Id].Last(), Is.GreaterThan(DateTime.UtcNow));
            Assert.That(_createdExecutions.Single().ScheduleName, Is.EqualTo("Second"));
        }
    }

    [Test]
    public async Task StartDueSchedulesAsync_NotPaused_StartsAsItAlwaysHasAndRecordsNothingSkippedAsync()
    {
        _pause = null;
        var schedule = CreateSchedule("Hourly HR Import");
        SetDueSchedules(schedule);

        await _application.Scheduler.StartDueSchedulesAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_createdExecutions.Single().Status, Is.Not.EqualTo(ScheduleExecutionStatus.Skipped));
            Assert.That(_createdTasks, Has.Count.EqualTo(1));
            Assert.That(_createdTasks.Single().RunWhilePaused, Is.False, "a Schedule started while on is never flagged");
        }

        _mockTaskingRepository.Verify(r => r.IncrementSkippedScheduleRunsAsync(), Times.Never);
    }

    [Test]
    public async Task StartDueSchedulesAsync_PausedAppliedBetweenTheReadAndTheStart_IsRecordedAsSkippedNotFailedAsync()
    {
        var schedule = CreateSchedule("Hourly HR Import");
        SetDueSchedules(schedule);
        // The Scheduler reads that synchronisation is on; by the time the start reads it, it is paused.
        var reads = 0;
        _mockTaskingRepository.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => ++reads == 1 ? null : _pause);

        await _application.Scheduler.StartDueSchedulesAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_createdExecutions.Single().Status, Is.EqualTo(ScheduleExecutionStatus.Skipped));
            Assert.That(_createdExecutions.Single().ErrorMessage, Does.StartWith("Synchronisation is paused by"));
            Assert.That(_createdTasks, Is.Empty);
            Assert.That(_savedNextRunTimes[schedule.Id].Last(), Is.GreaterThan(DateTime.UtcNow));
            Assert.That(_createdActivities, Is.Empty, "nobody asked for this run, so there is no refused request to record");
        }

        _mockTaskingRepository.Verify(r => r.IncrementSkippedScheduleRunsAsync(), Times.Once);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Run now
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public void StartScheduleExecutionAsync_PausedWithoutTheOption_ThrowsAndCreatesNothing()
    {
        var schedule = CreateSchedule("Hourly HR Import");
        var lastRun = schedule.LastRunTime;

        var ex = Assert.ThrowsAsync<SynchronisationPausedException>(() => _application.Scheduler.StartScheduleExecutionAsync(
            schedule, ActivityInitiatorType.User, Guid.NewGuid(), "Sam Requester"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Pause, Is.SameAs(_pause));
            Assert.That(ex.Detail, Is.Not.Null);
            Assert.That(ex.Message, Does.StartWith("Synchronisation is paused by Alex Morgan since "));
            Assert.That(_createdExecutions, Is.Empty, "no execution row");
            Assert.That(_createdTasks, Is.Empty, "no tasks");
            Assert.That(schedule.LastRunTime, Is.EqualTo(lastRun));
            Assert.That(_savedLastRunTimes, Is.Empty, "the Schedule was not saved");
        }

        _mockTaskingRepository.Verify(r => r.IncrementRunsStartedByAdministratorsAsync(), Times.Never);
        _mockTaskingRepository.Verify(r => r.IncrementSkippedScheduleRunsAsync(), Times.Never,
            "a refused Run now is not a skipped Schedule run");
    }

    [Test]
    public async Task StartScheduleExecutionAsync_PausedWithoutTheOption_RecordsTheRefusalAgainstTheScheduleAsync()
    {
        var schedule = CreateSchedule("Hourly HR Import");
        var requester = Guid.NewGuid();

        Assert.ThrowsAsync<SynchronisationPausedException>(() => _application.Scheduler.StartScheduleExecutionAsync(
            schedule, ActivityInitiatorType.User, requester, "Sam Requester"));

        var refusal = _createdActivities.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal.TargetType, Is.EqualTo(ActivityTargetType.Synchronisation));
            Assert.That(refusal.TargetOperationType, Is.EqualTo(ActivityTargetOperationType.RefuseRun));
            Assert.That(refusal.TargetName, Is.EqualTo("Hourly HR Import"));
            Assert.That(refusal.ScheduleId, Is.EqualTo(schedule.Id));
            Assert.That(refusal.ConnectedSystemRunProfileId, Is.Null);
            Assert.That(refusal.AggregationWindowStart, Is.EqualTo(_pause!.PausedAt));
            Assert.That(refusal.Status, Is.EqualTo(ActivityStatus.CompleteWithWarning));
            Assert.That(refusal.InitiatedById, Is.EqualTo(requester));
        }
    }

    [Test]
    public async Task StartScheduleExecutionAsync_PausedWithTheOption_StartsFlagsEveryStepAndCountsOnceAsync()
    {
        var schedule = CreateSchedule("Hourly HR Import", steps: 2);

        var execution = await _application.Scheduler.StartScheduleExecutionAsync(
            schedule, ActivityInitiatorType.User, Guid.NewGuid(), "Sam Requester", runWhilePaused: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(execution, Is.Not.Null);
            Assert.That(execution!.Status, Is.EqualTo(ScheduleExecutionStatus.InProgress));
            Assert.That(_createdTasks, Has.Count.EqualTo(2));
            Assert.That(_createdTasks.All(t => t.RunWhilePaused), Is.True, "every step is flagged, so each step's Activity is marked");
        }

        _mockTaskingRepository.Verify(r => r.IncrementRunsStartedByAdministratorsAsync(), Times.Once);
    }

    [Test]
    public async Task StartScheduleExecutionAsync_NotPaused_DoesNotFlagTheStepsAsync()
    {
        _pause = null;
        var schedule = CreateSchedule("Hourly HR Import", steps: 2);

        await _application.Scheduler.StartScheduleExecutionAsync(schedule, ActivityInitiatorType.User, Guid.NewGuid(), "Sam Requester", runWhilePaused: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_createdTasks, Has.Count.EqualTo(2));
            Assert.That(_createdTasks.Any(t => t.RunWhilePaused), Is.False, "nothing is paused, so nothing is marked");
        }

        _mockTaskingRepository.Verify(r => r.IncrementRunsStartedByAdministratorsAsync(), Times.Never);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // A Schedule that started before the pause finishes
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task StartScheduleExecutionAsync_PauseAppliedWhileTheStartIsQueuingSteps_EveryStepIsStillQueuedUnmarkedAsync()
    {
        _pause = null;
        var schedule = CreateSchedule("Two Step Schedule", steps: 2);
        var applied = false;
        _mockTaskingRepository.Setup(r => r.CreateWorkerTaskAsync(It.IsAny<WorkerTask>()))
            .Callback<WorkerTask>(t =>
            {
                _createdTasks.Add(t);
                if (!applied)
                {
                    applied = true;
                    _pause = new SynchronisationPause { PausedAt = DateTime.UtcNow, PausedByName = "Alex Morgan", Reason = "Applied mid-start" };
                }
            })
            .Returns(Task.CompletedTask);

        var execution = await _application.Scheduler.StartScheduleExecutionAsync(schedule, ActivityInitiatorType.System, null, "Scheduler Service");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(execution!.Status, Is.EqualTo(ScheduleExecutionStatus.InProgress));
            Assert.That(_createdTasks, Has.Count.EqualTo(2), "the second step is queued although the pause landed after the first");
            Assert.That(_createdActivities.Where(a => a.TargetType == ActivityTargetType.Synchronisation), Is.Empty, "no step is refused");
            Assert.That(_createdActivities.Any(a => a.StartedWhilePausedBy != null), Is.False, "and none is marked");
        }
    }

    [Test]
    public async Task ConcludeStepGroupAsync_PauseAppliedAfterTheScheduleStarted_ReleasesTheNextStepAsync()
    {
        _pause = null;
        var schedule = CreateSchedule("Two Step Schedule", steps: 2);
        var execution = (await _application.Scheduler.StartScheduleExecutionAsync(schedule, ActivityInitiatorType.System, null, "Scheduler Service"))!;
        execution.Schedule = schedule;

        // The pause is applied while step 0 runs.
        _pause = new SynchronisationPause { PausedAt = DateTime.UtcNow, PausedByName = "Alex Morgan", Reason = "Applied mid-run" };
        _mockTaskingRepository.Setup(r => r.GetNextWaitingStepIndexAsync(execution.Id)).ReturnsAsync(1);

        var stillRunning = await _application.Scheduler.ConcludeStepGroupAsync(
            execution, 0, [new Activity { Status = ActivityStatus.Complete, ScheduleStepIndex = 0 }]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stillRunning, Is.True);
            Assert.That(execution.CurrentStepIndex, Is.EqualTo(1), "the next step group is released");
            Assert.That(execution.Status, Is.EqualTo(ScheduleExecutionStatus.InProgress));
            Assert.That(_createdActivities.Where(a => a.TargetType == ActivityTargetType.Synchronisation), Is.Empty);
        }

        // And the last step finishes the execution.
        _mockTaskingRepository.Setup(r => r.GetNextWaitingStepIndexAsync(execution.Id)).ReturnsAsync((int?)null);
        _mockActivityRepository.Setup(r => r.GetFailedScheduleExecutionActivitiesAsync(execution.Id)).ReturnsAsync(new List<Activity>());

        var finished = await _application.Scheduler.ConcludeStepGroupAsync(
            execution, 1, [new Activity { Status = ActivityStatus.Complete, ScheduleStepIndex = 1 }]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(finished, Is.False);
            Assert.That(execution.Status, Is.EqualTo(ScheduleExecutionStatus.Complete));
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private void SetDueSchedules(params Schedule[] schedules)
    {
        _mockSchedulingRepository.Setup(r => r.GetDueSchedulesAsync(It.IsAny<DateTime>())).ReturnsAsync(schedules.ToList());
    }

    private static Schedule CreateSchedule(string name, int steps = 1)
    {
        var scheduleId = Guid.NewGuid();
        return new Schedule
        {
            Id = scheduleId,
            Name = name,
            IsEnabled = true,
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 2 * * *",
            NextRunTime = DateTime.UtcNow.AddMinutes(-1),
            LastRunTime = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc),
            Steps = Enumerable.Range(0, steps).Select(i => new ScheduleStep
            {
                Id = Guid.NewGuid(),
                ScheduleId = scheduleId,
                StepIndex = i,
                StepType = ScheduleStepType.RunProfile,
                ConnectedSystemId = ConnectedSystemId,
                RunProfileId = 100 + i,
                Name = $"Step {i}",
                ExecutionMode = StepExecutionMode.Sequential
            }).ToList()
        };
    }
}
