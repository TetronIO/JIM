// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.History;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Models.Utility;
namespace JIM.Data.Repositories;

public interface IMetaverseRepository
{
    #region object types
    public Task<List<MetaverseObjectType>> GetMetaverseObjectTypesAsync(bool includeChildObjects);

    public Task<List<MetaverseObjectTypeHeader>> GetMetaverseObjectTypeHeadersAsync();

    public Task<MetaverseObjectType?> GetMetaverseObjectTypeAsync(int id, bool includeChildObjects);

    public Task<MetaverseObjectType?> GetMetaverseObjectTypeAsync(string name, bool includeChildObjects, bool withChangeTracking = false);

    public Task<MetaverseObjectType?> GetMetaverseObjectTypeByPluralNameAsync(string pluralName, bool includeChildObjects);

    /// <summary>
    /// Creates a new Metaverse Object Type. Caller is responsible for ensuring Name and
    /// PluralName are unique and that BuiltIn is set appropriately (false for customer-created types).
    /// </summary>
    /// <param name="metaverseObjectType">The object type to create.</param>
    public Task CreateMetaverseObjectTypeAsync(MetaverseObjectType metaverseObjectType);

    public Task UpdateMetaverseObjectTypeAsync(MetaverseObjectType metaverseObjectType);

    /// <summary>
    /// Deletes a Metaverse Object Type. The caller (application layer) is responsible for enforcing the safeguards
    /// (built-in protection, and refusing while Metaverse Objects of the type or Synchronisation Rules targeting it
    /// exist); this method performs the row removal only. The database cascade-removes the type's attribute bindings,
    /// Predefined Searches and Example Data Template entries, and sets Object Matching Rule references to null.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The id of the object type to delete.</param>
    public Task DeleteMetaverseObjectTypeAsync(int metaverseObjectTypeId);

    /// <summary>
    /// Returns every configuration object that references the Metaverse Object Type, categorised by kind:
    /// Synchronisation Rules targeting it (a hard block for deletion), and the softer references (Predefined Searches,
    /// Example Data Templates, and custom attribute bindings) that are cascade-removed when a deletion proceeds. Backs
    /// the deletion impact preview.
    /// </summary>
    public Task<List<ObjectTypeReference>> GetMetaverseObjectTypeReferencesAsync(int metaverseObjectTypeId);
    #endregion

    #region objects
    public Task<MetaverseObject?> GetMetaverseObjectAsync(Guid id);

    /// <summary>
    /// As <see cref="GetMetaverseObjectAsync"/>, but additionally eager-loads the per-value Attribute
    /// Priority provenance navigations (the contributing Connected System and Synchronisation Rule).
    /// A deliberately separate, heavier retrieval for single-object read paths (REST API, Metaverse
    /// Object views); the base overload is on the synchronisation join hot path and must stay lean.
    /// </summary>
    public Task<MetaverseObject?> GetMetaverseObjectWithProvenanceAsync(Guid id);

    /// <summary>
    /// Batch-loads Metaverse Objects by ID with their attribute values, using <c>AsNoTracking</c>. Used by the
    /// Temporal Scope Reconciler (issue #892) to evaluate export scope in memory for outbound candidates.
    /// </summary>
    public Task<List<MetaverseObject>> GetMetaverseObjectsByIdsNoTrackingAsync(IEnumerable<Guid> ids);

    /// <summary>
    /// The identifiers of every Metaverse Object of one type, for a caller that loads them in batches behind this read
    /// (Npgsql allows one command per connection, so streaming the objects while writing is not an option).
    /// </summary>
    public Task<List<Guid>> GetMetaverseObjectIdsOfTypeAsync(int metaverseObjectTypeId);

    /// <summary>
    /// Batch-loads Metaverse Objects by ID with their Type and attribute values, TRACKED, for callers that
    /// mutate and persist the loaded graph in the same context (#1537's deletion recall). The no-tracking
    /// sibling above is unusable there: without identity resolution it materialises duplicate instances of
    /// shared principals (each object's <c>MetaverseObjectType</c>), and persisting alongside anything the
    /// context already tracks (a re-elected survivor's hydration) throws an identity conflict on attach.
    /// Only a real database exhibits this; the in-memory test provider always tracks and masks it.
    /// </summary>
    public Task<List<MetaverseObject>> GetMetaverseObjectsByIdsForUpdateAsync(IEnumerable<Guid> ids);

    /// <summary>
    /// The cached display names of the given Metaverse Objects, keyed by id, for naming an object in a
    /// message without loading its attribute values (issue #1398). Objects that do not exist are absent
    /// from the result; objects with no cached name map to null.
    /// </summary>
    public Task<Dictionary<Guid, string?>> GetMetaverseObjectDisplayNamesAsync(IReadOnlyCollection<Guid> ids);

    /// <summary>
    /// Returns up to <paramref name="maxResults"/> Metaverse Object ids currently flagged
    /// <c>ScopeReviewPending</c> by the Temporal Scope Reconciler (issue #892), ordered by id. Backed by a
    /// partial index so the query stays O(flagged). Used by the sync engine to drain flagged Metaverse Objects
    /// into export re-evaluation.
    /// </summary>
    public Task<List<Guid>> GetMetaverseObjectIdsWithScopeReviewPendingAsync(int maxResults);

    /// <summary>
    /// Clears the <c>ScopeReviewPending</c> flag on Metaverse Objects the sync engine has re-evaluated for export
    /// scope, unless an export Synchronisation Rule changed since the run read its rules or the object was written
    /// since the run loaded it; see <c>ISyncRepository.ClearMetaverseObjectScopeReviewPendingAsync</c>.
    /// </summary>
    public Task<bool> ClearMetaverseObjectScopeReviewPendingAsync(IReadOnlyDictionary<Guid, uint> seenRowVersions, DateTime? exportRulesReadWatermark);

    /// <summary>
    /// Clears the <c>ScopeReviewPending</c> flag on every Metaverse Object of a type no enabled export Synchronisation
    /// Rule covers, in one statement (#2615); see <c>ISyncRepository.ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync</c>.
    /// </summary>
    public Task<int> ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync(IReadOnlyCollection<int> coveredMetaverseObjectTypeIds, DateTime? exportRulesReadWatermark);

    /// <summary>
    /// Flags every Metaverse Object of the given type <c>ScopeReviewPending</c> (issue #1925); see
    /// <c>ISyncRepository.FlagMetaverseObjectsOfTypeForScopeReviewAsync</c>.
    /// </summary>
    public Task<int> FlagMetaverseObjectsOfTypeForScopeReviewAsync(int metaverseObjectTypeId);

    /// <summary>
    /// Flags the given Metaverse Objects <c>ScopeReviewPending</c> (issue #2318); see
    /// <c>ISyncRepository.FlagMetaverseObjectsForScopeReviewAsync</c>.
    /// </summary>
    public Task<int> FlagMetaverseObjectsForScopeReviewAsync(IReadOnlyCollection<Guid> ids);

    /// <summary>
    /// Returns the reference attribute values held by OTHER Metaverse Objects that point at any of the given
    /// Metaverse Objects, excluding references held by objects that are themselves in the given set. Called
    /// before deletion so reference recall can stage membership-removal Pending Exports (issue #908).
    /// </summary>
    public Task<List<MvoReferenceRecallCandidate>> GetMetaverseObjectReferenceRecallCandidatesAsync(
        IReadOnlyCollection<Guid> referencedMetaverseObjectIds);

    /// <summary>
    /// Summary-tier load of referencing Metaverse Objects for reference recall staging (#1003):
    /// id, type id and display name, plus only the attribute values whose attribute ids are in
    /// <paramref name="scopingAttributeIds"/>. Never materialises the objects' full attribute graphs.
    /// </summary>
    public Task<List<MetaverseObjectRecallSummary>> GetMetaverseObjectRecallSummariesAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> scopingAttributeIds);

    /// <summary>
    /// Bulk-updates the Temporal Scope Reconciler bookkeeping on a set of Metaverse Objects (issue #892):
    /// advances <c>LastScopeEvaluatedAt</c> to <paramref name="nowUtc"/> for every evaluated object, and sets
    /// <c>ScopeReviewPending</c> for those in <paramref name="flaggedIds"/>. A flag already set is left set: another
    /// rule's sweep or a configuration change (#1925) may have raised it, and one rule finding the object in
    /// agreement with its own scope says nothing about theirs. The synchronisation that re-evaluates the object
    /// clears it. No-op when <paramref name="evaluatedIds"/> is empty.
    /// </summary>
    public Task MarkMetaverseObjectsScopeEvaluatedAsync(IReadOnlyCollection<Guid> evaluatedIds, IReadOnlyCollection<Guid> flaggedIds, DateTime nowUtc);

    /// <summary>
    /// Loads a Metaverse Object with attribute loading controlled by the specified strategy.
    /// <see cref="MvoAttributeLoadStrategy.CappedMva"/> caps MVA values and includes per-attribute total counts.
    /// Change history is NOT loaded eagerly; the change-row count is surfaced on the result so callers
    /// can render a count badge, and the change rows themselves are loaded via
    /// <see cref="GetMvoChangeHistoryAsync"/>.
    /// </summary>
    public Task<MvoDetailResult?> GetMetaverseObjectDetailAsync(Guid id, MvoAttributeLoadStrategy loadStrategy);

    /// <summary>
    /// Gets who made a Metaverse Object's earliest and latest changes: its Created By and Last Updated By, as the
    /// portal's Properties tab shows them. Both null when the object has no change history (change tracking off, or
    /// the history purged).
    /// </summary>
    public Task<(MvoChangeInitiatorSummary? Earliest, MvoChangeInitiatorSummary? Latest)> GetMetaverseObjectChangeInitiatorsAsync(Guid metaverseObjectId);

    /// <summary>
    /// Returns a page of change-history records for a Metaverse Object, projected into a flat DTO
    /// so the full entity graph is not materialised. Ordered by <c>ChangeTime</c> descending.
    /// </summary>
    /// <param name="metaverseObjectId">The MVO whose change history is being read.</param>
    /// <param name="page">1-based page number.</param>
    /// <param name="pageSize">Rows per page; clamp to a sensible upper bound at the call site.</param>
    /// <returns>The page of changes plus the total count of change records for the MVO.</returns>
    public Task<(List<MvoChangeHistoryDto> Items, int TotalCount)> GetMvoChangeHistoryAsync(Guid metaverseObjectId, int page, int pageSize);

    /// <summary>
    /// The change a Run Profile Execution Item recorded on its Metaverse Object, in the change-history shape (#2033);
    /// null when it recorded none. Read by item, so a change whose object has since been deleted is found.
    /// </summary>
    public Task<MvoChangeHistoryDto?> GetMvoChangeForExecutionItemAsync(Guid runProfileExecutionItemId);

    /// <summary>
    /// One window of the values recorded by the given Metaverse Object changes (#2498), with the total when
    /// <see cref="ChangeValueRowQuery.IncludeTotalCount"/> asks for it. Each value's contributing Connected System is
    /// resolved as change history resolves it.
    /// </summary>
    public Task<RangeResultSet<MvoChangeValueRow>> GetMvoChangeValueRowsAsync(ChangeValueRowQuery query);

    /// <summary>
    /// A summary of each given change's normalised value rows (#2498): how many are Sets, Adds and Removes, and the
    /// one Synchronisation Rule they agree on. A change with no values is omitted.
    /// </summary>
    public Task<List<ChangeValueSummary>> GetMvoChangeValueSummariesAsync(IReadOnlyCollection<Guid> changeIds);

    /// <summary>
    /// How many of each attribute's normalised value rows on one change are Sets, Adds and Removes (#2498).
    /// </summary>
    public Task<List<ChangeValueAttributeSummary>> GetMvoChangeAttributeValueSummariesAsync(Guid changeId);

    public Task<MetaverseObjectHeader?> GetMetaverseObjectHeaderAsync(Guid id);

    /// <summary>
    /// The Metaverse Object Type plural name of each given Metaverse Object that still exists, keyed by its id (#2052):
    /// what tells whether it exists, and what a link to it needs. An id that no longer exists is absent.
    /// </summary>
    public Task<Dictionary<Guid, string>> GetExistingMetaverseObjectTypePluralNamesAsync(IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// Gets every value a Metaverse Object holds for the given attributes (#348), uncapped, so scoping can be explained
    /// against exactly the values synchronisation compares: a capped multi-valued load could change which value comes
    /// first. Values carry their scalar fields, attribute id and asserted-null flag only.
    /// </summary>
    public Task<List<MetaverseObjectAttributeValue>> GetMetaverseObjectAttributeValuesAsync(Guid metaverseObjectId, IReadOnlyCollection<int> attributeIds);

    #region value provenance (#399)

    /// <summary>
    /// Returns the origin of every attribute holding at least one value (asserted-null rows included) on a
    /// Metaverse Object (#399): what the Inspect view's Source column, contribution bar and Group by Source are
    /// built from. Groups in SQL rather than loading every value, so a multi-valued attribute with a large number
    /// of values costs one grouped aggregate, not a row per value. Returns null when the Metaverse Object does
    /// not exist.
    /// </summary>
    public Task<MetaverseObjectProvenance?> GetMetaverseObjectProvenanceAsync(Guid metaverseObjectId);

    /// <summary>
    /// The Metaverse Object Type id of a Metaverse Object, or null when it does not exist (#399).
    /// </summary>
    public Task<int?> GetMetaverseObjectTypeIdAsync(Guid metaverseObjectId);

    /// <summary>
    /// The current values of one attribute on a Metaverse Object, formatted for display with their origin,
    /// capped at <paramref name="cap"/> alongside the true total count (#399).
    /// </summary>
    public Task<(List<ProvenanceValue> Values, int TotalCount)> GetMetaverseAttributeCurrentValuesAsync(
        Guid metaverseObjectId, int attributeId, int cap);

    /// <summary>
    /// The Metaverse Object's joined Connected System Object in <paramref name="connectedSystemId"/> that a
    /// current attribute value's contributor names (#399): when <paramref name="contributingSyncRuleId"/> is
    /// known, the joined object of that rule's Connected System Object Type is preferred; otherwise the first
    /// joined object in the system is returned. Null when no Connected System Object is joined in that system.
    /// </summary>
    public Task<ProvenanceConnectedSystemObject?> GetContributingConnectedSystemObjectAsync(
        Guid metaverseObjectId, int connectedSystemId, int? contributingSyncRuleId);

    /// <summary>
    /// The Metaverse Object's joined Connected System Object of a specific Connected System and Connected System
    /// Object Type, with its attribute values and object type (including its attribute definitions) loaded, for
    /// evaluating an Attribute Priority source candidate's value (#399). Null when no such object is joined.
    /// </summary>
    public Task<ConnectedSystemObject?> GetJoinedConnectedSystemObjectForProvenanceAsync(
        Guid metaverseObjectId, int connectedSystemId, int connectedSystemObjectTypeId);

    /// <summary>
    /// The most recent recorded change that added an attribute's current value on a Metaverse Object (#399): the
    /// causing Activity (and execution item), when, and who or what initiated it. Null when change tracking has
    /// recorded no Add for the attribute.
    /// </summary>
    public Task<ProvenanceChange?> GetLastAttributeSetChangeAsync(Guid metaverseObjectId, int attributeId);

    /// <summary>
    /// The raw Add/Remove value-change rows for one attribute on a Metaverse Object, newest change first and
    /// capped at <paramref name="rawCap"/> rows (#399). Deliberately unpaired: pairing a single-valued attribute's
    /// Remove-then-Add into one <c>Set</c> entry is <c>JIM.Application.Utilities.ProvenanceLogic.PairAttributeHistory</c>,
    /// a pure function so it is unit-testable without a database.
    /// </summary>
    public Task<List<MetaverseAttributeHistoryRawEntry>> GetAttributeHistoryRawEntriesAsync(
        Guid metaverseObjectId, int attributeId, int rawCap);

    /// <summary>
    /// The Generated Values a Metaverse Object holds (#399): one per attribute a Generated Value Attribute Flow is
    /// responsible for, in every stored assignment state: an assignment is saved only once its value is on the
    /// object (Committed, or later Remediated or NeedsDecision; Proposed is never persisted, #1904). Whether the
    /// value is the one in use is <see cref="GeneratedValueOwnership.IsCurrentValue"/>.
    /// </summary>
    public Task<List<GeneratedValueOwnership>> GetGeneratedValueOwnershipsAsync(Guid metaverseObjectId);

    #endregion

    public Task UpdateMetaverseObjectAsync(MetaverseObject metaverseObject);

    /// <summary>
    /// Deletes the named attribute value rows of a Metaverse Object, and in the same transaction saves the object's own
    /// columns (its scope review flag, its unsynchronised changes, its cached name) and the change records it carries
    /// (#3059). Writes the object's columns only, never its graph, so it is safe for an object loaded on another context.
    /// </summary>
    /// <param name="metaverseObject">The object, with the values already taken off <see cref="MetaverseObject.AttributeValues"/>.</param>
    /// <param name="valueIds">The value rows to delete; each must belong to the object.</param>
    public Task RemoveMetaverseObjectAttributeValuesAsync(MetaverseObject metaverseObject, IReadOnlyCollection<Guid> valueIds);

    /// <summary>
    /// Counts, in one set-based read, what the Metaverse Objects holding an attribute's values look like today, from
    /// which the impact of any change of the attribute's contribution mode is read (#3059).
    /// </summary>
    public Task<ContributionModeImpactCounts> GetContributionModeImpactCountsAsync(int attributeId);

    public Task CreateMetaverseObjectAsync(MetaverseObject metaverseObject);

    /// <summary>
    /// Creates multiple Metaverse Objects in a single batch operation.
    /// This is more efficient than calling CreateMetaverseObjectAsync for each object.
    /// </summary>
    /// <param name="metaverseObjects">The list of Metaverse Objects to create.</param>
    public Task CreateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects);

    /// <summary>
    /// Updates multiple Metaverse Objects in a single batch operation.
    /// This is more efficient than calling UpdateMetaverseObjectAsync for each object.
    /// </summary>
    /// <param name="metaverseObjects">The list of Metaverse Objects to update.</param>
    public Task UpdateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects);

    public Task<MetaverseObject?> GetMetaverseObjectByTypeAndAttributeAsync(MetaverseObjectType metaverseObjectType, MetaverseAttribute metaverseAttribute, string attributeValue);

    /// <summary>
    /// Gets the Metaverse Object of a type whose Guid-typed attribute holds a value, such as the <c>Object GUID</c> an
    /// SSO sign-in names (#2438).
    /// </summary>
    public Task<MetaverseObject?> GetMetaverseObjectByTypeAndAttributeAsync(MetaverseObjectType metaverseObjectType, MetaverseAttribute metaverseAttribute, Guid attributeValue);

    public Task<int> GetMetaverseObjectCountAsync();

    public Task<int> GetMetaverseObjectOfTypeCountAsync(int metaverseObjectTypeId);

    /// <summary>
    /// For each of the given Metaverse Object Types, how many of its Metaverse Objects are flagged for review against
    /// every export rule at the next synchronisation of any Connected System (<c>ScopeReviewPending</c>). Types with none
    /// flagged are absent from the dictionary. One read however many types are asked about, served by the partial index on
    /// the flag.
    /// </summary>
    public Task<Dictionary<int, int>> GetExportReviewPendingCountsAsync(IReadOnlyCollection<int> metaverseObjectTypeIds);

    /// <summary>
    /// Gets the count of Metaverse Objects with optional filtering by type, search query, or specific attribute value.
    /// Optimised for fast counting without loading entity data.
    /// </summary>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <param name="searchQuery">Optional search query to filter by display name (partial match, case-insensitive).</param>
    /// <param name="filterAttributeName">Optional attribute name to filter by (must be used with filterAttributeValue).</param>
    /// <param name="filterAttributeValue">Optional attribute value to filter by (exact match, case-insensitive).</param>
    /// <returns>The count of matching Metaverse Objects.</returns>
    public Task<int> GetMetaverseObjectsCountAsync(
        int? objectTypeId = null,
        string? searchQuery = null,
        string? filterAttributeName = null,
        string? filterAttributeValue = null);

    /// <summary>
    /// Gets a paginated list of lightweight Metaverse Object headers with only the attributes defined
    /// in the PredefinedSearch projected directly in SQL. No EF Include chain is used — attribute values
    /// are projected inline for optimum performance at scale (100k+ objects).
    /// </summary>
    /// <param name="predefinedSearch">The predefined search defining the object type, criteria groups, and display attributes.</param>
    /// <param name="page">The page number (1-based).</param>
    /// <param name="pageSize">The number of items per page (max 100).</param>
    /// <param name="searchQuery">Optional search query to filter across all string attribute values.</param>
    /// <param name="sortBy">Optional attribute name to sort by.</param>
    /// <param name="sortDescending">Whether to sort in descending order.</param>
    /// <param name="hasAttributeId">Optional attribute presence filter: restricts results to Metaverse Objects of the
    /// type that hold at least one value row for this attribute. Matches the predicate used by
    /// <see cref="GetAttributeValueObjectCountsByTypeAsync"/> so the "objects with a value" counts surfaced by the
    /// attribute-deletion safeguards agree exactly with this filtered list.</param>
    public Task<PagedResultSet<MetaverseObjectHeader>> GetMetaverseObjectHeadersPagedAsync(
        PredefinedSearch predefinedSearch,
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        int? hasAttributeId = null);

    /// <summary>
    /// Gets a window of lightweight Metaverse Object headers addressed by absolute offset and count, for
    /// virtualised (infinite-scroll) list views. Shares its query, projection and filtering with
    /// <see cref="GetMetaverseObjectHeadersPagedAsync"/>; the only difference is the caller supplies an absolute
    /// <paramref name="offset"/> rather than a page number, so arbitrary scroll windows can be fetched directly.
    /// </summary>
    /// <param name="predefinedSearch">The Predefined Search defining the object type, projected attributes and criteria.</param>
    /// <param name="offset">The zero-based index of the first item to return (clamped to zero if negative).</param>
    /// <param name="count">The number of items to return; clamped to 500, which no realistic viewport reaches.</param>
    /// <param name="searchQuery">Optional search query to filter across all string attribute values.</param>
    /// <param name="sortBy">Optional attribute name to sort by.</param>
    /// <param name="sortDescending">Whether to sort in descending order.</param>
    /// <param name="hasAttributeId">Optional attribute presence filter; see <see cref="GetMetaverseObjectHeadersPagedAsync"/>.</param>
    /// <param name="includeTotalCount">
    /// Whether to count the whole match set alongside the window. Counting is a second query over every matching
    /// object and is what a window read spends most of its time on, so a scroller that already knows the total (the
    /// filters have not changed since it last asked) should pass false and reuse it. When false,
    /// <see cref="RangeResultSet{T}.TotalResults"/> comes back null rather than zero.
    /// </param>
    public Task<RangeResultSet<MetaverseObjectHeader>> GetMetaverseObjectHeadersRangeAsync(
        PredefinedSearch predefinedSearch,
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        int? hasAttributeId = null,
        bool includeTotalCount = true);

    /// <summary>
    /// Gets a paginated list of Metaverse Objects with optional filtering by type, search query, or specific attribute value.
    /// </summary>
    /// <param name="page">The page number (1-based).</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <param name="searchQuery">Optional search query to filter by display name.</param>
    /// <param name="sortDescending">Whether to sort in descending order by created date.</param>
    /// <param name="attributes">Optional list of attribute names to include. Use "*" to include all attributes. DisplayName is always included.</param>
    /// <param name="filterAttributeName">Optional attribute name to filter by (must be used with filterAttributeValue).</param>
    /// <param name="filterAttributeValue">Optional attribute value to filter by (exact match, case-insensitive).</param>
    /// <returns>A paged result set of Metaverse Object headers.</returns>
    public Task<PagedResultSet<MetaverseObjectHeader>> GetMetaverseObjectsAsync(
        int page,
        int pageSize,
        int? objectTypeId = null,
        string? searchQuery = null,
        bool sortDescending = true,
        IEnumerable<string>? attributes = null,
        string? filterAttributeName = null,
        string? filterAttributeValue = null);

    /// <summary>
    /// Finds the distinct Metaverse Objects of a type that hold any of <paramref name="values"/> for an attribute: the
    /// lookup behind an Object Matching Rule's import join (#2052). One query covers every value, so several values
    /// that all belong to one Metaverse Object are one match, and values belonging to different ones are several.
    /// </summary>
    /// <param name="valueType">The attribute's data type. The values are typed accordingly: <see cref="string"/>,
    /// <see cref="int"/>, <see cref="long"/>, <see cref="decimal"/> or <see cref="Guid"/>.</param>
    /// <param name="caseSensitive">For Text, whether a value must match case exactly.</param>
    /// <param name="take">The most ids to return, in id order.</param>
    public Task<IReadOnlyList<Guid>> FindMetaverseObjectIdsByMatchValuesAsync(int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive, int take);

    /// <summary>
    /// How many distinct Metaverse Objects <see cref="FindMetaverseObjectIdsByMatchValuesAsync"/> would find with no
    /// limit (#2052).
    /// </summary>
    public Task<int> CountMetaverseObjectsByMatchValuesAsync(int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive);

    /// <summary>
    /// For each of <paramref name="values"/> separately, the first <paramref name="takePerValue"/> distinct Metaverse
    /// Objects of the type holding it, in id order, compared exactly as <see cref="FindMetaverseObjectIdsByMatchValuesAsync"/>
    /// compares: a page of import joins' lookups in one round trip (#2020). Each row carries the caller's own value object.
    /// </summary>
    public Task<IReadOnlyList<(object Value, Guid MetaverseObjectId)>> FindMetaverseObjectIdsByEachMatchValueAsync(int metaverseObjectTypeId, int metaverseAttributeId, AttributeDataType valueType, IReadOnlyList<object> values, bool caseSensitive, int takePerValue);

    /// <summary>
    /// Deletes a Metaverse Object from the database.
    /// </summary>
    /// <param name="metaverseObject">The Metaverse Object to delete.</param>
    public Task DeleteMetaverseObjectAsync(MetaverseObject metaverseObject);

    /// <summary>
    /// Explicitly loads the AttributeValues (and their Attribute navigation) for an MVO
    /// that was queried without them. Used to capture final attribute state before deletion.
    /// </summary>
    /// <param name="metaverseObject">The MVO to load attribute values for.</param>
    public Task LoadMetaverseObjectAttributeValuesAsync(MetaverseObject metaverseObject);

    /// <summary>
    /// Sets the DeletedMetaverseObjectId on a change record via raw SQL.
    /// Used as a safety measure after saving deletion change records, since EF Core
    /// entity tracking state after MVO deletion may not persist the value correctly.
    /// </summary>
    public Task SetDeletedMetaverseObjectIdAsync(Guid changeId, Guid metaverseObjectId);

    /// <summary>
    /// Inserts a MetaverseObjectChange and its attribute changes via raw SQL,
    /// bypassing the EF Core change tracker. Used for deletion change records to avoid
    /// SaveChangesAsync flushing other tracked entities with stale FK references.
    /// </summary>
    public Task CreateMetaverseObjectChangeDirectAsync(MetaverseObjectChange change);

    /// <summary>
    /// Gets Metaverse Objects that are eligible for automatic deletion based on deletion rules.
    /// Returns MVOs where:
    /// - Origin = Projected (not Internal - protects admin accounts)
    /// - Type.DeletionRule = WhenLastConnectorDisconnected
    /// - LastConnectorDisconnectedDate + GracePeriodDays <= now
    /// - No Connected System Objects remain
    /// </summary>
    /// <param name="maxResults">Maximum number of results to return.</param>
    /// <returns>List of MVOs eligible for deletion.</returns>
    public Task<List<MetaverseObject>> GetMetaverseObjectsEligibleForDeletionAsync(int maxResults = 100);

    /// <summary>
    /// Gets MVOs whose deletion rule is triggered by deleting the specified Connected System.
    /// An MVO qualifies when it is Projected (not internal), is not already pending deletion, and either:
    /// - Has DeletionRule = WhenLastConnectorDisconnected and is ONLY connected to the specified system, or
    /// - Has DeletionRule = WhenAuthoritativeSourceDisconnected, the specified system is a listed source, and
    ///   the configured trigger mode is satisfied (#119): Specific mode triggers on any listed source's
    ///   removal; All mode triggers only when no OTHER listed source still holds a joined CSO. An empty
    ///   source list falls back to WhenLastConnectorDisconnected semantics, matching the sync engine.
    /// Shares its predicate with <see cref="GetMvosOrphanedByConnectedSystemDeletionCountAsync"/> so the
    /// deletion preview always agrees with what execution marks.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System being deleted.</param>
    /// <returns>List of MVOs that will become orphaned.</returns>
    public Task<List<MetaverseObject>> GetMvosOrphanedByConnectedSystemDeletionAsync(int connectedSystemId);

    /// <summary>
    /// Counts the MVOs <see cref="GetMvosOrphanedByConnectedSystemDeletionAsync"/> would return, using the
    /// same mode-aware predicate, for the Connected System deletion preview (#119).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System being deleted.</param>
    /// <returns>The number of MVOs that will be marked for deletion.</returns>
    public Task<int> GetMvosOrphanedByConnectedSystemDeletionCountAsync(int connectedSystemId);

    /// <summary>
    /// Counts the MVOs <see cref="GetMvosOrphanedByConnectedSystemDeletionAsync"/> would return whose type has a
    /// grace period, so marking schedules their deletion for later rather than making them eligible at once. Shares
    /// the same predicate, so it is always a subset of <see cref="GetMvosOrphanedByConnectedSystemDeletionCountAsync"/>.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System being deleted.</param>
    /// <returns>The number of MVOs whose deletion would be scheduled after a grace period.</returns>
    public Task<int> GetMvosOrphanedByConnectedSystemDeletionWithGracePeriodCountAsync(int connectedSystemId);

    /// <summary>
    /// Counts the MVOs joined to the specified Connected System that also hold a connector in another Connected
    /// System, so deleting the system leaves them joined elsewhere. A second connector in the same system does not
    /// count.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System being deleted.</param>
    /// <returns>The number of MVOs joined both to this system and to another.</returns>
    public Task<int> GetMvosJoinedToOtherConnectedSystemsCountAsync(int connectedSystemId);

    /// <summary>
    /// Marks MVOs as disconnected by setting their LastConnectorDisconnectedDate, recording the deleted
    /// Connected System as the deletion trigger and persisting the decision-time policy snapshot (#119).
    /// Used when a Connected System is deleted to prepare orphaned MVOs for housekeeping deletion.
    /// MVOs already pending deletion are skipped so an earlier decision's markers are never overwritten.
    /// </summary>
    /// <param name="mvoIds">The IDs of the MVOs to mark as disconnected.</param>
    /// <param name="deletionTriggeredBySystemId">The Connected System whose deletion triggered the marking.</param>
    /// <param name="deletionTriggeredBySystemName">The display name of that system; the name snapshot survives the system's deletion.</param>
    /// <param name="deletionPolicySnapshotJson">The serialised decision-time MvoDeletionPolicySnapshot, or null when the policy facts could not be determined.</param>
    /// <returns>The number of MVOs updated.</returns>
    public Task<int> MarkMvosAsDisconnectedAsync(IEnumerable<Guid> mvoIds, int deletionTriggeredBySystemId, string deletionTriggeredBySystemName, string? deletionPolicySnapshotJson);

    /// <summary>
    /// Marks MVOs as disconnected with no triggering system (#1605): the state-convergent zero-join pass's
    /// sibling of <see cref="MarkMvosAsDisconnectedAsync"/>, for objects given their type's Deletion Rule
    /// from state (no joined Connected System Object at all) rather than from a specific system's
    /// disconnection. Records the initiator triad from the run's Activity (there is no triggering system to
    /// attribute it to) and the decision-time policy snapshot. MVOs already pending deletion are skipped so
    /// an earlier decision's markers are never overwritten.
    /// </summary>
    /// <param name="markings">Each Metaverse Object to mark, with the Run Profile Execution Item recording its
    /// marking. The item is recorded on the object so the housekeeping deletion that follows can name the run that
    /// scheduled it (#1811).</param>
    /// <param name="initiatedByType">The initiator type of the run that found the object had no connector remaining.</param>
    /// <param name="initiatedById">The initiator id, when the initiator is a Person.</param>
    /// <param name="initiatedByName">The initiator's display name snapshot.</param>
    /// <param name="deletionPolicySnapshotJson">The serialised decision-time MvoDeletionPolicySnapshot, or null when the policy facts could not be determined.</param>
    /// <returns>The number of MVOs updated.</returns>
    public Task<int> MarkMvosAsDisconnectedWithNoTriggerAsync(IReadOnlyCollection<(Guid MetaverseObjectId, Guid SchedulingItemId)> markings, ActivityInitiatorType initiatedByType, Guid? initiatedById, string? initiatedByName, string? deletionPolicySnapshotJson);

    /// <summary>
    /// Pages through Projected Metaverse Objects that hold no joined Connected System Object at all, are not
    /// already pending deletion, and whose type's Deletion Rule is state-convergent (When Last Connector
    /// Disconnected, or When Authoritative Source Disconnected with no configured trigger sources or in the
    /// all-sources trigger mode): the historical-strays half of the post-clear reconciliation sweep (#1605
    /// Functional Requirement 10), which finds objects a clear predating the feature (or several
    /// disconnections over time) left wholly orphaned with no deletion decision ever made. Specific-sources
    /// mode is deliberately excluded: it is event-only, and evaluating it from state alone would delete
    /// objects the rule was never meant to reach. Ordered by id for keyset paging; the caller loops with
    /// <paramref name="afterId"/> as the cursor until an empty page is returned.
    /// </summary>
    /// <param name="afterId">The cursor: only objects with a greater id are returned. Pass <see cref="Guid.Empty"/> for the first page.</param>
    /// <param name="take">The maximum number of objects to return.</param>
    public Task<List<MetaverseObject>> GetStateConvergentZeroJoinMetaverseObjectsAsync(Guid afterId, int take);

    /// <summary>
    /// Gets MVOs that are pending deletion (have LastConnectorDisconnectedDate set but haven't been deleted yet).
    /// These are MVOs awaiting their grace period to expire before automatic deletion.
    /// </summary>
    /// <param name="page">The page number (1-based).</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <returns>A paged result set of MVOs pending deletion.</returns>
    public Task<PagedResultSet<MetaverseObject>> GetMetaverseObjectsPendingDeletionAsync(
        int page,
        int pageSize,
        int? objectTypeId = null);

    /// <summary>
    /// Gets a window of MVOs pending deletion addressed by absolute offset and count, for the virtualised
    /// (infinite-scroll) Pending Deletions list. Shares its filter with
    /// <see cref="GetMetaverseObjectsPendingDeletionAsync"/>; ordered soonest-scheduled first (by disconnection
    /// date, ascending) unless <paramref name="sortBy"/> names another sort key.
    /// </summary>
    /// <param name="offset">The zero-based index of the first item wanted.</param>
    /// <param name="count">How many items are wanted; capped to bound the latency of a single read.</param>
    /// <param name="searchQuery">Optional case-insensitive search over the display name and the triggering
    /// Connected System's name.</param>
    /// <param name="sortBy">Optional sort key: "displayname", "type", "eligible" or "disconnected" (the default).</param>
    /// <param name="sortDescending">Whether the sort is descending.</param>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <param name="includeTotalCount">Pass false to skip counting the whole match set when the caller already
    /// holds the total; the returned total is then null rather than zero.</param>
    public Task<RangeResultSet<MetaverseObject>> GetMetaverseObjectsPendingDeletionRangeAsync(
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        int? objectTypeId = null,
        bool includeTotalCount = true);

    /// <summary>
    /// Gets the count of MVOs that are pending deletion.
    /// </summary>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <returns>The count of MVOs pending deletion.</returns>
    public Task<int> GetMetaverseObjectsPendingDeletionCountAsync(int? objectTypeId = null);

    /// <summary>
    /// How the Metaverse Objects pending deletion divide between deprovisioning, awaiting their grace period and
    /// ready for deletion, counted across the whole match set. Shares its filter with
    /// <see cref="GetMetaverseObjectsPendingDeletionRangeAsync"/>, so the totals it returns describe exactly the
    /// objects that list holds.
    /// </summary>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    public Task<PendingDeletionStateCounts> GetMetaverseObjectsPendingDeletionStateCountsAsync(int? objectTypeId = null);

    /// <summary>
    /// How many Metaverse Objects of a type carry a disconnection mark, and are therefore the population a change
    /// to that type's deletion settings could affect (#1114). Objects without a mark cannot become eligible under
    /// any settings, so this is the whole population, not a subset of it.
    /// </summary>
    public Task<int> GetMetaverseObjectDeletionCandidateCountAsync(int metaverseObjectTypeId);

    /// <summary>
    /// Streams the marked Metaverse Objects of a type, reduced to the facts a deletion-settings preview needs.
    ///
    /// Streamed rather than paged because the read must be a single consistent pass: paging a set that the
    /// synchronisation engine is concurrently marking and clearing would let an object be counted twice or skipped,
    /// and a preview of deletions that miscounts is worse than no preview.
    /// </summary>
    public IAsyncEnumerable<MetaverseObjectDeletionCandidate> StreamMetaverseObjectDeletionCandidates(int metaverseObjectTypeId);

    /// <summary>
    /// Streams every Metaverse Object of a type with the attribute values and Connected System Object joins that an
    /// export rule's Scoping Criteria evaluation reads (#1436).
    /// </summary>
    /// <remarks>
    /// The joins come with it because what a scope change means to an object depends on whether it already has an
    /// object in the target system: leaving scope deprovisions the one it has, and entering scope provisions one it
    /// does not. Streamed and untracked, like the other whole-population preview reads.
    /// </remarks>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type to stream.</param>
    public IAsyncEnumerable<MetaverseObject> StreamMetaverseObjectsOfType(int metaverseObjectTypeId);

    /// <summary>
    /// The named Metaverse Objects, carrying everything their type's deletion rule is evaluated against and the
    /// Connected System of every object joined to them. For deciding whether a proposed disconnection would leave
    /// an object eligible for deletion (#1251).
    /// </summary>
    /// <param name="metaverseObjectIds">
    /// The objects to fetch. Callers are expected to chunk: the set comes from a preview's evaluated population and
    /// can be large, and this builds an <c>IN</c> list.
    /// </param>
    public Task<List<MetaverseObjectDisconnectionCandidate>> GetMetaverseObjectDisconnectionCandidatesAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// Creates a MetaverseObjectChange record directly in the database.
    /// Used for DELETE operations where the change should not be linked via navigation property
    /// because the MVO is about to be deleted.
    /// </summary>
    /// <param name="change">The change record to create.</param>
    public Task CreateMetaverseObjectChangeAsync(MetaverseObjectChange change);

    /// <summary>
    /// Gets MVO changes where the MVO has been deleted (ChangeType = Deleted and MetaverseObject is null).
    /// Used for the deleted objects browser.
    /// </summary>
    /// <param name="objectTypeId">Optional filter by object type ID.</param>
    /// <param name="fromDate">Optional filter for changes on or after this date.</param>
    /// <param name="toDate">Optional filter for changes on or before this date.</param>
    /// <param name="displayNameSearch">Optional search term for display name.</param>
    /// <param name="page">Page number (1-based).</param>
    /// <param name="pageSize">Number of items per page.</param>
    /// <returns>Paginated list of deleted MVO changes ordered by ChangeTime descending.</returns>
    Task<(List<MetaverseObjectChange> Items, int TotalCount)> GetDeletedMvoChangesAsync(
        int? objectTypeId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? displayNameSearch = null,
        int page = 1,
        int pageSize = 50);

    /// <summary>
    /// Gets a window of deleted Metaverse Object changes addressed by absolute offset and count, for the
    /// virtualised (infinite-scroll) Deleted Objects list. Shares its filters and includes with
    /// <see cref="GetDeletedMvoChangesAsync"/>, and keeps the same fixed ordering: deletion time, newest first.
    /// The window is clamped to a documented cap that a viewport cannot reach. Pass
    /// <paramref name="includeTotalCount"/> as false to skip counting the whole match set when the caller already
    /// knows the total; the returned total is then null rather than zero.
    /// </summary>
    /// <param name="offset">The zero-based index of the first row wanted.</param>
    /// <param name="count">How many rows are wanted; must be at least one.</param>
    /// <param name="objectTypeId">Optional filter by object type ID.</param>
    /// <param name="fromDate">Optional filter for changes on or after this date.</param>
    /// <param name="toDate">Optional filter for changes on or before this date.</param>
    /// <param name="displayNameSearch">Optional case-insensitive search over the preserved display name.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window.</param>
    Task<RangeResultSet<MetaverseObjectChange>> GetDeletedMvoChangesRangeAsync(
        int offset,
        int count,
        int? objectTypeId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? displayNameSearch = null,
        bool includeTotalCount = true);

    /// <summary>
    /// Searches Metaverse Object changes across every object (#1901): a window of the changes matching
    /// <paramref name="query"/>, addressed by absolute offset and count and ordered newest first, for the Object
    /// Changes page, its REST endpoint and its cmdlet. Changes to objects since deleted are included and described by
    /// their preserved identity. Pass <paramref name="includeTotalCount"/> as false to skip counting the whole match
    /// set; the returned total is then null rather than zero.
    /// </summary>
    /// <param name="query">The validated search; conditions carry values already parsed to each attribute's type.</param>
    /// <param name="offset">The zero-based index of the first row wanted.</param>
    /// <param name="count">How many rows are wanted; must be at least one. Clamped to the header window cap.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window.</param>
    Task<RangeResultSet<MetaverseObjectChangeSearchResult>> SearchMetaverseObjectChangesRangeAsync(
        MetaverseObjectChangeSearchQuery query,
        int offset,
        int count,
        bool includeTotalCount = true);

    /// <summary>
    /// Gets the full change history for a deleted MVO by its change ID.
    /// </summary>
    /// <param name="changeId">The ID of the MVO change record.</param>
    /// <returns>List of all changes for that MVO ordered by ChangeTime descending.</returns>
    Task<List<MvoChangeHistoryDto>> GetDeletedMvoChangeHistoryAsync(Guid changeId);

    /// <summary>
    /// Gets the deletion record for a Metaverse Object that no longer exists, keyed on the object's own id.
    /// This is the inverse of the browsing lookups above: a caller holding a reference to a deleted object
    /// (a causality view naming the Identity a run deleted) knows that id and nothing about the change
    /// record, so it cannot reach the record any other way. The FK to the Metaverse Object is nulled when
    /// the object goes, which is why <see cref="MetaverseObjectChange.DeletedMetaverseObjectId"/> exists and
    /// is what this matches on.
    /// </summary>
    /// <param name="deletedMetaverseObjectId">The id the Metaverse Object had before it was deleted.</param>
    /// <returns>The Deleted change record, or null when the object was not deleted or predates change tracking.</returns>
    Task<MetaverseObjectChange?> GetDeletedMvoChangeAsync(Guid deletedMetaverseObjectId);

    /// <summary>
    /// Resolves Metaverse Objects that history records name by id (#2669): each live object, else its latest deletion
    /// record, else nothing but the id. Read in one statement, without materialising any object.
    /// </summary>
    /// <param name="metaverseObjectIds">The ids the history records hold.</param>
    /// <returns>An entry for every id given; one with neither an object nor a deletion record is
    /// <see cref="ObjectReferenceState.NotHeld"/>.</returns>
    Task<Dictionary<Guid, ResolvedObjectReference>> GetMetaverseObjectReferenceSummariesAsync(IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// Quantifies the Metaverse attribute values a Synchronisation Rule currently contributes (#1537):
    /// per-attribute value and distinct-object counts plus the overall distinct-object count, built from
    /// count queries only so deletion surfaces can state impact without materialising value rows.
    /// </summary>
    /// <param name="syncRuleId">The Synchronisation Rule whose contributions are being quantified.</param>
    /// <param name="metaverseAttributeId">Optional: limit the summary to one target Metaverse Attribute
    /// (the mapping-deletion case); null summarises every attribute the rule contributes to.</param>
    Task<ContributedValuesSummary> GetContributedValuesSummaryAsync(int syncRuleId, int? metaverseAttributeId = null);

    /// <summary>
    /// Quantifies the Metaverse attribute values contributed by ANY of a Connected System's Synchronisation
    /// Rules (selected by provenance, <c>ContributedBySyncRuleId</c>), for the Connected System deletion
    /// preview's deprovisioning impact statement (#809): the contributed value rows, and the distinct
    /// Metaverse Objects holding at least one of them. Built from count queries only; no value rows are
    /// materialised. Values whose provenance was severed (#1537's "keep the values" mechanism) are
    /// deliberately excluded: they are permanently exempt from recall, so they are not deprovisioning impact.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose contributions are being quantified.</param>
    Task<(int ValueCount, int ObjectCount)> GetContributedValueCountsByConnectedSystemAsync(int connectedSystemId);

    /// <summary>
    /// The distinct ids of Metaverse Objects holding at least one attribute value contributed by the given
    /// Synchronisation Rule (selected by provenance, <c>ContributedBySyncRuleId</c>). Drives the rule
    /// deletion recall task (#1537), which must enumerate the affected objects before the rule's deletion
    /// severs the very provenance this selects on.
    /// </summary>
    /// <param name="syncRuleId">The Synchronisation Rule whose contributed values select the objects.</param>
    Task<List<Guid>> GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(int syncRuleId);

    /// <summary>
    /// The distinct ids of Metaverse Objects holding at least one attribute value contributed by the given
    /// Synchronisation Rule (selected by provenance, <c>ContributedBySyncRuleId</c>) where the object holds
    /// no Connected System Object of the given Connected System: stranded by an earlier Connector Space
    /// clear, which hard-deletes Connected System Objects without obsoletion and so never recalls the
    /// values it leaves behind (#1549). Drives the stranded-value sweep, which reuses the #1537/#809 recall
    /// engine against exactly this candidate set.
    /// </summary>
    /// <param name="syncRuleId">The Synchronisation Rule whose contributed values select the candidate objects.</param>
    /// <param name="connectedSystemId">The Connected System whose Connector Space was cleared; an object is a
    /// candidate only while it holds none of this system's Connected System Objects.</param>
    Task<List<Guid>> GetMetaverseObjectIdsWithStrandedValuesContributedBySyncRuleAsync(int syncRuleId, int connectedSystemId);

    /// <summary>
    /// Severs the provenance of a Synchronisation Rule's contributed Metaverse attribute values: clears
    /// <see cref="MetaverseObjectAttributeValue.ContributedBySyncRuleId"/> while retaining the denormalised
    /// <see cref="MetaverseObjectAttributeValue.ContributedBySystemId"/>, matching what rule deletion's
    /// ON DELETE SET NULL produces. This is the "keep the values" mechanism (#1537): null-provenance values
    /// are deliberately never recalled, so severing permanently exempts them from orphan recall.
    /// </summary>
    /// <param name="syncRuleId">The Synchronisation Rule whose contributed values are being kept.</param>
    /// <param name="metaverseAttributeId">Optional: limit severing to one target Metaverse Attribute
    /// (the mapping-deletion case); null severs every value the rule contributed.</param>
    /// <returns>The number of value rows severed.</returns>
    Task<int> SeverContributedValueProvenanceAsync(int syncRuleId, int? metaverseAttributeId = null);

    /// <summary>
    /// Returns a paginated set of attribute values for a specific attribute on a Metaverse Object.
    /// Supports server-side search and pagination for large multi-valued attributes.
    /// </summary>
    public Task<PagedResultSet<MetaverseObjectAttributeValue>> GetAttributeValuesPagedAsync(
        Guid metaverseObjectId,
        string attributeName,
        int page,
        int pageSize,
        string? searchText = null);

    /// <summary>
    /// Gets a window of one attribute's values on a Metaverse Object addressed by absolute
    /// <paramref name="offset"/> and <paramref name="count"/>, for a virtualised (infinite-scroll) multi-valued
    /// attribute on the object's detail page. Ordered by value id, and shares its query core with
    /// <see cref="GetAttributeValuesPagedAsync"/> so the two reads can never disagree on which values match.
    /// </summary>
    /// <param name="metaverseObjectId">The Metaverse Object whose values are wanted.</param>
    /// <param name="attributeName">The attribute whose values are wanted.</param>
    /// <param name="offset">The zero-based index of the first value wanted; negative values read as zero.</param>
    /// <param name="count">How many values are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchText">Optional case-insensitive search over the stored value and the referenced
    /// object's own values.</param>
    /// <param name="includeTotalCount">Pass false to skip counting the whole match set when the caller already
    /// holds the total; the returned total is then null rather than zero
    /// (see <see cref="RangeResultSet{T}.TotalResults"/>).</param>
    public Task<RangeResultSet<MetaverseObjectAttributeValue>> GetAttributeValuesRangeAsync(
        Guid metaverseObjectId,
        string attributeName,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true);
    #endregion

    #region attributes
    public Task<IList<MetaverseAttribute>?> GetMetaverseAttributesAsync(bool withChangeTracking = false);

    /// <summary>
    /// Retrieves all Metaverse Attributes with their Standard Mappings, change-tracked, for the built-in schema
    /// synchronisation pass to mutate and persist via
    /// <see cref="ISeedingRepository.SaveBuiltInSchemaChangesAsync"/>.
    /// </summary>
    public Task<List<MetaverseAttribute>> GetMetaverseAttributesForSchemaSyncAsync();

    /// <summary>
    /// Retrieves the built-in Metaverse Object Types with their attribute bindings, change-tracked, for the
    /// built-in schema synchronisation pass to mutate and persist via
    /// <see cref="ISeedingRepository.SaveBuiltInSchemaChangesAsync"/>.
    /// </summary>
    public Task<List<MetaverseObjectType>> GetBuiltInMetaverseObjectTypesForSchemaSyncAsync();

    public Task<IList<MetaverseAttributeHeader>?> GetMetaverseAttributeHeadersAsync();

    /// <summary>
    /// Retrieves a page of Metaverse Attribute Headers with sorting and search support.
    /// </summary>
    public Task<PagedResultSet<MetaverseAttributeHeader>> GetMetaverseAttributeHeadersAsync(
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false);

    /// <summary>
    /// Gets a window of Metaverse Attribute Headers addressed by absolute offset and count, for virtualised
    /// (infinite-scroll) list views. Shares its filtering, sorting and projection with the paged
    /// <see cref="GetMetaverseAttributeHeadersAsync(int, int, string?, string?, bool)"/> read; the only difference
    /// is the caller supplies an absolute <paramref name="offset"/> rather than a page number, so arbitrary scroll
    /// windows can be fetched directly.
    /// </summary>
    /// <param name="offset">The zero-based index of the first item to return (clamped to zero if negative).</param>
    /// <param name="count">The number of items to return; clamped to 500, which no realistic viewport reaches.</param>
    /// <param name="searchQuery">Optional case-insensitive search filter over the attribute name.</param>
    /// <param name="sortBy">Optional column key to sort by (name, type, plurality, builtin, created).</param>
    /// <param name="sortDescending">Whether to sort in descending order.</param>
    /// <param name="typeFilter">Optional: restrict to attributes of this data type.</param>
    /// <param name="pluralityFilter">Optional: restrict to attributes of this plurality.</param>
    /// <param name="builtInFilter">Optional: restrict to built-in (true) or custom (false) attributes.</param>
    /// <param name="objectTypeId">Optional: restrict to attributes bound to this Metaverse Object Type.</param>
    /// <param name="includeTotalCount">
    /// Whether to count the whole match set alongside the window. Counting is a second query over every matching
    /// attribute, so a scroller that already knows the total (the filters have not changed since it last asked)
    /// should pass false and reuse it. When false, <see cref="RangeResultSet{T}.TotalResults"/> comes back null
    /// rather than zero.
    /// </param>
    public Task<RangeResultSet<MetaverseAttributeHeader>> GetMetaverseAttributeHeadersRangeAsync(
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = false,
        AttributeDataType? typeFilter = null,
        AttributePlurality? pluralityFilter = null,
        bool? builtInFilter = null,
        int? objectTypeId = null,
        bool includeTotalCount = true);

    public Task<MetaverseAttribute?> GetMetaverseAttributeAsync(int id, bool withChangeTracking = false);

    /// <summary>
    /// Gets a Metaverse Attribute by ID including its associated object types and Standard Mappings.
    /// </summary>
    /// <param name="id">The unique identifier of the attribute.</param>
    /// <param name="withChangeTracking">When true, enables EF Core change tracking for write operations.</param>
    /// <returns>The attribute with its associations, or null if not found.</returns>
    public Task<MetaverseAttribute?> GetMetaverseAttributeWithObjectTypesAsync(int id, bool withChangeTracking = false);

    public Task<MetaverseAttribute?> GetMetaverseAttributeAsync(string name, bool withChangeTracking = false);

    /// <summary>
    /// Gets the advisory Standard Mappings held by every Metaverse Attribute bound to a Metaverse Object Type.
    /// Read-only display data for the Attribute Flow editor's hints (#1122); the returned mappings are not
    /// change-tracked and carry no navigation properties.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The unique identifier of the Metaverse Object Type.</param>
    public Task<List<MetaverseAttributeStandardMapping>> GetStandardMappingsForObjectTypeAsync(int metaverseObjectTypeId);

    /// <summary>
    /// Creates a new Metaverse Attribute.
    /// </summary>
    /// <param name="attribute">The attribute to create.</param>
    public Task CreateMetaverseAttributeAsync(MetaverseAttribute attribute);

    /// <summary>
    /// Updates an existing Metaverse Attribute.
    /// </summary>
    /// <param name="attribute">The attribute to update.</param>
    public Task UpdateMetaverseAttributeAsync(MetaverseAttribute attribute);

    /// <summary>
    /// Counts the number of distinct Metaverse Objects that have at least one value
    /// stored for the specified attribute.
    /// </summary>
    /// <param name="attributeId">The unique identifier of the attribute.</param>
    /// <returns>The count of distinct Metaverse Objects with values for this attribute.</returns>
    public Task<int> GetAttributeValueObjectCountAsync(int attributeId);

    /// <summary>
    /// Counts the number of distinct Metaverse Objects of a specific type that have
    /// at least one value stored for the specified attribute.
    /// </summary>
    /// <param name="attributeId">The unique identifier of the attribute.</param>
    /// <param name="metaverseObjectTypeId">The unique identifier of the object type to filter by.</param>
    /// <returns>The count of distinct Metaverse Objects of the given type with values for this attribute.</returns>
    public Task<int> GetAttributeValueObjectCountByTypeAsync(int attributeId, int metaverseObjectTypeId);

    /// <summary>
    /// The Id and name of every Metaverse Attribute, read as a projection so a new or renamed attribute's name can be
    /// checked for a clash (#3298) without loading the attributes, or returning a tracked instance a rename has already
    /// edited.
    /// </summary>
    public Task<IEnumerable<NamedItem<int>>> GetMetaverseAttributeIdsAndNamesAsync();

    /// <summary>
    /// The Id and name of every Metaverse Object Type, read as a projection for the same reason as
    /// <see cref="GetMetaverseAttributeIdsAndNamesAsync"/> (#3298).
    /// </summary>
    public Task<IEnumerable<NamedItem<int>>> GetMetaverseObjectTypeIdsAndNamesAsync();

    /// <summary>
    /// The Id and plural name of every Metaverse Object Type, read as a projection for the same reason as
    /// <see cref="GetMetaverseAttributeIdsAndNamesAsync"/> (#3298).
    /// </summary>
    public Task<IEnumerable<NamedItem<int>>> GetMetaverseObjectTypeIdsAndPluralNamesAsync();

    /// <summary>
    /// The names, in order, of those of <paramref name="attributeIds"/> that no Metaverse Object of the type holds a value
    /// for. An asserted null is not a value.
    /// </summary>
    public Task<List<string>> GetAttributeNamesWithoutValuesAsync(int objectTypeId, IReadOnlyCollection<int> attributeIds);

    /// <summary>
    /// Returns, per Metaverse Object Type, the number of Metaverse Objects of that type that hold at least one stored
    /// value for the specified attribute. Backs the values-block reporting for destructive attribute operations.
    /// </summary>
    /// <param name="attributeId">The unique identifier of the attribute.</param>
    public Task<List<AttributeObjectTypeValueCount>> GetAttributeValueObjectCountsByTypeAsync(int attributeId);

    /// <summary>
    /// Returns every configuration reference to the attribute (Object Type bindings, import Attribute Flows, export
    /// Attribute Flow sources, scoping criteria, and Object Matching Rules/sources), in dependency-removal order.
    /// Used by the destructive-operation preview and cascade. References never block deletion; they are cascade-removed.
    /// </summary>
    /// <param name="attributeId">The unique identifier of the attribute.</param>
    public Task<List<AttributeReference>> GetAttributeReferencesAsync(int attributeId);

    /// <summary>
    /// Returns the configuration references to the attribute that are <em>scoped to a single Metaverse Object Type</em>:
    /// the one binding, references owned by Synchronisation Rules that target the type, and Predefined Searches /
    /// Example Data templates belonging to it, with source-less-parent repair applied within that set. Attribute-global
    /// references (rules targeting other types, and the Service Settings SSO mapping) are excluded. Backs the unassign
    /// preview and cascade.
    /// </summary>
    public Task<List<AttributeReference>> GetAttributeReferencesForObjectTypeAsync(int attributeId, int metaverseObjectTypeId);

    /// <summary>
    /// Deletes the attribute and every configuration reference to it (bindings, Attribute Flow mappings and sources,
    /// scoping criteria, Object Matching Rules and sources) in dependency order, in a single transaction, leaving
    /// nothing dangling. Callers MUST have already confirmed no Metaverse Object holds a stored value for the
    /// attribute (stored values are the only hard block). The attribute must not be built-in.
    /// </summary>
    /// <param name="attributeId">The unique identifier of the attribute to delete.</param>
    public Task CascadeDeleteMetaverseAttributeAsync(int attributeId);

    /// <summary>
    /// Unbinds the attribute from a single Metaverse Object Type and cascade-removes the configuration references
    /// scoped to that type (see <see cref="GetAttributeReferencesForObjectTypeAsync"/>), in dependency order, in a
    /// single transaction. The attribute itself, references owned by rules targeting other types, and the global
    /// Service Settings SSO mapping are left untouched. Callers MUST have already confirmed no Metaverse Object of the
    /// type holds a stored value for the attribute.
    /// </summary>
    public Task CascadeUnassignAttributeFromObjectTypeAsync(int attributeId, int metaverseObjectTypeId);

    /// <summary>
    /// Binds a Metaverse Attribute to a Metaverse Object Type (adds the many-to-many association). Idempotent: does
    /// nothing if the binding already exists.
    /// </summary>
    public Task AddAttributeObjectTypeBindingAsync(int attributeId, int metaverseObjectTypeId);

    /// <summary>
    /// Unbinds a Metaverse Attribute from a Metaverse Object Type (removes the many-to-many association). Idempotent:
    /// does nothing if the binding does not exist. Callers MUST have already confirmed no Metaverse Object of that
    /// type holds a stored value for the attribute.
    /// </summary>
    public Task RemoveAttributeObjectTypeBindingAsync(int attributeId, int metaverseObjectTypeId);

    /// <summary>
    /// Returns the IDs of Metaverse Objects of the given type whose value for the given date attribute falls
    /// within the (afterUtc, throughUtc] window. Backs the outbound (export) lane of the Temporal Scope
    /// Reconciler's candidate pre-filter (#892); the caller shifts the window by a relative-date criterion's
    /// offset. Filters by object type because a Metaverse Attribute is shared across types. Served by the
    /// composite (AttributeId, DateTimeValue) partial index, which also excludes asserted-null marker rows.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type the export rule targets.</param>
    /// <param name="attributeId">The Metaverse Attribute the criterion filters on.</param>
    /// <param name="afterUtc">Exclusive lower bound on the date value, or null to omit the lower bound (bootstrap / open window).</param>
    /// <param name="throughUtc">Inclusive upper bound on the date value.</param>
    public Task<List<Guid>> GetMetaverseObjectIdsByDateAttributeRangeAsync(int metaverseObjectTypeId, int attributeId, DateTime? afterUtc, DateTime throughUtc);
    #endregion
}