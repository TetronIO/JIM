// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Web.Models;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The Pause Synchronisation dialog (#1619): a reason is required and bounded, it can arrive prefilled for the places
/// that pause on the way to something else, and the run notice says whose pause an action would override.
/// </summary>
[TestFixture]
public class PauseSynchronisationDialogTests : JimComponentTestContext
{
    protected override void ConfigureAdditionalServices()
    {
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(new JimApplication(new Mock<IRepository>().Object)));
    }

    private async Task<IRenderedComponent<MudDialogProvider>> OpenAsync(string? prefilledReason)
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        // ShowAsync would wait for the dialog's result, which only arrives when it closes; open it by reference instead.
        var parameters = new DialogParameters<PauseSynchronisationDialog> { { d => d.PrefilledReason, prefilledReason } };
        await provider.InvokeAsync(() => dialogService.ShowAsync<PauseSynchronisationDialog>("Pause", parameters));
        provider.WaitForElement("[data-testid='pause-confirm']");
        return provider;
    }

    [Test]
    public async Task Dialog_NoReason_CannotBeConfirmed()
    {
        var provider = await OpenAsync(null);

        Assert.That(provider.Find("[data-testid='pause-confirm']").HasAttribute("disabled"), Is.True);
    }

    [Test]
    public async Task Dialog_PrefilledReason_StartsWithItAndCanBeConfirmed()
    {
        var provider = await OpenAsync("Changing the Synchronisation Rules");

        Assert.That(provider.Markup, Does.Contain("Changing the Synchronisation Rules"));
        Assert.That(provider.Find("[data-testid='pause-confirm']").HasAttribute("disabled"), Is.False);
    }

    [TestCase(null, false)]
    [TestCase("", false)]
    [TestCase("   ", false)]
    [TestCase("Directory migration", true)]
    public void IsValidReason_WhitespaceIsNotAReason(string? reason, bool expected)
    {
        Assert.That(PauseSynchronisationDialog.IsValidReason(reason), Is.EqualTo(expected));
    }

    [Test]
    public void IsValidReason_LongerThanTheStoredLimit_IsRejected()
    {
        Assert.That(PauseSynchronisationDialog.IsValidReason(new string('x', SynchronisationPause.ReasonMaxLength)), Is.True);
        Assert.That(PauseSynchronisationDialog.IsValidReason(new string('x', SynchronisationPause.ReasonMaxLength + 1)), Is.False);
    }

    [Test]
    public void DefaultWarnAfter_IsEightHours()
    {
        Assert.That(PauseSynchronisationDialog.DefaultWarnAfter, Is.EqualTo(TimeSpan.FromHours(8)));
    }

    [Test]
    public void Notice_PausedByTheAdministrator_IsAnInformationNoteNotAWarning()
    {
        var me = Guid.NewGuid();
        var confirmation = PausedRunConfirmation.From(new SynchronisationPause
        {
            Reason = "Migration", PausedAt = DateTime.UtcNow, PausedByType = ActivityInitiatorType.User, PausedById = me, PausedByName = "Ada"
        }, me);

        var cut = Render<PausedRunNotice>(p => p.Add(c => c.Confirmation, confirmation));

        var alert = cut.FindComponent<MudAlert>();
        Assert.That(alert.Instance.Severity, Is.EqualTo(Severity.Info));
        Assert.That(cut.Markup, Does.Contain("Migration"));
        Assert.That(cut.FindAll("a"), Is.Empty);
    }

    [TestCase(ActivityInitiatorType.User)]
    [TestCase(ActivityInitiatorType.ApiKey)]
    public void Notice_PausedBySomeoneElse_IsAWarningNamingThemAndTheReason(ActivityInitiatorType pausedBy)
    {
        var confirmation = PausedRunConfirmation.From(new SynchronisationPause
        {
            Reason = "Migration window", PausedAt = DateTime.UtcNow, PausedByType = pausedBy, PausedById = Guid.NewGuid(), PausedByName = "Nightly automation"
        }, Guid.NewGuid());

        var cut = Render<PausedRunNotice>(p => p.Add(c => c.Confirmation, confirmation));

        Assert.That(cut.FindComponent<MudAlert>().Instance.Severity, Is.EqualTo(Severity.Warning));
        Assert.That(cut.Markup, Does.Contain("Nightly automation").And.Contain("Migration window"));
    }

    [Test]
    public void Notice_PausedByAnotherAdministrator_LinksTheirName_AndAnApiKeyIsNotLinked()
    {
        var person = PausedRunConfirmation.From(new SynchronisationPause
        {
            Reason = "Migration window", PausedAt = DateTime.UtcNow, PausedByType = ActivityInitiatorType.User, PausedById = Guid.NewGuid(), PausedByName = "Grace"
        }, Guid.NewGuid());
        var apiKey = PausedRunConfirmation.From(new SynchronisationPause
        {
            Reason = "Migration window", PausedAt = DateTime.UtcNow, PausedByType = ActivityInitiatorType.ApiKey, PausedById = Guid.NewGuid(), PausedByName = "Automation"
        }, Guid.NewGuid());

        Assert.That(Render<PausedRunNotice>(p => p.Add(c => c.Confirmation, person)).FindAll("a"), Has.Count.EqualTo(1));
        Assert.That(Render<PausedRunNotice>(p => p.Add(c => c.Confirmation, apiKey)).FindAll("a"), Is.Empty);
    }

    [Test]
    public void Notice_NotPaused_ShowsNothing()
    {
        var cut = Render<PausedRunNotice>(p => p.Add(c => c.Confirmation, PausedRunConfirmation.From(null, Guid.NewGuid())));

        Assert.That(cut.Markup.Trim(), Is.Empty);
    }

    private sealed class FakeJimApplicationFactory(JimApplication jimApplication) : IJimApplicationFactory
    {
        public JimApplication Create() => jimApplication;
    }
}
