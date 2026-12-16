// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Models.Core.DTOs;

namespace JIM.Web.Models;

/// <summary>
/// The synchronisation state as the portal reads it for its own display (#1619): whether it is paused, the next Schedule
/// and, when anything is under way, the runs named. Shared by the status bar and the pause panel, so both read it the
/// same way and agree on what is running.
/// </summary>
public sealed class SynchronisationStateSnapshot
{
    /// <summary>On, or the pause in force, with the count of runs under way and the next due Schedule.</summary>
    public required SynchronisationState State { get; init; }

    /// <summary>The runs under way, named; null when none are under way.</summary>
    public SynchronisationRunsUnderWay? Runs { get; init; }

    /// <summary>
    /// Reads the state, and the runs when there are any. The names and the count come from one read of the queue, so a
    /// sentence that names runs never names a different number of them than it counts.
    /// </summary>
    public static async Task<SynchronisationStateSnapshot> ReadAsync(JimApplication jim)
    {
        var state = await jim.SynchronisationState.GetAsync();

        SynchronisationRunsUnderWay? runs = null;
        if (state.RunsUnderWay > 0)
        {
            runs = await jim.SynchronisationState.GetRunsUnderWayAsync();
            state.RunsUnderWay = runs.Count;
        }

        return new SynchronisationStateSnapshot { State = state, Runs = runs };
    }
}
