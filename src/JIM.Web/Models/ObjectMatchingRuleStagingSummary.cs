// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Web.Models;

/// <summary>
/// What a Connected System's staged Object Matching Rule edits add up to, counted as saving them would count them.
/// </summary>
/// <param name="RulesAdded">Rules that are new.</param>
/// <param name="RulesRemoved">Stored rules the edits take away.</param>
/// <param name="RulesChanged">Stored rules whose definition differs: Metaverse Object Type, target attribute, case sensitivity or sources.</param>
/// <param name="OrderChanged">Whether stored rules that stay now sit in a different order from each other.</param>
public sealed record ObjectMatchingRuleStagingSummary(int RulesAdded, int RulesRemoved, int RulesChanged, bool OrderChanged)
{
    /// <summary>Whether anything differs from what is stored.</summary>
    public bool HasChanges => RulesAdded > 0 || RulesRemoved > 0 || RulesChanged > 0 || OrderChanged;
}
