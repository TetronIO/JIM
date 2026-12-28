// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Search;

namespace JIM.Web.Models;

/// <summary>
/// What a Predefined Search opens sorted by, as the editor offers it: a Metaverse Attribute, a date of the object, or
/// neither (<see cref="None"/>), which opens by Display Name, ascending.
/// </summary>
public sealed record PredefinedSearchSort(int? AttributeId, MetaverseObjectProperty? Property)
{
    public static PredefinedSearchSort None { get; } = new(null, null);
    public static PredefinedSearchSort Created { get; } = new(null, MetaverseObjectProperty.Created);
    public static PredefinedSearchSort Updated { get; } = new(null, MetaverseObjectProperty.LastUpdated);
}

/// <summary>
/// The columns and default sort a Predefined Search is being given (#3401, #3402), held until the create page or the edit
/// dialog saves them. The sort always names something the list shows.
/// </summary>
public sealed class PredefinedSearchColumns
{
    private readonly List<MetaverseAttribute> _columns;
    private readonly IReadOnlyList<MetaverseAttribute> _typeAttributes;
    private readonly List<int> _initialColumnIds;
    private readonly PredefinedSearchSort _initialSort;
    private readonly bool _initialDescending;

    private PredefinedSearchColumns(IReadOnlyList<MetaverseAttribute> typeAttributes, List<MetaverseAttribute> columns,
        PredefinedSearchSort sort, bool descending)
    {
        _typeAttributes = typeAttributes;
        _columns = columns;
        Sort = sort;
        Descending = descending;
        _initialColumnIds = columns.Select(c => c.Id).ToList();
        _initialSort = sort;
        _initialDescending = descending;
    }

    /// <summary>A new search's starting point: Display Name, where the type has it, as the only column and the sort.</summary>
    public static PredefinedSearchColumns ForNew(IReadOnlyList<MetaverseAttribute> typeAttributes)
    {
        var displayName = typeAttributes.FirstOrDefault(IsDisplayName);
        return new PredefinedSearchColumns(typeAttributes, displayName == null ? [] : [displayName],
            displayName == null ? PredefinedSearchSort.None : new PredefinedSearchSort(displayName.Id, null), false);
    }

    /// <summary>An existing search's columns and sort.</summary>
    public static PredefinedSearchColumns From(PredefinedSearch search, IReadOnlyList<MetaverseAttribute> typeAttributes)
    {
        var columns = search.Attributes
            .OrderBy(c => c.Position)
            .Select(c => typeAttributes.FirstOrDefault(a => a.Id == c.MetaverseAttribute.Id) ?? c.MetaverseAttribute)
            .ToList();

        PredefinedSearchSort sort;
        if (search.DefaultSortProperty is { } property)
            sort = new PredefinedSearchSort(null, property);
        else if (search.DefaultSortAttributeId is { } attributeId)
            sort = new PredefinedSearchSort(attributeId, null);
        else
            // No stored sort opens by Display Name, so that is what is shown, where it is a column.
            sort = columns.FirstOrDefault(IsDisplayName) is { } displayName
                ? new PredefinedSearchSort(displayName.Id, null)
                : PredefinedSearchSort.None;

        return new PredefinedSearchColumns(typeAttributes, columns, sort, sort != PredefinedSearchSort.None && search.DefaultSortDescending);
    }

    /// <summary>The columns, in the order the list shows them.</summary>
    public IReadOnlyList<MetaverseAttribute> Columns => _columns;

    public IReadOnlyList<int> ColumnIds => _columns.Select(c => c.Id).ToList();

    /// <summary>The type's attributes that can still be added, in name order. Binary values cannot be listed.</summary>
    public IReadOnlyList<MetaverseAttribute> AvailableToAdd => _typeAttributes
        .Where(a => a.Type != AttributeDataType.Binary && _columns.All(c => c.Id != a.Id))
        .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    public PredefinedSearchSort Sort { get; private set; }

    /// <summary>
    /// The columns that can be sorted by, then Created and Updated. The implicit order is offered only while it is the choice and
    /// Display Name is not among the columns.
    /// </summary>
    public IReadOnlyList<PredefinedSearchSort> SortOptions
    {
        get
        {
            var options = _columns.Where(PredefinedSearch.CanSortBy).Select(c => new PredefinedSearchSort(c.Id, null)).ToList();
            options.Add(PredefinedSearchSort.Created);
            options.Add(PredefinedSearchSort.Updated);
            if (Sort == PredefinedSearchSort.None)
                options.Insert(0, PredefinedSearchSort.None);
            return options;
        }
    }

    public bool Descending { get; set; }

    public bool ColumnsChanged => !_columns.Select(c => c.Id).SequenceEqual(_initialColumnIds);

    public bool SortChanged => Sort != _initialSort || Descending != _initialDescending;

    /// <summary>The data type of what is sorted by, which decides how a direction reads.</summary>
    public AttributeDataType SortDataType => Sort switch
    {
        { Property: not null } => AttributeDataType.DateTime,
        { AttributeId: { } id } => _columns.FirstOrDefault(c => c.Id == id)?.Type ?? AttributeDataType.Text,
        _ => AttributeDataType.Text
    };

    public void Add(MetaverseAttribute attribute)
    {
        if (_columns.Any(c => c.Id == attribute.Id))
            return;

        _columns.Add(attribute);

        // With no Display Name to fall back on, the first column that can be sorted by is the honest choice.
        if (Sort == PredefinedSearchSort.None && PredefinedSearch.CanSortBy(attribute)
            && (IsDisplayName(attribute) || !_typeAttributes.Any(IsDisplayName)))
            Sort = new PredefinedSearchSort(attribute.Id, null);
    }

    public void Remove(MetaverseAttribute attribute)
    {
        _columns.RemoveAll(c => c.Id == attribute.Id);
        if (Sort.AttributeId != attribute.Id)
            return;

        var next = _columns.FirstOrDefault(c => IsDisplayName(c) && PredefinedSearch.CanSortBy(c))
            ?? _columns.FirstOrDefault(PredefinedSearch.CanSortBy);
        Sort = next == null ? PredefinedSearchSort.Created : new PredefinedSearchSort(next.Id, null);

        // The direction was chosen for the column that has gone: latest date first is no reason to open names Z to A.
        Descending = false;
    }

    public void Move(MetaverseAttribute attribute, int index)
    {
        var current = _columns.FindIndex(c => c.Id == attribute.Id);
        if (current < 0)
            return;

        var moved = _columns[current];
        _columns.RemoveAt(current);
        _columns.Insert(Math.Clamp(index, 0, _columns.Count), moved);
    }

    public void SetSort(PredefinedSearchSort sort)
    {
        Sort = sort;
        if (sort == PredefinedSearchSort.None)
            Descending = false;
    }

    /// <summary>
    /// Writes the sort onto the search about to be saved. An unchanged sort is left as stored, so that showing Display
    /// Name for a search with none does not set one.
    /// </summary>
    public void ApplySortTo(PredefinedSearch search)
    {
        if (!SortChanged)
            return;

        search.DefaultSortAttributeId = Sort.AttributeId;
        search.DefaultSortAttribute = null;
        search.DefaultSortProperty = Sort.Property;
        search.DefaultSortDescending = Descending;
    }

    private static bool IsDisplayName(MetaverseAttribute attribute) => attribute.Name == Constants.BuiltInAttributes.DisplayName;
}
