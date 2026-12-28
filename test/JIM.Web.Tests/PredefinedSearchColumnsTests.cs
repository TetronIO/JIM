// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Search;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// The columns and default sort a Predefined Search is being given (#3401, #3402): what can be sorted by, what the sort
/// falls back to when its column is removed, and what an edit writes.
/// </summary>
[TestFixture]
public class PredefinedSearchColumnsTests
{
    private static readonly MetaverseAttribute DisplayName = Attribute(1, Constants.BuiltInAttributes.DisplayName);
    private static readonly MetaverseAttribute JobTitle = Attribute(2, "Job Title");
    private static readonly MetaverseAttribute EndDate = Attribute(3, "Employee End Date", AttributeDataType.DateTime);
    private static readonly MetaverseAttribute Emails = Attribute(4, "Emails", plurality: AttributePlurality.MultiValued);
    private static readonly MetaverseAttribute Manager = Attribute(5, "Manager", AttributeDataType.Reference);
    private static readonly MetaverseAttribute Photo = Attribute(6, "Photo", AttributeDataType.Binary);

    private static readonly MetaverseAttribute[] TypeAttributes = [DisplayName, JobTitle, EndDate, Emails, Manager, Photo];

    private static MetaverseAttribute Attribute(int id, string name, AttributeDataType type = AttributeDataType.Text,
        AttributePlurality plurality = AttributePlurality.SingleValued) =>
        new() { Id = id, Name = name, Type = type, AttributePlurality = plurality };

    private static PredefinedSearch Search(int? sortAttributeId, params MetaverseAttribute[] columns) => new()
    {
        DefaultSortAttributeId = sortAttributeId,
        Attributes = columns.Select((a, i) => new PredefinedSearchAttribute { MetaverseAttribute = a, Position = i }).ToList()
    };

    [Test]
    public void ForNew_TypeWithDisplayName_StartsWithItAsTheOnlyColumnAndTheSort()
    {
        var columns = PredefinedSearchColumns.ForNew(TypeAttributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columns.ColumnIds, Is.EqualTo(new[] { DisplayName.Id }));
            Assert.That(columns.Sort, Is.EqualTo(new PredefinedSearchSort(DisplayName.Id, null)));
        }
    }

    [Test]
    public void Add_FirstSortableColumnWhereThereIsNoDisplayName_BecomesTheSort()
    {
        var columns = PredefinedSearchColumns.ForNew([JobTitle, EndDate]);

        columns.Add(EndDate);

        Assert.That(columns.Sort, Is.EqualTo(new PredefinedSearchSort(EndDate.Id, null)));
    }

    [Test]
    public void AvailableToAdd_LeavesOutColumnsAndBinaryAttributes()
    {
        var columns = PredefinedSearchColumns.ForNew(TypeAttributes);

        Assert.That(columns.AvailableToAdd.Select(a => a.Name), Is.EqualTo(new[] { "Emails", "Employee End Date", "Job Title", "Manager" }));
    }

    [Test]
    public void SortOptions_OffersOnlySortableColumnsThenTheObjectDates()
    {
        var columns = PredefinedSearchColumns.From(Search(null, DisplayName, Emails, Manager, EndDate), TypeAttributes);

        Assert.That(columns.SortOptions, Is.EqualTo(new[]
        {
            new PredefinedSearchSort(DisplayName.Id, null),
            new PredefinedSearchSort(EndDate.Id, null),
            PredefinedSearchSort.Created,
            PredefinedSearchSort.Updated
        }));
    }

    [Test]
    public void Remove_SortColumnWithDisplayNameRemaining_SortsByDisplayName()
    {
        var columns = PredefinedSearchColumns.From(Search(EndDate.Id, JobTitle, DisplayName, EndDate), TypeAttributes);

        columns.Remove(EndDate);

        Assert.That(columns.Sort, Is.EqualTo(new PredefinedSearchSort(DisplayName.Id, null)));
    }

    [Test]
    public void Remove_SortColumnSortedDescending_SortsByTheNextColumnAscending()
    {
        var columns = PredefinedSearchColumns.From(Search(EndDate.Id, DisplayName, EndDate), TypeAttributes);
        columns.Descending = true;

        columns.Remove(EndDate);

        Assert.That(columns.Descending, Is.False);
    }

    [Test]
    public void Remove_ColumnNotSortedBy_KeepsTheSortAndDirection()
    {
        var columns = PredefinedSearchColumns.From(Search(EndDate.Id, DisplayName, EndDate), TypeAttributes);
        columns.Descending = true;

        columns.Remove(DisplayName);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columns.Sort, Is.EqualTo(new PredefinedSearchSort(EndDate.Id, null)));
            Assert.That(columns.Descending, Is.True);
        }
    }

    [Test]
    public void Remove_SortColumnWithoutDisplayName_SortsByTheFirstSortableColumn()
    {
        var columns = PredefinedSearchColumns.From(Search(EndDate.Id, Emails, JobTitle, EndDate), TypeAttributes);

        columns.Remove(EndDate);

        Assert.That(columns.Sort, Is.EqualTo(new PredefinedSearchSort(JobTitle.Id, null)));
    }

    [Test]
    public void Remove_LastSortableColumn_SortsByCreated()
    {
        var columns = PredefinedSearchColumns.From(Search(EndDate.Id, Emails, EndDate), TypeAttributes);

        columns.Remove(EndDate);

        Assert.That(columns.Sort, Is.EqualTo(PredefinedSearchSort.Created));
    }

    [Test]
    public void Remove_DisplayNameOfASearchWithNoStoredSort_MovesTheSortOffIt()
    {
        var columns = PredefinedSearchColumns.From(Search(null, DisplayName, JobTitle), TypeAttributes);

        columns.Remove(DisplayName);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columns.Sort, Is.EqualTo(new PredefinedSearchSort(JobTitle.Id, null)));
            Assert.That(columns.SortChanged, Is.True);
        }
    }

    [Test]
    public void From_NoStoredSortAndNoDisplayNameColumn_OffersTheImplicitOrder()
    {
        var columns = PredefinedSearchColumns.From(Search(null, JobTitle), TypeAttributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columns.Sort, Is.EqualTo(PredefinedSearchSort.None));
            Assert.That(columns.SortOptions, Does.Contain(PredefinedSearchSort.None));
        }
    }

    [Test]
    public void Move_Column_ChangesTheOrderAndReportsTheColumnsChanged()
    {
        var columns = PredefinedSearchColumns.From(Search(null, DisplayName, JobTitle, EndDate), TypeAttributes);

        columns.Move(EndDate, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(columns.ColumnIds, Is.EqualTo(new[] { EndDate.Id, DisplayName.Id, JobTitle.Id }));
            Assert.That(columns.ColumnsChanged, Is.True);
            Assert.That(columns.SortChanged, Is.False);
        }
    }

    [Test]
    public void ApplySortTo_UnchangedSort_LeavesTheStoredValuesAlone()
    {
        var columns = PredefinedSearchColumns.From(Search(null, DisplayName), TypeAttributes);
        var stored = new PredefinedSearch();

        columns.ApplySortTo(stored);

        Assert.That(stored.DefaultSortAttributeId, Is.Null);
    }

    [Test]
    public void ApplySortTo_ChangedSort_WritesOneKindAndTheDirection()
    {
        var columns = PredefinedSearchColumns.From(Search(EndDate.Id, DisplayName, EndDate), TypeAttributes);
        columns.SetSort(PredefinedSearchSort.Created);
        columns.Descending = true;
        var stored = new PredefinedSearch { DefaultSortAttributeId = EndDate.Id, DefaultSortAttribute = EndDate };

        columns.ApplySortTo(stored);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored.DefaultSortAttributeId, Is.Null);
            Assert.That(stored.DefaultSortAttribute, Is.Null);
            Assert.That(stored.DefaultSortProperty, Is.EqualTo(MetaverseObjectProperty.Created));
            Assert.That(stored.DefaultSortDescending, Is.True);
        }
    }

    [TestCase(1, AttributeDataType.Text)]
    [TestCase(3, AttributeDataType.DateTime)]
    public void SortDataType_SortByAttribute_IsTheAttributesType(int attributeId, AttributeDataType expected)
    {
        var columns = PredefinedSearchColumns.From(Search(attributeId, DisplayName, EndDate), TypeAttributes);

        Assert.That(columns.SortDataType, Is.EqualTo(expected));
    }

    [Test]
    public void SortDataType_SortByCreated_IsDateTime()
    {
        var columns = PredefinedSearchColumns.ForNew(TypeAttributes);
        columns.SetSort(PredefinedSearchSort.Created);

        Assert.That(columns.SortDataType, Is.EqualTo(AttributeDataType.DateTime));
    }
}
