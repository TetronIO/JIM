// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Tasking.DTOs;

namespace JIM.Models.Core.DTOs;

/// <summary>
/// The outcome of pausing synchronisation and queuing a Worker Task together (#1619).
/// </summary>
public class SynchronisationPauseAndQueueResult
{
    /// <summary>
    /// What happened to the pause. Null when the task was refused and the pause this call made was undone with it; when
    /// synchronisation was already paused it is that pause, with <see cref="SynchronisationPauseResult.Paused"/> false.
    /// </summary>
    public SynchronisationPauseResult? Pause { get; set; }

    /// <summary>
    /// The outcome of queuing the task.
    /// </summary>
    public WorkerTaskCreationResult Task { get; set; } = null!;
}
