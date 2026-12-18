// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Threading.Tasks;
using Bunit;
using JIM.Models.Core;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Covers the recall-or-keep choice dialog shown when deleting a Synchronisation Rule, or removing an
/// Attribute Flow mapping, that contributed current Metaverse attribute values (#1537). The behaviour that
/// matters: recall must be the pre-selected default on every surface, the keep warning must only appear once
/// keep is chosen, and the result must faithfully carry the choice (or the cancellation) back to the caller,
/// because the caller acts irreversibly on it.
/// </summary>
[TestFixture]
public class ContributedValuesChoiceDialogTests : JimComponentTestContext
{
    private const string ConfirmButtonMarker = "jim-recall-choice-confirm";
    private const string CancelButtonMarker = "jim-recall-choice-cancel";
    private const string KeepWarningMarker = "jim-recall-choice-keep-warning";
    private const string InfoAlertMarker = "jim-recall-choice-info";

    private static ContributedValuesSummary BuildRuleSummary() => new()
    {
        TotalObjects = 1200,
        Attributes =
        [
            new ContributedValuesAttributeSummary { AttributeId = 1, AttributeName = "Display Name", ValueCount = 1200, ObjectCount = 1200 },
            new ContributedValuesAttributeSummary { AttributeId = 2, AttributeName = "Department", ValueCount = 340, ObjectCount = 340 }
        ]
    };

    /// <summary>
    /// Opens the dialog through the static helper callers use, capturing the result task so tests can assert
    /// what the caller would receive. Waiting for the confirm button makes the dispatch deterministic (see
    /// <see cref="ConsequenceConfirmationDialogTests"/> for the reasoning).
    /// </summary>
    private (IRenderedComponent<MudDialogProvider> Provider, Task<(bool Cancelled, bool KeepContributedValues)> Result) ShowRuleDialog()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        Task<(bool Cancelled, bool KeepContributedValues)> result = null!;
        provider.InvokeAsync(() => { result = ContributedValuesChoiceDialog.ShowForSyncRuleDeleteAsync(dialogService, BuildRuleSummary()); });
        provider.WaitForElement($"[data-testid='{ConfirmButtonMarker}']");
        return (provider, result);
    }

    private (IRenderedComponent<MudDialogProvider> Provider, Task<(bool Cancelled, bool KeepContributedValues)> Result) ShowMappingDialog()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        Task<(bool Cancelled, bool KeepContributedValues)> result = null!;
        provider.InvokeAsync(() => { result = ContributedValuesChoiceDialog.ShowForMappingRemovalAsync(dialogService, "Display Name", 1200); });
        provider.WaitForElement($"[data-testid='{ConfirmButtonMarker}']");
        return (provider, result);
    }

    /// <summary>
    /// Selects the keep radio. MudRadio's input commits on click rather than change, so a click on the keep
    /// input is what selecting it produces.
    /// </summary>
    private static async Task ChooseKeepAsync(IRenderedComponent<MudDialogProvider> provider)
    {
        var radios = provider.FindAll("input[type='radio']");
        Assert.That(radios, Has.Count.EqualTo(2), "expected exactly the recall and keep radios");
        await radios[1].ClickAsync();
    }

    #region Managed objects panel (#3293)

    private IRenderedComponent<MudDialogProvider> ShowExportRuleDialog(int managed, int handOver)
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        var summary = new ContributedValuesSummary
        {
            Holder = ContributedValuesHolder.ConnectedSystemObjects,
            TotalObjects = managed,
            ManagedObjects = managed,
            ObjectsToHandOver = handOver,
            Attributes = [new ContributedValuesAttributeSummary { AttributeId = 1, AttributeName = "mail", ValueCount = managed, ObjectCount = managed }]
        };
        provider.InvokeAsync(() => { _ = ContributedValuesChoiceDialog.ShowForSyncRuleDeleteAsync(dialogService, summary, "Directory"); });
        provider.WaitForElement($"[data-testid='{ConfirmButtonMarker}']");
        return provider;
    }

    [TestCase(0, 0, 0)]
    [TestCase(5, 5, 1)]
    [TestCase(5, 0, 1)]
    [TestCase(5, 2, 2)]
    public void ManagedObjectSentences_ByCounts_ShowsOneLinePerApplicableOutcome(int managed, int handOver, int expectedLines)
    {
        Assert.That(ContributedValuesChoiceDialog.ManagedObjectSentences(managed, handOver), Has.Count.EqualTo(expectedLines));
    }

    [Test]
    public void ContributedValuesChoiceDialog_ExportRuleManagingObjects_ShowsManagedPanelWithBothLines()
    {
        var provider = ShowExportRuleDialog(managed: 5, handOver: 2);

        Assert.That(provider.FindAll("[data-testid='jim-recall-choice-managed-line']"), Has.Count.EqualTo(2));
    }

    [Test]
    public void ContributedValuesChoiceDialog_ExportRuleManagingNothing_ShowsNoManagedPanel()
    {
        var provider = ShowExportRuleDialog(managed: 0, handOver: 0);

        Assert.That(provider.FindAll("[data-testid='jim-recall-choice-managed']"), Is.Empty);
    }

    #endregion

    #region Rule delete variant

    [Test]
    public void ContributedValuesChoiceDialog_RuleDelete_StatesImpactCountsAndAttributes()
    {
        var (provider, _) = ShowRuleDialog();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Markup, Does.Contain("This rule contributed 1,540 current attribute values across 1,200 Metaverse Objects."));
            Assert.That(provider.Markup, Does.Contain("Display Name"));
            Assert.That(provider.Markup, Does.Contain("Department"));
        }
    }

    [Test]
    public void ContributedValuesChoiceDialog_RuleDelete_DefaultsToRecall()
    {
        var (provider, _) = ShowRuleDialog();

        var radios = provider.FindAll("input[type='radio']");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(radios[0].HasAttribute("checked"), Is.True, "recall must be pre-selected");
            Assert.That(provider.FindAll($"[data-testid='{KeepWarningMarker}']"), Is.Empty,
                "the keep warning must not show while recall is selected");
        }
    }

    [Test]
    public async Task ContributedValuesChoiceDialog_RuleDelete_ChoosingKeepRevealsWarningAsync()
    {
        var (provider, _) = ShowRuleDialog();

        await ChooseKeepAsync(provider);

        var warning = provider.WaitForElement($"[data-testid='{KeepWarningMarker}']");
        Assert.That(warning.TextContent, Is.Not.Empty);
    }

    [Test]
    public void ContributedValuesChoiceDialog_RuleDelete_HasNoSaveTimingInfoAlert()
    {
        // The rule delete acts immediately; only the mapping removal is staged until the rule is saved.
        var (provider, _) = ShowRuleDialog();

        Assert.That(provider.FindAll($"[data-testid='{InfoAlertMarker}']"), Is.Empty);
    }

    [Test]
    public async Task ContributedValuesChoiceDialog_RuleDelete_ConfirmWithDefault_ReturnsRecallAsync()
    {
        var (provider, result) = ShowRuleDialog();

        await provider.Find($"[data-testid='{ConfirmButtonMarker}']").ClickAsync();

        var outcome = await result;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Cancelled, Is.False);
            Assert.That(outcome.KeepContributedValues, Is.False);
        }
    }

    [Test]
    public async Task ContributedValuesChoiceDialog_RuleDelete_ConfirmWithKeep_ReturnsKeepAsync()
    {
        var (provider, result) = ShowRuleDialog();

        await ChooseKeepAsync(provider);
        await provider.Find($"[data-testid='{ConfirmButtonMarker}']").ClickAsync();

        var outcome = await result;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Cancelled, Is.False);
            Assert.That(outcome.KeepContributedValues, Is.True);
        }
    }

    [Test]
    public async Task ContributedValuesChoiceDialog_RuleDelete_Cancel_ReturnsCancelledAsync()
    {
        var (provider, result) = ShowRuleDialog();

        await provider.Find($"[data-testid='{CancelButtonMarker}']").ClickAsync();

        var outcome = await result;
        Assert.That(outcome.Cancelled, Is.True);
    }

    [Test]
    public void ContributedValuesChoiceDialog_RuleDelete_ConfirmButtonNamesTheAction()
    {
        var (provider, _) = ShowRuleDialog();

        Assert.That(provider.Find($"[data-testid='{ConfirmButtonMarker}']").TextContent.Trim(),
            Is.EqualTo("Delete Synchronisation Rule"));
    }

    #endregion

    #region Mapping removal variant

    [Test]
    public void ContributedValuesChoiceDialog_MappingRemoval_StatesAttributeAndObjectCount()
    {
        var (provider, _) = ShowMappingDialog();

        Assert.That(provider.Find("[data-testid='jim-recall-choice-impact']").TextContent,
            Does.Contain("This Attribute Flow contributed the current values of Display Name on 1,200 Metaverse Objects."));
    }

    [Test]
    public void ContributedValuesChoiceDialog_MappingRemoval_StatesTheChoiceAppliesOnSave()
    {
        var (provider, _) = ShowMappingDialog();

        var info = provider.Find($"[data-testid='{InfoAlertMarker}']");
        Assert.That(info.TextContent, Does.Contain("Your choice takes effect when you save the Synchronisation Rule."));
    }

    [Test]
    public async Task ContributedValuesChoiceDialog_MappingRemoval_ChoosingKeepRevealsMappingWordedWarningAsync()
    {
        var (provider, _) = ShowMappingDialog();

        await ChooseKeepAsync(provider);

        var warning = provider.WaitForElement($"[data-testid='{KeepWarningMarker}']");
        Assert.That(warning.TextContent, Is.Not.Empty);
    }

    [Test]
    public void ContributedValuesChoiceDialog_MappingRemoval_ConfirmButtonNamesTheAction()
    {
        var (provider, _) = ShowMappingDialog();

        Assert.That(provider.Find($"[data-testid='{ConfirmButtonMarker}']").TextContent.Trim(),
            Is.EqualTo("Remove Attribute Mapping"));
    }

    [Test]
    public async Task ContributedValuesChoiceDialog_MappingRemoval_ConfirmWithKeep_ReturnsKeepAsync()
    {
        var (provider, result) = ShowMappingDialog();

        await ChooseKeepAsync(provider);
        await provider.Find($"[data-testid='{ConfirmButtonMarker}']").ClickAsync();

        var outcome = await result;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Cancelled, Is.False);
            Assert.That(outcome.KeepContributedValues, Is.True);
        }
    }

    #endregion

    #region Export rule variant (#2826)

    [Test]
    public void ContributedValuesChoiceDialog_ExportRuleDelete_CountsAccountsInTheConnectedSystem()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        var summary = new ContributedValuesSummary
        {
            Holder = ContributedValuesHolder.ConnectedSystemObjects,
            TotalObjects = 312,
            Attributes = [new ContributedValuesAttributeSummary { AttributeId = 7, AttributeName = "employeeType", ValueCount = 312, ObjectCount = 312 }]
        };
        provider.InvokeAsync(() => ContributedValuesChoiceDialog.ShowForSyncRuleDeleteAsync(dialogService, summary, "Corporate AD"));
        var impact = provider.WaitForElement("[data-testid='jim-recall-choice-impact']").TextContent;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(impact, Does.Contain("312 Connected System Objects in Corporate AD"));
            Assert.That(impact, Does.Contain("employeeType: 312 Connected System Objects"));
            Assert.That(impact, Does.Not.Contain("Metaverse Object"));
        }
    }

    [Test]
    public void ContributedValuesChoiceDialog_ExportMappingRemoval_SaysTheRecallClearsTheAttributeOnTheAccounts()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        provider.InvokeAsync(() => ContributedValuesChoiceDialog.ShowForMappingRemovalAsync(dialogService, "employeeType", 312, ContributedValuesHolder.ConnectedSystemObjects));
        provider.WaitForElement($"[data-testid='{ConfirmButtonMarker}']");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Find("[data-testid='jim-recall-choice-impact']").TextContent,
                Does.Contain("This Attribute Flow writes employeeType to 312 Connected System Objects."));
            Assert.That(provider.Find("[role='radiogroup']").TextContent, Does.Contain("clears employeeType on those Connected System Objects"));
            Assert.That(provider.Find($"[data-testid='{InfoAlertMarker}']").TextContent, Does.Contain("Your choice takes effect when you save"));
        }
    }

    #endregion

    #region Counted wording

    [Test]
    public void ContributedValuesChoiceDialog_RuleDelete_CountsOfOneReadInTheSingular()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        var summary = new ContributedValuesSummary
        {
            TotalObjects = 1,
            Attributes = [new ContributedValuesAttributeSummary { AttributeId = 7, AttributeName = "Pronouns", ValueCount = 1, ObjectCount = 1 }]
        };
        provider.InvokeAsync(() => ContributedValuesChoiceDialog.ShowForSyncRuleDeleteAsync(dialogService, summary));
        var impact = provider.WaitForElement("[data-testid='jim-recall-choice-impact']").TextContent;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(impact, Does.Contain("This rule contributed 1 current attribute value across 1 Metaverse Object."));
            Assert.That(impact, Does.Contain("Pronouns: 1 value on 1 Metaverse Object"));
            Assert.That(impact, Does.Not.Contain("(s)"));
        }
    }

    [Test]
    public void ContributedValuesChoiceDialog_RuleDelete_EachCountInALineTakesItsOwnForm()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        var summary = new ContributedValuesSummary
        {
            TotalObjects = 1200,
            Attributes =
            [
                new ContributedValuesAttributeSummary { AttributeId = 7, AttributeName = "Proxy Addresses", ValueCount = 3, ObjectCount = 1 },
                new ContributedValuesAttributeSummary { AttributeId = 8, AttributeName = "Department", ValueCount = 1200, ObjectCount = 1200 }
            ]
        };
        provider.InvokeAsync(() => ContributedValuesChoiceDialog.ShowForSyncRuleDeleteAsync(dialogService, summary));
        var impact = provider.WaitForElement("[data-testid='jim-recall-choice-impact']").TextContent;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(impact, Does.Contain("Proxy Addresses: 3 values on 1 Metaverse Object"));
            Assert.That(impact, Does.Contain("Department: 1,200 values on 1,200 Metaverse Objects"));
            Assert.That(impact, Does.Not.Contain("1 Metaverse Objects"));
        }
    }

    [Test]
    public void ContributedValuesChoiceDialog_MappingRemoval_OneObjectReadsInTheSingular()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        provider.InvokeAsync(() => ContributedValuesChoiceDialog.ShowForMappingRemovalAsync(dialogService, "Display Name", 1));

        Assert.That(provider.WaitForElement("[data-testid='jim-recall-choice-impact']").TextContent,
            Does.Contain("This Attribute Flow contributed the current values of Display Name on 1 Metaverse Object."));
    }

    [Test]
    public void ContributedValuesChoiceDialog_ExportRuleDelete_OneAccountReadsInTheSingular()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        var summary = new ContributedValuesSummary
        {
            Holder = ContributedValuesHolder.ConnectedSystemObjects,
            TotalObjects = 1,
            Attributes = [new ContributedValuesAttributeSummary { AttributeId = 7, AttributeName = "employeeType", ValueCount = 1, ObjectCount = 1 }]
        };
        provider.InvokeAsync(() => ContributedValuesChoiceDialog.ShowForSyncRuleDeleteAsync(dialogService, summary, "Corporate AD"));
        var impact = provider.WaitForElement("[data-testid='jim-recall-choice-impact']").TextContent;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(impact, Does.Contain("1 Connected System Object in Corporate AD"));
            Assert.That(impact, Does.Contain("employeeType: 1 Connected System Object"));
            Assert.That(impact, Does.Not.Contain("Connected System Objects"));
        }
    }

    [Test]
    public void ContributedValuesChoiceDialog_ExportMappingRemoval_OneAccountReadsInTheSingular()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        provider.InvokeAsync(() => ContributedValuesChoiceDialog.ShowForMappingRemovalAsync(dialogService, "employeeType", 1, ContributedValuesHolder.ConnectedSystemObjects));

        Assert.That(provider.WaitForElement("[data-testid='jim-recall-choice-impact']").TextContent,
            Does.Contain("This Attribute Flow writes employeeType to 1 Connected System Object."));
    }

    #endregion
}
