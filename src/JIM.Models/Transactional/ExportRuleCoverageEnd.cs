// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Transactional;

/// <summary>
/// An export rule's coverage of an account that has ended (#3170): the rule no longer has a say over the account, either
/// because another rule keeps it, or because the rule's deprovisioning of it is settled. Recorded on the evaluation's working
/// set, which is how the run's page flush deletes the coverage row.
/// </summary>
/// <param name="ConnectedSystemObjectId">The account whose coverage ended.</param>
/// <param name="SyncRuleId">The export Synchronisation Rule whose coverage ended, or null when every rule's coverage of the account ended.</param>
public sealed record ExportRuleCoverageEnd(Guid ConnectedSystemObjectId, int? SyncRuleId);
