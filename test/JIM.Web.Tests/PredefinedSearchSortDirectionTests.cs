// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Web.Models;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>Which explanation a sort direction gets, by the data type sorted by (#3402).</summary>
[TestFixture]
public class PredefinedSearchSortDirectionTests
{
    [TestCase(AttributeDataType.DateTime, false, PredefinedSearchSortEffect.EarliestFirst)]
    [TestCase(AttributeDataType.DateTime, true, PredefinedSearchSortEffect.LatestFirst)]
    [TestCase(AttributeDataType.Text, false, PredefinedSearchSortEffect.AToZ)]
    [TestCase(AttributeDataType.Guid, true, PredefinedSearchSortEffect.ZToA)]
    [TestCase(AttributeDataType.Number, false, PredefinedSearchSortEffect.LowestFirst)]
    [TestCase(AttributeDataType.Decimal, true, PredefinedSearchSortEffect.HighestFirst)]
    [TestCase(AttributeDataType.LongNumber, false, PredefinedSearchSortEffect.LowestFirst)]
    [TestCase(AttributeDataType.Boolean, true, PredefinedSearchSortEffect.YesFirst)]
    public void EffectOf_DataTypeAndDirection_SaysWhatComesFirst(AttributeDataType type, bool descending, PredefinedSearchSortEffect expected)
    {
        Assert.That(PredefinedSearchSortDirection.EffectOf(type, descending), Is.EqualTo(expected));
    }
}
