// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations;

namespace JIM.Web.Models.Api;

/// <summary>
/// A predefined search to create. Criteria are added to it afterwards.
/// </summary>
public class CreatePredefinedSearchRequest
{
    /// <summary>
    /// The name users see, unique among Predefined Searches ignoring case; at most 200 characters.
    /// </summary>
    [Required]
    public string Name { get; set; } = null!;

    /// <summary>
    /// The URI the search is run by: lower case letters and digits, in words joined by single hyphens, unique among
    /// Predefined Searches; at most 200 characters.
    /// </summary>
    [Required]
    public string Uri { get; set; } = null!;

    /// <summary>
    /// The id of the Metaverse Object Type the search returns objects of. It cannot be changed afterwards.
    /// </summary>
    [Required]
    public int? MetaverseObjectTypeId { get; set; }

    /// <summary>
    /// The ids of the Metaverse Attributes to show as columns, in display order. At least one, each assigned to the
    /// Metaverse Object Type, and none of them Binary.
    /// </summary>
    [Required]
    public List<int> ColumnAttributeIds { get; set; } = [];

    /// <summary>
    /// The column and direction the search opens sorted by in the portal. By Display Name, ascending, when omitted.
    /// </summary>
    public UpdatePredefinedSearchDefaultSortRequest? DefaultSort { get; set; }

    /// <summary>
    /// Whether end users can see and run the search. True when omitted.
    /// </summary>
    public bool? IsEnabled { get; set; }

    /// <summary>
    /// Optional reason for the change, recorded on the audit Activity and configuration change history.
    /// </summary>
    public string? ChangeReason { get; set; }
}
