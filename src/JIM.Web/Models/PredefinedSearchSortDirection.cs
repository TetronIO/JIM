// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;

namespace JIM.Web.Models;

/// <summary>What a sort direction puts first, which depends on the data type sorted by.</summary>
public enum PredefinedSearchSortEffect
{
    EarliestFirst,
    LatestFirst,
    AToZ,
    ZToA,
    LowestFirst,
    HighestFirst,
    NoFirst,
    YesFirst
}

public static class PredefinedSearchSortDirection
{
    public static PredefinedSearchSortEffect EffectOf(AttributeDataType type, bool descending) => type switch
    {
        AttributeDataType.DateTime => descending ? PredefinedSearchSortEffect.LatestFirst : PredefinedSearchSortEffect.EarliestFirst,
        AttributeDataType.Number or AttributeDataType.LongNumber or AttributeDataType.Decimal =>
            descending ? PredefinedSearchSortEffect.HighestFirst : PredefinedSearchSortEffect.LowestFirst,
        AttributeDataType.Boolean => descending ? PredefinedSearchSortEffect.YesFirst : PredefinedSearchSortEffect.NoFirst,
        _ => descending ? PredefinedSearchSortEffect.ZToA : PredefinedSearchSortEffect.AToZ
    };
}
