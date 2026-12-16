// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using JIM.Application;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Scheduling.DTOs;
using JIM.Web;
using JIM.Web.Controllers.Api;
using JIM.Web.Models.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// The Synchronisation State endpoints (#1619): read the state, pause, resume. The application layer's behaviour (one
/// pause row, one Activity per change) is tested in the Worker tests; these tests pin what the REST surface makes of it.
/// </summary>
[TestFixture]
public class SynchronisationStateControllerTests
{
    private static readonly Guid UserId = Guid.Parse("b7d1f4a2-0c63-4f0e-9d55-3a1e8c2b7f10");
    private static readonly Guid ApiKeyId = Guid.Parse("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");

    private Mock<IRepository> _mockRepository = null!;
    private Mock<ITaskingRepository> _mockTaskingRepository = null!;
    private Mock<IActivityRepository> _mockActivityRepository = null!;
    private Mock<ISchedulingRepository> _mockSchedulingRepository = null!;
    private Mock<ILogger<SynchronisationStateController>> _mockLogger = null!;
    private JimApplication _application = null!;
    private SynchronisationStateController _controller = null!;

    private SynchronisationPause? _storedPause;
    private List<Activity> _createdActivities = null!;

    [SetUp]
    public void SetUp()
    {
        _storedPause = null;
        _createdActivities = [];

        _mockRepository = new Mock<IRepository>();
        _mockTaskingRepository = new Mock<ITaskingRepository>();
        _mockActivityRepository = new Mock<IActivityRepository>();
        _mockSchedulingRepository = new Mock<ISchedulingRepository>();
        _mockLogger = new Mock<ILogger<SynchronisationStateController>>();

        _mockRepository.Setup(r => r.Tasking).Returns(_mockTaskingRepository.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepository.Object);
        _mockRepository.Setup(r => r.Scheduling).Returns(_mockSchedulingRepository.Object);

        _mockTaskingRepository.Setup(r => r.GetSynchronisationPauseAsync()).ReturnsAsync(() => _storedPause);
        _mockTaskingRepository.Setup(r => r.TryCreateSynchronisationPauseAsync(It.IsAny<SynchronisationPause>()))
            .ReturnsAsync((SynchronisationPause pause) =>
            {
                _storedPause = pause;
                return true;
            });
        _mockTaskingRepository.Setup(r => r.DeleteSynchronisationPauseAsync()).ReturnsAsync(() =>
        {
            var removed = _storedPause;
            _storedPause = null;
            return removed;
        });
        _mockTaskingRepository.Setup(r => r.GetSynchronisationRunsUnderWayCountAsync()).ReturnsAsync(2);
        _mockSchedulingRepository.Setup(r => r.GetNextDueScheduleAsync()).ReturnsAsync((NextDueSchedule?)null);
        _mockActivityRepository.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _createdActivities.Add(a))
            .Returns(Task.CompletedTask);

        _application = new JimApplication(_mockRepository.Object);
        _controller = new SynchronisationStateController(_mockLogger.Object, _application);
        AuthenticateAsUser();
    }

    [TearDown]
    public void TearDown()
    {
        _application?.Dispose();
    }

    private void AuthenticateAsUser()
    {
        var identity = new ClaimsIdentity(new List<Claim>
        {
            new("sub", "idp-subject"),
            new(Constants.BuiltInClaims.MetaverseObjectId, UserId.ToString()),
            new("name", "Ada Admin")
        }, "Test");
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
    }

    private void AuthenticateAsApiKey()
    {
        var identity = new ClaimsIdentity(new List<Claim>
        {
            new("auth_method", "api_key"),
            new(ClaimTypes.NameIdentifier, ApiKeyId.ToString()),
            new(ClaimTypes.Name, "Deployment Pipeline")
        }, "ApiKey");
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
    }

    private void AuthenticateWithNoIdentity()
    {
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new List<Claim> { new("sub", "x") }, "Test")) }
        };
    }

    private static SynchronisationPause ExistingPause() => new()
    {
        PausedAt = DateTime.UtcNow.AddMinutes(-90),
        PausedByType = ActivityInitiatorType.User,
        PausedById = Guid.NewGuid(),
        PausedByName = "Grace Hopper",
        Reason = "Matching rules change",
        WarnAfter = TimeSpan.FromHours(1),
        PauseActivityId = Guid.NewGuid(),
        SkippedScheduleRuns = 4,
        RunsStartedByAdministrators = 2
    };

    // ---------------------------------------------------------------------------------------------------------------
    // Attributes
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public void Controller_IsAdministratorOnly()
    {
        var authorize = typeof(SynchronisationStateController).GetCustomAttribute<AuthorizeAttribute>();

        Assert.That(authorize, Is.Not.Null);
        Assert.That(authorize!.Roles, Is.EqualTo("Administrator"));
    }

    [Test]
    public void Controller_RouteIsSynchronisationState()
    {
        var route = typeof(SynchronisationStateController).GetCustomAttribute<RouteAttribute>();

        Assert.That(route, Is.Not.Null);
        Assert.That(route!.Template, Is.EqualTo("api/v{version:apiVersion}/synchronisation-state"));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // GET
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task GetAsync_SynchronisationOn_ReturnsNoPauseAndTheRunsUnderWayAsync()
    {
        var next = new NextDueSchedule { Id = Guid.NewGuid(), Name = "Hourly HR Import", NextRunTime = DateTime.UtcNow.AddMinutes(20) };
        _mockSchedulingRepository.Setup(r => r.GetNextDueScheduleAsync()).ReturnsAsync(next);

        var result = await _controller.GetAsync();

        var dto = (result as OkObjectResult)?.Value as SynchronisationStateDto;
        Assert.That(dto, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto!.IsPaused, Is.False);
            Assert.That(dto.Pause, Is.Null);
            Assert.That(dto.RunsUnderWay, Is.EqualTo(2));
            Assert.That(dto.NextDueSchedule, Is.Not.Null);
            Assert.That(dto.NextDueSchedule!.Id, Is.EqualTo(next.Id));
            Assert.That(dto.NextDueSchedule.Name, Is.EqualTo("Hourly HR Import"));
            Assert.That(dto.NextDueSchedule.NextRunTime, Is.EqualTo(next.NextRunTime));
        }
    }

    [Test]
    public async Task GetAsync_NoScheduleDue_LeavesNextDueScheduleEmptyAsync()
    {
        var result = await _controller.GetAsync();

        var dto = (result as OkObjectResult)?.Value as SynchronisationStateDto;
        Assert.That(dto!.NextDueSchedule, Is.Null);
    }

    [Test]
    public async Task GetAsync_Paused_ReturnsThePauseAndItsCountersAsync()
    {
        _storedPause = ExistingPause();

        var result = await _controller.GetAsync();

        var dto = (result as OkObjectResult)?.Value as SynchronisationStateDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.IsPaused, Is.True);
        var pause = dto.Pause;
        Assert.That(pause, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pause!.PausedAt, Is.EqualTo(_storedPause.PausedAt));
            Assert.That(pause.PausedByType, Is.EqualTo(ActivityInitiatorType.User));
            Assert.That(pause.PausedById, Is.EqualTo(_storedPause.PausedById));
            Assert.That(pause.PausedByName, Is.EqualTo("Grace Hopper"));
            Assert.That(pause.Reason, Is.EqualTo("Matching rules change"));
            Assert.That(pause.WarnAfter, Is.EqualTo(TimeSpan.FromHours(1)));
            Assert.That(pause.WarningThresholdPassed, Is.True, "paused for 90 minutes against a one-hour threshold");
            Assert.That(pause.PauseActivityId, Is.EqualTo(_storedPause.PauseActivityId));
            Assert.That(pause.SkippedScheduleRuns, Is.EqualTo(4));
            Assert.That(pause.RunsStartedByAdministrators, Is.EqualTo(2));
        }
    }

    [Test]
    public void StateDto_SerialisesTheWarningThresholdAsConstantFormatTimeSpan()
    {
        // The wire format of warnAfter matches InitialPasswordTimeToLive: System.Text.Json's constant format, which the
        // PowerShell cmdlet sends with ToString('c').
        var options = new JsonSerializerOptions();
        ApiJsonConfiguration.Configure(options);
        var dto = new SynchronisationStateDto
        {
            IsPaused = true,
            Pause = SynchronisationPauseDto.FromEntity(new SynchronisationPause { Reason = "x", WarnAfter = TimeSpan.FromHours(4) }, false)
        };

        var json = JsonSerializer.Serialize(dto, options);

        using var document = JsonDocument.Parse(json);
        Assert.That(document.RootElement.GetProperty("Pause").GetProperty("WarnAfter").GetString(), Is.EqualTo("04:00:00"));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // POST pause
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task PauseAsync_SynchronisationOn_PausesAndReturnsTheStateAsync()
    {
        var result = await _controller.PauseAsync(new PauseSynchronisationRequest { Reason = "  Reworking attribute precedence  ", WarnAfter = TimeSpan.FromHours(4) });

        var dto = (result as OkObjectResult)?.Value as SynchronisationStateDto;
        Assert.That(dto, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto!.IsPaused, Is.True);
            Assert.That(dto.Pause!.Reason, Is.EqualTo("Reworking attribute precedence"));
            Assert.That(dto.Pause.WarnAfter, Is.EqualTo(TimeSpan.FromHours(4)));
            Assert.That(dto.Pause.PausedByType, Is.EqualTo(ActivityInitiatorType.User));
            Assert.That(dto.Pause.PausedById, Is.EqualTo(UserId));
            Assert.That(dto.Pause.PausedByName, Is.EqualTo("Ada Admin"));
            Assert.That(_storedPause, Is.Not.Null);
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].TargetOperationType, Is.EqualTo(ActivityTargetOperationType.Pause));
        }
    }

    [Test]
    public async Task PauseAsync_ApiKey_AttributesThePauseToTheApiKeyAsync()
    {
        AuthenticateAsApiKey();

        var result = await _controller.PauseAsync(new PauseSynchronisationRequest { Reason = "Pipeline deployment" });

        var dto = (result as OkObjectResult)?.Value as SynchronisationStateDto;
        Assert.That(dto, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto!.Pause!.PausedByType, Is.EqualTo(ActivityInitiatorType.ApiKey));
            Assert.That(dto.Pause.PausedById, Is.EqualTo(ApiKeyId));
            Assert.That(dto.Pause.PausedByName, Is.EqualTo("Deployment Pipeline"));
        }
    }

    [Test]
    public async Task PauseAsync_AlreadyPaused_Returns409NamingWhoAndWhyAndChangesNothingAsync()
    {
        _storedPause = ExistingPause();

        var result = await _controller.PauseAsync(new PauseSynchronisationRequest { Reason = "Second opinion" });

        var conflict = result as ConflictObjectResult;
        Assert.That(conflict, Is.Not.Null);
        var error = conflict!.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Code, Is.EqualTo("SYNCHRONISATION_ALREADY_PAUSED"));
            Assert.That(error.Message, Does.Contain("Grace Hopper"));
            Assert.That(error.Message, Does.Contain("Matching rules change"));
            Assert.That(_storedPause!.Reason, Is.EqualTo("Matching rules change"), "the existing pause is left as it is");
            Assert.That(_createdActivities, Is.Empty);
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public async Task PauseAsync_ReasonMissing_Returns400Async(string? reason)
    {
        var result = await _controller.PauseAsync(new PauseSynchronisationRequest { Reason = reason });

        AssertValidationError(result, "reason");
    }

    [Test]
    public async Task PauseAsync_ReasonTooLong_Returns400Async()
    {
        var result = await _controller.PauseAsync(new PauseSynchronisationRequest { Reason = new string('x', SynchronisationPause.ReasonMaxLength + 1) });

        AssertValidationError(result, "reason");
    }

    [Test]
    public async Task PauseAsync_ReasonAtTheLimit_PausesAsync()
    {
        var result = await _controller.PauseAsync(new PauseSynchronisationRequest { Reason = new string('x', SynchronisationPause.ReasonMaxLength) });

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [TestCase(0)]
    [TestCase(-5)]
    public async Task PauseAsync_WarnAfterNotPositive_Returns400Async(int minutes)
    {
        var result = await _controller.PauseAsync(new PauseSynchronisationRequest { Reason = "ok", WarnAfter = TimeSpan.FromMinutes(minutes) });

        AssertValidationError(result, "warnAfter");
    }

    [Test]
    public async Task PauseAsync_NoBody_Returns400Async()
    {
        var result = await _controller.PauseAsync(null!);

        AssertValidationError(result, "reason");
    }

    [Test]
    public async Task PauseAsync_ValidationFailure_PausesNothingAsync()
    {
        await _controller.PauseAsync(new PauseSynchronisationRequest { Reason = "" });

        Assert.That(_storedPause, Is.Null);
        _mockTaskingRepository.Verify(r => r.TryCreateSynchronisationPauseAsync(It.IsAny<SynchronisationPause>()), Times.Never);
    }

    [Test]
    public async Task PauseAsync_PrincipalNotIdentified_Returns401Async()
    {
        AuthenticateWithNoIdentity();

        var result = await _controller.PauseAsync(new PauseSynchronisationRequest { Reason = "ok" });

        Assert.That(result, Is.InstanceOf<UnauthorizedObjectResult>());
        Assert.That(_storedPause, Is.Null);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // POST resume
    // ---------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ResumeAsync_Paused_ResumesAndReturnsTheStateAsync()
    {
        _storedPause = ExistingPause();

        var result = await _controller.ResumeAsync(new ResumeSynchronisationRequest { Note = "  Done.  " });

        var dto = (result as OkObjectResult)?.Value as SynchronisationStateDto;
        Assert.That(dto, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto!.IsPaused, Is.False);
            Assert.That(dto.Pause, Is.Null);
            Assert.That(_storedPause, Is.Null);
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].TargetOperationType, Is.EqualTo(ActivityTargetOperationType.Resume));
            Assert.That(_createdActivities[0].InitiatedById, Is.EqualTo(UserId));
        }
    }

    [Test]
    public async Task ResumeAsync_NoBody_ResumesAsync()
    {
        _storedPause = ExistingPause();

        var result = await _controller.ResumeAsync(null);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        Assert.That(_storedPause, Is.Null);
    }

    [Test]
    public async Task ResumeAsync_ApiKey_AttributesTheResumeToTheApiKeyAsync()
    {
        _storedPause = ExistingPause();
        AuthenticateAsApiKey();

        await _controller.ResumeAsync(new ResumeSynchronisationRequest());

        Assert.That(_createdActivities, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_createdActivities[0].InitiatedByType, Is.EqualTo(ActivityInitiatorType.ApiKey));
            Assert.That(_createdActivities[0].InitiatedById, Is.EqualTo(ApiKeyId));
        }
    }

    [Test]
    public async Task ResumeAsync_NotPaused_Returns409AndRecordsNothingAsync()
    {
        var result = await _controller.ResumeAsync(new ResumeSynchronisationRequest());

        var conflict = result as ConflictObjectResult;
        Assert.That(conflict, Is.Not.Null);
        var error = conflict!.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Code, Is.EqualTo("SYNCHRONISATION_NOT_PAUSED"));
            Assert.That(error.Message, Is.Not.Empty);
            Assert.That(_createdActivities, Is.Empty);
        }
    }

    [Test]
    public async Task ResumeAsync_NoteTooLong_Returns400AndLeavesThePauseAsync()
    {
        _storedPause = ExistingPause();

        var result = await _controller.ResumeAsync(new ResumeSynchronisationRequest { Note = new string('n', ResumeSynchronisationRequest.NoteMaxLength + 1) });

        AssertValidationError(result, "note");
        Assert.That(_storedPause, Is.Not.Null);
    }

    [Test]
    public async Task ResumeAsync_NoteAtTheLimit_ResumesAsync()
    {
        _storedPause = ExistingPause();

        var result = await _controller.ResumeAsync(new ResumeSynchronisationRequest { Note = new string('n', ResumeSynchronisationRequest.NoteMaxLength) });

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [Test]
    public async Task ResumeAsync_PrincipalNotIdentified_Returns401Async()
    {
        _storedPause = ExistingPause();
        AuthenticateWithNoIdentity();

        var result = await _controller.ResumeAsync(new ResumeSynchronisationRequest());

        Assert.That(result, Is.InstanceOf<UnauthorizedObjectResult>());
        Assert.That(_storedPause, Is.Not.Null);
    }

    private static void AssertValidationError(IActionResult result, string field)
    {
        var bad = result as BadRequestObjectResult;
        Assert.That(bad, Is.Not.Null, "a rejected request must answer 400");
        var error = bad!.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Code, Is.EqualTo("VALIDATION_ERROR"));
            Assert.That(error.ValidationErrors, Is.Not.Null);
            Assert.That(error.ValidationErrors!.Keys, Does.Contain(field));
        }
    }
}
