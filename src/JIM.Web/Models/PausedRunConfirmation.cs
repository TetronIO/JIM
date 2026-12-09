// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;

namespace JIM.Web.Models;

/// <summary>
/// Whose pause a run would override.
/// </summary>
public enum PausedRunKind
{
    /// <summary>Synchronisation is running; nothing to confirm.</summary>
    NotPaused,

    /// <summary>The signed-in administrator paused it themselves.</summary>
    OwnPause,

    /// <summary>Another administrator, or an API key, paused it.</summary>
    OtherPrincipal
}

/// <summary>
/// The one decision every portal action that starts synchronisation work makes about a pause (#1619): the Queue Run
/// Profile dialog, the Full Synchronisation preview's run, and a Schedule's Run now. Not paused means carry on as before.
/// Paused means the run goes ahead only by saying so (<see cref="RunWhilePaused"/>), after a note when the administrator
/// paused it themselves, or a warning that they are overriding someone else's pause.
/// </summary>
public sealed class PausedRunConfirmation
{
    private PausedRunConfirmation(PausedRunKind kind, SynchronisationPause? pause)
    {
        Kind = kind;
        Pause = pause;
    }

    public PausedRunKind Kind { get; }

    /// <summary>The pause in force, or null when synchronisation is running.</summary>
    public SynchronisationPause? Pause { get; }

    public bool IsPaused => Kind != PausedRunKind.NotPaused;

    /// <summary>True when the run overrides someone else's pause: a warning, and the button says so.</summary>
    public bool IsWarning => Kind == PausedRunKind.OtherPrincipal;

    /// <summary>
    /// What to set on the task or the Schedule start: true whenever paused, because the administrator has been shown the
    /// pause and chosen to go ahead. The server refuses a run without it.
    /// </summary>
    public bool RunWhilePaused => IsPaused;

    /// <summary>
    /// Reads the pause and the signed-in administrator, and decides. Every caller starts here, so none decides for itself.
    /// </summary>
    public static async Task<PausedRunConfirmation> LoadAsync(JIM.Application.JimApplication jim,
        Task<Microsoft.AspNetCore.Components.Authorization.AuthenticationState>? authenticationStateTask)
    {
        var pause = await jim.SynchronisationState.GetPauseAsync();
        if (pause == null)
            return From(null, null);

        Guid? userId = null;
        if (authenticationStateTask != null)
        {
            var principal = (await authenticationStateTask).User;
            userId = JIM.Utilities.IdentityUtilities.TryGetUserId(principal, out var id) ? id : null;
        }

        return From(pause, userId);
    }

    /// <param name="pause">The pause in force, or null.</param>
    /// <param name="currentUserId">The signed-in administrator's id, or null when it is not known.</param>
    public static PausedRunConfirmation From(SynchronisationPause? pause, Guid? currentUserId)
    {
        if (pause == null)
            return new PausedRunConfirmation(PausedRunKind.NotPaused, null);

        // An API key's id is not a person's, so only a User initiator can be "me".
        var ownPause = pause.PausedByType == ActivityInitiatorType.User && currentUserId != null && pause.PausedById == currentUserId;
        return new PausedRunConfirmation(ownPause ? PausedRunKind.OwnPause : PausedRunKind.OtherPrincipal, pause);
    }
}
