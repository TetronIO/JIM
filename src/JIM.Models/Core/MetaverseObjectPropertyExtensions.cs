// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core.DTOs;

namespace JIM.Models.Core;

public static class MetaverseObjectPropertyExtensions
{
    /// <summary>
    /// The sort key a Metaverse Object list takes for this date. The one place the two are related.
    /// </summary>
    public static string ToSortKey(this MetaverseObjectProperty property) => property switch
    {
        MetaverseObjectProperty.Created => MetaverseObjectHeader.CreatedSortKey,
        MetaverseObjectProperty.LastUpdated => MetaverseObjectHeader.UpdatedSortKey,
        _ => throw new ArgumentOutOfRangeException(nameof(property), property, "Unknown Metaverse Object property.")
    };
}
