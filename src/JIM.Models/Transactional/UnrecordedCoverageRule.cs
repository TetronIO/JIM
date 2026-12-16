// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Transactional;

/// <summary>
/// An export Synchronisation Rule whose coverage JIM has not finished recording (#3170), met by a scope exit or a Metaverse
/// Object deletion for an account no export rule manages. Such a rule deprovisions nothing; the run warns once per rule.
/// </summary>
/// <param name="SyncRuleId">The rule's id.</param>
/// <param name="SyncRuleName">The rule's name, snapshotted for the run's warning.</param>
public sealed record UnrecordedCoverageRule(int SyncRuleId, string SyncRuleName);
