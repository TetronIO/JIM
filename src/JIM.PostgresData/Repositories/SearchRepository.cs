// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Data.Repositories;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Search;
using JIM.Models.Search.DTOs;
using JIM.Models.Utility;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Linq.Expressions;
namespace JIM.PostgresData.Repositories;

public class SearchRepository : ISearchRepository
{
    /// <summary>The shadow foreign key from a result column to its Metaverse Attribute.</summary>
    private const string ColumnAttributeForeignKey = "MetaverseAttributeId";

    private PostgresDataRepository Repository { get; }

    internal SearchRepository(PostgresDataRepository dataRepository)
    {
        Repository = dataRepository;
    }


    // Every mutating method here loads change-tracked; see TrackedEntityGuard for why that is not optional.
    private const string Remedy =
        "The query that loaded it must call AsTracking(), on the same DbContext the change is saved on.";

    public async Task<IList<PredefinedSearchHeader>> GetPredefinedSearchHeadersAsync()
    {
        var predefinedSearchHeaders = await Repository.Database.PredefinedSearches.OrderBy(d => d.Name).Select(d => new PredefinedSearchHeader
        {
            Name = d.Name,
            Uri = d.Uri,
            BuiltIn = d.BuiltIn,
            Created = d.Created,
            Id = d.Id,
            MetaverseAttributeCount = d.Attributes.Count(),
            MetaverseObjectTypeName = d.MetaverseObjectType.Name,
            IsDefaultForMetaverseObjectType = d.IsDefaultForMetaverseObjectType,
            IsEnabled = d.IsEnabled
        }).ToListAsync();

        return predefinedSearchHeaders;
    }

    public async Task<PredefinedSearch?> GetPredefinedSearchAsync(int id)
    {
        return await GetPredefinedSearchWithCriteriaAsync(q => q.Id == id);
    }

    public async Task<PredefinedSearch?> GetPredefinedSearchAsync(string uri)
    {
        // Configuration names ignore case (#2051); an exact URI wins over one differing only in case.
        var uriLower = uri.ToLowerInvariant();
        var candidateUris = await Repository.Database.PredefinedSearches
            .Where(q => q.Uri.ToLower() == uriLower)
            .Select(q => q.Uri)
            .ToListAsync();
        var resolvedUri = ConfigurationName.Resolve(candidateUris, uri);
        if (resolvedUri == null)
            return null;

        return await GetPredefinedSearchWithCriteriaAsync(q => q.Uri == resolvedUri);
    }

    public async Task<PredefinedSearch?> GetPredefinedSearchAsync(MetaverseObjectType metaverseObjectType)
    {
        var typeId = metaverseObjectType.Id;
        return await GetPredefinedSearchWithCriteriaAsync(q => q.MetaverseObjectType.Id == typeId && q.IsDefaultForMetaverseObjectType && q.IsEnabled);
    }

    /// <summary>
    /// Loads the one search matching <paramref name="predicate"/> with its result attributes, Metaverse Object Type
    /// and complete criteria tree. Shared by every full retrieval so they cannot disagree about what a search holds.
    /// </summary>
    private async Task<PredefinedSearch?> GetPredefinedSearchWithCriteriaAsync(Expression<Func<PredefinedSearch, bool>> predicate)
    {
        var search = await Repository.Database.PredefinedSearches.
            AsSplitQuery(). // Use split query to avoid cartesian explosion from multiple collection includes
            Include(q => q.Attributes).
            ThenInclude(a => a.MetaverseAttribute).
            Include(q => q.MetaverseObjectType).
            Include(q => q.DefaultSortAttribute).
            SingleOrDefaultAsync(predicate);

        // Criteria groups nest to any depth, which no Include chain can express; see PredefinedSearchCriteriaTreeLoader.
        if (search != null)
            await PredefinedSearchCriteriaTreeLoader.LoadAsync(Repository.Database, search);
        return search;
    }

    public async Task<PredefinedSearch?> GetPredefinedSearchCoreAsync(int id)
    {
        return await Repository.Database.PredefinedSearches
            .AsNoTracking()
            .SingleOrDefaultAsync(ps => ps.Id == id);
    }

    public async Task<PredefinedSearch?> GetPredefinedSearchWithColumnsAsync(int id)
    {
        return await Repository.Database.PredefinedSearches
            .AsNoTracking()
            .Include(s => s.MetaverseObjectType)
            .Include(s => s.Attributes)
            .ThenInclude(a => a.MetaverseAttribute)
            .SingleOrDefaultAsync(s => s.Id == id);
    }

    public async Task UpdatePredefinedSearchAsync(PredefinedSearch predefinedSearch)
    {
        // The search's own values only: whatever graph the caller's object carries is not this method's to write, and
        // the Metaverse Object Type's foreign key, which the object does not hold, keeps its stored value.
        var stored = await Repository.Database.PredefinedSearches.AsTracking().SingleAsync(s => s.Id == predefinedSearch.Id);
        Repository.Database.RequireTracked(stored, nameof(UpdatePredefinedSearchAsync), Remedy);
        Repository.Database.Entry(stored).CurrentValues.SetValues(predefinedSearch);
        await SaveOrForgetAsync(stored, []);
    }

    public async Task UpdatePredefinedSearchAsync(PredefinedSearch predefinedSearch, IReadOnlyList<int> columnAttributeIds)
    {
        var context = Repository.Database;
        var stored = await context.PredefinedSearches
            .AsTracking()
            .Include(q => q.Attributes)
            .SingleAsync(q => q.Id == predefinedSearch.Id);
        context.RequireTracked(stored, nameof(UpdatePredefinedSearchAsync),
            "Load the stored Predefined Search with AsTracking() before copying the changes onto it.");
        context.Entry(stored).CurrentValues.SetValues(predefinedSearch);

        // A column that stays keeps its row, so only its position is written.
        var existing = stored.Attributes.ToList();
        var written = new List<PredefinedSearchAttribute>(existing);
        for (var position = 0; position < columnAttributeIds.Count; position++)
        {
            var attributeId = columnAttributeIds[position];
            var column = existing.FirstOrDefault(c => (int?)context.Entry(c).Property(ColumnAttributeForeignKey).CurrentValue == attributeId);
            if (column != null)
            {
                existing.Remove(column);
                column.Position = position;
                continue;
            }

            column = new PredefinedSearchAttribute { PredefinedSearch = stored, Position = position };
            context.PredefinedSearchAttributes.Add(column);
            context.Entry(column).Property(ColumnAttributeForeignKey).CurrentValue = attributeId;
            written.Add(column);
        }
        context.PredefinedSearchAttributes.RemoveRange(existing);

        // One save, so the search and its columns change in one transaction or not at all.
        await SaveOrForgetAsync(stored, written);
    }

    public async Task CreatePredefinedSearchAsync(PredefinedSearch predefinedSearch, int metaverseObjectTypeId, IReadOnlyList<int> columnAttributeIds)
    {
        var context = Repository.Database;
        var stored = new PredefinedSearch();
        context.Entry(stored).CurrentValues.SetValues(predefinedSearch);
        var columns = columnAttributeIds.Select((_, position) => new PredefinedSearchAttribute { Position = position }).ToList();
        stored.Attributes = [.. columns];
        context.PredefinedSearches.Add(stored);
        context.Entry(stored).Property("MetaverseObjectTypeId").CurrentValue = metaverseObjectTypeId;
        for (var i = 0; i < columns.Count; i++)
            context.Entry(columns[i]).Property(ColumnAttributeForeignKey).CurrentValue = columnAttributeIds[i];

        // New entities with scalar values only: the caller's groups and criteria may carry their Metaverse Attribute,
        // which adding them as they are would try to insert again.
        stored.CriteriaGroups.AddRange(predefinedSearch.CriteriaGroups.Select(CopyForInsert));

        await SaveOrForgetAsync(stored, columns);
        predefinedSearch.Id = stored.Id;
    }

    public Task CreatePredefinedSearchAsync(PredefinedSearch predefinedSearch, int metaverseObjectTypeId,
        IReadOnlyList<int> columnAttributeIds, PredefinedSearch displacedDefault) =>
        TakeDefaultAsync(displacedDefault, () => CreatePredefinedSearchAsync(predefinedSearch, metaverseObjectTypeId, columnAttributeIds));

    public Task UpdatePredefinedSearchAsync(PredefinedSearch predefinedSearch, IReadOnlyList<int>? columnAttributeIds,
        PredefinedSearch displacedDefault) =>
        TakeDefaultAsync(displacedDefault, () => columnAttributeIds == null
            ? UpdatePredefinedSearchAsync(predefinedSearch)
            : UpdatePredefinedSearchAsync(predefinedSearch, columnAttributeIds));

    /// <summary>
    /// Saves the search that stops being the default and then runs <paramref name="write"/>, in one transaction. In
    /// that order, because the unique index is checked as each row is written.
    /// </summary>
    private async Task TakeDefaultAsync(PredefinedSearch displacedDefault, Func<Task> write)
    {
        var context = Repository.Database;
        await using var transaction = context.Database.CurrentTransaction == null
            ? await context.Database.BeginTransactionAsync()
            : null;

        var stored = await context.PredefinedSearches.AsTracking().SingleAsync(s => s.Id == displacedDefault.Id);
        context.RequireTracked(stored, nameof(TakeDefaultAsync), Remedy);
        context.Entry(stored).CurrentValues.SetValues(displacedDefault);

        var saved = false;
        try
        {
            await context.SaveChangesAsync();
            await write();
            if (transaction != null)
                await transaction.CommitAsync();
            saved = true;
        }
        finally
        {
            // Rolled back: the tracked copy no longer says what the database holds.
            if (!saved)
                context.Entry(stored).State = EntityState.Detached;
        }
    }

    private static PredefinedSearchCriteriaGroup CopyForInsert(PredefinedSearchCriteriaGroup group) => new()
    {
        Type = group.Type,
        Position = group.Position,
        Criteria = group.Criteria.Select(c => new PredefinedSearchCriteria
        {
            MetaverseAttributeId = c.MetaverseAttributeId,
            ObjectProperty = c.ObjectProperty,
            ComparisonType = c.ComparisonType,
            StringValue = c.StringValue,
            IntValue = c.IntValue,
            LongValue = c.LongValue,
            DecimalValue = c.DecimalValue,
            DateTimeValue = c.DateTimeValue,
            BoolValue = c.BoolValue,
            GuidValue = c.GuidValue,
            CaseSensitive = c.CaseSensitive,
            ValueMode = c.ValueMode,
            RelativeCount = c.RelativeCount,
            RelativeUnit = c.RelativeUnit,
            RelativeDirection = c.RelativeDirection
        }).ToList(),
        ChildGroups = group.ChildGroups.Select(CopyForInsert).ToList()
    };

    public async Task<bool> DeletePredefinedSearchAsync(int id)
    {
        var context = Repository.Database;
        var stored = await context.PredefinedSearches.AsTracking().SingleOrDefaultAsync(q => q.Id == id);
        if (stored == null)
            return false;

        context.RequireTracked(stored, nameof(DeletePredefinedSearchAsync), "Load the stored Predefined Search with AsTracking() before removing it.");

        // The database cascades to the search's columns, criteria groups and criteria.
        context.PredefinedSearches.Remove(stored);
        await context.SaveChangesAsync();
        return true;
    }

    /// <summary>
    /// Saves a search and its columns. A URI another write took first leaves nothing pending, so that the Activity
    /// recording the refusal can still be saved on the same context.
    /// </summary>
    private async Task SaveOrForgetAsync(PredefinedSearch search, List<PredefinedSearchAttribute> columns)
    {
        try
        {
            await Repository.Database.SaveChangesAsync();
        }
        catch (NameNotUniqueException ex)
        {
            foreach (var column in columns)
                Repository.Database.Entry(column).State = EntityState.Detached;
            Repository.Database.Entry(search).State = EntityState.Detached;

            if (ex.InnerException?.InnerException is PostgresException { ConstraintName: NameIndexes.PredefinedSearchDefault })
                throw new PredefinedSearchDefaultNotUniqueException(ex.Message, ex);
            throw;
        }
    }

    #region predefined search criteria groups

    public async Task<PredefinedSearchCriteriaGroup?> GetPredefinedSearchCriteriaGroupAsync(int groupId)
    {
        return await Repository.Database.PredefinedSearchCriteriaGroups
            .AsSplitQuery()
            .Include(g => g.Criteria)
            .ThenInclude(c => c.MetaverseAttribute!)
            .Include(g => g.ChildGroups)
            .Include(g => g.ParentGroup)
            .SingleOrDefaultAsync(g => g.Id == groupId);
    }

    public async Task<PredefinedSearchCriteriaGroup> CreatePredefinedSearchCriteriaGroupAsync(int predefinedSearchId, int? parentGroupId, SearchGroupType type, int position)
    {
        var group = new PredefinedSearchCriteriaGroup { Type = type, Position = position };

        if (parentGroupId.HasValue)
        {
            var parentId = parentGroupId.Value;
            var parent = await Repository.Database.PredefinedSearchCriteriaGroups
                .AsTracking()
                .Include(g => g.ChildGroups)
                .SingleOrDefaultAsync(g => g.Id == parentId)
                ?? throw new ArgumentException($"Parent criteria group with ID {parentId} not found.");
            Repository.Database.RequireTracked(parent, nameof(CreatePredefinedSearchCriteriaGroupAsync), Remedy);
            parent.ChildGroups.Add(group);
        }
        else
        {
            var search = await Repository.Database.PredefinedSearches
                .AsTracking()
                .Include(s => s.CriteriaGroups)
                .SingleOrDefaultAsync(s => s.Id == predefinedSearchId)
                ?? throw new ArgumentException($"Predefined search with ID {predefinedSearchId} not found.");
            Repository.Database.RequireTracked(search, nameof(CreatePredefinedSearchCriteriaGroupAsync), Remedy);
            search.CriteriaGroups.Add(group);
        }

        await Repository.Database.SaveChangesAsync();
        return group;
    }

    public async Task<PredefinedSearchCriteriaGroup?> UpdatePredefinedSearchCriteriaGroupAsync(int groupId, SearchGroupType type, int position)
    {
        var group = await Repository.Database.PredefinedSearchCriteriaGroups.AsTracking().SingleOrDefaultAsync(g => g.Id == groupId);
        if (group == null)
            return null;

        Repository.Database.RequireTracked(group, nameof(UpdatePredefinedSearchCriteriaGroupAsync), Remedy);
        group.Type = type;
        group.Position = position;
        await Repository.Database.SaveChangesAsync();
        return group;
    }

    public async Task<bool> DeletePredefinedSearchCriteriaGroupAsync(int groupId)
    {
        var exists = await Repository.Database.PredefinedSearchCriteriaGroups.AnyAsync(g => g.Id == groupId);
        if (!exists)
            return false;

        await RemoveCriteriaGroupSubtreeAsync(groupId);
        await Repository.Database.SaveChangesAsync();
        return true;
    }

    /// <summary>
    /// Recursively removes a criteria group, its nested child groups and all contained criteria from the
    /// change tracker. The caller is responsible for the single SaveChanges. The foreign keys use NO ACTION,
    /// so each child must be removed before its parent.
    /// </summary>
    private async Task RemoveCriteriaGroupSubtreeAsync(int groupId)
    {
        var group = await Repository.Database.PredefinedSearchCriteriaGroups
            .AsTracking()
            .Include(g => g.Criteria)
            .Include(g => g.ChildGroups)
            .SingleOrDefaultAsync(g => g.Id == groupId);
        if (group == null)
            return;

        Repository.Database.RequireTracked(group, nameof(DeletePredefinedSearchCriteriaGroupAsync), Remedy);
        foreach (var child in group.ChildGroups.ToList())
            await RemoveCriteriaGroupSubtreeAsync(child.Id);

        Repository.Database.PredefinedSearchCriteria.RemoveRange(group.Criteria);
        Repository.Database.PredefinedSearchCriteriaGroups.Remove(group);
    }

    #endregion

    #region predefined search criteria

    public async Task<PredefinedSearchCriteria?> GetPredefinedSearchCriterionAsync(int criterionId)
    {
        return await Repository.Database.PredefinedSearchCriteria
            .Include(c => c.MetaverseAttribute!)
            .SingleOrDefaultAsync(c => c.Id == criterionId);
    }

    public async Task<PredefinedSearchCriteria?> CreatePredefinedSearchCriterionAsync(int groupId, PredefinedSearchCriteria criterion)
    {
        var group = await Repository.Database.PredefinedSearchCriteriaGroups
            .AsTracking()
            .Include(g => g.Criteria)
            .SingleOrDefaultAsync(g => g.Id == groupId);
        if (group == null)
            return null;

        Repository.Database.RequireTracked(group, nameof(CreatePredefinedSearchCriterionAsync), Remedy);
        // Persist via the FK scalar only; the navigation is ignored so EF does not try to re-insert the attribute.
        criterion.MetaverseAttribute = null;
        group.Criteria.Add(criterion);
        await Repository.Database.SaveChangesAsync();
        return criterion;
    }

    public async Task<PredefinedSearchCriteria?> UpdatePredefinedSearchCriterionAsync(PredefinedSearchCriteria criterion)
    {
        var existing = await Repository.Database.PredefinedSearchCriteria.AsTracking().SingleOrDefaultAsync(c => c.Id == criterion.Id);
        if (existing == null)
            return null;

        Repository.Database.RequireTracked(existing, nameof(UpdatePredefinedSearchCriterionAsync), Remedy);
        existing.ComparisonType = criterion.ComparisonType;
        existing.MetaverseAttributeId = criterion.MetaverseAttributeId;
        existing.ObjectProperty = criterion.ObjectProperty;
        existing.StringValue = criterion.StringValue;
        existing.IntValue = criterion.IntValue;
        existing.LongValue = criterion.LongValue;
        existing.DecimalValue = criterion.DecimalValue;
        existing.DateTimeValue = criterion.DateTimeValue;
        existing.BoolValue = criterion.BoolValue;
        existing.GuidValue = criterion.GuidValue;
        existing.CaseSensitive = criterion.CaseSensitive;
        existing.ValueMode = criterion.ValueMode;
        existing.RelativeCount = criterion.RelativeCount;
        existing.RelativeUnit = criterion.RelativeUnit;
        existing.RelativeDirection = criterion.RelativeDirection;
        await Repository.Database.SaveChangesAsync();
        return existing;
    }

    public async Task<bool> DeletePredefinedSearchCriterionAsync(int criterionId)
    {
        var criterion = await Repository.Database.PredefinedSearchCriteria.AsTracking().SingleOrDefaultAsync(c => c.Id == criterionId);
        if (criterion == null)
            return false;

        Repository.Database.RequireTracked(criterion, nameof(DeletePredefinedSearchCriterionAsync), Remedy);
        Repository.Database.PredefinedSearchCriteria.Remove(criterion);
        await Repository.Database.SaveChangesAsync();
        return true;
    }

    #endregion

    #region owning search resolution

    /// <summary>
    /// Bounds the parent-group walk in <see cref="GetOwningPredefinedSearchIdForGroupAsync"/> so a corrupt/cyclic
    /// ParentGroupId chain cannot spin the query loop forever; nesting this deep is not a realistic configuration.
    /// </summary>
    private const int MaxCriteriaGroupNestingDepth = 50;

    public async Task<int?> GetOwningPredefinedSearchIdForGroupAsync(int groupId)
    {
        var currentGroupId = (int?)groupId;
        for (var depth = 0; depth < MaxCriteriaGroupNestingDepth && currentGroupId.HasValue; depth++)
        {
            var currentGroupIdValue = currentGroupId.Value;
            var group = await Repository.Database.PredefinedSearchCriteriaGroups
                .AsNoTracking()
                .Where(g => g.Id == currentGroupIdValue)
                .Select(g => new { g.PredefinedSearchId, g.ParentGroupId })
                .SingleOrDefaultAsync();

            if (group == null)
                return null;

            if (group.PredefinedSearchId.HasValue)
                return group.PredefinedSearchId;

            currentGroupId = group.ParentGroupId;
        }

        return null;
    }

    public async Task<int?> GetOwningPredefinedSearchIdForCriterionAsync(int criterionId)
    {
        var criterion = await Repository.Database.PredefinedSearchCriteria
            .AsNoTracking()
            .Where(c => c.Id == criterionId)
            .Select(c => new { c.PredefinedSearchCriteriaGroupId })
            .SingleOrDefaultAsync();

        if (criterion == null || !criterion.PredefinedSearchCriteriaGroupId.HasValue)
            return null;

        return await GetOwningPredefinedSearchIdForGroupAsync(criterion.PredefinedSearchCriteriaGroupId.Value);
    }

    #endregion
}
