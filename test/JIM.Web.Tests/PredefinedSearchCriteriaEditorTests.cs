// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Models.Core;
using JIM.Models.Search;
using JIM.Web.Models;
using JIM.Web.Shared;
using MudBlazor;
using MudBlazor.Extensions;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The criteria editor the Predefined Search create and detail pages share (#3401): adding a criterion with no group yet,
/// and what a built-in search refuses.
/// </summary>
[TestFixture]
public class PredefinedSearchCriteriaEditorTests : JimComponentTestContext
{
    private static readonly MetaverseAttribute Status = new() { Id = 9, Name = "Status", Type = AttributeDataType.Text };

    private IRenderedComponent<MudDialogProvider> _dialogs = null!;

    private static PredefinedSearchCriteriaGroup Group() => new()
    {
        Id = 1,
        Type = SearchGroupType.All,
        Criteria = [new PredefinedSearchCriteria { Id = 2, MetaverseAttribute = Status, MetaverseAttributeId = Status.Id, ComparisonType = SearchComparisonType.Equals, StringValue = "Active" }]
    };

    private IRenderedComponent<PredefinedSearchCriteriaEditor> RenderEditor(Action<ComponentParameterCollectionBuilder<PredefinedSearchCriteriaEditor>> parameters)
    {
        Render<MudPopoverProvider>();
        _dialogs = Render<MudDialogProvider>();
        return Render<PredefinedSearchCriteriaEditor>(p =>
        {
            p.Add(c => c.Attributes, new[] { Status });
            parameters(p);
        });
    }

    private MudSelect<PredefinedSearchCriterionSubject> FilterBy() => _dialogs.FindComponent<MudSelect<PredefinedSearchCriterionSubject>>().Instance;

    private Task SelectFilterByAsync(IRenderedComponent<PredefinedSearchCriteriaEditor> cut, PredefinedSearchCriterionSubject subject) =>
        cut.InvokeAsync(() => FilterBy().ValueChanged.InvokeAsync(subject));

    [Test]
    public void EditCriteria_OnAnObjectDate_OpensWithItSelectedAndSavesItUnchanged()
    {
        PredefinedSearchCriteria? saved = null;
        var existing = new PredefinedSearchCriteria
        {
            Id = 2,
            ObjectProperty = MetaverseObjectProperty.LastUpdated,
            ComparisonType = SearchComparisonType.LessThan,
            ValueMode = DateCriteriaValueMode.Relative,
            RelativeCount = 90,
            RelativeUnit = RelativeDateUnit.Days,
            RelativeDirection = RelativeDateDirection.Ago
        };
        var cut = RenderEditor(p => p
            .Add(c => c.Groups, [new PredefinedSearchCriteriaGroup { Id = 1, Criteria = [existing] }])
            .Add(c => c.OnUpdateCriterion, (_, edited) => { saved = edited; return Task.FromResult(true); }));

        cut.Find("button[aria-label='edit criteria']").Click();
        var selected = FilterBy().GetState(x => x.Value);
        _dialogs.Find("[data-testid='jim-criteria-save']").Click();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Is.EqualTo(PredefinedSearchCriterionSubject.Updated));
            Assert.That(saved, Is.Not.Null);
            Assert.That(saved!.ObjectProperty, Is.EqualTo(MetaverseObjectProperty.LastUpdated));
            Assert.That(saved!.MetaverseAttributeId, Is.Null);
            Assert.That(saved!.ComparisonType, Is.EqualTo(SearchComparisonType.LessThan));
            Assert.That(saved!.RelativeCount, Is.EqualTo(90));
        }
    }

    [Test]
    public async Task FilterBy_SwitchedFromAnAttributeToAnObjectDate_ClearsTheComparisonAndSavesNoAttributeAsync()
    {
        PredefinedSearchCriteria? saved = null;
        var cut = RenderEditor(p => p
            .Add(c => c.Groups, [Group()])
            .Add(c => c.OnUpdateCriterion, (_, edited) => { saved = edited; return Task.FromResult(true); }));

        cut.Find("button[aria-label='edit criteria']").Click();
        await SelectFilterByAsync(cut, PredefinedSearchCriterionSubject.Created);
        var comparisonAfterSwitch = _dialogs.FindComponent<MudSelect<SearchComparisonType?>>().Instance;
        var clearedComparison = comparisonAfterSwitch.GetState(x => x.Value);
        await cut.InvokeAsync(() => comparisonAfterSwitch.ValueChanged.InvokeAsync(SearchComparisonType.HasValue));
        _dialogs.Find("[data-testid='jim-criteria-save']").Click();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clearedComparison, Is.Null);
            Assert.That(saved, Is.Not.Null);
            Assert.That(saved!.ObjectProperty, Is.EqualTo(MetaverseObjectProperty.Created));
            Assert.That(saved!.MetaverseAttributeId, Is.Null);
            Assert.That(saved!.MetaverseAttribute, Is.Null);
            Assert.That(saved!.StringValue, Is.Null);
        }
    }

    [Test]
    public async Task FilterBy_AnAttributeNamedCreated_IsSavedAsThatAttributeAsync()
    {
        var ownCreated = new MetaverseAttribute { Id = 12, Name = "Created", Type = AttributeDataType.Text };
        PredefinedSearchCriteria? added = null;
        Render<MudPopoverProvider>();
        _dialogs = Render<MudDialogProvider>();
        var cut = Render<PredefinedSearchCriteriaEditor>(p => p
            .Add(c => c.Groups, [])
            .Add(c => c.Attributes, new[] { ownCreated })
            .Add(c => c.OnAddCriterion, (_, criterion) => { added = criterion; return Task.FromResult(true); }));

        cut.Find("[data-testid='jim-criteria-add-first']").Click();
        var offered = _dialogs.FindComponents<MudSelectItem<PredefinedSearchCriterionSubject>>()
            .Select(i => i.Instance.Value!)
            .Single(s => s.Attribute != null);
        await SelectFilterByAsync(cut, offered);
        var comparison = _dialogs.FindComponent<MudSelect<SearchComparisonType?>>();
        await cut.InvokeAsync(() => comparison.Instance.ValueChanged.InvokeAsync(SearchComparisonType.HasValue));
        _dialogs.Find("[data-testid='jim-criteria-save']").Click();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(added, Is.Not.Null);
            Assert.That(added!.MetaverseAttributeId, Is.EqualTo(ownCreated.Id));
            Assert.That(added!.ObjectProperty, Is.Null);
        }
    }

    [Test]
    public async Task FilterBy_GroupHeadings_AreDrawnOnlyInTheOpenListAsync()
    {
        var popovers = Render<MudPopoverProvider>();
        _dialogs = Render<MudDialogProvider>();
        var cut = Render<PredefinedSearchCriteriaEditor>(p => p.Add(c => c.Groups, []).Add(c => c.Attributes, new[] { Status }));
        cut.Find("[data-testid='jim-criteria-add-first']").Click();

        var whileClosed = _dialogs.FindComponents<MudListSubheader>().Count;
        await cut.InvokeAsync(() => FilterBy().OpenMenu());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whileClosed, Is.Zero);
            popovers.WaitForAssertion(() => Assert.That(popovers.FindComponents<MudListSubheader>(), Has.Count.EqualTo(2)));
        }
    }

    [Test]
    public async Task AddCriteria_WithNoGroups_HandsTheHostACriterionWithoutAGroupAsync()
    {
        (PredefinedSearchCriteriaGroup? Group, PredefinedSearchCriteria Criterion)? added = null;
        var cut = RenderEditor(p => p
            .Add(c => c.Groups, [])
            .Add(c => c.OnAddCriterion, (group, criterion) => { added = (group, criterion); return Task.FromResult(true); }));

        cut.Find("[data-testid='jim-criteria-add-first']").Click();
        await SelectFilterByAsync(cut, PredefinedSearchCriterionSubject.Of(Status));
        var comparison = _dialogs.FindComponent<MudSelect<SearchComparisonType?>>();
        await cut.InvokeAsync(() => comparison.Instance.ValueChanged.InvokeAsync(SearchComparisonType.Equals));
        _dialogs.FindComponent<MudTextField<string>>().Find("input").Input("Active");
        _dialogs.Find("[data-testid='jim-criteria-save']").Click();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(added, Is.Not.Null);
            Assert.That(added!.Value.Group, Is.Null);
            Assert.That(added.Value.Criterion.MetaverseAttributeId, Is.EqualTo(Status.Id));
            Assert.That(added.Value.Criterion.StringValue, Is.EqualTo("Active"));
        }
    }

    [Test]
    public void AddCriteria_WithGroups_IsOfferedOnlyInsideThem()
    {
        var cut = RenderEditor(p => p.Add(c => c.Groups, [Group()]));

        Assert.That(cut.FindAll("[data-testid='jim-criteria-add-first']"), Is.Empty);
    }

    [Test]
    public void ReadOnly_DisablesEveryControlThatWouldChangeTheCriteria()
    {
        var cut = RenderEditor(p => p.Add(c => c.Groups, [Group()]).Add(c => c.ReadOnly, true));

        var buttons = cut.FindAll("button");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(buttons, Has.Count.GreaterThanOrEqualTo(6));
            Assert.That(buttons.Where(b => !b.HasAttribute("disabled")), Is.Empty);
        }
    }

    [Test]
    public void AddCriteriaDialog_AttributePicker_OffersTheAttributesInNameOrder()
    {
        Render<MudPopoverProvider>();
        var dialogs = Render<MudDialogProvider>();
        var cut = Render<PredefinedSearchCriteriaEditor>(p => p
            .Add(c => c.Groups, [])
            .Add(c => c.Attributes, new[] { Status, new MetaverseAttribute { Id = 10, Name = "Department" }, new MetaverseAttribute { Id = 11, Name = "Company" } }));

        cut.Find("[data-testid='jim-criteria-add-first']").Click();

        var offered = dialogs.FindComponents<MudSelectItem<PredefinedSearchCriterionSubject>>()
            .Select(i => i.Instance.Value!)
            .Where(s => s.Attribute != null)
            .Select(s => s.Name);
        Assert.That(offered, Is.EqualTo(new[] { "Company", "Department", "Status" }));
    }
}
