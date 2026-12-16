// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Localisation;
using JIM.Models.Security;
using JIM.Models.Tasking;
using JIM.Models.Utility;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// Pauses and resumes synchronisation, and answers whether it is paused (#1619). While paused, JIM starts no synchronisation
/// work on its own: see <see cref="SchedulerServer.StartScheduleExecutionAsync"/> and <see cref="TaskingServer.CreateWorkerTaskAsync"/>
/// for the two places that check it.
/// </summary>
/// <remarks>
/// "On" is the absence of the pause row. Each change to the state is one database transaction holding the row and the one
/// Activity that records it, so neither can exist without the other; where the provider has no transaction to hold (the
/// in-memory test repository) or the caller already holds one, the row is compensated for by hand if recording it fails.
/// </remarks>
public class SynchronisationStateServer
{
    private JimApplication Application { get; }

    internal SynchronisationStateServer(JimApplication application)
    {
        Application = application;
    }

    /// <summary>
    /// On, or the pause in force, with the runs under way and the next due Schedule.
    /// </summary>
    public async Task<SynchronisationState> GetAsync()
    {
        var pause = await Application.Repository.Tasking.GetSynchronisationPauseAsync();
        var state = new SynchronisationState
        {
            Pause = pause,
            RunsUnderWay = await Application.Repository.Tasking.GetSynchronisationRunsUnderWayCountAsync(),
            NextDueSchedule = await Application.Scheduler.GetNextDueScheduleAsync()
        };
        state.WarningThresholdPassed = pause is { WarnAfter: { } warnAfter } && DateTime.UtcNow - pause.PausedAt > warnAfter;
        return state;
    }

    /// <summary>
    /// Names the synchronisation work under way (Connected System and Run Profile, and the Schedule step where there is
    /// one), from the same queue the Operations page reads; the count agrees with <see cref="SynchronisationState.RunsUnderWay"/>
    /// because both count the tasks <see cref="SynchronisationWork"/> classifies as synchronisation work.
    /// </summary>
    public async Task<SynchronisationRunsUnderWay> GetRunsUnderWayAsync()
    {
        var headers = await Application.Tasking.GetWorkerTaskHeadersAsync();
        var runs = headers
            .Where(h => h.IsSynchronisationWork)
            .OrderBy(h => h.Status == WorkerTaskStatus.Processing ? 0 : 1)
            .ThenBy(h => h.Timestamp)
            .Select(h => new SynchronisationRunUnderWay
            {
                IsProcessing = h.Status == WorkerTaskStatus.Processing,
                ProgressPercent = h.Status == WorkerTaskStatus.Processing && h is { ObjectsToProcess: > 0, ObjectsProcessed: { } processed }
                    ? (int)Math.Clamp(processed * 100L / h.ObjectsToProcess!.Value, 0, 100)
                    : null,
                ConnectedSystemName = h.ConnectedSystemName,
                RunProfileName = h.RunProfileName,
                Name = h.Name,
                ScheduleName = h.ScheduleExecutionName,
                ScheduleStep = h.ScheduleStepIndex is { } index ? index + 1 : null,
                ScheduleTotalSteps = h.ScheduleTotalSteps
            })
            .ToList();
        return new SynchronisationRunsUnderWay { Runs = runs };
    }

    /// <summary>
    /// The pause in force, or null when synchronisation is on: the same primary-key read as <see cref="IsPausedAsync"/>,
    /// for the caller that needs to say whose pause it is without the runs and Schedule that <see cref="GetAsync"/> adds.
    /// </summary>
    public Task<SynchronisationPause?> GetPauseAsync() => Application.Repository.Tasking.GetSynchronisationPauseAsync();

    /// <summary>
    /// Whether synchronisation is paused: a primary-key read, cheap enough for a caller to ask on every pass.
    /// </summary>
    public async Task<bool> IsPausedAsync()
    {
        return await Application.Repository.Tasking.GetSynchronisationPauseAsync() != null;
    }

    public Task<SynchronisationPauseResult> PauseAsync(string reason, TimeSpan? warnAfter, MetaverseObject initiatedBy) =>
        PauseAsync(reason, warnAfter, ActivityInitiatorType.User, initiatedBy.Id, initiatedBy.Name);

    public Task<SynchronisationPauseResult> PauseAsync(string reason, TimeSpan? warnAfter, ApiKey initiatedByApiKey) =>
        PauseAsync(reason, warnAfter, ActivityInitiatorType.ApiKey, initiatedByApiKey.Id, initiatedByApiKey.Name);

    /// <summary>
    /// Pauses synchronisation. When it is already paused nothing is changed or recorded, and the existing pause is returned.
    /// </summary>
    /// <exception cref="ArgumentException">The reason is missing or too long, or the warning threshold is not longer than zero.</exception>
    public async Task<SynchronisationPauseResult> PauseAsync(string reason, TimeSpan? warnAfter,
        ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName)
    {
        reason = ValidatePause(reason, warnAfter);

        var existing = await Application.Repository.Tasking.GetSynchronisationPauseAsync();
        if (existing != null)
            return new SynchronisationPauseResult { Paused = false, Pause = existing };

        var transaction = await BeginTransactionAsync();
        try
        {
            var attempt = await TryPauseAsync(reason, warnAfter, initiatorType, initiatorId, initiatorName, transaction != null);
            if (attempt.Pause != null)
            {
                if (transaction != null)
                    await transaction.CommitAsync();
                return new SynchronisationPauseResult { Paused = true, Pause = attempt.Pause };
            }

            // Someone paused between the read and the insert. The failed insert aborts the transaction on the server, so
            // end it before reading again; nothing was recorded.
            if (transaction != null)
            {
                await transaction.DisposeAsync();
                transaction = null;
            }

            return new SynchronisationPauseResult { Paused = false, Pause = await ReadWinnerAsync() };
        }
        finally
        {
            if (transaction != null)
                await transaction.DisposeAsync();
        }
    }

    public Task<SynchronisationResumeResult> ResumeAsync(string? note, MetaverseObject initiatedBy) =>
        ResumeAsync(note, ActivityInitiatorType.User, initiatedBy.Id, initiatedBy.Name);

    public Task<SynchronisationResumeResult> ResumeAsync(string? note, ApiKey initiatedByApiKey) =>
        ResumeAsync(note, ActivityInitiatorType.ApiKey, initiatedByApiKey.Id, initiatedByApiKey.Name);

    /// <summary>
    /// Resumes synchronisation. When it is already on nothing is recorded, and <see cref="SynchronisationResumeResult.Resumed"/> is false.
    /// </summary>
    public async Task<SynchronisationResumeResult> ResumeAsync(string? note,
        ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName)
    {
        var transaction = await BeginTransactionAsync();
        SynchronisationPause? removed = null;
        var recorded = false;
        try
        {
            removed = await Application.Repository.Tasking.DeleteSynchronisationPauseAsync();
            if (removed == null)
                return new SynchronisationResumeResult { Resumed = false };

            var resumedAt = DateTime.UtcNow;
            var activity = new Activity
            {
                Id = TimeOrderedIds.New(),
                TargetType = ActivityTargetType.Synchronisation,
                TargetOperationType = ActivityTargetOperationType.Resume,
                TargetNameDetail = ActivityMessage.SynchronisationTargetName(),
                MessageDetail = ActivityMessage.SynchronisationResumed(removed, resumedAt, note)
            };
            await Application.Activities.CreateCompletedActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);

            if (transaction != null)
                await transaction.CommitAsync();
            recorded = true;

            Log.Information("SynchronisationStateServer: Synchronisation resumed by {ResumedBy} after {Paused}. Schedule runs skipped: {Skipped}. Runs started by administrators: {Started}.",
                LogSanitiser.Sanitise(initiatorName), resumedAt - removed.PausedAt, removed.SkippedScheduleRuns, removed.RunsStartedByAdministrators);
            return new SynchronisationResumeResult { Resumed = true, Pause = removed };
        }
        finally
        {
            if (!recorded && removed != null && transaction == null)
                await RestorePauseAsync(removed);

            if (transaction != null)
                await transaction.DisposeAsync();
        }
    }

    public Task<SynchronisationPauseAndQueueResult> PauseAndQueueAsync(string reason, TimeSpan? warnAfter, WorkerTask workerTask, MetaverseObject initiatedBy) =>
        PauseAndQueueAsync(reason, warnAfter, workerTask, ActivityInitiatorType.User, initiatedBy.Id, initiatedBy.Name);

    public Task<SynchronisationPauseAndQueueResult> PauseAndQueueAsync(string reason, TimeSpan? warnAfter, WorkerTask workerTask, ApiKey initiatedByApiKey) =>
        PauseAndQueueAsync(reason, warnAfter, workerTask, ActivityInitiatorType.ApiKey, initiatedByApiKey.Id, initiatedByApiKey.Name);

    /// <summary>
    /// Pauses synchronisation and queues a Worker Task in one database transaction (Delete All Objects). If the task is
    /// refused, the pause is undone with it. If synchronisation is already paused, that pause is left as it is and the task is
    /// queued: the outcome the administrator wanted, paused and queued, holds. The task's own initiator is set by the caller.
    /// </summary>
    public async Task<SynchronisationPauseAndQueueResult> PauseAndQueueAsync(string reason, TimeSpan? warnAfter, WorkerTask workerTask,
        ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName)
    {
        ArgumentNullException.ThrowIfNull(workerTask);
        reason = ValidatePause(reason, warnAfter);

        var existing = await Application.Repository.Tasking.GetSynchronisationPauseAsync();
        var transaction = await BeginTransactionAsync();
        SynchronisationPause? inserted = null;
        var succeeded = false;
        try
        {
            SynchronisationPauseResult pauseResult;
            if (existing != null)
            {
                pauseResult = new SynchronisationPauseResult { Paused = false, Pause = existing };
            }
            else
            {
                var attempt = await TryPauseAsync(reason, warnAfter, initiatorType, initiatorId, initiatorName, transaction != null);
                if (attempt.Pause != null)
                {
                    inserted = attempt.Pause;
                    pauseResult = new SynchronisationPauseResult { Paused = true, Pause = inserted };
                }
                else
                {
                    // Someone paused first. The failed insert aborted the transaction, so end it and queue the task on its
                    // own: the pause the administrator wanted is in force, whoever made it.
                    if (transaction != null)
                    {
                        await transaction.DisposeAsync();
                        transaction = null;
                    }

                    pauseResult = new SynchronisationPauseResult { Paused = false, Pause = await ReadWinnerAsync() };
                }
            }

            var taskResult = await Application.Tasking.CreateWorkerTaskAsync(workerTask);
            if (!taskResult.Success)
            {
                if (inserted != null)
                {
                    Log.Warning("SynchronisationStateServer: The task was refused, so the pause made with it is undone: {Reason}",
                        LogSanitiser.Sanitise(taskResult.ErrorMessage));
                }

                return new SynchronisationPauseAndQueueResult { Pause = inserted != null ? null : pauseResult, Task = taskResult };
            }

            if (transaction != null)
                await transaction.CommitAsync();
            succeeded = true;
            return new SynchronisationPauseAndQueueResult { Pause = pauseResult, Task = taskResult };
        }
        finally
        {
            // Disposing an uncommitted transaction rolls the pause (and anything queued) back. Without one, the row is
            // removed by hand; the Activity that recorded it cannot be, which is why a transaction is the norm.
            if (!succeeded && inserted != null && transaction == null)
                await RemoveInsertedPauseAsync();

            if (transaction != null)
                await transaction.DisposeAsync();
        }
    }

    /// <summary>
    /// Records that a Run Profile or a Schedule was not started because synchronisation is paused (#1619), once per pause,
    /// initiator and target: the first refusal inserts one Activity, each repeat increments its count in a single atomic update.
    /// The Activity is of target type Synchronisation, never of the Run Profile or Schedule's own, because readers of run
    /// history treat every completed Run Profile Activity as a run that happened. Never throws: the refusal is the outcome the
    /// caller reports, and failing to record it must not replace it with an error.
    /// </summary>
    /// <param name="pause">The pause in force; its start ties the Activity to this pause.</param>
    /// <param name="refusal">The shared "Synchronisation is paused by ..." message, recorded as the Activity's warning.</param>
    /// <param name="targetName">The Run Profile's or Schedule's name.</param>
    /// <param name="targetContext">The Connected System's name for a Run Profile; null for a Schedule.</param>
    /// <param name="runProfileId">The Run Profile refused, or null when a Schedule was.</param>
    /// <param name="scheduleId">The Schedule refused, or null when a Run Profile was.</param>
    internal async Task RecordRefusedRunAsync(SynchronisationPause pause, JimMessage refusal,
        ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName,
        string targetName, string? targetContext, int? runProfileId, Guid? scheduleId)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (await Application.Repository.Activity.IncrementAggregatedSynchronisationRefusalAsync(
                    pause.PausedAt, initiatorType, initiatorId, runProfileId, scheduleId, now))
                return;

            var activity = new Activity
            {
                Id = TimeOrderedIds.New(),
                TargetType = ActivityTargetType.Synchronisation,
                TargetOperationType = ActivityTargetOperationType.RefuseRun,
                TargetName = targetName,
                TargetContext = targetContext,
                ConnectedSystemRunProfileId = runProfileId,
                ScheduleId = scheduleId,
                AggregationWindowStart = pause.PausedAt,
                FirstSeen = now,
                LastSeen = now,
                AttemptCount = 1,
                WarningMessageDetail = refusal
            };

            // A single terminal insert, never create-then-complete: completing writes the whole row back from this in-memory copy,
            // which would erase any count a concurrent refusal added in between.
            await Application.Activities.CreateCompletedActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName,
                ActivityStatus.CompleteWithWarning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "SynchronisationStateServer: Could not record the refusal of {Target} while synchronisation is paused.", LogSanitiser.Sanitise(targetName));
        }
    }

    /// <summary>
    /// Inserts the pause row naming the Activity about to record it, then records that Activity. Returns a null pause when
    /// another pause won the race: nothing has been recorded then, so no Activity is left behind.
    /// </summary>
    private async Task<(SynchronisationPause? Pause, Guid ActivityId)> TryPauseAsync(string reason, TimeSpan? warnAfter,
        ActivityInitiatorType initiatorType, Guid? initiatorId, string? initiatorName, bool transactionHeld)
    {
        var activityId = TimeOrderedIds.New();
        var pause = new SynchronisationPause
        {
            // Whole microseconds, which is all PostgreSQL keeps, so the pause this call returns equals the row anyone else reads.
            PausedAt = TruncateToMicroseconds(DateTime.UtcNow),
            PausedByType = initiatorType,
            PausedById = initiatorId,
            PausedByName = initiatorName,
            Reason = reason,
            WarnAfter = warnAfter,
            PauseActivityId = activityId
        };

        if (!await Application.Repository.Tasking.TryCreateSynchronisationPauseAsync(pause))
            return (null, activityId);

        var activity = new Activity
        {
            Id = activityId,
            TargetType = ActivityTargetType.Synchronisation,
            TargetOperationType = ActivityTargetOperationType.Pause,
            TargetNameDetail = ActivityMessage.SynchronisationTargetName(),
            MessageDetail = ActivityMessage.SynchronisationPaused(reason, warnAfter)
        };

        try
        {
            await Application.Activities.CreateCompletedActivityWithTriadAsync(activity, initiatorType, initiatorId, initiatorName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A pause nothing records must not stand. With a transaction its disposal undoes the row; without one, undo it here.
            Log.Error(ex, "SynchronisationStateServer: Could not record the pause Activity, so the pause is not applied.");
            if (!transactionHeld)
                await RemoveInsertedPauseAsync();
            throw;
        }

        Log.Information("SynchronisationStateServer: Synchronisation paused by {PausedBy}: {Reason}",
            LogSanitiser.Sanitise(initiatorName), LogSanitiser.Sanitise(reason));
        return (pause, activityId);
    }

    private static DateTime TruncateToMicroseconds(DateTime value) => new(value.Ticks - value.Ticks % 10, value.Kind);

    /// <summary>
    /// A transaction on the one database context every repository shares, or null where there is none to hold: the caller
    /// already holds one, the provider has none (the in-memory test repository), or the application was built without a
    /// synchronisation repository. Callers compensate by hand when this is null.
    /// </summary>
    private async Task<ISyncRepositoryTransaction?> BeginTransactionAsync()
    {
        // Null only where the application was built without a synchronisation repository; every registration passes one.
        ISyncRepository? repository = Application.SyncRepo;
        return repository == null ? null : await repository.BeginTransactionAsync();
    }

    private async Task<SynchronisationPause> ReadWinnerAsync()
    {
        return await Application.Repository.Tasking.GetSynchronisationPauseAsync()
            ?? throw new InvalidOperationException(
                "Synchronisation was paused by someone else while this request was being made, and has already been resumed. Try again.");
    }

    private async Task RemoveInsertedPauseAsync()
    {
        try
        {
            await Application.Repository.Tasking.DeleteSynchronisationPauseAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "SynchronisationStateServer: Could not remove a pause that could not be recorded. Synchronisation is paused with no Activity to say why.");
        }
    }

    private async Task RestorePauseAsync(SynchronisationPause removed)
    {
        try
        {
            await Application.Repository.Tasking.TryCreateSynchronisationPauseAsync(removed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "SynchronisationStateServer: Could not put back the pause removed by a resume that could not be recorded. Synchronisation is on with no Activity to say so.");
        }
    }

    private static string ValidatePause(string? reason, TimeSpan? warnAfter)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw LocalisedExceptions.Argument(ActivityMessage.Create(nameof(Resources.ActivityMessages.SynchronisationPauseReasonRequired)), nameof(reason));

        if (trimmed.Length > SynchronisationPause.ReasonMaxLength)
            throw LocalisedExceptions.Argument(
                ActivityMessage.Create(nameof(Resources.ActivityMessages.SynchronisationPauseReasonTooLong), ActivityMessage.Plain(SynchronisationPause.ReasonMaxLength)),
                nameof(reason));

        if (warnAfter is { } threshold && threshold <= TimeSpan.Zero)
            throw LocalisedExceptions.Argument(ActivityMessage.Create(nameof(Resources.ActivityMessages.SynchronisationPauseWarnAfterNotPositive)), nameof(warnAfter));

        return trimmed;
    }
}
