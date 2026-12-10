// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Tasking;
using JIM.Models.Tasking.DTOs;
using JIM.Web.Models;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The pause offer in the Clear Connector Space and Delete Synchronisation Rule dialogs (#1619): shown only while
/// synchronisation is on, as ticked or unticked as its host asks, and, in the Clear dialog, saying what the delete will wait
/// for. What confirming does is <see cref="PauseOfferChoice"/>'s, tested on its own.
/// </summary>
[TestFixture]
public class PauseSynchronisationOfferTests : JimComponentTestContext
{
    private const string OfferId = "[data-testid='pause-offer']";
    private const string ReasonId = "[data-testid='pause-offer-reason']";
    private const string RunsId = "[data-testid='pause-offer-runs']";

    private JimApplication _jim = null!;
    private SynchronisationPause? _pause;
    private readonly List<WorkerTaskHeader> _headers = new();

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
        _jim = new JimApplication(repository.Object);
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(_jim));
    }

    [TearDown]
    public void TearDown()
    {
        _jim?.Dispose();
        _pause = null;
        _headers.Clear();
    }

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

    private IRenderedComponent<PauseSynchronisationOffer> RenderOffer(PauseOfferChoice choice, bool showRunsNotice = false, Action? onChanged = null) =>
        Render<PauseSynchronisationOffer>(p => p
            .Add(c => c.Choice, choice)
            .Add(c => c.Help, "Some help")
            .Add(c => c.ShowRunsNotice, showRunsNotice)
            .Add(c => c.OnChanged, () => onChanged?.Invoke()));

    [Test]
    public void Offer_SynchronisationOn_IsShownWithTheHostsDefaultAndReason()
    {
        var choice = new PauseOfferChoice(tickedByDefault: true, "Clearing the HR System Connector Space.");

        var cut = RenderOffer(choice);

        Assert.That(cut.FindAll(OfferId), Has.Count.EqualTo(1));
        Assert.That(choice.IsOffered, Is.True);
        Assert.That(choice.Ticked, Is.True);
        Assert.That(cut.FindAll(ReasonId), Has.Count.EqualTo(1));
    }

    [Test]
    public void Offer_UntickedByDefault_ShowsNoReasonFieldUntilTicked()
    {
        var choice = new PauseOfferChoice(tickedByDefault: false, "Deleting Synchronisation Rule HR import");

        var cut = RenderOffer(choice);

        Assert.That(choice.Ticked, Is.False);
        Assert.That(cut.FindAll(ReasonId), Is.Empty);

        cut.Find("input[type='checkbox']").Change(true);

        Assert.That(choice.Ticked, Is.True);
        Assert.That(choice.ShouldPause, Is.True);
        Assert.That(cut.FindAll(ReasonId), Has.Count.EqualTo(1));
    }

    [Test]
    public void Offer_Paused_IsNotShownAndNeverPauses()
    {
        _pause = new SynchronisationPause { Reason = "Editing", PausedAt = DateTime.UtcNow, PauseActivityId = Guid.NewGuid() };
        var choice = new PauseOfferChoice(tickedByDefault: true, "Clearing");

        var cut = RenderOffer(choice);

        Assert.That(cut.FindAll(OfferId), Is.Empty);
        Assert.That(choice.IsOffered, Is.False);
        Assert.That(choice.ShouldPause, Is.False);
    }

    [Test]
    public void Offer_StateRead_TellsTheHostSoItCanRelabelItsButton()
    {
        var changed = 0;

        RenderOffer(new PauseOfferChoice(tickedByDefault: true, "Clearing"), onChanged: () => changed++);

        Assert.That(changed, Is.GreaterThan(0));
    }

    [Test]
    public void Offer_TickChanged_TellsTheHost()
    {
        var changed = 0;
        var cut = RenderOffer(new PauseOfferChoice(tickedByDefault: true, "Clearing"), onChanged: () => changed++);
        var before = changed;

        cut.Find("input[type='checkbox']").Change(false);

        Assert.That(changed, Is.GreaterThan(before));
    }

    [Test]
    public void RunsNotice_NothingUnderWay_IsNotShown()
    {
        var cut = RenderOffer(new PauseOfferChoice(tickedByDefault: true, "Clearing"), showRunsNotice: true);

        Assert.That(cut.FindAll(RunsId), Is.Empty);
    }

    [Test]
    public void RunsNotice_NotAskedFor_IsNotShownEvenWithRunsUnderWay()
    {
        _headers.Add(Run("Active Directory", "Export", processing: true));

        var cut = RenderOffer(new PauseOfferChoice(tickedByDefault: false, "Deleting"), showRunsNotice: false);

        Assert.That(cut.FindAll(RunsId), Is.Empty);
    }

    [Test]
    public void RunsNotice_OneRunning_NamesItAndCountsTheQueuedRuns()
    {
        _headers.Add(Run("Active Directory", "Export", processing: true));
        _headers.Add(Run("HR System", "Delta Synchronisation", processing: false));
        _headers.Add(Run("HR System", "Delta Import", processing: false));

        var cut = RenderOffer(new PauseOfferChoice(tickedByDefault: true, "Clearing"), showRunsNotice: true);

        var text = cut.Find(RunsId).TextContent;
        Assert.That(text, Does.Contain("Active Directory, Export").And.Contain("2"));
    }

    [Test]
    public void RunsNotice_OnlyOneRunning_NamesItWithNoCountOfOthers()
    {
        _headers.Add(Run("Active Directory", "Export", processing: true));

        var cut = RenderOffer(new PauseOfferChoice(tickedByDefault: true, "Clearing"), showRunsNotice: true);

        var text = cut.Find(RunsId).TextContent;
        Assert.That(text, Does.Contain("Active Directory, Export"));
        Assert.That(text, Does.Not.Contain("more"));
    }

    [Test]
    public void RunsNotice_NothingExecutingButRunsQueued_CountsThemWithoutNamingARunningOne()
    {
        _headers.Add(Run("HR System", "Delta Import", processing: false));
        _headers.Add(Run("HR System", "Delta Synchronisation", processing: false));

        var cut = RenderOffer(new PauseOfferChoice(tickedByDefault: true, "Clearing"), showRunsNotice: true);

        var text = cut.Find(RunsId).TextContent;
        Assert.That(text, Does.Contain("2"));
        Assert.That(text, Does.Not.Contain("Delta Import"));
    }

    [Test]
    public void RunsNotice_AlreadyPaused_StillSaysTheDeleteWaitsForRunsUnderWay()
    {
        _pause = new SynchronisationPause { Reason = "Editing", PausedAt = DateTime.UtcNow, PauseActivityId = Guid.NewGuid() };
        _headers.Add(Run("Active Directory", "Export", processing: true));

        var cut = RenderOffer(new PauseOfferChoice(tickedByDefault: true, "Clearing"), showRunsNotice: true);

        Assert.That(cut.FindAll(OfferId), Is.Empty);
        Assert.That(cut.FindAll(RunsId), Has.Count.EqualTo(1));
    }

    private sealed class FakeJimApplicationFactory(JimApplication jimApplication) : IJimApplicationFactory
    {
        public JimApplication Create() => jimApplication;
    }
}
