// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Logic;

/// <summary>
/// What saving one or more <see cref="ObjectMatchingRuleSet"/> changed.
/// </summary>
public class ObjectMatchingRuleSetSaveResult
{
    /// <summary>
    /// The number of rules that were new.
    /// </summary>
    public int RulesAdded { get; init; }

    /// <summary>
    /// The number of stored rules the save removed because the set no longer held them.
    /// </summary>
    public int RulesRemoved { get; init; }

    /// <summary>
    /// The number of existing rules whose definition changed: any field other than the order they are evaluated in.
    /// </summary>
    public int RulesChanged { get; init; }

    /// <summary>
    /// Whether the evaluation order of any existing rule changed.
    /// </summary>
    public bool OrderChanged { get; init; }

    /// <summary>
    /// Whether the save changed anything. A save that changes nothing writes nothing and records no Activity.
    /// </summary>
    public bool HasChanges => RulesAdded > 0 || RulesRemoved > 0 || RulesChanged > 0 || OrderChanged;
}
