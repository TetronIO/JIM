// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Tasking;

/// <summary>
/// Why a Worker Task was refused, so callers can tell refusals apart without parsing the message (#1619). Carried on
/// <see cref="DTOs.WorkerTaskCreationResult"/>; not persisted.
/// </summary>
public enum WorkerTaskRefusal
{
    /// <summary>
    /// The task was not refused, or was refused for a reason with no dedicated code.
    /// </summary>
    None = 0,

    /// <summary>
    /// Synchronisation is paused and the request did not say to run while paused.
    /// </summary>
    SynchronisationPaused = 1
}
