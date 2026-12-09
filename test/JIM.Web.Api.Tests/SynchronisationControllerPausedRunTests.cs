// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using JIM.Application;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Security;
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
/// Pause Synchronisation (#1619) on the two SynchronisationController endpoints that queue work by hand: Run Profile
/// execute takes <c>runWhilePaused</c> and answers 409 with <c>SYNCHRONISATION_PAUSED</c> when refused for the pause; Connected
/// System clear can pause synchronisation and queue itself in one step. The rules are the application layer's; these tests
/// prove the endpoints pass the options through and turn the outcomes into the right responses.
/// </summary>
[TestFixture]
public class SynchronisationControllerPausedRunTests
{
    private const int ConnectedSystemId = 3;
    private const int RunProfileId = 30;

    private Mock<IRepository> _repository = null!;
    private Mock<IConnectedSystemRepository> _connectedSystems = null!;
    private Mock<IActivityRepository> _activities = null!;
    private Mock<IApiKeyRepository> _apiKeys = null!;
    private Mock<ITaskingRepository> _tasking = null!;
    private JimApplication _application = null!;
    private SynchronisationController _controller = null!;
    private ConnectedSystemRunProfile _runProfile = null!;
    private ConnectedSystem _connectedSystem = null!;

    private SynchronisationPause? _storedPause;
    private readonly List<Activity> _createdActivities = [];
    private readonly List<WorkerTask> _createdTasks = [];

    [SetUp]
    public void SetUp()
    {
        _storedPause = null;
        _createdActivities.Clear();
        _createdTasks.Clear();

        _repository = new Mock<IRepository>();
        _connectedSystems = new Mock<IConnectedSystemRepository>();
        _activities = new Mock<IActivityRepository>();
        _apiKeys = new Mock<IApiKeyRepository>();
        _tasking = new Mock<ITaskingRepository>();
        _repository.Setup(r => r.ConnectedSystems).Returns(_connectedSystems.Object);
        _repository.Setup(r => r.Activity).Returns(_activities.Object);
        _repository.Setup(r => r.ApiKeys).Returns(_apiKeys.Object);
        _repository.Setup(r => r.Tasking).Returns(_tasking.Object);

        _connectedSystem = new ConnectedSystem
        {
            Id = ConnectedSystemId,
            Name = "HR",
            Status = ConnectedSystemStatus.Active,
            SettingValues = [],
            ConnectorDefinition = new ConnectorDefinition { Name = "CSV" }
        };
        _runProfile = new ConnectedSystemRunProfile
        {
            Id = RunProfileId, Name = "Full Synchronisation", RunType = ConnectedSystemRunType.FullSynchronisation,
            ConnectedSystemId = ConnectedSystemId, Enabled = true
        };
        _connectedSystems.Setup(r => r.GetConnectedSystemAsync(ConnectedSystemId, false)).ReturnsAsync(_connectedSystem);
        _connectedSystems.Setup(r => r.GetConnectedSystemCoreAsync(ConnectedSystemId, It.IsAny<bool>())).ReturnsAsync(_connectedSystem);
        _connectedSystems.Setup(r => r.GetConnectedSystemRunProfilesAsync(ConnectedSystemId)).ReturnsAsync(() => [_runProfile]);
        _connectedSystems.Setup(r => r.GetConnectedSystemRunProfileEnabledStateAsync(RunProfileId))
            .ReturnsAsync(() => new JIM.Models.Staging.DTOs.ConnectedSystemRunProfileEnabledState(_runProfile.Enabled, _runProfile.DisabledReason, null));

        var activityId = Guid.NewGuid();
        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a =>
            {
                if (a.Id == Guid.Empty)
                    a.Id = activityId;
                _createdActivities.Add(a);
            })
            .Returns(Task.CompletedTask);
        _tasking.Setup(r => r.CreateWorkerTaskAsync(It.IsAny<WorkerTask>()))
            .Callback<WorkerTask>(t => _createdTasks.Add(t))
            .Returns(Task.CompletedTask);
        _tasking.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _storedPause);
        _tasking.Setup(r => r.TryCreateSynchronisationPauseAsync(It.IsAny<SynchronisationPause>()))
            .ReturnsAsync((SynchronisationPause pause) =>
            {
                _storedPause = pause;
                return true;
            });
        _tasking.Setup(r => r.DeleteSynchronisationPauseAsync()).ReturnsAsync(() =>
        {
            var removed = _storedPause;
            _storedPause = null;
            return removed;
        });

        _application = new JimApplication(_repository.Object);
        _controller = new SynchronisationController(new Mock<ILogger<SynchronisationController>>().Object, _application,
            new DynamicExpressoEvaluator(), new Mock<ICredentialProtectionService>().Object);
        AuthenticateWithApiKey();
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

    // ---------------------------------------------------------------------------------------------------------------
    // Run Profile execute
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ExecuteRunProfileAsync_SynchronisationOn_QueuesWithoutTheRunWhilePausedFlagAsync()
    {
        var result = await _controller.ExecuteRunProfileAsync(ConnectedSystemId, RunProfileId);

        Assert.That(result, Is.InstanceOf<AcceptedResult>());
        var task = (SynchronisationWorkerTask)_createdTasks.Single();
        Assert.That(task.RunWhilePaused, Is.False);
    }

    [Test]
    public async Task ExecuteRunProfileAsync_Paused_Returns409WithTheSynchronisationPausedCodeAsync()
    {
        _storedPause = AnExistingPause();

        var result = await _controller.ExecuteRunProfileAsync(ConnectedSystemId, RunProfileId);

        var conflict = result as ConflictObjectResult;
        Assert.That(conflict, Is.Not.Null);
        var error = conflict!.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Code, Is.EqualTo("SYNCHRONISATION_PAUSED"));
            Assert.That(error.Message, Does.Contain("Grace Hopper"));
            Assert.That(error.Message, Does.Contain("Matching rules change"));
            Assert.That(_createdTasks, Is.Empty, "a refused run is not queued");
        }
    }

    [Test]
    public async Task ExecuteRunProfileAsync_PausedWithRunWhilePaused_QueuesTheFlaggedRunAsync()
    {
        _storedPause = AnExistingPause();

        var result = await _controller.ExecuteRunProfileAsync(ConnectedSystemId, RunProfileId, runWhilePaused: true);

        Assert.That(result, Is.InstanceOf<AcceptedResult>());
        var task = (SynchronisationWorkerTask)_createdTasks.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task.RunWhilePaused, Is.True);
            Assert.That(_createdActivities.Single(a => a.TargetType == ActivityTargetType.ConnectedSystemRunProfile).StartedWhilePausedBy, Is.EqualTo("Grace Hopper"));
        }
    }

    [Test]
    public async Task ExecuteRunProfileAsync_PausedButAnotherRefusalApplies_StillAnswers400Async()
    {
        // A disabled Run Profile is refused before the pause is considered, and keeps answering what it always answered.
        _storedPause = AnExistingPause();
        _runProfile.Enabled = false;
        _runProfile.DisabledReason = ConnectedSystemRunProfileDisabledReason.Manual;

        var result = await _controller.ExecuteRunProfileAsync(ConnectedSystemId, RunProfileId);

        var bad = result as BadRequestObjectResult;
        Assert.That(bad, Is.Not.Null);
        Assert.That((bad!.Value as ApiErrorResponse)!.Code, Is.EqualTo("BAD_REQUEST"));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Connected System clear
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ClearConnectorSpaceAsync_WithoutPauseSynchronisation_QueuesAndPausesNothingAsync()
    {
        var result = await _controller.ClearConnectorSpaceAsync(ConnectedSystemId);

        var response = (result as AcceptedResult)?.Value as ConnectorSpaceClearResponse;
        Assert.That(response, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response!.PausedSynchronisation, Is.False);
            Assert.That(_storedPause, Is.Null);
            Assert.That(_createdTasks.OfType<ClearConnectedSystemObjectsWorkerTask>(), Has.Exactly(1).Items);
        }
    }

    [Test]
    public async Task ClearConnectorSpaceAsync_PauseSynchronisation_PausesAndQueuesTheClearAsync()
    {
        var result = await _controller.ClearConnectorSpaceAsync(ConnectedSystemId, pauseSynchronisation: true, pauseReason: "  Clearing before a re-import  ");

        var response = (result as AcceptedResult)?.Value as ConnectorSpaceClearResponse;
        Assert.That(response, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response!.PausedSynchronisation, Is.True);
            Assert.That(_storedPause, Is.Not.Null);
            Assert.That(_storedPause!.Reason, Is.EqualTo("Clearing before a re-import"));
            Assert.That(_storedPause.PausedByType, Is.EqualTo(ActivityInitiatorType.ApiKey));
            Assert.That(_createdTasks.OfType<ClearConnectedSystemObjectsWorkerTask>(), Has.Exactly(1).Items);
            Assert.That(_createdActivities.Select(a => a.TargetOperationType), Does.Contain(ActivityTargetOperationType.Pause));
        }
    }

    [Test]
    public async Task ClearConnectorSpaceAsync_PauseSynchronisationButAlreadyPaused_QueuesTheClearAndLeavesThePauseAsync()
    {
        var existing = AnExistingPause();
        _storedPause = existing;

        var result = await _controller.ClearConnectorSpaceAsync(ConnectedSystemId, pauseSynchronisation: true, pauseReason: "Clearing");

        var response = (result as AcceptedResult)?.Value as ConnectorSpaceClearResponse;
        Assert.That(response, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response!.PausedSynchronisation, Is.False, "this request did not pause it");
            Assert.That(_storedPause, Is.SameAs(existing));
            Assert.That(_createdTasks.OfType<ClearConnectedSystemObjectsWorkerTask>(), Has.Exactly(1).Items);
        }
    }

    [Test]
    public async Task ClearConnectorSpaceAsync_PauseSynchronisationButTaskRefused_PausesNothingAsync()
    {
        _connectedSystem.Status = ConnectedSystemStatus.Deleting;

        var result = await _controller.ClearConnectorSpaceAsync(ConnectedSystemId, pauseSynchronisation: true, pauseReason: "Clearing");

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_storedPause, Is.Null, "a refused clear must not leave synchronisation paused");
            Assert.That(_createdTasks, Is.Empty);
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public async Task ClearConnectorSpaceAsync_PauseSynchronisationWithoutReason_Returns400AndChangesNothingAsync(string? reason)
    {
        var result = await _controller.ClearConnectorSpaceAsync(ConnectedSystemId, pauseSynchronisation: true, pauseReason: reason);

        AssertPauseReasonRejected(result);
    }

    [Test]
    public async Task ClearConnectorSpaceAsync_PauseReasonTooLong_Returns400AndChangesNothingAsync()
    {
        var result = await _controller.ClearConnectorSpaceAsync(ConnectedSystemId, pauseSynchronisation: true,
            pauseReason: new string('x', SynchronisationPause.ReasonMaxLength + 1));

        AssertPauseReasonRejected(result);
    }

    [Test]
    public async Task ClearConnectorSpaceAsync_PauseReasonWithoutPauseSynchronisation_Returns400AndChangesNothingAsync()
    {
        var result = await _controller.ClearConnectorSpaceAsync(ConnectedSystemId, pauseSynchronisation: false, pauseReason: "Clearing");

        AssertPauseReasonRejected(result);
    }

    private void AssertPauseReasonRejected(IActionResult result)
    {
        var bad = result as BadRequestObjectResult;
        Assert.That(bad, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bad!.Value as ApiErrorResponse)!.ValidationErrors!.Keys, Does.Contain("pauseReason"));
            Assert.That(_storedPause, Is.Null);
            Assert.That(_createdTasks, Is.Empty);
        }
    }

    private void AuthenticateWithApiKey()
    {
        var apiKeyId = Guid.NewGuid();
        _apiKeys.Setup(r => r.GetByIdAsync(apiKeyId)).ReturnsAsync(new ApiKey
        {
            Id = apiKeyId,
            Name = "Automation",
            KeyHash = "test-hash",
            KeyPrefix = "test",
            IsEnabled = true,
            Created = DateTime.UtcNow
        });
        var identity = new ClaimsIdentity(new List<Claim>
        {
            new("auth_method", "api_key"),
            new(ClaimTypes.NameIdentifier, apiKeyId.ToString()),
            new(ClaimTypes.Name, "Automation")
        }, "ApiKey");
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
    }
}
