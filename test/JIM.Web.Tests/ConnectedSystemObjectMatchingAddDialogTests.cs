// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Application;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Logic;
using JIM.Web.Models;
using JIM.Web.Pages.Admin.Components;
using JIM.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The Object Matching tab's Add Matching Rule dialog (#3145): the form is not on the tab until the toolbar's button
/// asks for it, and confirming stages the rule as an unsaved change rather than saving it.
/// </summary>
[TestFixture]
public class ConnectedSystemObjectMatchingAddDialogTests : JimComponentTestContext
{
    protected override void ConfigureAdditionalServices()
    {
        Services.AddSingleton<IJimApplicationFactory>(new FakeJimApplicationFactory(new Mock<IRepository>().Object));
        Services.AddSingleton<IUserPreferenceService>(new FakeUserPreferenceService());
        // the Pause Synchronisation panel above the save bar subscribes to state changes (#1619)
        Services.AddSingleton<JIM.Web.Services.IUiNotificationService>(new Mock<JIM.Web.Services.IUiNotificationService>().Object);
        Services.AddSingleton<IConfigurationChangePreviewStarter>(new Mock<IConfigurationChangePreviewStarter>().Object);
        Services.AddSingleton<IExpressionEvaluator, DynamicExpressoEvaluator>();
        ComponentFactories.AddStub<ConfigurationTestCasesPanel>();
    }

    [Test]
    public void Tab_Rendered_OffersAddMatchingRuleOnTheToolbarAndShowsNoFormUntilAsked()
    {
        var provider = Render<MudDialogProvider>();
        var tab = RenderTab(out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tab.FindAll("[data-testid='jim-matching-add']"), Has.Count.EqualTo(1));
            Assert.That(tab.HasComponent<ObjectMatchingRuleEditor>(), Is.False, "the form is not on the tab itself");
            Assert.That(provider.HasComponent<ObjectMatchingRuleEditor>(), Is.False, "nor in a dialog before it is opened");
        }
    }

    [Test]
    public void AddButton_Clicked_OpensTheDialogWithTheEditor()
    {
        var provider = Render<MudDialogProvider>();
        var tab = RenderTab(out _);

        tab.Find("[data-testid='jim-matching-add']").Click();

        provider.WaitForAssertion(() => Assert.That(provider.HasComponent<ObjectMatchingRuleEditor>(), Is.True));
    }

    [Test]
    public void Confirm_CompleteDraft_StagesOneRuleAndClosesTheDialog()
    {
        var provider = Render<MudDialogProvider>();
        var tab = RenderTab(out var staging);
        tab.Find("[data-testid='jim-matching-add']").Click();
        provider.WaitForAssertion(() => Assert.That(provider.HasComponent<ObjectMatchingRuleEditor>(), Is.True));

        Assert.That(provider.Find("[data-testid='jim-matching-add-confirm']").HasAttribute("disabled"), Is.True,
            "nothing composed yet");
        Compose(provider);
        provider.WaitForAssertion(() =>
            Assert.That(provider.Find("[data-testid='jim-matching-add-confirm']").HasAttribute("disabled"), Is.False));
        provider.Find("[data-testid='jim-matching-add-confirm']").Click();

        provider.WaitForAssertion(() => Assert.That(provider.HasComponent<ObjectMatchingRuleEditor>(), Is.False));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(staging.HasChanges, Is.True);
            Assert.That(staging.Summarise().RulesAdded, Is.EqualTo(1));
            Assert.That(tab.FindAll("[data-testid='jim-matching-pending']"), Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void Cancel_AfterComposing_StagesNothingAndTheNextOpeningStartsEmpty()
    {
        var provider = Render<MudDialogProvider>();
        var tab = RenderTab(out var staging);
        tab.Find("[data-testid='jim-matching-add']").Click();
        provider.WaitForAssertion(() => Assert.That(provider.HasComponent<ObjectMatchingRuleEditor>(), Is.True));
        Compose(provider);

        provider.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel").Click();
        provider.WaitForAssertion(() => Assert.That(provider.HasComponent<ObjectMatchingRuleEditor>(), Is.False));
        Assert.That(staging.HasChanges, Is.False);

        tab.Find("[data-testid='jim-matching-add']").Click();
        provider.WaitForAssertion(() => Assert.That(provider.HasComponent<ObjectMatchingRuleEditor>(), Is.True));
        Assert.That(provider.Find("[data-testid='jim-matching-add-confirm']").HasAttribute("disabled"), Is.True,
            "the half-composed rule was thrown away");
    }

    private static void Compose(IRenderedComponent<MudDialogProvider> provider)
    {
        var editor = provider.FindComponent<ObjectMatchingRuleEditor>();

        var source = editor.FindComponents<MudSelect<ConnectedSystemObjectTypeAttribute>>().Single();
        var employeeId = source.FindComponents<MudSelectItem<ConnectedSystemObjectTypeAttribute>>().Single().Instance.Value;
        provider.InvokeAsync(() => source.Instance.ValueChanged.InvokeAsync(employeeId));

        var target = editor.FindComponents<MudSelect<MetaverseAttribute>>().Single();
        var targetAttribute = target.FindComponents<MudSelectItem<MetaverseAttribute>>().Single().Instance.Value;
        provider.InvokeAsync(() => target.Instance.ValueChanged.InvokeAsync(targetAttribute));

        var type = editor.FindComponents<MudSelect<MetaverseObjectType>>().Single();
        var person = type.FindComponents<MudSelectItem<MetaverseObjectType>>().Single().Instance.Value;
        provider.InvokeAsync(() => type.Instance.ValueChanged.InvokeAsync(person));
    }

    private IRenderedComponent<ConnectedSystemObjectMatchingTab> RenderTab(out ObjectMatchingRuleStaging staging)
    {
        var employeeId = new ConnectedSystemObjectTypeAttribute { Id = 1, Name = "employeeId", Type = AttributeDataType.Text, Selected = true };
        var objectType = new ConnectedSystemObjectType
        {
            Id = 1,
            Name = "User",
            ConnectedSystemId = 1,
            Selected = true,
            Attributes = [employeeId]
        };
        var connectedSystem = new ConnectedSystem
        {
            Id = 1,
            Name = "Yellowstone",
            ConnectorDefinition = new ConnectorDefinition { Id = 1, Name = "JIM LDAP Connector" },
            ObjectTypes = [objectType]
        };
        var ruleStaging = new ObjectMatchingRuleStaging();
        ruleStaging.Rebaseline(connectedSystem.ObjectTypes);
        staging = ruleStaging;

        return Render<ConnectedSystemObjectMatchingTab>(parameters => parameters
            .Add(p => p.ConnectedSystem, connectedSystem)
            .Add(p => p.MetaverseAttributes, new List<MetaverseAttribute> { new() { Id = 5, Name = "Employee ID", Type = AttributeDataType.Text } })
            .Add(p => p.MetaverseObjectTypes, new List<MetaverseObjectType> { new() { Id = 2, Name = "Person" } })
            .Add(p => p.Staging, ruleStaging));
    }

    private sealed class FakeJimApplicationFactory(IRepository repository) : IJimApplicationFactory
    {
        public JimApplication Create() => new(repository);
    }
}
