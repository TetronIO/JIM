// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Web.Models.Api;

/// <summary>
/// Partial update payload for a predefined search. All fields are optional; only the fields that
/// are provided (non-null) will be applied.
/// </summary>
public class UpdatePredefinedSearchRequest
{
    /// <summary>
    /// When set, toggles whether the search is visible to end users via the portal and the
    /// search API. Disabled searches remain visible in the admin UI.
    /// </summary>
    public bool? IsEnabled { get; set; }

    /// <summary>
    /// When set, the search's new name, unique among Predefined Searches. A built-in search's name cannot be changed.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// When set, the search's new URI: lower case letters and digits, in words joined by single hyphens, unique among
    /// Predefined Searches. A built-in search's URI cannot be changed.
    /// </summary>
    public string? Uri { get; set; }

    /// <summary>
    /// When set, the ids of the Metaverse Attributes to show as columns, in display order, replacing all of the search's
    /// columns.
    /// </summary>
    public List<int>? ColumnAttributeIds { get; set; }

    /// <summary>
    /// When set, the column and direction the search opens sorted by in the portal, replacing any it had.
    /// </summary>
    public UpdatePredefinedSearchDefaultSortRequest? DefaultSort { get; set; }

    /// <summary>
    /// When true, removes the default sort, so the search opens sorted by Display Name, ascending. Cannot be combined
    /// with <see cref="DefaultSort"/>.
    /// </summary>
    public bool? ClearDefaultSort { get; set; }

    /// <summary>
    /// When set, whether the search is the one that lists the objects of its Metaverse Object Type. Only for a type
    /// that is not built in, and not for a built-in search. Setting it takes the default from whichever search had it;
    /// removing it leaves the type without a list.
    /// </summary>
    public bool? IsDefaultForMetaverseObjectType { get; set; }

    /// <summary>
    /// Optional reason for the change, recorded on the audit Activity and configuration change history.
    /// </summary>
    public string? ChangeReason { get; set; }
}

/// <summary>
/// A default sort to give a predefined search. Set exactly one of <see cref="MetaverseAttributeId"/> and
/// <see cref="ObjectProperty"/>.
/// </summary>
public class UpdatePredefinedSearchDefaultSortRequest
{
    /// <summary>
    /// The id of a single-valued Text, Number, LongNumber, Decimal, DateTime, Boolean or Guid Metaverse Attribute that
    /// is one of the search's columns.
    /// </summary>
    public int? MetaverseAttributeId { get; set; }

    /// <summary>
    /// A date of the Metaverse Object itself: "Created" or "LastUpdated".
    /// </summary>
    public string? ObjectProperty { get; set; }

    /// <summary>
    /// Whether to sort descending. Ascending when omitted.
    /// </summary>
    public bool Descending { get; set; }
}
