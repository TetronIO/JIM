// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using JIM.Models.Resources;

namespace JIM.Models.Sync;

/// <summary>
/// Records the values an export Synchronisation Rule set to Recall its values cleared from an account it stopped covering
/// while the account stayed (#2826): the Metaverse Object left the rule's scope, and another export rule still covers it, or
/// took it over. Surfaced as an <c>ExportRuleValuesRecalled</c> outcome on the object's Run Profile Execution Item, beside
/// the Update that carries the clearing changes.
/// </summary>
public class ExportRuleRecall
{
    /// <summary>
    /// The Connected System Object whose values were recalled.
    /// </summary>
    public required Guid ConnectedSystemObjectId { get; set; }

    /// <summary>
    /// The Metaverse Object the Connected System Object is joined to.
    /// </summary>
    public required Guid MetaverseObjectId { get; set; }

    /// <summary>
    /// The Connected System the Connected System Object belongs to.
    /// </summary>
    public required int ConnectedSystemId { get; set; }

    /// <summary>
    /// The export Synchronisation Rule whose values were recalled.
    /// </summary>
    public required int SyncRuleId { get; set; }

    /// <summary>
    /// The name of the export Synchronisation Rule whose values were recalled.
    /// </summary>
    public required string SyncRuleName { get; set; }

    /// <summary>
    /// The names of the attributes cleared.
    /// </summary>
    public required IReadOnlyList<string> AttributeNames { get; set; }

    /// <summary>
    /// Says what happened, for the administrator: the detail of the run's outcome and of the Synchronisation Preview's alike.
    /// </summary>
    public string DescribeForAdministrator() => Describe().ToEnglish();

    /// <summary><see cref="DescribeForAdministrator"/> as a message.</summary>
    public JimMessage Describe() =>
        JimMessage.Create(MessageCatalogues.Sync, nameof(SyncMessages.ExportRuleValuesRecalled), SyncRuleName, string.Join(", ", AttributeNames));
}
