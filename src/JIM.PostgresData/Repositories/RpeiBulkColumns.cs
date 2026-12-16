// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.PostgresData.Repositories;

/// <summary>
/// The single source of truth for the column lists used by the raw-SQL paths that persist Activity
/// Run Profile Execution Items and their sync outcomes (SyncRepository.RpeiOperations.cs). Every
/// writer for a table MUST write values in exactly this order. BulkInsertColumnCompletenessTests
/// asserts the insert lists match the EF model's mapped columns exactly, and that every column has
/// a conscious home in either the update list or the documented exclusion list, so a migration
/// cannot silently leave a raw writer behind (this is how ErrorStackTrace was dropped from the
/// bulk field update while its two sibling error columns were written).
/// </summary>
internal static class RpeiBulkColumns
{
    /// <summary>
    /// Insert columns for the ActivityRunProfileExecutionItems table.
    /// </summary>
    internal static readonly string[] ActivityRunProfileExecutionItems =
    [
        "Id", "ActivityId", "ObjectChangeType", "NoChangeReason",
        "ConnectedSystemObjectId", "ExternalIdSnapshot", "DisplayNameSnapshot",
        "ObjectTypeSnapshot", "ErrorType", "ErrorMessage", "ErrorStackTrace", "ErrorMessageDetailJson",
        "AttributeFlowCount", "OutcomeSummary", "PendingExportId",
        "DeletionPolicySnapshotJson", "MetaverseObjectId", "UnresolvedReferenceCount",
        "AttributeValueErrorsJson", "SourceLocation", "ImportedObjectSnapshotJson",
        "InformationMessage", "InformationMessageDetailJson"
    ];

    /// <summary>
    /// Update columns for the bulk field update (BulkUpdateRpeiFieldsRawAsync): the outcome and
    /// error fields mutated on an already-persisted RPEI. The error columns (ErrorType, ErrorMessage,
    /// ErrorStackTrace and ErrorMessageDetailJson, the message behind the English, #3039) are co-mutated at
    /// every worker error site and must always travel together. DeletionPolicySnapshotJson is
    /// outcome data recorded when a deletion rule evaluation resolves (#119), which can happen after
    /// the RPEI is first persisted, so it travels with OutcomeSummary rather than the exclusions.
    /// InformationMessage and InformationMessageDetailJson (#3210) are the statement a confirming import's
    /// reconciliation makes on the item of an object whose export it held, and reconciliation can run after the
    /// import's own item for that object was first persisted, so they travel here too. Every read that feeds this
    /// update must select them, or the update would null them.
    /// </summary>
    internal static readonly string[] ActivityRunProfileExecutionItemsUpdate =
    [
        "OutcomeSummary", "ErrorType", "ErrorMessage", "ErrorStackTrace", "ErrorMessageDetailJson",
        "AttributeFlowCount", "DeletionPolicySnapshotJson", "InformationMessage", "InformationMessageDetailJson"
    ];

    /// <summary>
    /// Columns deliberately excluded from <see cref="ActivityRunProfileExecutionItemsUpdate"/>:
    /// the identity, snapshots and change classification are immutable once the RPEI is inserted.
    /// UnresolvedReferenceCount (#959) is too: an import records it while resolving references, before
    /// the item is first inserted, and the only later writer is the narrow statement a Full Import's
    /// end-of-run reference sweep uses for items saved before it ran (#2521,
    /// <c>SyncRepository.UpdateUnresolvedReferenceReportsAsync</c>). Leaving it out also means an update
    /// built from a read that does not select it (the cross-page merge read) cannot null it. The same
    /// holds for AttributeValueErrorsJson and SourceLocation (#2066), which an import records from what the
    /// Connector reported, before the item is first inserted, and for ImportedObjectSnapshotJson (#874), which an import
    /// records for an object it rejected, also before the item is first inserted.
    /// </summary>
    internal static readonly string[] ActivityRunProfileExecutionItemsUpdateExclusions =
    [
        "Id", "ActivityId", "ObjectChangeType", "NoChangeReason", "ConnectedSystemObjectId",
        "ExternalIdSnapshot", "DisplayNameSnapshot", "ObjectTypeSnapshot", "PendingExportId", "MetaverseObjectId",
        "UnresolvedReferenceCount", "AttributeValueErrorsJson", "SourceLocation", "ImportedObjectSnapshotJson"
    ];

    /// <summary>
    /// Insert columns for the ActivityRunProfileExecutionItemSyncOutcomes table. Outcomes are only ever inserted, never
    /// updated in place, so there is no update list. DetailMessageDetailJson is DetailMessage as a stored message (#3094).
    /// </summary>
    internal static readonly string[] ActivityRunProfileExecutionItemSyncOutcomes =
    [
        "Id", "ActivityRunProfileExecutionItemId", "ParentSyncOutcomeId",
        "OutcomeType", "TargetEntityId", "TargetEntityDescription",
        "DetailCount", "DetailMessage", "Ordinal", "ConnectedSystemObjectChangeId",
        "SyncRuleId", "SyncRuleName", "StagedChangeType",
        "ObjectMatchingRuleId", "ObjectMatchingRuleDescriptionSnapshot", "MatchedValue", "DetailMessageDetailJson"
    ];
}
