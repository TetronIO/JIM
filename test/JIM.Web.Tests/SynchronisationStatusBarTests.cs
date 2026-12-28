// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using Bunit.TestDoubles;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Scheduling.DTOs;
using JIM.Models.Tasking;
using JIM.Models.Tasking.DTOs;
using JIM.Web.Models;
using JIM.Web.Services;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The status bar across the top of the portal (#1619): what an administrator and everyone else sees, how it reaches the
/// alert state, and that it re-reads rather than trusting a notification. What it shows is decided by
/// <see cref="SynchronisationStatusBarDisplay"/>, tested on its own; these tests cover the component around it.
/// </summary>
[TestFixture]
public class SynchronisationStatusBarTests : JimComponentTestContext
{
    private const string BarTestId = "[data-testid='synchronisation-status-bar']";
    private const string RunSelector = "[data-testid='synchronisation-status-bar-run']";
    private const string ProgressSelector = "[data-testid='synchronisation-status-bar-progress']";
    private const string QueuedSelector = "[data-testid='synchronisation-status-bar-queued']";
    private const string NextSelector = "[data-testid='synchronisation-status-bar-next']";

    private Mock<ITaskingRepository> _tasking = null!;
    private Mock<ISchedulingRepository> _scheduling = null!;
    private Mock<IUiNotificationService> _notifications = null!;
    private BunitAuthorizationContext _authorisation = null!;
    private JimApplication _jim = null!;
    private SynchronisationPause? _pause;
    private int _runsUnderWay;
    private readonly List<WorkerTaskHeader> _headers = new();
    private NextDueSchedule? _nextDue;
    private RecordingLogger _logger = new();

    protected override void ConfigureAdditionalServices()
    {
        var repository = new Mock<IRepository>();
        _tasking = new Mock<ITaskingRepository>();
        _scheduling = new Mock<ISchedulingRepository>();
        repository.Setup(r => r.Tasking).Returns(_tasking.Object);
        repository.Setup(r => r.Scheduling).Returns(_scheduling.Object);
        _tasking.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _pause);
        _tasking.Setup(r => r.GetSynchronisationRunsUnderWayCountAsync()).ReturnsAsync(() => _runsUnderWay);
        _tasking.Setup(r => r.GetWorkerTaskHeadersAsync()).ReturnsAsync(() => _headers.ToList());
        _scheduling.Setup(r => r.GetNextDueScheduleAsync()).ReturnsAsync(() => _nextDue);
        _logger = new RecordingLogger();
        Services.AddSingleton<ILogger<SynchronisationStatusBar>>(_logger);

        _notifications = new Mock<IUiNotificationService>();
        Services.AddSingleton(_notifications.Object);
        _jim = new JimApplication(repository.Object);
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(_jim));
        _authorisation = AddAuthorization();
    }

    [TearDown]
    public void TearDown()
    {
        _jim?.Dispose();
        _pause = null;
        _runsUnderWay = 0;
        _headers.Clear();
        _nextDue = null;
    }

    private static SynchronisationPause Pause(TimeSpan? warnAfter = null, TimeSpan? pausedFor = null) => new()
    {
        Reason = "Directory migration window",
        PausedAt = DateTime.UtcNow - (pausedFor ?? TimeSpan.FromMinutes(5)),
        PausedByName = "Ada Lovelace",
        WarnAfter = warnAfter,
        PauseActivityId = Guid.NewGuid()
    };

    private IRenderedComponent<SynchronisationStatusBar> RenderBar(bool administrator, string? instanceName = "Production")
    {
        if (administrator)
            _authorisation.SetAuthorized("Ada Lovelace").SetRoles(Constants.BuiltInRoles.Administrator);
        else
            _authorisation.SetAuthorized("Grace Hopper").SetRoles(Constants.BuiltInRoles.User);

        return Render<SynchronisationStatusBar>(p => p.Add(c => c.InstanceName, instanceName));
    }

    private static WorkerTaskHeader Run(string system, string profile, string? schedule = null, int? stepIndex = null, int? totalSteps = null, bool synchronisationWork = true) => new()
    {
        Id = Guid.NewGuid(),
        Name = $"{system} - {profile}",
        Type = "Synchronisation Worker Task",
        Status = WorkerTaskStatus.Processing,
        Timestamp = DateTime.UtcNow,
        ConnectedSystemName = system,
        RunProfileName = profile,
        ScheduleExecutionName = schedule,
        ScheduleStepIndex = stepIndex,
        ScheduleTotalSteps = totalSteps,
        IsSynchronisationWork = synchronisationWork
    };

    // ─── What everyone but an administrator sees ───

    [TestCase("running")]
    [TestCase("paused")]
    [TestCase("escalated")]
    public void Bar_NotAnAdministrator_SeesTheInstanceNameOnlyInEveryState(string state)
    {
        if (state != "running")
            _pause = Pause(warnAfter: TimeSpan.FromHours(8), pausedFor: state == "escalated" ? TimeSpan.FromHours(9) : null);
        _runsUnderWay = 2;
        _headers.Add(Run("HR System", "Delta Import"));

        var cut = RenderBar(administrator: false);

        Assert.That(cut.Markup, Does.Contain("Production"));
        Assert.That(cut.FindAll(BarTestId), Is.Empty);
        Assert.That(cut.FindAll("button"), Is.Empty);
        _tasking.Verify(r => r.GetSynchronisationPauseAsync(), Times.Never);
        _tasking.Verify(r => r.GetWorkerTaskHeadersAsync(), Times.Never);
    }

    [Test]
    public void Bar_NotAnAdministratorAndNoInstanceName_RendersNothing()
    {
        _pause = Pause();

        var cut = RenderBar(administrator: false, instanceName: null);

        Assert.That(cut.Markup.Trim(), Is.Empty);
    }

    // ─── On ───

    [Test]
    public void Bar_AdministratorWithSynchronisationOn_SeesTheBarWithAPauseButton()
    {
        var cut = RenderBar(administrator: true);

        Assert.That(cut.Find(BarTestId).TextContent, Does.Contain("Production"));
        Assert.That(cut.FindAll("[data-testid='synchronisation-status-bar-pause']"), Has.Count.EqualTo(1));
        Assert.That(cut.FindAll("[data-testid='synchronisation-status-bar-resume']"), Is.Empty);
    }

    [Test]
    public void Bar_AdministratorWithoutAnInstanceName_StillSeesTheBar()
    {
        var cut = RenderBar(administrator: true, instanceName: null);

        Assert.That(cut.FindAll(BarTestId), Has.Count.EqualTo(1));
        Assert.That(cut.FindAll("[data-testid='synchronisation-status-bar-pause']"), Has.Count.EqualTo(1));
    }

    [Test]
    public void Bar_PauseButton_OpensThePauseDialog()
    {
        var provider = Render<MudDialogProvider>();
        var cut = RenderBar(administrator: true);

        // The click handler awaits the dialog's result, so the click task only completes when the dialog closes: do not await it.
        _ = cut.Find("[data-testid='synchronisation-status-bar-pause']").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        provider.WaitForElement("[data-testid='pause-reason']");
        Assert.That(provider.FindComponents<PauseSynchronisationDialog>(), Has.Count.EqualTo(1));
    }

    [Test]
    public void Bar_On_NamesWhatIsRunningAndTheNextSchedule()
    {
        _runsUnderWay = 1;
        _headers.Add(Run("HR System", "Delta Import"));
        _nextDue = new NextDueSchedule { Id = Guid.NewGuid(), Name = "Hourly delta", NextRunTime = DateTime.UtcNow.AddMinutes(22) };

        var cut = RenderBar(administrator: true);

        var text = cut.Find("[data-testid='synchronisation-status-bar-message']").TextContent;
        Assert.That(text, Does.Contain("HR System").And.Contain("Delta Import").And.Contain("Hourly delta"));
    }

    [Test]
    public void Bar_On_SeveralRunsNameTheFirstAndCountTheRest()
    {
        _runsUnderWay = 3;
        _headers.Add(Run("HR System", "Delta Import"));
        _headers.Add(Run("Directory", "Full Import"));
        _headers.Add(Run("Directory", "Export"));

        var cut = RenderBar(administrator: true);

        var text = cut.Find("[data-testid='synchronisation-status-bar-message']").TextContent;
        Assert.That(text, Does.Contain("HR System").And.Contain("2"));
        Assert.That(text, Does.Not.Contain("Export"));
    }

    [Test]
    public void Bar_On_CountsOnlySynchronisationWork()
    {
        _runsUnderWay = 1;
        _headers.Add(Run("HR System", "Delta Import"));
        _headers.Add(Run("Housekeeping", "History cleanup", synchronisationWork: false));

        var cut = RenderBar(administrator: true);

        var text = cut.Find("[data-testid='synchronisation-status-bar-message']").TextContent;
        Assert.That(text, Does.Contain("HR System").And.Not.Contain("History cleanup"));
        Assert.That(text, Does.Not.Contain(" 1 more"));
    }

    [Test]
    public void Bar_On_RunCountingObjects_ShowsHowFarItHasGot()
    {
        _runsUnderWay = 1;
        var run = Run("HR System", "Delta Import");
        run.ObjectsToProcess = 200;
        run.ObjectsProcessed = 92;
        _headers.Add(run);

        var cut = RenderBar(administrator: true);

        Assert.That(cut.Find(ProgressSelector).TextContent, Does.Contain("46"));
    }

    [Test]
    public void Bar_On_RunNotCountingObjects_ShowsNoProgress()
    {
        _runsUnderWay = 1;
        _headers.Add(Run("HR System", "Delta Import"));

        var cut = RenderBar(administrator: true);

        Assert.That(cut.Find(RunSelector).TextContent, Does.Match(@"HR System\s+Delta Import"));
        Assert.That(cut.FindAll(ProgressSelector), Is.Empty);
    }

    [Test]
    public void Bar_On_WorkThatIsNotARunProfile_ShowsItsNameAlone()
    {
        _runsUnderWay = 1;
        var task = Run("unused", "unused");
        task.ConnectedSystemName = null;
        task.RunProfileName = null;
        task.Name = "Temporal Scope Reconciliation";
        _headers.Add(task);

        var cut = RenderBar(administrator: true);

        // Nothing stands in for the Run Profile it does not have: no separator, no empty element.
        Assert.That(cut.Find(RunSelector).TextContent.Trim(), Is.EqualTo("Temporal Scope Reconciliation"));
    }

    [Test]
    public void Bar_On_OnlyQueuedWork_IsMarkedQueued()
    {
        _runsUnderWay = 1;
        var run = Run("HR System", "Delta Import");
        run.Status = WorkerTaskStatus.Queued;
        _headers.Add(run);

        var cut = RenderBar(administrator: true);

        Assert.That(cut.FindAll(QueuedSelector), Has.Count.EqualTo(1));
        Assert.That(cut.Find(RunSelector).TextContent, Does.Contain("HR System"));
    }

    [Test]
    public void Bar_On_WorkBeingProcessed_IsNotMarkedQueued()
    {
        _runsUnderWay = 1;
        _headers.Add(Run("HR System", "Delta Import"));

        Assert.That(RenderBar(administrator: true).FindAll(QueuedSelector), Is.Empty);
    }

    [Test]
    public void Bar_On_NothingRunningAndNoNextSchedule_SaysNeither()
    {
        var cut = RenderBar(administrator: true);

        Assert.That(cut.FindAll(RunSelector), Is.Empty);
        Assert.That(cut.FindAll(NextSelector), Is.Empty);
        _tasking.Verify(r => r.GetWorkerTaskHeadersAsync(), Times.Never);
    }

    // ─── Paused ───

    [Test]
    public void Bar_PausedWithNothingRunning_ShowsThePauseWithAResumeActionAndNoPauseAction()
    {
        _pause = Pause(warnAfter: TimeSpan.FromHours(8));

        var cut = RenderBar(administrator: true);

        var bar = cut.Find(BarTestId);
        Assert.That(bar.GetAttribute("role"), Is.EqualTo("status"));
        Assert.That(bar.TextContent, Does.Contain("Directory migration window").And.Contain("Ada Lovelace"));
        Assert.That(cut.FindAll("[data-testid='synchronisation-status-bar-resume']"), Has.Count.EqualTo(1));
        Assert.That(cut.FindAll("[data-testid='synchronisation-status-bar-pause']"), Is.Empty);
        Assert.That(cut.FindAll(BarTestId + " button"), Has.Count.EqualTo(1));
    }

    [Test]
    public void Bar_PausedWithARunMidSchedule_NamesTheScheduleAndItsStep()
    {
        _pause = Pause();
        _runsUnderWay = 2;
        _headers.Add(Run("HR System", "Delta Import", schedule: "Nightly HR", stepIndex: 2, totalSteps: 4));
        _headers.Add(Run("Directory", "Export"));

        var cut = RenderBar(administrator: true);

        var text = cut.Find(BarTestId).TextContent;
        Assert.That(text, Does.Contain("Nightly HR").And.Contain("3").And.Contain("4"));
    }

    [Test]
    public void Bar_PausedWithARunOutsideASchedule_CountsTheRunsWithoutNamingASchedule()
    {
        _pause = Pause();
        _runsUnderWay = 1;
        _headers.Add(Run("HR System", "Delta Import"));

        var cut = RenderBar(administrator: true);

        Assert.That(cut.Find(BarTestId).TextContent, Does.Contain("1").And.Not.Contain("step"));
    }

    [Test]
    public void Bar_PausedByAPerson_LinksTheirNameToTheirMetaverseObject()
    {
        _pause = Pause();
        _pause.PausedByType = ActivityInitiatorType.User;
        _pause.PausedById = Guid.NewGuid();

        var cut = RenderBar(administrator: true);

        var link = cut.Find(BarTestId + " a");
        Assert.That(link.TextContent, Is.EqualTo("Ada Lovelace"));
        Assert.That(link.GetAttribute("href"), Does.Contain(_pause.PausedById.ToString()!));
    }

    [Test]
    public void Bar_PausedByAnApiKey_NamesItWithoutALink()
    {
        _pause = Pause();
        _pause.PausedByType = ActivityInitiatorType.ApiKey;
        _pause.PausedById = Guid.NewGuid();
        _pause.PausedByName = "Nightly automation";

        var cut = RenderBar(administrator: true);

        Assert.That(cut.Find(BarTestId).TextContent, Does.Contain("Nightly automation"));
        Assert.That(cut.FindAll(BarTestId + " a"), Is.Empty);
    }

    [Test]
    public void Bar_PausedPastItsWarnAfter_BecomesAnAlertCountingSkippedRuns()
    {
        _pause = Pause(warnAfter: TimeSpan.FromHours(8), pausedFor: TimeSpan.FromHours(9));
        _pause.SkippedScheduleRuns = 31;

        var cut = RenderBar(administrator: true);

        var bar = cut.Find(BarTestId);
        Assert.That(bar.GetAttribute("role"), Is.EqualTo("alert"));
        Assert.That(bar.TextContent, Does.Contain("31"));
        Assert.That(cut.FindAll("[data-testid='synchronisation-status-bar-resume']"), Has.Count.EqualTo(1));
    }

    [Test]
    public void Bar_PausedBeforeItsWarnAfter_DoesNotCountSkippedRuns()
    {
        _pause = Pause(warnAfter: TimeSpan.FromHours(8));
        _pause.SkippedScheduleRuns = 31;

        var cut = RenderBar(administrator: true);

        Assert.That(cut.Find(BarTestId).TextContent, Does.Not.Contain("31"));
    }

    [TestCase("Reworking attribute precedence.")]
    [TestCase("Is the HR feed safe to change?")]
    [TestCase("Reworking attribute precedence")]
    public void Bar_Paused_ClosesTheReasonWithOneSentenceEnd(string reason)
    {
        _pause = Pause(warnAfter: TimeSpan.FromHours(8));
        _pause.Reason = reason;

        var cut = RenderBar(administrator: true);

        // The reason is the administrator's own text and may or may not end its own sentence; the bar must end it
        // exactly once, and keep the next sentence apart from it.
        var text = cut.Find(BarTestId).TextContent;
        var afterReason = text[(text.IndexOf(reason, StringComparison.Ordinal) + reason.Length)..];
        var expectedEnd = reason[^1] is '.' or '?' ? " " : ". ";
        Assert.That(afterReason, Does.StartWith(expectedEnd).And.Not.StartWith(expectedEnd + "."));
    }

    // ─── Telling the layout ───

    [TestCase("running")]
    [TestCase("paused")]
    public void Bar_Administrator_TellsTheLayoutWhatItShowsOnFirstRender(string state)
    {
        if (state == "paused")
            _pause = Pause(warnAfter: TimeSpan.FromHours(8));
        _authorisation.SetAuthorized("Ada Lovelace").SetRoles(Constants.BuiltInRoles.Administrator);
        SynchronisationStatusBarDisplay? told = null;

        Render<SynchronisationStatusBar>(p => p
            .Add(c => c.InstanceName, "Production")
            .Add(c => c.DisplayChanged, display => told = display));

        // The layout starts out assuming no bar, so a bar that is there from the first render has to say so; otherwise
        // the page sits underneath it.
        Assert.That(told, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(told!.IsVisible, Is.True);
            Assert.That(told!.IsAdministratorBar, Is.True);
        }
    }

    [Test]
    public void Bar_NotAnAdministratorWithAnInstanceName_TellsTheLayoutItShowsTheNameBar()
    {
        _authorisation.SetAuthorized("Grace Hopper").SetRoles(Constants.BuiltInRoles.User);
        SynchronisationStatusBarDisplay? told = null;

        Render<SynchronisationStatusBar>(p => p
            .Add(c => c.InstanceName, "Production")
            .Add(c => c.DisplayChanged, display => told = display));

        Assert.That(told, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(told!.IsVisible, Is.True);
            Assert.That(told!.IsAdministratorBar, Is.False);
        }
    }

    [Test]
    public void Bar_StateCannotBeRead_KeepsTheLastStateAndLogsAWarning()
    {
        var cut = RenderBar(administrator: true);
        _tasking.Setup(r => r.GetSynchronisationPauseAsync()).ThrowsAsync(new InvalidOperationException("database unavailable"));

        _notifications.Raise(n => n.SynchronisationStateChanged += null);

        cut.WaitForAssertion(() => Assert.That(_logger.Warnings, Has.Count.GreaterThanOrEqualTo(1)));
        Assert.That(cut.FindAll("[data-testid='synchronisation-status-bar-pause']"), Has.Count.EqualTo(1));
    }

    [Test]
    public void Bar_StateChangedNotification_RereadsTheStateRatherThanTrustingTheNotification()
    {
        var cut = RenderBar(administrator: true);
        Assert.That(cut.FindAll("[data-testid='synchronisation-status-bar-resume']"), Is.Empty);

        _pause = Pause();
        _notifications.Raise(n => n.SynchronisationStateChanged += null);

        cut.WaitForAssertion(() => Assert.That(cut.FindAll("[data-testid='synchronisation-status-bar-resume']"), Has.Count.EqualTo(1)));
    }

    [Test]
    public void Bar_Disposed_UnsubscribesFromBothNotifications()
    {
        RenderBar(administrator: true);

        DisposeRenderedComponentsAsync().GetAwaiter().GetResult();

        _notifications.VerifyRemove(n => n.SynchronisationStateChanged -= It.IsAny<Action>(), Times.Once);
        _notifications.VerifyRemove(n => n.WorkerTaskChanged -= It.IsAny<Action<JIM.Models.Tasking.WorkerTaskChangeNotification>>(), Times.Once);
    }

    private sealed class RecordingLogger : ILogger<SynchronisationStatusBar>
    {
        public List<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class FakeJimApplicationFactory(JimApplication jimApplication) : IJimApplicationFactory
    {
        public JimApplication Create() => jimApplication;
    }
}
