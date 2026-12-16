// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Transactional;

/// <summary>
/// Changes an export evaluation appended onto the Create Pending Export of an account that may already have been
/// created (#3213). A Create that has been attempted or sent, and is awaiting confirmation, is never re-sent or
/// replaced: what the Metaverse now wants is added to the same Pending Export row, and travels as an Update once the
/// Create is confirmed. This records what was added so the run can report it on the execution item of the object whose
/// change caused it, as it would report an Update staged for an account that already exists, and the previews can
/// show the same outcome.
/// </summary>
/// <param name="PendingExportId">The Create Pending Export the changes were appended onto.</param>
/// <param name="ConnectedSystemObjectId">The target Connected System Object the Create provisions.</param>
/// <param name="ConnectedSystemId">The Connected System the target object belongs to.</param>
/// <param name="SyncRuleId">The export Synchronisation Rule whose evaluation produced the changes.</param>
/// <param name="SyncRuleName">That Synchronisation Rule's name, for attribution on the outcome.</param>
/// <param name="MetaverseObjectId">The Metaverse Object whose evaluation appended the changes.</param>
/// <param name="Changes">The changes added to the Create that it did not already carry: neither the staged changes they
/// replaced, nor a change that only restates one.</param>
public sealed record PendingExportChangesAppended(
    Guid PendingExportId,
    Guid ConnectedSystemObjectId,
    int ConnectedSystemId,
    int SyncRuleId,
    string SyncRuleName,
    Guid MetaverseObjectId,
    IReadOnlyList<PendingExportAttributeValueChange> Changes);
