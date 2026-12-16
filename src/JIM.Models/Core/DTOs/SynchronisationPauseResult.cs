// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Core.DTOs;

/// <summary>
/// The outcome of a request to pause synchronisation (#1619).
/// </summary>
public class SynchronisationPauseResult
{
    /// <summary>
    /// True when this call paused synchronisation; false when it was already paused, and nothing was recorded.
    /// </summary>
    public bool Paused { get; set; }

    /// <summary>
    /// The pause now in force: the one this call made, or the one that was already there.
    /// </summary>
    public SynchronisationPause Pause { get; set; } = null!;
}
