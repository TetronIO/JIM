// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core.DTOs;
using JIM.Models.Scheduling.DTOs;

namespace JIM.Web.Models;

/// <summary>
/// What the pause panel shows above a Save or Update button (#1619).
/// </summary>
public enum PauseSynchronisationPanelKind
{
    /// <summary>Nothing: synchronisation is on and there is no change pending, or the state has not been read.</summary>
    Hidden,

    /// <summary>Synchronisation is on and a change is pending: it takes effect at the next synchronisation, and Pause is offered.</summary>
    OfferPause,

    /// <summary>Synchronisation is paused but runs under way are still finishing; they will use a change saved now.</summary>
    PausedFinishing,

    /// <summary>Synchronisation is paused and nothing is running, so saving is safe.</summary>
    PausedNothingRunning
}

/// <summary>
/// Whose words the pause panel and its save confirmation use, because the same three states read differently in the
/// places that host them.
/// </summary>
public enum PauseSynchronisationPanelWording
{
    /// <summary>One change to a Synchronisation Rule: "This change takes effect...".</summary>
    Change,

    /// <summary>Several staged changes, as on the Matching tab: "These changes take effect...".</summary>
    Changes,

    /// <summary>The switch between Simple and Advanced Mode, which is confirmed rather than saved.</summary>
    ModeSwitch
}

/// <summary>
/// Where a run under way stands in the queue, as the save confirmation lists it.
/// </summary>
public enum UnderWayRunRole
{
    /// <summary>The Worker is executing it.</summary>
    Running,

    /// <summary>The first run waiting in the queue: the next to start.</summary>
    Next,

    /// <summary>Any later run waiting in the queue.</summary>
    Queued
}

/// <summary>
/// Decides which of the pause panel's three states applies. A plain class, so the decision is tested without rendering.
/// </summary>
public sealed class PauseSynchronisationPanelDisplay
{
    private static readonly IReadOnlyList<SynchronisationRunUnderWay> NoRuns = [];

    public PauseSynchronisationPanelKind Kind { get; private init; }

    /// <summary>How many runs are under way.</summary>
    public int RunsUnderWay { get; private init; }

    /// <summary>The runs under way, the most advanced first; empty when none are named.</summary>
    public IReadOnlyList<SynchronisationRunUnderWay> Runs { get; private init; } = NoRuns;

    /// <summary>The first run still waiting in the queue, which is the next to use a change saved now; null when none is waiting.</summary>
    public SynchronisationRunUnderWay? NextRun { get; private init; }

    /// <summary>The Schedule that will next start, or null when none is scheduled.</summary>
    public NextDueSchedule? NextSchedule { get; private init; }

    /// <summary>True when the panel shows anything.</summary>
    public bool IsVisible => Kind != PauseSynchronisationPanelKind.Hidden;

    /// <summary>
    /// True when saving should first ask the administrator to confirm, because runs that have not finished will use
    /// the change.
    /// </summary>
    public bool RequiresSaveConfirmation => Kind == PauseSynchronisationPanelKind.PausedFinishing;

    /// <param name="state">The synchronisation state, or null when it has not been read.</param>
    /// <param name="runs">The runs under way, named, or null when they were not read.</param>
    /// <param name="hasPendingChange">Whether the host has a change that affects live data waiting to be saved.</param>
    public static PauseSynchronisationPanelDisplay From(SynchronisationState? state, SynchronisationRunsUnderWay? runs, bool hasPendingChange)
    {
        if (state == null)
            return new PauseSynchronisationPanelDisplay { Kind = PauseSynchronisationPanelKind.Hidden };

        if (!state.IsPaused)
        {
            return new PauseSynchronisationPanelDisplay
            {
                Kind = hasPendingChange ? PauseSynchronisationPanelKind.OfferPause : PauseSynchronisationPanelKind.Hidden,
                NextSchedule = state.NextDueSchedule
            };
        }

        var named = runs?.Runs ?? NoRuns;
        var count = runs?.Count ?? state.RunsUnderWay;
        return new PauseSynchronisationPanelDisplay
        {
            Kind = count > 0 ? PauseSynchronisationPanelKind.PausedFinishing : PauseSynchronisationPanelKind.PausedNothingRunning,
            RunsUnderWay = count,
            Runs = named,
            NextRun = named.FirstOrDefault(r => !r.IsProcessing)
        };
    }

    /// <summary>
    /// The part a run plays in the queue: running, the next to start, or queued behind it.
    /// </summary>
    public static UnderWayRunRole RoleOf(IReadOnlyList<SynchronisationRunUnderWay> runs, int index)
    {
        if (runs[index].IsProcessing)
            return UnderWayRunRole.Running;

        // The first run that is not being executed is the next; the runs after it only queue.
        var firstWaiting = 0;
        while (firstWaiting < runs.Count && runs[firstWaiting].IsProcessing)
            firstWaiting++;

        return index == firstWaiting ? UnderWayRunRole.Next : UnderWayRunRole.Queued;
    }
}
