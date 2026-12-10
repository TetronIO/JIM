// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.ExampleData;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Tasking.DTOs;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Check 2 of Pause Synchronisation (#1619): where a run is queued by hand. While synchronisation is paused a Run Profile
/// run that is not a Schedule step is refused unless the request says to run while paused; the refusal is recorded once per
/// pause, initiator and target; a run that does start while paused is marked and counted.
/// </summary>
[TestFixture]
public class TaskingServerSynchronisationPauseTests
{
    private const int ConnectedSystemId = 1;
    private const int RunProfileId = 10;
    private static readonly Guid RequesterId = Guid.Parse("0d4a7c1e-6b52-4a8f-9a31-7e2c5f8b1d90");
    private static readonly Guid PauserId = Guid.Parse("b7d1f4a2-0c63-4f0e-9d55-3a1e8c2b7f10");

    private Mock<IRepository> _mockRepository = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepository = null!;
    private Mock<ITaskingRepository> _mockTaskingRepository = null!;
    private Mock<IActivityRepository> _mockActivityRepository = null!;
    private Mock<IExampleDataRepository> _mockExampleDataRepository = null!;
    private Mock<ISchedulingRepository> _mockSchedulingRepository = null!;
    private JimApplication _application = null!;
    private ConnectedSystemRunProfile _runProfile = null!;
    private SynchronisationPause? _pause;
    private List<Activity> _createdActivities = null!;
    private List<WorkerTask> _createdTasks = null!;
    private DateTime _pausedAt;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();

        _createdActivities = [];
        _createdTasks = [];
        _pausedAt = new DateTime(2026, 12, 9, 14, 2, 0, DateTimeKind.Utc);
        _pause = new SynchronisationPause
        {
            PausedAt = _pausedAt,
            PausedByType = ActivityInitiatorType.User,
            PausedById = PauserId,
            PausedByName = "Alex Morgan",
            Reason = "Reworking attribute precedence for the HR import.",
            PauseActivityId = Guid.Parse("2f6c9a10-5d3b-4e8a-8c47-91b0d6e3a5c2")
        };

        _mockRepository = new Mock<IRepository>();
        _mockConnectedSystemRepository = new Mock<IConnectedSystemRepository>();
        _mockTaskingRepository = new Mock<ITaskingRepository>();
        _mockActivityRepository = new Mock<IActivityRepository>();
        _mockExampleDataRepository = new Mock<IExampleDataRepository>();
        _mockSchedulingRepository = new Mock<ISchedulingRepository>();
        _mockRepository.Setup(r => r.Scheduling).Returns(_mockSchedulingRepository.Object);
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepository.Object);
        _mockRepository.Setup(r => r.Tasking).Returns(_mockTaskingRepository.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepository.Object);
        _mockRepository.Setup(r => r.ExampleData).Returns(_mockExampleDataRepository.Object);

        _mockTaskingRepository.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _pause);
        _mockTaskingRepository.Setup(r => r.CreateWorkerTaskAsync(It.IsAny<WorkerTask>()))
            .Callback<WorkerTask>(t => _createdTasks.Add(t))
            .Returns(Task.CompletedTask);

        _mockActivityRepository.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _createdActivities.Add(a))
            .Returns(Task.CompletedTask);

        // The aggregated refusal: increments the matching row the way the real statement does, and reports whether it found one.
        _mockActivityRepository.Setup(r => r.IncrementAggregatedSynchronisationRefusalAsync(
                It.IsAny<DateTime>(), It.IsAny<ActivityInitiatorType>(), It.IsAny<Guid?>(), It.IsAny<int?>(), It.IsAny<Guid?>(), It.IsAny<DateTime>()))
            .ReturnsAsync((DateTime pausedAt, ActivityInitiatorType type, Guid? initiatorId, int? runProfileId, Guid? scheduleId, DateTime lastSeen) =>
            {
                var match = _createdActivities.FirstOrDefault(a =>
                    a.TargetType == ActivityTargetType.Synchronisation
                    && a.TargetOperationType == ActivityTargetOperationType.RefuseRun
                    && a.AggregationWindowStart == pausedAt
                    && a.InitiatedByType == type
                    && a.InitiatedById == initiatorId
                    && a.ConnectedSystemRunProfileId == runProfileId
                    && a.ScheduleId == scheduleId);
                if (match == null)
                    return false;
                match.AttemptCount = (match.AttemptCount ?? 0) + 1;
                match.LastSeen = lastSeen;
                return true;
            });

        _runProfile = new ConnectedSystemRunProfile
        {
            Id = RunProfileId,
            ConnectedSystemId = ConnectedSystemId,
            Name = "Full Import (Glitterband)",
            RunType = ConnectedSystemRunType.FullImport
        };

        var connectedSystem = new ConnectedSystem
        {
            Id = ConnectedSystemId,
            Name = "Panoply Directory",
            ConnectorDefinition = new ConnectorDefinition { Name = "Test Connector", SupportsPartitions = false },
            RunProfiles = [_runProfile]
        };

        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemAsync(ConnectedSystemId, It.IsAny<bool>())).ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemCoreAsync(ConnectedSystemId, It.IsAny<bool>())).ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemRunProfilesAsync(ConnectedSystemId)).ReturnsAsync(() => [_runProfile]);
        _mockExampleDataRepository.Setup(r => r.GetTemplateAsync(It.IsAny<int>()))
            .ReturnsAsync(new ExampleDataTemplate { Id = 1, Name = "Example" });

        _application = new JimApplication(_mockRepository.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _application?.Dispose();
    }

    private static SynchronisationWorkerTask RunRequest(bool runWhilePaused = false) =>
        new(ConnectedSystemId, RunProfileId)
        {
            InitiatedByType = ActivityInitiatorType.User,
            InitiatedById = RequesterId,
            InitiatedByName = "Sam Requester",
            RunWhilePaused = runWhilePaused
        };

    private static SynchronisationWorkerTask ScheduleStep(bool runWhilePaused = false)
    {
        var task = RunRequest(runWhilePaused);
        task.ScheduleExecutionId = Guid.NewGuid();
        task.ScheduleStepIndex = 0;
        return task;
    }

    private Activity RunActivity() => _createdActivities.Single(a => a.TargetType == ActivityTargetType.ConnectedSystemRunProfile);

    private IEnumerable<Activity> RefusalActivities() =>
        _createdActivities.Where(a => a.TargetType == ActivityTargetType.Synchronisation && a.TargetOperationType == ActivityTargetOperationType.RefuseRun);

    // ---------------------------------------------------------------------------------------------------------------
    // The refusal
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task CreateWorkerTaskAsync_PausedAndNoFlag_RefusesNamingWhoAndWhyAsync()
    {
        var result = await _application.Tasking.CreateWorkerTaskAsync(RunRequest());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Refusal, Is.EqualTo(WorkerTaskRefusal.SynchronisationPaused));
            Assert.That(result.ErrorMessage, Does.StartWith("Synchronisation is paused by Alex Morgan since "));
            Assert.That(result.ErrorMessage, Does.EndWith("Reworking attribute precedence for the HR import."));
            Assert.That(_createdTasks, Is.Empty, "no Worker Task is created");
            Assert.That(_createdActivities.Where(a => a.TargetType == ActivityTargetType.ConnectedSystemRunProfile), Is.Empty,
                "no Run Profile Activity: a reader of run history would take it for a run that happened");
            Assert.That(RefusalActivities().Count(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task CreateWorkerTaskAsync_PausedAndNoFlag_RecordsTheRefusalOnASynchronisationActivityAsync()
    {
        await _application.Tasking.CreateWorkerTaskAsync(RunRequest());

        var refusal = RefusalActivities().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal.TargetName, Is.EqualTo("Full Import (Glitterband)"));
            Assert.That(refusal.TargetContext, Is.EqualTo("Panoply Directory"));
            Assert.That(refusal.ConnectedSystemRunProfileId, Is.EqualTo(RunProfileId));
            Assert.That(refusal.ScheduleId, Is.Null);
            Assert.That(refusal.ConnectedSystemId, Is.Null, "readers of run history key on this");
            Assert.That(refusal.ConnectedSystemRunType, Is.EqualTo(ConnectedSystemRunType.NotSet), "readers of run history key on this");
            Assert.That(refusal.AggregationWindowStart, Is.EqualTo(_pausedAt), "ties the row to one pause");
            Assert.That(refusal.AttemptCount, Is.EqualTo(1));
            Assert.That(refusal.FirstSeen, Is.Not.Null);
            Assert.That(refusal.LastSeen, Is.Not.Null);
            Assert.That(refusal.Status, Is.EqualTo(ActivityStatus.CompleteWithWarning));
            Assert.That(refusal.WarningMessage, Does.StartWith("Synchronisation is paused by Alex Morgan"));
            Assert.That(refusal.InitiatedByType, Is.EqualTo(ActivityInitiatorType.User));
            Assert.That(refusal.InitiatedById, Is.EqualTo(RequesterId));
            Assert.That(refusal.InitiatedByName, Is.EqualTo("Sam Requester"));
        }
    }

    [Test]
    public async Task CreateWorkerTaskAsync_RefusedAgain_IncrementsTheExistingRefusalNotASecondRowAsync()
    {
        await _application.Tasking.CreateWorkerTaskAsync(RunRequest());
        await _application.Tasking.CreateWorkerTaskAsync(RunRequest());
        await _application.Tasking.CreateWorkerTaskAsync(RunRequest());

        var refusal = RefusalActivities().Single();
        Assert.That(refusal.AttemptCount, Is.EqualTo(3));
    }

    [Test]
    public async Task CreateWorkerTaskAsync_RefusedForADifferentInitiator_RecordsASeparateRefusalAsync()
    {
        await _application.Tasking.CreateWorkerTaskAsync(RunRequest());
        var other = RunRequest();
        other.InitiatedById = Guid.NewGuid();
        other.InitiatedByName = "Another Requester";
        await _application.Tasking.CreateWorkerTaskAsync(other);

        Assert.That(RefusalActivities().Count(), Is.EqualTo(2));
    }

    [Test]
    public async Task CreateWorkerTaskAsync_PausedAndRecordingTheRefusalFails_StillReturnsTheRefusalAsync()
    {
        _mockActivityRepository.Setup(r => r.IncrementAggregatedSynchronisationRefusalAsync(
                It.IsAny<DateTime>(), It.IsAny<ActivityInitiatorType>(), It.IsAny<Guid?>(), It.IsAny<int?>(), It.IsAny<Guid?>(), It.IsAny<DateTime>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        var result = await _application.Tasking.CreateWorkerTaskAsync(RunRequest());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Refusal, Is.EqualTo(WorkerTaskRefusal.SynchronisationPaused));
            Assert.That(_createdTasks, Is.Empty);
        }
    }

    [Test]
    public async Task CreateWorkerTaskAsync_PausedAndADisabledRunProfile_TheDisabledRefusalWinsAsync()
    {
        _runProfile.Enabled = false;
        _runProfile.DisabledReason = ConnectedSystemRunProfileDisabledReason.PartitionRemoved;
        _runProfile.DisabledPartitionName = "dc=glitterband,dc=local";

        var result = await _application.Tasking.CreateWorkerTaskAsync(RunRequest());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Refusal, Is.EqualTo(WorkerTaskRefusal.None));
            Assert.That(result.ErrorMessage, Does.Contain("dc=glitterband,dc=local"));
            Assert.That(RefusalActivities(), Is.Empty, "a run refused for another reason is not recorded as refused for the pause");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Run while paused
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task CreateWorkerTaskAsync_PausedAndFlagged_QueuesMarksAndCountsOnceAsync()
    {
        var result = await _application.Tasking.CreateWorkerTaskAsync(RunRequest(runWhilePaused: true));

        var activity = RunActivity();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True, result.ErrorMessage);
            Assert.That(_createdTasks, Has.Count.EqualTo(1));
            Assert.That(activity.StartedWhilePausedBy, Is.EqualTo("Alex Morgan"));
            Assert.That(activity.StartedWhilePausedReason, Is.EqualTo("Reworking attribute precedence for the HR import."));
            Assert.That(activity.StartedWhilePausedActivityId, Is.EqualTo(_pause!.PauseActivityId));
            Assert.That(RefusalActivities(), Is.Empty);
        }

        _mockTaskingRepository.Verify(r => r.IncrementRunsStartedByAdministratorsAsync(), Times.Once);
        _mockTaskingRepository.Verify(r => r.GetSynchronisationPauseAsync(), Times.Once, "the pause is read once per request");
    }

    [Test]
    public async Task CreateWorkerTaskAsync_PausedByAnUnnamedInitiatorAndFlagged_MarksWithAFallbackNameAsync()
    {
        _pause!.PausedByName = null;

        await _application.Tasking.CreateWorkerTaskAsync(RunRequest(runWhilePaused: true));

        Assert.That(RunActivity().StartedWhilePausedBy, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public async Task CreateWorkerTaskAsync_PausedAndAScheduleStepWithoutTheFlag_QueuesUnmarkedAndUncountedAsync()
    {
        var result = await _application.Tasking.CreateWorkerTaskAsync(ScheduleStep());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True, result.ErrorMessage);
            Assert.That(RunActivity().StartedWhilePausedBy, Is.Null);
            Assert.That(RunActivity().StartedWhilePausedReason, Is.Null);
            Assert.That(RunActivity().StartedWhilePausedActivityId, Is.Null);
            Assert.That(RefusalActivities(), Is.Empty);
        }

        _mockTaskingRepository.Verify(r => r.IncrementRunsStartedByAdministratorsAsync(), Times.Never);
    }

    [Test]
    public async Task CreateWorkerTaskAsync_PausedAndAScheduleStepWithTheFlag_QueuesMarkedButNotCountedHereAsync()
    {
        var result = await _application.Tasking.CreateWorkerTaskAsync(ScheduleStep(runWhilePaused: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True, result.ErrorMessage);
            Assert.That(RunActivity().StartedWhilePausedBy, Is.EqualTo("Alex Morgan"));
        }

        _mockTaskingRepository.Verify(r => r.IncrementRunsStartedByAdministratorsAsync(), Times.Never,
            "the Schedule start counts once, not each step");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CreateWorkerTaskAsync_NotPaused_QueuesUnmarkedWithNothingCountedAsync(bool flagged)
    {
        _pause = null;

        var result = await _application.Tasking.CreateWorkerTaskAsync(RunRequest(flagged));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True, result.ErrorMessage);
            Assert.That(RunActivity().StartedWhilePausedBy, Is.Null);
            Assert.That(RunActivity().StartedWhilePausedReason, Is.Null);
            Assert.That(RunActivity().StartedWhilePausedActivityId, Is.Null);
        }

        _mockTaskingRepository.Verify(r => r.IncrementRunsStartedByAdministratorsAsync(), Times.Never);
    }

    [Test]
    public async Task CreateWorkerTaskAsync_PausedAndAFlaggedTaskOfAnotherType_IsMarkedButNotCountedAsync()
    {
        var task = new ClearConnectedSystemObjectsWorkerTask
        {
            ConnectedSystemId = ConnectedSystemId,
            InitiatedByType = ActivityInitiatorType.User,
            InitiatedById = RequesterId,
            InitiatedByName = "Sam Requester",
            RunWhilePaused = true
        };

        var result = await _application.Tasking.CreateWorkerTaskAsync(task);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True);
            Assert.That(_createdActivities.Single().StartedWhilePausedBy, Is.EqualTo("Alex Morgan"));
        }

        _mockTaskingRepository.Verify(r => r.IncrementRunsStartedByAdministratorsAsync(), Times.Never,
            "only a hand-queued Run Profile run counts");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Nothing else is checked
    // ---------------------------------------------------------------------------------------------------------------

    private static IEnumerable<TestCaseData> OtherTaskTypes()
    {
        static T Attributed<T>(T task) where T : WorkerTask
        {
            task.InitiatedByType = ActivityInitiatorType.User;
            task.InitiatedById = RequesterId;
            task.InitiatedByName = "Sam Requester";
            return task;
        }

        yield return new TestCaseData(Attributed(new ClearConnectedSystemObjectsWorkerTask { ConnectedSystemId = ConnectedSystemId })).SetName("Clear");
        yield return new TestCaseData(Attributed(new DeleteConnectedSystemWorkerTask(ConnectedSystemId))).SetName("DeleteConnectedSystem");
        yield return new TestCaseData(Attributed(new DeleteSyncRuleWorkerTask(5))).SetName("DeleteSyncRule");
        yield return new TestCaseData(Attributed(new RecallExportMappingValuesWorkerTask(5, 7))).SetName("RecallExportMappingValues");
        yield return new TestCaseData(Attributed(new SchemaRefreshRemovalWorkerTask(ConnectedSystemId, [1], [2]))).SetName("SchemaRefreshRemoval");
        yield return new TestCaseData(Attributed(new AuxiliaryClassDiscoveryWorkerTask { ConnectedSystemId = ConnectedSystemId })).SetName("AuxiliaryClassDiscovery");
        yield return new TestCaseData(Attributed(new TemporalScopeReconciliationWorkerTask())).SetName("TemporalScopeReconciliation");
        yield return new TestCaseData(Attributed(new HistoryRetentionCleanupWorkerTask())).SetName("HistoryRetentionCleanup");
        yield return new TestCaseData(Attributed(new ExampleDataTemplateWorkerTask { TemplateId = 1 })).SetName("ExampleData");
        yield return new TestCaseData(Attributed(new ConfigurationChangePreviewWorkerTask { Activity = new Activity { Id = Guid.NewGuid() } })).SetName("ConfigurationChangePreview");
    }

    [TestCaseSource(nameof(OtherTaskTypes))]
    public async Task CreateWorkerTaskAsync_PausedAndAnotherTaskType_QueuesAsItDoesTodayAsync(WorkerTask task)
    {
        var result = await _application.Tasking.CreateWorkerTaskAsync(task);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True, result.ErrorMessage);
            Assert.That(result.Refusal, Is.EqualTo(WorkerTaskRefusal.None));
            Assert.That(_createdTasks, Has.Count.EqualTo(1));
            Assert.That(RefusalActivities(), Is.Empty);
            Assert.That(_createdActivities.Where(a => a.StartedWhilePausedBy != null), Is.Empty, "unflagged, so never marked");
        }

        _mockTaskingRepository.Verify(r => r.IncrementRunsStartedByAdministratorsAsync(), Times.Never);
    }
}
