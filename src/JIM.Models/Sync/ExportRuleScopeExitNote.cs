// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;

namespace JIM.Models.Sync;

/// <summary>
/// A preview's explanation of why an export Synchronisation Rule does nothing to a joined account when the Metaverse Object
/// leaves its scope (#3170). The run records no execution item for it, so it is explained to the reader rather than shown as
/// an outcome.
/// </summary>
public class ExportRuleScopeExitNote
{
    /// <summary>Why the rule does nothing.</summary>
    public required ExportRuleScopeExitNoteKind Kind { get; init; }

    /// <summary>The export Synchronisation Rule.</summary>
    public required int SyncRuleId { get; init; }

    /// <summary>The rule's name.</summary>
    public required string SyncRuleName { get; init; }

    /// <summary>The rule's target Connected System.</summary>
    public required int ConnectedSystemId { get; init; }

    /// <summary>The Metaverse Object that left the rule's scope.</summary>
    public required Guid MetaverseObjectId { get; init; }

    /// <summary>The account the rule leaves alone.</summary>
    public required Guid ConnectedSystemObjectId { get; init; }

    /// <summary>What the rule's Deprovisioning Action would have done had it applied.</summary>
    public required OutboundDeprovisionAction DeprovisionAction { get; init; }
}
