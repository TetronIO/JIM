// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Preview;

/// <summary>
/// A proposal to delete a Synchronisation Rule, as the deletion preview adapter receives it. The rule travels as the
/// preview's target; the one thing the proposal carries is the option, because Recall and Keep delete the same rule but do
/// different things, so the option is part of what was previewed.
/// </summary>
/// <param name="KeepContributedValues">
/// True to delete the rule and keep the values it contributed (an import rule's Metaverse values, or an export rule's values
/// on the accounts it wrote); false, the default everywhere, to recall them first.
/// </param>
public sealed record SyncRuleDeletionProposal(bool KeepContributedValues = false);
