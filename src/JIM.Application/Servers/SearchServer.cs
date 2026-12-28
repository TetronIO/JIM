// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text.RegularExpressions;
using JIM.Application.Exceptions;
using JIM.Application.Resources;
using JIM.Application.Utilities;
using JIM.Application.Localisation;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Localisation;
using JIM.Models.Search;
using JIM.Models.Search.DTOs;
using JIM.Models.Security;
using JIM.Models.Utility;
using JIM.Utilities;
using Serilog;
namespace JIM.Application.Servers;

public class SearchServer
{
    #region accessors
    private JimApplication Application { get; }
    #endregion

    #region constructors
    internal SearchServer(JimApplication application)
    {
        Application = application;
    }
    #endregion

    #region predefined searches
    public async Task<IList<PredefinedSearchHeader>> GetPredefinedSearchHeadersAsync()
    {
        return await Application.Repository.Search.GetPredefinedSearchHeadersAsync();
    }

    /// <summary>
    /// The names of the attributes a Predefined Search looks for a value in that no Metaverse Object of its type holds a
    /// value for, in name order. While there are any, an empty result says the data is not there to search, not that
    /// nothing matched.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetSearchedAttributesWithoutValuesAsync(PredefinedSearch predefinedSearch)
    {
        var attributeIds = predefinedSearch.CriteriaGroups
            .SelectMany(SearchedAttributeIds)
            .Distinct()
            .ToList();
        if (attributeIds.Count == 0)
            return [];

        return await Application.Repository.Metaverse.GetAttributeNamesWithoutValuesAsync(predefinedSearch.MetaverseObjectType.Id, attributeIds);
    }

    // Every operator but "has no value" needs the object to hold a value, the negated ones included.
    private static IEnumerable<int> SearchedAttributeIds(PredefinedSearchCriteriaGroup group) =>
        group.Criteria
            .Where(c => c.ComparisonType != SearchComparisonType.HasNoValue)
            .Where(c => c.MetaverseAttributeId.HasValue) // the object's own dates are no attribute
            .Select(c => c.MetaverseAttributeId!.Value)
            .Concat(group.ChildGroups.SelectMany(SearchedAttributeIds));

    /// <summary>
    /// Full retrieval of a predefined search by ID, including the attributes and criteria graph.
    /// Use for read-only display where the full graph is needed (e.g. an API GET).
    /// </summary>
    public async Task<PredefinedSearch?> GetPredefinedSearchAsync(int id)
    {
        var predefinedSearch = await Application.Repository.Search.GetPredefinedSearchAsync(id);
        if (predefinedSearch != null)
            predefinedSearch = PostProcessPredefinedSearch(predefinedSearch);

        return predefinedSearch;
    }

    public async Task<PredefinedSearch?> GetPredefinedSearchAsync(string uri)
    {
        var predefinedSearch = await Application.Repository.Search.GetPredefinedSearchAsync(uri);
        if (predefinedSearch != null)
            predefinedSearch = PostProcessPredefinedSearch(predefinedSearch);

        return predefinedSearch;
    }

    /// <summary>
    /// Attempts to retrieve a default predefined search for a given Metaverse Object Type
    /// </summary>
    public async Task<PredefinedSearch?> GetPredefinedSearchAsync(MetaverseObjectType metaverseObjectType)
    {
        var predefinedSearch = await Application.Repository.Search.GetPredefinedSearchAsync(metaverseObjectType);
        if (predefinedSearch != null)
            predefinedSearch = PostProcessPredefinedSearch(predefinedSearch);

        return predefinedSearch;
    }

    /// <summary>
    /// Lightweight retrieval of a predefined search by ID, without the attributes or criteria graph.
    /// Use for write-path lookups where the expensive graph is not needed.
    /// </summary>
    public async Task<PredefinedSearch?> GetPredefinedSearchCoreAsync(int id)
    {
        return await Application.Repository.Search.GetPredefinedSearchCoreAsync(id);
    }

    /// <summary>
    /// Creates a Predefined Search of a Metaverse Object Type, with its columns and criteria, in one transaction, and
    /// records a configuration-change Activity. A created search is never built in.
    /// </summary>
    /// <param name="predefinedSearch">The name, URI, enabled state and default sort to create with; its id is set.
    /// <see cref="PredefinedSearch.CriteriaGroups"/> holds its criteria, if any (child groups in
    /// <see cref="PredefinedSearchCriteriaGroup.ChildGroups"/>, each criterion naming its attribute by
    /// <see cref="PredefinedSearchCriteria.MetaverseAttributeId"/>); groups are positioned in the order given.
    /// With none, the search returns every object of its type.
    /// <see cref="PredefinedSearch.IsDefaultForMetaverseObjectType"/> makes it the default for a custom type, in place
    /// of whichever search was.</param>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type the search returns, which cannot change later.</param>
    /// <param name="columnAttributeIds">The Metaverse Attributes to show as columns, in display order.</param>
    /// <param name="initiatedBy">Who is creating it; null for the system.</param>
    /// <param name="changeReason">Why, for the change history.</param>
    /// <exception cref="ArgumentException">A value is not acceptable.</exception>
    /// <exception cref="BuiltInPredefinedSearchException">It was to be the default for a built-in type.</exception>
    /// <exception cref="NameConflictException">The name or URI belongs to another search, or another search became the
    /// default at the same moment.</exception>
    public Task<PredefinedSearch> CreatePredefinedSearchAsync(PredefinedSearch predefinedSearch, int metaverseObjectTypeId,
        IReadOnlyList<int> columnAttributeIds, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        if (initiatedBy != null)
            AuditHelper.SetCreated(predefinedSearch, initiatedBy);
        else
            AuditHelper.SetCreatedBySystem(predefinedSearch);

        return CreatePredefinedSearchCoreAsync(predefinedSearch, metaverseObjectTypeId, columnAttributeIds, changeReason,
            activity => CreatePredefinedSearchActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Creates a Predefined Search. API-key initiator overload.
    /// </summary>
    public Task<PredefinedSearch> CreatePredefinedSearchAsync(PredefinedSearch predefinedSearch, int metaverseObjectTypeId,
        IReadOnlyList<int> columnAttributeIds, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        AuditHelper.SetCreated(predefinedSearch, initiatedByApiKey);
        return CreatePredefinedSearchCoreAsync(predefinedSearch, metaverseObjectTypeId, columnAttributeIds, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task<PredefinedSearch> CreatePredefinedSearchCoreAsync(PredefinedSearch predefinedSearch, int metaverseObjectTypeId,
        IReadOnlyList<int> columnAttributeIds, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        // Everything is checked before anything is written, the Activity included.
        predefinedSearch.BuiltIn = false;
        predefinedSearch.Name = predefinedSearch.Name?.Trim() ?? string.Empty;
        await ValidateNameAsync(predefinedSearch.Name, excludeId: null);
        await ValidateUriAsync(predefinedSearch.Uri, excludeId: null);

        var objectType = await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(metaverseObjectTypeId, includeChildObjects: true)
            ?? throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchUnknownObjectType), metaverseObjectTypeId.ToString()));
        var columns = ResolveColumns(objectType, columnAttributeIds);
        ValidateDefaultSort(predefinedSearch, predefinedSearch.Name, columns, previousColumns: [], previousSortAttributeId: null);
        await PrepareCriteriaAsync(predefinedSearch.CriteriaGroups, objectType);

        PredefinedSearch? displaced = null;
        if (predefinedSearch.IsDefaultForMetaverseObjectType)
        {
            displaced = await GetDefaultToDisplaceAsync(objectType, excludeId: null);
            if (displaced != null)
                StampAsUpdatedBy(displaced, predefinedSearch.Created, predefinedSearch.CreatedByType, predefinedSearch.CreatedById, predefinedSearch.CreatedByName);
        }

        var activity = new Activity
        {
            TargetName = predefinedSearch.Name,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Create,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchCreating), predefinedSearch.Name)
        };
        await createActivityAsync(activity);

        Activity? displacedActivity = null;
        try
        {
            Log.Information("Creating Predefined Search '{Name}'", LogSanitiser.Sanitise(predefinedSearch.Name));
            if (displaced == null)
            {
                await Application.Repository.Search.CreatePredefinedSearchAsync(predefinedSearch, metaverseObjectTypeId, columnAttributeIds);
            }
            else
            {
                displacedActivity = await StartDisplacedDefaultActivityAsync(displaced, activity, createActivityAsync);
                await Application.Repository.Search.CreatePredefinedSearchAsync(predefinedSearch, metaverseObjectTypeId, columnAttributeIds, displaced);
                await CompleteDisplacedDefaultActivityAsync(displacedActivity, displaced, predefinedSearch.Name, changeReason);
                displacedActivity = null;
            }

            await CapturePredefinedSearchConfigurationChangeAsync(activity, predefinedSearch.Id, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.PredefinedSearchCreated), predefinedSearch.Name);
            await Application.Activities.CompleteActivityAsync(activity);
            return predefinedSearch;
        }
        catch (PredefinedSearchDefaultNotUniqueException ex)
        {
            var conflict = NameConflictException.PredefinedSearchDefault(objectType.Name, ex);
            await FailPredefinedSearchActivitiesAsync(conflict, displacedActivity, activity);
            throw conflict;
        }
        catch (NameNotUniqueException ex)
        {
            // Another write took the URI after the check above; the unique index decides.
            var conflict = NameConflictException.PredefinedSearchUri(predefinedSearch.Uri, predefinedSearch.Uri, ex);
            await FailPredefinedSearchActivitiesAsync(conflict, displacedActivity, activity);
            throw conflict;
        }
        catch (Exception ex)
        {
            await FailPredefinedSearchActivitiesAsync(ex, displacedActivity, activity);
            throw;
        }
    }

    /// <summary>
    /// Deletes a custom Predefined Search, with its columns and criteria, and records a configuration-change Activity.
    /// Returns false if it does not exist; no Activity is recorded in that case.
    /// </summary>
    /// <exception cref="BuiltInPredefinedSearchException">The search is built in.</exception>
    public Task<bool> DeletePredefinedSearchAsync(int id, MetaverseObject? initiatedBy = null, string? changeReason = null) =>
        DeletePredefinedSearchCoreAsync(id, changeReason, activity => CreatePredefinedSearchActivityAsync(activity, initiatedBy));

    /// <summary>
    /// Deletes a custom Predefined Search. API-key initiator overload.
    /// </summary>
    public Task<bool> DeletePredefinedSearchAsync(int id, ApiKey initiatedByApiKey, string? changeReason = null) =>
        DeletePredefinedSearchCoreAsync(id, changeReason, activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));

    private async Task<bool> DeletePredefinedSearchCoreAsync(int id, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        var search = await Application.Repository.Search.GetPredefinedSearchCoreAsync(id);
        if (search == null)
            return false;

        if (search.BuiltIn)
            throw BuiltInPredefinedSearchException.CannotDelete(search.Name);

        var activity = new Activity
        {
            TargetName = search.Name,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Delete,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchDeleting), search.Name)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Deleting Predefined Search '{Name}' (ID: {Id})", LogSanitiser.Sanitise(search.Name), id);

            // The snapshot is taken while the search still exists. As with a Schedule's deletion, the Activity is left
            // unlinked from the search, which is gone before it completes.
            await Application.ConfigurationChangeCapture.CaptureDeletionAsync(activity, changeReason,
                async hashKey =>
                {
                    var persisted = await Application.Repository.Search.GetPredefinedSearchAsync(id);
                    return persisted == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
                },
                $"Predefined Search {id}");
            var deleted = await Application.Repository.Search.DeletePredefinedSearchAsync(id);

            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.PredefinedSearchDeleted), search.Name);
            await Application.Activities.CompleteActivityAsync(activity);
            return deleted;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Persists changes to a predefined search entity and records a configuration-change Activity.
    /// </summary>
    public async Task UpdatePredefinedSearchAsync(PredefinedSearch predefinedSearch, MetaverseObject? initiatedBy = null, string? changeReason = null, IReadOnlyList<int>? columnAttributeIds = null)
    {
        if (initiatedBy != null)
            AuditHelper.SetUpdated(predefinedSearch, initiatedBy);
        else
            AuditHelper.SetUpdatedBySystem(predefinedSearch);

        await UpdatePredefinedSearchCoreAsync(predefinedSearch, columnAttributeIds, changeReason,
            activity => CreatePredefinedSearchActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Persists changes to a predefined search entity. API-key initiator overload.
    /// </summary>
    public async Task UpdatePredefinedSearchAsync(PredefinedSearch predefinedSearch, ApiKey initiatedByApiKey, string? changeReason = null, IReadOnlyList<int>? columnAttributeIds = null)
    {
        AuditHelper.SetUpdated(predefinedSearch, initiatedByApiKey);
        await UpdatePredefinedSearchCoreAsync(predefinedSearch, columnAttributeIds, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task UpdatePredefinedSearchCoreAsync(PredefinedSearch predefinedSearch, IReadOnlyList<int>? columnAttributeIds,
        string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        var (displaced, objectTypeName) = await ValidateUpdateAsync(predefinedSearch, columnAttributeIds);
        if (displaced != null)
            StampAsUpdatedBy(displaced, predefinedSearch.LastUpdated ?? DateTime.UtcNow, predefinedSearch.LastUpdatedByType,
                predefinedSearch.LastUpdatedById, predefinedSearch.LastUpdatedByName);

        var activity = new Activity
        {
            TargetName = predefinedSearch.Name,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchUpdating), predefinedSearch.Name)
        };
        await createActivityAsync(activity);

        Activity? displacedActivity = null;
        try
        {
            Log.Information("Updating Predefined Search '{Name}' (ID: {Id})", LogSanitiser.Sanitise(predefinedSearch.Name), predefinedSearch.Id);
            if (displaced != null)
            {
                displacedActivity = await StartDisplacedDefaultActivityAsync(displaced, activity, createActivityAsync);
                await Application.Repository.Search.UpdatePredefinedSearchAsync(predefinedSearch, columnAttributeIds, displaced);
                await CompleteDisplacedDefaultActivityAsync(displacedActivity, displaced, predefinedSearch.Name, changeReason);
                displacedActivity = null;
            }
            else if (columnAttributeIds == null)
            {
                await Application.Repository.Search.UpdatePredefinedSearchAsync(predefinedSearch);
            }
            else
            {
                await Application.Repository.Search.UpdatePredefinedSearchAsync(predefinedSearch, columnAttributeIds);
            }

            await CapturePredefinedSearchConfigurationChangeAsync(activity, predefinedSearch.Id, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.PredefinedSearchUpdated), predefinedSearch.Name);
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (PredefinedSearchDefaultNotUniqueException ex)
        {
            var conflict = NameConflictException.PredefinedSearchDefault(objectTypeName, ex);
            await FailPredefinedSearchActivitiesAsync(conflict, displacedActivity, activity);
            throw conflict;
        }
        catch (NameNotUniqueException ex)
        {
            // Another write took the URI after it was checked; the unique index decides.
            var conflict = NameConflictException.PredefinedSearchUri(predefinedSearch.Uri, predefinedSearch.Uri, ex);
            await FailPredefinedSearchActivitiesAsync(conflict, displacedActivity, activity);
            throw conflict;
        }
        catch (Exception ex)
        {
            await FailPredefinedSearchActivitiesAsync(ex, displacedActivity, activity);
            throw;
        }
    }

    /// <summary>
    /// Refuses an update that would break a rule, comparing what is given with what is stored. Only what changes is
    /// checked, so that something which stopped being acceptable since it was saved does not block other changes.
    /// </summary>
    /// <returns>The search that stops being its type's default because of this update, null when none does; and the
    /// name of the search's Metaverse Object Type.</returns>
    private async Task<(PredefinedSearch? Displaced, string ObjectTypeName)> ValidateUpdateAsync(PredefinedSearch predefinedSearch, IReadOnlyList<int>? columnAttributeIds)
    {
        var stored = await Application.Repository.Search.GetPredefinedSearchWithColumnsAsync(predefinedSearch.Id);
        if (stored == null)
        {
            // There is nothing to compare with, and the write itself refuses a search that does not exist.
            ValidateDefaultSortKind(predefinedSearch);
            return (null, string.Empty);
        }

        predefinedSearch.BuiltIn = stored.BuiltIn;

        var nameChanged = !string.Equals(predefinedSearch.Name, stored.Name, StringComparison.Ordinal);
        if (nameChanged)
        {
            predefinedSearch.Name = predefinedSearch.Name?.Trim() ?? string.Empty;
            nameChanged = !string.Equals(predefinedSearch.Name, stored.Name, StringComparison.Ordinal);
        }

        var uriChanged = !string.Equals(predefinedSearch.Uri, stored.Uri, StringComparison.Ordinal);
        if (stored.BuiltIn && (nameChanged || uriChanged))
            throw BuiltInPredefinedSearchException.FixedNameAndUri(stored.Name);

        if (nameChanged)
            await ValidateNameAsync(predefinedSearch.Name, stored.Id);
        if (uriChanged)
            await ValidateUriAsync(predefinedSearch.Uri, stored.Id);

        var storedColumns = stored.Attributes.Select(a => a.MetaverseAttribute).ToList();
        var columns = storedColumns;
        if (columnAttributeIds != null)
        {
            var objectTypeId = stored.MetaverseObjectType.Id;
            var objectType = await Application.Repository.Metaverse.GetMetaverseObjectTypeAsync(objectTypeId, includeChildObjects: true)
                ?? throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchUnknownObjectType), objectTypeId.ToString()));
            columns = ResolveColumns(objectType, columnAttributeIds);
        }

        ValidateDefaultSort(predefinedSearch, stored.Name, columns, storedColumns, stored.DefaultSortAttributeId);

        var objectTypeName = stored.MetaverseObjectType.Name;
        if (predefinedSearch.IsDefaultForMetaverseObjectType == stored.IsDefaultForMetaverseObjectType)
            return (null, objectTypeName);

        if (stored.BuiltIn)
            throw BuiltInPredefinedSearchException.FixedDefault(stored.Name);

        var displaced = predefinedSearch.IsDefaultForMetaverseObjectType
            ? await GetDefaultToDisplaceAsync(stored.MetaverseObjectType, stored.Id)
            : null;
        return (displaced, objectTypeName);
    }

    private async Task ValidateNameAsync(string name, int? excludeId)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchNameRequired)));

        if (name.Length > PredefinedSearch.MaxNameLength)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchNameTooLong), PredefinedSearch.MaxNameLength.ToString()));

        var headers = await Application.Repository.Search.GetPredefinedSearchHeadersAsync();
        var clash = UniqueNames.FindClash(headers.Select(h => new NamedItem<int>(h.Id, h.Name)), name, excludeId);
        if (clash != null)
            throw NameConflictException.PredefinedSearch(name, clash);
    }

    private async Task ValidateUriAsync(string? uri, int? excludeId)
    {
        if (string.IsNullOrEmpty(uri))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchUriRequired)));

        if (uri.Length > PredefinedSearch.MaxUriLength)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchUriTooLong), PredefinedSearch.MaxUriLength.ToString()));

        if (PredefinedSearch.ReservedUris.Contains(uri))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchUriReserved), uri));

        if (!Regex.IsMatch(uri, PredefinedSearch.UriPattern, RegexOptions.None, TimeSpan.FromSeconds(1)))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchUriInvalid), uri));

        var headers = await Application.Repository.Search.GetPredefinedSearchHeadersAsync();
        var clash = headers.FirstOrDefault(h => h.Id != excludeId && string.Equals(h.Uri, uri, StringComparison.OrdinalIgnoreCase));
        if (clash != null)
            throw NameConflictException.PredefinedSearchUri(uri, clash.Uri);
    }

    /// <summary>
    /// The Metaverse Attributes the ids name, in the order given, refusing any that cannot be a column of a search of
    /// this Metaverse Object Type.
    /// </summary>
    private static List<MetaverseAttribute> ResolveColumns(MetaverseObjectType objectType, IReadOnlyList<int> columnAttributeIds)
    {
        if (columnAttributeIds.Count == 0)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchColumnsRequired)));

        var bound = objectType.Attributes.ToDictionary(a => a.Id);
        var columns = new List<MetaverseAttribute>(columnAttributeIds.Count);
        foreach (var id in columnAttributeIds)
        {
            if (!bound.TryGetValue(id, out var attribute))
                throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchColumnNotBound), id.ToString(), objectType.Name));
            if (columns.Contains(attribute))
                throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchColumnDuplicate), attribute.Name));
            if (attribute.Type == AttributeDataType.Binary)
                throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchColumnBinary), attribute.Name));
            columns.Add(attribute);
        }

        return columns;
    }

    private static void ValidateDefaultSortKind(PredefinedSearch predefinedSearch)
    {
        if (predefinedSearch.DefaultSortProperty is not { } property)
            return;

        if (predefinedSearch.DefaultSortAttributeId != null)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchSortBothKinds)));

        if (!Enum.IsDefined(property))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchSortUnknownDate), ((int)property).ToString()));
    }

    /// <summary>
    /// Refuses a default sort the search cannot open with: by an attribute that is not one of the columns it will have,
    /// or, where the sort changes, by one that cannot be sorted by.
    /// </summary>
    private static void ValidateDefaultSort(PredefinedSearch predefinedSearch, string searchName,
        List<MetaverseAttribute> columns, List<MetaverseAttribute> previousColumns, int? previousSortAttributeId)
    {
        ValidateDefaultSortKind(predefinedSearch);
        if (predefinedSearch.DefaultSortAttributeId is not { } attributeId)
            return;

        var column = columns.FirstOrDefault(a => a.Id == attributeId);
        if (attributeId == previousSortAttributeId)
        {
            // An unchanged sort is only refused when this change takes its column away.
            var removed = column == null ? previousColumns.FirstOrDefault(a => a.Id == attributeId) : null;
            if (removed != null)
                throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchSortColumnRemoved), searchName, removed.Name));
            return;
        }

        if (column == null)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchSortAttributeNotColumn), searchName, attributeId.ToString()));

        if (!PredefinedSearch.CanSortBy(column))
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchSortAttributeNotSortable), searchName, column.Name));
    }

    /// <summary>
    /// Checks a new search's criteria tree, at every depth, and makes it ready to store: groups positioned in the order
    /// given, and each criterion holding only what it compares against.
    /// </summary>
    private async Task PrepareCriteriaAsync(List<PredefinedSearchCriteriaGroup> groups, MetaverseObjectType objectType)
    {
        for (var position = 0; position < groups.Count; position++)
        {
            var group = groups[position];
            if (!Enum.IsDefined(group.Type))
                throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchGroupTypeInvalid), group.Type.ToString()));

            group.Position = position;
            foreach (var criterion in group.Criteria)
                await PrepareCriterionAsync(criterion, objectType);

            await PrepareCriteriaAsync(group.ChildGroups, objectType);
        }
    }

    private async Task PrepareCriterionAsync(PredefinedSearchCriteria criterion, MetaverseObjectType objectType)
    {
        ThrowIfSubjectUnusable(criterion);
        if (criterion.MetaverseAttributeId is not { } attributeId)
        {
            PrepareObjectDateCriterion(criterion);
            return;
        }

        var attribute = objectType.Attributes.FirstOrDefault(a => a.Id == attributeId);
        var assigned = attribute != null;

        // Only to tell an attribute of another type apart from one that does not exist.
        attribute ??= await Application.Repository.Metaverse.GetMetaverseAttributeAsync(attributeId);

        var bindingProblem = PredefinedSearchCriterionRules.DescribeBindingProblem(attribute, attributeId, assigned, objectType.Name);
        if (bindingProblem != null)
            throw LocalisedExceptions.Argument(bindingProblem);

        if (PredefinedSearchCriterionRules.Prepare(criterion, attribute!) is { } reason)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchCriterionCannotBeSaved), attribute!.Name, reason));
    }

    /// <summary>
    /// What a criterion saved on its own is held to here: it names exactly one of an attribute and an object date, and
    /// one on an object date is made ready to store. An attribute criterion's value is validated by the caller.
    /// </summary>
    private static void PrepareSingleCriterion(PredefinedSearchCriteria criterion)
    {
        ThrowIfSubjectUnusable(criterion);
        if (criterion.ObjectProperty.HasValue)
            PrepareObjectDateCriterion(criterion);
    }

    private static void ThrowIfSubjectUnusable(PredefinedSearchCriteria criterion)
    {
        if (PredefinedSearchCriterionRules.DescribeSubjectProblem(criterion) is { } problem)
            throw LocalisedExceptions.Argument(problem);
    }

    private static void PrepareObjectDateCriterion(PredefinedSearchCriteria criterion)
    {
        if (PredefinedSearchCriterionRules.PrepareObjectDate(criterion) is { } reason)
            throw LocalisedExceptions.Argument(ServerMessage.Create(nameof(ServerMessages.SearchCriterionCannotBeSaved), criterion.ObjectProperty.ToString()!, reason));
    }

    /// <summary>
    /// The search that gives up being the default of <paramref name="objectType"/> to one about to take it, as it is to
    /// be saved; null when the type has no default.
    /// </summary>
    /// <exception cref="BuiltInPredefinedSearchException">The type is built in, so its default is fixed.</exception>
    private async Task<PredefinedSearch?> GetDefaultToDisplaceAsync(MetaverseObjectType objectType, int? excludeId)
    {
        if (objectType.BuiltIn)
            throw BuiltInPredefinedSearchException.BuiltInTypeKeepsDefault(objectType.Name);

        var headers = await Application.Repository.Search.GetPredefinedSearchHeadersAsync();
        var current = headers.FirstOrDefault(h => h.Id != excludeId && h.IsDefaultForMetaverseObjectType
            && string.Equals(h.MetaverseObjectTypeName, objectType.Name, StringComparison.Ordinal));
        if (current == null)
            return null;

        var displaced = await Application.Repository.Search.GetPredefinedSearchCoreAsync(current.Id);
        if (displaced != null)
            displaced.IsDefaultForMetaverseObjectType = false;
        return displaced;
    }

    private static void StampAsUpdatedBy(PredefinedSearch search, DateTime at, ActivityInitiatorType byType, Guid? byId, string? byName)
    {
        search.LastUpdated = at;
        search.LastUpdatedByType = byType;
        search.LastUpdatedById = byId;
        search.LastUpdatedByName = byName;
    }

    /// <summary>
    /// The search that stops being the default changes too, so it gets an Activity and a version of its own, grouped
    /// under the change that caused it and attributed to the same initiator.
    /// </summary>
    private static async Task<Activity> StartDisplacedDefaultActivityAsync(PredefinedSearch displaced, Activity parent,
        Func<Activity, Task> createActivityAsync)
    {
        var activity = new Activity
        {
            ParentActivityId = parent.Id,
            TargetName = displaced.Name,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchUpdating), displaced.Name)
        };
        await createActivityAsync(activity);
        return activity;
    }

    private async Task CompleteDisplacedDefaultActivityAsync(Activity activity, PredefinedSearch displaced, string newDefaultName, string? changeReason)
    {
        await CapturePredefinedSearchConfigurationChangeAsync(activity, displaced.Id, changeReason);
        activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.PredefinedSearchDefaultRemoved), displaced.Name, newDefaultName);
        await Application.Activities.CompleteActivityAsync(activity);
    }

    private async Task FailPredefinedSearchActivitiesAsync(Exception error, Activity? displacedActivity, Activity activity)
    {
        if (displacedActivity != null)
            await Application.Activities.FailActivityWithErrorAsync(displacedActivity, error);
        await Application.Activities.FailActivityWithErrorAsync(activity, error);
    }

    private static PredefinedSearch PostProcessPredefinedSearch(PredefinedSearch predefinedSearch)
    {
        predefinedSearch.Attributes = predefinedSearch.Attributes.OrderBy(q => q.Position).ToList();
        return predefinedSearch;
    }
    #endregion

    #region predefined search criteria groups
    /// <summary>
    /// Retrieves a single criteria group with its criteria (and their attributes) and immediate child groups.
    /// </summary>
    public async Task<PredefinedSearchCriteriaGroup?> GetPredefinedSearchCriteriaGroupAsync(int groupId)
    {
        return await Application.Repository.Search.GetPredefinedSearchCriteriaGroupAsync(groupId);
    }

    /// <summary>
    /// Creates a new criteria group, attached to the predefined search (top-level) or to a parent group (nested),
    /// and records a configuration-change Activity against the owning search.
    /// </summary>
    public async Task<PredefinedSearchCriteriaGroup> CreatePredefinedSearchCriteriaGroupAsync(int predefinedSearchId, int? parentGroupId, SearchGroupType type, int position, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        return await CreatePredefinedSearchCriteriaGroupCoreAsync(predefinedSearchId, parentGroupId, type, position, changeReason,
            activity => CreatePredefinedSearchActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Creates a new criteria group. API-key initiator overload.
    /// </summary>
    public async Task<PredefinedSearchCriteriaGroup> CreatePredefinedSearchCriteriaGroupAsync(int predefinedSearchId, int? parentGroupId, SearchGroupType type, int position, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        return await CreatePredefinedSearchCriteriaGroupCoreAsync(predefinedSearchId, parentGroupId, type, position, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task<PredefinedSearchCriteriaGroup> CreatePredefinedSearchCriteriaGroupCoreAsync(int predefinedSearchId, int? parentGroupId, SearchGroupType type, int position, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        // The owning search id is supplied by the caller directly (it is required regardless of nesting depth), so
        // no resolution walk is needed here, unlike the update/delete paths below which are keyed by group/criterion id.
        var searchName = await ResolvePredefinedSearchNameAsync(predefinedSearchId);
        var activity = new Activity
        {
            TargetName = searchName,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchAddingGroup), searchName)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Adding a criteria group to Predefined Search '{Name}' (ID: {Id})", LogSanitiser.Sanitise(searchName), predefinedSearchId);
            var result = await Application.Repository.Search.CreatePredefinedSearchCriteriaGroupAsync(predefinedSearchId, parentGroupId, type, position);

            await CapturePredefinedSearchConfigurationChangeAsync(activity, predefinedSearchId, changeReason);
            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchCriteriaGroupAdded), searchName);
            await Application.Activities.CompleteActivityAsync(activity);

            return result;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Updates a criteria group's logic type and position, rolling the configuration-change Activity up to the
    /// owning Predefined Search (resolved by walking the group's parent chain; see
    /// <see cref="JIM.Data.Repositories.ISearchRepository.GetOwningPredefinedSearchIdForGroupAsync"/>). Returns null
    /// if the group does not exist; no Activity is recorded in that case.
    /// </summary>
    public async Task<PredefinedSearchCriteriaGroup?> UpdatePredefinedSearchCriteriaGroupAsync(int groupId, SearchGroupType type, int position, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        return await UpdatePredefinedSearchCriteriaGroupCoreAsync(groupId, type, position, changeReason,
            activity => CreatePredefinedSearchActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Updates a criteria group's logic type and position. API-key initiator overload.
    /// </summary>
    public async Task<PredefinedSearchCriteriaGroup?> UpdatePredefinedSearchCriteriaGroupAsync(int groupId, SearchGroupType type, int position, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        return await UpdatePredefinedSearchCriteriaGroupCoreAsync(groupId, type, position, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task<PredefinedSearchCriteriaGroup?> UpdatePredefinedSearchCriteriaGroupCoreAsync(int groupId, SearchGroupType type, int position, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        // A criteria group has no Activity target type of its own; a change to it is recorded as a configuration
        // change to the Predefined Search it belongs to (see Activity.PredefinedSearchId). When the group cannot be
        // resolved (does not exist), fall through to the plain repository call so behaviour is unchanged and no
        // Activity is recorded for a not-found update.
        var owningSearchId = await Application.Repository.Search.GetOwningPredefinedSearchIdForGroupAsync(groupId);
        if (owningSearchId == null)
            return await Application.Repository.Search.UpdatePredefinedSearchCriteriaGroupAsync(groupId, type, position);

        var owningSearchIdValue = owningSearchId.Value;
        var searchName = await ResolvePredefinedSearchNameAsync(owningSearchIdValue);
        var activity = new Activity
        {
            TargetName = searchName,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchUpdatingGroup), searchName)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Updating criteria group {GroupId} on Predefined Search '{Name}' (ID: {Id})", groupId, LogSanitiser.Sanitise(searchName), owningSearchIdValue);
            var result = await Application.Repository.Search.UpdatePredefinedSearchCriteriaGroupAsync(groupId, type, position);
            if (result != null)
                await CapturePredefinedSearchConfigurationChangeAsync(activity, owningSearchIdValue, changeReason);

            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchCriteriaGroupUpdated), searchName);
            await Application.Activities.CompleteActivityAsync(activity);

            return result;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Deletes a criteria group and its entire subtree, capturing a configuration-change Activity against the
    /// owning Predefined Search (resolved before the delete, since the group is gone afterwards). Returns false if
    /// the group does not exist; no Activity is recorded in that case.
    /// </summary>
    public async Task<bool> DeletePredefinedSearchCriteriaGroupAsync(int groupId, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        return await DeletePredefinedSearchCriteriaGroupCoreAsync(groupId, changeReason,
            activity => CreatePredefinedSearchActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Deletes a criteria group and its entire subtree. API-key initiator overload.
    /// </summary>
    public async Task<bool> DeletePredefinedSearchCriteriaGroupAsync(int groupId, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        return await DeletePredefinedSearchCriteriaGroupCoreAsync(groupId, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task<bool> DeletePredefinedSearchCriteriaGroupCoreAsync(int groupId, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        var owningSearchId = await Application.Repository.Search.GetOwningPredefinedSearchIdForGroupAsync(groupId);
        if (owningSearchId == null)
            return await Application.Repository.Search.DeletePredefinedSearchCriteriaGroupAsync(groupId);

        var owningSearchIdValue = owningSearchId.Value;
        var searchName = await ResolvePredefinedSearchNameAsync(owningSearchIdValue);
        var activity = new Activity
        {
            TargetName = searchName,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchDeletingGroup), searchName)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Deleting criteria group {GroupId} from Predefined Search '{Name}' (ID: {Id})", groupId, LogSanitiser.Sanitise(searchName), owningSearchIdValue);
            var deleted = await Application.Repository.Search.DeletePredefinedSearchCriteriaGroupAsync(groupId);
            if (deleted)
            {
                await CapturePredefinedSearchConfigurationChangeAsync(activity, owningSearchIdValue, changeReason);
                activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchCriteriaGroupDeleted), searchName);
            }
            else
            {
                activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchCriteriaGroupNotFound), searchName);
            }

            await Application.Activities.CompleteActivityAsync(activity);
            return deleted;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }
    #endregion

    #region predefined search criteria
    /// <summary>
    /// Retrieves a single criterion with its Metaverse attribute.
    /// </summary>
    public async Task<PredefinedSearchCriteria?> GetPredefinedSearchCriterionAsync(int criterionId)
    {
        return await Application.Repository.Search.GetPredefinedSearchCriterionAsync(criterionId);
    }

    /// <summary>
    /// Adds a criterion to a criteria group, rolling the configuration-change Activity up to the owning Predefined
    /// Search. Returns null if the group does not exist; no Activity is recorded in that case.
    /// </summary>
    public async Task<PredefinedSearchCriteria?> CreatePredefinedSearchCriterionAsync(int groupId, PredefinedSearchCriteria criterion, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        return await CreatePredefinedSearchCriterionCoreAsync(groupId, criterion, changeReason,
            activity => CreatePredefinedSearchActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Adds a criterion to a criteria group. API-key initiator overload.
    /// </summary>
    public async Task<PredefinedSearchCriteria?> CreatePredefinedSearchCriterionAsync(int groupId, PredefinedSearchCriteria criterion, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        return await CreatePredefinedSearchCriterionCoreAsync(groupId, criterion, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task<PredefinedSearchCriteria?> CreatePredefinedSearchCriterionCoreAsync(int groupId, PredefinedSearchCriteria criterion, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        PrepareSingleCriterion(criterion);
        var owningSearchId = await Application.Repository.Search.GetOwningPredefinedSearchIdForGroupAsync(groupId);
        if (owningSearchId == null)
            return await Application.Repository.Search.CreatePredefinedSearchCriterionAsync(groupId, criterion);

        var owningSearchIdValue = owningSearchId.Value;
        var searchName = await ResolvePredefinedSearchNameAsync(owningSearchIdValue);
        var activity = new Activity
        {
            TargetName = searchName,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchAddingCriterion), searchName)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Adding a criterion to criteria group {GroupId} on Predefined Search '{Name}' (ID: {Id})", groupId, LogSanitiser.Sanitise(searchName), owningSearchIdValue);
            var result = await Application.Repository.Search.CreatePredefinedSearchCriterionAsync(groupId, criterion);
            if (result != null)
                await CapturePredefinedSearchConfigurationChangeAsync(activity, owningSearchIdValue, changeReason);

            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchCriterionAdded), searchName);
            await Application.Activities.CompleteActivityAsync(activity);

            return result;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Updates an existing criterion, rolling the configuration-change Activity up to the owning Predefined Search
    /// (resolved via its containing group; see
    /// <see cref="JIM.Data.Repositories.ISearchRepository.GetOwningPredefinedSearchIdForCriterionAsync"/>). Returns
    /// null if it does not exist; no Activity is recorded in that case.
    /// </summary>
    public async Task<PredefinedSearchCriteria?> UpdatePredefinedSearchCriterionAsync(PredefinedSearchCriteria criterion, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        return await UpdatePredefinedSearchCriterionCoreAsync(criterion, changeReason,
            activity => CreatePredefinedSearchActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Updates an existing criterion. API-key initiator overload.
    /// </summary>
    public async Task<PredefinedSearchCriteria?> UpdatePredefinedSearchCriterionAsync(PredefinedSearchCriteria criterion, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        return await UpdatePredefinedSearchCriterionCoreAsync(criterion, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task<PredefinedSearchCriteria?> UpdatePredefinedSearchCriterionCoreAsync(PredefinedSearchCriteria criterion, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        PrepareSingleCriterion(criterion);
        var owningSearchId = await Application.Repository.Search.GetOwningPredefinedSearchIdForCriterionAsync(criterion.Id);
        if (owningSearchId == null)
            return await Application.Repository.Search.UpdatePredefinedSearchCriterionAsync(criterion);

        var owningSearchIdValue = owningSearchId.Value;
        var searchName = await ResolvePredefinedSearchNameAsync(owningSearchIdValue);
        var activity = new Activity
        {
            TargetName = searchName,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchUpdatingCriterion), searchName)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Updating criterion {CriterionId} on Predefined Search '{Name}' (ID: {Id})", criterion.Id, LogSanitiser.Sanitise(searchName), owningSearchIdValue);
            var result = await Application.Repository.Search.UpdatePredefinedSearchCriterionAsync(criterion);
            if (result != null)
                await CapturePredefinedSearchConfigurationChangeAsync(activity, owningSearchIdValue, changeReason);

            activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchCriterionUpdated), searchName);
            await Application.Activities.CompleteActivityAsync(activity);

            return result;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    /// <summary>
    /// Deletes a criterion, capturing a configuration-change Activity against the owning Predefined Search
    /// (resolved before the delete, since the criterion is gone afterwards). Returns false if it does not exist;
    /// no Activity is recorded in that case.
    /// </summary>
    public async Task<bool> DeletePredefinedSearchCriterionAsync(int criterionId, MetaverseObject? initiatedBy = null, string? changeReason = null)
    {
        return await DeletePredefinedSearchCriterionCoreAsync(criterionId, changeReason,
            activity => CreatePredefinedSearchActivityAsync(activity, initiatedBy));
    }

    /// <summary>
    /// Deletes a criterion. API-key initiator overload.
    /// </summary>
    public async Task<bool> DeletePredefinedSearchCriterionAsync(int criterionId, ApiKey initiatedByApiKey, string? changeReason = null)
    {
        return await DeletePredefinedSearchCriterionCoreAsync(criterionId, changeReason,
            activity => Application.Activities.CreateActivityAsync(activity, initiatedByApiKey));
    }

    private async Task<bool> DeletePredefinedSearchCriterionCoreAsync(int criterionId, string? changeReason, Func<Activity, Task> createActivityAsync)
    {
        var owningSearchId = await Application.Repository.Search.GetOwningPredefinedSearchIdForCriterionAsync(criterionId);
        if (owningSearchId == null)
            return await Application.Repository.Search.DeletePredefinedSearchCriterionAsync(criterionId);

        var owningSearchIdValue = owningSearchId.Value;
        var searchName = await ResolvePredefinedSearchNameAsync(owningSearchIdValue);
        var activity = new Activity
        {
            TargetName = searchName,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Update,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchDeletingCriterion), searchName)
        };
        await createActivityAsync(activity);

        try
        {
            Log.Information("Deleting criterion {CriterionId} from Predefined Search '{Name}' (ID: {Id})", criterionId, LogSanitiser.Sanitise(searchName), owningSearchIdValue);
            var deleted = await Application.Repository.Search.DeletePredefinedSearchCriterionAsync(criterionId);
            if (deleted)
            {
                await CapturePredefinedSearchConfigurationChangeAsync(activity, owningSearchIdValue, changeReason);
                activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchCriterionDeleted), searchName);
            }
            else
            {
                activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.SearchCriterionNotFound), searchName);
            }

            await Application.Activities.CompleteActivityAsync(activity);
            return deleted;
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }
    #endregion

    #region shared helpers

    /// <summary>
    /// Creates the audit Activity for a Predefined Search change attributed to <paramref name="initiatedBy"/>, or to
    /// the System principal when no user is supplied. Mirrors <c>SecurityServer.CreateRoleActivityAsync</c>.
    /// </summary>
    private Task CreatePredefinedSearchActivityAsync(Activity activity, MetaverseObject? initiatedBy) =>
        initiatedBy == null
            ? Application.Activities.CreateSystemActivityAsync(activity)
            : Application.Activities.CreateActivityAsync(activity, initiatedBy);

    /// <summary>
    /// Resolves a Predefined Search's name for use in an Activity's target/message, falling back to a placeholder
    /// when the search cannot be found (the subsequent repository mutation call still surfaces the real failure via
    /// its own exception, which fails the Activity). Mirrors <c>SecurityServer.ResolveRoleNameAsync</c>.
    /// </summary>
    private async Task<string> ResolvePredefinedSearchNameAsync(int predefinedSearchId)
    {
        var search = await Application.Repository.Search.GetPredefinedSearchCoreAsync(predefinedSearchId);
        return search?.Name ?? $"Unknown (ID: {predefinedSearchId})";
    }

    /// <summary>
    /// Captures a versioned, metadata-only configuration snapshot of a Predefined Search (its definition, result
    /// attributes and full criteria graph) onto its audit Activity via the shared
    /// ConfigurationChangeCaptureService (which owns the toggle, dedupe-guard, versioning and best-effort
    /// behaviours). The search is reloaded with its full graph so the snapshot reflects persisted truth; call it
    /// after the change has been persisted. Shared by the search's own definition update and every criteria
    /// group/criterion mutation, since all roll up into the same search's configuration change history (see
    /// <see cref="Activity.PredefinedSearchId"/>).
    /// </summary>
    private async Task CapturePredefinedSearchConfigurationChangeAsync(Activity activity, int predefinedSearchId, string? changeReason)
    {
        await Application.ConfigurationChangeCapture.CaptureChangeAsync(activity, changeReason,
            ActivityTargetType.PredefinedSearch, predefinedSearchId,
            async hashKey =>
            {
                var persisted = await Application.Repository.Search.GetPredefinedSearchAsync(predefinedSearchId); // Full graph load
                return persisted == null ? null : Application.ConfigurationSnapshots.CreateSnapshot(persisted, hashKey);
            },
            $"Predefined Search {predefinedSearchId}");
    }

    /// <summary>
    /// Records a System-attributed Create Activity and version-1 baseline snapshot for a built-in Predefined Search
    /// that has just been seeded, grouping it under the seeding pass's parent Activity. Unlike Roles and Schedules
    /// (which are created individually through their server's audited create path), the built-in Predefined Searches
    /// are persisted together in one cross-referencing repository batch; re-routing that batch through individual
    /// audited creates would risk the reference resolution (the searches share the just-seeded Metaverse Object Types
    /// and Attributes). Recording the baseline after the batch keeps that persistence untouched while still giving each
    /// built-in search a visible, System-attributed origin in its change history and under System Initialisation.
    /// Idempotency is the caller's responsibility: <see cref="SeedingServer"/> only calls this for searches it created
    /// in the current pass (a restart where they already exist creates none), so it is safe even when configuration
    /// change tracking is disabled and no snapshot is recorded.
    /// </summary>
    internal async Task RecordSeededPredefinedSearchBaselineAsync(int predefinedSearchId, string searchName, Guid parentActivityId)
    {
        var activity = new Activity
        {
            TargetName = searchName,
            TargetType = ActivityTargetType.PredefinedSearch,
            TargetOperationType = ActivityTargetOperationType.Create,
            ParentActivityId = parentActivityId,
            MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.CreatedBuiltInPredefinedSearch), searchName)
        };
        await Application.Activities.CreateSystemActivityAsync(activity);

        try
        {
            await CapturePredefinedSearchConfigurationChangeAsync(activity, predefinedSearchId,
                "Built-in Predefined Search created automatically by JIM.");
            await Application.Activities.CompleteActivityAsync(activity);
        }
        catch (Exception ex)
        {
            await Application.Activities.FailActivityWithErrorAsync(activity, ex);
            throw;
        }
    }

    #endregion
}
