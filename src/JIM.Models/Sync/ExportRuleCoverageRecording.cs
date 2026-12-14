// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Sync;

/// <summary>
/// What finishing the export rule coverage baseline did (#3170): how many export rules it recorded the existing coverage of,
/// and how many accounts it looked at to do so. Both are zero when no rule was waiting.
/// </summary>
/// <param name="RulesRecorded">Export rules marked as having their existing coverage recorded.</param>
/// <param name="AccountsLookedAt">Accounts examined while recording, summed over every rule.</param>
public readonly record struct ExportRuleCoverageRecording(int RulesRecorded, int AccountsLookedAt)
{
    /// <summary>
    /// True when nothing was waiting, so nothing was recorded.
    /// </summary>
    public bool NothingRecorded => RulesRecorded == 0 && AccountsLookedAt == 0;
}
