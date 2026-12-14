// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Logic;

namespace JIM.Models.Sync;

/// <summary>
/// Whether an export Synchronisation Rule's deprovisioning may break a join an import rule made (#3170), as
/// <c>SyncEngine.DecideExportJoinBreak</c> decides it.
/// </summary>
/// <param name="Outcome">Break the join, keep it because an import rule still has the account in scope, or keep it because
/// that could not be decided.</param>
/// <param name="HoldingImportRule">The import rule that holds the join when <paramref name="Outcome"/> is
/// <see cref="ExportJoinBreakOutcome.KeptByImportRule"/>; otherwise null.</param>
public sealed record ExportJoinBreakDecision(ExportJoinBreakOutcome Outcome, SyncRule? HoldingImportRule = null);
