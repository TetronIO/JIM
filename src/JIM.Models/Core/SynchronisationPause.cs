// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;

namespace JIM.Models.Core;

/// <summary>
/// The row that exists only while synchronisation is paused (#1619). Synchronisation being on is the absence of the
/// row: pausing inserts it, resuming deletes it, and the history lives in Activities. The table holds at most one row
/// (the key is fixed and a check constraint enforces it), so two concurrent pauses cannot both succeed.
/// </summary>
public class SynchronisationPause
{
    /// <summary>
    /// The only key the row may have.
    /// </summary>
    public const int SingletonId = 1;

    /// <summary>
    /// The longest reason an administrator may give for pausing.
    /// </summary>
    public const int ReasonMaxLength = 500;

    /// <summary>
    /// Always <see cref="SingletonId"/>.
    /// </summary>
    public int Id { get; set; } = SingletonId;

    /// <summary>
    /// When synchronisation was paused (UTC).
    /// </summary>
    public DateTime PausedAt { get; set; }

    /// <summary>
    /// The type of security principal that paused synchronisation, as Activities record it.
    /// </summary>
    public ActivityInitiatorType PausedByType { get; set; } = ActivityInitiatorType.NotSet;

    /// <summary>
    /// The id of the security principal that paused synchronisation, where it has one.
    /// </summary>
    public Guid? PausedById { get; set; }

    /// <summary>
    /// The name of the security principal that paused synchronisation, kept so it survives the principal's deletion.
    /// </summary>
    public string? PausedByName { get; set; }

    /// <summary>
    /// Why synchronisation was paused; required, at most <see cref="ReasonMaxLength"/> characters.
    /// </summary>
    public string Reason { get; set; } = null!;

    /// <summary>
    /// How long the pause may last before the portal escalates it. Null means never warn.
    /// </summary>
    public TimeSpan? WarnAfter { get; set; }

    /// <summary>
    /// The id of the Activity recording the pause. A plain id, with no foreign key and no navigation: Activities can
    /// be removed by history retention, and that must never touch this row.
    /// </summary>
    public Guid? PauseActivityId { get; set; }

    /// <summary>
    /// How many Schedule runs were skipped because of the pause.
    /// </summary>
    public int SkippedScheduleRuns { get; set; }

    /// <summary>
    /// How many runs administrators started while paused, by saying to run while paused.
    /// </summary>
    public int RunsStartedByAdministrators { get; set; }
}
