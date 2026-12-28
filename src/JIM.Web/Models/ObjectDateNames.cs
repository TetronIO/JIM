// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Web.Resources;

namespace JIM.Web.Models;

/// <summary>
/// What the portal calls a date of a Metaverse Object, wherever a Predefined Search names one: its criteria and its
/// default sort. The words are those of the list's own columns.
/// </summary>
public static class ObjectDateNames
{
    public static string Of(MetaverseObjectProperty property) => property switch
    {
        MetaverseObjectProperty.Created => CommonText.ColumnCreated,
        MetaverseObjectProperty.LastUpdated => CommonText.ColumnUpdated,
        _ => throw new ArgumentOutOfRangeException(nameof(property), property, null)
    };
}
