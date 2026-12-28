// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Models.Core;
using JIM.Models.Search;
using JIM.Web.Shared;
using MudBlazor;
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

    [Test]
    public async Task AddCriteria_WithNoGroups_HandsTheHostACriterionWithoutAGroupAsync()
    {
        (PredefinedSearchCriteriaGroup? Group, PredefinedSearchCriteria Criterion)? added = null;
        var cut = RenderEditor(p => p
            .Add(c => c.Groups, [])
            .Add(c => c.OnAddCriterion, (group, criterion) => { added = (group, criterion); return Task.FromResult(true); }));

        cut.Find("[data-testid='jim-criteria-add-first']").Click();
        var attribute = _dialogs.FindComponent<MudSelect<MetaverseAttribute>>();
        await cut.InvokeAsync(() => attribute.Instance.ValueChanged.InvokeAsync(Status));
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

        var offered = dialogs.FindComponents<MudSelectItem<MetaverseAttribute>>().Select(i => i.Instance.Value!.Name);
        Assert.That(offered, Is.EqualTo(new[] { "Company", "Department", "Status" }));
    }
}
