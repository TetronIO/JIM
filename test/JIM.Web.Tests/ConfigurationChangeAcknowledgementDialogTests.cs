// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Models.Activities;
using JIM.Models.Activities.DTOs;
using JIM.Models.Staging.DTOs;
using JIM.Web.Models;
using JIM.Web.Shared;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Covers how a configuration change preflight is turned into something an administrator can consent to. The dialog
/// carries no gating rules of its own (those belong to the shared ConsequenceConfirmationDialog it wraps); what it
/// owns is the composition, and getting that wrong means either warning about deletion that is not happening or
/// staying quiet about deletion that is.
/// </summary>
[TestFixture]
public class ConfigurationChangeAcknowledgementDialogTests : JimComponentTestContext
{
    private const string ConfirmButtonMarker = "jim-consequence-confirm";

    private IRenderedComponent<MudDialogProvider> ShowDialog(ConfigurationChangePreflight preflight,
        IReadOnlyList<ImpactCount>? counts = null)
    {
        var parameters = new DialogParameters<ConfigurationChangeAcknowledgementDialog>
        {
            { x => x.Preflight, preflight },
            { x => x.ObjectTypeLabel, "Synchronisation Rule" },
            { x => x.ObjectName, "HR Inbound" },
            { x => x.Counts, counts ?? [] }
        };

        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        provider.InvokeAsync(() => dialogService.ShowAsync<ConfigurationChangeAcknowledgementDialog>("Confirm", parameters));
        provider.WaitForElement($"[data-testid='{ConfirmButtonMarker}']");

        return provider;
    }

    [Test]
    public void AcknowledgementDialog_DestructiveChange_StatesTheConsequence()
    {
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.Destructive, Item(
            "Outbound Deprovision Action", ConfigurationChangeClass.Destructive,
            consequence: "Objects this rule deprovisions will be deleted in the Connected System.")));

        Assert.That(provider.Markup, Does.Contain("will be deleted in the Connected System"),
            "the administrator is being asked to consent to deletion, so the dialog must say so");
    }

    [Test]
    public void AcknowledgementDialog_DestructiveChangeThatRemovesRisk_DoesNotAnnounceDataLoss()
    {
        // Switching a destructive property back is still Class A, so the dialog still appears; but the framing it
        // leads with must not contradict the consequence beneath it.
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.Destructive, Item(
            "Inbound out-of-scope action", ConfigurationChangeClass.Destructive,
            consequence: "Objects that fall out of this rule's scope will stay joined to their Metaverse Objects.")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Markup, Does.Contain("decides whether objects are removed"),
                "the headline should name what the property governs, not assert a direction");
            Assert.That(provider.Markup, Does.Not.Contain("can remove data"),
                "claiming data loss over a change that prevents it is how a dialog earns reflex dismissal");
        }
    }

    [Test]
    public void AcknowledgementDialog_SyncAffectingChange_DoesNotClaimDataWillBeRemoved()
    {
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.SyncAffecting,
            Item("Enabled", ConfigurationChangeClass.SyncAffecting)));

        Assert.That(provider.Markup, Does.Not.Contain("whether objects are removed"),
            "a rule being disabled removes nothing on its own; saying otherwise trains administrators to dismiss the dialog");
    }

    [Test]
    public void AcknowledgementDialog_AnyChange_RecommendsAFullSynchronisation()
    {
        // The whole point of the interim messaging: saving is not applying.
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.SyncAffecting,
            Item("Enabled", ConfigurationChangeClass.SyncAffecting)));

        Assert.That(provider.Markup, Does.Contain("Full Synchronisation"));
    }

    [Test]
    public void AcknowledgementDialog_NamesTheObjectBeingChangedInTheAccentColour()
    {
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.SyncAffecting,
            Item("Enabled", ConfigurationChangeClass.SyncAffecting)));

        Assert.That(provider.Markup, Does.Contain("<span class=\"mud-primary-text\">HR Inbound</span>"),
            "the object's own name should stand out from the type label beside it");
    }

    [Test]
    public void AcknowledgementDialog_SeveralChanges_UsesThePluralHeading()
    {
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.SyncAffecting,
            Item("Enabled", ConfigurationChangeClass.SyncAffecting),
            Item("Direction", ConfigurationChangeClass.SyncAffecting)));

        Assert.That(provider.Markup, Does.Contain("Changes to"));
    }

    [Test]
    public void AcknowledgementDialog_AnyChange_ListsWhatIsChangingWithBothValues()
    {
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.SyncAffecting,
            Item("Enabled", ConfigurationChangeClass.SyncAffecting, oldValue: "Yes", newValue: "No")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Markup, Does.Contain("Enabled"));
            Assert.That(provider.Markup, Does.Contain("Yes"));
            Assert.That(provider.Markup, Does.Contain("No"));
        }
    }

    [Test]
    public void AcknowledgementDialog_SecretChange_ReportsItChangedWithoutAValue()
    {
        // A secret is detected by hash and never carries values; rendering an empty "to" would read as cleared.
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.SyncAffecting,
            Item("Password", ConfigurationChangeClass.SyncAffecting)));

        Assert.That(provider.Markup, Does.Contain("Changed"));
    }

    [Test]
    public void AcknowledgementDialog_ManyChanges_CountsTheOnesItDoesNotList()
    {
        var items = Enumerable.Range(1, 20)
            .Select(i => Item($"Property {i:00}", ConfigurationChangeClass.SyncAffecting))
            .ToArray();

        var provider = ShowDialog(Preflight(ConfigurationChangeClass.SyncAffecting, items));

        Assert.That(provider.Markup, Does.Contain("8 more"),
            "a wall of rows is a dialog nobody reads; the tail should be counted rather than listed");
    }

    [Test]
    public void AcknowledgementDialog_PreviewCounts_StatesHowManyObjectsTheChangeWouldAffect()
    {
        // The difference between "you are changing the Deletion Rule" and "you are changing the Deletion Rule, and
        // 4,812 Metaverse Objects become eligible for deletion when you do". Only the second can be consented to.
        var provider = ShowDialog(
            Preflight(ConfigurationChangeClass.Destructive, Item("Deletion Rule", ConfigurationChangeClass.Destructive)),
            [new ImpactCount { Label = "Would become eligible for deletion", Count = 4812 }]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Markup, Does.Contain("Would become eligible for deletion"));
            Assert.That(provider.Markup, Does.Contain("4,812"), "counts are read at a glance; thousands separators are not decoration");
        }
    }

    [Test]
    public void AcknowledgementDialog_NoPreviewCounts_LooksExactlyAsItDidBefore()
    {
        // Every surface without a preview adapter passes nothing, and must be unaffected by the counts section
        // existing at all.
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.SyncAffecting,
            Item("Enabled", ConfigurationChangeClass.SyncAffecting)));

        Assert.That(provider.Markup, Does.Not.Contain("from the preview"));
    }

    // -- when this takes effect (#2615): which variant shows is what the save will do ----------------------------------------

    private const string Effect = "[data-testid='jim-effect']";
    private const string EffectGeneral = "[data-testid='jim-effect-general']";
    private const string EffectAwaiting = "[data-testid='jim-effect-awaiting-synchronisation']";
    private const string EffectUntilThen = "[data-testid='jim-effect-until-then']";
    private const string EffectExportReview = "[data-testid='jim-effect-export-review']";
    private const string EffectFullSynchronisation = "[data-testid='jim-effect-full-synchronisation']";
    private const string EffectScopeExit = "[data-testid='jim-effect-scope-exit']";

    private static ConfigurationChangePreflight PreflightWith(ConfigurationChangeEffect effect) =>
        Preflight(ConfigurationChangeClass.SyncAffecting, Item("Enabled", ConfigurationChangeClass.SyncAffecting)).WithEffect(effect);

    private static AwaitingSynchronisationEstimate Estimate(string objectType = "user", int objectCount = 12_500, TimeSpan? duration = null) => new()
    {
        ConnectedSystemId = 3,
        ConnectedSystemName = "HR Import",
        ConnectedSystemObjectTypeId = 7,
        ObjectTypeName = objectType,
        ObjectCount = objectCount,
        EstimatedDuration = duration
    };

    [Test]
    public void AcknowledgementDialog_NoEffectStated_GivesTheGeneralReminderOnly()
    {
        // Every surface that does not state its effect (a Connected System tab, a Service Setting).
        var provider = ShowDialog(Preflight(ConfigurationChangeClass.SyncAffecting, Item("Enabled", ConfigurationChangeClass.SyncAffecting)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(EffectGeneral), Has.Count.EqualTo(1));
            Assert.That(provider.FindAll(Effect), Is.Empty);
        }
    }

    [Test]
    public void AcknowledgementDialog_ImportChangeRecordedAsAwaiting_SaysWhenItTakesEffectAndWhereToFindIt()
    {
        var provider = ShowDialog(PreflightWith(new ConfigurationChangeEffect { ObjectTypesProcessedInFull = [Estimate()] }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(Effect), Has.Count.EqualTo(1));
            Assert.That(provider.FindAll(EffectAwaiting), Has.Count.EqualTo(1));
            Assert.That(provider.FindAll(EffectUntilThen), Has.Count.EqualTo(1));
            Assert.That(provider.FindAll(EffectExportReview), Is.Empty);
            Assert.That(provider.FindAll(EffectFullSynchronisation), Is.Empty, "processing the type applies everything, so no Full Synchronisation is called for");
            Assert.That(provider.FindAll(EffectGeneral), Is.Empty, "the general reminder would contradict it");
        }
    }

    [Test]
    public void AcknowledgementDialog_SeveralObjectTypesRecorded_GivesOneParagraphEach()
    {
        var provider = ShowDialog(PreflightWith(new ConfigurationChangeEffect
        {
            ObjectTypesProcessedInFull = [Estimate("user"), Estimate("group", objectCount: 40)]
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(EffectAwaiting), Has.Count.EqualTo(2));
            Assert.That(provider.FindAll(EffectUntilThen), Has.Count.EqualTo(1), "where to find it is said once");
        }
    }

    [Test]
    public void AcknowledgementDialog_ImportChange_StatesTheCountAndTheEstimateWhereThereIsOne()
    {
        var provider = ShowDialog(PreflightWith(new ConfigurationChangeEffect
        {
            ObjectTypesProcessedInFull = [Estimate(objectCount: 12_500, duration: TimeSpan.FromMinutes(28))]
        }));

        var paragraph = provider.Find(EffectAwaiting).TextContent;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paragraph, Does.Contain("12,500"));
            Assert.That(paragraph, Does.Contain("28"));
        }
    }

    [Test]
    public void AcknowledgementDialog_ImportChangeOnASystemWithNoFullSynchronisationHistory_LeavesOutTheDuration()
    {
        var provider = ShowDialog(PreflightWith(new ConfigurationChangeEffect
        {
            ObjectTypesProcessedInFull = [Estimate(objectCount: 12_500, duration: null)]
        }));

        var paragraph = provider.Find(EffectAwaiting).TextContent;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paragraph, Does.Contain("12,500"));
            Assert.That(paragraph, Does.Not.Contain("minute"), "no speed to estimate from, so nothing is invented");
        }
    }

    [Test]
    public void AcknowledgementDialog_ExportChangeThatFlagsObjects_SaysTheNextSynchronisationOfAnySystemReviewsThem()
    {
        var provider = ShowDialog(PreflightWith(new ConfigurationChangeEffect { ExportReviewMetaverseObjectTypeName = "Person" }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(EffectExportReview), Has.Count.EqualTo(1));
            Assert.That(provider.Find(EffectExportReview).TextContent, Does.Contain("Person"));
            Assert.That(provider.FindAll(EffectAwaiting), Is.Empty);
            Assert.That(provider.FindAll(EffectUntilThen), Is.Empty, "nothing is listed as awaiting synchronisation for an export change");
            Assert.That(provider.FindAll(EffectFullSynchronisation), Is.Empty);
        }
    }

    [Test]
    public void AcknowledgementDialog_ChangeLeftForAFullSynchronisation_NamesWhatAndWhere()
    {
        var provider = ShowDialog(PreflightWith(new ConfigurationChangeEffect
        {
            FullSynchronisationSections = ["Attribute Flow"],
            FullSynchronisationConnectedSystemName = "Contoso AD"
        }));

        var paragraph = provider.Find(EffectFullSynchronisation).TextContent;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paragraph, Does.Contain("Attribute Flow"));
            Assert.That(paragraph, Does.Contain("Contoso AD"));
            Assert.That(provider.FindAll(EffectAwaiting), Is.Empty);
            Assert.That(provider.FindAll(EffectExportReview), Is.Empty);
        }
    }

    [Test]
    public void AcknowledgementDialog_ExportChangeThatFlagsObjectsAndAlsoEditsAnAttributeFlow_SaysBoth()
    {
        var provider = ShowDialog(PreflightWith(new ConfigurationChangeEffect
        {
            ExportReviewMetaverseObjectTypeName = "Person",
            FullSynchronisationSections = ["Attribute Flow"],
            FullSynchronisationConnectedSystemName = "Contoso AD"
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(EffectExportReview), Has.Count.EqualTo(1));
            Assert.That(provider.FindAll(EffectFullSynchronisation), Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void AcknowledgementDialog_ScopeExitSettingOnly_SaysItAppliesWhenAnObjectNextLeavesScopeAndAsksForNoSynchronisation()
    {
        // The export Out-of-Scope Action is read only as an object leaves the rule's scope (#2826): a Full Synchronisation
        // would apply nothing, so the dialog must neither call for one nor fall back to the reminder that does.
        var provider = ShowDialog(PreflightWith(new ConfigurationChangeEffect { ScopeExitSections = ["Outbound Out Of Scope Action"] }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(EffectScopeExit), Has.Count.EqualTo(1));
            Assert.That(provider.Find(EffectScopeExit).TextContent, Does.Contain("Outbound Out Of Scope Action"));
            Assert.That(provider.FindAll(EffectFullSynchronisation), Is.Empty);
            Assert.That(provider.FindAll(EffectGeneral), Is.Empty, "the general reminder asks for a Full Synchronisation, which applies nothing here");
        }
    }

    [Test]
    public void AcknowledgementDialog_ScopeExitSettingWithAScopeChange_SaysBoth()
    {
        var provider = ShowDialog(PreflightWith(new ConfigurationChangeEffect
        {
            ExportReviewMetaverseObjectTypeName = "Person",
            ScopeExitSections = ["Outbound Out Of Scope Action"]
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(EffectExportReview), Has.Count.EqualTo(1));
            Assert.That(provider.FindAll(EffectScopeExit), Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void AcknowledgementDialog_EffectWithNothingToState_FallsBackToTheGeneralReminder()
    {
        // Defensive: a consequential change whose effect has nothing in it must not leave the administrator with no
        // statement of when it applies at all.
        var provider = ShowDialog(PreflightWith(ConfigurationChangeEffect.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.FindAll(EffectGeneral), Has.Count.EqualTo(1));
            Assert.That(provider.FindAll(Effect), Is.Empty);
        }
    }

    private static ConfigurationChangePreflight Preflight(ConfigurationChangeClass highest,
        params ConfigurationChangePreflightItem[] items) =>
        new() { HighestClass = highest, Items = items };

    private static ConfigurationChangePreflightItem Item(string label, ConfigurationChangeClass changeClass,
        string? oldValue = null, string? newValue = null, string? consequence = null) =>
        new()
        {
            Key = label.ToLowerInvariant(),
            Label = label,
            Class = changeClass,
            OldDisplayValue = oldValue,
            NewDisplayValue = newValue,
            Consequence = consequence
        };
}
