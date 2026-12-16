// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// What an administrator is asked before queuing a run, or starting a Schedule, while synchronisation is paused (#1619):
/// nothing when it is not paused, a note when they paused it themselves, a warning when anyone else (another
/// administrator, an API key) did. Either way the run goes ahead only by saying so.
/// </summary>
[TestFixture]
public class PausedRunConfirmationTests
{
    private static readonly Guid Me = Guid.NewGuid();

    private static SynchronisationPause PausedBy(ActivityInitiatorType type, Guid? id) => new()
    {
        Reason = "Migration",
        PausedAt = DateTime.UtcNow,
        PausedByType = type,
        PausedById = id,
        PausedByName = "Someone"
    };

    [Test]
    public void From_NotPaused_NeedsNoConfirmationAndDoesNotSetTheFlag()
    {
        var confirmation = PausedRunConfirmation.From(null, Me);

        Assert.That(confirmation.IsPaused, Is.False);
        Assert.That(confirmation.RunWhilePaused, Is.False);
    }

    [Test]
    public void From_PausedByTheCurrentUser_IsANoteNotAWarningAndSetsTheFlag()
    {
        var confirmation = PausedRunConfirmation.From(PausedBy(ActivityInitiatorType.User, Me), Me);

        Assert.That(confirmation.Kind, Is.EqualTo(PausedRunKind.OwnPause));
        Assert.That(confirmation.IsWarning, Is.False);
        Assert.That(confirmation.RunWhilePaused, Is.True);
    }

    [Test]
    public void From_PausedByAnotherAdministrator_IsAWarningAndSetsTheFlag()
    {
        var confirmation = PausedRunConfirmation.From(PausedBy(ActivityInitiatorType.User, Guid.NewGuid()), Me);

        Assert.That(confirmation.Kind, Is.EqualTo(PausedRunKind.OtherPrincipal));
        Assert.That(confirmation.IsWarning, Is.True);
        Assert.That(confirmation.RunWhilePaused, Is.True);
    }

    [Test]
    public void From_PausedByAnApiKey_IsAWarningEvenWhenTheIdsCoincide()
    {
        var confirmation = PausedRunConfirmation.From(PausedBy(ActivityInitiatorType.ApiKey, Me), Me);

        Assert.That(confirmation.Kind, Is.EqualTo(PausedRunKind.OtherPrincipal));
        Assert.That(confirmation.RunWhilePaused, Is.True);
    }

    [Test]
    public void From_CurrentUserUnknown_IsAWarning()
    {
        var confirmation = PausedRunConfirmation.From(PausedBy(ActivityInitiatorType.User, Me), null);

        Assert.That(confirmation.IsWarning, Is.True);
    }
}
