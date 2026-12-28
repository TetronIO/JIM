// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Core.DTOs;

public class MetaverseObjectHeader
{
    /// <summary>
    /// The sort key for an object's own <see cref="Created"/> date. Not "Created", because a sort key otherwise names a
    /// Metaverse Attribute, and an administrator may have one called that.
    /// </summary>
    public const string CreatedSortKey = "object-created";

    /// <summary>
    /// The sort key for an object's own <see cref="LastUpdated"/> date, named as <see cref="CreatedSortKey"/> is and for
    /// the same reason. An object that has never changed sorts as the least recently updated.
    /// </summary>
    public const string UpdatedSortKey = "object-updated";

    public Guid Id { get; set; }

    public DateTime Created { get; set; }

    /// <summary>
    /// When one of the object's values last changed (UTC). Null when JIM knows of no change since it was created.
    /// </summary>
    public DateTime? LastUpdated { get; set; }

    /// <summary>
    /// The singular name of the object type (e.g., "User", "Group").
    /// </summary>
    public string TypeName { get; set; } = null!;

    /// <summary>
    /// The plural name of the object type for URLs and list views (e.g., "Users", "Groups").
    /// </summary>
    public string TypePluralName { get; set; } = null!;

    public int TypeId { get; set; }

    public List<MetaverseObjectAttributeValue> AttributeValues { get; set; } = new();

    public MetaverseObjectStatus Status { get; set; }

    /// <summary>
    /// Whether the object is marked for an export scope review: the next synchronisation of any Connected System
    /// re-evaluates it against the export Synchronisation Rules (a rule change or a relative date moved its scope).
    /// </summary>
    public bool ScopeReviewPending { get; set; }

    /// <summary>
    /// Performance cache of the Display Name attribute value, used for efficient sorting at scale.
    /// </summary>
    public string? CachedDisplayName { get; set; }

    /// <summary>
    /// Resolves identically to <see cref="MetaverseObject.Name"/>; see that property for the policy.
    /// </summary>
    public string? Name
    {
        get
        {
            if (AttributeValues.Count == 0)
                return CachedDisplayName;

            return ObjectNaming.MetaverseNameFrom(AttributeValues) ?? CachedDisplayName;
        }
    }

    /// <summary>
    /// Resolves identically to <see cref="MetaverseObject.NameOrId"/>; see that property for the policy.
    /// </summary>
    public string NameOrId => ObjectNaming.FirstPresent(Name) ?? Id.ToString();

    public MetaverseObjectAttributeValue? GetAttributeValue(string name)
    {
        return AttributeValues.SingleOrDefault(q => q.Attribute?.Name == name);
    }

    public bool HasAttributeValue(string name)
    {
        return AttributeValues.Any(q => q.Attribute?.Name == name);
    }
}