// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Scheduling.DTOs;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Which of the pause panel's states applies (#1619): the decision on its own, without rendering anything.
/// </summary>
[TestFixture]
public class PauseSynchronisationPanelDisplayTests
{
    private static SynchronisationState On(NextDueSchedule? next = null, int runs = 0) => new() { RunsUnderWay = runs, NextDueSchedule = next };

    private static SynchronisationState Paused(int runs) => new()
    {
        RunsUnderWay = runs,
        Pause = new SynchronisationPause { Reason = "Editing", PausedAt = DateTime.UtcNow, PauseActivityId = Guid.NewGuid() }
    };

    private static SynchronisationRunUnderWay Run(string system, string profile, bool processing) =>
        new() { ConnectedSystemName = system, RunProfileName = profile, IsProcessing = processing };

    private static SynchronisationRunsUnderWay Runs(params SynchronisationRunUnderWay[] runs) => new() { Runs = [.. runs] };

    [Test]
    public void From_StateNotRead_IsHidden()
    {
        var display = PauseSynchronisationPanelDisplay.From(null, null, hasPendingChange: true);

        Assert.That(display.Kind, Is.EqualTo(PauseSynchronisationPanelKind.Hidden));
        Assert.That(display.IsVisible, Is.False);
    }

    [Test]
    public void From_OnWithAPendingChange_OffersPauseAndCarriesTheNextSchedule()
    {
        var next = new NextDueSchedule { Name = "Hourly delta", NextRunTime = DateTime.UtcNow.AddMinutes(22) };

        var display = PauseSynchronisationPanelDisplay.From(On(next), null, hasPendingChange: true);

        Assert.That(display.Kind, Is.EqualTo(PauseSynchronisationPanelKind.OfferPause));
        Assert.That(display.NextSchedule, Is.SameAs(next));
        Assert.That(display.RequiresSaveConfirmation, Is.False);
    }

    [Test]
    public void From_OnWithNothingScheduled_OffersPauseWithNoSchedule()
    {
        var display = PauseSynchronisationPanelDisplay.From(On(), null, hasPendingChange: true);

        Assert.That(display.Kind, Is.EqualTo(PauseSynchronisationPanelKind.OfferPause));
        Assert.That(display.NextSchedule, Is.Null);
    }

    [Test]
    public void From_OnWithNoPendingChange_ShowsNothing()
    {
        var display = PauseSynchronisationPanelDisplay.From(On(new NextDueSchedule { Name = "Hourly delta" }), null, hasPendingChange: false);

        Assert.That(display.Kind, Is.EqualTo(PauseSynchronisationPanelKind.Hidden));
        Assert.That(display.IsVisible, Is.False);
    }

    [Test]
    public void From_OnWithRunsUnderWay_DoesNotAskForConfirmation()
    {
        // Runs are always under way on a busy instance; only a pause makes them finishing.
        var display = PauseSynchronisationPanelDisplay.From(On(runs: 2), Runs(Run("HR System", "Delta Import", true), Run("HR System", "Delta Synchronisation", false)), hasPendingChange: true);

        Assert.That(display.RequiresSaveConfirmation, Is.False);
    }

    [Test]
    public void From_PausedWithRunsUnderWay_IsFinishingAndNamesTheFirstWaitingRunAsNext()
    {
        var running = Run("HR System", "Delta Import", true);
        var waiting = Run("HR System", "Delta Synchronisation", false);

        var display = PauseSynchronisationPanelDisplay.From(Paused(2), Runs(running, waiting, Run("Active Directory", "Export", false)), hasPendingChange: false);

        Assert.That(display.Kind, Is.EqualTo(PauseSynchronisationPanelKind.PausedFinishing));
        Assert.That(display.RunsUnderWay, Is.EqualTo(3));
        Assert.That(display.NextRun, Is.SameAs(waiting));
        Assert.That(display.RequiresSaveConfirmation, Is.True);
    }

    [Test]
    public void From_PausedWithOnlyRunsBeingExecuted_IsFinishingWithNoNextRun()
    {
        var display = PauseSynchronisationPanelDisplay.From(Paused(1), Runs(Run("HR System", "Delta Import", true)), hasPendingChange: true);

        Assert.That(display.Kind, Is.EqualTo(PauseSynchronisationPanelKind.PausedFinishing));
        Assert.That(display.NextRun, Is.Null);
    }

    [Test]
    public void From_PausedAndTheRunsWereNotNamed_UsesTheStateCount()
    {
        var display = PauseSynchronisationPanelDisplay.From(Paused(2), null, hasPendingChange: false);

        Assert.That(display.Kind, Is.EqualTo(PauseSynchronisationPanelKind.PausedFinishing));
        Assert.That(display.RunsUnderWay, Is.EqualTo(2));
        Assert.That(display.NextRun, Is.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void From_PausedWithNothingRunning_ShowsTheInformationStateWhetherOrNotAChangeIsPending(bool hasPendingChange)
    {
        var display = PauseSynchronisationPanelDisplay.From(Paused(0), Runs(), hasPendingChange);

        Assert.That(display.Kind, Is.EqualTo(PauseSynchronisationPanelKind.PausedNothingRunning));
        Assert.That(display.IsVisible, Is.True);
        Assert.That(display.RequiresSaveConfirmation, Is.False);
    }

    [Test]
    public void RoleOf_RunsInQueueOrder_NamesRunningThenNextThenQueued()
    {
        var runs = new List<SynchronisationRunUnderWay>
        {
            Run("A", "Import", true), Run("B", "Sync", true), Run("C", "Sync", false), Run("D", "Export", false)
        };

        Assert.That(Enumerable.Range(0, runs.Count).Select(i => PauseSynchronisationPanelDisplay.RoleOf(runs, i)), Is.EqualTo(new[]
        {
            UnderWayRunRole.Running, UnderWayRunRole.Running, UnderWayRunRole.Next, UnderWayRunRole.Queued
        }));
    }
}
