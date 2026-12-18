// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Core;

/// <summary>
/// Quantifies the Metaverse attribute values a Synchronisation Rule currently contributes (#1537), so a
/// deletion surface can state the impact before the administrator chooses to recall or keep them. Built
/// from count queries only; no value rows are materialised.
/// </summary>
public class ContributedValuesSummary
{
    /// <summary>
    /// Per-attribute breakdown of the rule's contributions, ordered by attribute name.
    /// </summary>
    public List<ContributedValuesAttributeSummary> Attributes { get; set; } = [];

    /// <summary>
    /// What holds the values: Metaverse Objects, for an import rule's contributions; the accounts an export rule covers
    /// (Connected System Objects), for an export rule's (#2826). The attribute and object counts are of that kind.
    /// </summary>
    public ContributedValuesHolder Holder { get; set; } = ContributedValuesHolder.MetaverseObjects;

    /// <summary>
    /// Total contributed value rows across all attributes.
    /// </summary>
    public int TotalValues => Attributes.Sum(a => a.ValueCount);

    /// <summary>
    /// Distinct Metaverse Objects holding at least one of the rule's contributed values. Not the sum of the
    /// per-attribute object counts: an object holding values for several attributes counts once.
    /// </summary>
    public int TotalObjects { get; set; }

    /// <summary>
    /// For an export rule: how many Connected System Objects the rule manages (it provisioned them, or joined them by export
    /// matching), whether or not they hold a value it wrote, as opposed to covering them alongside the rule that manages them
    /// (#3293). Zero for an import rule, and for a mapping.
    /// </summary>
    public int ManagedObjects { get; set; }

    /// <summary>
    /// For an export rule: how many Connected System Objects it manages that deleting it hands to another enabled export rule,
    /// one that provisions the same Object Type and covers them (#3293). The rest of the objects it manages stay joined, managed
    /// by no export rule. Zero for an import rule, and for a mapping.
    /// </summary>
    public int ObjectsToHandOver { get; set; }
}

/// <summary>
/// One attribute's slice of a <see cref="ContributedValuesSummary"/>.
/// </summary>
public class ContributedValuesAttributeSummary
{
    /// <summary>
    /// The Metaverse Attribute's id.
    /// </summary>
    public int AttributeId { get; set; }

    /// <summary>
    /// The Metaverse Attribute's name, for display without a further lookup.
    /// </summary>
    public string AttributeName { get; set; } = null!;

    /// <summary>
    /// How many contributed value rows the rule holds for this attribute (multi-valued attributes can
    /// contribute several per object).
    /// </summary>
    public int ValueCount { get; set; }

    /// <summary>
    /// How many distinct Metaverse Objects hold at least one of those values.
    /// </summary>
    public int ObjectCount { get; set; }
}

/// <summary>
/// What holds the values a <see cref="ContributedValuesSummary"/> counts (#2826).
/// </summary>
public enum ContributedValuesHolder
{
    /// <summary>
    /// Metaverse Objects hold the values an import Synchronisation Rule contributed; the attributes are Metaverse Attributes.
    /// </summary>
    MetaverseObjects = 0,

    /// <summary>
    /// The accounts an export Synchronisation Rule covers hold the values it wrote; the attributes are Connected System attributes.
    /// </summary>
    ConnectedSystemObjects = 1
}
