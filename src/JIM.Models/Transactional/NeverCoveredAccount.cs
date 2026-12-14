// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Transactional;

/// <summary>
/// An account an export Synchronisation Rule was left alone by because it never covered it (#3170): the Metaverse Object left
/// the rule's scope, but no export rule manages the account and the rule holds no coverage record for it, so the rule has no
/// say over what happens to it and deprovisions nothing. Recorded on the evaluation's working set, which is how the run reports
/// how many accounts each rule left alone. Nothing is recorded per object on the Activity.
/// </summary>
/// <param name="ConnectedSystemObjectId">The id of the account that was left alone.</param>
/// <param name="SyncRuleId">The export Synchronisation Rule that never covered it.</param>
/// <param name="SyncRuleName">That rule's name, snapshotted so the run's summary still reads once the rule is renamed or deleted.</param>
public sealed record NeverCoveredAccount(Guid ConnectedSystemObjectId, int SyncRuleId, string SyncRuleName);
