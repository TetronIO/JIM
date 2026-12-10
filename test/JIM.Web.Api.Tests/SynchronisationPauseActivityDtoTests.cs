// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using JIM.Models.Activities;
using JIM.Models.Scheduling;
using JIM.Web.Models.Api;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// What the REST API shows of Pause Synchronisation (#1619) on Activities and Schedule Executions: which runs were started
/// while paused, the refused-run counters, and a Schedule Execution skipped because of the pause.
/// </summary>
[TestFixture]
public class SynchronisationPauseActivityDtoTests
{
    [Test]
    public void ActivityHeader_FromEntity_CarriesTheStartedWhilePausedFields()
    {
        var pauseActivityId = Guid.NewGuid();
        var activity = new Activity
        {
            Id = Guid.NewGuid(),
            StartedWhilePausedBy = "Grace Hopper",
            StartedWhilePausedReason = "Matching rules change",
            StartedWhilePausedActivityId = pauseActivityId
        };

        var dto = ActivityHeader.FromEntity(activity);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.StartedWhilePausedBy, Is.EqualTo("Grace Hopper"));
            Assert.That(dto.StartedWhilePausedReason, Is.EqualTo("Matching rules change"));
            Assert.That(dto.StartedWhilePausedActivityId, Is.EqualTo(pauseActivityId));
        }
    }

    [Test]
    public void ActivityDetail_FromEntity_CarriesTheStartedWhilePausedFields()
    {
        var pauseActivityId = Guid.NewGuid();
        var activity = new Activity
        {
            Id = Guid.NewGuid(),
            StartedWhilePausedBy = "Grace Hopper",
            StartedWhilePausedReason = "Matching rules change",
            StartedWhilePausedActivityId = pauseActivityId
        };

        var dto = ActivityDetailDto.FromEntity(activity);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.StartedWhilePausedBy, Is.EqualTo("Grace Hopper"));
            Assert.That(dto.StartedWhilePausedReason, Is.EqualTo("Matching rules change"));
            Assert.That(dto.StartedWhilePausedActivityId, Is.EqualTo(pauseActivityId));
        }
    }

    [Test]
    public void ActivityDtos_RunStartedWhileSynchronisationWasOn_LeaveTheFieldsEmpty()
    {
        var activity = new Activity { Id = Guid.NewGuid() };

        var header = ActivityHeader.FromEntity(activity);
        var detail = ActivityDetailDto.FromEntity(activity);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(header.StartedWhilePausedBy, Is.Null);
            Assert.That(header.StartedWhilePausedReason, Is.Null);
            Assert.That(header.StartedWhilePausedActivityId, Is.Null);
            Assert.That(detail.StartedWhilePausedBy, Is.Null);
            Assert.That(detail.StartedWhilePausedReason, Is.Null);
            Assert.That(detail.StartedWhilePausedActivityId, Is.Null);
        }
    }

    [Test]
    public void ActivityDtos_RefusedRunSummary_CarriesTheRefusalCounts()
    {
        var firstSeen = new DateTime(2026, 12, 9, 14, 5, 0, DateTimeKind.Utc);
        var lastSeen = firstSeen.AddMinutes(40);
        var pausedAt = firstSeen.AddMinutes(-3);
        var activity = new Activity
        {
            Id = Guid.NewGuid(),
            TargetType = ActivityTargetType.Synchronisation,
            TargetOperationType = ActivityTargetOperationType.RefuseRun,
            AttemptCount = 7,
            FirstSeen = firstSeen,
            LastSeen = lastSeen,
            AggregationWindowStart = pausedAt
        };

        var header = ActivityHeader.FromEntity(activity);
        var detail = ActivityDetailDto.FromEntity(activity);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(header.TargetType, Is.EqualTo(ActivityTargetType.Synchronisation));
            Assert.That(header.TargetOperationType, Is.EqualTo(ActivityTargetOperationType.RefuseRun));
            Assert.That(header.AttemptCount, Is.EqualTo(7));
            Assert.That(header.FirstSeen, Is.EqualTo(firstSeen));
            Assert.That(header.LastSeen, Is.EqualTo(lastSeen));
            Assert.That(detail.AttemptCount, Is.EqualTo(7));
            Assert.That(detail.FirstSeen, Is.EqualTo(firstSeen));
            Assert.That(detail.LastSeen, Is.EqualTo(lastSeen));
            Assert.That(detail.AggregationWindowStart, Is.EqualTo(pausedAt));
        }
    }

    [Test]
    public void ScheduleExecutionDto_SkippedExecution_CarriesTheStatusAndTheReason()
    {
        var execution = new ScheduleExecution
        {
            Id = Guid.NewGuid(),
            ScheduleId = Guid.NewGuid(),
            ScheduleName = "Hourly HR Import",
            Status = ScheduleExecutionStatus.Skipped,
            ErrorMessage = "Synchronisation is paused by Grace Hopper since 09 Dec 2026 14:02: Matching rules change"
        };

        var dto = ScheduleExecutionDto.FromEntity(execution);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.Status, Is.EqualTo(ScheduleExecutionStatus.Skipped));
            Assert.That(dto.ErrorMessage, Does.Contain("Matching rules change"));
        }
    }
}
