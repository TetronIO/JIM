// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Tasking;
using JIM.Models.Tasking.DTOs;
namespace JIM.Data.Repositories;

public interface ITaskingRepository
{
    public Task CreateWorkerTaskAsync(WorkerTask serviceTask);

    public Task<WorkerTask?> GetWorkerTaskAsync(Guid id);

    /// <summary>
    /// The worker task tracking a given Activity, or null when none is queued or processing for it. A worker task
    /// is deleted on completion, so a null answer means "no longer running", not "never ran".
    /// </summary>
    public Task<WorkerTask?> GetWorkerTaskByActivityIdAsync(Guid activityId);

    public Task<List<WorkerTask>> GetWorkerTasksAsync();

    public Task<List<WorkerTaskHeader>> GetWorkerTaskHeadersAsync();

    public Task<WorkerTask?> GetNextWorkerTaskAsync();

    public Task<ExampleDataTemplateWorkerTask?> GetFirstExampleDataWorkerTaskAsync(int dataGenerationTemplateId);

    /// <summary>
    /// The persisted deletion task for a Connected System (any status), with its Activity, or null when none
    /// is queued or processing. A worker task is deleted on completion AND after a failed run, so a null
    /// answer for a fenced (Status = Deleting) system means a deprovisioning run failed and left no task
    /// behind; the retry then queues a fresh one (#809). At most one deletion task exists per system, since
    /// deletion requests against a fenced system never queue a second; the oldest is returned defensively
    /// should that invariant ever be violated.
    /// </summary>
    public Task<DeleteConnectedSystemWorkerTask?> GetDeleteConnectedSystemWorkerTaskAsync(int connectedSystemId);

    /// <summary>
    /// Which of the given Synchronisation Rules have a deletion queued or in progress: a
    /// <see cref="DeleteSyncRuleWorkerTask"/> row exists for them (any status). The row is deleted when the
    /// recall completes AND after a failed run, so a rule the answer omits is either not being deleted or
    /// survived a failed recall and is an ordinary (disabled) Synchronisation Rule again (#1597).
    /// </summary>
    public Task<HashSet<int>> GetSyncRuleIdsWithQueuedDeletionAsync(IReadOnlyCollection<int> syncRuleIds);

    /// <summary>
    /// Get all worker tasks that need cancelling.
    /// </summary>
    public Task<List<WorkerTask>> GetWorkerTasksThatNeedCancellingAsync();

    /// <summary>
    /// Get selective worker tasks that need cancelling.
    /// </summary>
    public Task<List<WorkerTask>> GetWorkerTasksThatNeedCancellingAsync(Guid[] serviceTaskIds);

    public Task<List<WorkerTask>> GetNextWorkerTasksToProcessAsync();

    /// <summary>
    /// Gets a lightweight header (status plus live progress from the associated Activity) for the first
    /// Worker Task belonging to the given Example Data Template, or null if none is queued or processing.
    /// Lets the template page show progress in place, without loading the whole task or Activity graph.
    /// </summary>
    public Task<WorkerTaskHeader?> GetFirstExampleDataTemplateWorkerTaskHeaderAsync(int templateId);

    public Task UpdateWorkerTaskAsync(WorkerTask serviceTask);

    public Task DeleteWorkerTaskAsync(WorkerTask serviceTask);

    // -----------------------------------------------------------------------------------------------------------------
    // Crash Recovery
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Updates the LastHeartbeat timestamp for all specified worker tasks to DateTime.UtcNow.
    /// Called by the worker main loop to signal liveness for tasks being processed.
    /// </summary>
    public Task UpdateWorkerTaskHeartbeatsAsync(Guid[] workerTaskIds);

    /// <summary>
    /// Gets all worker tasks in Processing status whose LastHeartbeat is older than the specified threshold,
    /// or whose LastHeartbeat is null (pre-heartbeat tasks). Used for crash recovery.
    /// </summary>
    public Task<List<WorkerTask>> GetStaleProcessingWorkerTasksAsync(TimeSpan staleThreshold);

    // -----------------------------------------------------------------------------------------------------------------
    // Scheduler Service Queries
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Gets all worker tasks associated with a schedule execution.
    /// Used by the scheduler to monitor step completion.
    /// </summary>
    public Task<List<WorkerTask>> GetWorkerTasksByScheduleExecutionAsync(Guid scheduleExecutionId);

    /// <summary>
    /// Gets all worker tasks for a specific step within a schedule execution.
    /// A step may have multiple tasks if it runs multiple Run Profiles in parallel.
    /// </summary>
    public Task<List<WorkerTask>> GetWorkerTasksByScheduleExecutionStepAsync(Guid scheduleExecutionId, int stepIndex);

    // -----------------------------------------------------------------------------------------------------------------
    // Schedule Step Advancement (Worker-driven)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Counts remaining worker tasks at a specific step within a schedule execution.
    /// Used by the worker to determine if it was the last task in a step group.
    /// </summary>
    public Task<int> GetWorkerTaskCountByExecutionStepAsync(Guid scheduleExecutionId, int stepIndex);

    /// <summary>
    /// Deletes all WaitingForPreviousStep tasks for a schedule execution and cancels their associated activities,
    /// recording <paramref name="reason"/> as each activity's message so the step says why it did not run. Called
    /// when a step that is set to stop the Schedule fails, when a Schedule cannot finish starting, and when an
    /// execution is cancelled while it is starting. Returns the number of tasks deleted.
    /// </summary>
    /// <param name="scheduleExecutionId">The execution whose waiting tasks are to be removed.</param>
    /// <param name="reason">Why the steps did not run; one of <c>ScheduleStepNotRunReasons</c>.</param>
    public Task<int> DeleteWaitingTasksForExecutionAsync(Guid scheduleExecutionId, string reason);

    /// <summary>
    /// Gets the minimum ScheduleStepIndex among remaining WaitingForPreviousStep tasks
    /// for a schedule execution. Returns null if no waiting tasks remain (execution complete).
    /// </summary>
    public Task<int?> GetNextWaitingStepIndexAsync(Guid scheduleExecutionId);

    // -----------------------------------------------------------------------------------------------------------------
    // Synchronisation Pause (#1619)
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The pause row, read without tracking, or null when synchronisation is on (the absence of the row is the
    /// "on" state).
    /// </summary>
    public Task<SynchronisationPause?> GetSynchronisationPauseAsync();

    /// <summary>
    /// Pauses synchronisation by inserting the pause row, giving it its fixed key. Returns true when this call
    /// created the row and false when a row already exists (someone else paused first), leaving that row as it was.
    /// The instance is always left detached afterwards, because the other pause methods are set-based and a tracked
    /// instance would go stale. Any failure other than the row already existing propagates.
    /// </summary>
    public Task<bool> TryCreateSynchronisationPauseAsync(SynchronisationPause pause);

    /// <summary>
    /// Resumes synchronisation by deleting the pause row in one atomic statement, and returns the row as it was when
    /// removed (so the resume can report its final counters), or null when synchronisation was already on. Two
    /// concurrent resumes cannot both receive the row.
    /// </summary>
    public Task<SynchronisationPause?> DeleteSynchronisationPauseAsync();

    /// <summary>
    /// Adds one to the pause's count of skipped Schedule runs. Returns true when the pause row was updated and false
    /// when synchronisation is on.
    /// </summary>
    public Task<bool> IncrementSkippedScheduleRunsAsync();

    /// <summary>
    /// Adds one to the pause's count of runs started by administrators while paused. Returns true when the pause row
    /// was updated and false when synchronisation is on.
    /// </summary>
    public Task<bool> IncrementRunsStartedByAdministratorsAsync();

    /// <summary>
    /// The number of Worker Tasks, in any status, of the types <see cref="SynchronisationWork"/> counts as
    /// synchronisation work: the "runs under way" number.
    /// </summary>
    public Task<int> GetSynchronisationRunsUnderWayCountAsync();
}
