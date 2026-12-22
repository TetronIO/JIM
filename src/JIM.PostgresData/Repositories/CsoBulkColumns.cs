// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.PostgresData.Repositories;

/// <summary>
/// The single source of truth for the column lists used by the raw-SQL bulk paths that persist
/// Connected System Objects and their attribute values (the COPY and parameterised INSERT writers
/// in SyncRepository.CsOperations.cs and ConnectedSystemRepository, and the bulk UPDATE in
/// ConnectedSystemRepository). Every writer for a table MUST write values in exactly this order.
///
/// These lists exist because raw SQL bypasses the EF Core model: when a migration adds a column,
/// EF-tracked writes pick it up automatically but these statements silently drop it (this is how
/// PartitionId, assigned by the import processor for partition-scoped deletion detection, was
/// silently discarded by both the insert and update paths, leaving objects invisible to their
/// partition's obsoletion sweep). BulkInsertColumnCompletenessTests asserts each list matches the
/// EF model's mapped columns exactly, so adding a column without extending every writer fails the
/// build's test run rather than corrupting data at customer sites.
/// </summary>
internal static class CsoBulkColumns
{
    /// <summary>
    /// Insert columns for the ConnectedSystemObjects table.
    /// </summary>
    internal static readonly string[] ConnectedSystemObjects =
    [
        "Id", "ConnectedSystemId", "Created", "LastUpdated", "TypeId",
        "ExternalIdAttributeId", "SecondaryExternalIdAttributeId",
        "Status", "MetaverseObjectId", "JoinType", "DateJoined",
        "PartitionId", "ScopeReviewPending", "LastScopeEvaluatedAt",
        "ImportStateHash", "ImportStateFingerprint", "DerivedInputChangePending",
        "JoinMethod", "JoinSyncRuleId", "JoinSyncRuleName", "JoinObjectMatchingRuleId", "JoinMatchValue",
        "SynchronisationPending", "SharedMatchMetaverseObjectId", "DisabledByJimAt"
    ];

    /// <summary>
    /// Update columns for the ConnectedSystemObjects table: the mutable subset written by the raw
    /// bulk update path (<see cref="ConnectedSystemRepository"/>). Excluded beyond the immutable
    /// identity/creation columns (Id, ConnectedSystemId, Created, TypeId) are ScopeReviewPending and
    /// LastScopeEvaluatedAt: both have dedicated persistence statements on the scope-evaluation path,
    /// and writing them from entities held across a long import flush could overwrite a concurrent
    /// scope evaluation's newer values with stale in-memory state. ImportStateHash and
    /// ImportStateFingerprint (SPEC-1082 D6) are excluded for the same shape of reason but a
    /// stricter one: they are stamped EXCLUSIVELY by <c>StampImportStateAsync</c>, and only after
    /// the batch's attribute-value writes have committed. Writing them here (from CSO entities held
    /// across a long import flush, some of whose attribute values may not have committed yet) would
    /// let a stale in-memory hash overwrite a fresher stamp, or stamp a hash before the values it
    /// describes exist - the exact lie the stamp-ordering invariant exists to prevent.
    /// DerivedInputChangePending (#1750) is excluded for the ScopeReviewPending reason: it is set by another
    /// Connected System's synchronisation (a bulk mark on the hosting system's joined objects) and cleared by the
    /// hosting system's own, each through a dedicated statement, so an entity held across a long flush must never
    /// write back a stale value over a mark set concurrently.
    /// SynchronisationPending (#2092) is excluded because it is never written from the entity: the bulk update sets it
    /// to a constant true in the same statement (an update is a change synchronisation must process), so an import
    /// holding an object loaded before a synchronisation cleared it still announces the change it commits, and nothing
    /// can write a stale false over a concurrent mark.
    /// SharedMatchMetaverseObjectId (#3334) is excluded because it is written only by its dedicated statement, after a
    /// synchronisation page's guarded mark clears; an entity held across a long flush must not write a stale record.
    /// DisabledByJimAt (#3356) is excluded because it is written only by its dedicated statement, as an account is disabled or enabled.
    /// BulkInsertColumnCompletenessTests keeps this list in lockstep with
    /// <see cref="ConnectedSystemObjects"/> so a migration that adds a mutable column is a conscious
    /// decision here, not a silent omission.
    /// </summary>
    internal static readonly string[] ConnectedSystemObjectsUpdate =
    [
        "LastUpdated", "Status", "MetaverseObjectId", "JoinType", "DateJoined",
        "ExternalIdAttributeId", "SecondaryExternalIdAttributeId", "PartitionId",
        "JoinMethod", "JoinSyncRuleId", "JoinSyncRuleName", "JoinObjectMatchingRuleId", "JoinMatchValue"
    ];

    /// <summary>
    /// The join state of a Connected System Object: which Metaverse Object it is joined to, how and when, and the
    /// Synchronisation Rule responsible (#348). Written together by the synchronisation page flush, which persists
    /// joins, projections and released joins without rewriting the rest of the row; a join column left out of this
    /// list would be lost on every join made during synchronisation.
    /// </summary>
    internal static readonly string[] ConnectedSystemObjectsJoinStateUpdate =
    [
        "MetaverseObjectId", "JoinType", "DateJoined", "JoinMethod", "JoinSyncRuleId", "JoinSyncRuleName",
        "JoinObjectMatchingRuleId", "JoinMatchValue"
    ];

    /// <summary>
    /// Columns deliberately excluded from <see cref="ConnectedSystemObjectsUpdate"/>; see its
    /// documentation for the rationale per column.
    /// </summary>
    internal static readonly string[] ConnectedSystemObjectsUpdateExclusions =
    [
        "Id", "ConnectedSystemId", "Created", "TypeId", "ScopeReviewPending", "LastScopeEvaluatedAt",
        "ImportStateHash", "ImportStateFingerprint", "DerivedInputChangePending", "SynchronisationPending",
        "SharedMatchMetaverseObjectId", "DisabledByJimAt"
    ];

    /// <summary>
    /// Insert columns for the ConnectedSystemObjectAttributeValues table.
    /// </summary>
    internal static readonly string[] ConnectedSystemObjectAttributeValues =
    [
        "Id", "ConnectedSystemObjectId", "AttributeId", "StringValue",
        "DateTimeValue", "IntValue", "LongValue", "DecimalValue", "ByteValue",
        "GuidValue", "BoolValue", "ReferenceValueId", "UnresolvedReferenceValue"
    ];
}
