// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Logic.DTOs;
using JIM.Models.Staging.DTOs;

namespace JIM.Web.Models.Api;

/// <summary>
/// Returned with 200 OK when an Attribute Flow mapping was deleted: what the deletion affected, so a caller can
/// report it without a second request.
/// </summary>
public class SyncRuleMappingDeletionResponse
{
    /// <summary>
    /// How many values the mapping had contributed at decision time: Metaverse attribute values for an import mapping,
    /// and for an export mapping the values of its attribute on the Connected System Objects the rule covers alongside other rules.
    /// </summary>
    public int AffectedValueCount { get; set; }

    /// <summary>
    /// How many distinct Metaverse Objects (import mapping) or Connected System Objects (export mapping) held at least one of those values
    /// at decision time.
    /// </summary>
    public int AffectedObjectCount { get; set; }

    /// <summary>
    /// True when <c>keepContributedValues</c> was chosen and values were present, so they were kept with no
    /// Synchronisation Rule provenance; false when they are left to be recalled at the next synchronisation of
    /// the contributing system, Delta or Full, or there was nothing to keep.
    /// </summary>
    public bool ContributedValuesKept { get; set; }

    /// <summary>
    /// The Activity clearing an export mapping's values from the Connected System Objects its rule covers, when the default recall applied
    /// and covered Connected System Objects held them; null otherwise, including for every import mapping, whose values are recalled at
    /// the next synchronisation instead.
    /// </summary>
    public Guid? RecallActivityId { get; set; }

    /// <summary>
    /// The Metaverse-Derived Attribute Flows the deletion left with a missing input, because an attribute they read,
    /// directly or through other derived attributes, lost its last enabled contributor. The deletion went ahead
    /// regardless; each flow's Missing Input Behaviour now decides what it contributes. Always present.
    /// </summary>
    public List<DependentDerivedFlow> DependentDerivedFlows { get; set; } = new();

    /// <summary>
    /// The Connected System Object Types the deletion recorded as awaiting synchronisation. For each, the Connected System's
    /// next synchronisation, Delta or Full, processes every object of the type, not only the changed ones; the entry gives
    /// how many objects that is and about how long it takes at the speed of the Connected System's last Full
    /// Synchronisation (empty when it has never completed one). Always present; empty when the deletion recorded nothing,
    /// as for an export mapping.
    /// </summary>
    public List<AwaitingSynchronisationEstimate> AwaitingSynchronisation { get; set; } = new();
}
