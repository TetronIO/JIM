// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Threading.Tasks;
using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Web.Models;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The "Pause synchronisation until I resume it" offer in the Delete Synchronisation Rule dialog (#1619): unticked by
/// default, shown only while synchronisation is on and only when the host passes a choice (so the Attribute Flow
/// removal variant never has it), and its reason gates the confirm button once ticked.
/// </summary>
[TestFixture]
public class ContributedValuesChoiceDialogPauseOfferTests : JimComponentTestContext
{
    private const string ConfirmId = "[data-testid='jim-recall-choice-confirm']";
    private const string OfferId = "[data-testid='pause-offer']";
    private const string ReasonId = "[data-testid='pause-offer-reason']";

    private JimApplication _jim = null!;
    private SynchronisationPause? _pause;

    protected override void ConfigureAdditionalServices()
    {
        var repository = new Mock<IRepository>();
        var tasking = new Mock<ITaskingRepository>();
        var scheduling = new Mock<ISchedulingRepository>();
        repository.Setup(r => r.Tasking).Returns(tasking.Object);
        repository.Setup(r => r.Scheduling).Returns(scheduling.Object);
        tasking.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _pause);
        tasking.Setup(r => r.GetSynchronisationRunsUnderWayCountAsync()).ReturnsAsync(0);
        _jim = new JimApplication(repository.Object);
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(_jim));
    }

    [TearDown]
    public void TearDown()
    {
        _jim?.Dispose();
        _pause = null;
    }

    private static ContributedValuesSummary Summary() => new()
    {
        TotalObjects = 3,
        Attributes = [new ContributedValuesAttributeSummary { AttributeId = 1, AttributeName = "Display Name", ValueCount = 3, ObjectCount = 3 }]
    };

    private IRenderedComponent<MudDialogProvider> Show(PauseOfferChoice? choice)
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        provider.InvokeAsync(() => { _ = ContributedValuesChoiceDialog.ShowForSyncRuleDeleteAsync(dialogService, Summary(), null, choice); });
        provider.WaitForElement(ConfirmId);
        return provider;
    }

    [Test]
    public void RuleDelete_PauseOfferPassedAndSynchronisationOn_ShowsUntickedBoxWithNoReasonField()
    {
        var choice = new PauseOfferChoice(tickedByDefault: false, "Deleting Synchronisation Rule HR import");

        var provider = Show(choice);

        provider.WaitForElement(OfferId);
        Assert.That(choice.Ticked, Is.False);
        Assert.That(provider.FindAll(ReasonId), Is.Empty);
    }

    [Test]
    public void RuleDelete_NoPauseOfferPassed_ShowsNoBox()
    {
        var provider = Show(null);

        Assert.That(provider.FindAll(OfferId), Is.Empty);
    }

    [Test]
    public void RuleDelete_AlreadyPaused_ShowsNoBoxAndNeverPauses()
    {
        _pause = new SynchronisationPause { Reason = "Editing", PausedAt = DateTime.UtcNow, PauseActivityId = Guid.NewGuid() };
        var choice = new PauseOfferChoice(tickedByDefault: false, "Deleting");

        var provider = Show(choice);

        Assert.That(provider.FindAll(OfferId), Is.Empty);
        Assert.That(choice.ShouldPause, Is.False);
    }

    [Test]
    public void RuleDelete_BoxTicked_AsksForReasonAndGatesConfirmOnIt()
    {
        var choice = new PauseOfferChoice(tickedByDefault: false, "Deleting Synchronisation Rule HR import");
        var provider = Show(choice);
        provider.WaitForElement(OfferId);

        provider.Find("input[type='checkbox']").Change(true);

        provider.WaitForElement(ReasonId);
        Assert.That(choice.ShouldPause, Is.True);
        Assert.That(provider.Find(ConfirmId).HasAttribute("disabled"), Is.False, "the prefilled reason is valid");

        choice.Reason = "  ";
        provider.Render();
        provider.FindComponent<ContributedValuesChoiceDialog>().Render();
        Assert.That(choice.CanConfirm, Is.False);
    }

    private sealed class FakeJimApplicationFactory(JimApplication jimApplication) : IJimApplicationFactory
    {
        public JimApplication Create() => jimApplication;
    }
}
