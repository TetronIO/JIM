// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Scheduling.DTOs;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The Resume Synchronisation dialog (#1619): before confirming, the administrator sees who paused, since when and why,
/// what happened while paused (the two counters), and what resuming sets going again.
/// </summary>
[TestFixture]
public class ResumeSynchronisationDialogTests : JimComponentTestContext
{
    private SynchronisationPause? _pause;
    private NextDueSchedule? _nextDue;
    private JimApplication _jim = null!;

    protected override void ConfigureAdditionalServices()
    {
        var repository = new Mock<IRepository>();
        var tasking = new Mock<ITaskingRepository>();
        var scheduling = new Mock<ISchedulingRepository>();
        repository.Setup(r => r.Tasking).Returns(tasking.Object);
        repository.Setup(r => r.Scheduling).Returns(scheduling.Object);
        tasking.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _pause);
        tasking.Setup(r => r.GetSynchronisationRunsUnderWayCountAsync()).ReturnsAsync(0);
        scheduling.Setup(r => r.GetNextDueScheduleAsync()).ReturnsAsync(() => _nextDue);
        _jim = new JimApplication(repository.Object);
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(_jim));
    }

    [TearDown]
    public void TearDown()
    {
        _jim?.Dispose();
        _pause = null;
        _nextDue = null;
    }

    private async Task<IRenderedComponent<MudDialogProvider>> OpenAsync()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        // ShowAsync would wait for the dialog's result, which only arrives when it closes; open it by reference instead.
        await provider.InvokeAsync(() => dialogService.ShowAsync<ResumeSynchronisationDialog>("Resume"));
        provider.WaitForElement("[data-testid='resume-confirm']");
        provider.WaitForElement("[data-testid='resume-facts']");
        return provider;
    }

    private static SynchronisationPause Pause() => new()
    {
        Reason = "Reworking attribute precedence",
        PausedAt = DateTime.UtcNow.AddHours(-2),
        PausedByType = ActivityInitiatorType.User,
        PausedById = Guid.NewGuid(),
        PausedByName = "Ada Lovelace",
        SkippedScheduleRuns = 2,
        RunsStartedByAdministrators = 1
    };

    [Test]
    public async Task Dialog_Paused_ShowsWhoWhyAndTheTwoCounters()
    {
        _pause = Pause();
        _pause.SkippedScheduleRuns = 7;
        _pause.RunsStartedByAdministrators = 3;

        var provider = await OpenAsync();

        var facts = provider.Find("[data-testid='resume-facts']").TextContent;
        Assert.That(facts, Does.Contain("Ada Lovelace").And.Contain("Reworking attribute precedence"));
        var whilePaused = provider.Find("[data-testid='resume-while-paused']").TextContent;
        Assert.That(whilePaused, Does.Contain("7").And.Contain("3"));
    }

    [Test]
    public async Task Dialog_PausedByAPerson_LinksTheirName()
    {
        _pause = Pause();

        var provider = await OpenAsync();

        var link = provider.Find("[data-testid='resume-paused-by'] a");
        Assert.That(link.TextContent, Is.EqualTo("Ada Lovelace"));
        Assert.That(link.GetAttribute("href"), Does.Contain(_pause.PausedById.ToString()!));
    }

    [Test]
    public async Task Dialog_PausedByAnApiKey_DoesNotLinkTheName()
    {
        _pause = Pause();
        _pause.PausedByType = ActivityInitiatorType.ApiKey;

        var provider = await OpenAsync();

        Assert.That(provider.FindAll("[data-testid='resume-paused-by'] a"), Is.Empty);
    }

    [Test]
    public async Task Dialog_ASchedulesDue_NamesItAsWhatRunsAgain()
    {
        _pause = Pause();
        _nextDue = new NextDueSchedule { Id = Guid.NewGuid(), Name = "Hourly delta", NextRunTime = DateTime.UtcNow.AddHours(1) };

        var provider = await OpenAsync();

        Assert.That(provider.Find("[data-testid='resume-on-resume']").TextContent, Does.Contain("Hourly delta"));
    }

    [Test]
    public async Task Dialog_NoScheduleDue_SaysSoWithoutNamingOne()
    {
        _pause = Pause();

        var provider = await OpenAsync();

        Assert.That(provider.Find("[data-testid='resume-on-resume']").TextContent, Is.Not.Empty.And.Not.Contain("Hourly delta"));
    }

    private sealed class FakeJimApplicationFactory(JimApplication jimApplication) : IJimApplicationFactory
    {
        public JimApplication Create() => jimApplication;
    }
}
