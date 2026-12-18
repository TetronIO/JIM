// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Logic.DTOs;

/// <summary>
/// The outcome of an Attribute Flow mapping deletion (#1537): the scale of the mapping's contributed values
/// at decision time and whether they were kept, so callers (REST responses, PowerShell output, portal
/// messages) can describe what happened without a second query. Mapping deletion never queues work: the
/// default recall is the shipped deferred mechanism (the next synchronisation of the contributing
/// system, Delta or Full), and keep severs the values' provenance synchronously before the row is deleted.
/// </summary>
public class SyncRuleMappingDeletionResult
{
    /// <summary>
    /// How many Metaverse attribute values the mapping's (Synchronisation Rule, target attribute) pair had
    /// contributed at decision time. Zero for export mappings and mappings with no target Metaverse attribute,
    /// which have nothing to recall or keep.
    /// </summary>
    public int AffectedValueCount { get; set; }

    /// <summary>
    /// How many distinct Metaverse Objects held at least one of those values at decision time.
    /// </summary>
    public int AffectedObjectCount { get; set; }

    /// <summary>
    /// True when keep was chosen and values were present, so their Synchronisation Rule provenance was severed
    /// before the row deletion; false when the default (recall) applied or there was nothing to keep.
    /// </summary>
    public bool ContributedValuesKept { get; set; }

    /// <summary>
    /// The Activity recalling what a removed export mapping wrote to the Connected System Objects its rule covers (#2826), when Recall was
    /// chosen and covered Connected System Objects hold its values; null otherwise.
    /// </summary>
    public Guid? RecallActivityId { get; set; }

    /// <summary>
    /// The Metaverse-Derived Attribute Flows (#1750, FR 3) the deletion left with a missing input, because an attribute
    /// they read, directly or through other derived attributes, lost its last enabled contributor. Reported, never
    /// blocking.
    /// </summary>
    public List<DependentDerivedFlow> DependentDerivedFlows { get; set; } = new();
}
