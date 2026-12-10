// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;

namespace JIM.Models.Core.DTOs;

/// <summary>
/// Thrown when a Schedule is asked to start while synchronisation is paused and the request did not say to run while
/// paused (#1619). Carries the pause, and the message the reader sees in their own language.
/// </summary>
public class SynchronisationPausedException : InvalidOperationException, IJimMessageCarrier
{
    public SynchronisationPausedException(SynchronisationPause pause, JimMessage detail)
        : base(detail.ToEnglish())
    {
        Pause = pause;
        Detail = detail;
    }

    /// <summary>
    /// The pause that refused the request.
    /// </summary>
    public SynchronisationPause Pause { get; }

    /// <inheritdoc />
    public JimMessage? Detail { get; }
}
