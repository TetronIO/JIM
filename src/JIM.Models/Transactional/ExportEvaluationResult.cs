// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;

namespace JIM.Models.Transactional;

/// <summary>
/// Result of export evaluation including Pending Exports and no-net-change statistics.
/// </summary>
public class ExportEvaluationResult
{
    /// <summary>
    /// List of PendingExports that were created.
    /// </summary>
    public List<PendingExport> PendingExports { get; set; } = [];

    /// <summary>
    /// Already-staged Pending Exports (e.g. from drift detection earlier in the same page) that this
    /// evaluation merged its attribute changes into, rather than creating a new row for (Unique Value
    /// Generation, #242). Distinct from <see cref="PendingExports"/>: an entry here already belongs to the
    /// caller's own batch-create list, so it must never be added a second time, but a generated export
    /// mapping's change merged into it still needs resolving (<c>SyncTaskProcessorBase.ResolveExportGeneratedValuesAsync</c>
    /// must scan this list too, not only <see cref="PendingExports"/>), or its marker survives unresolved
    /// into <c>FlushPendingExportOperationsAsync</c>'s integrity guard.
    /// </summary>
    public List<PendingExport> MergedExistingPendingExports { get; set; } = [];

    /// <summary>
    /// List of CSOs created for provisioning (when deferSave is true).
    /// These need to be batch-persisted by the caller before the Pending Exports.
    /// </summary>
    public List<ConnectedSystemObject> ProvisioningCsosToCreate { get; set; } = [];

    /// <summary>
    /// The export Synchronisation Rule that caused each provisioning CSO in
    /// <see cref="ProvisioningCsosToCreate"/> to be created, keyed by the provisioning CSO's id.
    /// Enables the worker to attribute Provisioned sync outcome nodes to the causing rule (#1085).
    /// </summary>
    public Dictionary<Guid, SyncRule> ProvisioningSyncRulesByCsoId { get; set; } = [];

    /// <summary>
    /// Count of attributes skipped because the CSO already has the current value.
    /// This represents true no-net-changes where the MVO had updates but the CSO matches.
    /// </summary>
    public int CsoAlreadyCurrentCount { get; set; }

    /// <summary>
    /// Ids of joined, non-PendingProvisioning Connected System Objects whose (Metaverse Object,
    /// export rule) pair passed the scope gate during this evaluation, whether or not any attribute
    /// changes were staged; used by the page flush to cancel stale Delete Pending Exports (#1018).
    /// </summary>
    public HashSet<Guid> InScopeJoinedCsoIds { get; set; } = [];

    /// <summary>
    /// Attribute Flow errors raised during evaluation, each costing the object one attribute rather than the
    /// whole export: a multi-valued Metaverse source attribute held more than one value but the target Connected
    /// System attribute is single-valued (#435), or an Expression read an attribute the Metaverse Object has no
    /// value for while its Missing Input Behaviour is FailMapping (#1361). No Pending Export change was generated
    /// for those attributes; the worker surfaces each as the RPEI its <see cref="AttributeFlowError.Kind"/> names.
    /// </summary>
    public List<AttributeFlowError> AttributeFlowErrors { get; set; } = [];

    /// <summary>
    /// Outbound Synchronisation Rules that could not export because the Metaverse Object's one Connected
    /// System Object in the target Connected System is of a different Connected System Object Type than the
    /// Rule targets (#1331). No Pending Export was staged for those Rules; the worker surfaces each as a
    /// CouldNotExportDueToExistingConnectedSystemObject RPEI.
    /// </summary>
    public List<ExportObjectTypeConflict> ObjectTypeConflicts { get; set; } = [];

    /// <summary>
    /// Metaverse Objects that two or more enabled export Synchronisation Rules have in scope for the same Connected System
    /// and Object Type (#2820). Nothing was staged for any of those rules on the object; the worker surfaces each as an
    /// ExportRuleOverlap RPEI.
    /// </summary>
    public List<ExportRuleOverlap> RuleOverlaps { get; set; } = [];

    /// <summary>
    /// Connected System Objects a covering export Synchronisation Rule took over because the Metaverse Object left the scope
    /// of the rule that managed them (#2822). Their joins were re-pointed and persisted during the evaluation; the worker
    /// records each as a <c>HandedToAnotherExportRule</c> outcome.
    /// </summary>
    public List<ExportRuleHandOver> HandOvers { get; set; } = [];

    /// <summary>
    /// Accounts that were never created, whose managing export rule left the Metaverse Object's scope while another rule that
    /// provisions still covers it (#3197): there was nothing to hand over, so the unsent Create and the placeholder Connected
    /// System Object were cancelled in this evaluation, and the covering rule provisions the account afresh. The deletes have
    /// succeeded by the time one is listed; the worker records each as a <c>ProvisioningCancelled</c> outcome.
    /// </summary>
    public List<CancelledProvisioning> CancelledProvisionings { get; set; } = [];

    /// <summary>
    /// The values export rules set to Recall its values cleared from accounts they stopped covering while the accounts
    /// stayed (#2826), for the worker to report on the object's execution item.
    /// </summary>
    public List<ExportRuleRecall> Recalls { get; set; } = [];

    /// <summary>
    /// Outbound Synchronisation Rules that could not provision the Metaverse Object because export matching could not
    /// settle on an existing Connected System Object to join instead (#2052): a rule's values found more than one, or
    /// a rule could not be worked out. Nothing was joined, provisioned or staged for those Rules; the worker surfaces
    /// each as the Run Profile Execution Item error its <see cref="ProvisioningMatchError.ErrorType"/> names.
    /// </summary>
    public List<ProvisioningMatchError> ProvisioningMatchErrors { get; set; } = [];

    /// <summary>
    /// Changes queued on target objects' Pending Exports that this evaluation withdrew, because the targets already
    /// hold the values the Metaverse now wants (#2001). Nothing new is staged for them; the worker and the recall
    /// executors (#2011) record each as a Pending Export Changes Withdrawn outcome on the object's execution item.
    /// </summary>
    public List<PendingExportChangesWithdrawal> Withdrawals { get; set; } = [];

    /// <summary>
    /// Changes this evaluation appended onto the Create Pending Export of an account whose Create may already have been sent
    /// (#3213). The Create is never re-sent, so nothing new appears in <see cref="PendingExports"/>; the worker records each
    /// entry as a Pending Export Created outcome staging an Update, as it does for an account that exists.
    /// </summary>
    public List<PendingExportChangesAppended> AppendedChanges { get; set; } = [];

    /// <summary>
    /// Export rules that started covering an account in this evaluation besides the rule managing it (#2826), for the page
    /// flush to record once any account this evaluation creates exists.
    /// </summary>
    public List<ExportRuleCoverage> CoverageStarted { get; set; } = [];

    /// <summary>
    /// Export rules that no longer cover an account they were recorded as covering (#2826), for the page flush to remove.
    /// </summary>
    public List<(Guid ConnectedSystemObjectId, int SyncRuleId)> CoverageEnded { get; set; } = [];
}
