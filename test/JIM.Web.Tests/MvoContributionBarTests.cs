// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Threading.Tasks;
using Bunit;
using JIM.Models.Core.DTOs;
using JIM.Web.Shared;
using Microsoft.AspNetCore.Components;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Covers the Inspect view's contribution bar (#399): grouping attributes by their <see cref="ValueOrigin"/>,
/// the single-origin collapse to one sentence, and the legend doubling as the accessible source filter.
/// </summary>
[TestFixture]
public class MvoContributionBarTests : JimComponentTestContext
{
    private static ValueOrigin HrOrigin => new()
    {
        Kind = ValueOriginKind.SynchronisationRule,
        ConnectedSystemId = 1,
        ConnectedSystemName = "HR",
        SyncRuleId = 10,
        SyncRuleName = "HR Import"
    };

    private static ValueOrigin AdOrigin => new()
    {
        Kind = ValueOriginKind.SynchronisationRule,
        ConnectedSystemId = 2,
        ConnectedSystemName = "AD",
        SyncRuleId = 20,
        SyncRuleName = "AD Import"
    };

    private static MetaverseAttributeOriginSummary Attribute(int id, params ValueOrigin[] origins) => new()
    {
        AttributeId = id,
        AttributeName = $"attr{id}",
        Origins = origins.ToList()
    };

    [Test]
    public void ContributionBar_SameConnectedSystemThroughTwoRules_SharesOneColourDistinctFromAnotherSystem()
    {
        // Colours follow the Connected System, deterministically: string.GetHashCode() is randomised per process,
        // so a hash-derived colour changed on every restart and could differ between web instances (#399).
        var hrSecondRule = HrOrigin with { SyncRuleId = 11, SyncRuleName = "HR Contractors Import" };
        var provenance = new MetaverseObjectProvenance
        {
            Attributes = [Attribute(1, HrOrigin), Attribute(2, hrSecondRule), Attribute(3, AdOrigin)]
        };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        var swatches = cut.FindAll(".jim-contribution-legend-swatch").Select(s => s.GetAttribute("style")).ToList();
        var labels = cut.FindAll("button[aria-pressed]").Select(b => b.TextContent).ToList();
        var hr = swatches[labels.FindIndex(l => l.Contains("HR Import"))];
        var hrContractors = swatches[labels.FindIndex(l => l.Contains("HR Contractors Import"))];
        var ad = swatches[labels.FindIndex(l => l.Contains("AD"))];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hrContractors, Is.EqualTo(hr));
            Assert.That(ad, Is.Not.EqualTo(hr));
        }
    }

    [Test]
    public void ContributionBar_FirstConnectedSystem_TakesTheInfoColourItsSystemChipWears()
    {
        // Connected System ids start at 1, and the Connected System chip's glyph wears the info colour, so the
        // first system's segment matches the chips beside it in the table rather than a colour of its own.
        var first = HrOrigin with { ConnectedSystemId = 1 };
        var second = AdOrigin with { ConnectedSystemId = 2 };
        var provenance = new MetaverseObjectProvenance { Attributes = [Attribute(1, first), Attribute(2, second)] };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        var swatches = cut.FindAll(".jim-contribution-legend-swatch").Select(s => s.GetAttribute("style")).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(swatches[0], Does.Contain("var(--mud-palette-info)"));
            Assert.That(swatches[1], Does.Contain("var(--mud-palette-success)"));
        }
    }

    [Test]
    public void ContributionBar_GeneratedValue_TakesThePrimaryColourAndItsOwnLegendEntry()
    {
        var generated = new ValueOrigin { Kind = ValueOriginKind.GeneratedValue, ConnectedSystemId = 1, ConnectedSystemName = "HR", SyncRuleId = 10, SyncRuleName = "HR Import" };
        var provenance = new MetaverseObjectProvenance { Attributes = [Attribute(1, generated), Attribute(2, AdOrigin)] };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("var(--mud-palette-primary)"));
            Assert.That(cut.FindAll(".jim-contribution-legend-label").Select(l => l.TextContent), Does.Contain("HR · Generated Value"));
        }
    }

    [Test]
    public void ContributionBar_GeneratedValueTiedWithAnotherSystem_SitsNextToItsOwnConnectedSystem()
    {
        // Equal counts would otherwise fall in whatever order the attributes arrived, putting AD between HR and
        // HR's own Generated Value.
        var generated = HrOrigin with { Kind = ValueOriginKind.GeneratedValue };
        var provenance = new MetaverseObjectProvenance
        {
            Attributes = [Attribute(1, AdOrigin), Attribute(2, HrOrigin), Attribute(3, HrOrigin), Attribute(4, generated)]
        };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        Assert.That(cut.FindAll(".jim-contribution-legend-label").Select(l => l.TextContent),
            Is.EqualTo(new[] { "HR", "HR · Generated Value", "AD" }));
    }

    [Test]
    public void ContributionBar_AllAttributesFromOneSource_CollapsesToOneSentence()
    {
        var provenance = new MetaverseObjectProvenance
        {
            Attributes = [Attribute(1, HrOrigin), Attribute(2, HrOrigin), Attribute(3, HrOrigin)]
        };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("Where this User gets its values"));
            Assert.That(cut.Markup, Does.Contain("3 attributes"));
            Assert.That(cut.Find(".jim-contribution-single").TextContent.Trim(), Does.StartWith("All 3 values from"));
            Assert.That(cut.FindAll(".jim-contribution-bar"), Is.Empty, "one source needs no bar");
            Assert.That(cut.FindAll(".jim-contribution-legend-item"), Is.Empty, "one source needs no legend to filter by");
        }
    }

    [TestCase(ValueOriginKind.SynchronisationRule)]
    [TestCase(ValueOriginKind.GeneratedValue)]
    public void ContributionBar_SingleSourceThroughARule_LinksToTheConnectedSystemAndTheRule(ValueOriginKind kind)
    {
        var provenance = new MetaverseObjectProvenance { Attributes = [Attribute(1, HrOrigin with { Kind = kind })] };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        var sentence = cut.Find(".jim-contribution-single");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sentence.QuerySelector("a[href='/admin/connected-systems/1']")?.TextContent, Does.Contain("HR"));
            Assert.That(sentence.QuerySelector("a[href='/admin/sync-rules/10']")?.TextContent, Does.Contain("HR Import"));
            Assert.That(sentence.TextContent.Contains(ValueOriginGrouping.GeneratedValueLabel), Is.EqualTo(kind == ValueOriginKind.GeneratedValue));
        }
    }

    [Test]
    public void ContributionBar_SingleSourceWhoseRuleWasDeleted_LinksOnlyToTheConnectedSystem()
    {
        var origin = HrOrigin with { SyncRuleId = null, SyncRuleName = null, SyncRuleDeleted = true };
        var provenance = new MetaverseObjectProvenance { Attributes = [Attribute(1, origin)] };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        Assert.That(cut.FindAll(".jim-contribution-single a").Select(a => a.GetAttribute("href")),
            Is.EqualTo(new[] { "/admin/connected-systems/1" }));
    }

    [Test]
    public void ContributionBar_SingleSourceThatIsNotAConnectedSystem_NamesItWithoutALink()
    {
        var provenance = new MetaverseObjectProvenance
        {
            Attributes = [Attribute(1, new ValueOrigin { Kind = ValueOriginKind.System })]
        };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Find(".jim-contribution-single").TextContent, Does.Contain(ValueOriginGrouping.SystemLabel));
            Assert.That(cut.FindAll(".jim-contribution-single a"), Is.Empty);
        }
    }

    /// <summary>
    /// #2472: the token is one source, as a Connected System is, whichever claim each value came from; JIM itself is
    /// another. Neither reads as "not recorded", and each takes its own colour.
    /// </summary>
    [Test]
    public void ContributionBar_SignInClaimsAndSystemValues_FormOneSignInGroupAndOneSystemGroup()
    {
        var provenance = new MetaverseObjectProvenance
        {
            Attributes =
            [
                Attribute(1, new ValueOrigin { Kind = ValueOriginKind.SignInClaim, ClaimType = "name" }),
                Attribute(2, new ValueOrigin { Kind = ValueOriginKind.SignInClaim, ClaimType = "given_name" }),
                Attribute(3, new ValueOrigin { Kind = ValueOriginKind.SignInClaim, ClaimType = "family_name" }),
                Attribute(4, new ValueOrigin { Kind = ValueOriginKind.System })
            ]
        };

        var groups = ValueOriginGrouping.BuildGroups(provenance.Attributes);
        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(groups, Has.Count.EqualTo(2));
            Assert.That(groups[0].Count, Is.EqualTo(3), "every claim is the one sign-in source");
            Assert.That(groups.Select(g => g.Group.Kind), Is.EquivalentTo(new ValueOriginKind?[] { ValueOriginKind.SignInClaim, ValueOriginKind.System }));
            Assert.That(groups.Select(g => ValueOriginGrouping.ColourTokenFor(g.Group)).Distinct().Count(), Is.EqualTo(2));
            Assert.That(cut.Markup, Does.Not.Contain("Source not recorded"));
            Assert.That(cut.FindAll(".jim-contribution-legend-item"), Has.Count.EqualTo(2));
        }
    }

    [Test]
    public void ContributionBar_SeveralSources_RendersASegmentAndLegendItemPerGroupWithCounts()
    {
        var provenance = new MetaverseObjectProvenance
        {
            Attributes =
            [
                Attribute(1, HrOrigin), Attribute(2, HrOrigin),
                Attribute(3, AdOrigin),
                Attribute(4, ValueOrigin.NotRecorded)
            ]
        };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        var legendItems = cut.FindAll(".jim-contribution-legend-item");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.FindAll(".jim-contribution-bar-segment"), Has.Count.EqualTo(3));
            Assert.That(legendItems, Has.Count.EqualTo(3));
            // Each system contributes through exactly one rule here, so the compact legend label names only the
            // Connected System; ContributionBar_SameSystemThroughTwoRules below covers the disambiguating case.
            Assert.That(legendItems.Select(i => i.TextContent), Has.Some.Contains("HR"));
            Assert.That(legendItems.Select(i => i.TextContent), Has.Some.Contains("AD"));
            Assert.That(cut.Markup, Does.Not.Contain("HR Import"));
            Assert.That(cut.Markup, Does.Contain("Source not recorded"));
            // The HR group (2 attributes) sorts first: BuildGroups orders by count descending.
            Assert.That(legendItems[0].TextContent, Does.Contain("2"));
        }
    }

    [Test]
    public void ContributionBar_SameSystemThroughTwoRules_NamesTheRuleInBothLegendItems()
    {
        var secondHrRule = HrOrigin with { SyncRuleId = 11, SyncRuleName = "HR Contractors Import" };
        var provenance = new MetaverseObjectProvenance
        {
            Attributes = [Attribute(1, HrOrigin), Attribute(2, secondHrRule)]
        };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("HR · HR Import"));
            Assert.That(cut.Markup, Does.Contain("HR · HR Contractors Import"));
        }
    }

    [Test]
    public void ContributionBar_AttributeWithSeveralOrigins_FormsItsOwnSegment()
    {
        var provenance = new MetaverseObjectProvenance
        {
            Attributes =
            [
                Attribute(1, HrOrigin),
                Attribute(2, HrOrigin, AdOrigin) // several origins on one attribute
            ]
        };

        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User"));

        Assert.That(cut.Markup, Does.Contain("Several sources"));
    }

    [Test]
    public async Task ContributionBar_LegendItemClicked_RaisesOnFilterChangedWithTheGroupKeyAsync()
    {
        var provenance = new MetaverseObjectProvenance
        {
            Attributes = [Attribute(1, HrOrigin), Attribute(2, AdOrigin)]
        };

        string? raised = "not called";
        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User")
            .Add(c => c.OnFilterChanged, EventCallback.Factory.Create<string?>(this, key => raised = key)));

        await cut.FindAll(".jim-contribution-legend-item")[0].ClickAsync();

        Assert.That(raised, Is.EqualTo(ValueOriginGrouping.KeyFor(Attribute(1, HrOrigin))));
    }

    [Test]
    public async Task ContributionBar_ActiveFilterClickedAgain_RaisesNullToClearItAsync()
    {
        var provenance = new MetaverseObjectProvenance
        {
            Attributes = [Attribute(1, HrOrigin), Attribute(2, AdOrigin)]
        };
        var activeKey = ValueOriginGrouping.KeyFor(Attribute(1, HrOrigin));

        string? raised = "not called";
        var cut = Render<MvoContributionBar>(p => p
            .Add(c => c.Provenance, provenance)
            .Add(c => c.ObjectTypeName, "User")
            .Add(c => c.ActiveFilterKey, activeKey)
            .Add(c => c.OnFilterChanged, EventCallback.Factory.Create<string?>(this, key => raised = key)));

        var pressedItem = cut.FindAll(".jim-contribution-legend-item")
            .First(e => e.GetAttribute("aria-pressed") == "true");
        await pressedItem.ClickAsync();

        Assert.That(raised, Is.Null);
    }
}
