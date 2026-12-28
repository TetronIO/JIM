// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Search;
using NUnit.Framework;

namespace JIM.Models.Tests.Search;

[TestFixture]
public class PredefinedSearchDefaultSortTests
{
    private static MetaverseAttribute Attribute(AttributeDataType type, AttributePlurality plurality = AttributePlurality.SingleValued) =>
        new() { Id = 5, Name = "Employee End Date", Type = type, AttributePlurality = plurality };

    [Test]
    public void GetDefaultSort_NoneSet_IsDisplayNameAscendingWhateverTheDirectionFlagSays()
    {
        var search = new PredefinedSearch { DefaultSortDescending = true };

        Assert.That(search.GetDefaultSort(), Is.EqualTo((Constants.BuiltInAttributes.DisplayName, false)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void GetDefaultSort_Attribute_IsItsNameAndTheDirection(bool descending)
    {
        var search = new PredefinedSearch
        {
            DefaultSortAttributeId = 5,
            DefaultSortAttribute = Attribute(AttributeDataType.DateTime),
            DefaultSortDescending = descending
        };

        Assert.That(search.GetDefaultSort(), Is.EqualTo(("Employee End Date", descending)));
    }

    [Test]
    public void GetDefaultSort_Created_IsTheCreatedSortKey()
    {
        var search = new PredefinedSearch { DefaultSortProperty = MetaverseObjectProperty.Created, DefaultSortDescending = true };

        Assert.That(search.GetDefaultSort(), Is.EqualTo((MetaverseObjectHeader.CreatedSortKey, true)));
    }

    [Test]
    public void GetDefaultSort_AttributeNotLoaded_Throws()
    {
        var search = new PredefinedSearch { DefaultSortAttributeId = 5 };

        Assert.That(() => search.GetDefaultSort(), Throws.InvalidOperationException);
    }

    [TestCase(AttributeDataType.Text, true)]
    [TestCase(AttributeDataType.Number, true)]
    [TestCase(AttributeDataType.LongNumber, true)]
    [TestCase(AttributeDataType.Decimal, true)]
    [TestCase(AttributeDataType.DateTime, true)]
    [TestCase(AttributeDataType.Boolean, true)]
    [TestCase(AttributeDataType.Guid, true)]
    [TestCase(AttributeDataType.Reference, false)]
    [TestCase(AttributeDataType.Binary, false)]
    [TestCase(AttributeDataType.NotSet, false)]
    public void CanSortBy_SingleValued_DependsOnTheType(AttributeDataType type, bool expected)
    {
        Assert.That(PredefinedSearch.CanSortBy(Attribute(type)), Is.EqualTo(expected));
    }

    [Test]
    public void CanSortBy_MultiValued_IsFalse()
    {
        Assert.That(PredefinedSearch.CanSortBy(Attribute(AttributeDataType.Text, AttributePlurality.MultiValued)), Is.False);
    }
}
