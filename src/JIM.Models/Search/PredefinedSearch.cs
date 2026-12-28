// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Interfaces;
using Microsoft.EntityFrameworkCore;
namespace JIM.Models.Search;

/// <summary>
/// Enables users to find objects easily, and to control what attributes are returned in the search results.
/// </summary>
[Index(nameof(Uri))]
public class PredefinedSearch : IAuditable
{
    /// <summary>The URI of the built-in default search for the Workload Metaverse Object Type (#3350).</summary>
    public const string WorkloadsUri = "workloads";

    /// <summary>The URI of the built-in search for Users whose Employee Start Date is within the next 30 days.</summary>
    public const string JoiningSoonUri = "joining-soon";

    /// <summary>The URI of the built-in search for Users whose Employee End Date is within the next 30 days.</summary>
    public const string LeavingSoonUri = "leaving-soon";

    /// <summary>The URI of the built-in search for Users whose Employee End Date has passed.</summary>
    public const string HaveLeftUri = "have-left";

    /// <summary>
    /// The URI of the built-in search for Users whose Employee End Date has passed while Account Enabled is still true.
    /// </summary>
    public const string LeftButStillEnabledUri = "left-but-still-enabled";

    /// <summary>The longest a search's name can be.</summary>
    public const int MaxNameLength = 200;

    /// <summary>The longest a search's URI can be.</summary>
    public const int MaxUriLength = 200;

    /// <summary>
    /// What a URI given to a search must look like: lower case letters and digits, in words joined by single hyphens.
    /// </summary>
    public const string UriPattern = @"^[a-z0-9]+(-[a-z0-9]+)*\z";

    /// <summary>
    /// URIs no search can be given, compared ignoring case: the portal uses them for pages of its own, so a search
    /// with one could not be opened there.
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "new" };

    public int Id { get; set; }

    /// <summary>
    /// When the predefined search was created (UTC).
    /// </summary>
    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The type of security principal that created this predefined search.
    /// </summary>
    public ActivityInitiatorType CreatedByType { get; set; }

    /// <summary>
    /// The unique identifier of the principal that created this predefined search.
    /// Null for system-created (seeded) searches.
    /// </summary>
    public Guid? CreatedById { get; set; }

    /// <summary>
    /// The display name of the principal at the time of creation.
    /// Retained even if the principal is later deleted.
    /// </summary>
    public string? CreatedByName { get; set; }

    /// <summary>
    /// When the predefined search was last modified (UTC). Null if never modified after creation.
    /// </summary>
    public DateTime? LastUpdated { get; set; }

    /// <summary>
    /// The type of security principal that last modified this predefined search.
    /// </summary>
    public ActivityInitiatorType LastUpdatedByType { get; set; }

    /// <summary>
    /// The unique identifier of the principal that last modified this predefined search.
    /// </summary>
    public Guid? LastUpdatedById { get; set; }

    /// <summary>
    /// The display name of the principal at the time of the last modification.
    /// </summary>
    public string? LastUpdatedByName { get; set; }

    /// <summary>
    /// The type of Metaverse Object this search will result results for.
    /// </summary>
    public MetaverseObjectType MetaverseObjectType { get; set; } = null!;

    /// <summary>
    /// If true, this is the default predefined search for the associated Metaverse Object Type.
    /// This means in the web portal, a search parameter does not have to be used on the URL.
    /// </summary>
    public bool IsDefaultForMetaverseObjectType { get; set; }

    /// <summary>
    /// The user-supplied name of the predefined search. This will be displayed to users when selecting from predefined searches.
    /// i.e. "All Permanent Staff"
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// The uri component to use in URLs for the predefined search, i.e. "distribution" would result in: https://iga.tetron.io/t/groups/s/distribution
    /// </summary>
    public string Uri { get; set; } = null!;

    /// <summary>
    /// Is this a PredefinedSearch that comes built-in to JIM, or is it user-created?
    /// </summary>
    public bool BuiltIn { get; set; }

    /// <summary>
    /// Whether this predefined search is enabled and visible to end users.
    /// Disabled searches remain visible to administrators but are hidden from portal and API consumers.
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// The attribute(s) to return in the result of the search. They can be different for each predefined search.
    /// </summary>
    public List<PredefinedSearchAttribute> Attributes { get; set; } = new();

    /// <summary>
    /// The criteria used to filter the results, i.e. the search query.
    /// </summary>
    public List<PredefinedSearchCriteriaGroup> CriteriaGroups { get; } = new();

    /// <summary>
    /// The id of the Metaverse Attribute, one of <see cref="Attributes"/>, the search opens sorted by. Set this or
    /// <see cref="DefaultSortProperty"/>, not both; with neither, it opens by Display Name, ascending.
    /// </summary>
    public int? DefaultSortAttributeId { get; set; }

    public MetaverseAttribute? DefaultSortAttribute { get; set; }

    /// <summary>
    /// The date of the Metaverse Object the search opens sorted by, instead of a Metaverse Attribute.
    /// </summary>
    public MetaverseObjectProperty? DefaultSortProperty { get; set; }

    /// <summary>
    /// Whether the default sort is descending. Ignored when no default sort is set.
    /// </summary>
    public bool DefaultSortDescending { get; set; }

    /// <summary>
    /// What the search opens sorted by: the sort key the Metaverse Object list takes (an attribute name, or
    /// <see cref="MetaverseObjectHeader.CreatedSortKey"/>) and the direction. Every surface asks here.
    /// </summary>
    /// <exception cref="InvalidOperationException">The sort names an attribute that was not loaded.</exception>
    public (string SortKey, bool Descending) GetDefaultSort()
    {
        if (DefaultSortProperty is { } property)
            return (property.ToSortKey(), DefaultSortDescending);

        if (DefaultSortAttributeId == null && DefaultSortAttribute == null)
            return (Constants.BuiltInAttributes.DisplayName, false);

        var attribute = DefaultSortAttribute
            ?? throw new InvalidOperationException("The Predefined Search was loaded without its default sort's Metaverse Attribute.");
        return (attribute.Name, DefaultSortDescending);
    }

    /// <summary>
    /// Whether a list can be sorted by a Metaverse Attribute. A multi-valued one would sort by an arbitrary value, and
    /// Reference and Binary values have no column to order by.
    /// </summary>
    public static bool CanSortBy(MetaverseAttribute attribute) =>
        attribute.AttributePlurality == AttributePlurality.SingleValued &&
        attribute.Type is AttributeDataType.Text or AttributeDataType.Number or AttributeDataType.LongNumber
            or AttributeDataType.Decimal or AttributeDataType.DateTime or AttributeDataType.Boolean or AttributeDataType.Guid;
}
