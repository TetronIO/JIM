// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Search;

namespace JIM.Web.Models;

/// <summary>
/// The criteria of a Predefined Search that does not exist yet (#3401). Unsaved groups have no id, so everything works on
/// object references.
/// </summary>
public static class PredefinedSearchCriteriaDraft
{
    public static PredefinedSearchCriteriaGroup AddGroup(List<PredefinedSearchCriteriaGroup> groups, PredefinedSearchCriteriaGroup? parent, SearchGroupType type)
    {
        var siblings = parent?.ChildGroups ?? groups;
        var group = new PredefinedSearchCriteriaGroup { Type = type, Position = siblings.Count == 0 ? 0 : siblings.Max(g => g.Position) + 1 };
        siblings.Add(group);
        return group;
    }

    public static void RemoveGroup(List<PredefinedSearchCriteriaGroup> groups, PredefinedSearchCriteriaGroup group)
    {
        if (groups.Remove(group))
            return;

        foreach (var parent in groups)
            RemoveGroup(parent.ChildGroups, group);
    }

    /// <summary>Adds a criterion to a group; with no group, to a new All group.</summary>
    public static void AddCriterion(List<PredefinedSearchCriteriaGroup> groups, PredefinedSearchCriteriaGroup? group, PredefinedSearchCriteria criterion) =>
        (group ?? AddGroup(groups, null, SearchGroupType.All)).Criteria.Add(criterion);

    /// <summary>A copy to edit, so that cancelling leaves the criterion as it was.</summary>
    public static PredefinedSearchCriteria Copy(PredefinedSearchCriteria criterion)
    {
        var copy = new PredefinedSearchCriteria { Id = criterion.Id };
        CopyValues(criterion, copy);
        return copy;
    }

    public static void Replace(PredefinedSearchCriteria existing, PredefinedSearchCriteria edited) => CopyValues(edited, existing);

    /// <summary>
    /// The graph to create the search with: a copy, numbered 0 upwards among siblings, each criterion naming its Metaverse
    /// Attribute by id alone.
    /// </summary>
    public static List<PredefinedSearchCriteriaGroup> ForSubmission(IReadOnlyList<PredefinedSearchCriteriaGroup> groups) =>
        groups.OrderBy(g => g.Position).Select((group, position) => new PredefinedSearchCriteriaGroup
        {
            Type = group.Type,
            Position = position,
            Criteria = group.Criteria.Select(c =>
            {
                var copy = Copy(c);
                copy.MetaverseAttribute = null!;
                return copy;
            }).ToList(),
            ChildGroups = ForSubmission(group.ChildGroups)
        }).ToList();

    private static void CopyValues(PredefinedSearchCriteria from, PredefinedSearchCriteria to)
    {
        to.ComparisonType = from.ComparisonType;
        to.MetaverseAttributeId = from.MetaverseAttributeId;
        to.MetaverseAttribute = from.MetaverseAttribute;
        to.ObjectProperty = from.ObjectProperty;
        to.StringValue = from.StringValue;
        to.IntValue = from.IntValue;
        to.LongValue = from.LongValue;
        to.DecimalValue = from.DecimalValue;
        to.DateTimeValue = from.DateTimeValue;
        to.BoolValue = from.BoolValue;
        to.GuidValue = from.GuidValue;
        to.CaseSensitive = from.CaseSensitive;
        to.ValueMode = from.ValueMode;
        to.RelativeCount = from.RelativeCount;
        to.RelativeUnit = from.RelativeUnit;
        to.RelativeDirection = from.RelativeDirection;
    }
}
