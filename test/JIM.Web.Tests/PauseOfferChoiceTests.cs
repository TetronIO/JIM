// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The pause offer in the Delete All Objects and Delete Synchronisation Rule dialogs (#1619): when it is shown, what it
/// starts as, and when confirming pauses.
/// </summary>
[TestFixture]
public class PauseOfferChoiceTests
{
    private static readonly SynchronisationState On = new();

    private static readonly SynchronisationState Paused = new()
    {
        Pause = new SynchronisationPause { Reason = "Editing", PausedAt = DateTime.UtcNow, PauseActivityId = Guid.NewGuid() }
    };

    [Test]
    public void IsOffered_BeforeTheStateIsRead_IsFalse()
    {
        var choice = new PauseOfferChoice(tickedByDefault: true, "Clearing");

        Assert.That(choice.IsOffered, Is.False);
        Assert.That(choice.ShouldPause, Is.False);
    }

    [Test]
    public void ApplyState_SynchronisationOn_OffersTheChoiceWithItsDefault()
    {
        var ticked = new PauseOfferChoice(tickedByDefault: true, "Clearing");
        var unticked = new PauseOfferChoice(tickedByDefault: false, "Deleting");

        ticked.ApplyState(On);
        unticked.ApplyState(On);

        Assert.That(ticked.IsOffered, Is.True);
        Assert.That(ticked.Ticked, Is.True);
        Assert.That(ticked.ShouldPause, Is.True);
        Assert.That(unticked.IsOffered, Is.True);
        Assert.That(unticked.Ticked, Is.False);
        Assert.That(unticked.ShouldPause, Is.False);
    }

    [Test]
    public void ApplyState_AlreadyPaused_IsNotOfferedAndNeverPauses()
    {
        var choice = new PauseOfferChoice(tickedByDefault: true, "Clearing");

        choice.ApplyState(Paused);

        Assert.That(choice.IsOffered, Is.False);
        Assert.That(choice.ShouldPause, Is.False);
        Assert.That(choice.ReasonToPauseWith, Is.Null);
        Assert.That(choice.CanConfirm, Is.True);
    }

    [Test]
    public void ApplyState_StateUnavailable_IsNotOffered()
    {
        var choice = new PauseOfferChoice(tickedByDefault: true, "Clearing");
        choice.ApplyState(On);

        choice.ApplyState(null);

        Assert.That(choice.IsOffered, Is.False);
    }

    [Test]
    public void ReasonToPauseWith_Ticked_IsTheTrimmedReason()
    {
        var choice = new PauseOfferChoice(tickedByDefault: true, "  Clearing the HR System Connector Space.  ");
        choice.ApplyState(On);

        Assert.That(choice.ReasonToPauseWith, Is.EqualTo("Clearing the HR System Connector Space."));
    }

    [Test]
    public void ReasonToPauseWith_Unticked_IsNull()
    {
        var choice = new PauseOfferChoice(tickedByDefault: false, "Deleting");
        choice.ApplyState(On);

        Assert.That(choice.ReasonToPauseWith, Is.Null);
    }

    [TestCase("")]
    [TestCase("   ")]
    public void CanConfirm_TickedWithoutAReason_IsFalse(string reason)
    {
        var choice = new PauseOfferChoice(tickedByDefault: true, reason);
        choice.ApplyState(On);

        Assert.That(choice.IsReasonValid, Is.False);
        Assert.That(choice.CanConfirm, Is.False);
    }

    [Test]
    public void CanConfirm_TickedWithAReasonTooLong_IsFalse()
    {
        var choice = new PauseOfferChoice(tickedByDefault: true, new string('x', SynchronisationPause.ReasonMaxLength + 1));
        choice.ApplyState(On);

        Assert.That(choice.CanConfirm, Is.False);
    }

    [Test]
    public void CanConfirm_UntickedWithoutAReason_IsTrue()
    {
        // An unticked box asks for nothing, so its empty reason must not hold the dialog's button back.
        var choice = new PauseOfferChoice(tickedByDefault: false, "");
        choice.ApplyState(On);

        Assert.That(choice.CanConfirm, Is.True);
    }
}
