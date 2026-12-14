// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using JIM.Models.Staging;

namespace JIM.Models.Transactional;

/// <summary>
/// Result of an export execution run.
/// </summary>
public class ExportExecutionResult
{
    /// <summary>
    /// The warnings the Connector raised during the run (#1468), for the export's Activity. Every export path records into
    /// this one collector, the parallel one included, so nothing a batch raised is lost.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public JIM.Models.Activities.ConnectorWarningCollector ConnectorWarnings { get; } = new();

    /// <summary>
    /// The Connected System ID this export was for.
    /// </summary>
    public int ConnectedSystemId { get; set; }

    /// <summary>
    /// The mode this export ran in (Preview Only or Preview and Sync).
    /// </summary>
    public SyncRunMode RunMode { get; set; }

    /// <summary>
    /// When the export execution started.
    /// </summary>
    public DateTime StartedAt { get; set; }

    /// <summary>
    /// When the export execution completed.
    /// </summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>
    /// Total number of Pending Exports that were processed.
    /// </summary>
    public int TotalPendingExports { get; set; }

    /// <summary>
    /// Number of exports that succeeded.
    /// </summary>
    public int SuccessCount { get; set; }

    /// <summary>
    /// Number of exports that failed.
    /// </summary>
    public int FailedCount { get; set; }

    /// <summary>
    /// Number of exports that were deferred due to unresolved references. Counts exports that wrote
    /// nothing this run; an export that wrote what it could and is waiting only on its references is
    /// counted in <see cref="SuccessCount"/> and <see cref="PartiallyExportedCount"/> instead.
    /// </summary>
    public int DeferredCount { get; set; }

    /// <summary>
    /// Number of exports written in part (issue #1398): every change that could be written was, and
    /// the export stays pending for the reference changes that could not be resolved yet. Also
    /// counted in <see cref="SuccessCount"/>, because something was written.
    /// </summary>
    public int PartiallyExportedCount { get; set; }

    /// <summary>
    /// Number of reference values left unwritten because the referenced Metaverse Object has no
    /// Connected System Object in the target at all (issue #1398). A reference whose target exists
    /// but has no anchor yet is merely waiting and is not counted here. Reported per the Connected
    /// System's <see cref="ConnectedSystem.UnresolvedReferenceHandling"/>.
    /// </summary>
    public int UnresolvableReferenceCount { get; set; }

    /// <summary>
    /// Number of queued reference values withdrawn because the Metaverse Object they referred to has been deleted, so
    /// they could never be written. A Pending Export left with nothing to export is finished with.
    /// </summary>
    /// <remarks>Issue #3078: Metaverse Object deletion does not reach Pending Export changes naming the object.</remarks>
    public int WithdrawnReferenceCount { get; set; }

    /// <summary>
    /// IDs of the Pending Exports that were processed.
    /// Use these IDs to fetch the actual PendingExport records for detailed information.
    /// Note: These records may be deleted after successful export, use ProcessedExportItems instead.
    /// </summary>
    public List<Guid> ProcessedPendingExportIds { get; set; } = [];

    /// <summary>
    /// Information about each processed export for activity tracking.
    /// This is captured before Pending Exports are deleted, allowing execution item creation.
    /// </summary>
    public List<ProcessedExportItem> ProcessedExportItems { get; set; } = [];

    /// <summary>
    /// External IDs of containers that were created during this export session.
    /// Used by JIM to auto-select newly created containers in the hierarchy.
    /// </summary>
    public List<string> CreatedContainerExternalIds { get; set; } = [];

    /// <summary>
    /// Number of Pending Exports refused before being sent, because a class they add to an object has required
    /// attributes that nothing satisfies.
    /// </summary>
    /// <remarks>
    /// Counted apart from other failures because it points at a configuration gap an administrator can close (an
    /// Attribute Flow is missing, or an auxiliary class selection should be withdrawn), rather than at something
    /// that went wrong at the Connected System.
    /// </remarks>
    public int ClassMembershipRefusedCount { get; set; }

    /// <summary>
    /// Number of Pending Exports refused before being sent, because each carried more than one change for a
    /// single-valued attribute (#2182).
    /// </summary>
    /// <remarks>
    /// Counted apart from <see cref="ClassMembershipRefusedCount"/> because it points at a fault in JIM rather than at
    /// configuration: export staging gives a single-valued attribute exactly one change, so an export carrying two
    /// means staging or merging went wrong. Nothing an administrator configures should ever make it non-zero.
    /// </remarks>
    public int SingleValuedContradictionRefusedCount { get; set; }

    /// <summary>
    /// Queued attribute changes withdrawn before the export ran because nothing authorised them any more: their export
    /// Synchronisation Rule was deleted or disabled, its Attribute Flow for the attribute was removed or disabled, or the
    /// account was no longer joined (it left the rule's scope with the Disconnect action).
    /// </summary>
    public int QueuedChangesWithdrawnCount { get; set; }

    /// <summary>
    /// Update Pending Exports deleted before the export ran because withdrawing their stale changes left them empty.
    /// </summary>
    public int PendingExportsWithdrawnCount { get; set; }

    #region Optimistic Export Apply (issue #1079)

    /// <summary>
    /// Number of successful, non-Delete Pending Exports whose exported attribute values were
    /// applied to their Connected System Object's in-memory attribute values.
    /// </summary>
    public int OptimisticApplyAppliedCount { get; set; }

    /// <summary>
    /// Number of Pending Exports skipped by optimistic apply because they were Delete-ChangeType
    /// (D6: the CSO obsolete/delete lifecycle owns that path).
    /// </summary>
    public int OptimisticApplySkippedCount { get; set; }

    /// <summary>
    /// Number of Pending Exports for which optimistic apply failed and was skipped (D7:
    /// failure-contained; the export itself already succeeded, and the confirming import
    /// self-heals). Never fails the batch, the Pending Export updates, or the Activity.
    /// </summary>
    public int OptimisticApplyFailedCount { get; set; }

    /// <summary>
    /// Number of auto-confirmed file exports that reached the target but whose values could not be recorded on
    /// their Connected System Objects (issue #1936). Unlike <see cref="OptimisticApplyFailedCount"/>, nothing
    /// self-heals these: an auto-confirmed target is never imported from, so its exports are left
    /// <c>ExportNotConfirmed</c> to be sent again on the next export run, and the run reports them as a warning.
    /// </summary>
    public int UnrecordedExportCount { get; set; }

    /// <summary>
    /// Number of Reference attribute values applied with <c>UnresolvedReferenceValue</c> populated
    /// but <c>ReferenceValueId</c> left null, because the referenced Connected System Object could
    /// not be resolved this run (D5). These rows still confirm and still diff clean on the
    /// confirming import.
    /// </summary>
    public int OptimisticApplyUnresolvedReferenceCount { get; set; }

    #endregion

    #region Initial Password Provisioning (issue #1121)

    /// <summary>
    /// Number of newly provisioned accounts recorded as owed an initial password. The password itself is
    /// delivered by a later pass; this counts the work staged, not the passwords set.
    /// </summary>
    public int InitialPasswordsStagedCount { get; set; }

    /// <summary>
    /// Number of newly provisioned accounts JIM failed to record as owed an initial password.
    /// <para>
    /// Contained, but never silent. The accounts were created in the Connected System and their exports
    /// succeeded, so this must not fail the batch; unlike the optimistic apply above, though, nothing
    /// self-heals a password that nobody knows is owed, so the count is reported on the export Activity as a
    /// warning and the service log names the accounts. Exporting again does not re-stage the passwords, because
    /// only the Create that provisions an account stages one; an administrator sets them with the set-password
    /// action instead.
    /// </para>
    /// </summary>
    public int InitialPasswordStagingFailedCount { get; set; }

    /// <summary>
    /// Number of exports that wrote an account's enabled state (#2064) whose owed first password JIM failed to mark as
    /// set by an Attribute Flow. Contained like a staging failure: the directory has changed and the exports succeeded.
    /// Not silent, because a password delivered to such an account would follow the provisioning Synchronisation
    /// Rule's Enable Account instead of the flow, until Enforce State corrects it.
    /// </summary>
    public int InitialPasswordMarkingFailedCount { get; set; }

    /// <summary>
    /// Number of newly provisioned accounts whose first password is a password change already waiting for the person
    /// (#2160): their own password, or an administrator's set naming the account, now carrying the Initial Password's
    /// promises about the account. No Initial Password was queued for them, and none is counted in
    /// <see cref="InitialPasswordsStagedCount"/>.
    /// </summary>
    public int InitialPasswordsCarriedCount { get; set; }


    /// <summary>
    /// Unique Value Generation (#242, release 4): exports rejected because a generated value they carried was
    /// already in use, whose value Collision Remediation revised. Each is left Pending for the next synchronisation
    /// to re-stage, and is also counted in <see cref="DeferredCount"/>.
    /// </summary>
    public int GeneratedValuesRemediatedCount { get; set; }

    /// <summary>
    /// Unique Value Generation (#242, release 4): exports rejected because a generated value they carried was
    /// already in use, whose value could not safely be revised, so the assignment needs an administrator's decision
    /// and the export is Parked. Also counted in <see cref="FailedCount"/>.
    /// </summary>
    public int GeneratedValuesNeedingDecisionCount { get; set; }

    #endregion

    #region Exchange recipients (#2021)

    /// <summary>
    /// Number of Exchange changes newly queued for accounts whose export declared a recipient state: the work staged for
    /// the Exchange delivery lane, not the recipients made.
    /// </summary>
    public int ExchangeChangesStagedCount { get; set; }

    /// <summary>
    /// Number of Exchange changes that replaced one already queued for their account, because the export declared a
    /// different state. Not counted in <see cref="ExchangeChangesStagedCount"/>.
    /// </summary>
    public int ExchangeChangesSupersededCount { get; set; }

    /// <summary>
    /// Number of exports whose declared recipient state the account's queued Exchange change already carried, so the
    /// change was left as it was (a cancellation still holds, a parked change stays parked).
    /// </summary>
    public int ExchangeChangesUnchangedCount { get; set; }

    /// <summary>
    /// Number of exports declaring a recipient type that does not fit the object (a mailbox on a group, a group that is
    /// not universal mail-enabled). Nothing was queued; each is reported on a follow-up Activity under its export item.
    /// </summary>
    public int ExchangeChangesRefusedCount { get; set; }

    /// <summary>
    /// Number of exports declaring a change of an existing recipient's type, which this release does not make. Nothing
    /// was queued; each is reported on a follow-up Activity under its export item.
    /// </summary>
    public int ExchangeTypeChangesNotMadeCount { get; set; }

    /// <summary>
    /// Number of exported accounts whose declared recipient state JIM failed to queue or report.
    /// <para>
    /// Contained, but never silent: the accounts were written to the directory and their exports succeeded, so this
    /// must not fail the batch, but nothing will reach Exchange for them until the declared state is exported again.
    /// The count is reported on the export Activity as a warning, and the service log names the accounts.
    /// </para>
    /// </summary>
    public int ExchangeChangeStagingFailedCount { get; set; }

    #endregion

    #region Run Profile Safeguards (issue #1618)

    /// <summary>
    /// Number of creates the Run Profile's Max creates limit withheld this run. Zero when there was
    /// no limit, or the limit was never reached. The withheld creates stay Pending, untouched, for
    /// the next Export run.
    /// </summary>
    public int CreatesWithheld { get; set; }

    /// <summary>
    /// Number of updates the Run Profile's Max updates limit withheld this run. Zero when there was
    /// no limit, or the limit was never reached. The withheld updates stay Pending, untouched, for
    /// the next Export run.
    /// </summary>
    public int UpdatesWithheld { get; set; }

    /// <summary>
    /// Number of deletes the Run Profile's Max deletes limit withheld this run. Zero when there was
    /// no limit, or the limit was never reached. The withheld deletes stay Pending, untouched, for
    /// the next Export run.
    /// </summary>
    public int DeletesWithheld { get; set; }

    #endregion

    #region Partition placement (issue #2723)

    /// <summary>
    /// Number of objects this run created or renamed that its Connector placed in one of the Connected System's
    /// Partitions. Zero for a Connector that cannot place objects.
    /// </summary>
    public int PlacedInAPartitionCount { get; set; }

    /// <summary>
    /// Number of objects this run created or renamed that its Connector placed in none of the Connected System's
    /// Partitions; each keeps the Partition JIM held for it. Zero for a Connector that cannot place objects.
    /// </summary>
    public int PlacedInNoPartitionCount { get; set; }

    /// <summary>
    /// Number of objects whose recorded Partition this run changed, to the one its Connector placed them in.
    /// </summary>
    public int PartitionChangedCount { get; set; }

    /// <summary>
    /// Number of objects this run created or renamed whose Partition could not be recorded; each keeps the Partition JIM
    /// held for it until an import reads it. The exports themselves succeeded and are recorded.
    /// </summary>
    public int PartitionRecordingFailedCount { get; set; }

    #endregion

    /// <summary>
    /// The run's time on the gate its parallel batches share to use the run's own database context (#2895), by purpose:
    /// waiting for it and holding it. Empty when the batches ran one at a time. For the end-of-run log.
    /// </summary>
    public ExportContextGateTimings ContextGateTimings { get; } = new();
}

/// <summary>
/// Information about a processed export, captured before deletion for activity tracking.
/// </summary>
public class ProcessedExportItem
{
    /// <summary>
    /// The change type that was exported (Create, Update, Delete).
    /// </summary>
    public PendingExportChangeType ChangeType { get; set; }

    /// <summary>
    /// The Connected System Object that was exported (if available).
    /// </summary>
    public ConnectedSystemObject? ConnectedSystemObject { get; set; }

    /// <summary>
    /// Number of attribute value changes in this export.
    /// </summary>
    public int AttributeChangeCount { get; set; }

    /// <summary>
    /// The attribute value changes from the Pending Export, captured before deletion.
    /// Used to create ConnectedSystemObjectChange records for export change history.
    /// </summary>
    public List<PendingExportAttributeValueChange> AttributeValueChanges { get; set; } = [];

    /// <summary>
    /// Whether the export succeeded.
    /// </summary>
    public bool Succeeded { get; set; }

    /// <summary>
    /// Error message if the export failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// <see cref="ErrorMessage"/> as a message, where JIM worded it itself, so the portal shows it in the reader's
    /// language (#3084). Setting it also sets <see cref="ErrorMessage"/> to its British English. Null where the error is
    /// another system's own words.
    /// </summary>
    public JimMessage? ErrorMessageDetail
    {
        get => _errorMessageDetail;
        set
        {
            _errorMessageDetail = value;
            if (value != null)
                ErrorMessage = value.ToEnglish();
        }
    }

    private JimMessage? _errorMessageDetail;

    /// <summary>
    /// Number of retry attempts if the export failed.
    /// </summary>
    public int ErrorCount { get; set; }

    /// <summary>
    /// Classifies the type of error when the export failed.
    /// Null when the export succeeded.
    /// </summary>
    public ConnectedSystemExportErrorType? ErrorType { get; set; }

    /// <summary>
    /// The attribute the Connected System named when it rejected the export because a value is already in use
    /// (<see cref="ConnectedSystemExportResult.RejectedAttributeName"/>); null when it named none or the export did
    /// not fail that way.
    /// </summary>
    public string? RejectedAttributeName { get; set; }

    /// <summary>
    /// What Collision Remediation did with this rejection (Unique Value Generation, #242, release 4); null when the
    /// export did not fail that way, or the rejection was reported as an ordinary export error.
    /// </summary>
    public GeneratedValueCollisionOutcome? GeneratedValueCollision { get; set; }

    /// <summary>
    /// The id the Run Profile Execution Item for this export must take, when the export server needed to name the item
    /// before it exists (a Collision Remediation records it on the assignment and the revision-pending record, so the
    /// next synchronisation's causal edge can point at it). Null lets the item take an id of its own.
    /// </summary>
    public Guid? ExecutionItemId { get; set; }

    /// <summary>
    /// The Pending Export this item reports on, captured before it is deleted. Set for every item raised by
    /// execution so a deferred item (one that wrote nothing) can still be tied to its export, and identifies
    /// the export cycle on the causal edge recording why the export happened (#1223).
    /// </summary>
    public Guid? PendingExportId { get; set; }

    /// <summary>
    /// The Metaverse Object whose change produced the Pending Export, copied from
    /// <see cref="PendingExport.SourceMetaverseObjectId"/>.
    /// </summary>
    public Guid? SourceMetaverseObjectId { get; set; }

    /// <summary>
    /// The Run Profile Execution Item of the synchronisation that staged the Pending Export, copied from
    /// <see cref="PendingExport.QueuedByRunProfileExecutionItemId"/>. Null for an export staged before that
    /// was recorded, or by a path that had no execution item to name.
    /// </summary>
    public Guid? QueuedByRunProfileExecutionItemId { get; set; }

    /// <summary>
    /// Every synchronisation that staged the Pending Export, oldest first, copied from
    /// <see cref="PendingExport.StagedByRunProfileExecutionItemIds"/>.
    /// </summary>
    public List<Guid> StagedByRunProfileExecutionItemIds { get; set; } = [];

    /// <summary>
    /// The Synchronisation Rule whose provisioning decision produced this export, copied from
    /// <see cref="PendingExport.ProvisioningSyncRuleId"/>. Only ever set for a create.
    /// </summary>
    public int? ProvisioningSyncRuleId { get; set; }

    /// <summary>
    /// Copies the identifiers that say why this export happened off the Pending Export being carried out, and
    /// returns this item so it can be captured in a single expression at each call site.
    /// </summary>
    /// <remarks>
    /// A method rather than three assignments repeated per site: the export path builds these items in eight
    /// places, and a set of provenance fields that has to be remembered eight times is a set that will be
    /// forgotten in the ninth. The Pending Export row is deleted the moment the export succeeds, so a field
    /// missed here cannot be recovered afterwards.
    /// </remarks>
    public ProcessedExportItem WithCauseFrom(PendingExport export)
    {
        ArgumentNullException.ThrowIfNull(export);

        PendingExportId = export.Id;
        SourceMetaverseObjectId = export.SourceMetaverseObjectId;
        QueuedByRunProfileExecutionItemId = export.QueuedByRunProfileExecutionItemId;
        StagedByRunProfileExecutionItemIds = [.. export.Stagers()];
        ProvisioningSyncRuleId = export.ProvisioningSyncRuleId;
        return this;
    }

    /// <summary>
    /// True when nothing was written to the Connected System for this export this run: it was deferred
    /// whole and this item exists only to carry <see cref="UnresolvedReferenceMessage"/>. Such an item
    /// is neither a success nor a failure of the export.
    /// </summary>
    public bool Deferred { get; set; }

    /// <summary>
    /// Set when the export left references unwritten that can never resolve as things stand: the
    /// referenced Metaverse Object has no Connected System Object in the target (issue #1398). Names
    /// the attribute and the referenced object. Only populated when the Connected System's Unresolved
    /// Reference Handling is Error; the processor records it on the Run Profile Execution Item as an
    /// unresolved reference error, exactly as the import side reports its own.
    /// </summary>
    public string? UnresolvedReferenceMessage { get; set; }

    /// <summary>
    /// <see cref="UnresolvedReferenceMessage"/> as a message the portal shows in the reader's language (#3084). Setting it
    /// also sets <see cref="UnresolvedReferenceMessage"/> to its British English.
    /// </summary>
    public JimMessage? UnresolvedReferenceMessageDetail
    {
        get => _unresolvedReferenceMessageDetail;
        set
        {
            _unresolvedReferenceMessageDetail = value;
            if (value != null)
                UnresolvedReferenceMessage = value.ToEnglish();
        }
    }

    private JimMessage? _unresolvedReferenceMessageDetail;

    /// <summary>
    /// True when this item's Connected System Object row has already been removed by the export server
    /// as part of processing this item: a successful Delete export of a Connected System Object whose
    /// provisioning was never confirmed by an import (Status stayed PendingProvisioning throughout).
    /// Such an object can never be obsoleted or deleted by a later import (deletion detection deliberately
    /// excludes PendingProvisioning objects), so a successful export of its own Delete is the only
    /// confirmation it will ever get, and the export server removes it immediately rather than leaving it
    /// stranded.
    /// <para>
    /// <see cref="ConnectedSystemObject"/> is still populated on this item so callers can read its display
    /// fields before the row is gone, but its database row no longer exists: a consumer that builds a
    /// persisted record from this item (an RPEI, a change-history row) must not set that record's Connected
    /// System Object navigation or foreign key when this flag is true, or the insert fails against a row
    /// that is no longer there.
    /// </para>
    /// </summary>
    public bool ConnectedSystemObjectRemoved { get; set; }

    /// <summary>
    /// Set on a completed Disable whose account was not disconnected because an import rule holds its join (#3170), or because
    /// JIM could not decide whether one does. The account stays disabled and joined; the Run Profile Execution Item records
    /// the join being kept.
    /// </summary>
    public ExportJoinKept? JoinKept { get; set; }
}
