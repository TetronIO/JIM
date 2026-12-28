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
/// The columns and default sort editor the Predefined Search create page and edit dialog share (#3401, #3402): what it
/// offers, reordering by keyboard and by drag, and what removing the sorted column does.
/// </summary>
[TestFixture]
public class PredefinedSearchColumnsEditorTests : JimComponentTestContext
{
    private static readonly MetaverseAttribute DisplayName = Attribute(1, Constants.BuiltInAttributes.DisplayName);
    private static readonly MetaverseAttribute Company = Attribute(2, "Company");
    private static readonly MetaverseAttribute EndDate = Attribute(3, "Employee End Date", AttributeDataType.DateTime);
    private static readonly MetaverseAttribute Photo = Attribute(4, "Photo", AttributeDataType.Binary);

    private static MetaverseAttribute Attribute(int id, string name, AttributeDataType type = AttributeDataType.Text) =>
        new() { Id = id, Name = name, Type = type };

    private static PredefinedSearchColumns Columns() => PredefinedSearchColumns.From(new PredefinedSearch
    {
        DefaultSortAttributeId = EndDate.Id,
        Attributes = new[] { DisplayName, EndDate }.Select((a, i) => new PredefinedSearchAttribute { MetaverseAttribute = a, Position = i }).ToList()
    }, [DisplayName, Company, EndDate, Photo]);

    private IRenderedComponent<PredefinedSearchColumnsEditor> RenderEditor(PredefinedSearchColumns columns, Action? onChanged = null)
    {
        Render<MudPopoverProvider>();
        return Render<PredefinedSearchColumnsEditor>(p => p
            .Add(c => c.Model, columns)
            .Add(c => c.OnChanged, () => onChanged?.Invoke()));
    }

    [Test]
    public void DefaultSort_NoColumnsYet_IsNotOffered()
    {
        var cut = RenderEditor(PredefinedSearchColumns.ForNew([Company, EndDate]));

        Assert.That(cut.FindComponents<MudSelect<PredefinedSearchSort>>(), Is.Empty);
    }

    [Test]
    public void AddAColumn_OffersTheTypesAttributesThatAreNotColumnsNorBinary()
    {
        var cut = RenderEditor(Columns());

        var offered = cut.FindComponents<MudSelectItem<MetaverseAttribute>>().Select(i => i.Instance.Value!.Name);

        Assert.That(offered, Is.EqualTo(new[] { "Company" }));
    }

    [Test]
    public async Task AddAColumn_Chosen_AppendsItAndReportsTheChangeAsync()
    {
        var changes = 0;
        var columns = Columns();
        var cut = RenderEditor(columns, () => changes++);

        await cut.InvokeAsync(() => cut.FindComponent<MudSelect<MetaverseAttribute>>().Instance.ValueChanged.InvokeAsync(Company));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columns.ColumnIds, Is.EqualTo(new[] { DisplayName.Id, EndDate.Id, Company.Id }));
            Assert.That(changes, Is.EqualTo(1));
        }
    }

    [Test]
    public void Remove_TheSortedColumn_ShowsTheSortItFallsBackTo()
    {
        var columns = Columns();
        var cut = RenderEditor(columns);

        cut.Find($"[data-testid='jim-column-remove-{EndDate.Id}']").Click();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columns.ColumnIds, Is.EqualTo(new[] { DisplayName.Id }));
            Assert.That(cut.FindComponent<MudSelect<PredefinedSearchSort>>().Instance.GetState(x => x.Value), Is.EqualTo(new PredefinedSearchSort(DisplayName.Id, null)));
        }
    }

    [TestCase("up", 3)]
    [TestCase("down", 1)]
    public void MoveButton_Clicked_MovesTheColumnByKeyboard(string direction, int attributeId)
    {
        var columns = Columns();
        var cut = RenderEditor(columns);

        cut.Find($"[data-testid='jim-column-{direction}-{attributeId}']").Click();

        Assert.That(columns.ColumnIds, Is.EqualTo(new[] { EndDate.Id, DisplayName.Id }));
    }

    [Test]
    public async Task Drag_DroppedAtTheTop_MovesTheColumnThereAsync()
    {
        var columns = Columns();
        var cut = RenderEditor(columns);
        var container = cut.FindComponent<MudDropContainer<MetaverseAttribute>>();

        await cut.InvokeAsync(() => container.Instance.ItemDropped.InvokeAsync(new MudItemDropInfo<MetaverseAttribute>(EndDate, "columns", 0)));

        Assert.That(columns.ColumnIds, Is.EqualTo(new[] { EndDate.Id, DisplayName.Id }));
    }
}
