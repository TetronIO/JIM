// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Staging;

namespace JIM.Models.Logic;

/// <summary>
/// The import join's one-to-one check (#3325): joins are one object per Metaverse Object per Connected System, so a join
/// to a Metaverse Object that already has an object from the system is refused, unless that object is still waiting to be
/// provisioned and its Create was never accepted (#3318), when the joining object takes its place.
/// </summary>
/// <param name="Refused">Whether the join is refused, which the synchronisation records as CouldNotJoinDueToExistingJoin.</param>
/// <param name="ReplacedPendingProvisioning">The object waiting to be provisioned the join takes the place of; null when
/// there is none.</param>
public sealed record ExistingJoinDecision(bool Refused, ConnectedSystemObject? ReplacedPendingProvisioning)
{
    /// <summary>The Metaverse Object has no object from the system: nothing stands in the join's way.</summary>
    public static readonly ExistingJoinDecision None = new(false, null);

    /// <summary>Another object from the system is joined to the Metaverse Object, and the join is refused.</summary>
    public static readonly ExistingJoinDecision RefusedByExistingJoin = new(true, null);
}
