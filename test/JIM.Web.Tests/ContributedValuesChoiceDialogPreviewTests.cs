// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Bunit;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Preview;
using JIM.Web.Models;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The deletion impact preview slot in the Delete Synchronisation Rule dialog (#3282). What matters: the slot speaks for the
/// option chosen now (a preview of the other option reads as not previewed, and follows the radio), it offers to preview that
/// option, and it hands the choice back with each request so the host previews what the administrator was looking at.
/// </summary>
[TestFixture]
public class ContributedValuesChoiceDialogPreviewTests : JimComponentTestContext
{
    private const string SlotMarker = "[data-testid='jim-recall-choice-preview-slot']";
    private const string StartMarker = "[data-testid='jim-recall-choice-preview-start']";
    private const string OpenMarker = "[data-testid='jim-recall-choice-preview-open']";
    private const string WaitMarker = "[data-testid='jim-recall-choice-preview-wait']";
    private const string ConfirmMarker = "[data-testid='jim-recall-choice-confirm']";

    private static readonly System.DateTime Started = new(2026, 12, 17, 9, 0, 0, System.DateTimeKind.Utc);

    private static ContributedValuesSummary Summary() => new()
    {
        TotalObjects = 3,
        Attributes = [new ContributedValuesAttributeSummary { AttributeId = 1, AttributeName = "Department", ValueCount = 3, ObjectCount = 3 }]
    };

    private (IRenderedComponent<MudDialogProvider> Provider, Task<ContributedValuesChoiceResult> Result) Show(SyncRuleDeletionPreviewState state)
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        Task<ContributedValuesChoiceResult> result = null!;
        provider.InvokeAsync(() => { result = ContributedValuesChoiceDialog.ShowForSyncRuleDeletionAsync(dialogService, Summary(), state); });
        provider.WaitForElement(ConfirmMarker);
        return (provider, result);
    }

    private static async Task ChooseKeepAsync(IRenderedComponent<MudDialogProvider> provider) =>
        await provider.FindAll("input[type='radio']")[1].ClickAsync();

    [Test]
    public void Slot_NotPreviewed_OffersAPreview()
    {
        var (provider, _) = Show(SyncRuleDeletionPreviewState.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(SlotMarker), Has.Count.EqualTo(1));
            Assert.That(provider.FindAll(StartMarker), Has.Count.EqualTo(1));
            Assert.That(provider.FindAll(OpenMarker), Is.Empty);
        }
    }

    [Test]
    public async Task Slot_PreviewOfTheOtherOption_IsNotPreviewedForTheOptionChosenAndFollowsTheRadioAsync()
    {
        // A finished Recall preview, with recall the dialog's default.
        var (provider, _) = Show(FinishedPreviewOf(keep: false));
        Assert.That(provider.FindAll(OpenMarker), Has.Count.EqualTo(1), "the preview is of the option chosen");

        await ChooseKeepAsync(provider);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(OpenMarker), Is.Empty, "a Recall preview does not describe a Keep deletion");
            Assert.That(provider.FindAll(StartMarker), Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task Preview_RequestedAfterChoosingKeep_HandsBackKeepAsync()
    {
        var (provider, result) = Show(SyncRuleDeletionPreviewState.None);
        await ChooseKeepAsync(provider);

        await provider.Find(StartMarker).ClickAsync();

        Assert.That(await result, Is.EqualTo(new ContributedValuesChoiceResult(ContributedValuesChoiceAction.PreviewRequested, KeepContributedValues: true)));
    }

    [Test]
    public async Task Preview_RequestedWithTheDefault_HandsBackRecallAsync()
    {
        var (provider, result) = Show(SyncRuleDeletionPreviewState.None);

        await provider.Find(StartMarker).ClickAsync();

        Assert.That(await result, Is.EqualTo(new ContributedValuesChoiceResult(ContributedValuesChoiceAction.PreviewRequested, KeepContributedValues: false)));
    }

    [Test]
    public async Task OpenFullPreview_AskedFor_SendsTheAdministratorToThePreviewAsync()
    {
        var (provider, result) = Show(FinishedPreviewOf(keep: false));

        await provider.Find(OpenMarker).ClickAsync();

        Assert.That((await result).Action, Is.EqualTo(ContributedValuesChoiceAction.ShowPreview));
    }

    [Test]
    public async Task WaitForPreview_PreviewRunning_SendsTheAdministratorToThePreviewAsync()
    {
        var (provider, result) = Show(PreviewOf(keep: false, ActivityStatus.InProgress, ConfigurationChangePreviewStageStatus.InProgress));
        Assert.That(provider.FindAll(StartMarker), Is.Empty, "a second run beside the first would cost a full evaluation");

        await provider.Find(WaitMarker).ClickAsync();

        Assert.That((await result).Action, Is.EqualTo(ContributedValuesChoiceAction.ShowPreview));
    }

    [Test]
    public async Task Confirm_AfterChoosingKeep_HandsBackConfirmedWithKeepAsync()
    {
        var (provider, result) = Show(FinishedPreviewOf(keep: true));
        await ChooseKeepAsync(provider);

        await provider.Find(ConfirmMarker).ClickAsync();

        Assert.That(await result, Is.EqualTo(new ContributedValuesChoiceResult(ContributedValuesChoiceAction.Confirmed, KeepContributedValues: true)));
    }

    [Test]
    public void Slot_HostPassesNoPreviewState_ShowsNoSlot()
    {
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        provider.InvokeAsync(() => { _ = ContributedValuesChoiceDialog.ShowForSyncRuleDeleteAsync(dialogService, Summary()); });
        provider.WaitForElement(ConfirmMarker);

        Assert.That(provider.FindAll(SlotMarker), Is.Empty, "the Attribute Flow removal variant and the plain overload have no preview to show");
    }

    private static SyncRuleDeletionPreviewState FinishedPreviewOf(bool keep) =>
        PreviewOf(keep, ActivityStatus.Complete, ConfigurationChangePreviewStageStatus.Complete);

    private static SyncRuleDeletionPreviewState PreviewOf(bool keep, ActivityStatus activityStatus, ConfigurationChangePreviewStageStatus stageStatus)
    {
        var activityId = System.Guid.CreateVersion7();
        var preview = new ConfigurationChangePreview
        {
            ActivityId = activityId,
            Activity = new Activity { Id = activityId, Created = Started, Status = activityStatus, TargetType = ActivityTargetType.SynchronisationRule },
            Surface = ConfigurationChangePreviewSurface.SynchronisationRuleDeletion,
            ProposedConfigurationSnapshot = JsonSerializer.Serialize(new SyncRuleDeletionProposal(keep)),
            ValidationStatus = ConfigurationChangePreviewStageStatus.Complete,
            ImpactCountsStatus = stageStatus,
            SummaryStatus = stageStatus,
            DeltasStatus = stageStatus,
            ImpactCounts = JsonSerializer.Serialize(new List<PreviewImpactCount>())
        };
        return SyncRuleDeletionPreviewState.From(preview, new ConfigurationChangePreviewStaleness(null, null));
    }
}
