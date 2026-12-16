// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Scheduling.DTOs;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Tasking.DTOs;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Pausing and resuming synchronisation (#1619): validation, the single pause row and the one Activity that records
/// each change, the lost race, and pausing together with queuing a task.
/// </summary>
[TestFixture]
public class SynchronisationStateServerTests
{
    private static readonly Guid AdminId = Guid.Parse("b7d1f4a2-0c63-4f0e-9d55-3a1e8c2b7f10");

    private Mock<IRepository> _repository = null!;
    private Mock<ITaskingRepository> _tasking = null!;
    private Mock<IActivityRepository> _activities = null!;
    private Mock<ISchedulingRepository> _scheduling = null!;
    private Mock<IConnectedSystemRepository> _connectedSystems = null!;
    private Mock<ISyncRepository> _syncRepository = null!;
    private Mock<ISyncRepositoryTransaction> _transaction = null!;
    private JimApplication _application = null!;

    private List<Activity> _createdActivities = null!;
    private SynchronisationPause? _storedPause;
    private bool _insertShouldLoseRace;
    private SynchronisationPause? _winner;
    private SynchronisationPause? _inserted;
    private int _transactionsBegun;
    private int _commits;
    private ConnectedSystemStatus _connectedSystemStatus;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();

        _createdActivities = [];
        _storedPause = null;
        _insertShouldLoseRace = false;
        _winner = null;
        _inserted = null;
        _transactionsBegun = 0;
        _commits = 0;
        _connectedSystemStatus = ConnectedSystemStatus.Active;

        _repository = new Mock<IRepository>();
        _tasking = new Mock<ITaskingRepository>();
        _activities = new Mock<IActivityRepository>();
        _scheduling = new Mock<ISchedulingRepository>();
        _connectedSystems = new Mock<IConnectedSystemRepository>();
        _repository.Setup(r => r.Tasking).Returns(_tasking.Object);
        _repository.Setup(r => r.Activity).Returns(_activities.Object);
        _repository.Setup(r => r.Scheduling).Returns(_scheduling.Object);
        _repository.Setup(r => r.ConnectedSystems).Returns(_connectedSystems.Object);

        _tasking.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _storedPause);
        _tasking.Setup(r => r.TryCreateSynchronisationPauseAsync(It.IsAny<SynchronisationPause>()))
            .ReturnsAsync((SynchronisationPause pause) =>
            {
                if (_insertShouldLoseRace)
                {
                    // Someone else paused between the read and the insert: the row is theirs.
                    _storedPause = _winner;
                    return false;
                }

                _inserted = pause;
                _storedPause = pause;
                return true;
            });
        _tasking.Setup(r => r.DeleteSynchronisationPauseAsync()).ReturnsAsync(() =>
        {
            var removed = _storedPause;
            _storedPause = null;
            return removed;
        });
        _tasking.Setup(r => r.GetSynchronisationRunsUnderWayCountAsync()).ReturnsAsync(3);
        _tasking.Setup(r => r.CreateWorkerTaskAsync(It.IsAny<WorkerTask>())).Returns(Task.CompletedTask);

        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _createdActivities.Add(a))
            .Returns(Task.CompletedTask);

        _connectedSystems.Setup(r => r.GetConnectedSystemCoreAsync(It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync(() => new ConnectedSystem { Id = 1, Name = "Panoply Directory", Status = _connectedSystemStatus });

        _transaction = new Mock<ISyncRepositoryTransaction>();
        _transaction.Setup(t => t.CommitAsync()).Callback(() => _commits++).Returns(Task.CompletedTask);
        _syncRepository = new Mock<ISyncRepository>();
        _syncRepository.Setup(s => s.BeginTransactionAsync()).ReturnsAsync(() =>
        {
            _transactionsBegun++;
            return _transaction.Object;
        });

        _application = new JimApplication(_repository.Object, _syncRepository.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _application?.Dispose();
    }

    private static SynchronisationPause ExistingPause(string by = "Ada Admin", string reason = "Matching rules change") => new()
    {
        PausedAt = DateTime.UtcNow.AddMinutes(-90),
        PausedByType = ActivityInitiatorType.User,
        PausedById = AdminId,
        PausedByName = by,
        Reason = reason,
        SkippedScheduleRuns = 4,
        RunsStartedByAdministrators = 2
    };

    private Task<JIM.Models.Core.DTOs.SynchronisationPauseResult> PauseAsync(string reason = "Reworking attribute precedence", TimeSpan? warnAfter = null) =>
        _application.SynchronisationState.PauseAsync(reason, warnAfter, ActivityInitiatorType.User, AdminId, "Ada Admin");

    // ---------------------------------------------------------------------------------------------------------------
    // Validation
    // ---------------------------------------------------------------------------------------------------------------

    [TestCase("")]
    [TestCase("   ")]
    public void PauseAsync_ReasonMissing_ThrowsArgumentExceptionAndRecordsNothing(string reason)
    {
        Assert.ThrowsAsync<ArgumentException>(async () => await PauseAsync(reason));

        _tasking.Verify(r => r.TryCreateSynchronisationPauseAsync(It.IsAny<SynchronisationPause>()), Times.Never);
        Assert.That(_createdActivities, Is.Empty);
    }

    [Test]
    public void PauseAsync_ReasonLongerThanTheLimit_ThrowsArgumentException()
    {
        var tooLong = new string('x', SynchronisationPause.ReasonMaxLength + 1);

        Assert.ThrowsAsync<ArgumentException>(async () => await PauseAsync(tooLong));
        _tasking.Verify(r => r.TryCreateSynchronisationPauseAsync(It.IsAny<SynchronisationPause>()), Times.Never);
    }

    [Test]
    public async Task PauseAsync_ReasonExactlyTheLimitAfterTrimming_IsAcceptedAsync()
    {
        var reason = new string('x', SynchronisationPause.ReasonMaxLength);

        var result = await PauseAsync("  " + reason + "  ");

        Assert.That(result.Paused, Is.True);
    }

    [TestCase(0)]
    [TestCase(-5)]
    public void PauseAsync_WarnAfterNotGreaterThanZero_ThrowsArgumentException(int minutes)
    {
        Assert.ThrowsAsync<ArgumentException>(async () => await PauseAsync(warnAfter: TimeSpan.FromMinutes(minutes)));
        _tasking.Verify(r => r.TryCreateSynchronisationPauseAsync(It.IsAny<SynchronisationPause>()), Times.Never);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Pause
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task PauseAsync_WhenOn_InsertsTheRowAndRecordsOnePauseActivityAsync()
    {
        var result = await PauseAsync("  Reworking attribute precedence  ", TimeSpan.FromHours(8));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Paused, Is.True);
            Assert.That(_inserted, Is.Not.Null);
            Assert.That(result.Pause, Is.SameAs(_inserted));
            Assert.That(_inserted!.Reason, Is.EqualTo("Reworking attribute precedence"), "the trimmed reason is stored");
            Assert.That(_inserted.WarnAfter, Is.EqualTo(TimeSpan.FromHours(8)));
            Assert.That(_inserted.PausedByType, Is.EqualTo(ActivityInitiatorType.User));
            Assert.That(_inserted.PausedById, Is.EqualTo(AdminId));
            Assert.That(_inserted.PausedByName, Is.EqualTo("Ada Admin"));
            Assert.That(_inserted.PausedAt, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));

            var activity = _createdActivities.Single();
            Assert.That(activity.TargetType, Is.EqualTo(ActivityTargetType.Synchronisation));
            Assert.That(activity.TargetOperationType, Is.EqualTo(ActivityTargetOperationType.Pause));
            Assert.That(activity.Status, Is.EqualTo(ActivityStatus.Complete));
            Assert.That(activity.TargetName, Is.EqualTo("Synchronisation"));
            Assert.That(activity.Message, Does.Contain("Reworking attribute precedence").And.Contain("8 hr"));
            Assert.That(activity.InitiatedById, Is.EqualTo(AdminId));
            Assert.That(_inserted.PauseActivityId, Is.EqualTo(activity.Id), "the row names the Activity that recorded it");
            Assert.That(activity.Id, Is.Not.EqualTo(Guid.Empty));

            Assert.That(_transactionsBegun, Is.EqualTo(1));
            Assert.That(_commits, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task PauseAsync_WhenAlreadyPaused_ReturnsTheExistingRowAndRecordsNothingAsync()
    {
        var existing = ExistingPause();
        _storedPause = existing;

        var result = await PauseAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Paused, Is.False);
            Assert.That(result.Pause, Is.SameAs(existing));
            Assert.That(_createdActivities, Is.Empty);
            Assert.That(_commits, Is.EqualTo(0));
        }

        _tasking.Verify(r => r.TryCreateSynchronisationPauseAsync(It.IsAny<SynchronisationPause>()), Times.Never);
    }

    [Test]
    public async Task PauseAsync_LostTheRace_LeavesNoActivityAndReturnsTheWinnersRowAsync()
    {
        _insertShouldLoseRace = true;
        _winner = ExistingPause("Grace Hopper", "Winner");

        var result = await PauseAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Paused, Is.False);
            Assert.That(result.Pause, Is.SameAs(_winner));
            Assert.That(_createdActivities, Is.Empty, "no Activity survives for a pause that was not made");
            Assert.That(_commits, Is.EqualTo(0), "the attempt is rolled back, not committed");
        }
    }

    [Test]
    public void PauseAsync_LostTheRaceAndTheWinnerAlreadyResumed_Throws()
    {
        _insertShouldLoseRace = true;
        _winner = null;

        Assert.ThrowsAsync<InvalidOperationException>(async () => await PauseAsync());
        Assert.That(_createdActivities, Is.Empty);
    }

    [Test]
    public async Task PauseAsync_WithNoTransactionAvailable_StillPausesAsync()
    {
        _syncRepository.Setup(s => s.BeginTransactionAsync()).ReturnsAsync((ISyncRepositoryTransaction?)null);

        var result = await PauseAsync();

        Assert.That(result.Paused, Is.True);
        Assert.That(_createdActivities, Has.Count.EqualTo(1));
    }

    [Test]
    public void PauseAsync_ActivityCannotBeRecordedWithNoTransaction_RemovesTheRowItInserted()
    {
        _syncRepository.Setup(s => s.BeginTransactionAsync()).ReturnsAsync((ISyncRepositoryTransaction?)null);
        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).ThrowsAsync(new InvalidOperationException("disk full"));

        Assert.ThrowsAsync<InvalidOperationException>(async () => await PauseAsync());

        _tasking.Verify(r => r.DeleteSynchronisationPauseAsync(), Times.Once, "a pause with no record of it is not left behind");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Resume
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ResumeAsync_WhenPaused_RemovesTheRowAndRecordsOneResumeActivityAsync()
    {
        _storedPause = ExistingPause();

        var result = await _application.SynchronisationState.ResumeAsync("  Matching rules deployed  ", ActivityInitiatorType.User, AdminId, "Ada Admin");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Resumed, Is.True);
            Assert.That(result.Pause, Is.Not.Null);
            Assert.That(result.Pause!.SkippedScheduleRuns, Is.EqualTo(4));
            Assert.That(_storedPause, Is.Null);

            var activity = _createdActivities.Single();
            Assert.That(activity.TargetType, Is.EqualTo(ActivityTargetType.Synchronisation));
            Assert.That(activity.TargetOperationType, Is.EqualTo(ActivityTargetOperationType.Resume));
            Assert.That(activity.Status, Is.EqualTo(ActivityStatus.Complete));
            Assert.That(activity.Message, Does.Contain("Resumed after 1 hr 30 min"));
            Assert.That(activity.Message, Does.Contain("Schedule runs skipped: 4"));
            Assert.That(activity.Message, Does.Contain("Runs started by administrators: 2"));
            Assert.That(activity.Message, Does.Contain("Matching rules deployed"), "the trimmed note is carried");
            Assert.That(_commits, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ResumeAsync_WithNoNote_CarriesNoNoteAsync()
    {
        _storedPause = ExistingPause();

        await _application.SynchronisationState.ResumeAsync(null, ActivityInitiatorType.User, AdminId, "Ada Admin");

        Assert.That(_createdActivities.Single().Message, Does.EndWith("Runs started by administrators: 2."));
    }

    [Test]
    public async Task ResumeAsync_WhenOn_RecordsNothingAsync()
    {
        var result = await _application.SynchronisationState.ResumeAsync("note", ActivityInitiatorType.User, AdminId, "Ada Admin");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Resumed, Is.False);
            Assert.That(result.Pause, Is.Null);
            Assert.That(_createdActivities, Is.Empty);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // State
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task GetAsync_WhenOn_ReportsNotPausedAsync()
    {
        _scheduling.Setup(r => r.GetNextDueScheduleAsync()).ReturnsAsync(new NextDueSchedule { Name = "Hourly" });

        var state = await _application.SynchronisationState.GetAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.IsPaused, Is.False);
            Assert.That(state.Pause, Is.Null);
            Assert.That(state.WarningThresholdPassed, Is.False);
            Assert.That(state.RunsUnderWay, Is.EqualTo(3));
            Assert.That(state.NextDueSchedule?.Name, Is.EqualTo("Hourly"));
        }
    }

    [TestCase(91, false, TestName = "GetAsync_PausedJustUnderTheThreshold_HasNotPassedIt")]
    [TestCase(89, true, TestName = "GetAsync_PausedJustOverTheThreshold_HasPassedIt")]
    public async Task GetAsync_PausedWithThreshold_ReportsWhetherItHasPassedAsync(int warnAfterMinutes, bool expectedPassed)
    {
        // Paused 90 minutes ago, so a threshold of 89 minutes has passed and one of 91 has not.
        _storedPause = ExistingPause();
        _storedPause.WarnAfter = TimeSpan.FromMinutes(warnAfterMinutes);

        var state = await _application.SynchronisationState.GetAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.IsPaused, Is.True);
            Assert.That(state.WarningThresholdPassed, Is.EqualTo(expectedPassed));
        }
    }

    [Test]
    public async Task GetAsync_PausedWithNoThreshold_NeverReportsItPassedAsync()
    {
        _storedPause = ExistingPause();
        _storedPause.WarnAfter = null;
        _storedPause.PausedAt = DateTime.UtcNow.AddDays(-30);

        var state = await _application.SynchronisationState.GetAsync();

        Assert.That(state.WarningThresholdPassed, Is.False);
    }

    [Test]
    public async Task IsPausedAsync_ReflectsTheRowAsync()
    {
        Assert.That(await _application.SynchronisationState.IsPausedAsync(), Is.False);

        _storedPause = ExistingPause();

        Assert.That(await _application.SynchronisationState.IsPausedAsync(), Is.True);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Pause and queue
    // ---------------------------------------------------------------------------------------------------------------

    private static ClearConnectedSystemObjectsWorkerTask ClearTask() => new()
    {
        ConnectedSystemId = 1,
        InitiatedByType = ActivityInitiatorType.User,
        InitiatedById = AdminId,
        InitiatedByName = "Ada Admin"
    };

    [Test]
    public async Task PauseAndQueueAsync_Succeeds_PausesAndQueuesInOneTransactionAsync()
    {
        var task = ClearTask();

        var result = await _application.SynchronisationState.PauseAndQueueAsync(
            "Clearing the Connector Space", null, task, ActivityInitiatorType.User, AdminId, "Ada Admin");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Task.Success, Is.True);
            Assert.That(result.Pause, Is.Not.Null);
            Assert.That(result.Pause!.Paused, Is.True);
            Assert.That(_storedPause, Is.Not.Null);
            Assert.That(_createdActivities.Count(a => a.TargetType == ActivityTargetType.Synchronisation && a.TargetOperationType == ActivityTargetOperationType.Pause), Is.EqualTo(1));
            Assert.That(_createdActivities.Count(a => a.TargetOperationType == ActivityTargetOperationType.Clear), Is.EqualTo(1));
            Assert.That(_transactionsBegun, Is.EqualTo(1), "one transaction for both");
            Assert.That(_commits, Is.EqualTo(1));
        }

        _tasking.Verify(r => r.CreateWorkerTaskAsync(task), Times.Once);
    }

    [Test]
    public async Task PauseAndQueueAsync_TaskRefused_LeavesNoPauseBehindAsync()
    {
        _connectedSystemStatus = ConnectedSystemStatus.Deleting;

        var result = await _application.SynchronisationState.PauseAndQueueAsync(
            "Clearing the Connector Space", null, ClearTask(), ActivityInitiatorType.User, AdminId, "Ada Admin");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Task.Success, Is.False);
            Assert.That(result.Pause, Is.Null, "nothing was paused");
            Assert.That(_commits, Is.EqualTo(0), "the transaction is rolled back, not committed; the database test proves the row goes with it");
        }

        _tasking.Verify(r => r.CreateWorkerTaskAsync(It.IsAny<WorkerTask>()), Times.Never);
    }

    [Test]
    public async Task PauseAndQueueAsync_TaskRefusedWithNoTransaction_RemovesTheRowItInsertedAsync()
    {
        _syncRepository.Setup(s => s.BeginTransactionAsync()).ReturnsAsync((ISyncRepositoryTransaction?)null);
        _connectedSystemStatus = ConnectedSystemStatus.Deleting;

        var result = await _application.SynchronisationState.PauseAndQueueAsync(
            "Clearing the Connector Space", null, ClearTask(), ActivityInitiatorType.User, AdminId, "Ada Admin");

        Assert.That(result.Task.Success, Is.False);
        Assert.That(_storedPause, Is.Null, "the compensating delete removed the row");
    }

    [Test]
    public async Task PauseAndQueueAsync_AlreadyPaused_LeavesThatPauseAndQueuesTheTaskAsync()
    {
        var existing = ExistingPause();
        _storedPause = existing;

        var result = await _application.SynchronisationState.PauseAndQueueAsync(
            "Clearing the Connector Space", null, ClearTask(), ActivityInitiatorType.User, AdminId, "Ada Admin");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Task.Success, Is.True);
            Assert.That(result.Pause, Is.Not.Null);
            Assert.That(result.Pause!.Paused, Is.False);
            Assert.That(result.Pause.Pause, Is.SameAs(existing));
            Assert.That(_storedPause, Is.SameAs(existing));
            Assert.That(_createdActivities.Count(a => a.TargetType == ActivityTargetType.Synchronisation), Is.EqualTo(0), "no second pause is recorded");
        }

        _tasking.Verify(r => r.CreateWorkerTaskAsync(It.IsAny<WorkerTask>()), Times.Once);
    }

    // ─── Runs under way ───

    private static WorkerTaskHeader Header(string runProfile, WorkerTaskStatus status, int minutesAgo, bool synchronisationWork = true,
        int? toProcess = null, int? processed = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = runProfile,
        Type = "Synchronisation",
        ConnectedSystemName = "HR System",
        RunProfileName = runProfile,
        Status = status,
        Timestamp = DateTime.UtcNow.AddMinutes(-minutesAgo),
        IsSynchronisationWork = synchronisationWork,
        ObjectsToProcess = toProcess,
        ObjectsProcessed = processed
    };

    [Test]
    public async Task GetRunsUnderWayAsync_RunningAndQueuedWork_SaysWhichIsBeingExecutedAndListsItFirstAsync()
    {
        _tasking.Setup(r => r.GetWorkerTaskHeadersAsync()).ReturnsAsync(
        [
            Header("Export", WorkerTaskStatus.Queued, minutesAgo: 5),
            Header("Delta Import", WorkerTaskStatus.Processing, minutesAgo: 1),
            Header("History clean-up", WorkerTaskStatus.Processing, minutesAgo: 9, synchronisationWork: false)
        ]);

        var runs = await _application.SynchronisationState.GetRunsUnderWayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs.Runs.Select(r => r.RunProfileName), Is.EqualTo(new[] { "Delta Import", "Export" }), "work that is not synchronisation is left out");
            Assert.That(runs.Runs[0].IsProcessing, Is.True);
            Assert.That(runs.Runs[1].IsProcessing, Is.False);
        }
    }

    [Test]
    public async Task GetRunsUnderWayAsync_RunCountingObjects_GivesItsProgressOnlyWhileItIsBeingExecutedAsync()
    {
        _tasking.Setup(r => r.GetWorkerTaskHeadersAsync()).ReturnsAsync(
        [
            Header("Delta Import", WorkerTaskStatus.Processing, minutesAgo: 3, toProcess: 1000, processed: 804),
            Header("Full Synchronisation", WorkerTaskStatus.Processing, minutesAgo: 2),
            Header("Delta Synchronisation", WorkerTaskStatus.Processing, minutesAgo: 1, toProcess: 0, processed: 0),
            Header("Export", WorkerTaskStatus.Queued, minutesAgo: 0, toProcess: 50, processed: 10)
        ]);

        var runs = await _application.SynchronisationState.GetRunsUnderWayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs.Runs[0].ProgressPercent, Is.EqualTo(80), "a whole percentage, rounded down");
            Assert.That(runs.Runs[1].ProgressPercent, Is.Null, "no total, so no percentage");
            Assert.That(runs.Runs[2].ProgressPercent, Is.Null, "a total of nothing is not a percentage");
            Assert.That(runs.Runs[3].ProgressPercent, Is.Null, "a queued run has not started");
        }
    }
}
