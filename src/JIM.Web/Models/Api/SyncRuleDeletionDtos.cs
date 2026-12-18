// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Logic.DTOs;

namespace JIM.Web.Models.Api;

/// <summary>
/// A Synchronisation Rule deletion that recalls the values the rule contributed first. The rule is disabled at once
/// and deleted when the recall finishes.
/// </summary>
public class SyncRuleDeletionQueuedResponse
{
    /// <summary>
    /// The ID of the deletion's Activity: the Synchronisation Rule's Delete, attributed to whoever deleted it. It records the
    /// recall of the rule's values as the worker does it, and the deletion of the rule as its last step.
    /// </summary>
    public Guid ActivityId { get; set; }

    /// <summary>
    /// Deprecated: the same as <c>activityId</c>; it will be removed in JIM 2.0. Use <c>activityId</c>.
    /// </summary>
    public Guid RecallActivityId { get; set; }

    /// <summary>
    /// How many values the Synchronisation Rule contributed when the deletion was asked for: Metaverse attribute values
    /// for an import rule, and for an export rule the values it wrote to the Connected System Objects it covers or manages.
    /// </summary>
    public int AffectedValueCount { get; set; }

    /// <summary>
    /// How many Metaverse Objects (import rule) or Connected System Objects (export rule) held at least one of those values.
    /// </summary>
    public int AffectedObjectCount { get; set; }

    /// <summary>
    /// The Metaverse-Derived Attribute Flows on other Synchronisation Rules that the deletion leaves with a missing
    /// input, because an attribute they read lost its last enabled contributor. The rule is disabled at once, so they
    /// are affected from now. The deletion goes ahead regardless. Always present.
    /// </summary>
    public List<DependentDerivedFlow> DependentDerivedFlows { get; set; } = new();

    /// <summary>
    /// What the caller should be told that did not stop the deletion, for example that the preview it cited was out of
    /// date by the time the deletion was made. Empty when there is nothing to say. Always present.
    /// </summary>
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// The Metaverse attribute values a Synchronisation Rule (or one of its Attribute Flow mappings) currently
/// contributes (#1537): per-attribute value and object counts plus totals, so callers can state the impact of
/// a deletion before choosing to recall or keep the values. Built from count queries only.
/// </summary>
public class ContributedValuesSummaryDto
{
    /// <summary>
    /// Per-attribute breakdown of the contributions, ordered by attribute name. Empty when nothing is contributed.
    /// </summary>
    public List<ContributedValuesAttributeSummaryDto> Attributes { get; set; } = [];

    /// <summary>
    /// What holds the values: <c>MetaverseObjects</c> for an import rule or mapping, whose attributes are Metaverse
    /// Attributes; <c>ConnectedSystemObjects</c> for an export rule or mapping, whose attributes are Connected System
    /// attributes on the Connected System Objects the rule covers or manages. The object counts are of that kind.
    /// </summary>
    public ContributedValuesHolder Holder { get; set; }

    /// <summary>
    /// Total contributed value rows across all attributes.
    /// </summary>
    public int TotalValues { get; set; }

    /// <summary>
    /// Distinct Metaverse Objects (or Connected System Objects, for an export rule) holding at least one contributed value. Not the sum of
    /// the per-attribute object counts: an object holding values for several attributes counts once.
    /// </summary>
    public int TotalObjects { get; set; }

    /// <summary>
    /// For an export rule's whole-rule summary: how many Connected System Objects the rule manages, that is, the ones it
    /// provisioned or joined by export matching. They are counted in <c>TotalObjects</c> too. Zero for an import rule, for a
    /// single Attribute Flow mapping, and for an export rule that manages no objects.
    /// </summary>
    public int ManagedObjects { get; set; }

    /// <summary>
    /// For an export rule's whole-rule summary: how many of the <c>ManagedObjects</c> another enabled export rule would take
    /// over if this rule were deleted, because it provisions the same Object Type and covers the object (the lowest rule id
    /// wins if several do). The rest stay joined, managed by no export rule, and are never deprovisioned. Zero wherever
    /// <c>ManagedObjects</c> is zero.
    /// </summary>
    public int ObjectsToHandOver { get; set; }

    public static ContributedValuesSummaryDto FromModel(ContributedValuesSummary model)
    {
        return new ContributedValuesSummaryDto
        {
            Attributes = model.Attributes.Select(ContributedValuesAttributeSummaryDto.FromModel).ToList(),
            Holder = model.Holder,
            TotalValues = model.TotalValues,
            TotalObjects = model.TotalObjects,
            ManagedObjects = model.ManagedObjects,
            ObjectsToHandOver = model.ObjectsToHandOver
        };
    }
}

/// <summary>
/// One attribute's slice of a <see cref="ContributedValuesSummaryDto"/>.
/// </summary>
public class ContributedValuesAttributeSummaryDto
{
    /// <summary>
    /// The attribute's id: a Metaverse Attribute's, or a Connected System attribute's when the summary's holder is
    /// <c>ConnectedSystemObjects</c>.
    /// </summary>
    public int AttributeId { get; set; }

    /// <summary>
    /// The attribute's name, for display without a further lookup.
    /// </summary>
    public string AttributeName { get; set; } = null!;

    /// <summary>
    /// How many contributed value rows exist for this attribute (multi-valued attributes can contribute
    /// several per object).
    /// </summary>
    public int ValueCount { get; set; }

    /// <summary>
    /// How many distinct Metaverse Objects (or Connected System Objects) hold at least one of those values.
    /// </summary>
    public int ObjectCount { get; set; }

    public static ContributedValuesAttributeSummaryDto FromModel(ContributedValuesAttributeSummary model)
    {
        return new ContributedValuesAttributeSummaryDto
        {
            AttributeId = model.AttributeId,
            AttributeName = model.AttributeName,
            ValueCount = model.ValueCount,
            ObjectCount = model.ObjectCount
        };
    }
}
