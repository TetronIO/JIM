// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Transactional;

namespace JIM.Models.Staging;

/// <summary>
/// How one export Synchronisation Rule relates to a Connected System Object: whether it manages the object, covers it, or
/// has never covered it, and what it would do to the object if it were deprovisioned.
/// </summary>
public class ConnectedSystemObjectExportRuleRelationship
{
    /// <summary>
    /// The ID of the export Synchronisation Rule.
    /// </summary>
    public int SyncRuleId { get; set; }

    /// <summary>
    /// The name of the export Synchronisation Rule.
    /// </summary>
    public string SyncRuleName { get; set; } = null!;

    /// <summary>
    /// How the rule relates to the object: Manages, Covers or NeverCovered.
    /// </summary>
    public ExportRuleRelationship Relationship { get; set; }

    /// <summary>
    /// When the relationship began (UTC). For Covers, when the rule was first recorded as covering the object. For Manages,
    /// when the object was joined to its Metaverse Object. Null for NeverCovered, and for Manages when no join date is
    /// recorded.
    /// </summary>
    public DateTime? Since { get; set; }

    /// <summary>
    /// What the rule does to the object when its Metaverse Object leaves the rule's scope: Disconnect, Delete or Disable.
    /// </summary>
    public OutboundDeprovisionAction DeprovisioningAction { get; set; }

    /// <summary>
    /// The change that is queued to deprovision the object (Delete or Disable), when the rule manages or covers the object
    /// and such a change is waiting to be exported; otherwise null. Always null for NeverCovered.
    /// </summary>
    public PendingExportChangeType? QueuedDeprovisioning { get; set; }
}
