// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core.DTOs;
using JIM.Web.Shared;

namespace JIM.Web.Models;

/// <summary>
/// The "Pause synchronisation until I resume it" choice a destructive dialog offers (#1619): whether it is offered at
/// all (only while synchronisation is on), whether it is ticked, and the reason that goes with it. A plain class, so
/// what the dialog's confirm button does is tested without rendering.
/// </summary>
public sealed class PauseOfferChoice
{
    public PauseOfferChoice(bool tickedByDefault, string prefilledReason)
    {
        Ticked = tickedByDefault;
        Reason = prefilledReason;
    }

    /// <summary>True when the offer is shown: synchronisation is on. False before the state is read, and while paused.</summary>
    public bool IsOffered { get; private set; }

    /// <summary>Whether the administrator has the box ticked.</summary>
    public bool Ticked { get; set; }

    /// <summary>The reason the pause is recorded with.</summary>
    public string Reason { get; set; }

    /// <summary>True when confirming should pause synchronisation: the offer is shown and ticked.</summary>
    public bool ShouldPause => IsOffered && Ticked;

    /// <summary>True when the reason can be given to the server.</summary>
    public bool IsReasonValid => PauseSynchronisationDialog.IsValidReason(Reason);

    /// <summary>False only when the box is ticked and the reason is missing or too long; the confirm button is gated on it.</summary>
    public bool CanConfirm => !ShouldPause || IsReasonValid;

    /// <summary>The reason to pause with, trimmed, or null when confirming should not pause.</summary>
    public string? ReasonToPauseWith => ShouldPause ? Reason.Trim() : null;

    /// <summary>Takes the state the offer was read against: offered only while synchronisation is on.</summary>
    public void ApplyState(SynchronisationState? state) => IsOffered = state is { IsPaused: false };
}
