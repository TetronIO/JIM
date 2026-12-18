// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Logic.DTOs;

/// <summary>
/// Summary statistics for an executed Synchronisation Rule deletion recall task (#1537): what the recall
/// withdrew, what surviving contributors took over, and what was staged for export, recorded on the task's
/// Activity and logged at completion.
/// </summary>
public class SyncRuleDeletionRecallResult
{
    /// <summary>
    /// How many Metaverse Objects held values contributed by the deleted rule and were processed.
    /// </summary>
    public int MetaverseObjectsProcessed { get; set; }

    /// <summary>
    /// How many attribute values the recall withdrew (the deleted rule's contributions).
    /// </summary>
    public int ValuesRecalled { get; set; }

    /// <summary>
    /// How many attribute values a surviving contributor was re-elected for (the attribute handed over
    /// rather than blanked).
    /// </summary>
    public int AttributesReElected { get; set; }

    /// <summary>
    /// How many attributes were genuinely cleared: recalled with no surviving contributor and no other
    /// value remaining (the No Contributor outcome).
    /// </summary>
    public int AttributesCleared { get; set; }

    /// <summary>
    /// How many Pending Exports the recall staged for mapped target systems.
    /// </summary>
    public int PendingExportsStaged { get; set; }

    /// <summary>
    /// How many changes already queued on target objects' Pending Exports the recall withdrew, because the targets
    /// already hold the values the Metaverse now has (#2011). Each is recorded on its object's execution item.
    /// </summary>
    public int PendingExportChangesWithdrawn { get; set; }

    /// <summary>
    /// How many times an export Synchronisation Rule set to Recall its values had them cleared from a Connected System Object it stopped
    /// covering because the recall took the Metaverse Object out of its scope (#3255, #3256), as a synchronisation clears them.
    /// Each is recorded on its object's execution item.
    /// </summary>
    public int ExportRuleValuesRecalled { get; set; }

    /// <summary>
    /// How many Connected System Objects another export Synchronisation Rule took over because the recall took the Metaverse Object out of
    /// the scope of the rule managing them (#3255, #3256), as a synchronisation hands them over. Each is recorded on its object's execution item.
    /// </summary>
    public int AccountsHandedToAnotherExportRule { get; set; }

    /// <summary>
    /// How many Metaverse Objects had their recall skipped because no remaining joined Connected System
    /// carries an enabled import Synchronisation Rule for the object's type (#1570 last-known-state
    /// preservation): their values were kept as-is rather than withdrawn. Only ever non-zero when the recall
    /// scope is a disappearance (IsDeliberateWithdrawal false) and the caller supplied a
    /// RemainingImportSourceEvaluator.
    /// </summary>
    public int MetaverseObjectsPreserved { get; set; }

    /// <summary>
    /// How many attribute values were preserved rather than recalled under the #1570 gate above.
    /// </summary>
    public int ValuesPreserved { get; set; }

    /// <summary>
    /// How many Metaverse Objects were left exactly as they were, each recorded with a ScopingCriterionFailed error,
    /// because a surviving contributor's scope could not be decided (#2336). Their values keep the recalled rule's
    /// provenance, so a caller must not sever it (by deleting the rule) while any is held back.
    /// </summary>
    public int MetaverseObjectsHeldBack { get; set; }

    /// <summary>
    /// How many of the Connected System Objects an export Synchronisation Rule's recall changed were ones the rule manages
    /// (it provisioned them or joined them by export matching), rather than ones it only covers.
    /// </summary>
    public int ManagedConnectedSystemObjectsRecalled { get; set; }

    /// <summary>
    /// How many Connected System Objects the recall was to visit but could not find (re-joined elsewhere since the coverage was
    /// recorded, for example), so nothing was recalled from them.
    /// </summary>
    public int ConnectedSystemObjectsNotFound { get; set; }
}
