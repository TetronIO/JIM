// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Scheduling.DTOs;

namespace JIM.Web.Models.Api;

/// <summary>
/// Whether synchronisation is on or paused, and what an administrator needs to know before acting on it.
/// </summary>
public class SynchronisationStateDto
{
    /// <summary>
    /// True while synchronisation is paused. While it is, JIM starts no synchronisation work on its own: due Schedules are
    /// recorded as skipped, and a Run Profile or Schedule requested through the REST API or PowerShell is refused unless the
    /// request says to run while paused.
    /// </summary>
    public bool IsPaused { get; set; }

    /// <summary>
    /// The pause in force; null when synchronisation is on.
    /// </summary>
    public SynchronisationPauseDto? Pause { get; set; }

    /// <summary>
    /// How many synchronisation Worker Tasks exist in any status. Zero means nothing is running, which is when it is safe to
    /// change what synchronisation reads.
    /// </summary>
    public int RunsUnderWay { get; set; }

    /// <summary>
    /// The enabled Schedule that will next add its steps to the queue; empty when there is none.
    /// </summary>
    public NextDueScheduleDto? NextDueSchedule { get; set; }

    /// <summary>
    /// Creates the DTO from the state the application layer reports.
    /// </summary>
    public static SynchronisationStateDto FromState(SynchronisationState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new SynchronisationStateDto
        {
            IsPaused = state.IsPaused,
            Pause = state.Pause == null ? null : SynchronisationPauseDto.FromEntity(state.Pause, state.WarningThresholdPassed),
            RunsUnderWay = state.RunsUnderWay,
            NextDueSchedule = state.NextDueSchedule == null ? null : NextDueScheduleDto.FromModel(state.NextDueSchedule)
        };
    }
}

/// <summary>
/// The pause in force: who paused synchronisation, when, why, and what it has held back so far.
/// </summary>
public class SynchronisationPauseDto
{
    /// <summary>
    /// When synchronisation was paused (UTC).
    /// </summary>
    public DateTime PausedAt { get; set; }

    /// <summary>
    /// The type of security principal that paused synchronisation.
    /// </summary>
    public ActivityInitiatorType PausedByType { get; set; }

    /// <summary>
    /// The id of the security principal that paused synchronisation, where it has one.
    /// </summary>
    public Guid? PausedById { get; set; }

    /// <summary>
    /// The name of the security principal that paused synchronisation, kept so it survives the principal's deletion.
    /// </summary>
    public string? PausedByName { get; set; }

    /// <summary>
    /// Why synchronisation was paused, as the administrator gave it.
    /// </summary>
    public string Reason { get; set; } = null!;

    /// <summary>
    /// How long the pause may last before the portal escalates it, as <c>[d.]hh:mm:ss</c>; empty means never warn.
    /// </summary>
    public TimeSpan? WarnAfter { get; set; }

    /// <summary>
    /// True when the pause carries a warning threshold and has lasted longer than it.
    /// </summary>
    public bool WarningThresholdPassed { get; set; }

    /// <summary>
    /// The id of the Activity that recorded the pause. Read it with <c>GET /api/v1/activities/{id}</c>; history retention may
    /// have removed it.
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

    /// <summary>
    /// Creates the DTO from a pause.
    /// </summary>
    public static SynchronisationPauseDto FromEntity(SynchronisationPause pause, bool warningThresholdPassed)
    {
        ArgumentNullException.ThrowIfNull(pause);

        return new SynchronisationPauseDto
        {
            PausedAt = DateTime.SpecifyKind(pause.PausedAt, DateTimeKind.Utc),
            PausedByType = pause.PausedByType,
            PausedById = pause.PausedById,
            PausedByName = pause.PausedByName,
            Reason = pause.Reason,
            WarnAfter = pause.WarnAfter,
            WarningThresholdPassed = warningThresholdPassed,
            PauseActivityId = pause.PauseActivityId,
            SkippedScheduleRuns = pause.SkippedScheduleRuns,
            RunsStartedByAdministrators = pause.RunsStartedByAdministrators
        };
    }
}

/// <summary>
/// The enabled Schedule that will next add its steps to the queue.
/// </summary>
public class NextDueScheduleDto
{
    /// <summary>
    /// The unique identifier of the Schedule.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// The Schedule's name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// When the Schedule is next due to run (UTC).
    /// </summary>
    public DateTime NextRunTime { get; set; }

    /// <summary>
    /// Creates the DTO from the application layer's model.
    /// </summary>
    public static NextDueScheduleDto FromModel(NextDueSchedule model)
    {
        ArgumentNullException.ThrowIfNull(model);

        return new NextDueScheduleDto
        {
            Id = model.Id,
            Name = model.Name,
            NextRunTime = DateTime.SpecifyKind(model.NextRunTime, DateTimeKind.Utc)
        };
    }
}

/// <summary>
/// Request to pause synchronisation.
/// </summary>
public class PauseSynchronisationRequest
{
    /// <summary>
    /// Why synchronisation is being paused. Required, at most 500 characters once trimmed. It is shown to everyone the pause
    /// affects and recorded on the Activity that records the pause.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// Optional: how long the pause may last before the portal escalates it, as <c>[d.]hh:mm:ss</c> (for example
    /// <c>04:00:00</c> or <c>1.00:00:00</c>). Must be longer than zero. Omit it for a pause that never escalates.
    /// </summary>
    public TimeSpan? WarnAfter { get; set; }
}

/// <summary>
/// Request to resume synchronisation.
/// </summary>
public class ResumeSynchronisationRequest
{
    /// <summary>
    /// The longest note a resume may carry.
    /// </summary>
    public const int NoteMaxLength = 500;

    /// <summary>
    /// Optional: a note recorded on the Activity that records the resume, at most 500 characters once trimmed.
    /// </summary>
    public string? Note { get; set; }
}
