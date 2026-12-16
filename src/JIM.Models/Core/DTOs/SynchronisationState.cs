// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Scheduling.DTOs;

namespace JIM.Models.Core.DTOs;

/// <summary>
/// Whether synchronisation is on or paused, and what an administrator needs to know before acting on it (#1619).
/// </summary>
public class SynchronisationState
{
    /// <summary>
    /// The pause in force, or null when synchronisation is on.
    /// </summary>
    public SynchronisationPause? Pause { get; set; }

    /// <summary>
    /// True while synchronisation is paused.
    /// </summary>
    public bool IsPaused => Pause != null;

    /// <summary>
    /// How many synchronisation Worker Tasks exist in any status (see <see cref="Tasking.SynchronisationWork"/>). Zero means
    /// nothing is running, which is when it is safe to change what synchronisation reads.
    /// </summary>
    public int RunsUnderWay { get; set; }

    /// <summary>
    /// True when synchronisation is paused, the pause carries a warning threshold, and it has been paused for longer than that.
    /// </summary>
    public bool WarningThresholdPassed { get; set; }

    /// <summary>
    /// The enabled Schedule that will next add its steps to the queue, or null when there is none.
    /// </summary>
    public NextDueSchedule? NextDueSchedule { get; set; }
}
