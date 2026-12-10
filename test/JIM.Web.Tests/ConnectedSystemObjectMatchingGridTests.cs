// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using Microsoft.AspNetCore.Components;
using JIM.Application;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Preview;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Web.Models;
using JIM.Web.Pages.Admin.Components;
using JIM.Web.Services;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Covers the Object Matching tab's rule grid.
/// </summary>
/// <remarks>
/// Order is the configuration here, not a presentation choice: rules are evaluated in ascending Order until one
/// matches, and the move up / move down buttons act on that sequence. So the grid must window the rules in Order
/// whatever else is asked of it, and must carry no sort headers offering the reader another sequence to read them in.
/// </remarks>
[TestFixture]
public class ConnectedSystemObjectMatchingGridTests : JimComponentTestContext
{
    protected override void ConfigureAdditionalServices()
    {
        Services.AddSingleton<IJimApplicationFactory>(new UnusedJimApplicationFactory());
        Services.AddSingleton<IUserPreferenceService>(new FakeUserPreferenceService());
        // the Pause Synchronisation panel above the save bar subscribes to state changes (#1619)
        Services.AddSingleton<JIM.Web.Services.IUiNotificationService>(new Moq.Mock<JIM.Web.Services.IUiNotificationService>().Object);
        Services.AddSingleton<IConfigurationChangePreviewStarter>(new UnusedPreviewStarter());
        // The Add Matching Rule panel judges the rule being composed as the save would (#2052).
        Services.AddSingleton<IExpressionEvaluator, DynamicExpressoEvaluator>();
        // The test cases panel beneath the rules reads its cases when it renders (#2055 Phase 4); it is not the grid
        // this fixture covers, and stubbing it keeps the guard below about the tab itself.
        ComponentFactories.AddStub<JIM.Web.Pages.Admin.Components.ConfigurationTestCasesPanel>();
    }

    /// <summary>
    /// Likewise for the preview: the tab starts one only when an administrator asks for it (#1457), so merely
    /// rendering must not.
    /// </summary>
    private sealed class UnusedPreviewStarter : IConfigurationChangePreviewStarter
    {
        public Task<Guid?> StartAsync(ConfigurationChangePreviewRequest request) =>
            throw new InvalidOperationException("The Object Matching tab started a preview while merely rendering, which it should not do.");
    }

    /// <summary>
    /// The tab only reaches the application layer when an administrator adds, reorders or deletes a rule, and this
    /// fixture only renders it, so this exists to satisfy the injection and throws if that ever changes.
    /// </summary>
    private sealed class UnusedJimApplicationFactory : IJimApplicationFactory
    {
        public JimApplication Create() =>
            throw new InvalidOperationException("The Object Matching tab reached the application layer while merely rendering, which it should not do.");
    }

    [Test]
    public void ObjectMatchingTab_Rules_AreWindowedInOrderSequenceWhateverOrderTheyWereAddedIn()
    {
        // Reading the rules in any other sequence would misrepresent which one JIM tries first.
        var connectedSystem = ConnectedSystemWithMatchingRules();

        var component = RenderMatchingTab(connectedSystem);

        var markup = component.Markup;
        Assert.That(markup.IndexOf("employeeId", StringComparison.Ordinal),
            Is.LessThan(markup.IndexOf("mail", StringComparison.Ordinal)),
            "the Order 0 rule is evaluated first, so it is the first row");
    }

    [Test]
    public void ObjectMatchingTab_Rules_OfferNoColumnSortToReorderThemBy()
    {
        // A sortable heading here would let the reader put the rules in an order JIM never evaluates them in,
        // beside move up / move down buttons that act on the real one.
        var connectedSystem = ConnectedSystemWithMatchingRules();

        var component = RenderMatchingTab(connectedSystem);

        Assert.That(component.FindComponents<VirtualisedSortHeader>(), Is.Empty);
    }

    [Test]
    public void ObjectMatchingTab_ExpressionRule_ShowsItsExpressionAsTheMatchValue()
    {
        // #2052: an expression rule has no source attribute, and a Match Value column that showed only attributes
        // would render it as an empty row.
        var connectedSystem = ConnectedSystemWithMatchingRules();
        var objectType = connectedSystem.ObjectTypes!.Single();
        objectType.ObjectMatchingRules.Add(new ObjectMatchingRule
        {
            Id = 3,
            Order = 2,
            Sources = [new ObjectMatchingRuleSource { Order = 0, Expression = "\"E\" + Trim(cs[\"employeeId\"])" }],
            TargetMetaverseAttribute = new MetaverseAttribute { Id = 3, Name = "Employee Number" }
        });

        var component = RenderMatchingTab(connectedSystem);

        Assert.That(component.FindComponents<AttributeChip>().Select(c => c.Instance)
                .Where(c => c.Kind == AttributeChipKind.Expression).Select(c => c.Expression),
            Does.Contain("\"E\" + Trim(cs[\"employeeId\"])"));
    }

    [Test]
    public void ObjectMatchingTab_ModeSwitchCancelled_SwitchReturnsToTheCurrentMode()
    {
        // Cancelling the confirmation leaves the Connected System in Simple mode, so the switch must say Simple again
        // rather than go on showing Advanced for a change that never happened.
        var connectedSystem = ConnectedSystemWithMatchingRules();
        var provider = Render<MudDialogProvider>();
        var component = RenderMatchingTab(connectedSystem);
        var modeSwitch = component.FindComponent<MudSwitch<bool>>();

        modeSwitch.Find("input").Change(true);

        // The confirmation opens asynchronously, so wait for it rather than look for its button at once: on a loaded
        // runner the dialog had not rendered yet and the lookup found nothing.
        provider.WaitForAssertion(() => Assert.That(provider.FindAll("button").Count(b => b.TextContent.Trim() == "Cancel"), Is.EqualTo(1)));
        provider.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel").Click();

        modeSwitch.WaitForAssertion(() => Assert.That(modeSwitch.Find("input").HasAttribute("checked"), Is.False,
            "the mode is still Simple, so the switch must show Simple"));
    }

    // ─── Staged editing (#3145): nothing is saved until Save Changes ───

    [Test]
    public void ObjectMatchingTab_NothingStaged_SaveBarSaysSoAndItsButtonsAreDisabled()
    {
        var component = RenderMatchingTab(ConnectedSystemWithMatchingRules());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(component.FindAll("[data-testid='jim-matching-saved']"), Has.Count.EqualTo(1));
            Assert.That(component.FindAll("[data-testid='jim-matching-pending']"), Is.Empty);
            Assert.That(component.Find("[data-testid='jim-matching-save']").HasAttribute("disabled"), Is.True);
            Assert.That(component.Find("[data-testid='jim-matching-reset']").HasAttribute("disabled"), Is.True);
            Assert.That(component.Find("[data-testid='jim-preview-matching-rule']").HasAttribute("disabled"), Is.True);
        }
    }

    [Test]
    public void ObjectMatchingTab_DeleteClicked_RuleLeavesTheGridButNothingReachesTheApplicationLayer()
    {
        // The unused factory throws if the tab reaches the application layer, so merely surviving the click proves it.
        var connectedSystem = ConnectedSystemWithMatchingRules();
        var staging = StagingFor(connectedSystem);
        var component = RenderMatchingTab(connectedSystem, staging);

        ClickIcon(component, Icons.Material.Filled.Delete, index: 0);

        component.WaitForAssertion(() =>
        {
            using var scope = Assert.EnterMultipleScope();
            Assert.That(component.Markup, Does.Not.Contain("employeeId"), "the first rule is gone from the working list");
            Assert.That(component.Markup, Does.Contain("mail"));
            Assert.That(staging.HasChanges, Is.True);
            Assert.That(component.Find("[data-testid='jim-matching-save']").HasAttribute("disabled"), Is.False);
            Assert.That(component.Find("[data-testid='jim-matching-reset']").HasAttribute("disabled"), Is.False);
            Assert.That(component.Find("[data-testid='jim-preview-matching-rule']").HasAttribute("disabled"), Is.False);
            Assert.That(component.FindAll("[data-testid='jim-matching-pending']"), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void ObjectMatchingTab_MoveDownClicked_StagesTheNewOrderAndTellsTheHost()
    {
        var connectedSystem = ConnectedSystemWithMatchingRules();
        var staging = StagingFor(connectedSystem);
        var notified = 0;
        var component = RenderMatchingTab(connectedSystem, staging, EventCallback.Factory.Create(this, () => notified++));

        ClickIcon(component, Icons.Material.Filled.ArrowDownward, index: 0);

        // The grid redraws its window after the click, so wait for the new order rather than reading the markup at once.
        component.WaitForAssertion(() =>
        {
            var markup = component.Markup;
            Assert.That(markup.IndexOf("mail", StringComparison.Ordinal),
                Is.LessThan(markup.IndexOf("employeeId", StringComparison.Ordinal)), "the rules swapped places");
        });

        Assert.That(staging.Summarise().OrderChanged, Is.True);
        component.WaitForAssertion(() => Assert.That(notified, Is.GreaterThan(0), "the host is told, so it can mark the tab"));
    }

    [Test]
    public void ObjectMatchingTab_CaseSensitiveToggled_IsStagedNotSaved()
    {
        var connectedSystem = ConnectedSystemWithMatchingRules();
        var staging = StagingFor(connectedSystem);
        var component = RenderMatchingTab(connectedSystem, staging);
        // The mode switch is drawn at once; each rule's Case Sensitive switch only once the grid has loaded its rows.
        // Toggled before then, the last switch is the mode switch, and no rule changes.
        component.WaitForAssertion(() => Assert.That(component.FindComponents<MudSwitch<bool>>(), Has.Count.EqualTo(3),
            "the mode switch and one Case Sensitive switch per rule"));

        component.FindComponents<MudSwitch<bool>>().Last().Find("input").Change(true);

        component.WaitForAssertion(() => Assert.That(staging.Summarise().RulesChanged, Is.EqualTo(1)));
        WaitForStagedChangesInTheSaveBar(component);
    }

    [Test]
    public void ObjectMatchingTab_ResetClicked_RestoresTheStoredRulesAndDisablesTheButtons()
    {
        var connectedSystem = ConnectedSystemWithMatchingRules();
        var staging = StagingFor(connectedSystem);
        var component = RenderMatchingTab(connectedSystem, staging);
        ClickIcon(component, Icons.Material.Filled.Delete, index: 0);
        // Reset is disabled until the save bar has redrawn for the delete; clicking it before then does nothing.
        WaitForStagedChangesInTheSaveBar(component);

        component.Find("[data-testid='jim-matching-reset']").Click();

        Assert.That(staging.HasChanges, Is.False);
        component.WaitForAssertion(() =>
        {
            using var scope = Assert.EnterMultipleScope();
            Assert.That(component.Markup, Does.Contain("employeeId"));
            Assert.That(component.Find("[data-testid='jim-matching-save']").HasAttribute("disabled"), Is.True);
            Assert.That(component.Find("[data-testid='jim-matching-reset']").HasAttribute("disabled"), Is.True);
        });
    }

    [Test]
    public void ObjectMatchingTab_UnsavedChanges_ModeSwitchIsDisabled()
    {
        var connectedSystem = ConnectedSystemWithMatchingRules();
        var component = RenderMatchingTab(connectedSystem, StagingFor(connectedSystem));
        Assert.That(component.FindComponent<MudSwitch<bool>>().Instance.Disabled, Is.False);

        ClickIcon(component, Icons.Material.Filled.Delete, index: 0);

        component.WaitForAssertion(() => Assert.That(component.FindComponent<MudSwitch<bool>>().Instance.Disabled, Is.True,
            "switching mode reloads the rules, which would discard what is staged"));
    }

    [Test]
    public async Task ObjectMatchingTab_StagedChangesHeldByTheHost_SurviveTheTabBeingRenderedAgainAsync()
    {
        // The Connected System page's tabs dispose their content on a switch; the staging lives above, so it survives.
        var connectedSystem = ConnectedSystemWithMatchingRules();
        var staging = StagingFor(connectedSystem);
        var first = RenderMatchingTab(connectedSystem, staging);
        ClickIcon(first, Icons.Material.Filled.Delete, index: 0);
        await DisposeRenderedComponentsAsync();

        var second = RenderMatchingTab(connectedSystem, staging);

        second.WaitForAssertion(() =>
        {
            using var scope = Assert.EnterMultipleScope();
            Assert.That(second.Markup, Does.Not.Contain("employeeId"));
            Assert.That(second.Find("[data-testid='jim-matching-save']").HasAttribute("disabled"), Is.False);
        });
    }

    private static ObjectMatchingRuleStaging StagingFor(ConnectedSystem connectedSystem)
    {
        var staging = new ObjectMatchingRuleStaging();
        staging.Rebaseline(connectedSystem.ObjectTypes ?? []);
        return staging;
    }

    /// <summary>
    /// Clicks a row's action button once the grid has drawn it. The grid loads its rows asynchronously, and redraws
    /// them after every edit, so a button looked for at once can be missing or about to be replaced.
    /// </summary>
    private static void ClickIcon(IRenderedComponent<ConnectedSystemObjectMatchingTab> component, string icon, int index)
    {
        component.WaitForAssertion(() => Assert.That(
            component.FindComponents<MudIconButton>().Count(b => b.Instance.Icon == icon), Is.GreaterThan(index)));
        component.FindComponents<MudIconButton>().Where(b => b.Instance.Icon == icon).ElementAt(index).Find("button").Click();
    }

    /// <summary>
    /// The tab redraws its save bar only once the grid has reloaded after an edit, so wait for the bar to offer Save
    /// and Reset rather than read it straight after the click.
    /// </summary>
    private static void WaitForStagedChangesInTheSaveBar(IRenderedComponent<ConnectedSystemObjectMatchingTab> component)
    {
        component.WaitForAssertion(() =>
        {
            using var scope = Assert.EnterMultipleScope();
            Assert.That(component.Find("[data-testid='jim-matching-save']").HasAttribute("disabled"), Is.False);
            Assert.That(component.Find("[data-testid='jim-matching-reset']").HasAttribute("disabled"), Is.False);
        });
    }

    private IRenderedComponent<ConnectedSystemObjectMatchingTab> RenderMatchingTab(
        ConnectedSystem connectedSystem, ObjectMatchingRuleStaging? staging = null, EventCallback? onStagingChanged = null)
    {
        if (staging == null)
        {
            staging = new ObjectMatchingRuleStaging();
            staging.Rebaseline(connectedSystem.ObjectTypes ?? []);
        }

        return Render<ConnectedSystemObjectMatchingTab>(parameters =>
        {
            parameters
                .Add(p => p.ConnectedSystem, connectedSystem)
                .Add(p => p.MetaverseAttributes, new List<MetaverseAttribute>())
                .Add(p => p.MetaverseObjectTypes, new List<MetaverseObjectType>())
                .Add(p => p.Staging, staging);
            if (onStagingChanged != null)
                parameters.Add(p => p.OnStagingChanged, onStagingChanged.Value);
        });
    }

    /// <summary>
    /// A Connected System with one managed object type carrying two Object Matching Rules, held in the collection
    /// in the reverse of the order they are evaluated in.
    /// </summary>
    private static ConnectedSystem ConnectedSystemWithMatchingRules()
    {
        var mailAttribute = new ConnectedSystemObjectTypeAttribute { Id = 1, Name = "mail", Type = AttributeDataType.Text };
        var employeeIdAttribute = new ConnectedSystemObjectTypeAttribute { Id = 2, Name = "employeeId", Type = AttributeDataType.Text };

        var objectType = new ConnectedSystemObjectType
        {
            Id = 1,
            Name = "User",
            ConnectedSystemId = 1,
            Selected = true,
            Attributes = [mailAttribute, employeeIdAttribute],
            ObjectMatchingRules =
            [
                Rule(1, order: 1, mailAttribute, "Email"),
                Rule(2, order: 0, employeeIdAttribute, "Employee Id")
            ]
        };

        return new ConnectedSystem
        {
            Id = 1,
            Name = "Yellowstone",
            ConnectorDefinition = new ConnectorDefinition { Id = 1, Name = "JIM LDAP Connector" },
            ObjectTypes = [objectType]
        };
    }

    private static ObjectMatchingRule Rule(int id, int order, ConnectedSystemObjectTypeAttribute source, string targetName) => new()
    {
        Id = id,
        Order = order,
        Sources = [new ObjectMatchingRuleSource { Order = 0, ConnectedSystemAttribute = source }],
        TargetMetaverseAttribute = new MetaverseAttribute { Id = id, Name = targetName }
    };
}
