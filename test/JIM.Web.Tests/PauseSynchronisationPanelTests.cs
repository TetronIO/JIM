// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Scheduling.DTOs;
using JIM.Models.Tasking;
using JIM.Models.Tasking.DTOs;
using JIM.Web.Models;
using JIM.Web.Services;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The pause panel (#1619): which of its three states it shows, that it re-reads when the state or the queue changes, that
/// its Pause button only offers, and that saving asks for confirmation only while paused with runs under way. The
/// decision itself is <see cref="PauseSynchronisationPanelDisplay"/>'s, tested on its own.
/// </summary>
[TestFixture]
public class PauseSynchronisationPanelTests : JimComponentTestContext
{
    private const string OfferId = "[data-testid='pause-panel-offer']";
    private const string FinishingId = "[data-testid='pause-panel-finishing']";
    private const string NothingRunningId = "[data-testid='pause-panel-nothing-running']";
    private const string PauseButtonId = "[data-testid='pause-panel-pause']";

    private Mock<IUiNotificationService> _notifications = null!;
    private JimApplication _jim = null!;
    private SynchronisationPause? _pause;
    private readonly List<WorkerTaskHeader> _headers = new();
    private NextDueSchedule? _nextDue;

    protected override void ConfigureAdditionalServices()
    {
        var repository = new Mock<IRepository>();
        var tasking = new Mock<ITaskingRepository>();
        var scheduling = new Mock<ISchedulingRepository>();
        repository.Setup(r => r.Tasking).Returns(tasking.Object);
        repository.Setup(r => r.Scheduling).Returns(scheduling.Object);
        tasking.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _pause);
        tasking.Setup(r => r.GetSynchronisationRunsUnderWayCountAsync()).ReturnsAsync(() => _headers.Count(h => h.IsSynchronisationWork));
        tasking.Setup(r => r.GetWorkerTaskHeadersAsync()).ReturnsAsync(() => _headers.ToList());
        scheduling.Setup(r => r.GetNextDueScheduleAsync()).ReturnsAsync(() => _nextDue);

        _notifications = new Mock<IUiNotificationService>();
        Services.AddSingleton(_notifications.Object);
        _jim = new JimApplication(repository.Object);
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(_jim));
    }

    [TearDown]
    public void TearDown()
    {
        _jim?.Dispose();
        _pause = null;
        _nextDue = null;
        _headers.Clear();
    }

    private static SynchronisationPause Pause() => new()
    {
        Reason = "Editing Synchronisation Rule HR import",
        PausedAt = DateTime.UtcNow.AddMinutes(-3),
        PausedByName = "Ada Lovelace",
        PauseActivityId = Guid.NewGuid()
    };

    private static WorkerTaskHeader Run(string system, string profile, bool processing) => new()
    {
        Id = Guid.NewGuid(),
        Name = $"{system} - {profile}",
        Type = "Synchronisation Worker Task",
        Status = processing ? WorkerTaskStatus.Processing : WorkerTaskStatus.Queued,
        Timestamp = DateTime.UtcNow,
        ConnectedSystemName = system,
        RunProfileName = profile,
        IsSynchronisationWork = true
    };

    private IRenderedComponent<PauseSynchronisationPanel> RenderPanel(bool hasPendingChange, string? reason = "Editing Synchronisation Rule HR import",
        PauseSynchronisationPanelWording wording = PauseSynchronisationPanelWording.Change) =>
        Render<PauseSynchronisationPanel>(p => p
            .Add(c => c.HasPendingChange, hasPendingChange)
            .Add(c => c.PrefilledReason, reason)
            .Add(c => c.Wording, wording));

    // ─── What it shows ───

    [Test]
    public void Panel_OnWithNoPendingChange_RendersNothing()
    {
        _nextDue = new NextDueSchedule { Name = "Hourly delta", NextRunTime = DateTime.UtcNow.AddMinutes(22) };

        var cut = RenderPanel(hasPendingChange: false);

        Assert.That(cut.Markup.Trim(), Is.Empty);
    }

    [Test]
    public void Panel_OnWithAPendingChange_OffersPauseAndNamesTheNextSchedule()
    {
        _nextDue = new NextDueSchedule { Name = "Hourly delta", NextRunTime = DateTime.UtcNow.AddMinutes(22) };

        var cut = RenderPanel(hasPendingChange: true);

        Assert.That(cut.FindAll(OfferId), Has.Count.EqualTo(1));
        Assert.That(cut.FindAll(PauseButtonId), Has.Count.EqualTo(1));
        Assert.That(cut.Find(OfferId).TextContent, Does.Contain("Hourly delta"));
        Assert.That(cut.FindAll(FinishingId), Is.Empty);
        Assert.That(cut.FindAll(NothingRunningId), Is.Empty);
    }

    [Test]
    public void Panel_OnWithNothingScheduled_StillOffersPauseWithoutNamingASchedule()
    {
        var cut = RenderPanel(hasPendingChange: true);

        Assert.That(cut.FindAll(PauseButtonId), Has.Count.EqualTo(1));
        Assert.That(cut.Find(OfferId).TextContent, Does.Not.Contain("Hourly delta"));
    }

    [Test]
    public void Panel_PausedWithRunsUnderWay_ShowsTheWarningNamingTheNextRunWithNoPauseButton()
    {
        _pause = Pause();
        _headers.Add(Run("HR System", "Delta Import", processing: true));
        _headers.Add(Run("HR System", "Delta Synchronisation", processing: false));

        var cut = RenderPanel(hasPendingChange: false);

        Assert.That(cut.FindAll(FinishingId), Has.Count.EqualTo(1));
        Assert.That(cut.Find(FinishingId).TextContent, Does.Contain("Delta Synchronisation").And.Not.Contain("Delta Import"));
        Assert.That(cut.FindAll(PauseButtonId), Is.Empty);
        Assert.That(cut.FindAll(OfferId), Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Panel_PausedWithNothingRunning_ShowsTheInformationStateWhetherOrNotAChangeIsPending(bool hasPendingChange)
    {
        _pause = Pause();

        var cut = RenderPanel(hasPendingChange);

        Assert.That(cut.FindAll(NothingRunningId), Has.Count.EqualTo(1));
        Assert.That(cut.FindAll(PauseButtonId), Is.Empty);
        Assert.That(cut.FindAll(FinishingId), Is.Empty);
    }

    // ─── Staying current ───

    [Test]
    public void Panel_TheStateChanges_ReReadsAndShowsTheNewState()
    {
        var cut = RenderPanel(hasPendingChange: true);
        Assert.That(cut.FindAll(OfferId), Has.Count.EqualTo(1));

        _pause = Pause();
        _headers.Add(Run("HR System", "Delta Import", processing: true));
        _notifications.Raise(n => n.SynchronisationStateChanged += null);

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(FinishingId), Has.Count.EqualTo(1));
            Assert.That(cut.FindAll(OfferId), Is.Empty);
        });
    }

    [Test]
    public void Panel_ARunFinishes_ReReadsAndTurnsToTheInformationState()
    {
        _pause = Pause();
        _headers.Add(Run("HR System", "Delta Import", processing: true));
        var cut = RenderPanel(hasPendingChange: false);
        Assert.That(cut.FindAll(FinishingId), Has.Count.EqualTo(1));

        _headers.Clear();
        _notifications.Raise(n => n.WorkerTaskChanged += null, new WorkerTaskChangeNotification());

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(NothingRunningId), Has.Count.EqualTo(1));
            Assert.That(cut.FindAll(FinishingId), Is.Empty);
        });
    }

    [Test]
    public async Task Panel_Disposed_StopsListeningForChanges()
    {
        RenderPanel(hasPendingChange: true);

        await DisposeRenderedComponentsAsync();

        _notifications.VerifyRemove(n => n.SynchronisationStateChanged -= It.IsAny<Action>(), Times.Once);
        _notifications.VerifyRemove(n => n.WorkerTaskChanged -= It.IsAny<Action<WorkerTaskChangeNotification>>(), Times.Once);
    }

    // ─── Pause button ───

    [Test]
    public async Task PauseButton_Clicked_OpensThePauseDialogWithTheReasonPrefilledAndPausesNothing()
    {
        var provider = Render<MudDialogProvider>();
        var cut = RenderPanel(hasPendingChange: true, reason: "Editing Synchronisation Rule HR import");

        await cut.InvokeAsync(() => cut.Find(PauseButtonId).Click());

        provider.WaitForElement("[data-testid='pause-confirm']");
        var reason = provider.FindComponent<PauseSynchronisationDialog>().Instance.PrefilledReason;
        Assert.That(reason, Is.EqualTo("Editing Synchronisation Rule HR import"));
        Assert.That(_pause, Is.Null);
    }

    // ─── Confirming a save ───

    private (IRenderedComponent<MudDialogProvider> Provider, IRenderedComponent<PauseSynchronisationPanel> Panel) RenderWithDialogs(bool hasPendingChange = true)
    {
        var provider = Render<MudDialogProvider>();
        return (provider, RenderPanel(hasPendingChange));
    }

    [Test]
    public async Task ConfirmSaveAsync_SynchronisationOn_ReturnsTrueWithoutAsking()
    {
        _headers.Add(Run("HR System", "Delta Import", processing: true));
        var (provider, panel) = RenderWithDialogs();

        var proceed = await panel.InvokeAsync(() => panel.Instance.ConfirmSaveAsync());

        Assert.That(proceed, Is.True);
        Assert.That(provider.FindAll("[data-testid='runs-confirm-save']"), Is.Empty);
    }

    [Test]
    public async Task ConfirmSaveAsync_PausedWithNothingRunning_ReturnsTrueWithoutAsking()
    {
        _pause = Pause();
        var (provider, panel) = RenderWithDialogs();

        var proceed = await panel.InvokeAsync(() => panel.Instance.ConfirmSaveAsync());

        Assert.That(proceed, Is.True);
        Assert.That(provider.FindAll("[data-testid='runs-confirm-save']"), Is.Empty);
    }

    [Test]
    public async Task ConfirmSaveAsync_PausedWithRunsUnderWay_AsksAndSaveAnywayProceeds()
    {
        _pause = Pause();
        _headers.Add(Run("HR System", "Delta Import", processing: true));
        var (provider, panel) = RenderWithDialogs();

        var pending = panel.InvokeAsync(() => panel.Instance.ConfirmSaveAsync());
        provider.WaitForElement("[data-testid='runs-confirm-save']");
        Assert.That(pending.IsCompleted, Is.False);
        await provider.InvokeAsync(() => provider.Find("[data-testid='runs-confirm-save']").Click());

        Assert.That(await pending, Is.True);
    }

    [Test]
    public async Task ConfirmSaveAsync_PausedWithRunsUnderWay_KeepEditingAbortsTheSave()
    {
        _pause = Pause();
        _headers.Add(Run("HR System", "Delta Import", processing: true));
        var (provider, panel) = RenderWithDialogs();

        var pending = panel.InvokeAsync(() => panel.Instance.ConfirmSaveAsync());
        provider.WaitForElement("[data-testid='runs-keep-editing']");
        await provider.InvokeAsync(() => provider.Find("[data-testid='runs-keep-editing']").Click());

        Assert.That(await pending, Is.False);
    }

    [Test]
    public async Task ConfirmSaveAsync_PausedAfterTheLastRender_ReadsTheStateAfreshBeforeDeciding()
    {
        // The panel was drawn while synchronisation was on and no notification has arrived since: the answer must still
        // come from the state as it is now, or a save could slip past runs that have started finishing.
        var (provider, panel) = RenderWithDialogs();
        _pause = Pause();
        _headers.Add(Run("HR System", "Delta Import", processing: true));

        var pending = panel.InvokeAsync(() => panel.Instance.ConfirmSaveAsync());
        provider.WaitForElement("[data-testid='runs-keep-editing']");
        await provider.InvokeAsync(() => provider.Find("[data-testid='runs-keep-editing']").Click());

        Assert.That(await pending, Is.False);
    }

    [Test]
    public async Task ConfirmDialog_ListsRunsInQueueOrderAsRunningThenNextThenQueued()
    {
        _pause = Pause();
        _headers.Add(Run("HR System", "Delta Import", processing: true));
        _headers.Add(Run("HR System", "Delta Synchronisation", processing: false));
        _headers.Add(Run("Active Directory", "Export", processing: false));
        var (provider, panel) = RenderWithDialogs();

        _ = panel.InvokeAsync(() => panel.Instance.ConfirmSaveAsync());
        provider.WaitForElement("[data-testid='runs-confirm-save']");

        var rows = provider.FindAll("[data-testid='runs-dialog-run']");
        Assert.That(rows.Select(r => r.GetAttribute("data-role")), Is.EqualTo(new[]
        {
            nameof(UnderWayRunRole.Running), nameof(UnderWayRunRole.Next), nameof(UnderWayRunRole.Queued)
        }));
        Assert.That(rows[1].TextContent, Does.Contain("HR System").And.Contain("Delta Synchronisation"));
    }

    private sealed class FakeJimApplicationFactory(JimApplication jimApplication) : IJimApplicationFactory
    {
        public JimApplication Create() => jimApplication;
    }
}
