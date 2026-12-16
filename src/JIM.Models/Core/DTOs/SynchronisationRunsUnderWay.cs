// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Core.DTOs;

/// <summary>
/// The synchronisation work under way, named: what the status bar says is running or finishing. Counts exactly what
/// <see cref="SynchronisationState.RunsUnderWay"/> counts (every queued or processing task that
/// <c>SynchronisationWork</c> classifies as synchronisation work), read in one pass so the count and the names agree.
/// </summary>
public class SynchronisationRunsUnderWay
{
    /// <summary>
    /// How many runs are under way.
    /// </summary>
    public int Count => Runs.Count;

    /// <summary>
    /// The runs, the one most advanced first (processing before queued, then oldest first).
    /// </summary>
    public List<SynchronisationRunUnderWay> Runs { get; set; } = new();

    /// <summary>
    /// The Schedule that has a run under way, for the Schedule furthest into its steps, or null when no run belongs to one.
    /// </summary>
    public SynchronisationRunUnderWay? ScheduleRun => Runs.FirstOrDefault(r => r.ScheduleName != null);
}

/// <summary>
/// One run under way.
/// </summary>
public class SynchronisationRunUnderWay
{
    /// <summary>True while the Worker is executing the run; false while it waits in the queue.</summary>
    public bool IsProcessing { get; set; }

    /// <summary>How far through its objects the run is, as a whole percentage, or null where it has not started or does not count objects.</summary>
    public int? ProgressPercent { get; set; }

    /// <summary>The Connected System, or null for work that is not a Run Profile.</summary>
    public string? ConnectedSystemName { get; set; }

    /// <summary>The Run Profile, or null for work that is not a Run Profile.</summary>
    public string? RunProfileName { get; set; }

    /// <summary>The Worker Task's display name, for work that has no Connected System and Run Profile.</summary>
    public string? Name { get; set; }

    /// <summary>The Schedule the run belongs to, or null when it was started directly.</summary>
    public string? ScheduleName { get; set; }

    /// <summary>The Schedule's step this run is, one-based, or null.</summary>
    public int? ScheduleStep { get; set; }

    /// <summary>How many steps the Schedule has, or null.</summary>
    public int? ScheduleTotalSteps { get; set; }
}
