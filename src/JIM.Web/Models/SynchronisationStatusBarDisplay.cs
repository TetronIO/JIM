// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core.DTOs;

namespace JIM.Web.Models;

/// <summary>
/// What the bar across the top of the portal shows. A plain class, so the decision is tested without rendering.
/// </summary>
public enum SynchronisationStatusBarKind
{
    /// <summary>Nothing to show: a non-administrator, and no instance name.</summary>
    Hidden,

    /// <summary>The instance name only; what everyone but an administrator sees.</summary>
    InstanceName,

    /// <summary>Administrator: synchronisation is on; the bar says what is running and offers Pause.</summary>
    On,

    /// <summary>Administrator: synchronisation is paused and runs already under way are still finishing.</summary>
    PausedFinishing,

    /// <summary>Administrator: synchronisation is paused and nothing is running.</summary>
    Paused,

    /// <summary>Administrator: paused for longer than the pause's warn-after period; an alert, not a status.</summary>
    PausedEscalated
}

/// <summary>
/// Decides which of the status bar's states applies. An administrator always sees the bar, with a state of its own
/// (on, or one of three paused states), whether or not an instance name is configured; everyone else sees the instance
/// name only, or nothing when there is none.
/// </summary>
public sealed class SynchronisationStatusBarDisplay
{
    public SynchronisationStatusBarKind Kind { get; private init; }

    /// <summary>True when the bar announces a pause (any of the three paused kinds).</summary>
    public bool IsPaused => Kind is SynchronisationStatusBarKind.Paused or SynchronisationStatusBarKind.PausedFinishing or SynchronisationStatusBarKind.PausedEscalated;

    /// <summary>True for the administrator's bar, in any of its four states.</summary>
    public bool IsAdministratorBar => Kind is SynchronisationStatusBarKind.On || IsPaused;

    /// <summary>True when the bar is rendered at all, and so the layout reserves room for it.</summary>
    public bool IsVisible => Kind != SynchronisationStatusBarKind.Hidden;

    /// <summary>True once the pause has outlasted its warn-after period; the bar becomes an alert.</summary>
    public bool IsEscalated => Kind == SynchronisationStatusBarKind.PausedEscalated;

    /// <summary>The instance name, or null when none is set.</summary>
    public string? InstanceName { get; private init; }

    /// <summary>Runs under way (finishing, while paused).</summary>
    public int RunsUnderWay { get; private init; }

    /// <summary>The state the display was decided from, for the details.</summary>
    public SynchronisationState? State { get; private init; }

    /// <summary>
    /// True while the bar shows a run's progress: synchronisation is on and a run is being processed. Progress raises
    /// no notification the bar listens to (they arrive with every batch, on every open page), so the bar reads for it.
    /// </summary>
    public bool ShowsProgress(SynchronisationRunsUnderWay? runs) =>
        Kind == SynchronisationStatusBarKind.On && runs is { } underWay && underWay.Runs.Any(r => r.IsProcessing);

    /// <summary>
    /// Whether the bar's timer re-reads the state: always when real time is not available, and otherwise only for a
    /// run's progress.
    /// </summary>
    public bool ReadsOnTick(bool realTimeAvailable, SynchronisationRunsUnderWay? runs) => !realTimeAvailable || ShowsProgress(runs);

    public static SynchronisationStatusBarDisplay From(SynchronisationState? state, bool isAdministrator, string? instanceName, DateTime? utcNow = null)
    {
        var name = string.IsNullOrWhiteSpace(instanceName) ? null : instanceName;

        if (!isAdministrator)
        {
            return new SynchronisationStatusBarDisplay
            {
                Kind = name == null ? SynchronisationStatusBarKind.Hidden : SynchronisationStatusBarKind.InstanceName,
                InstanceName = name
            };
        }

        // An administrator whose state has not been read yet (or whose read failed first time) sees the bar as on:
        // the pause is the exception, and the next read corrects it.
        if (state is not { IsPaused: true })
        {
            return new SynchronisationStatusBarDisplay
            {
                Kind = SynchronisationStatusBarKind.On,
                InstanceName = name,
                RunsUnderWay = state?.RunsUnderWay ?? 0,
                State = state
            };
        }

        // Escalation is strictly after the threshold, as the server decides it. The state's flag is a snapshot from the
        // moment it was read, so the pause's own times are checked too: a bar left open crosses the threshold without
        // anything being re-read.
        var pause = state.Pause!;
        var escalated = state.WarningThresholdPassed
            || (pause.WarnAfter is { } warnAfter && (utcNow ?? DateTime.UtcNow) - pause.PausedAt > warnAfter);
        var kind = escalated
            ? SynchronisationStatusBarKind.PausedEscalated
            : state.RunsUnderWay > 0
                ? SynchronisationStatusBarKind.PausedFinishing
                : SynchronisationStatusBarKind.Paused;

        return new SynchronisationStatusBarDisplay
        {
            Kind = kind,
            InstanceName = name,
            RunsUnderWay = state.RunsUnderWay,
            State = state
        };
    }
}
