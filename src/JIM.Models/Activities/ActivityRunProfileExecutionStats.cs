// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations.Schema;

namespace JIM.Models.Activities;

/// <summary>
/// Represents statistics for an activity's Run Profile execution items, categorised by change type.
/// Not persisted.
/// </summary>
[NotMapped]
public class ActivityRunProfileExecutionStats
{
    public Guid ActivityId { get; set; }

    #region Import Stats (CSO operations)
    /// <summary>
    /// Count of new CSOs added to the connector space during import.
    /// </summary>
    public int TotalCsoAdds { get; set; }

    /// <summary>
    /// Count of existing CSOs updated during import.
    /// </summary>
    public int TotalCsoUpdates { get; set; }

    /// <summary>
    /// Count of CSOs marked as deleted (source system deletion detected).
    /// </summary>
    public int TotalCsoDeletes { get; set; }
    #endregion

    #region Sync Stats (MVO operations)
    /// <summary>
    /// Count of new MVOs created via projection.
    /// </summary>
    public int TotalProjections { get; set; }

    /// <summary>
    /// Count of CSOs joined to existing MVOs.
    /// </summary>
    public int TotalJoins { get; set; }

    /// <summary>
    /// Count of Attribute Flows between CSOs and MVOs.
    /// </summary>
    public int TotalAttributeFlows { get; set; }

    /// <summary>
    /// Count of CSOs disconnected from MVOs.
    /// </summary>
    public int TotalDisconnections { get; set; }

    /// <summary>
    /// Count of CSOs disconnected from MVOs because they fell out of scope of import Synchronisation Rule scoping criteria.
    /// </summary>
    public int TotalDisconnectedOutOfScope { get; set; }

    /// <summary>
    /// Count of every Connected System Object disconnected from its Metaverse Object, whether it was removed from
    /// its source system (<see cref="TotalDisconnections"/>) or left an import Synchronisation Rule's scope
    /// (<see cref="TotalDisconnectedOutOfScope"/>). Derived, not stored.
    /// </summary>
    /// <remarks>
    /// The two counters are kept apart because they have different causes, but every surface that answers "how many
    /// were disconnected?" wants both. Read this rather than adding the counters up at the call site.
    /// </remarks>
    public int TotalDisconnectionsIncludingOutOfScope => TotalDisconnections + TotalDisconnectedOutOfScope;

    /// <summary>
    /// Count of CSOs that fell out of scope but remained joined (InboundOutOfScopeAction = RemainJoined).
    /// Attribute Flow stopped but join preserved ("once managed, always managed" pattern).
    /// </summary>
    public int TotalOutOfScopeRetainJoin { get; set; }

    /// <summary>
    /// Count of CSOs where drift was detected and corrective Pending Exports were created.
    /// Drift occurs when target system attributes differ from expected MVO values.
    /// </summary>
    public int TotalDriftCorrections { get; set; }

    /// <summary>
    /// Count of CSOs provisioned to target Connected Systems during sync.
    /// Provisioning creates a new CSO in a target system as a result of export evaluation.
    /// </summary>
    public int TotalProvisioned { get; set; }

    /// <summary>
    /// Count of Metaverse Objects deleted. Populated for Metaverse Object Housekeeping Activities
    /// (grace-period deletion batches) and any run whose items carry MvoDeleted outcomes.
    /// </summary>
    public int TotalMvoDeleted { get; set; }

    /// <summary>
    /// Count of values JIM generated for a target attribute during sync (Unique Value Generation, #242):
    /// <see cref="ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAssigned"/> outcomes.
    /// </summary>
    public int TotalGeneratedValues { get; set; }

    /// <summary>
    /// Count of Run Profile Execution Items whose error type is <see cref="ActivityRunProfileExecutionItemErrorType.GeneratedValueExhausted"/>,
    /// <see cref="ActivityRunProfileExecutionItemErrorType.GeneratedValueWidthExceeded"/> or
    /// <see cref="ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved"/>
    /// (Unique Value Generation, #242).
    /// </summary>
    public int TotalGeneratedValueFailures { get; set; }

    /// <summary>
    /// Count of generated values Collision Remediation corrected during an export run after the target rejected
    /// them as already in use (Unique Value Generation, #242, release 4):
    /// <see cref="ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRemediated"/> outcomes.
    /// </summary>
    public int TotalGeneratedValuesRemediated { get; set; }

    /// <summary>
    /// Count of generated values held back because a value built from them needs another input the object has no
    /// value for yet (Generated Value Forms, #2023):
    /// <see cref="ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueWaiting"/> outcomes. Not a failure;
    /// a later synchronisation generates the value once the input arrives.
    /// </summary>
    public int TotalGeneratedValuesWaiting { get; set; }

    /// <summary>
    /// Count of generated values a target rejected that could not safely be corrected, so they wait on an
    /// administrator's decision (Unique Value Generation, #242, release 4): Run Profile Execution Items whose error
    /// type is <see cref="ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved"/>.
    /// </summary>
    public int TotalGeneratedValuesNeedingDecision { get; set; }
    #endregion

    #region Export Stats
    /// <summary>
    /// Count of objects exported to target systems (includes both initial creation and subsequent updates).
    /// </summary>
    public int TotalExported { get; set; }

    /// <summary>
    /// Count of objects deprovisioned from target systems.
    /// </summary>
    public int TotalDeprovisioned { get; set; }
    #endregion

    #region Pending Export Stats (surfaced during sync)
    /// <summary>
    /// Count of Pending Exports staged for the next export run.
    /// These are exports that were previously executed but not yet confirmed (ExportNotConfirmed status),
    /// giving operators visibility into what changes will be made to Connected Systems.
    /// </summary>
    public int TotalPendingExports { get; set; }
    #endregion

    #region Pending Export Reconciliation Stats (populated during confirming import)
    /// <summary>
    /// Count of Pending Exports that were fully confirmed and deleted.
    /// The exported attribute values matched the imported values.
    /// </summary>
    public int TotalPendingExportsConfirmed { get; set; }

    /// <summary>
    /// Count of Pending Exports with unconfirmed attributes that will be retried.
    /// Some attribute values did not match; they will be re-exported on the next export run.
    /// </summary>
    public int TotalPendingExportsRetrying { get; set; }

    /// <summary>
    /// Count of Pending Exports that failed after maximum retry attempts.
    /// Manual intervention may be required to resolve these exports.
    /// </summary>
    public int TotalPendingExportsFailed { get; set; }

    /// <summary>
    /// Count of objects with an exported change the import did not show, held because the Connected System is
    /// eventually consistent and the export is inside its Connector's settling window (#3210):
    /// <see cref="ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation"/> outcomes. Not a
    /// failure: nothing was sent again, and the next import judges the change. Counted from outcomes, so it is zero
    /// for a run recorded with sync outcome tracking off.
    /// </summary>
    public int TotalPendingExportsAwaitingConfirmation { get; set; }
    #endregion

    #region Shared Stats
    /// <summary>
    /// Total number of objects that were in scope for processing during the run.
    /// Used to calculate unchanged count: TotalObjectsProcessed - TotalObjectChangeCount.
    /// </summary>
    public int TotalObjectsProcessed { get; set; }

    /// <summary>
    /// Total count of all Run Profile execution items (objects that had changes).
    /// </summary>
    public int TotalObjectChangeCount { get; set; }

    /// <summary>
    /// Count of objects where no changes were needed.
    /// Calculated as TotalObjectsProcessed - TotalObjectChangeCount, but never negative.
    /// </summary>
    public int TotalUnchanged => Math.Max(0, TotalObjectsProcessed - TotalObjectChangeCount);

    /// <summary>
    /// Count of objects that encountered errors during processing.
    /// </summary>
    public int TotalObjectErrors { get; set; }

    /// <summary>
    /// Count of distinct object types processed.
    /// </summary>
    public int TotalObjectTypes { get; set; }

    /// <summary>
    /// Dictionary of object type names and their counts.
    /// Key is the object type name, value is the count of objects of that type.
    /// </summary>
    public Dictionary<string, int> ObjectTypeCounts { get; set; } = new();

    /// <summary>
    /// Dictionary of error type names and their counts.
    /// Key is the error type enum value, value is the count of objects with that error type.
    /// Only includes error types with count > 0 (excludes NotSet).
    /// </summary>
    public Dictionary<ActivityRunProfileExecutionItemErrorType, int> ErrorTypeCounts { get; set; } = new();

    /// <summary>
    /// How many outcomes of each type the Activity's execution items record, for every outcome type present.
    /// </summary>
    /// <remarks>
    /// Counts every outcome row, including outcomes nested under another outcome, so one execution item can add to
    /// several types. Unlike the hand-picked totals above, this reports outcome types no total names, and it is the
    /// only breakdown an Activity that is not a Run Profile execution (a Synchronisation Rule deletion, say) has.
    /// </remarks>
    public Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int> OutcomeTypeCounts { get; set; } = [];

    /// <summary>
    /// How many entries this import read from the Connected System and discarded because an excluded Container
    /// carved them out (#1255), keyed by that Container's id. Empty for every run that discarded nothing, which
    /// is every run on a Connected System carrying no exclusions.
    /// </summary>
    /// <remarks>
    /// Keyed by id rather than name because this is a historical record and the Container can be renamed, moved
    /// or removed afterwards; whoever renders it resolves the name from the hierarchy and says so plainly when
    /// the Container has since gone.
    /// </remarks>
    public Dictionary<int, int> EntriesDiscardedByExcludedContainer { get; set; } = new();

    /// <summary>
    /// Entries discarded across every exclusion, which is the figure that answers "why was this import slow?".
    /// </summary>
    public int TotalEntriesDiscardedByExclusion => EntriesDiscardedByExcludedContainer.Values.Sum();
    #endregion

    #region NoChange Reason Stats
    /// <summary>
    /// Count of objects where no MVO attributes relevant to export rules changed.
    /// </summary>
    public int TotalMvoNoAttributeChanges { get; set; }

    /// <summary>
    /// Count of objects where the CSO already had the target value(s).
    /// </summary>
    public int TotalCsoAlreadyCurrent { get; set; }
    #endregion

    #region Direct Creation Stats
    /// <summary>
    /// Count of MVOs directly created (e.g. via admin UI or data generation), not through sync operations.
    /// </summary>
    public int TotalCreated { get; set; }
    #endregion
}
