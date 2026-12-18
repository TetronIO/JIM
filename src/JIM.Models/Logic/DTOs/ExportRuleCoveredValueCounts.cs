// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Logic.DTOs;

/// <summary>
/// How many values of each of an export Synchronisation Rule's attributes the Connected System Objects it covers hold (#2826), and how many
/// of those Connected System Objects hold any: what deleting the rule, or one of its mappings, with Recall would clear.
/// </summary>
public class ExportRuleCoveredValueCounts
{
    /// <summary>
    /// One row per attribute that at least one covered Connected System Object holds a value for.
    /// </summary>
    public List<(int AttributeId, int ValueCount, int AccountCount)> Attributes { get; set; } = [];

    /// <summary>
    /// Distinct covered Connected System Objects holding a value for at least one of the attributes asked about.
    /// </summary>
    public int AccountCount { get; set; }
}
