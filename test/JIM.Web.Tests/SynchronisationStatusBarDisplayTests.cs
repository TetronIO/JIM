// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Which of the status bar's states applies: the four states, and who is told about a pause.
/// </summary>
[TestFixture]
public class SynchronisationStatusBarDisplayTests
{
    private static SynchronisationState Paused(int runsUnderWay = 0, bool thresholdPassed = false) => new()
    {
        Pause = new SynchronisationPause { Reason = "Directory migration", PausedAt = DateTime.UtcNow },
        RunsUnderWay = runsUnderWay,
        WarningThresholdPassed = thresholdPassed
    };

    [Test]
    public void From_NotPaused_AdministratorWithName_IsOnWithTheName()
    {
        var display = SynchronisationStatusBarDisplay.From(new SynchronisationState(), true, "Production");

        Assert.That(display.Kind, Is.EqualTo(SynchronisationStatusBarKind.On));
        Assert.That(display.InstanceName, Is.EqualTo("Production"));
        Assert.That(display.IsAdministratorBar, Is.True);
    }

    [TestCase(null)]
    [TestCase("  ")]
    public void From_NotPaused_AdministratorWithoutAName_StillSeesTheBar(string? name)
    {
        var display = SynchronisationStatusBarDisplay.From(new SynchronisationState(), true, name);

        Assert.That(display.Kind, Is.EqualTo(SynchronisationStatusBarKind.On));
        Assert.That(display.IsVisible, Is.True);
        Assert.That(display.InstanceName, Is.Null);
    }

    [Test]
    public void From_Paused_AdministratorWithoutAName_StillSeesThePausedBar()
    {
        Assert.That(SynchronisationStatusBarDisplay.From(Paused(), true, null).Kind, Is.EqualTo(SynchronisationStatusBarKind.Paused));
    }

    [Test]
    public void From_NotAdministrator_NeverSeesAnAdministratorState()
    {
        foreach (var state in new[] { new SynchronisationState(), Paused(), Paused(runsUnderWay: 2), Paused(thresholdPassed: true) })
        {
            var display = SynchronisationStatusBarDisplay.From(state, false, "Production");

            Assert.That(display.Kind, Is.EqualTo(SynchronisationStatusBarKind.InstanceName));
            Assert.That(display.IsAdministratorBar, Is.False);
        }
    }

    [Test]
    public void From_PausedWithNothingRunning_IsPaused()
    {
        Assert.That(SynchronisationStatusBarDisplay.From(Paused(), true, "Production").Kind, Is.EqualTo(SynchronisationStatusBarKind.Paused));
    }

    [Test]
    public void From_PausedWithRunsUnderWay_IsPausedFinishing()
    {
        var display = SynchronisationStatusBarDisplay.From(Paused(runsUnderWay: 3), true, null);

        Assert.That(display.Kind, Is.EqualTo(SynchronisationStatusBarKind.PausedFinishing));
        Assert.That(display.RunsUnderWay, Is.EqualTo(3));
    }

    [Test]
    public void From_PausedPastTheThreshold_IsEscalatedWhateverIsRunning()
    {
        var display = SynchronisationStatusBarDisplay.From(Paused(runsUnderWay: 2, thresholdPassed: true), true, "Production");

        Assert.That(display.Kind, Is.EqualTo(SynchronisationStatusBarKind.PausedEscalated));
        Assert.That(display.IsEscalated, Is.True);
    }

    [Test]
    public void From_PausedBeforeTheThreshold_IsNotEscalated()
    {
        Assert.That(SynchronisationStatusBarDisplay.From(Paused(), true, null).IsEscalated, Is.False);
    }

    [Test]
    public void From_PausedButNotAdministrator_ShowsOnlyTheInstanceName()
    {
        var display = SynchronisationStatusBarDisplay.From(Paused(thresholdPassed: true), false, "Production");

        Assert.That(display.Kind, Is.EqualTo(SynchronisationStatusBarKind.InstanceName));
        Assert.That(display.IsPaused, Is.False);
    }

    [Test]
    public void From_PausedButNotAdministratorAndNoName_IsHidden()
    {
        Assert.That(SynchronisationStatusBarDisplay.From(Paused(), false, null).IsVisible, Is.False);
    }

    [Test]
    public void From_StateNotRead_AdministratorSeesOn_AndOthersTheInstanceName()
    {
        Assert.That(SynchronisationStatusBarDisplay.From(null, true, "Production").Kind, Is.EqualTo(SynchronisationStatusBarKind.On));
        Assert.That(SynchronisationStatusBarDisplay.From(null, false, "Production").Kind, Is.EqualTo(SynchronisationStatusBarKind.InstanceName));
    }

    [Test]
    public void From_ThresholdCrossedSinceTheStateWasRead_IsEscalated()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var state = Paused();
        state.Pause!.PausedAt = now.AddHours(-9);
        state.Pause.WarnAfter = TimeSpan.FromHours(8);

        Assert.That(SynchronisationStatusBarDisplay.From(state, true, null, now).IsEscalated, Is.True);
    }

    [Test]
    public void From_ExactlyAtTheThreshold_IsNotYetEscalated()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var state = Paused();
        state.Pause!.PausedAt = now.AddHours(-8);
        state.Pause.WarnAfter = TimeSpan.FromHours(8);

        Assert.That(SynchronisationStatusBarDisplay.From(state, true, null, now).IsEscalated, Is.False);
    }

    // ─── Keeping progress fresh ───

    private static SynchronisationRunsUnderWay Runs(params bool[] processing) => new()
    {
        Runs = processing.Select(p => new SynchronisationRunUnderWay { IsProcessing = p }).ToList()
    };

    [Test]
    public void ReadsOnTick_RunBeingProcessedWhileOn_ReadsEvenWithRealTime()
    {
        // A run's progress raises no notification the bar listens to, so without a read the percentage would stand
        // still at whatever it was when the run started.
        var display = SynchronisationStatusBarDisplay.From(new SynchronisationState { RunsUnderWay = 1 }, true, null);

        Assert.That(display.ReadsOnTick(realTimeAvailable: true, Runs(true)), Is.True);
    }

    [Test]
    public void ReadsOnTick_NothingBeingProcessedWithRealTime_DoesNotRead()
    {
        var display = SynchronisationStatusBarDisplay.From(new SynchronisationState(), true, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(display.ReadsOnTick(realTimeAvailable: true, null), Is.False);
            Assert.That(display.ReadsOnTick(realTimeAvailable: true, Runs(false)), Is.False);
        }
    }

    [Test]
    public void ReadsOnTick_PausedAndFinishingWithRealTime_DoesNotRead()
    {
        var display = SynchronisationStatusBarDisplay.From(Paused(runsUnderWay: 1), true, null);

        Assert.That(display.ReadsOnTick(realTimeAvailable: true, Runs(true)), Is.False);
    }

    [Test]
    public void ReadsOnTick_WithoutRealTime_AlwaysReads()
    {
        var display = SynchronisationStatusBarDisplay.From(new SynchronisationState(), true, null);

        Assert.That(display.ReadsOnTick(realTimeAvailable: false, null), Is.True);
    }

    [Test]
    public void ReadsOnTick_NotAnAdministrator_DoesNotReadForProgress()
    {
        var display = SynchronisationStatusBarDisplay.From(null, false, "Production");

        Assert.That(display.ReadsOnTick(realTimeAvailable: true, Runs(true)), Is.False);
    }
}
