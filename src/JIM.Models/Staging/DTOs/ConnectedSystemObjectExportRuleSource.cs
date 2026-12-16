// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Transactional;

namespace JIM.Models.Staging.DTOs;

/// <summary>
/// What is needed to work out how each export Synchronisation Rule relates to one Connected System Object: the object's
/// place and join, the rules recorded as covering it, and any change queued to deprovision it.
/// </summary>
public class ConnectedSystemObjectExportRuleSource
{
    /// <summary>The ID of the Connected System the object belongs to.</summary>
    public int ConnectedSystemId { get; set; }

    /// <summary>The ID of the object's Connected System Object Type.</summary>
    public int ConnectedSystemObjectTypeId { get; set; }

    /// <summary>The ID of the joined Metaverse Object's type; null when the object is not joined.</summary>
    public int? MetaverseObjectTypeId { get; set; }

    /// <summary>How the object was joined.</summary>
    public ConnectedSystemObjectJoinType JoinType { get; set; }

    /// <summary>The method that made the join; null when the object is not joined.</summary>
    public ConnectedSystemObjectJoinMethod? JoinMethod { get; set; }

    /// <summary>The rule recorded on the join; null when none.</summary>
    public int? JoinSyncRuleId { get; set; }

    /// <summary>When the object was joined (UTC); null when it is not joined.</summary>
    public DateTime? DateJoined { get; set; }

    /// <summary>The export rules recorded as covering the object, with when each was first recorded (UTC).</summary>
    public List<ExportRuleCoverageEntry> Coverage { get; set; } = [];

    /// <summary>The change type of a Pending Export queued for the object; null when none is queued.</summary>
    public PendingExportChangeType? QueuedChangeType { get; set; }
}

/// <summary>
/// A rule recorded as covering a Connected System Object.
/// </summary>
/// <param name="SyncRuleId">The covering export Synchronisation Rule.</param>
/// <param name="Recorded">When the coverage was first recorded (UTC).</param>
public record ExportRuleCoverageEntry(int SyncRuleId, DateTime Recorded);
