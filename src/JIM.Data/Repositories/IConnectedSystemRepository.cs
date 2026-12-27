// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.History;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;
using JIM.Models.Core.DTOs;
namespace JIM.Data.Repositories;

public interface IConnectedSystemRepository
{
    /// <summary>
    /// Loads a Connected System with its full object graph: <c>ConnectorDefinition</c>, <c>SettingValues</c>,
    /// <c>RunProfiles</c>, <c>ObjectTypes</c> (with attributes and matching rules), and <c>Partitions</c> (with
    /// containers arranged into a tree).
    /// <para>
    /// This is the heaviest retrieval variant. Prefer <see cref="GetConnectedSystemCoreAsync"/> when you only
    /// need to verify existence or read basic properties, and <see cref="GetConnectedSystemHeaderAsync"/> for
    /// list views. Reserve this method for sync engine, schema import, and other operations that genuinely
    /// need the full graph.
    /// </para>
    /// </summary>
    public Task<ConnectedSystem?> GetConnectedSystemAsync(int id, bool withChangeTracking = false);

    /// <summary>
    /// Loads a lightweight Connected System containing only essential navigation properties:
    /// <c>ConnectorDefinition</c>, <c>SettingValues</c>, and <c>RunProfiles</c> (shallow, without partition containers).
    /// <para>
    /// Use this for API validation, write-path lookups, worker bootstrap, and any other caller that needs the
    /// entity but does not traverse <c>ObjectTypes</c>, <c>ObjectMatchingRules</c>, or the partition/container tree.
    /// It avoids the expensive object-type and partition/container hierarchy queries performed by
    /// <see cref="GetConnectedSystemAsync"/>.
    /// </para>
    /// </summary>
    public Task<ConnectedSystem?> GetConnectedSystemCoreAsync(int id, bool withChangeTracking = false);

    public Task<ConnectedSystemHeader?> GetConnectedSystemHeaderAsync(int id);
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectAsync(int connectedSystemId, Guid id);

    /// <summary>
    /// Loads a Connected System Object with attribute loading controlled by the specified strategy.
    /// <see cref="CsoAttributeLoadStrategy.CappedMva"/> caps MVA values and includes per-attribute total counts.
    /// </summary>
    public Task<CsoDetailResult?> GetConnectedSystemObjectDetailAsync(
        int connectedSystemId,
        Guid id,
        CsoAttributeLoadStrategy loadStrategy);

    /// <summary>
    /// Returns a paginated set of attribute values for a specific attribute on a Connected System Object.
    /// Supports server-side search and pagination for large multi-valued attributes.
    /// </summary>
    public Task<PagedResultSet<ConnectedSystemObjectAttributeValue>> GetAttributeValuesPagedAsync(
        Guid connectedSystemObjectId,
        string attributeName,
        int page,
        int pageSize,
        string? searchText = null);

    /// <summary>
    /// Gets a window of one attribute's values on a Connected System Object addressed by absolute
    /// <paramref name="offset"/> and <paramref name="count"/>, for a virtualised (infinite-scroll) multi-valued
    /// attribute on the object's detail page. Ordered by value id, and shares its query core with
    /// <see cref="GetAttributeValuesPagedAsync"/> so the two reads can never disagree on which values match.
    /// </summary>
    /// <param name="connectedSystemObjectId">The Connected System Object whose values are wanted.</param>
    /// <param name="attributeName">The attribute whose values are wanted.</param>
    /// <param name="offset">The zero-based index of the first value wanted; negative values read as zero.</param>
    /// <param name="count">How many values are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchText">Optional case-insensitive search over the stored value, the unresolved
    /// reference and the referenced object's own values.</param>
    /// <param name="includeTotalCount">Pass false to skip counting the whole match set when the caller already
    /// holds the total; the returned total is then null rather than zero
    /// (see <see cref="RangeResultSet{T}.TotalResults"/>).</param>
    public Task<RangeResultSet<ConnectedSystemObjectAttributeValue>> GetAttributeValuesRangeAsync(
        Guid connectedSystemObjectId,
        string attributeName,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true);

    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, Guid attributeValue);
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, int attributeValue);
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, long attributeValue);
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, decimal attributeValue);
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByAttributeAsync(int connectedSystemId, int connectedSystemAttributeId, string attributeValue);

    /// <summary>
    /// See <see cref="ISyncRepository.GetConnectedSystemObjectExternalIdMatchesAsync{T}"/>.
    /// </summary>
    public Task<List<ConnectedSystemObjectExternalIdMatch?>> GetConnectedSystemObjectExternalIdMatchesAsync<T>(int connectedSystemId, int objectTypeId, int? partitionId,
        int attributeId, IReadOnlyList<T> attributeValues) where T : notnull;

    /// <summary>
    /// See <see cref="ISyncRepository.GetConnectedSystemObjectsForDeletionDetectionAsync"/>.
    /// </summary>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForDeletionDetectionAsync(int connectedSystemId, IReadOnlyCollection<Guid> csoIds);

    /// <summary>
    /// Batch loads Connected System Objects by multiple primary external ID string values in a single query.
    /// Used for reference resolution to eliminate N+1 individual lookups.
    /// Uses case-insensitive matching for string comparison.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to search within.</param>
    /// <param name="attributeId">The external ID attribute to match against.</param>
    /// <param name="attributeValues">The string values to search for.</param>
    /// <returns>A dictionary keyed by lowercase attribute value for O(1) lookup.</returns>
    public Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsByAttributeValuesAsync(int connectedSystemId, int attributeId, IEnumerable<string> attributeValues);

    /// <summary>
    /// Batch loads Connected System Objects by multiple secondary external ID string values across ALL object types.
    /// Used for reference resolution where referenced objects can be of any type (e.g. LDAP group members).
    /// Uses case-insensitive matching for string comparison.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to search within.</param>
    /// <param name="secondaryExternalIdValues">The secondary external ID values to search for (e.g. LDAP DNs).</param>
    /// <returns>A dictionary keyed by lowercase attribute value for O(1) lookup.</returns>
    public Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(int connectedSystemId, IEnumerable<string> secondaryExternalIdValues);

    public Task<ConnectedSystemRunProfileHeader?> GetConnectedSystemRunProfileHeaderAsync(int connectedSystemRunProfileId);
    public Task<ConnectorDefinition?> GetConnectorDefinitionAsync(int id, bool withChangeTracking = false);
    public Task<ConnectorDefinition?> GetConnectorDefinitionAsync(string name, bool withChangeTracking = false);

    /// <summary>
    /// Gets the wire standard a Connected System's schema follows, as declared by its Connector. Returns
    /// <see cref="AttributeStandard.NotSet"/> when the Connector declares none, and for a Connected System
    /// that no longer exists. Advisory display data for the Attribute Flow editor's Standard Mapping hints
    /// (#1122); never consulted by the synchronisation engine.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    public Task<AttributeStandard> GetConnectedSystemSchemaStandardAsync(int connectedSystemId);
    public Task<Guid?> GetConnectedSystemObjectIdByAttributeValueAsync(int connectedSystemId, int connectedSystemAttributeId, string attributeValue);

    /// <summary>
    /// Bulk-updates the Temporal Scope Reconciler bookkeeping on a set of Connected System Objects (issue #892):
    /// advances <c>LastScopeEvaluatedAt</c> to <paramref name="nowUtc"/> for every evaluated object, and sets
    /// <c>ScopeReviewPending</c> for those in <paramref name="flaggedIds"/>. A flag already set is left set: another
    /// import rule on the same Connected System may have raised it in the same sweep, and one rule finding the object
    /// in agreement with its own scope says nothing about the other's. The synchronisation that re-evaluates the
    /// object clears it. No-op when <paramref name="evaluatedIds"/> is empty.
    /// </summary>
    public Task MarkConnectedSystemObjectsScopeEvaluatedAsync(IReadOnlyCollection<Guid> evaluatedIds, IReadOnlyCollection<Guid> flaggedIds, DateTime nowUtc);

    /// <summary>
    /// Clears the <c>ScopeReviewPending</c> flag on a set of Connected System Objects (issue #892) once the sync
    /// engine has re-evaluated them. Called at page flush during synchronisation. No-op when
    /// <paramref name="ids"/> is empty.
    /// </summary>
    public Task ClearConnectedSystemObjectScopeReviewPendingAsync(IReadOnlyCollection<Guid> ids);

    /// <summary>
    /// SPEC-1082 D8: bulk-loads all CSO import state for a Connected System into a lightweight
    /// dictionary, keyed by <c>CsoLookupKey</c> ("cso:{connectedSystemId}:{attributeId}:{value}", the value
    /// folded unless the anchor attribute is case-exact). Each CSO is keyed by its primary external ID, or by its
    /// secondary external ID when it has no primary yet (Pending Provisioning).
    /// </summary>
    public Task<Dictionary<string, JIM.Models.Staging.CsoImportStateLookupEntry>> GetAllCsoImportStateLookupAsync(int connectedSystemId);

    /// <summary>
    /// #2705: the entries <see cref="GetAllCsoImportStateLookupAsync"/> would hold for just the given External IDs, keyed
    /// the same way. An object is found by a probe when the value it is keyed by (its External ID, or its Secondary External
    /// ID while it has no External ID value) is held under the probe's attribute and has the probe's key, whichever value
    /// column holds it: a value kept under an attribute's earlier data type keys as the whole lookup keys it. Text is
    /// compared exactly for a case-exact attribute and by the database's <c>lower()</c> otherwise, then every row is keyed
    /// in .NET as the whole lookup keys it and kept only if that key was asked for.
    /// </summary>
    /// <exception cref="ArgumentException">A probe ignoring case carries a key outside ASCII, which the database cannot be
    /// trusted to fold as JIM does.</exception>
    public Task<Dictionary<string, JIM.Models.Staging.CsoImportStateLookupEntry>> GetCsoImportStateLookupByExternalIdsAsync(
        int connectedSystemId, IReadOnlyCollection<JIM.Models.Staging.CsoExternalIdProbe> probes);

    /// <summary>
    /// SPEC-1082 D6: the only code path permitted to write ImportStateHash/ImportStateFingerprint,
    /// and only after the batch's attribute-value writes have committed. Never touches LastUpdated.
    /// </summary>
    public Task StampImportStateAsync(IReadOnlyCollection<(Guid CsoId, Guid? Hash, Guid? Fingerprint)> stamps);

    /// <summary>
    /// Batch-loads full CSO entity graphs by their IDs: Type.Attributes and AttributeValues.Attribute
    /// are populated on every CSO, with CSOs of the same type sharing one Type instance. The schema
    /// (Object Type + Attributes) is loaded once per call for the distinct types referenced rather than
    /// via an Include chain, to avoid re-fetching it once per CSO; see the implementation for why.
    /// Used as the hydration phase of the batch pre-fetch import pipeline (#440).
    /// </summary>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds);

    /// <summary>
    /// #2817: <see cref="GetConnectedSystemObjectsByIdsAsync(int, IEnumerable{Guid})"/>, leaving out the values of
    /// <paramref name="excludedAttributeIds"/> other than <paramref name="includedValueIds"/>.
    /// </summary>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int> excludedAttributeIds, IReadOnlyCollection<Guid> includedValueIds);

    /// <summary>
    /// Loads CSOs by ID, untracked, with their attribute values, each value's attribute definition and, for a
    /// reference value, the referenced Connected System Object (<c>ReferenceValue</c>). Loading the referenced objects
    /// reads one row per member of a group; a caller that only compares references by id and string wants
    /// <see cref="GetConnectedSystemObjectsCoreByIdsNoTrackingAsync"/>.
    /// </summary>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds);

    /// <summary>
    /// Core-weight load of CSOs by ID for Pending Export reconciliation (#2669): untracked, with their attribute values
    /// and each value's attribute definition, but not the Connected System Objects a reference value names. A reference
    /// value carries <c>ReferenceValueId</c> and <c>UnresolvedReferenceValue</c>, which is all reconciliation compares;
    /// its <c>ReferenceValue</c> navigation is left null, so a group does not bring every member's object with it.
    /// </summary>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null);

    public Task<IList<ConnectedSystemContainer>> GetConnectedSystemContainersAsync(ConnectedSystem connectedSystem);

    /// <summary>
    /// Names the given Containers, for a surface holding their ids and needing to render them. Ids that no longer
    /// resolve are simply absent, which is the honest answer for a Container removed since whatever recorded the
    /// id happened.
    /// </summary>
    Task<List<ConnectedSystemContainerSummary>> GetConnectedSystemContainerSummariesAsync(IReadOnlyCollection<int> containerIds);

    /// <summary>
    /// Retrieves all the Pending Exports for a given Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System the Pending Exports relate to.</param>
    public Task<List<PendingExport>> GetPendingExportsAsync(int connectedSystemId);

    /// <summary>
    /// Retrieves the Pending Exports for a Connected System that are awaiting deferred
    /// reference resolution: Pending status with unresolved reference attribute values.
    /// The predicate is evaluated in SQL (backed by a partial index on
    /// HasUnresolvedReferences) so the common zero-deferred case costs a single
    /// index probe rather than hydrating every Pending Export for the system (#1102).
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System the Pending Exports relate to.</param>
    public Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesAsync(int connectedSystemId);

    /// <summary>
    /// Retrieves Pending Exports that are ready for execution, filtering at the database level.
    /// Excludes exports that have exceeded max retries or are not yet due for retry.
    /// Results are ordered by CreatedAt (oldest first).
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <returns>Pending Exports that pass database-level eligibility checks.</returns>
    public Task<List<PendingExport>> GetExecutableExportsAsync(int connectedSystemId);

    /// <summary>
    /// Returns the count of Pending Exports that are ready for execution, using the same
    /// database-level filtering as <see cref="GetExecutableExportsAsync"/>.
    /// Used to set progress totals before batch-loading exports.
    /// </summary>
    public Task<int> GetExecutableExportCountAsync(int connectedSystemId);

    /// <summary>
    /// Run Profile Safeguards (#1618): the count of executable Pending Exports per change type,
    /// using the same database-level filtering as <see cref="GetExecutableExportCountAsync"/> (one
    /// GROUP BY over the identical predicate, not three separate counts). Read once at the start of
    /// an Export run so the ledger can decide, per type, whether the whole type is withheld this run.
    /// A change type with nothing pending is absent from the dictionary.
    /// </summary>
    public Task<Dictionary<PendingExportChangeType, int>> GetExecutableExportCountsByChangeTypeAsync(int connectedSystemId);

    /// <summary>
    /// Retrieves a single batch of Pending Exports that are ready for execution, using AsNoTracking
    /// for minimal memory overhead. Uses the same database-level filtering as <see cref="GetExecutableExportsAsync"/>.
    /// Pages via keyset pagination ordered by (CreatedAt, Id) so batch collection stays a single
    /// forward sweep at scale (issue #985).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to load exports for.</param>
    /// <param name="take">Maximum number of rows to return.</param>
    /// <param name="afterCreatedAt">CreatedAt of the last row of the previous batch, or null to start from the beginning.</param>
    /// <param name="afterId">Id of the last row of the previous batch, or null to start from the beginning.</param>
    /// <param name="excludedChangeTypes">Run Profile Safeguards (#1618): change types withheld for the
    /// whole run. Excluded at the database level so paging never reads, and never has to skip past,
    /// rows this run will not attempt; null or empty excludes nothing.</param>
    /// <returns>The batch's summaries, in (CreatedAt, Id) order; no Pending Export or object is materialised (#2813).</returns>
    public Task<List<ExecutableExportSummary>> GetExecutableExportBatchSummaryAsync(int connectedSystemId, int take, DateTime? afterCreatedAt, Guid? afterId,
        IReadOnlyCollection<PendingExportChangeType>? excludedChangeTypes = null);

    /// <summary>
    /// Collects all remaining executable exports with unresolved references (deferred) strictly
    /// after the given keyset cursor, in a single query, by id only. Used to fast-path the export
    /// batch-collection loop once a batch is discovered to be made up entirely of deferred exports
    /// (issue #985); the deferred pass then loads them a chunk at a time with
    /// <see cref="GetPendingExportsByIdsAsync"/>. Same keyset predicate and eligibility as
    /// <see cref="GetExecutableExportBatchSummaryAsync"/>, restricted to HasUnresolvedReferences exports,
    /// with no page size limit.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to read exports for.</param>
    /// <param name="afterCreatedAt">CreatedAt of the last row already collected, or null to start from the beginning.</param>
    /// <param name="afterId">Id of the last row already collected, or null to start from the beginning.</param>
    /// <returns>The deferred Pending Export ids, in (CreatedAt, Id) order.</returns>
    public Task<List<Guid>> GetRemainingDeferredExportIdsAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId);

    /// <summary>
    /// What the deferred pass orders the given exports by (#2905): each export's attribute value change count, and each
    /// export holding an unresolved reference to the object of another export among them whose anchor that export
    /// supplies: the object holds no anchor yet, or the export, not being a Create, changes it; and the Metaverse Objects
    /// whose anchor an export among them supplies, which the pass never answers from an anchor it read earlier (#2605).
    /// Raw SQL into a Summary DTO; no export or change is materialised.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the exports are for.</param>
    /// <param name="pendingExportIds">The deferred pass's Pending Export ids.</param>
    public Task<DeferredExportOrderingSummary> GetDeferredExportOrderingSummaryAsync(int connectedSystemId, IReadOnlyCollection<Guid> pendingExportIds);

    /// <summary>
    /// Returns whether any executable exports WITHOUT unresolved references exist strictly after
    /// the given keyset cursor. Guards the deferred-collection fast path (issue #985): deferred
    /// and executable exports interleave in (CreatedAt, Id) order, so an all-deferred batch does
    /// not prove the rest of the queue is deferred too. Same filtering semantics and keyset
    /// predicate as <see cref="GetExecutableExportBatchSummaryAsync"/>, restricted to non-deferred
    /// exports; implemented as an existence check (no Includes, no entity materialisation).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to probe.</param>
    /// <param name="afterCreatedAt">CreatedAt of the last row already collected, or null to probe from the beginning.</param>
    /// <param name="afterId">Id of the last row already collected, or null to probe from the beginning.</param>
    /// <returns>True if at least one executable, non-deferred Pending Export exists beyond the cursor.</returns>
    public Task<bool> AnyExecutableNonDeferredExportsAfterAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId);

    /// <summary>
    /// Returns which of the supplied Pending Export ids still exist. A Pending Export is deleted once
    /// it has been exported, so a caller holding historical ids needs this to tell live rows from gone
    /// ones without materialising any of them.
    /// </summary>
    public Task<List<Guid>> GetExistingPendingExportIdsAsync(IList<Guid> pendingExportIds);

    /// <summary>
    /// Loads Pending Exports by id for execution (#2813): the one load of an export's graph that export execution
    /// uses, sequential, parallel and deferred alike. Untracked, with identity resolution so the graph shares one
    /// instance of each attribute and type, in (CreatedAt, Id) order. Loads each change's attribute, and the object with
    /// its type (the LDAP Connector's object class fallback and placeholder modifications) and its attribute values
    /// with their attributes (what the Connectors and optimistic apply read, including the LDAP Connector's placeholder
    /// member check). An id with no row is left out. A large group's member attribute is loaded in part (#2816): see
    /// <c>ISyncRepository.GetPendingExportsByIdsAsync</c>.
    /// </summary>
    /// <param name="pendingExportIds">The IDs of Pending Exports to load.</param>
    public Task<List<PendingExport>> GetPendingExportsByIdsAsync(IReadOnlyCollection<Guid> pendingExportIds);

    /// <summary>
    /// Retrieves the count of how many Pending Export objects there are for a particular Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System the Pending Exports relate to.</param>
    public Task<int> GetPendingExportsCountAsync(int connectedSystemId);

    /// <summary>
    /// Retrieves the count of Pending Export objects for a Connected System with optional filtering
    /// by change type and status. Optimised for fast counting without loading entity data.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="changeType">Optional change type to filter by (Create, Update, Delete).</param>
    /// <param name="status">Optional status to filter by (Pending, Exported, etc.).</param>
    /// <param name="failingOnly">Whether to count only the Pending Exports whose last attempt failed.</param>
    /// <returns>The count of matching Pending Export objects.</returns>
    public Task<int> GetPendingExportsFilteredCountAsync(
        int connectedSystemId,
        PendingExportChangeType? changeType = null,
        PendingExportStatus? status = null,
        bool failingOnly = false);

    /// <summary>
    /// How many of a Connected System's Pending Exports are failing, and since when the longest-failing one has been.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    public Task<PendingExportFailureSummary> GetPendingExportFailureSummaryAsync(int connectedSystemId);

    /// <summary>
    /// Deletes a Pending Export object.
    /// </summary>
    /// <param name="pendingExport">The Pending Export to delete.</param>
    public Task DeletePendingExportAsync(PendingExport pendingExport);

    /// <summary>
    /// Updates a Pending Export object.
    /// Used when removing successfully applied attribute changes and updating error tracking.
    /// </summary>
    /// <param name="pendingExport">The Pending Export to update.</param>
    public Task UpdatePendingExportAsync(PendingExport pendingExport);

    /// <summary>
    /// Deletes multiple Pending Export objects in a single batch operation.
    /// Used to efficiently remove confirmed Pending Exports during sync.
    /// </summary>
    /// <param name="pendingExports">The Pending Exports to delete.</param>
    public Task DeletePendingExportsAsync(IEnumerable<PendingExport> pendingExports);

    /// <summary>
    /// Updates multiple Pending Export objects in a single batch operation.
    /// Used to efficiently update Pending Exports during sync.
    /// </summary>
    /// <param name="pendingExports">The Pending Exports to update.</param>
    public Task UpdatePendingExportsAsync(IEnumerable<PendingExport> pendingExports);

    /// <summary>
    /// Turns every queued Delete to a Connected System into a Disable, whatever its status, and returns how many. Used
    /// once, at upgrade, for an LDAP Connected System whose withdrawn Delete Behaviour setting was Disable: v1.0.0 would
    /// have disabled those accounts, and the Connector now deletes on a Delete.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the Pending Exports are queued for.</param>
    public Task<int> ConvertQueuedDeletesToDisablesAsync(int connectedSystemId);

    /// <summary>
    /// Records an export batch's results, writing only what they change (#2851); see
    /// <see cref="ISyncRepository.UpdatePendingExportResultsAsync"/>.
    /// </summary>
    /// <param name="results">The batch's Pending Exports, and the changes it sent and revised.</param>
    public Task UpdatePendingExportResultsAsync(PendingExportResultWrite results);

    /// <summary>
    /// Writes what reference resolution changed, and nothing else: each Pending Export's
    /// HasUnresolvedReferences, and each resolved change's StringValue, UnresolvedReferenceValue and
    /// ResolvedReferenceCsoId. One transaction; tracked copies of the rows written are detached.
    /// </summary>
    /// <param name="pendingExports">The Pending Exports whose HasUnresolvedReferences to write.</param>
    /// <param name="resolvedChanges">The attribute value changes resolution stamped.</param>
    public Task PersistResolvedReferencesAsync(IReadOnlyCollection<PendingExport> pendingExports,
        IReadOnlyCollection<PendingExportAttributeValueChange> resolvedChanges);

    /// <summary>
    /// Marks Pending Exports as Executing using a single raw SQL UPDATE statement.
    /// Sets Status to Executing and LastAttemptedAt to the current UTC time.
    /// This bypasses EF Core change tracking for maximum efficiency on simple status updates.
    /// Also updates the in-memory entity state to keep the objects consistent.
    /// </summary>
    /// <param name="pendingExports">The Pending Exports to mark as executing.</param>
    public Task<DateTime> MarkPendingExportsAsExecutingAsync(IList<PendingExport> pendingExports);

    /// <summary>
    /// Writes each retry state onto its Pending Export while that row is still Executing. See
    /// <see cref="ISyncRepository.ReleaseExecutingPendingExportsAsync"/> for the full rationale.
    /// </summary>
    public Task<IReadOnlySet<Guid>> ReleaseExecutingPendingExportsAsync(IReadOnlyCollection<PendingExportRetryState> states, DateTime markedAt);

    /// <summary>
    /// Recovers Pending Exports stranded in Status Executing by a worker crash or restart mid-export, in
    /// one set-based statement: moved to Exported when any attribute change already carries
    /// ExportedPendingConfirmation or ExportedNotConfirmed (something was already sent), otherwise to Pending
    /// (nothing sent yet). ErrorCount is left untouched. Called once at Worker startup; see
    /// <see cref="ISyncRepository.RecoverStrandedExecutingPendingExportsAsync"/> for the full rationale.
    /// </summary>
    /// <returns>The number of Pending Exports recovered.</returns>
    public Task<int> RecoverStrandedExecutingPendingExportsAsync();

    /// <summary>
    /// Creates a new Pending Export object.
    /// </summary>
    /// <param name="pendingExport">The Pending Export to create.</param>
    public Task CreatePendingExportAsync(PendingExport pendingExport);

    /// <summary>
    /// Appends newly evaluated attribute changes onto an existing Pending Export without touching its
    /// ChangeType or Status. Used for a PendingProvisioning Connected System Object whose Create has
    /// already been sent (or auto-confirmed away) and is awaiting confirmation by import: never delete
    /// and replace such a row (that would send a second Create), so the caller's already-computed merge
    /// (additions and supersessions) is persisted onto the same row instead.
    /// </summary>
    /// <param name="pendingExportId">The Pending Export to append to.</param>
    /// <param name="changesToAdd">The newly evaluated attribute changes to add.</param>
    /// <param name="changeIdsToRemove">The ids of existing attribute changes the new ones supersede, removed first.</param>
    public Task AppendAttributeChangesToPendingExportAsync(
        Guid pendingExportId,
        IReadOnlyList<PendingExportAttributeValueChange> changesToAdd,
        IReadOnlyList<Guid> changeIdsToRemove);

    /// <summary>
    /// Retrieves the Update Pending Exports of a Connected System (not being executed) that carry at least one queued
    /// change (Pending or ExportedNotConfirmed) attributed to an export Synchronisation Rule which may no longer
    /// authorise it: the account is no longer joined, the rule is missing or disabled, or (for an attribute that is not
    /// a class membership attribute) the rule has no enabled Attribute Flow for the change's attribute. A candidate
    /// filter only; <c>ISyncEngine.SelectQueuedChangesWithoutAuthority</c> makes the decision. Loaded untracked with
    /// their attribute changes and their Connected System Object (without its attribute values).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose exports are about to run.</param>
    /// <param name="classMembershipAttributeIds">The Connected System's class membership attribute ids, which have no
    /// Attribute Flow of their own and so are not candidates on that ground alone.</param>
    public Task<List<PendingExport>> GetUpdatePendingExportsWithQueuedChangesPossiblyWithoutAuthorityAsync(int connectedSystemId, IReadOnlyCollection<int> classMembershipAttributeIds);

    /// <summary>
    /// Withdraws queued Pending Export attribute changes by id, then deletes every Update Pending Export (not being
    /// executed) they belonged to that is left with no attribute changes at all.
    /// </summary>
    /// <param name="attributeChangeIds">The attribute changes to withdraw.</param>
    /// <returns>How many attribute changes were withdrawn and how many emptied Pending Exports were deleted.</returns>
    public Task<(int ChangesWithdrawn, int PendingExportsDeleted)> WithdrawPendingExportAttributeChangesAsync(IReadOnlyCollection<Guid> attributeChangeIds);

    /// <summary>
    /// Retrieves a page of Pending Export headers for a Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="page">Which page to return results for, i.e. 1-n.</param>
    /// <param name="pageSize">How many results to return per page.</param>
    /// <param name="statusFilters">Optional filter by one or more statuses.</param>
    /// <param name="searchQuery">Optional search query to filter by target object identifier, source MVO display name, or error message.</param>
    /// <param name="sortBy">Optional column to sort by (e.g., "changetype", "status", "created", "errors").</param>
    /// <param name="sortDescending">Whether to sort in descending order (default: true).</param>
    /// <param name="failingOnly">Whether to return only the Pending Exports whose last attempt failed.</param>
    /// <param name="changeTypeFilters">Optional filter by one or more change types.</param>
    public Task<PagedResultSet<PendingExportHeader>> GetPendingExportHeadersAsync(
        int connectedSystemId,
        int page,
        int pageSize,
        IEnumerable<PendingExportStatus>? statusFilters = null,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        bool failingOnly = false,
        IEnumerable<PendingExportChangeType>? changeTypeFilters = null);

    /// <summary>
    /// Retrieves a window of Pending Export headers addressed by absolute offset and count, for virtualised
    /// (infinite-scroll) list views. Shares its query, filters and projection with
    /// <see cref="GetPendingExportHeadersAsync"/>. The window is clamped to a documented cap that a viewport
    /// cannot reach. Pass <paramref name="includeTotalCount"/> as false to skip counting the whole match set when
    /// the caller already knows the total; the returned total is then null rather than zero.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="offset">The zero-based index of the first row wanted.</param>
    /// <param name="count">How many rows are wanted; must be at least one.</param>
    /// <param name="statusFilters">Optional filter by one or more statuses.</param>
    /// <param name="searchQuery">Optional search query to filter by target object identifier, source MVO display name, or error message.</param>
    /// <param name="sortBy">Optional column to sort by (e.g., "changetype", "status", "created", "errors").</param>
    /// <param name="sortDescending">Whether to sort in descending order.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window.</param>
    /// <param name="failingOnly">Whether to return only the Pending Exports whose last attempt failed.</param>
    /// <param name="changeTypeFilters">Optional filter by one or more change types.</param>
    public Task<RangeResultSet<PendingExportHeader>> GetPendingExportHeadersRangeAsync(
        int connectedSystemId,
        int offset,
        int count,
        IEnumerable<PendingExportStatus>? statusFilters = null,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        bool includeTotalCount = true,
        bool failingOnly = false,
        IEnumerable<PendingExportChangeType>? changeTypeFilters = null);

    /// <summary>
    /// Retrieves a single Pending Export by ID.
    /// </summary>
    /// <param name="id">The unique identifier of the Pending Export.</param>
    public Task<PendingExport?> GetPendingExportAsync(Guid id);

    /// <summary>
    /// Retrieves a single Pending Export's own row by ID, with nothing it points at: for reads that need its columns
    /// alone, such as the runs that staged it (<see cref="PendingExport.Stagers"/>, #2100), without loading its
    /// changes and both objects' attribute values as <see cref="GetPendingExportAsync"/> does.
    /// </summary>
    /// <param name="id">The unique identifier of the Pending Export.</param>
    /// <returns>The Pending Export, untracked and without navigations, or null if it no longer exists.</returns>
    public Task<PendingExport?> GetPendingExportCoreAsync(Guid id);

    /// <summary>
    /// Retrieves a single Pending Export with capped multi-valued attribute changes for the detail page.
    /// Multi-valued attribute changes are capped at 10 per attribute; total counts are returned separately.
    /// </summary>
    /// <param name="id">The unique identifier of the Pending Export.</param>
    /// <returns>A <see cref="PendingExportDetailResult"/> containing the Pending Export and per-attribute
    /// total change counts, or null if not found.</returns>
    public Task<PendingExportDetailResult?> GetPendingExportDetailAsync(Guid id);

    /// <summary>
    /// Retrieves a paged list of attribute value changes for a specific attribute on a Pending Export.
    /// Used by the MVA dialog for server-side pagination.
    /// </summary>
    /// <param name="pendingExportId">The unique identifier of the Pending Export.</param>
    /// <param name="attributeName">The name of the attribute to retrieve changes for.</param>
    /// <param name="page">The 1-based page number.</param>
    /// <param name="pageSize">The number of results per page (max 100).</param>
    /// <param name="searchText">Optional search text to filter changes by string value.</param>
    /// <returns>A paged result set of attribute value changes.</returns>
    public Task<PagedResultSet<PendingExportAttributeValueChange>> GetPendingExportAttributeChangesPagedAsync(
        Guid pendingExportId,
        string attributeName,
        int page,
        int pageSize,
        string? searchText = null);

    /// <summary>
    /// Gets a window of one attribute's changes on a Pending Export addressed by absolute
    /// <paramref name="offset"/> and <paramref name="count"/>, for a virtualised (infinite-scroll) multi-valued
    /// attribute. Ordered by change id, and shares its query core with
    /// <see cref="GetPendingExportAttributeChangesPagedAsync"/> so the two reads can never disagree on which
    /// changes match.
    /// </summary>
    /// <param name="pendingExportId">The unique identifier of the Pending Export.</param>
    /// <param name="attributeName">The name of the attribute to retrieve changes for.</param>
    /// <param name="offset">The zero-based index of the first change wanted; negative values read as zero.</param>
    /// <param name="count">How many changes are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchText">Optional case-insensitive search over the stored value and the unresolved
    /// reference.</param>
    /// <param name="includeTotalCount">Pass false to skip counting the whole match set when the caller already
    /// holds the total; the returned total is then null rather than zero
    /// (see <see cref="RangeResultSet{T}.TotalResults"/>).</param>
    public Task<RangeResultSet<PendingExportAttributeValueChange>> GetPendingExportAttributeChangesRangeAsync(
        Guid pendingExportId,
        string attributeName,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true);

    /// <summary>
    /// Retrieves a paged list of all attribute value changes across all attributes for a Pending Export.
    /// Used by the CSO detail page for server-side pagination of the Pending Exports table.
    /// </summary>
    /// <param name="pendingExportId">The unique identifier of the Pending Export.</param>
    /// <param name="page">The 1-based page number.</param>
    /// <param name="pageSize">The number of results per page (max 100).</param>
    /// <param name="searchText">Optional search text to filter changes by value or attribute name.</param>
    /// <returns>A paged result set of attribute value changes.</returns>
    public Task<PagedResultSet<PendingExportAttributeValueChange>> GetAllPendingExportChangesPagedAsync(
        Guid pendingExportId,
        int page,
        int pageSize,
        string? searchText = null);

    /// <summary>
    /// Gets a window of a Pending Export's attribute value changes addressed by absolute
    /// <paramref name="offset"/> and <paramref name="count"/>, for the virtualised (infinite-scroll) Pending
    /// Export grid on the Connected System Object detail page. Ordered by attribute name, and shares its query
    /// core with <see cref="GetAllPendingExportChangesPagedAsync"/> so the two reads can never disagree on which
    /// changes match.
    /// </summary>
    /// <param name="pendingExportId">The unique identifier of the Pending Export.</param>
    /// <param name="offset">The zero-based index of the first change wanted; negative values read as zero.</param>
    /// <param name="count">How many changes are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchText">Optional search text to filter changes by value or attribute name.</param>
    /// <param name="includeTotalCount">Pass false to skip counting the whole match set when the caller already
    /// holds the total; the returned total is then null rather than zero
    /// (see <see cref="RangeResultSet{T}.TotalResults"/>).</param>
    public Task<RangeResultSet<PendingExportAttributeValueChange>> GetAllPendingExportChangesRangeAsync(
        Guid pendingExportId,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true);

    /// <summary>
    /// Retrieves the Pending Export header (without attribute value changes) for a specific Connected System Object,
    /// along with the total count of attribute value changes. Used by the CSO detail page where changes are
    /// loaded separately via server-side paging.
    /// </summary>
    /// <param name="connectedSystemObjectId">The unique identifier of the Connected System Object.</param>
    /// <returns>A tuple of the PendingExport (without changes loaded) and total change count, or null if none exists.</returns>
    public Task<(PendingExport PendingExport, int ChangeCount)?> GetPendingExportHeaderByConnectedSystemObjectIdAsync(
        Guid connectedSystemObjectId);

    /// <summary>
    /// Reads what is needed to show how each export Synchronisation Rule relates to one Connected System Object: its system,
    /// Object Type and joined Metaverse Object Type, its join record, the rules recorded as covering it, and the change type
    /// of any Pending Export queued for it. A read for display: untracked, and one projected query.
    /// </summary>
    /// <param name="connectedSystemObjectId">The unique identifier of the Connected System Object.</param>
    /// <returns>The source facts, or null when the object does not exist.</returns>
    public Task<ConnectedSystemObjectExportRuleSource?> GetConnectedSystemObjectExportRuleSourceAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// Retrieves the Pending Export for a specific Connected System Object.
    /// There should only be one PendingExport per CSO at any time.
    /// </summary>
    /// <param name="connectedSystemObjectId">The unique identifier of the Connected System Object.</param>
    /// <returns>The PendingExport for the CSO, or null if none exists.</returns>
    public Task<PendingExport?> GetPendingExportByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// Lightweight fetch for export evaluation hot paths: the merge-and-replace path
    /// (<c>ExportEvaluationServer.CreateOrUpdatePendingExportWithNoNetChangeAsync</c>) and the
    /// deprovisioning delete path (<c>ExportEvaluationServer.EnsureDeprovisioningPendingExportAsync</c>). Only
    /// AttributeValueChanges (with Attribute) are loaded; ConnectedSystemObject, ConnectedSystem
    /// and SourceMetaverseObject and their attribute value graphs are skipped because neither
    /// caller reads them. <see cref="GetPendingExportByConnectedSystemObjectIdAsync"/>'s full
    /// Include chain could load hundreds of thousands of rows per fetch for a large group's
    /// Connected System Object and source Metaverse Object, re-fetched once per removed member
    /// during cohort deprovisioning (issue #986). Use this method on that hot path instead;
    /// <see cref="GetPendingExportByConnectedSystemObjectIdAsync"/> stays as-is for callers that
    /// need the full graph (for example the Pending Export detail page).
    /// </summary>
    /// <param name="connectedSystemObjectId">The unique identifier of the Connected System Object.</param>
    /// <returns>The PendingExport for the CSO with AttributeValueChanges loaded, or null if none exists.</returns>
    public Task<PendingExport?> GetPendingExportLightweightByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// Retrieves Pending Exports for multiple Connected System Objects in a single lightweight query.
    /// Uses AsNoTracking and only loads AttributeValueChanges (with Attribute), avoiding the heavy
    /// Include chains for ConnectedSystemObject, ConnectedSystem, and SourceMetaverseObject.
    /// Uses the ConnectedSystemObjectId FK property for the dictionary key instead of loading the full CSO.
    /// </summary>
    /// <remarks>
    /// Because entities are untracked, callers must explicitly handle child entity deletions
    /// (e.g. confirmed PendingExportAttributeValueChange records) rather than relying on
    /// EF Core change tracking to detect collection removals.
    /// </remarks>
    /// <param name="connectedSystemObjectIds">The CSO IDs to retrieve Pending Exports for.</param>
    /// <returns>A dictionary mapping CSO ID to its Pending Export (if any).</returns>
    /// <exception cref="JIM.Models.Exceptions.DuplicatePendingExportException">
    /// Thrown when more than one Pending Export is found for the same CSO, a data integrity violation the unique
    /// index normally prevents. The method only reads: it deletes nothing, and the message names the CSO and both
    /// Pending Exports.
    /// </exception>
    public Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(IEnumerable<Guid> connectedSystemObjectIds);



    /// <summary>
    /// Lightweight query that returns the CSO IDs that have Pending Exports for a given Connected System.
    /// Used to filter the CSO list before performing full Pending Export reconciliation,
    /// avoiding unnecessary iteration over CSOs that have no Pending Exports.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System ID to find Pending Exports for.</param>
    /// <returns>A HashSet of CSO IDs that have at least one Pending Export for the specified Connected System.</returns>
    public Task<HashSet<Guid>> GetCsoIdsWithPendingExportsByConnectedSystemAsync(int connectedSystemId);

    /// <summary>
    /// Loads all Pending Exports for a Connected System, keyed by CSO ID. More efficient than
    /// per-page loading for large-scale reconciliation. Loads in bounded keyset-paginated chunks
    /// so each statement stays inside the database's statement timeout regardless of backlog size
    /// (a Scale500k25kGroups run holds 525K Pending Exports with 9.8M attribute value changes).
    /// A pure read: it deletes nothing.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose Pending Exports to load.</param>
    /// <param name="chunkSize">Pending Exports loaded per statement; null uses the implementation default.</param>
    /// <exception cref="JIM.Models.Exceptions.DuplicatePendingExportException">
    /// Thrown when more than one Pending Export is found for the same CSO (even across chunks), a data integrity
    /// violation the unique index normally prevents. The message names the CSO and both Pending Exports.
    /// </exception>
    public Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemIdAsync(int connectedSystemId, int? chunkSize = null);

    /// <summary>
    /// Gets all Connected System Objects that are joined to a specific Metaverse Object.
    /// Used for evaluating MVO deletion exports.
    /// </summary>
    /// <param name="metaverseObjectId">The MVO ID to find joined CSOs for.</param>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByMetaverseObjectIdAsync(Guid metaverseObjectId);

    /// <summary>
    /// Gets every Connected System Object joined to a Metaverse Object, with its Connected System Object
    /// Type and Connected System navigations loaded, for the Metaverse Object's Connections tab (#1519).
    /// Core-weight (see the entity retrieval taxonomy): the number of joined objects for one Metaverse Object is always small,
    /// so materialising the full entity plus its first-level Type/ConnectedSystem navigations (needed for
    /// the tab's Connected System name and object type name columns) costs nothing at this scale, unlike
    /// <see cref="GetConnectedSystemObjectsByMetaverseObjectIdAsync"/>'s callers, which do not need either.
    /// </summary>
    /// <param name="metaverseObjectId">The MVO ID to find joined CSOs for.</param>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByMetaverseObjectIdAsync(Guid metaverseObjectId);

    /// <summary>
    /// As <see cref="GetConnectedSystemObjectsCoreByMetaverseObjectIdAsync"/>, for several Metaverse Objects in one
    /// read: what an ambiguous match's candidate identities are joined to (#2052).
    /// </summary>
    /// <param name="metaverseObjectIds">The Metaverse Objects to find joined Connected System Objects for.</param>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByMetaverseObjectIdsAsync(IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// Which of the given Connected System Object ids still exist (#2052).
    /// </summary>
    public Task<HashSet<Guid>> GetExistingConnectedSystemObjectIdsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Gets the enabled Synchronisation Rules of a Metaverse Object Type, in both directions, with what explaining a
    /// Metaverse Object's connections needs (#348): the Connected System's name and status, the Connected System Object
    /// Type's name, whether the rule provisions, and the complete scoping criteria tree at whatever depth it was built,
    /// with each criterion's attribute. Untracked, and nothing else of the rule is loaded.
    /// </summary>
    /// <remarks>
    /// The tree is loaded by the same loader synchronisation's rule loads use, so an explanation cannot evaluate a
    /// different tree from the one synchronisation evaluates. A handful of queries, independent of how many rules or
    /// criteria there are.
    /// </remarks>
    public Task<List<SyncRule>> GetSyncRulesForScopingExplanationAsync(int metaverseObjectTypeId);

    /// <summary>
    /// Gets every value the given Connected System Objects hold for the given attributes (#348), uncapped, so scoping
    /// can be explained against exactly the values synchronisation compares. Values carry their scalar fields and
    /// attribute id only. A null <paramref name="attributeIds"/> reads every attribute the objects hold (for a rule whose
    /// criteria cannot list the attributes they read, such as an expression); an empty one reads none. Never tracked.
    /// </summary>
    public Task<List<ConnectedSystemObjectAttributeValue>> GetConnectedSystemObjectAttributeValuesAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<int>? attributeIds);

    /// <summary>
    /// Gets the Activity history still retained that evidences how the given Connected System Objects were joined
    /// (#348): Run Profile Execution Items recording their projection or inbound join (with the projecting rule), and the
    /// synchronisation that staged their provisioning, found through the export that created them or, while the
    /// creation is still pending, through the Pending Export's queueing item.
    /// </summary>
    /// <param name="connectedSystemObjectIds">The objects to find history for.</param>
    /// <param name="pendingProvisioningQueuedBy">For objects whose provisioning is still pending, the Run Profile
    /// Execution Item that queued it, keyed by object id.</param>
    public Task<List<JoinHistoryEntry>> GetJoinHistoryAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyDictionary<Guid, Guid> pendingProvisioningQueuedBy);

    /// <summary>
    /// Gets a Connected System Object by its joined Metaverse Object ID and Connected System.
    /// Used for finding existing CSOs during export evaluation.
    /// </summary>
    /// <param name="metaverseObjectId">The MVO ID.</param>
    /// <param name="connectedSystemId">The Connected System ID.</param>
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectByMetaverseObjectIdAsync(Guid metaverseObjectId, int connectedSystemId);

    /// <summary>
    /// What references to the given Metaverse Objects are written as in a Connected System: per
    /// Metaverse Object joined to an object there, that object's id and anchor. Summary-tier, so export
    /// execution can resolve hundreds of thousands of group members without materialising the objects.
    /// A Metaverse Object with no object in the system is absent.
    /// </summary>
    /// <param name="metaverseObjectIds">The referenced Metaverse Objects.</param>
    /// <param name="connectedSystemId">The Connected System the references are written into.</param>
    public Task<Dictionary<Guid, ReferenceAnchorSummary>> GetReferenceAnchorsByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId);

    /// <summary>
    /// Batch loads all Connected System Objects that are joined to Metaverse Objects, grouped by target Connected System.
    /// Used for pre-loading CSO lookup data to avoid O(N×M) queries during export evaluation.
    /// </summary>
    /// <param name="targetConnectedSystemIds">The Connected System IDs to load CSOs for.</param>
    /// <returns>A dictionary keyed by (MvoId, ConnectedSystemId) for O(1) lookup.</returns>
    public Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByTargetSystemsAsync(IEnumerable<int> targetConnectedSystemIds);

    /// <summary>
    /// Gets CSOs joined to specific MVOs within the specified target Connected Systems.
    /// Used for per-page export evaluation cache refresh — loads only CSOs relevant to the current page.
    /// </summary>
    public Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(
        IEnumerable<Guid> mvoIds, IEnumerable<int> targetConnectedSystemIds);

    /// <summary>
    /// Batch loads CSO attribute values for the specified CSO IDs.
    /// Used for per-page caching during export evaluation to enable no-net-change detection.
    /// </summary>
    /// <param name="csoIds">The CSO IDs to load attribute values for.</param>
    /// <returns>A list of CSO attribute values with their Attribute navigation property populated.</returns>
    public Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesByCsoIdsAsync(IEnumerable<Guid> csoIds);

    /// <summary>
    /// As <see cref="GetCsoAttributeValuesByCsoIdsAsync"/>, with each attribute a member question names loaded in part
    /// (#2832). See <c>ISyncRepository.GetCsoAttributeValuesForExportEvaluationAsync</c>.
    /// </summary>
    public Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesForExportEvaluationAsync(
        IReadOnlyCollection<Guid> csoIds, IReadOnlyCollection<ExportEvaluationMemberQuestion> memberQuestions);

    /// <summary>
    /// Export matching's lookup (#2052): for a single Object Matching Rule, finds every unjoined,
    /// Normal-status Connected System Object of the given type in the given Connected System whose named
    /// attribute equals one of the given values. Used both for one Metaverse Object's values and to
    /// prefetch the candidates for a whole page of Metaverse Objects in one query per rule.
    /// </summary>
    /// <param name="connectedSystemId">The target Connected System.</param>
    /// <param name="connectedSystemObjectTypeId">The target Connected System Object Type.</param>
    /// <param name="connectedSystemAttributeName">The Connected System attribute to compare, by name.</param>
    /// <param name="dataType">The attribute's data type; determines which typed column is compared and
    /// how the <paramref name="values"/> are interpreted. Only Text, Number, LongNumber, Decimal and
    /// Guid are supported; any other value throws <see cref="ArgumentException"/>.</param>
    /// <param name="caseSensitive">For Text: whether the comparison is case-sensitive (exact equality
    /// either way; case-insensitive never treats <c>%</c>, <c>_</c> or <c>\</c> as wildcards).</param>
    /// <param name="values">The Metaverse-side values to look up candidates for. Empty returns an empty
    /// result without querying.</param>
    /// <returns>Every matching (value, Connected System Object Id) pair, one row per match (a
    /// multi-valued attribute can match twice; duplicates of the same pair are not returned), ordered by
    /// value then Connected System Object Id ascending. Each returned value is the exact input element
    /// from <paramref name="values"/> it matched, so callers can key results by the Metaverse Object's
    /// own value.</returns>
    public Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId)>> GetExportMatchCandidateIdsAsync(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values);

    /// <summary>
    /// Streams every unjoined, Normal-status Connected System Object of the given type with its values for the given
    /// attributes, ordered by object (#2052): what an expression-sourced Object Matching Rule's export index is built
    /// from. An object holding none of the attributes is streamed with no values, since an expression can still be
    /// worked out for it. Each value carries its <c>AttributeId</c> and typed value; a reference carries the referenced
    /// object as a stub holding only its id. Attribute navigations are not loaded.
    /// </summary>
    /// <param name="connectedSystemId">The target Connected System.</param>
    /// <param name="connectedSystemObjectTypeId">The Connected System Object Type.</param>
    /// <param name="attributeIds">The attributes whose values to read: those the expression reads.</param>
    public IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamUnjoinedConnectedSystemObjectValues(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds);

    /// <summary>
    /// As <see cref="GetExportMatchCandidateIdsAsync"/>, for the Normal-status objects already joined to a Metaverse Object,
    /// each with that Metaverse Object's type (#3391): what export matching asks once it finds no unjoined object, so that
    /// an account held by an object of another type is reported rather than duplicated.
    /// </summary>
    public Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId, int MetaverseObjectTypeId)>> GetExportMatchJoinedObjectsAsync(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values);

    /// <summary>
    /// As <see cref="StreamUnjoinedConnectedSystemObjectValues"/>, for the Normal-status objects joined to a Metaverse Object
    /// of any type but <paramref name="metaverseObjectTypeId"/> (#3391).
    /// </summary>
    public IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamConnectedSystemObjectValuesJoinedToOtherTypes(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds, int metaverseObjectTypeId);

    /// <summary>
    /// Hydrates a single export-matching candidate found by <see cref="GetExportMatchCandidateIdsAsync"/>:
    /// tracked (not <c>AsNoTracking</c>, because callers fix up the tracked instance after an atomic
    /// claim), with <c>AttributeValues</c> and their <c>Attribute</c> included.
    /// </summary>
    /// <param name="connectedSystemObjectId">The candidate's Connected System Object Id.</param>
    /// <returns>The Connected System Object, or null when it no longer exists or is no longer eligible
    /// (already joined, or not <see cref="ConnectedSystemObjectStatus.Normal"/>) - the candidate
    /// list can go stale between the batch prefetch and hydration if another Metaverse Object on the
    /// same page claims it first.</returns>
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectForExportMatchAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// Gets a Connected System Object by its secondary external ID attribute value.
    /// Used to find PendingProvisioning CSOs during import reconciliation when the
    /// primary external ID (e.g., objectGUID) is system-assigned and not yet known.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System ID.</param>
    /// <param name="objectTypeId">The object type ID.</param>
    /// <param name="secondaryExternalIdValue">The secondary external ID value (e.g., DN for LDAP).</param>
    /// <returns>The matching CSO, or null if not found.</returns>
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAsync(int connectedSystemId, int objectTypeId, string secondaryExternalIdValue);

    /// <summary>
    /// Batch equivalent of <see cref="GetConnectedSystemObjectBySecondaryExternalIdAsync"/>: for many
    /// secondary external ID values at once, returns every (value, Connected System Object id, status)
    /// row matching the same predicate the single-object method uses (case-sensitive
    /// <c>StringValue</c> equality, <c>SecondaryExternalIdAttributeId</c> not null, matched against
    /// that CSO's OWN configured secondary external id attribute rather than a fixed attribute name).
    /// Used to prefetch a whole import page's Pending Provisioning confirmations in one query per
    /// object type instead of one query per unmatched import object.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to search within.</param>
    /// <param name="objectTypeId">The Connected System Object Type to scope the search to.</param>
    /// <param name="secondaryExternalIdAttributeId">The object type's CURRENT secondary external ID
    /// attribute id (the one <see cref="ConnectedSystemObjectTypeAttribute.IsSecondaryExternalId"/>
    /// names today, and the same attribute the import value was read from). Also used as a known
    /// constant in the query's attribute-value join so it can use the
    /// <c>(AttributeId, StringValue)</c> index; only a CSO whose OWN
    /// <see cref="ConnectedSystemObject.SecondaryExternalIdAttributeId"/> equals this value can
    /// match, so a CSO still carrying an older secondary attribute (after an administrator
    /// retargeted it) is correctly excluded, exactly as the single-object method would exclude it.</param>
    /// <param name="secondaryExternalIdValues">The secondary external ID values to look up. Empty
    /// returns an empty result without querying.</param>
    /// <returns>Every matching (value, Connected System Object id, status) row. A value matched by
    /// more than one CSO returns more than one row for it: the caller decides how to treat that
    /// ambiguity (the import pipeline falls back to the single-object method, whose
    /// <c>SingleOrDefaultAsync</c> throws on it).</returns>
    public Task<IReadOnlyList<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>> GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync(
        int connectedSystemId, int objectTypeId, int secondaryExternalIdAttributeId, IReadOnlyCollection<string> secondaryExternalIdValues);

    /// <summary>
    /// Gets a Connected System Object by its secondary external ID attribute value across ALL object types.
    /// This is used for reference resolution where the referenced object can be of any type
    /// (e.g., a group's member reference can point to a user, another group, or other object types).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to search within.</param>
    /// <param name="secondaryExternalIdValue">The secondary external ID value to search for (e.g., a DN).</param>
    /// <returns>The matching CSO, or null if not found.</returns>
    public Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(int connectedSystemId, string secondaryExternalIdValue);

    /// <summary>
    /// Retrieves all the Connected System Object Types for a given Connected System.
    /// Includes Attributes.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to return the types for.</param>
    public Task<List<ConnectedSystemObjectType>> GetObjectTypesAsync(int connectedSystemId);

    /// <summary>
    /// The names of a Connected System's Object Types, keyed by id: a lightweight projection for resolving
    /// a Reference attribute's declared target name (#1285) without loading the ReferencedObjectType
    /// navigation into an entity graph a mutating path might attach.
    /// </summary>
    public Task<Dictionary<int, string>> GetObjectTypeNamesAsync(int connectedSystemId);

    public Task<IList<ConnectedSystemPartition>> GetConnectedSystemPartitionsAsync(ConnectedSystem connectedSystem);

    /// <summary>
    /// Gets a Connected System Partition by ID.
    /// </summary>
    /// <param name="id">The unique identifier of the partition.</param>
    Task<ConnectedSystemPartition?> GetConnectedSystemPartitionAsync(int id, bool withChangeTracking = false);

    /// <summary>
    /// Updates a Connected System Partition.
    /// </summary>
    /// <param name="partition">The partition to update.</param>
    Task UpdateConnectedSystemPartitionAsync(ConnectedSystemPartition partition);

    /// <summary>
    /// Gets a Connected System Container by ID.
    /// </summary>
    /// <param name="id">The unique identifier of the container.</param>
    Task<ConnectedSystemContainer?> GetConnectedSystemContainerAsync(int id);

    /// <summary>
    /// Updates a Connected System Container.
    /// </summary>
    /// <param name="container">The container to update.</param>
    Task UpdateConnectedSystemContainerAsync(ConnectedSystemContainer container);
    public Task<IList<ConnectorDefinitionHeader>> GetConnectorDefinitionHeadersAsync();
    public Task<List<SyncRule>> GetSyncRulesAsync(bool withChangeTracking = false);

    /// <summary>
    /// Returns every Scoping Criterion, and every Attribute Flow source and Object Matching Rule source carrying an
    /// Expression, flattened with the Object Types they evaluate against, for the attribute reader index (#2265).
    /// Untracked; a projection, so nothing is materialised beyond what the index reads.
    /// </summary>
    public Task<List<AttributeReaderCandidate>> GetAttributeReaderCandidatesAsync();

    /// <summary>
    /// Retrieves all the Synchronisation Rules for a given Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="includeDisabledSyncRules">Controls whether to return Synchronisation Rules that are disabled</param>
    public Task<List<SyncRule>> GetSyncRulesAsync(int connectedSystemId, bool includeDisabledSyncRules, bool withChangeTracking = false);

    /// <summary>
    /// Retrieves lightweight Synchronisation Rule headers for list views, optionally filtered.
    /// </summary>
    /// <param name="metaverseObjectTypeId">When supplied, only rules targeting this Metaverse Object Type are returned.</param>
    /// <param name="direction">When supplied, only rules with this direction are returned.</param>
    public Task<IList<SyncRuleHeader>> GetSyncRuleHeadersAsync(int? metaverseObjectTypeId = null, SyncRuleDirection? direction = null);

    /// <summary>
    /// Retrieves every attribute data flow, in both directions, for the system-wide Data Flow view (#1199). One flow
    /// per Synchronisation Rule mapping, filtered by the supplied query.
    /// </summary>
    /// <remarks>
    /// Returns the whole filtered set rather than a page. A flow exists per configured mapping, so the population is
    /// bounded by how much an administrator has configured (hundreds at most), not by how many objects are
    /// synchronised, and the view's value is in seeing and sorting the whole map at once.
    /// </remarks>
    /// <param name="query">The filters to apply. All are optional and combine with AND.</param>
    public Task<IList<DataFlowHeader>> GetDataFlowHeadersAsync(DataFlowQuery query);

    /// <summary>
    /// Returns a page of change-history records for a Connected System Object, projected into a flat
    /// DTO so the full entity graph is not materialised. Ordered by <c>ChangeTime</c> descending.
    /// </summary>
    /// <param name="connectedSystemObjectId">The CSO whose change history is being read.</param>
    /// <param name="page">1-based page number.</param>
    /// <param name="pageSize">Rows per page; clamp to a sensible upper bound at the call site.</param>
    /// <returns>The page of changes plus the total count of change records for the CSO.</returns>
    Task<(List<CsoChangeHistoryDto> Items, int TotalCount)> GetCsoChangeHistoryAsync(Guid connectedSystemObjectId, int page, int pageSize);

    /// <summary>
    /// The change a Run Profile Execution Item recorded on its Connected System Object, in the change-history shape
    /// (#2033); null when it recorded none. Read by item, so a change whose object has since been deleted is found.
    /// </summary>
    Task<CsoChangeHistoryDto?> GetCsoChangeForExecutionItemAsync(Guid runProfileExecutionItemId);

    /// <summary>
    /// The Connected System Object changes with the given ids, in the change-history shape (#2033); ids with no change
    /// are skipped. Used for the snapshots a synchronisation's staged Pending Exports recorded.
    /// </summary>
    Task<List<CsoChangeHistoryDto>> GetCsoChangesAsync(IReadOnlyCollection<Guid> changeIds);

    /// <summary>
    /// One window of the values recorded by the given Connected System Object changes (#2498), with the total when
    /// <see cref="ChangeValueRowQuery.IncludeTotalCount"/> asks for it. A change to a large group carries one value change
    /// per member, so the change-history shape caps each attribute's values and this reads the rest.
    /// </summary>
    Task<RangeResultSet<CsoChangeValueRow>> GetCsoChangeValueRowsAsync(ChangeValueRowQuery query);

    /// <summary>
    /// A summary of each given change's normalised value rows (#2498): how many are Sets, Adds and Removes, and the
    /// one Synchronisation Rule they agree on. A change with no values is omitted.
    /// </summary>
    Task<List<ChangeValueSummary>> GetCsoChangeValueSummariesAsync(IReadOnlyCollection<Guid> changeIds);

    /// <summary>
    /// How many of each attribute's normalised value rows on one change are Sets, Adds and Removes (#2498).
    /// </summary>
    Task<List<ChangeValueAttributeSummary>> GetCsoChangeAttributeValueSummariesAsync(Guid changeId);

    /// <summary>
    /// Each given Connected System Object's name, as <c>ConnectedSystemObject.NameOrId</c> resolves it (the naming
    /// tiers, then its external ids), read without materialising the object's values; an object that no longer exists,
    /// or has no name, has no entry.
    /// </summary>
    Task<Dictionary<Guid, string>> GetConnectedSystemObjectNamesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Resolves Connected System Objects that history records name by id (#2669): each live object, else its latest
    /// deletion record, else nothing but the id. Read in one statement, without materialising any object.
    /// </summary>
    /// <param name="connectedSystemObjectIds">The ids the history records hold.</param>
    /// <returns>An entry for every id given; one with neither an object nor a deletion record is
    /// <see cref="ObjectReferenceState.NotHeld"/>.</returns>
    Task<Dictionary<Guid, ResolvedObjectReference>> GetConnectedSystemObjectReferenceSummariesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// The Metaverse Object Type of the Metaverse Object a Connected System Object is joined to; null when the object
    /// does not exist or is not joined.
    /// </summary>
    Task<int?> GetJoinedMetaverseObjectTypeIdAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// Gets CSO changes where the CSO has been deleted (ChangeType = Deleted and ConnectedSystemObject is null).
    /// Used for the deleted objects browser.
    /// </summary>
    /// <param name="connectedSystemId">Optional filter by Connected System ID.</param>
    /// <param name="fromDate">Optional filter for changes on or after this date.</param>
    /// <param name="toDate">Optional filter for changes on or before this date.</param>
    /// <param name="externalIdSearch">Optional search term for external ID.</param>
    /// <param name="page">Page number (1-based).</param>
    /// <param name="pageSize">Number of items per page.</param>
    /// <returns>Paginated list of deleted CSO changes ordered by ChangeTime descending.</returns>
    Task<(List<ConnectedSystemObjectChange> Items, int TotalCount)> GetDeletedCsoChangesAsync(
        int? connectedSystemId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? externalIdSearch = null,
        int page = 1,
        int pageSize = 50);

    /// <summary>
    /// Gets a window of deleted Connected System Object changes addressed by absolute offset and count, for the
    /// virtualised (infinite-scroll) Deleted Objects list. Shares its filters and includes with
    /// <see cref="GetDeletedCsoChangesAsync"/>, and keeps the same fixed ordering: deletion time, newest first.
    /// The window is clamped to a documented cap that a viewport cannot reach. Pass
    /// <paramref name="includeTotalCount"/> as false to skip counting the whole match set when the caller already
    /// knows the total; the returned total is then null rather than zero.
    /// </summary>
    /// <param name="offset">The zero-based index of the first row wanted.</param>
    /// <param name="count">How many rows are wanted; must be at least one.</param>
    /// <param name="connectedSystemId">Optional filter by Connected System ID.</param>
    /// <param name="fromDate">Optional filter for changes on or after this date.</param>
    /// <param name="toDate">Optional filter for changes on or before this date.</param>
    /// <param name="externalIdSearch">Optional case-insensitive search over the preserved External ID.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window.</param>
    Task<RangeResultSet<ConnectedSystemObjectChange>> GetDeletedCsoChangesRangeAsync(
        int offset,
        int count,
        int? connectedSystemId = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        string? externalIdSearch = null,
        bool includeTotalCount = true);

    /// <summary>
    /// Gets the full change history for a deleted CSO by its change ID.
    /// </summary>
    /// <param name="changeId">The ID of the CSO change record.</param>
    /// <returns>List of all changes for that CSO ordered by ChangeTime descending.</returns>
    Task<List<CsoChangeHistoryDto>> GetDeletedCsoChangeHistoryAsync(Guid changeId);

    /// <summary>
    /// Gets the deletion record for a Connected System Object that no longer exists, keyed on the object's
    /// own id. The inverse of the browsing lookups: a caller holding a reference to a deleted record (a
    /// causality view naming the record a run deleted) knows that id and nothing about the change record.
    /// The foreign key to the Connected System Object is nulled when the object goes, which is why
    /// <see cref="ConnectedSystemObjectChange.DeletedConnectedSystemObjectId"/> exists and is matched here.
    /// </summary>
    /// <param name="deletedConnectedSystemObjectId">The id the Connected System Object had before deletion.</param>
    /// <returns>The Deleted change record, or null when there is none for that id.</returns>
    Task<ConnectedSystemObjectChange?> GetDeletedCsoChangeAsync(Guid deletedConnectedSystemObjectId);

    #region Synchronisation Rule Mappings
    /// <summary>
    /// Gets all mappings for a Synchronisation Rule.
    /// </summary>
    /// <param name="syncRuleId">The unique identifier of the Synchronisation Rule.</param>
    Task<List<SyncRuleMapping>> GetSyncRuleMappingsAsync(int syncRuleId);

    /// <summary>
    /// Gets a specific Synchronisation Rule mapping by ID.
    /// </summary>
    /// <param name="id">The unique identifier of the mapping.</param>
    Task<SyncRuleMapping?> GetSyncRuleMappingAsync(int id);

    /// <summary>
    /// Gets a specific Synchronisation Rule mapping by ID, tracked, so that a caller mutating and saving it
    /// actually persists the change. Use this only on write paths; ordinary reads take
    /// <see cref="GetSyncRuleMappingAsync"/>.
    /// </summary>
    /// <param name="id">The unique identifier of the mapping.</param>
    Task<SyncRuleMapping?> GetSyncRuleMappingForUpdateAsync(int id);

    /// <summary>
    /// Creates a new Synchronisation Rule mapping.
    /// </summary>
    /// <param name="mapping">The mapping to create.</param>
    Task CreateSyncRuleMappingAsync(SyncRuleMapping mapping);

    /// <summary>
    /// Updates an existing Synchronisation Rule mapping.
    /// </summary>
    /// <param name="mapping">The mapping to update.</param>
    Task UpdateSyncRuleMappingAsync(SyncRuleMapping mapping);

    /// <summary>
    /// Deletes a Synchronisation Rule mapping.
    /// </summary>
    /// <param name="mapping">The mapping to delete.</param>
    Task DeleteSyncRuleMappingAsync(SyncRuleMapping mapping);

    /// <summary>
    /// Gets the import mappings contributing to a given Metaverse attribute for a given Metaverse Object Type,
    /// ordered by attribute priority (lowest Priority number first; mapping Id as the deterministic tie-break).
    /// This is the priority list for the (Metaverse Object Type, Metaverse attribute) pair (#91). Disabled
    /// Synchronisation Rules are included (they hold position in the list). The owning <see cref="SyncRule"/> and
    /// its <see cref="ConnectedSystem"/> are eagerly loaded for display and provenance.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type that scopes the priority list.</param>
    /// <param name="metaverseAttributeId">The target Metaverse attribute.</param>
    Task<List<SyncRuleMapping>> GetImportSyncRuleMappingsForMetaverseAttributeAsync(int metaverseObjectTypeId, int metaverseAttributeId);

    /// <summary>
    /// Gets every import mapping that contributes to a Metaverse attribute for a given Metaverse Object Type,
    /// across all of the type's attributes (#91). Used to build the per-attribute contributor counts that drive
    /// the Surface 2 multi-contributor badge, and as the import-side source for the Data Flow discovery page.
    /// Disabled Synchronisation Rules are included (they hold position in a priority list). The owning
    /// <see cref="SyncRule"/>, its <see cref="ConnectedSystem"/>, and the <see cref="MetaverseAttribute"/> are
    /// eagerly loaded for display.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type that scopes the mappings.</param>
    Task<List<SyncRuleMapping>> GetImportSyncRuleMappingsForMetaverseObjectTypeAsync(int metaverseObjectTypeId);

    /// <summary>
    /// Gets the export mappings targeting a set of Connected System attributes from a set of Synchronisation
    /// Rules (#399's Pending Export "Value from" column): resolves, for each attribute value change a Pending
    /// Export carries, the mapping whose evaluation staged it. Matched in memory by the caller on the exact
    /// (<see cref="SyncRuleMapping.SyncRuleId"/>, <see cref="SyncRuleMapping.TargetConnectedSystemAttributeId"/>)
    /// pair, since a mapping is unique per target attribute within a rule. <see cref="SyncRuleMapping.Sources"/>
    /// (with each source's <see cref="MetaverseAttribute"/>) and <see cref="SyncRuleMapping.Generation"/> are
    /// eagerly loaded so the caller can classify the source without a further query.
    /// </summary>
    /// <param name="syncRuleIds">The staging Synchronisation Rule ids to match.</param>
    /// <param name="connectedSystemAttributeIds">The target Connected System attribute ids to match.</param>
    Task<List<SyncRuleMapping>> GetExportSyncRuleMappingsForTargetsAsync(
        IReadOnlyCollection<int> syncRuleIds, IReadOnlyCollection<int> connectedSystemAttributeIds);

    /// <summary>
    /// Gets every import Synchronisation Rule flowing to a Metaverse Object Type, across all Connected Systems,
    /// disabled rules included, with each rule's Attribute Flow mappings, their sources (expressions included),
    /// generation settings and target Metaverse attributes (#1750). The save-time Metaverse-Derived Attribute Flow
    /// validation builds its dependency graph from this, so it must report what the database holds: implementations
    /// read untracked, never returning an instance the caller may be mid-way through mutating.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type the rules flow to.</param>
    Task<List<SyncRule>> GetImportSyncRulesForMetaverseObjectTypeAsync(int metaverseObjectTypeId);

    /// <summary>
    /// Gets every export Synchronisation Rule, disabled rules included, with each rule's Attribute Flow mappings, their
    /// sources (with the Metaverse attribute each reads), their target Connected System attributes and generation
    /// settings (Unique Value Generation, #242, release 3). Read untracked: the generated-value participants panel and
    /// the save-time exclusion validation compare against what the database holds, never against a graph the caller may
    /// be mid-way through mutating.
    /// </summary>
    Task<List<SyncRule>> GetExportSyncRulesWithAttributeFlowsAsync();

    /// <summary>
    /// Gets the Metaverse attribute each of a Synchronisation Rule's import mappings currently targets in the
    /// database, keyed by mapping id (#1199). Deliberately a scalar projection rather than an entity load: a
    /// whole-rule save mutates the tracked rule graph in memory before persisting it, and this is the "before"
    /// state that identifies which mappings the save adds, removes or retargets. Materialising entities would
    /// resolve to those already-mutated instances and report the new state as the old one. Export mappings are
    /// excluded (priority is an inbound concern).
    /// </summary>
    /// <param name="syncRuleId">The Synchronisation Rule whose import mappings are read.</param>
    Task<Dictionary<int, int>> GetImportMappingTargetMetaverseAttributesAsync(int syncRuleId);

    /// <summary>
    /// Persists priority/null-handling changes across a set of mappings in a single transaction (one
    /// SaveChanges). Used when reordering an attribute's priority list, which inherently renumbers sibling
    /// <see cref="SyncRuleMapping.Priority"/> rows across other Synchronisation Rules (#91).
    /// </summary>
    /// <param name="mappings">The mappings to persist.</param>
    Task UpdateSyncRuleMappingsAsync(IReadOnlyCollection<SyncRuleMapping> mappings);
    #endregion

    public Task<List<ConnectedSystem>> GetConnectedSystemsAsync();
    public Task<List<ConnectedSystemHeader>> GetConnectedSystemHeadersAsync();

    /// <summary>
    /// Returns the display name of every Connected System keyed by id. A lightweight lookup for
    /// event-time name snapshots (for example deletion policy snapshots, #119); the table is tiny, so a
    /// single map read replaces per-system queries.
    /// </summary>
    public Task<Dictionary<int, string>> GetConnectedSystemNamesAsync();

    /// <summary>
    /// The Id and name of every Connected System, read as a projection so a new or renamed Connected System's name can be
    /// checked for a clash (#3271) without loading the Connected Systems, or returning a tracked instance an update has
    /// already edited.
    /// </summary>
    public Task<IEnumerable<NamedItem<int>>> GetConnectedSystemIdsAndNamesAsync();

    /// <summary>
    /// The Id and name of every Synchronisation Rule, read as a projection so a new or renamed rule's name can be checked
    /// for a clash (#3271) without loading the rules, or returning a tracked instance an update has already edited.
    /// </summary>
    public Task<IEnumerable<NamedItem<int>>> GetSyncRuleIdsAndNamesAsync();

    /// <summary>
    /// Every Connected System with its Connector Definition and nothing else, untracked (Unique Value Generation, #242,
    /// release 3): what the generated-value participants read model needs to name each system and its Connector, and to
    /// ask the Connector whether it can probe.
    /// </summary>
    public Task<List<ConnectedSystem>> GetConnectedSystemsWithConnectorDefinitionsAsync();
    public Task<List<ConnectedSystemRunProfile>> GetConnectedSystemRunProfilesAsync(ConnectedSystem connectedSystem);
    public Task<List<ConnectedSystemRunProfile>> GetConnectedSystemRunProfilesAsync(int connectedSystemId);

    /// <summary>
    /// The Id and name of every Run Profile on a Connected System, read as a projection so a new or renamed Run Profile's
    /// name can be checked for a clash (#3269) without loading the Run Profiles, or returning a tracked instance an update
    /// has already edited.
    /// </summary>
    public Task<IEnumerable<ConnectedSystemRunProfileName>> GetConnectedSystemRunProfileNamesAsync(int connectedSystemId);

    /// <summary>
    /// A Run Profile's enabled state as it is stored (#2740), read as a projection so that it never returns a tracked
    /// instance an update has already edited. Null when there is no such Run Profile.
    /// </summary>
    public Task<ConnectedSystemRunProfileEnabledState?> GetConnectedSystemRunProfileEnabledStateAsync(int connectedSystemRunProfileId);

    public Task<PagedResultSet<ConnectedSystemObjectHeader>> GetConnectedSystemObjectHeadersAsync(
        int connectedSystemId,
        int page,
        int pageSize,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        IEnumerable<ConnectedSystemObjectStatus>? statusFilter = null,
        IEnumerable<int>? objectTypeFilter = null,
        IEnumerable<ConnectedSystemObjectJoinType>? joinTypeFilter = null,
        bool? hasUnresolvedReferences = null);

    /// <summary>
    /// Retrieves a window of Connected System Object headers addressed by absolute offset and count, for
    /// virtualised (infinite-scroll) list views. Shares its query, filters and projection with
    /// <see cref="GetConnectedSystemObjectHeadersAsync"/>. The window is clamped to a documented cap that a
    /// viewport cannot reach. Pass <paramref name="includeTotalCount"/> as false to skip counting the whole match
    /// set when the caller already knows the total; the returned total is then null rather than zero.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return Connected System Objects for.</param>
    /// <param name="offset">The zero-based index of the first row wanted.</param>
    /// <param name="count">How many rows are wanted; must be at least one.</param>
    /// <param name="searchQuery">Optional search over display name, external id and secondary external id.</param>
    /// <param name="sortBy">Optional column key to sort by (e.g. "externalid", "displayname", "created").</param>
    /// <param name="sortDescending">Whether to sort in descending order.</param>
    /// <param name="statusFilter">Optional filter by one or more statuses.</param>
    /// <param name="objectTypeFilter">Optional filter by one or more object type ids.</param>
    /// <param name="joinTypeFilter">Optional filter by one or more join types.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window.</param>
    /// <param name="hasUnresolvedReferences">Optional filter (#959): true for only the objects holding an unresolved
    /// reference value, false for only those holding none.</param>
    /// <param name="cancellationToken">Cancels the count and the window read, for a caller that no longer wants
    /// them (a virtualised grid whose reader has typed on or scrolled past the window).</param>
    public Task<RangeResultSet<ConnectedSystemObjectHeader>> GetConnectedSystemObjectHeadersRangeAsync(
        int connectedSystemId,
        int offset,
        int count,
        string? searchQuery = null,
        string? sortBy = null,
        bool sortDescending = true,
        IEnumerable<ConnectedSystemObjectStatus>? statusFilter = null,
        IEnumerable<int>? objectTypeFilter = null,
        IEnumerable<ConnectedSystemObjectJoinType>? joinTypeFilter = null,
        bool includeTotalCount = true,
        bool? hasUnresolvedReferences = null,
        CancellationToken cancellationToken = default);
    /// <param name="objectTypeId">Keyset callers only: restricts the page to one Object Type; see <see cref="ISyncRepository.GetConnectedSystemObjectsAsync"/>.</param>
    /// <param name="createdOnOrAfter">Keyset callers only: restricts the page to objects created at or after this instant.</param>
    /// <param name="onlyIds">Keyset callers only: restricts the page to these objects; see <see cref="ISyncRepository.GetConnectedSystemObjectsAsync"/>.</param>
    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsAsync(int connectedSystemId, int page, int pageSize, int? knownTotalCount = null, Guid? afterId = null, int? objectTypeId = null, DateTime? createdOnOrAfter = null, IReadOnlyCollection<Guid>? onlyIds = null);

    /// <summary>
    /// The ids of the objects <see cref="GetConnectedSystemObjectsAsync"/> selects for a closing sweep, without loading
    /// any (#2861); see <see cref="ISyncRepository.GetConnectedSystemObjectIdsAsync"/>.
    /// </summary>
    public Task<List<Guid>> GetConnectedSystemObjectIdsAsync(int connectedSystemId, int pageSize, Guid afterId, DateTime createdOnOrAfter);

    /// <summary>
    /// Batch loads Connected System Objects by their IDs with the full Include chain needed for
    /// sync reference attribute processing. Used for cross-page reference resolution after all
    /// pages have been processed and all MVOs exist in the database.
    /// </summary>
    /// <param name="csoIds">The CSO IDs to load.</param>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForReferenceResolutionAsync(IList<Guid> csoIds);

    /// <summary>
    /// Returns a dictionary mapping ReferenceValueId (the referenced CSO's ID) to its external ID string
    /// for all reference attribute values on the given CSO. Prefers secondary external ID (e.g., DN)
    /// over primary external ID (e.g., objectGUID). Uses direct SQL to bypass EF's AsSplitQuery()
    /// materialisation issues (dotnet/efcore#33826).
    /// </summary>
    /// <param name="csoId">The CSO whose reference attribute values should be looked up.</param>
    /// <returns>Dictionary mapping referenced CSO GUIDs to their external ID strings.</returns>
    public Task<Dictionary<Guid, string>> GetReferenceExternalIdsAsync(Guid csoId);

    /// <summary>
    /// Batched form of <see cref="GetReferenceExternalIdsAsync"/>: returns the reference external ID
    /// lookups for a whole page of CSOs in one query, keyed by owning CSO ID. Every requested ID is
    /// present in the result; owners with no resolved reference values map to an empty dictionary,
    /// so callers can distinguish "no references" from "not fetched" without a fallback query.
    /// </summary>
    /// <param name="csoIds">The CSOs whose reference attribute values should be looked up.</param>
    /// <param name="excludedAttributeIds">Attributes whose reference values are left out (#2817). Null or empty leaves nothing out.</param>
    /// <returns>Dictionary keyed by owning CSO ID; each value maps referenced CSO GUIDs to their external ID strings.</returns>
    public Task<Dictionary<Guid, Dictionary<Guid, string>>> GetReferenceExternalIdsForCsosAsync(IReadOnlyCollection<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null);

    /// <summary>
    /// Returns all the CSOs for a Connected System that are marked as Obsolete.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="returnAttributes">Controls whether ConnectedSystemObject.AttributeValues[n].Attribute is populated. By default, it isn't for performance reasons.</param>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsObsoleteAsync(int connectedSystemId, bool returnAttributes);

    /// <summary>
    /// Returns all the CSOs for a Connected System that are not joined to Metaverse Objects.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="returnAttributes">Controls whether ConnectedSystemObject.AttributeValues[n].Attribute is populated. By default, it isn't for performance reasons.</param>
    public Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsUnJoinedAsync(int connectedSystemId, bool returnAttributes);

    /// <summary>
    /// Retrieves a page's worth of Connected System Objects for a specific system that have been created or modified since a given timestamp.
    /// Used for delta synchronisation to process only changed objects.
    /// Returns CSOs where Created > modifiedSince OR LastUpdated > modifiedSince, ensuring both new and updated objects are included.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the system to return CSOs for.</param>
    /// <param name="modifiedSince">Only return CSOs where Created or LastUpdated is greater than this timestamp.</param>
    /// <param name="page">Which page to return results for, i.e. 1-n.</param>
    /// <param name="pageSize">How many Connected System Objects to return in this page of result.</param>
    /// <exception cref="ArgumentOutOfRangeException"></exception>
    /// <param name="afterId">Keyset cursor; see <see cref="ISyncRepository.GetConnectedSystemObjectsModifiedSinceAsync"/>.</param>
    /// <param name="objectTypeId">Restricts the page to one Object Type; see <see cref="ISyncRepository.GetConnectedSystemObjectsModifiedSinceAsync"/>.</param>
    /// <param name="createdOnOrAfter">Restricts the page to objects created at or after this instant.</param>
    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsModifiedSinceAsync(
        int connectedSystemId,
        DateTime modifiedSince,
        int page,
        int pageSize,
        int? knownTotalCount = null,
        Guid? afterId = null,
        int? objectTypeId = null,
        DateTime? createdOnOrAfter = null);

    /// <summary>
    /// #2818: as the overload above, leaving out of each object the attributes <paramref name="valueLoadPlan"/> allows; see
    /// <see cref="ISyncRepository.GetConnectedSystemObjectsModifiedSinceAsync"/>. Null loads every object whole.
    /// </summary>
    public Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsModifiedSinceAsync(
        int connectedSystemId,
        DateTime modifiedSince,
        int page,
        int pageSize,
        int? knownTotalCount,
        Guid? afterId,
        int? objectTypeId,
        DateTime? createdOnOrAfter,
        SynchronisationValueLoadPlan? valueLoadPlan,
        IReadOnlyCollection<Guid>? onlyIds = null);

    /// <summary>
    /// The ids of the objects <see cref="GetConnectedSystemObjectsModifiedSinceAsync(int, DateTime, int, int, int?, Guid?, int?, DateTime?)"/>
    /// selects for a closing sweep, without loading any (#2861); see
    /// <see cref="ISyncRepository.GetConnectedSystemObjectIdsModifiedSinceAsync"/>.
    /// </summary>
    public Task<List<Guid>> GetConnectedSystemObjectIdsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince, int pageSize, Guid afterId,
        DateTime createdOnOrAfter);

    /// <summary>
    /// The objects a Full Synchronisation page would load, ids with their value counts (#2934); see
    /// <see cref="ISyncRepository.GetConnectedSystemObjectValueCountsAsync"/>.
    /// </summary>
    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsAsync(int connectedSystemId, int pageSize, Guid afterId,
        int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap);

    /// <summary>
    /// The objects a Delta Synchronisation page would load, ids with their value counts (#2934); see
    /// <see cref="ISyncRepository.GetConnectedSystemObjectValueCountsModifiedSinceAsync"/>.
    /// </summary>
    public Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince,
        int pageSize, Guid afterId, int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap,
        SynchronisationValueLoadPlan? valueLoadPlan = null, IReadOnlyCollection<Guid>? earlierCandidateIds = null);

    /// <summary>
    /// The values a planned Delta Synchronisation page's load brings for objects whose planned attributes depend on that page
    /// (#2934); see <see cref="ISyncRepository.GetConnectedSystemObjectValueCountsLoadedWholeOnPageAsync"/>.
    /// </summary>
    public Task<IReadOnlyDictionary<Guid, int>> GetConnectedSystemObjectValueCountsLoadedWholeOnPageAsync(IReadOnlyCollection<Guid> pageObjectIds,
        SynchronisationValueLoadPlan valueLoadPlan, int valueCountCap);

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System that have been created or modified since a given timestamp.
    /// Used for delta synchronisation statistics.
    /// Returns count of CSOs where Created > modifiedSince OR LastUpdated > modifiedSince.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="modifiedSince">Only count CSOs where Created or LastUpdated is greater than this timestamp.</param>
    public Task<int> GetConnectedSystemObjectModifiedSinceCountAsync(int connectedSystemId, DateTime modifiedSince);

    public Task<SyncRule?> GetSyncRuleAsync(int id);

    /// <summary>
    /// A Synchronisation Rule as it is stored, with the same graph as <see cref="GetSyncRuleAsync"/>, untracked: never the
    /// instance a caller on the same context has loaded and is editing. The save gate (#2055 Phase 4b) runs test cases
    /// against it as the "before" of a save, so it must be read before the save flushes.
    /// </summary>
    public Task<SyncRule?> GetSyncRuleUntrackedAsync(int id);

    /// <summary>
    /// Gets just the <c>Name</c> of every requested Synchronisation Rule, keyed by id (#1519 follow-up). An id
    /// with no corresponding row (the rule has been deleted) is simply absent from the result; callers resolve
    /// that as "name unknown" rather than treating it as an error. Used to back a change-history attribution
    /// name lookup that must resolve many ids in one round trip rather than one query per id.
    /// </summary>
    /// <param name="syncRuleIds">The Synchronisation Rule ids to resolve. Deduplicated internally.</param>
    public Task<Dictionary<int, string>> GetSyncRuleNamesByIdsAsync(IReadOnlyCollection<int> syncRuleIds);

    /// <summary>
    /// Gets just a Synchronisation Rule's initial-password configuration, or null where it sets no initial
    /// passwords.
    /// <para>
    /// Read on the save path to compare what the rule is about to become against what it was, which decides
    /// whether the accounts parked against it are released. That comparison only needs these few settings, so it
    /// does not pay for the whole rule graph on every save.
    /// </para>
    /// </summary>
    public Task<SyncRuleInitialPassword?> GetSyncRuleInitialPasswordAsync(int syncRuleId);

    /// <summary>
    /// The stored generation settings (with their exclusions) of the given generated mappings, by generation id
    /// (Unique Value Generation, #242, release 4). Untracked; read on the save path, before anything flushes, to tell
    /// whether a save changed a flow's generation configuration, which releases the Needs Decision its assignments
    /// wait on. Ids with no stored row are absent.
    /// </summary>
    public Task<Dictionary<int, SyncRuleMappingGeneration>> GetSyncRuleMappingGenerationsAsync(IReadOnlyCollection<int> generationIds);

    /// <summary>
    /// The stored "Keep unique" switch of the given mappings, by mapping id (Generated Value Forms, #2023). Untracked; read
    /// on the save path, before anything flushes, to tell whether a save changed the switch, which releases the Needs
    /// Decision of the generated value the mapping's value is built from. Ids with no stored row are absent.
    /// </summary>
    public Task<Dictionary<int, bool>> GetSyncRuleMappingKeepUniqueAsync(IReadOnlyCollection<int> mappingIds);

    /// <summary>
    /// The stored targets and source expressions of the given mappings, by mapping id (#2055 Phase 3). Untracked; read
    /// on the save path, before anything flushes, to tell a mapping the save changed (whose expressions are checked in
    /// full) from one it leaves as it was (whose problems are only warned about). Ids with no stored row are absent.
    /// </summary>
    public Task<Dictionary<int, SyncRuleMappingExpressionState>> GetSyncRuleMappingExpressionStatesAsync(IReadOnlyCollection<int> mappingIds);

    /// <summary>
    /// The stored state of the given Scoping Criteria, by criterion id (#2054): what each compares and against what.
    /// Untracked; read on the save path, before anything flushes, to tell a criterion the save changed (checked in full)
    /// from one it leaves as it was (whose problems are only warned about). Ids with no stored row are absent.
    /// </summary>
    public Task<Dictionary<int, SyncRuleScopingCriterionState>> GetSyncRuleScopingCriterionStatesAsync(IReadOnlyCollection<int> criterionIds);

    /// <summary>
    /// Returns whether each of a Connected System's attributes is selected, as stored (#2265): a deselection is judged
    /// against this, never against a copy the caller has already changed. Untracked.
    /// </summary>
    public Task<Dictionary<int, bool>> GetAttributeSelectionStatesAsync(int connectedSystemId);

    /// <summary>
    /// Returns a Synchronisation Rule's Connected System Object Type and Metaverse Object Type ids, as stored; null
    /// when the rule does not exist. Untracked, so an Object Type change on the caller's copy is visible against it.
    /// </summary>
    public Task<(int ConnectedSystemObjectTypeId, int MetaverseObjectTypeId)?> GetSyncRuleObjectTypeIdsAsync(int syncRuleId);

    /// <summary>
    /// Returns the settings that decide which Metaverse Objects a stored Synchronisation Rule covers (enabled,
    /// provisioning, Scoping Criteria at every depth), or null when the rule does not exist (issue #1925).
    /// <para>
    /// Read untracked, straight from the database, on the save path before anything flushes: a caller that loaded the
    /// rule tracked and edited it in memory (the portal editor and the REST controllers both do) would otherwise be
    /// handed its own edits back, and every save would look like no change. The criteria tree is assembled from fresh
    /// instances, never attached to the caller's graph.
    /// </para>
    /// </summary>
    public Task<SyncRuleScopeState?> GetSyncRuleScopeStateAsync(int syncRuleId);

    /// <summary>
    /// Gets the password policy JIM last discovered on a Connected System, or null where none was discovered.
    /// <para>
    /// Read on its own rather than through a Connected System navigation, because the caller that needs it (the
    /// Synchronisation Rule editor) reaches the system through a rule, whose include chain does not carry it. An
    /// unloaded navigation is indistinguishable from a target that published no policy, and that difference
    /// decides whether JIM validates a generator configuration against anything at all.
    /// </para>
    /// </summary>
    public Task<ConnectedSystemPasswordPolicy?> GetPasswordPolicyAsync(int connectedSystemId);

    /// <summary>
    /// Gets a Connected System's Password Synchronisation configuration (#1119), or null where Password
    /// Synchronisation has never been configured on it.
    /// <para>
    /// Read on its own for the same reason as the discovered policy above: the callers that need it (the
    /// configuration editor, the API, and the comparison that decides whether saving releases parked work) do not
    /// all arrive holding a fully loaded Connected System, and a navigation nobody loaded is indistinguishable
    /// from a system nobody has configured.
    /// </para>
    /// </summary>
    public Task<ConnectedSystemPasswordSynchronisation?> GetPasswordSynchronisationAsync(int connectedSystemId);

    /// <summary>
    /// Every Connected System configured to receive synchronised passwords (#1119), flattened to what fan-out
    /// needs.
    /// <para>
    /// Configured, not only enabled. A system that is switched off is still returned, carrying
    /// <see cref="PasswordSynchronisationTarget.Enabled"/> as false: requirement 2 has it accumulate queued
    /// changes while it is off and requirement 3 has enabling it deliver what accumulated, and neither is
    /// possible if the change was never queued. Delivery reads the flag again and holds those changes back.
    /// </para>
    /// <para>
    /// Asked on every password change, so it is a projection rather than a graph load: the alternative would
    /// materialise every configured Connected System to read four fields off each.
    /// </para>
    /// </summary>
    public Task<List<PasswordSynchronisationTarget>> GetPasswordSynchronisationTargetsAsync();

    /// <summary>
    /// Where each of the named Connected Systems stands on Password Synchronisation (#1119, requirement 26).
    /// <para>
    /// Batched because the caller is a list: asking per row would be an N+1 over a page that already loads its
    /// drift and initial-password indicators in one call each. Systems whose Connector cannot set passwords are
    /// reported as <see cref="PasswordSynchronisationState.NotSupported"/> rather than omitted, so a row that has
    /// no answer is distinguishable from one whose answer has not arrived.
    /// </para>
    /// </summary>
    public Task<Dictionary<int, PasswordSynchronisationState>> GetPasswordSynchronisationStatesAsync(IReadOnlyCollection<int> connectedSystemIds);

    /// <summary>
    /// Loads a Connected System with exactly what a Password Synchronisation delivery pass needs (#1119): its
    /// Connector Definition, its settings, and its Password Synchronisation configuration.
    /// <para>
    /// Purpose-built rather than one of the named weights, because neither fits. Core omits the Password
    /// Synchronisation configuration, which delivery always needs, and loads Run Profiles, which delivery never
    /// reads; Full adds the partition and container tree on top of that. A delivery pass runs whenever somebody
    /// changes a password, so it materialises what it uses and nothing else.
    /// </para>
    /// </summary>
    /// <returns>The Connected System, or null where it no longer exists.</returns>
    public Task<ConnectedSystem?> GetConnectedSystemForPasswordDeliveryAsync(int connectedSystemId);

    /// <summary>
    /// Loads a Connected System for an Exchange delivery pass (#2021): its Connector Definition, which the Connector is
    /// built from, and its setting values, which the Exchange session signs in with. Untracked, because the pass writes
    /// only to the queue, through raw SQL of its own.
    /// </summary>
    /// <returns>The Connected System, or null where it no longer exists.</returns>
    public Task<ConnectedSystem?> GetConnectedSystemForExchangeDeliveryAsync(int connectedSystemId);

    /// <summary>
    /// Returns the count of all Connected System Objects across all Connected Systems.
    /// </summary>
    public Task<int> GetConnectedSystemObjectCountAsync();

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the object count for.</param>
    public Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null);

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System with optional filtering
    /// by object type and partition. Optimised for fast counting without loading entity data.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="objectTypeId">Optional object type ID to filter by.</param>
    /// <param name="partitionId">Optional partition ID to filter by.</param>
    /// <returns>The count of matching Connected System Objects.</returns>
    public Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId, int? objectTypeId, int? partitionId);

    /// <summary>
    /// Streams every Connected System Object in a Connected System, reduced to where it sits and what it is joined
    /// to, for evaluating what a change to the partition and container selection would take out of import scope
    /// (#1251).
    /// </summary>
    /// <remarks>
    /// Streamed rather than returned as a list because a preview runs over the whole connector space, and a
    /// customer's connector space is routinely hundreds of thousands of objects; materialising it would put all of
    /// them in JIM.Web's process at once. Ordered so a preview re-run over unchanged data produces its groups in
    /// the same order.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose objects to stream.</param>
    public IAsyncEnumerable<ConnectedSystemObjectScopeCandidate> StreamConnectedSystemObjectScopeCandidates(int connectedSystemId);

    /// <summary>
    /// Streams the joined Connected System Objects of one type in a Connected System, with the attribute values
    /// and type loaded that Synchronisation Rule scope evaluation reads, for previewing what a destructive
    /// Synchronisation Rule toggle would do to the objects the rule stands over (#1115).
    /// </summary>
    /// <remarks>
    /// Streamed and untracked for the same reason as <see cref="StreamConnectedSystemObjectScopeCandidates"/>:
    /// previews run over whole connector spaces. Only joined objects are streamed because both destructive
    /// toggles decide the fate of a join; an unjoined object has nothing to disconnect, keep or delete. Ordered
    /// so a preview re-run over unchanged data produces its groups in the same order.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System whose objects to stream.</param>
    /// <param name="connectedSystemObjectTypeId">The Connected System Object Type the rule targets.</param>
    public IAsyncEnumerable<ConnectedSystemObject> StreamJoinedConnectedSystemObjects(int connectedSystemId, int connectedSystemObjectTypeId);

    /// <summary>
    /// Streams every Connected System Object of one type in a Connected System, joined or not, with the attribute
    /// values a Scoping Criteria evaluation reads.
    /// </summary>
    /// <remarks>
    /// The unjoined objects are the point of this over
    /// <see cref="StreamJoinedConnectedSystemObjects"/>: a scope change decides which objects a rule manages at
    /// all, so the objects a widened scope would newly project are exactly the ones that have no Metaverse Object
    /// yet. Streamed and untracked for the same reason as the other scope reads.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System to stream from.</param>
    /// <param name="connectedSystemObjectTypeId">The Connected System Object Type to stream.</param>
    public IAsyncEnumerable<ConnectedSystemObject> StreamConnectedSystemObjectsOfType(int connectedSystemId, int connectedSystemObjectTypeId);

    /// <summary>
    /// How many Connected System Objects of one type a Connected System holds, joined or not. The cheap cost
    /// estimate behind a scope-change preview.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to count in.</param>
    /// <param name="connectedSystemObjectTypeId">The Connected System Object Type to count.</param>
    public Task<int> GetConnectedSystemObjectCountOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId);

    /// <summary>
    /// The identifiers of a Connected System's live, unjoined objects of one type: the population a
    /// synchronisation would put to Object Matching on its next run.
    /// </summary>
    /// <remarks>
    /// Identifiers rather than objects, and a list rather than a stream, because the caller queries the database
    /// per object it evaluates. Holding a result-set reader open across those queries is what Npgsql refuses (one
    /// command per connection), so the population is read once and the objects are fetched in batches behind it.
    /// </remarks>
    public Task<List<Guid>> GetUnjoinedConnectedSystemObjectIdsOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId);

    /// <summary>
    /// How many live, unjoined objects of one type a Connected System holds. The count behind
    /// <see cref="GetUnjoinedConnectedSystemObjectIdsOfTypeAsync"/>, for callers that need the size before
    /// deciding whether to read the population at all.
    /// </summary>
    public Task<int> GetUnjoinedConnectedSystemObjectCountOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId);

    /// <summary>
    /// The identifiers of a Connected System's live objects of one type, joined or not: the population that stops
    /// being imported when the type is deselected (#1475).
    /// </summary>
    /// <remarks>
    /// Identifiers rather than objects, for the reason
    /// <see cref="GetUnjoinedConnectedSystemObjectIdsOfTypeAsync"/> gives: the caller fetches in batches behind the
    /// population read, because Npgsql allows one command per connection.
    /// </remarks>
    public Task<List<Guid>> GetLiveConnectedSystemObjectIdsOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId);

    /// <summary>
    /// The identifiers of a Connected System's live objects of one type that hold at least one value for a given
    /// attribute: the population whose values freeze when that attribute is deselected (#1475). Objects holding no
    /// value for it have nothing to freeze, so reporting them would inflate the count with objects the change does
    /// not touch.
    /// </summary>
    public Task<List<Guid>> GetLiveConnectedSystemObjectIdsHoldingAttributeAsync(int connectedSystemId,
        int connectedSystemObjectTypeId, int attributeId);

    /// <summary>
    /// The identifiers of a Connected System's obsolete objects of one type that are still joined to a Metaverse
    /// Object: the objects awaiting the synchronisation that will disconnect them, and therefore the population
    /// whose fate changes when Remove Contributed Attributes On Obsoletion is toggled (#1475).
    /// </summary>
    public Task<List<Guid>> GetObsoleteJoinedConnectedSystemObjectIdsOfTypeAsync(int connectedSystemId,
        int connectedSystemObjectTypeId);

    /// <summary>
    /// Returns the count of joined Connected System Objects of one type in a Connected System: the population a
    /// destructive Synchronisation Rule toggle preview walks, counted set-based for the dispatch decision (#1115).
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System.</param>
    /// <param name="connectedSystemObjectTypeId">The Connected System Object Type the rule targets.</param>
    public Task<int> GetJoinedConnectedSystemObjectCountAsync(int connectedSystemId, int connectedSystemObjectTypeId);

    /// <summary>
    /// How many live (Normal-status) Connected System Objects of one type a Connected System holds: the count
    /// behind <see cref="GetLiveConnectedSystemObjectIdsOfTypeAsync"/>, and the "would be marked Obsolete"
    /// figure on the schema refresh removal preview (#1485).
    /// </summary>
    public Task<int> GetLiveConnectedSystemObjectCountOfTypeAsync(int connectedSystemId, int connectedSystemObjectTypeId);

    /// <summary>
    /// How many stored attribute value rows a Connected System holds for one attribute, across all of its
    /// objects: the "stored values that would be deleted" figure on the schema refresh removal preview (#1485).
    /// </summary>
    public Task<int> GetConnectedSystemAttributeValueCountAsync(int connectedSystemId, int attributeId);

    /// <summary>
    /// Marks the given Connected System Objects Obsolete (set-based; only Normal-status rows are touched) so
    /// they flow through disconnection, attribute recall, grace periods and Metaverse Deletion Rules on the
    /// next synchronisation run. The schema refresh removal task's bulk sibling of the per-object obsoletion
    /// an import performs when an object disappears from the feed (#1485).
    /// </summary>
    /// <returns>How many objects were marked Obsolete.</returns>
    public Task<int> ObsoleteConnectedSystemObjectsByIdsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Sets or clears <see cref="ConnectedSystem.StrandedValueSweepArmedAt"/> (#1605, replacing the #1549
    /// boolean flag): a narrow single-column status-mark update, set to the clear's UTC time by every
    /// successful Connector Space clear, left untouched while a Full Synchronisation finds the gate closed,
    /// and cleared (set null) by the stranded-value sweep on completion. Deliberately immune to context
    /// tracking behaviour: callers that need the change reflected on an in-memory instance set the property
    /// themselves.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose arming is being set.</param>
    /// <param name="armedAt">The UTC time the sweep was armed, or null to clear the arming.</param>
    public Task SetStrandedValueSweepArmedAtAsync(int connectedSystemId, DateTime? armedAt);

    /// <summary>
    /// Stamps <see cref="ConnectedSystem.LastSuccessfulFullImportCompletedAt"/> (#1605): a narrow
    /// single-column status-mark update, set by the worker when a Full Import run's Activity completes
    /// successfully (see the property's own XML doc for exactly what counts as successful). Deliberately
    /// immune to context tracking behaviour: the caller sets the property on its own in-memory instance too.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose successful Full Import just completed.</param>
    /// <param name="completedAt">The UTC time the Full Import's Activity completed.</param>
    public Task SetLastSuccessfulFullImportCompletedAtAsync(int connectedSystemId, DateTime completedAt);

    /// <summary>
    /// Deletes the Pending Exports (and their attribute value changes) targeting the given Connected System
    /// Objects, exactly as import-detected deletions delete them: an export against an object the source no
    /// longer holds must never run (#1485).
    /// </summary>
    /// <returns>How many Pending Exports were deleted.</returns>
    public Task<int> DeletePendingExportsForConnectedSystemObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Deletes every stored attribute value of the given attributes across a Connected System's objects: the
    /// schema refresh removal task's disposal of values whose attribute the Connected System no longer reports
    /// (#1485).
    /// </summary>
    /// <returns>How many attribute value rows were deleted.</returns>
    public Task<int> DeleteConnectedSystemAttributeValuesByAttributeIdsAsync(int connectedSystemId, IReadOnlyCollection<int> attributeIds);

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System, where the status is Obsolete.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the Obsolete object count for.</param>
    public Task<int> GetConnectedSystemObjectObsoleteCountAsync(int connectedSystemId);

    /// <summary>
    /// Returns the count of Connected System Objects for a particular Connected System, that are not joined to a Metaverse Object.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier for the Connected System to find the unjoined object count for.</param>
    public Task<int> GetConnectedSystemObjectUnJoinedCountAsync(int connectedSystemId);

    /// <summary>
    /// Returns the count of CSOs in a Connected System that are joined to a specific MVO.
    /// Used during sync to check if an MVO already has a join in this Connected System (1:1 constraint).
    /// </summary>
    public Task<int> GetConnectedSystemObjectCountByMvoAsync(int connectedSystemId, Guid metaverseObjectId);

    /// <summary>
    /// Returns the count of attribute values across all CSOs in a Connected System that have an
    /// unresolved reference (UnresolvedReferenceValue is not null and ReferenceValueId is null).
    /// A non-zero count indicates that some group member references (or other reference attributes)
    /// could not be resolved during the last import run.
    /// </summary>
    /// <param name="connectedSystemId">The unique identifier of the Connected System.</param>
    public Task<int> GetUnresolvedReferenceCountAsync(int connectedSystemId);

    /// <summary>
    /// The Object Type of a Connected System Object in the given Connected System, or null where no such object
    /// exists there. A light lookup for callers that need only the type, not the object's values.
    /// </summary>
    public Task<int?> GetConnectedSystemObjectTypeIdAsync(int connectedSystemId, Guid connectedSystemObjectId);

    /// <summary>
    /// A window of one Connected System Object's unresolved reference values (#959): the values whose
    /// <c>UnresolvedReferenceValue</c> is set while <c>ReferenceValueId</c> is not, ordered by attribute name, then
    /// value, then id.
    /// </summary>
    /// <param name="connectedSystemObjectId">The object.</param>
    /// <param name="offset">The absolute index of the first value wanted.</param>
    /// <param name="count">How many values are wanted; clamped to the repository's window-size cap.</param>
    /// <param name="searchText">Optional case-insensitive search over the value and the attribute's name.</param>
    /// <param name="includeTotalCount">Pass false to skip counting the whole match set; the total is then null.</param>
    public Task<RangeResultSet<ConnectedSystemObjectUnresolvedReferenceValue>> GetUnresolvedReferenceValuesRangeAsync(
        Guid connectedSystemObjectId,
        int offset,
        int count,
        string? searchText = null,
        bool includeTotalCount = true);

    /// <summary>
    /// How many unresolved reference values one Connected System Object holds (#959).
    /// </summary>
    public Task<int> GetUnresolvedReferenceValueCountAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// Every unresolved reference value one Connected System Object holds on the given attributes (#959), for the
    /// summaries that must consider all of them rather than a window.
    /// </summary>
    public Task<List<ConnectedSystemObjectUnresolvedReferenceValue>> GetUnresolvedReferenceValuesAsync(
        Guid connectedSystemObjectId,
        IReadOnlyCollection<int> attributeIds);

    /// <summary>
    /// One Connected System Object's unresolved reference values grouped by their parent in the Connected System's
    /// hierarchy (#959): each group holds the values whose identifiers differ only in their first component, with one
    /// of them as its sample and how many it holds. For a Distinguished Name, the parent is what follows the first
    /// unescaped comma, compared without regard to case.
    /// </summary>
    public Task<List<ConnectedSystemObjectUnresolvedReferenceValueGroup>> GetUnresolvedReferenceValueGroupsAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// How many unresolved reference values a Connected System's objects hold between them, and how many objects hold
    /// them (#959): what the Connected System page's signpost shows. Zero for both where there are none.
    /// </summary>
    public Task<ConnectedSystemUnresolvedReferenceTotals> GetUnresolvedReferenceTotalsAsync(int connectedSystemId);

    /// <summary>
    /// A whole Connected System's unresolved reference values grouped by their parent in its hierarchy (#959), the
    /// largest group first, each with how many objects hold its values. The Connected System-wide counterpart of
    /// <see cref="GetUnresolvedReferenceValueGroupsAsync(Guid)"/>, compared the same way.
    /// </summary>
    public Task<List<ConnectedSystemUnresolvedReferenceValueGroup>> GetConnectedSystemUnresolvedReferenceValueGroupsAsync(int connectedSystemId);

    /// <summary>
    /// How many of a Connected System's objects hold an unresolved reference value under any of the given parents
    /// (each a <see cref="ConnectedSystemUnresolvedReferenceValueGroup.ParentKey"/>), counting each object once
    /// however many of the parents its values sit under (#959).
    /// </summary>
    public Task<int> GetUnresolvedReferenceObjectCountAsync(int connectedSystemId, IReadOnlyCollection<string> parentKeys);

    /// <summary>
    /// Every distinct unresolved reference value a Connected System's objects hold on the given attributes (#959): the
    /// values whose ambiguity across Object Types has to be checked, each checked once however many objects hold it.
    /// </summary>
    public Task<List<string>> GetDistinctUnresolvedReferenceValuesAsync(int connectedSystemId, IReadOnlyCollection<int> attributeIds);

    /// <summary>
    /// A Connected System's unresolved reference values split between those holding one of
    /// <paramref name="values"/> on one of <paramref name="attributeIds"/> and the rest, with the objects behind each
    /// (#959). Values are compared exactly, as they were checked.
    /// </summary>
    public Task<UnresolvedReferenceValueSplit> GetUnresolvedReferenceValueSplitAsync(int connectedSystemId, IReadOnlyCollection<int> attributeIds, IReadOnlyCollection<string> values);

    public int GetConnectedSystemCount();
    public Task<List<string>> GetAllExternalIdAttributeValuesOfTypeStringAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);
    public Task<List<int>> GetAllExternalIdAttributeValuesOfTypeIntAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);
    public Task<List<long>> GetAllExternalIdAttributeValuesOfTypeLongAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);
    public Task<List<decimal>> GetAllExternalIdAttributeValuesOfTypeDecimalAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);
    public Task<List<Guid>> GetAllExternalIdAttributeValuesOfTypeGuidAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);

    /// <summary>
    /// Returns every Pending Export for the given Connected System Object Type (and optionally
    /// partition) that is a Create, Status Exported or ExportNotConfirmed (an earlier complete read already found it unlisted, #3247), targeting a Connected System Object still Status
    /// PendingProvisioning. See <see cref="ISyncRepository.GetExportedCreatePendingExportsForPendingProvisioningCsosAsync"/>
    /// for the full rationale.
    /// </summary>
    public Task<List<PendingExport>> GetExportedCreatePendingExportsForPendingProvisioningCsosAsync(int connectedSystemId, int objectTypeId, int? partitionId = null, IReadOnlyCollection<Guid>? pendingExportIds = null);

    /// <summary>
    /// Lean, Summary-tier equivalent of <see cref="GetExportedCreatePendingExportsForPendingProvisioningCsosAsync"/>.
    /// See <see cref="ISyncRepository.GetExportedCreatePendingExportRetryCandidateSummariesAsync"/> for the
    /// full rationale.
    /// </summary>
    public Task<List<PendingExportRetryCandidateSummary>> GetExportedCreatePendingExportRetryCandidateSummariesAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);

    public Task CreateConnectorDefinitionFileAsync(ConnectorDefinitionFile connectorDefinitionFile);
    public Task CreateConnectorDefinitionAsync(ConnectorDefinition connectorDefinition);
    /// <summary>
    /// Creates a Run Profile.
    /// </summary>
    /// <exception cref="JIM.Models.Exceptions.RunProfileNameNotUniqueException">Another Run Profile on the Connected
    /// System already has the name (#3269): the database's unique index refused it, typically because the clash was
    /// saved between the caller's check and this write.</exception>
    public Task CreateConnectedSystemRunProfileAsync(ConnectedSystemRunProfile runProfile);
    public Task CreateConnectedSystemPartitionAsync(ConnectedSystemPartition connectedSystemPartition);
    public Task CreateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject);
    public Task CreateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects);
    public Task CreateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, Func<int, Task>? onBatchPersisted);
    public Task CreateConnectedSystemContainerAsync(ConnectedSystemContainer connectedSystemContainer);
    /// <summary>
    /// Creates a Connected System.
    /// </summary>
    /// <exception cref="JIM.Models.Exceptions.NameNotUniqueException">Another Connected System already has the name
    /// (#3271): the database's unique index refused it, typically because the clash was saved between the caller's check
    /// and this write. Nothing is left waiting to be saved.</exception>
    public Task CreateConnectedSystemAsync(ConnectedSystem connectedSystem);
    /// <summary>
    /// Creates a Synchronisation Rule.
    /// </summary>
    /// <exception cref="JIM.Models.Exceptions.NameNotUniqueException">Another Synchronisation Rule already has the name
    /// (#3271), refused by the database's unique index as for <see cref="CreateConnectedSystemAsync"/>.</exception>
    public Task CreateSyncRuleAsync(SyncRule syncRule);


    public Task UpdateConnectorDefinitionAsync(ConnectorDefinition connectorDefinition);
    /// <summary>
    /// Saves a Run Profile's changes.
    /// </summary>
    /// <exception cref="JIM.Models.Exceptions.RunProfileNameNotUniqueException">Another Run Profile on the Connected
    /// System already has the new name (#3269): the database's unique index refused it, typically because the clash was
    /// saved between the caller's check and this write.</exception>
    public Task UpdateConnectedSystemRunProfileAsync(ConnectedSystemRunProfile connectedSystemRunProfile);
    public Task UpdateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject);
    public Task UpdateConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<(Guid CsoId, ConnectedSystemObjectAttributeValue Value)>? pendingAdditions = null,
        List<Guid>? pendingRemovalIds = null);

    /// <summary>
    /// Atomically claims an unjoined Connected System Object for a Metaverse Object during export
    /// matching (join-before-provision); the claim succeeds only if the object is still unclaimed
    /// at write time, guarding against two Metaverse Objects racing to join the same object;
    /// returns true if the claim was written, false if another Metaverse Object claimed it first.
    /// On success the row's MetaverseObjectId, JoinType (Joined), DateJoined, Status (Normal) and join
    /// record (the export Synchronisation Rule whose matching found it, #348, and the Object Matching Rule and values
    /// it matched on, #2052) are set; the caller owns fixing up any tracked instance to match (raw SQL bypasses the
    /// change tracker).
    /// </summary>
    public Task<bool> TryClaimConnectedSystemObjectForJoinAsync(Guid connectedSystemObjectId, Guid metaverseObjectId, DateTime dateJoined, int joinSyncRuleId, string joinSyncRuleName,
        int? joinObjectMatchingRuleId, string? joinMatchValue);

    /// <summary>
    /// Batch updates only the join-related columns (JoinType, DateJoined, MetaverseObjectId) on
    /// Connected System Objects. Used during sync page flush where AutoDetectChangesEnabled is
    /// disabled and EF cannot detect CSO scalar property changes automatically.
    /// </summary>
    /// <remarks>See <see cref="ISyncRepository.UpdateConnectedSystemObjectJoinStatesAsync"/> for the guarded clear.</remarks>
    public Task<int> UpdateConnectedSystemObjectJoinStatesAsync(List<ConnectedSystemObject> connectedSystemObjects,
        IReadOnlyDictionary<Guid, uint>? synchronisationPendingSeenRowVersions = null);

    /// <summary>
    /// Updates a Connected System Object and explicitly adds new attribute values to the DbContext.
    /// This is needed when adding attribute values to a CSO that was loaded without any (e.g., PendingProvisioning).
    /// </summary>
    public Task UpdateConnectedSystemObjectWithNewAttributeValuesAsync(ConnectedSystemObject connectedSystemObject, List<ConnectedSystemObjectAttributeValue> newAttributeValues);

    /// <summary>
    /// Batch records the attribute values a successful export gave Connected System Objects, in one transaction: inserts
    /// the new values and deletes the stored rows they supersede. See
    /// <see cref="ISyncRepository.UpdateConnectedSystemObjectsWithNewAttributeValuesAsync"/>.
    /// </summary>
    /// <param name="updates">A list of tuples containing the CSO to update and any new attribute values to add.</param>
    /// <param name="supersededValueIds">The ids of the stored attribute values the new ones replace; none by default.</param>
    public Task UpdateConnectedSystemObjectsWithNewAttributeValuesAsync(List<(ConnectedSystemObject cso, List<ConnectedSystemObjectAttributeValue> newAttributeValues)> updates,
        IReadOnlyCollection<Guid>? supersededValueIds = null);

    /// <summary>
    /// Saves a Connected System's graph.
    /// </summary>
    /// <exception cref="JIM.Models.Exceptions.NameNotUniqueException">Another Connected System already has the new name
    /// (#3271), refused by the database's unique index as for <see cref="CreateConnectedSystemAsync"/>.</exception>
    public Task UpdateConnectedSystemAsync(ConnectedSystem connectedSystem);

    /// <summary>
    /// Persists a hierarchy refresh: the Connected System with its Partitions and Containers as the refresh left them,
    /// and the deletion of every Partition and Container the refresh removed, in one save.
    /// </summary>
    /// <param name="connectedSystem">The refreshed Connected System, change-tracked by this repository's context.
    /// A detached instance is refused rather than saved, because removing a Partition or Container from a detached
    /// graph deletes nothing (#2743).</param>
    /// <param name="removedPartitions">The Partitions the refresh removed. Each one's Containers are among
    /// <paramref name="removedContainers"/>.</param>
    /// <param name="removedContainers">The Containers the refresh removed, with every Container beneath them.</param>
    public Task UpdateConnectedSystemHierarchyAsync(ConnectedSystem connectedSystem,
        IReadOnlyCollection<ConnectedSystemPartition> removedPartitions,
        IReadOnlyCollection<ConnectedSystemContainer> removedContainers);

    /// <summary>
    /// Gets every Connected System setting value that holds a value for an encrypted setting
    /// (<see cref="ConnectedSystemSettingType.StringEncrypted"/>), across all Connected Systems, with its Setting
    /// loaded. Used by the startup pass that encrypts any credential found stored in clear.
    /// </summary>
    public Task<List<ConnectedSystemSettingValue>> GetEncryptedSettingValuesAsync();

    /// <summary>
    /// Writes one setting value's <see cref="ConnectedSystemSettingValue.StringEncryptedValue"/> column and nothing
    /// else, so converging a stored credential to its encrypted form touches no other part of the Connected System.
    /// </summary>
    public Task UpdateSettingValueEncryptedValueAsync(int settingValueId, string encryptedValue);

    /// <summary>
    /// Persists ONLY the Connected System's persisted connector data column (the connector's machine-generated
    /// watermark/state), leaving the rest of the row and the whole graph untouched. Exists because routing this
    /// write through <see cref="UpdateConnectedSystemAsync"/> marked the entire graph Modified, so runtime-only
    /// setting-value instances the in-memory system happened to carry (composed with a Setting navigation but no
    /// FK scalar) were faithfully written back with SettingId 0, failing the export run on a foreign key
    /// violation the moment a connector first returned close-time state. A watermark write must never be able
    /// to touch configuration rows.
    /// </summary>
    public Task UpdateConnectedSystemPersistedConnectorDataAsync(int connectedSystemId, string? persistedConnectorData);

    /// <summary>
    /// Gets the Delta Import watermark JIM holds for each Partition of a Connected System that has one (#2715). A
    /// Partition with no row has no watermark. Untracked.
    /// </summary>
    public Task<List<ConnectedSystemPartitionWatermark>> GetPartitionWatermarksAsync(int connectedSystemId);

    /// <summary>
    /// Records what a completed import reached, in one transaction (enrolling in an ambient one where there is one):
    /// the Connected System's persisted connector data, a watermark for each Partition in
    /// <paramref name="partitionWatermarks"/> (written or replaced, <see cref="ConnectedSystemPartitionWatermark.RecordedAt"/>
    /// set to <paramref name="recordedAt"/> whether or not the value changed), the removal of the watermark of each
    /// Partition in <paramref name="partitionWatermarksToClear"/>, and the removal of every watermark whose Partition
    /// is no longer selected (#2715).
    /// <para>
    /// A Partition that is not the Connected System's, or that was removed while the import ran, is skipped rather
    /// than failing the write: the import has staged everything it read by now, and a refusal here would be the worst
    /// possible moment. Two imports of one Connected System may record at once (parallel Schedule steps); the last
    /// writer wins, which costs at most a re-read, never a skipped change.
    /// </para>
    /// <para>
    /// Like <see cref="UpdateConnectedSystemPersistedConnectorDataAsync"/>, touches no tracked state, so it never
    /// flushes the import's tracked graph.
    /// </para>
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the import read.</param>
    /// <param name="persistedConnectorData">The Connected System's new persisted connector data; null leaves it as it is.</param>
    /// <param name="partitionWatermarks">The watermark to record for each Partition, by Partition id.</param>
    /// <param name="partitionWatermarksToClear">The Partitions whose watermark the import cleared, by id.</param>
    /// <param name="recordedAt">When the watermarks are recorded (UTC).</param>
    /// <returns>What the write changed.</returns>
    public Task<ImportWatermarkRecordingResult> RecordImportWatermarksAsync(int connectedSystemId, string? persistedConnectorData,
        IReadOnlyDictionary<int, string> partitionWatermarks, IReadOnlyCollection<int> partitionWatermarksToClear, DateTime recordedAt);

    /// <summary>
    /// Removes the watermark of every Partition of a Connected System that is no longer selected (#2715), so a
    /// Partition selected again later reads every object in it rather than resuming from a watermark taken before its
    /// objects were obsoleted while it was out of scope.
    /// </summary>
    /// <returns>How many watermarks were removed.</returns>
    public Task<int> DeleteWatermarksOfDeselectedPartitionsAsync(int connectedSystemId);

    /// <summary>
    /// Persists a Connected System update including reconciliation of its ObjectTypes and their Attributes.
    /// Unlike <see cref="UpdateConnectedSystemAsync"/>, which only persists the root plus partitions and
    /// setting values, this method also adds newly-discovered object types/attributes and applies updates to
    /// existing ones. It is used by schema import and the schema selection save path, where the object type
    /// collection is the authoritative payload. Removal of object types/attributes that disappeared at the
    /// source is intentionally out of scope here (see issue #782); those require reference-aware deletion.
    /// </summary>
    public Task UpdateConnectedSystemSchemaAsync(ConnectedSystem connectedSystem);

    /// <summary>
    /// Saves a Synchronisation Rule's graph.
    /// </summary>
    /// <exception cref="JIM.Models.Exceptions.NameNotUniqueException">Another Synchronisation Rule already has the new
    /// name (#3271), refused by the database's unique index as for <see cref="CreateConnectedSystemAsync"/>.</exception>
    public Task UpdateSyncRuleAsync(SyncRule syncRule);

    /// <summary>
    /// Deletes Connected System Objects by id, with their attribute values and the rows the database cascades with
    /// them, leaving the change tracker matching the database (see <c>ISyncRepository.DeleteConnectedSystemObjectsAsync</c>,
    /// which this backs).
    /// </summary>
    public Task DeleteConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects);
    public Task DeleteConnectedSystemContainerAsync(ConnectedSystemContainer connectedSystemContainer);
    public Task DeleteConnectedSystemPartitionAsync(ConnectedSystemPartition connectedSystemPartition);
    public Task DeleteConnectedSystemRunProfileAsync(ConnectedSystemRunProfile runProfile);
    public Task DeleteConnectorDefinitionAsync(ConnectorDefinition connectorDefinition);

    /// <summary>
    /// Deletes settings a Connector no longer declares, along with any values administrators saved against them.
    /// </summary>
    /// <remarks>
    /// Detaching the setting from its Connector Definition is not sufficient: the relationship's foreign key is
    /// nullable, so the row survives with no definition while still being referenced by saved values, and the
    /// withdrawn setting keeps appearing on Connected Systems that hold one.
    /// </remarks>
    public Task DeleteConnectorDefinitionSettingsAsync(IList<ConnectorDefinitionSetting> connectorDefinitionSettings);

    public Task DeleteConnectorDefinitionFileAsync(ConnectorDefinitionFile connectorDefinitionFile);
    public Task DeleteSyncRuleAsync(SyncRule syncRule);

    public Task<bool> IsObjectTypeAttributeBeingReferencedAsync(ConnectedSystemObjectTypeAttribute connectedSystemObjectTypeAttribute);

    #region Object Types and Attributes
    /// <summary>
    /// Gets a Connected System Object Type by ID.
    /// </summary>
    /// <param name="id">The unique identifier of the object type.</param>
    Task<ConnectedSystemObjectType?> GetObjectTypeAsync(int id);

    /// <summary>
    /// Updates a Connected System Object Type.
    /// </summary>
    /// <param name="objectType">The object type to update.</param>
    Task UpdateObjectTypeAsync(ConnectedSystemObjectType objectType);

    #region Object Type extensions (auxiliary classes)

    /// <summary>
    /// Gets every auxiliary class selection an administrator has made on a Connected System, with both ends of
    /// each pairing loaded.
    /// </summary>
    Task<List<ConnectedSystemObjectTypeExtension>> GetObjectTypeExtensionsAsync(int connectedSystemId);

    /// <summary>
    /// Records that one Object Type extends another. Does nothing if the pairing already exists, so a caller
    /// re-asserting a selection does not have to check first.
    /// </summary>
    /// <returns>True if a new pairing was recorded; false if it already existed.</returns>
    Task<bool> AddObjectTypeExtensionAsync(int baseObjectTypeId, int extensionObjectTypeId);

    /// <summary>
    /// Withdraws an auxiliary class selection. Does nothing if the pairing is not there.
    /// </summary>
    /// <returns>True if a pairing was removed; false if there was nothing to remove.</returns>
    Task<bool> RemoveObjectTypeExtensionAsync(int baseObjectTypeId, int extensionObjectTypeId);

    /// <summary>
    /// Names the structural Object Type JIM should use as the carrier when creating objects of a type that cannot
    /// stand alone, or clears it when passed null.
    /// </summary>
    Task SetStructuralCarrierObjectTypeAsync(int objectTypeId, int? carrierObjectTypeId);

    #endregion

    #region Auxiliary class discovery

    /// <summary>
    /// Starts a discovery run for a Connected System.
    /// </summary>
    Task<AuxiliaryClassDiscoveryRun> CreateAuxiliaryClassDiscoveryRunAsync(AuxiliaryClassDiscoveryRun run);

    /// <summary>
    /// Gets the most recently started discovery run for a Connected System, with its results, or null if there has
    /// never been one.
    /// </summary>
    Task<AuxiliaryClassDiscoveryRun?> GetLatestAuxiliaryClassDiscoveryRunAsync(int connectedSystemId);

    /// <summary>
    /// Gets the discovery run currently in flight for a Connected System, or null if none is.
    /// </summary>
    Task<AuxiliaryClassDiscoveryRun?> GetInProgressAuxiliaryClassDiscoveryRunAsync(int connectedSystemId);

    /// <summary>
    /// Persists a discovery run's progress, outcome and results.
    /// </summary>
    Task UpdateAuxiliaryClassDiscoveryRunAsync(AuxiliaryClassDiscoveryRun run);

    #endregion

    /// <summary>
    /// Gets a Connected System Attribute by ID.
    /// </summary>
    /// <param name="id">The unique identifier of the attribute.</param>
    Task<ConnectedSystemObjectTypeAttribute?> GetAttributeAsync(int id);

    /// <summary>
    /// Batch loads Connected System Attributes by multiple IDs in a single query.
    /// Used to pre-fetch attribute definitions for batch export processing.
    /// </summary>
    /// <param name="ids">The attribute IDs to load.</param>
    /// <returns>A dictionary keyed by attribute ID for O(1) lookup.</returns>
    Task<Dictionary<int, ConnectedSystemObjectTypeAttribute>> GetAttributesByIdsAsync(IEnumerable<int> ids);

    /// <summary>
    /// Updates a Connected System Attribute.
    /// </summary>
    /// <param name="attribute">The attribute to update.</param>
    Task UpdateAttributeAsync(ConnectedSystemObjectTypeAttribute attribute);

    /// <summary>
    /// Batch updates multiple Connected System Attributes in a single transaction.
    /// </summary>
    /// <param name="attributes">The attributes to update.</param>
    Task UpdateAttributesAsync(IEnumerable<ConnectedSystemObjectTypeAttribute> attributes);
    #endregion

    #region Object Matching Rules
    /// <summary>
    /// Creates a new Object Matching Rule for a Connected System Object Type.
    /// </summary>
    Task CreateObjectMatchingRuleAsync(ObjectMatchingRule rule);

    /// <summary>
    /// Updates an existing Object Matching Rule.
    /// </summary>
    Task UpdateObjectMatchingRuleAsync(ObjectMatchingRule rule);

    /// <summary>
    /// Deletes an Object Matching Rule and its sources.
    /// </summary>
    Task DeleteObjectMatchingRuleAsync(ObjectMatchingRule rule);

    /// <summary>
    /// Makes the stored Simple mode Object Matching Rules of each Connected System Object Type in
    /// <paramref name="ruleSets"/> exactly the rules of its set, in one database transaction: stored rules the set does
    /// not hold are deleted with their sources, rules with an id are updated (their sources saved as a set), and rules
    /// with no id are inserted. All or nothing; a failure leaves every Object Type's rules as they were.
    /// </summary>
    /// <remarks>
    /// The rules' <see cref="ObjectMatchingRule.Order"/> is written as given, so the caller assigns it from the list
    /// position. A rule with an id that is not stored on its set's Object Type is refused rather than inserted.
    /// </remarks>
    /// <exception cref="InvalidDataException">A rule's id is not stored on its set's Object Type, or its owner disagrees with the set.</exception>
    Task SaveObjectMatchingRuleSetsAsync(IReadOnlyCollection<ObjectMatchingRuleSet> ruleSets);

    /// <summary>
    /// Gets an Object Matching Rule by ID with all related entities loaded.
    /// </summary>
    Task<ObjectMatchingRule?> GetObjectMatchingRuleAsync(int id);

    /// <summary>
    /// An Object Matching Rule as it is stored, untracked: never the instance a caller on the same context is editing.
    /// The save gate (#2055 Phase 4b) runs test cases against it as the "before" of a save.
    /// </summary>
    Task<ObjectMatchingRule?> GetObjectMatchingRuleUntrackedAsync(int id);

    /// <summary>
    /// The Object Matching Rules with these ids that still exist, each with its source's Connected System attribute
    /// and its Target Metaverse Attribute: what an explanation needs to say what a rule compares (#2052).
    /// </summary>
    Task<List<ObjectMatchingRule>> GetObjectMatchingRulesAsync(IReadOnlyCollection<int> ids);
    #endregion

    #region Connected System Deletion
    /// <summary>
    /// Deletes all Connected System Objects and their dependencies for a Connected System.
    /// This is used by both ClearConnectedSystemObjects and DeleteConnectedSystem.
    /// Does NOT delete the Connected System itself or its configuration (Synchronisation Rules, Run Profiles, etc.).
    /// </summary>
    /// <param name="connectedSystemId">The ID of the Connected System.</param>
    /// <param name="deleteChangeHistory">If true, deletes ConnectedSystemObjectChanges. If false, nulls the CSO FK.</param>
    /// <param name="recordJoinsForReconciliation">Whether to record a <see cref="JIM.Models.Staging.ConnectorSpaceClearJoinRecord"/>
    /// (#1605) for every joined Connected System Object as step zero of this method's own transaction, before
    /// anything is removed. True for a Connector Space clear, whose join set the post-clear reconciliation
    /// sweep needs; false for Connected System deletion, where recording joins for a system about to cease to
    /// exist is pointless.</param>
    /// <returns>Counts of Pending Exports, Connected System Objects and join records removed/written.</returns>
    Task<ClearConnectedSystemResult> DeleteAllConnectedSystemObjectsAndDependenciesAsync(int connectedSystemId, bool deleteChangeHistory, bool recordJoinsForReconciliation);

    /// <summary>
    /// Clears a Connected System's Connector Space in one transaction (enrolling in an ambient one where there is one):
    /// every Connected System Object and its dependencies, as <see cref="DeleteAllConnectedSystemObjectsAndDependenciesAsync"/>
    /// removes them with joins recorded for the post-clear reconciliation sweep (#1605), every Partition's Delta Import
    /// watermark, and the Connected System's persisted connector data replaced with
    /// <paramref name="persistedConnectorDataAfterClear"/>, so no Delta Import starting point survives the objects it was
    /// taken against (#2724).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to clear.</param>
    /// <param name="deleteChangeHistory">If true, deletes ConnectedSystemObjectChanges. If false, nulls the CSO FK.</param>
    /// <param name="persistedConnectorDataAfterClear">The persisted connector data to leave: what the Connector keeps
    /// besides its Delta Import watermark, or null when it keeps nothing else. Always written.</param>
    /// <returns>Counts of what the clear removed and recorded.</returns>
    Task<ClearConnectedSystemResult> ClearConnectorSpaceAsync(int connectedSystemId, bool deleteChangeHistory, string? persistedConnectorDataAfterClear);

    /// <summary>
    /// Deletes a Connected System and all its related data using bulk SQL operations for performance.
    /// Should only be called after verifying no sync operations are running.
    /// </summary>
    /// <param name="connectedSystemId">The ID of the Connected System to delete.</param>
    /// <param name="deleteChangeHistory">Whether to delete change history for the deleted CSOs. Default: false (preserves audit trail).</param>
    Task DeleteConnectedSystemAsync(int connectedSystemId, bool deleteChangeHistory = false);

    /// <summary>
    /// The Metaverse Object ids recorded by <see cref="DeleteAllConnectedSystemObjectsAndDependenciesAsync"/>
    /// for the given Connected System's most recent clear (#1605): the full recorded set, rejoined or not.
    /// Used by the post-clear reconciliation sweep purely for the recorded count that anchors the re-join
    /// shortfall percentage; <see cref="GetConnectorSpaceClearJoinRecordedMetaverseObjectIdsWithoutRejoinAsync"/>
    /// is what the sweep evaluates against. Empty when the system has never been cleared with reconciliation
    /// recording, or its record set has already been consumed and deleted.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose recorded join set is wanted.</param>
    Task<List<Guid>> GetConnectorSpaceClearJoinRecordedMetaverseObjectIdsAsync(int connectedSystemId);

    /// <summary>
    /// The subset of <see cref="GetConnectorSpaceClearJoinRecordedMetaverseObjectIdsAsync"/> that have NOT
    /// rejoined this Connected System: no <see cref="JIM.Models.Staging.ConnectedSystemObject"/> with a
    /// matching <c>MetaverseObjectId</c> and this system's id currently exists. Set-based (a single
    /// correlated NOT EXISTS query, expressed as EF LINQ so it translates on PostgreSQL and runs unmodified
    /// against the EF in-memory provider the workflow test harness uses) so the #1605 Functional Requirement
    /// 9 shortfall check, and the Deletion Rule evaluation pass that follows it, cost one query each
    /// regardless of how many objects were recorded at the clear. A Connector Space with 100,000 joined
    /// objects at clear time must not pay 100,000 round trips before the sweep decides anything; only the
    /// (much smaller, departures-bounded) objects this returns are looked up individually afterwards, for
    /// their remaining joined systems.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose non-rejoined recorded objects are wanted.</param>
    Task<List<Guid>> GetConnectorSpaceClearJoinRecordedMetaverseObjectIdsWithoutRejoinAsync(int connectedSystemId);

    /// <summary>
    /// Deletes the given Connected System's <see cref="JIM.Models.Staging.ConnectorSpaceClearJoinRecord"/>
    /// rows (#1605): called once the post-clear reconciliation sweep completes (the record has served its
    /// purpose), and as a step of Connected System deletion (ahead of the system row itself, which the
    /// record's foreign key would otherwise block).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose join records are being removed.</param>
    Task DeleteConnectorSpaceClearJoinRecordsAsync(int connectedSystemId);

    /// <summary>
    /// Gets the count of Synchronisation Rules for a Connected System.
    /// </summary>
    Task<int> GetSyncRuleCountAsync(int connectedSystemId);

    /// <summary>
    /// The names of other Connected Systems' Synchronisation Rules whose scoping criteria test for a connection to one of
    /// this Connected System's Object Types (#2021). While any exist, the Connected System cannot be deleted.
    /// </summary>
    Task<IReadOnlyList<string>> GetSyncRuleNamesWithConnectionCriteriaToAsync(int connectedSystemId);

    /// <summary>
    /// Gets the count of Run Profiles for a Connected System.
    /// </summary>
    Task<int> GetRunProfileCountAsync(int connectedSystemId);

    /// <summary>
    /// Gets the count of Partitions for a Connected System.
    /// </summary>
    Task<int> GetPartitionCountAsync(int connectedSystemId);

    /// <summary>
    /// Gets the count of Containers for a Connected System.
    /// </summary>
    Task<int> GetContainerCountAsync(int connectedSystemId);

    /// <summary>
    /// Gets the count of Activities for a Connected System.
    /// </summary>
    Task<int> GetActivityCountAsync(int connectedSystemId);

    /// <summary>
    /// Gets the count of MVOs joined to CSOs for a Connected System.
    /// </summary>
    Task<int> GetJoinedMvoCountAsync(int connectedSystemId);

    /// <summary>
    /// Checks if there is a running sync task for a Connected System.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System ID to check.</param>
    /// <returns>The running task, or null if no task is running.</returns>
    Task<SynchronisationWorkerTask?> GetRunningSyncTaskAsync(int connectedSystemId);

    /// <summary>
    /// Returns the IDs of Connected System Objects whose value for the given date attribute falls within the
    /// (afterUtc, throughUtc] window. Backs the inbound lane of the Temporal Scope Reconciler's candidate
    /// pre-filter (#892): the caller shifts this window by a relative-date criterion's offset so the result is a
    /// superset of the CSOs whose truth-value for that criterion flipped since the last reconciliation. The final
    /// scope decision is made by the reconciler's in-memory full evaluation, so a generous window is safe. Served
    /// by the composite (AttributeId, DateTimeValue) partial index.
    /// </summary>
    /// <param name="attributeId">The Connected System Object Type Attribute the criterion filters on.</param>
    /// <param name="afterUtc">Exclusive lower bound on the date value, or null to omit the lower bound (bootstrap / open window).</param>
    /// <param name="throughUtc">Inclusive upper bound on the date value.</param>
    Task<List<Guid>> GetConnectedSystemObjectIdsByDateAttributeRangeAsync(int attributeId, DateTime? afterUtc, DateTime throughUtc);

    /// <summary>
    /// Returns, for each of the given Connected Systems, the configuration objects whose change affects that system's
    /// synchronisation outcomes: its Synchronisation Rules, the Metaverse Object Types those rules target, and the
    /// Metaverse Attributes those rules reference. Backs the "configuration changed since last Full Synchronisation"
    /// indicator, which uses these sets to attribute each recorded change to precisely the systems it affects.
    ///
    /// Every requested system gets an entry, including ones with no Synchronisation Rules at all (an empty scope, so
    /// only changes to the system itself count).
    /// </summary>
    Task<List<ConnectedSystemConfigurationScope>> GetConfigurationScopesAsync(IList<int> connectedSystemIds);
    #endregion

    #region Configuration Changes Awaiting Synchronisation (#2615)

    /// <summary>
    /// Records a saved configuration change as awaiting synchronisation for one Connected System Object Type (#2615):
    /// the Connected System's next synchronisation, Delta or Full, processes every object of that type and then marks
    /// the change applied (<see cref="ISyncRepository.ClaimConfigurationChangeSynchronisationsAsync"/>).
    /// <para>
    /// Written only after the configuration change itself has been saved. The synchronisation's claim relies on that
    /// order: a row that exists is a change that is already in the Synchronisation Rules the run then loads, so a
    /// claimed change is never one the run could not see.
    /// </para>
    /// </summary>
    /// <param name="change">The change to record. Its <see cref="ConfigurationChangeSynchronisation.ClaimedByActivityId"/>
    /// and <see cref="ConfigurationChangeSynchronisation.AppliedAt"/> must be unset.</param>
    Task CreateConfigurationChangeSynchronisationAsync(ConfigurationChangeSynchronisation change);

    /// <summary>
    /// Returns, for each of the given Connected Systems, the Object Types whose objects its next synchronisation will all
    /// process because of saved configuration changes that have not been applied yet, with how many changes wait behind
    /// each and since when. Systems with nothing waiting have no entries. Backs the "changes awaiting synchronisation"
    /// part of the configuration drift indicator, in one read however many systems are asked about.
    /// <para>
    /// A plain read: it claims nothing and marks nothing, so a page showing it never moves a change on.
    /// </para>
    /// </summary>
    Task<List<ObjectTypeAwaitingSynchronisation>> GetConfigurationChangesAwaitingSynchronisationAsync(IList<int> connectedSystemIds);

    /// <summary>
    /// Returns the saved changes still awaiting one Connected System's next synchronisation, newest first, with the Object
    /// Type and Connected System names and who saved each. For the page that lists what is waiting; the aggregate read
    /// above is what a list of systems uses.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System.</param>
    /// <param name="maxChanges">The most changes to return, so a system that has been saved to a great many times cannot
    /// make the page heavy. The aggregate read carries the true count.</param>
    Task<List<ConfigurationChangeSynchronisationSummary>> GetConfigurationChangeSynchronisationSummariesAwaitingAsync(int connectedSystemId, int maxChanges);

    /// <summary>
    /// Returns the changes an Activity is part of (#2615): those it recorded, when it is a configuration change, and those
    /// a synchronisation run claimed, when it is a run. Applied or not. Ordered by Object Type name, then oldest first, so
    /// a caller can group them.
    /// </summary>
    /// <param name="activityId">The Activity.</param>
    /// <param name="maxChanges">The most changes to return.</param>
    Task<List<ConfigurationChangeSynchronisationSummary>> GetConfigurationChangeSynchronisationSummariesForActivityAsync(Guid activityId, int maxChanges);

    #endregion
}