// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Core.DTOs;

/// <summary>
/// The outcome of a request to resume synchronisation (#1619).
/// </summary>
public class SynchronisationResumeResult
{
    /// <summary>
    /// True when this call resumed synchronisation; false when it was already on, and nothing was recorded.
    /// </summary>
    public bool Resumed { get; set; }

    /// <summary>
    /// The pause this call removed, with its final counters; null when synchronisation was already on.
    /// </summary>
    public SynchronisationPause? Pause { get; set; }
}
