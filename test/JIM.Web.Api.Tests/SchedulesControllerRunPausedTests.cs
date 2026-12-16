// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using JIM.Application;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Scheduling;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Web.Controllers.Api;
using JIM.Web.Models.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// Pause Synchronisation (#1619) on "Run now": the Schedule run endpoint takes <c>runWhilePaused</c>, and answers 409 with
/// <c>SYNCHRONISATION_PAUSED</c> when the Scheduler refuses the start because synchronisation is paused. The refusal itself is
/// tested in <c>SchedulerServerSynchronisationPauseTests</c>.
/// </summary>
[TestFixture]
public class SchedulesControllerRunPausedTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<ISchedulingRepository> _mockScheduling = null!;
    private Mock<ITaskingRepository> _mockTasking = null!;
    private Mock<IActivityRepository> _mockActivities = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystems = null!;
    private Mock<IServiceSettingsRepository> _mockServiceSettings = null!;
    private JimApplication _application = null!;
    private SchedulesController _controller = null!;
    private Schedule _schedule = null!;
    private SynchronisationPause? _storedPause;
    private readonly List<ScheduleExecution> _createdExecutions = [];
    private readonly List<WorkerTask> _createdTasks = [];

    [SetUp]
    public void SetUp()
    {
        _storedPause = null;
        _createdExecutions.Clear();
        _createdTasks.Clear();

        _mockRepository = new Mock<IRepository>();
        _mockScheduling = new Mock<ISchedulingRepository>();
        _mockTasking = new Mock<ITaskingRepository>();
        _mockActivities = new Mock<IActivityRepository>();
        _mockConnectedSystems = new Mock<IConnectedSystemRepository>();
        _mockServiceSettings = new Mock<IServiceSettingsRepository>();
        _mockRepository.Setup(r => r.Scheduling).Returns(_mockScheduling.Object);
        _mockRepository.Setup(r => r.Tasking).Returns(_mockTasking.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivities.Object);
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystems.Object);
        _mockRepository.Setup(r => r.ServiceSettings).Returns(_mockServiceSettings.Object);

        _schedule = new Schedule
        {
            Id = Guid.NewGuid(),
            Name = "Hourly HR Import",
            IsEnabled = true,
            Steps = [new ScheduleStep { Id = Guid.NewGuid(), StepIndex = 0, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 1, RunProfileId = 100 }]
        };
        _mockScheduling.Setup(r => r.GetScheduleWithStepsAsync(_schedule.Id)).ReturnsAsync(_schedule);
        _mockScheduling.Setup(r => r.GetActiveScheduleExecutionsAsync()).ReturnsAsync(new List<ScheduleExecution>());
        _mockScheduling.Setup(r => r.CreateScheduleExecutionAsync(It.IsAny<ScheduleExecution>()))
            .Callback<ScheduleExecution>(e => _createdExecutions.Add(e))
            .Returns(Task.CompletedTask);
        _mockScheduling.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>())).Returns(Task.CompletedTask);
        _mockScheduling.EmulateConditionalTransitions();

        _mockTasking.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _storedPause);
        _mockTasking.Setup(r => r.CreateWorkerTaskAsync(It.IsAny<WorkerTask>()))
            .Callback<WorkerTask>(t => _createdTasks.Add(t))
            .Returns(Task.CompletedTask);
        _mockActivities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);

        var connectedSystem = new ConnectedSystem
        {
            Id = 1,
            Name = "HR",
            ConnectorDefinition = new ConnectorDefinition { Id = 1, Name = "Test Connector", SupportsPartitions = false },
            Status = ConnectedSystemStatus.Active,
            RunProfiles = [new ConnectedSystemRunProfile { Id = 100, Name = "Full Import", RunType = ConnectedSystemRunType.FullImport, Enabled = true }]
        };
        _mockConnectedSystems.Setup(r => r.GetConnectedSystemAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync(connectedSystem);
        _mockConnectedSystems.Setup(r => r.GetConnectedSystemCoreAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync(connectedSystem);
        _mockConnectedSystems.Setup(r => r.GetConnectedSystemRunProfilesAsync(It.IsAny<int>())).ReturnsAsync(connectedSystem.RunProfiles.ToList());
        _mockConnectedSystems.Setup(r => r.GetConnectedSystemRunProfileEnabledStateAsync(100))
            .ReturnsAsync(new JIM.Models.Staging.DTOs.ConnectedSystemRunProfileEnabledState(true, null, null));

        _application = new JimApplication(_mockRepository.Object);
        _controller = new SchedulesController(new Mock<ILogger<SchedulesController>>().Object, _application);
        var identity = new ClaimsIdentity(new List<Claim>
        {
            new("sub", Guid.NewGuid().ToString()),
            new(Constants.BuiltInClaims.MetaverseObjectId, Guid.NewGuid().ToString()),
            new("name", "Ada Admin")
        }, "Test");
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
    }

    [TearDown]
    public void TearDown() => _application?.Dispose();

    private static SynchronisationPause AnExistingPause() => new()
    {
        PausedAt = DateTime.UtcNow.AddMinutes(-30),
        PausedByType = ActivityInitiatorType.User,
        PausedById = Guid.NewGuid(),
        PausedByName = "Grace Hopper",
        Reason = "Matching rules change",
        PauseActivityId = Guid.NewGuid()
    };

    [Test]
    public async Task RunAsync_SynchronisationOn_StartsTheScheduleAsync()
    {
        var result = await _controller.RunAsync(_schedule.Id);

        Assert.That(result, Is.InstanceOf<AcceptedResult>());
        Assert.That(_createdExecutions, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RunAsync_Paused_Returns409WithTheSynchronisationPausedCodeAndStartsNothingAsync()
    {
        _storedPause = AnExistingPause();

        var result = await _controller.RunAsync(_schedule.Id);

        var conflict = result as ConflictObjectResult;
        Assert.That(conflict, Is.Not.Null);
        var error = conflict!.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Code, Is.EqualTo("SYNCHRONISATION_PAUSED"));
            Assert.That(error.Message, Does.Contain("Grace Hopper"));
            Assert.That(error.Message, Does.Contain("Matching rules change"));
            Assert.That(_createdExecutions, Is.Empty);
            Assert.That(_createdTasks, Is.Empty);
        }
    }

    [Test]
    public async Task RunAsync_PausedWithRunWhilePaused_StartsTheScheduleAsync()
    {
        _storedPause = AnExistingPause();

        var result = await _controller.RunAsync(_schedule.Id, runWhilePaused: true);

        Assert.That(result, Is.InstanceOf<AcceptedResult>());
        Assert.That(_createdExecutions, Has.Count.EqualTo(1));
    }
}
