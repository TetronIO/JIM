// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations.Schema;
using JIM.Models.Activities;
using JIM.Models.Core;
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

    /// <summary>
    /// The URI of the built-in Service Principals search, which finds Users whose Type is NonPersonEntity. Deprecated by
    /// the Workload Metaverse Object Type (#3350) and removed in JIM 2.0.
    /// </summary>
    public const string ServicePrincipalsUri = "service-principals";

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
    /// Whether this built-in search is deprecated: it still works, and a later major version of JIM removes it.
    /// </summary>
    [NotMapped]
    public bool IsDeprecated => IsDeprecatedBuiltIn(BuiltIn, Uri);

    /// <summary>
    /// Whether the search with these values is a built-in one JIM has deprecated. An administrator's own search never is,
    /// whatever its URI.
    /// </summary>
    public static bool IsDeprecatedBuiltIn(bool builtIn, string uri) =>
        builtIn && string.Equals(uri, ServicePrincipalsUri, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The attribute(s) to return in the result of the search. They can be different for each predefined search.
    /// </summary>
    public List<PredefinedSearchAttribute> Attributes { get; set; } = new();

    /// <summary>
    /// The criteria used to filter the results, i.e. the search query.
    /// </summary>
    public List<PredefinedSearchCriteriaGroup> CriteriaGroups { get; } = new();
}
