// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations.Schema;
using JIM.Models.Activities;
using JIM.Models.Scheduling;
namespace JIM.Models.Tasking;

public abstract class WorkerTask
{
	public Guid Id { get; set; }

	/// <summary>
	/// Typically the value for the timestamp will be when the task was created, though the value can
	/// be changed to change the order in which the tasks will be processed in relation to others, i.e. it controls ordering.
	/// </summary>
	public DateTime Timestamp { get; set; } = DateTime.UtcNow;

	public WorkerTaskStatus Status { get; set; } = WorkerTaskStatus.Queued;

	public WorkerTaskExecutionMode ExecutionMode { get; set; } = WorkerTaskExecutionMode.Sequential;

	// -----------------------------------------------------------------------------------------------------------------
	// Initiator tracking - all tasks MUST be attributed to a security principal for audit compliance
	// Uses the standard triad pattern (Type + Id + Name) to survive principal deletion.
	// -----------------------------------------------------------------------------------------------------------------

	/// <summary>
	/// The type of security principal that initiated this task.
	/// </summary>
	public ActivityInitiatorType InitiatedByType { get; set; } = ActivityInitiatorType.NotSet;

	/// <summary>
	/// The unique identifier of the security principal (MetaverseObject or ApiKey) that initiated this task.
	/// </summary>
	public Guid? InitiatedById { get; set; }

	/// <summary>
	/// The name of the security principal at the time of task creation, retained for audit trail.
	/// </summary>
	public string? InitiatedByName { get; set; }

	/// <summary>
	/// The request said to run even though synchronisation is paused (#1619). Transient (never persisted on the task): it is
	/// read once, where the task is queued, to decide whether a run requested by hand is refused and to mark the task's
	/// Activity as started while paused. It is on the base class so every step of a Schedule run started while paused can carry it.
	/// </summary>
	[NotMapped]
	public bool RunWhilePaused { get; set; }

	/// <summary>
	/// Tracks the last time the worker reported progress on this task.
	/// Used for crash recovery: if the heartbeat is older than the stale task timeout threshold,
	/// the task is considered abandoned and will be recovered (activity failed, task deleted).
	/// Set when the task transitions to Processing, updated every main loop iteration.
	/// </summary>
	public DateTime? LastHeartbeat { get; set; }

	/// <summary>
	/// If this worker task has already resulted in an activity being created, then it can be found here, and when the worker task
	/// is initiated then the execution time must be set, and when complete, the activity must also be completed.
	/// </summary>
	public Activity Activity { get; set; } = null!;

	// -----------------------------------------------------------------------------------------------------------------
	// Schedule execution link - when this task is part of a scheduled execution
	// -----------------------------------------------------------------------------------------------------------------

	/// <summary>
	/// If this task is part of a schedule execution, link to it here.
	/// </summary>
	public Guid? ScheduleExecutionId { get; set; }
	public ScheduleExecution? ScheduleExecution { get; set; }

	/// <summary>
	/// The step index within the schedule this task corresponds to.
	/// Used to track which step this task is executing.
	/// </summary>
	public int? ScheduleStepIndex { get; set; }

	/// <summary>
	/// The Schedule Step this task runs, when it is part of a schedule execution. Copied onto the task's Activity,
	/// where it tells parallel steps (which share a <see cref="ScheduleStepIndex"/>) apart. A plain scalar with no
	/// foreign key, so editing or deleting a Schedule never has to wait on a queued task.
	/// </summary>
	public Guid? ScheduleStepId { get; set; }
}