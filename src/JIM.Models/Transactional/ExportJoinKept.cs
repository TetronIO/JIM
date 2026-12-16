// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using JIM.Models.Resources;

namespace JIM.Models.Transactional;

/// <summary>
/// Records a join left in place when an export Synchronisation Rule's deprovisioning would have broken it (#3170): an import
/// rule made the join and still has the account in scope, so the export rule leaving scope cannot end it. Immutable.
/// Surfaced as an <c>ExportJoinKept</c> outcome on the object's Run Profile Execution Item.
/// </summary>
/// <param name="ConnectedSystemObjectId">The account whose join was kept.</param>
/// <param name="ConnectedSystemId">The Connected System the account belongs to.</param>
/// <param name="MetaverseObjectId">The Metaverse Object the account is still joined to.</param>
/// <param name="ExportSyncRuleId">The export rule whose deprovisioning would have broken the join; null when the join break
/// was the one that follows an exported Disable, which does not record which rule staged it.</param>
/// <param name="ExportSyncRuleName">That rule's name, snapshotted with it; null with <paramref name="ExportSyncRuleId"/>.</param>
/// <param name="HoldingImportSyncRuleId">The import rule that holds the join; null when JIM could not decide whether an
/// import rule still has the object in scope.</param>
/// <param name="HoldingImportSyncRuleName">That rule's name; null when none holds it.</param>
public sealed record ExportJoinKept(
    Guid ConnectedSystemObjectId,
    int ConnectedSystemId,
    Guid MetaverseObjectId,
    int? ExportSyncRuleId,
    string? ExportSyncRuleName,
    int? HoldingImportSyncRuleId,
    string? HoldingImportSyncRuleName)
{
    /// <summary>Says what happened, for the administrator.</summary>
    public string DescribeForAdministrator() => Describe().ToEnglish();

    /// <summary><see cref="DescribeForAdministrator"/> as a message.</summary>
    public JimMessage Describe() => (ExportSyncRuleName, HoldingImportSyncRuleName) switch
    {
        ({ } export, { } import) => JimMessage.Create(MessageCatalogues.Sync, nameof(SyncMessages.ExportJoinKept), export, import),
        ({ } export, null) => JimMessage.Create(MessageCatalogues.Sync, nameof(SyncMessages.ExportJoinKeptScopeUndecided), export),
        (null, { } import) => JimMessage.Create(MessageCatalogues.Sync, nameof(SyncMessages.ExportJoinKeptAfterDisable), import),
        _ => JimMessage.Create(MessageCatalogues.Sync, nameof(SyncMessages.ExportJoinKeptAfterDisableScopeUndecided))
    };
}
