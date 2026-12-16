// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Resources;
using JIM.Models.Core;
using JIM.Models.Localisation;

namespace JIM.Application.Localisation;

/// <summary>
/// The messages Pause Synchronisation writes (#1619).
/// </summary>
public static partial class ActivityMessage
{
    /// <summary>The target name of the Activities that pause or resume synchronisation, or refuse a run because it is paused.</summary>
    public static JimMessage SynchronisationTargetName() => Create(nameof(ActivityMessages.SynchronisationTargetName));

    /// <summary>The message of the Activity recorded when synchronisation is paused.</summary>
    public static JimMessage SynchronisationPaused(string reason, TimeSpan? warnAfter) =>
        warnAfter is { } threshold
            ? Create(nameof(ActivityMessages.SynchronisationPausedWithThreshold), reason, Duration(threshold.TotalSeconds))
            : Create(nameof(ActivityMessages.SynchronisationPaused), reason);

    /// <summary>
    /// The message of the Activity recorded when synchronisation is resumed: how long it was paused and the two counters of
    /// the pause that ended, then the note the administrator gave, if any.
    /// </summary>
    public static JimMessage SynchronisationResumed(SynchronisationPause pause, DateTime resumedAt, string? note)
    {
        ArgumentNullException.ThrowIfNull(pause);

        var resumed = Create(nameof(ActivityMessages.SynchronisationResumed),
            Duration(Math.Max(0, (resumedAt - pause.PausedAt).TotalSeconds)),
            Plain(pause.SkippedScheduleRuns),
            Plain(pause.RunsStartedByAdministrators));

        return string.IsNullOrWhiteSpace(note)
            ? resumed
            : Spaced(resumed, Create(nameof(ActivityMessages.Verbatim), note.Trim()));
    }

    /// <summary>
    /// Why a Run Profile or a Schedule was not started: synchronisation is paused, by whom, since when and why. The one
    /// message every refusal uses (the task refusal, the Schedule exception, the refusal Activity's warning and a skipped
    /// Schedule Execution's reason).
    /// </summary>
    public static JimMessage SynchronisationPausedRefusal(SynchronisationPause pause)
    {
        ArgumentNullException.ThrowIfNull(pause);

        return Create(nameof(ActivityMessages.SynchronisationPausedRefusal),
            PausedByName(pause),
            DateTime.SpecifyKind(pause.PausedAt, DateTimeKind.Utc),
            pause.Reason);
    }

    /// <summary>
    /// The name to give for whoever paused synchronisation: the name recorded, or the same placeholder an Activity uses for
    /// an initiator with none.
    /// </summary>
    public static string PausedByName(SynchronisationPause pause)
    {
        ArgumentNullException.ThrowIfNull(pause);
        return string.IsNullOrWhiteSpace(pause.PausedByName) ? "Unknown" : pause.PausedByName;
    }
}
