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
using JIM.Models.Scheduling.DTOs;
using JIM.Models.Security;
using JIM.Models.Utility;
using JIM.Web.Controllers.Api;
using JIM.Web.Middleware.Api;
using JIM.Web.Models.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

[TestFixture]
public class SchedulesControllerTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<ISchedulingRepository> _mockSchedulingRepository = null!;
    private Mock<IActivityRepository> _mockActivityRepository = null!;
    private Mock<IApiKeyRepository> _mockApiKeyRepository = null!;
    private Mock<ILogger<SchedulesController>> _mockLogger = null!;
    private JimApplication _application = null!;
    private SchedulesController _controller = null!;

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockSchedulingRepository = new Mock<ISchedulingRepository>();
        _mockActivityRepository = new Mock<IActivityRepository>();
        _mockApiKeyRepository = new Mock<IApiKeyRepository>();
        _mockLogger = new Mock<ILogger<SchedulesController>>();

        _mockRepository.Setup(r => r.Scheduling).Returns(_mockSchedulingRepository.Object);
        // Schedule CRUD now writes an audit Activity through the application layer.
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepository.Object);
        _mockRepository.Setup(r => r.ApiKeys).Returns(_mockApiKeyRepository.Object);

        _application = new JimApplication(_mockRepository.Object);
        _controller = new SchedulesController(_mockLogger.Object, _application);

        // Set up a default HTTP context with a signed-in user, carrying the Metaverse Object id claim the
        // authentication pipeline attaches to every authorised caller.
        var claims = new List<Claim>
        {
            new("sub", Guid.NewGuid().ToString()),
            new(Constants.BuiltInClaims.MetaverseObjectId, Guid.NewGuid().ToString()),
            new("name", "Test User")
        };
        var identity = new ClaimsIdentity(claims, "Test");
        var principal = new ClaimsPrincipal(identity);

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    #region GetAllAsync tests

    [Test]
    public async Task GetAllAsync_ReturnsOkResultAsync()
    {
        var pagedResult = new PagedResultSet<ScheduleHeader>
        {
            Results = new List<ScheduleHeader>(),
            TotalResults = 0,
            CurrentPage = 1,
            PageSize = 20
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleHeadersAsync(1, 20, null, null, false))
            .ReturnsAsync(pagedResult);

        var result = await _controller.GetAllAsync();

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [Test]
    public async Task GetAllAsync_ReturnsEmptyListWhenNoSchedulesAsync()
    {
        var pagedResult = new PagedResultSet<ScheduleHeader>
        {
            Results = new List<ScheduleHeader>(),
            TotalResults = 0,
            CurrentPage = 1,
            PageSize = 20
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleHeadersAsync(1, 20, null, null, false))
            .ReturnsAsync(pagedResult);

        var result = await _controller.GetAllAsync() as OkObjectResult;
        var response = result?.Value as PaginatedResponse<ScheduleDto>;

        Assert.That(response, Is.Not.Null);
        Assert.That(response!.Items.Count(), Is.EqualTo(0));
        Assert.That(response.TotalCount, Is.EqualTo(0));
    }

    [Test]
    public async Task GetAllAsync_ReturnsAllSchedulesAsync()
    {
        var headers = new List<ScheduleHeader>
        {
            new() { Id = Guid.NewGuid(), Name = "Schedule 1", StepCount = 0 },
            new() { Id = Guid.NewGuid(), Name = "Schedule 2", StepCount = 2 }
        };
        var pagedResult = new PagedResultSet<ScheduleHeader>
        {
            Results = headers,
            TotalResults = 2,
            CurrentPage = 1,
            PageSize = 20
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleHeadersAsync(1, 20, null, null, false))
            .ReturnsAsync(pagedResult);

        var result = await _controller.GetAllAsync() as OkObjectResult;
        var response = result?.Value as PaginatedResponse<ScheduleDto>;

        Assert.That(response, Is.Not.Null);
        Assert.That(response!.Items.Count(), Is.EqualTo(2));
        Assert.That(response.TotalCount, Is.EqualTo(2));
    }

    [Test]
    public async Task GetAllAsync_MapsHeaderFieldsOntoTheDtoAsync()
    {
        // The list endpoint's response shape is unchanged by the switch to a ScheduleHeader projection (#1196); the
        // step count in particular used to come from the materialised Steps collection and is now projected.
        var id = Guid.NewGuid();
        var lastRun = new DateTime(2026, 2, 1, 3, 0, 0, DateTimeKind.Utc);
        var lastUpdated = new DateTime(2026, 1, 15, 9, 0, 0, DateTimeKind.Utc);
        var headers = new List<ScheduleHeader>
        {
            new()
            {
                Id = id,
                Name = "Nightly Sync",
                Description = "Runs overnight",
                TriggerType = ScheduleTriggerType.Cron,
                CronExpression = "0 3 * * *",
                PatternType = SchedulePatternType.SpecificTimes,
                DaysOfWeek = "1,2,3,4,5",
                RunTimes = "03:00",
                IsEnabled = true,
                LastRunTime = lastRun,
                StepCount = 6,
                LastUpdated = lastUpdated
            }
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleHeadersAsync(1, 20, null, null, false))
            .ReturnsAsync(new PagedResultSet<ScheduleHeader>
            {
                Results = headers,
                TotalResults = 1,
                CurrentPage = 1,
                PageSize = 20
            });

        var result = await _controller.GetAllAsync() as OkObjectResult;
        var response = result?.Value as PaginatedResponse<ScheduleDto>;
        var dto = response!.Items.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.Id, Is.EqualTo(id));
            Assert.That(dto.Name, Is.EqualTo("Nightly Sync"));
            Assert.That(dto.Description, Is.EqualTo("Runs overnight"));
            Assert.That(dto.TriggerType, Is.EqualTo(ScheduleTriggerType.Cron));
            Assert.That(dto.CronExpression, Is.EqualTo("0 3 * * *"));
            Assert.That(dto.DaysOfWeek, Is.EqualTo("1,2,3,4,5"));
            Assert.That(dto.RunTimes, Is.EqualTo("03:00"));
            Assert.That(dto.IsEnabled, Is.True);
            Assert.That(dto.LastRunTime, Is.EqualTo(lastRun));
            Assert.That(dto.StepCount, Is.EqualTo(6));
            Assert.That(dto.LastUpdated, Is.EqualTo(lastUpdated));
        }
    }

    [Test]
    public async Task GetAllAsync_MapsLastExecutionFieldsOntoTheDtoAsync()
    {
        // Read parity (#1196): the portal's Schedules list shows the last run's outcome, so the REST list (and
        // therefore Get-JIMSchedule) has to answer "did last night's run succeed?" too.
        var executionId = Guid.NewGuid();
        var completedAt = new DateTime(2026, 2, 1, 3, 12, 0, DateTimeKind.Utc);
        var headers = new List<ScheduleHeader>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Nightly Sync",
                LastExecutionId = executionId,
                LastExecutionStatus = ScheduleExecutionStatus.Failed,
                LastExecutionCurrentStepIndex = 2,
                LastExecutionTotalSteps = 6,
                LastExecutionCompletedAt = completedAt,
                LastExecutionErrorMessage = "Step 3 timed out"
            }
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleHeadersAsync(1, 20, null, null, false))
            .ReturnsAsync(new PagedResultSet<ScheduleHeader>
            {
                Results = headers,
                TotalResults = 1,
                CurrentPage = 1,
                PageSize = 20
            });

        var result = await _controller.GetAllAsync() as OkObjectResult;
        var response = result?.Value as PaginatedResponse<ScheduleDto>;
        var dto = response!.Items.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.LastExecutionId, Is.EqualTo(executionId));
            Assert.That(dto.LastExecutionStatus, Is.EqualTo(ScheduleExecutionStatus.Failed));
            Assert.That(dto.LastExecutionCurrentStepIndex, Is.EqualTo(2));
            Assert.That(dto.LastExecutionTotalSteps, Is.EqualTo(6));
            Assert.That(dto.LastExecutionCompletedAt, Is.EqualTo(completedAt));
            Assert.That(dto.LastExecutionErrorMessage, Is.EqualTo("Step 3 timed out"));
        }
    }

    [Test]
    public async Task GetAllAsync_ScheduleThatHasNeverRun_LeavesLastExecutionFieldsNullAsync()
    {
        var headers = new List<ScheduleHeader>
        {
            new() { Id = Guid.NewGuid(), Name = "Never Run" }
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleHeadersAsync(1, 20, null, null, false))
            .ReturnsAsync(new PagedResultSet<ScheduleHeader>
            {
                Results = headers,
                TotalResults = 1,
                CurrentPage = 1,
                PageSize = 20
            });

        var result = await _controller.GetAllAsync() as OkObjectResult;
        var response = result?.Value as PaginatedResponse<ScheduleDto>;
        var dto = response!.Items.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.LastExecutionId, Is.Null);
            Assert.That(dto.LastExecutionStatus, Is.Null);
            Assert.That(dto.LastExecutionCurrentStepIndex, Is.Null);
            Assert.That(dto.LastExecutionTotalSteps, Is.Null);
            Assert.That(dto.LastExecutionCompletedAt, Is.Null);
            Assert.That(dto.LastExecutionErrorMessage, Is.Null);
        }
    }

    [Test]
    public async Task GetAllAsync_WithPaginationParameters_PassesParametersToRepositoryAsync()
    {
        var pagedResult = new PagedResultSet<ScheduleHeader>
        {
            Results = new List<ScheduleHeader>(),
            TotalResults = 0,
            CurrentPage = 2,
            PageSize = 10
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleHeadersAsync(2, 10, "test", "name", true))
            .ReturnsAsync(pagedResult);

        await _controller.GetAllAsync(page: 2, pageSize: 10, search: "test", sortBy: "name", sortDescending: true);

        _mockSchedulingRepository.Verify(r => r.GetScheduleHeadersAsync(2, 10, "test", "name", true), Times.Once);
    }

    #endregion

    #region GetByIdAsync tests

    [Test]
    public async Task GetByIdAsync_WithValidId_ReturnsOkResultAsync()
    {
        var id = Guid.NewGuid();
        var schedule = new Schedule
        {
            Id = id,
            Name = "Test Schedule",
            Steps = new List<ScheduleStep>()
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(schedule);

        var result = await _controller.GetByIdAsync(id);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [Test]
    public async Task GetByIdAsync_WithValidId_ReturnsCorrectScheduleAsync()
    {
        var id = Guid.NewGuid();
        var schedule = new Schedule
        {
            Id = id,
            Name = "Test Schedule",
            Description = "Test Description",
            Steps = new List<ScheduleStep>()
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(schedule);

        var result = await _controller.GetByIdAsync(id) as OkObjectResult;
        var dto = result?.Value as ScheduleDetailDto;

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Id, Is.EqualTo(id));
        Assert.That(dto.Name, Is.EqualTo("Test Schedule"));
        Assert.That(dto.Description, Is.EqualTo("Test Description"));
    }

    [Test]
    public async Task GetByIdAsync_WithInvalidId_ReturnsNotFoundAsync()
    {
        var id = Guid.NewGuid();
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync((Schedule?)null);

        var result = await _controller.GetByIdAsync(id);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task GetByIdAsync_IncludesStepsInResponseAsync()
    {
        var id = Guid.NewGuid();
        var schedule = new Schedule
        {
            Id = id,
            Name = "Test Schedule",
            Steps = new List<ScheduleStep>
            {
                new() { Id = Guid.NewGuid(), StepIndex = 0, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 1, RunProfileId = 1 },
                new() { Id = Guid.NewGuid(), StepIndex = 1, StepType = ScheduleStepType.PowerShell, Name = "PowerShell Step", ScriptPath = "/scripts/test.ps1" }
            }
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(schedule);

        var result = await _controller.GetByIdAsync(id) as OkObjectResult;
        var dto = result?.Value as ScheduleDetailDto;

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Steps.Count, Is.EqualTo(2));
        Assert.That(dto.Steps[0].StepType, Is.EqualTo(ScheduleStepType.RunProfile));
        Assert.That(dto.Steps[1].StepType, Is.EqualTo(ScheduleStepType.PowerShell));
    }

    #endregion

    #region CreateAsync tests

    [Test]
    public async Task CreateAsync_WithValidRequest_ReturnsCreatedResultAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>()
        };

        _mockSchedulingRepository.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new Schedule { Id = id, Name = request.Name, Steps = new List<ScheduleStep>() });

        var result = await _controller.CreateAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
    }

    [Test]
    public async Task CreateAsync_WithValidRequest_ReturnsScheduleDetailAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            Description = "Test Description",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>()
        };

        _mockSchedulingRepository.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new Schedule { Id = id, Name = request.Name, Description = request.Description, Steps = new List<ScheduleStep>() });

        var result = await _controller.CreateAsync(request) as CreatedAtRouteResult;
        var dto = result?.Value as ScheduleDetailDto;

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Name, Is.EqualTo("New Schedule"));
    }

    [Test]
    public async Task CreateAsync_CalledWithAnApiKey_RecordsTheKeyAsTheCreatorAsync()
    {
        // The claims the API key handler really issues: nothing else marks a request as made with a key. Every call
        // with a key used to be recorded as a person, whose link then led to a Metaverse Object that does not exist.
        var apiKey = new ApiKey { Id = Guid.NewGuid(), Name = "Integration key", KeyPrefix = "jim_ak_test" };
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(ApiKeyAuthenticationHandler.BuildApiKeyClaims(apiKey), "ApiKey"))
            }
        };
        var created = await CreateCapturingScheduleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.CreatedByType, Is.EqualTo(ActivityInitiatorType.ApiKey));
            Assert.That(created.CreatedById, Is.EqualTo(apiKey.Id));
            Assert.That(created.CreatedByName, Is.EqualTo("Integration key"));
        }
    }

    [Test]
    public async Task CreateAsync_CalledBySignedInUser_RecordsTheirMetaverseObjectAsync()
    {
        // The identity provider's subject is not a Metaverse Object id; the one authorisation was granted to is.
        var metaverseObjectId = Guid.NewGuid();
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new List<Claim>
                {
                    new("sub", Guid.NewGuid().ToString()),
                    new(Constants.BuiltInClaims.MetaverseObjectId, metaverseObjectId.ToString()),
                    new("name", "Jay Example")
                }, "Test"))
            }
        };
        var created = await CreateCapturingScheduleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.CreatedByType, Is.EqualTo(ActivityInitiatorType.User));
            Assert.That(created.CreatedById, Is.EqualTo(metaverseObjectId));
            Assert.That(created.CreatedByName, Is.EqualTo("Jay Example"));
        }
    }

    [Test]
    public async Task CreateAsync_CalledBySignedInUserWithAnOpaqueSubject_RecordsTheirMetaverseObjectAsync()
    {
        // Some identity providers issue opaque, pairwise subjects that are not GUIDs. The subject plays no part in
        // attribution, so the write still succeeds and is recorded against the Metaverse Object.
        var metaverseObjectId = Guid.NewGuid();
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new List<Claim>
                {
                    new("sub", "AAAAAAAAAAAAAAAAAAAAAIkzqFVrSaSaFHy782bbtaQ"),
                    new(Constants.BuiltInClaims.MetaverseObjectId, metaverseObjectId.ToString()),
                    new("name", "Jay Example")
                }, "Test"))
            }
        };
        var created = await CreateCapturingScheduleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.CreatedByType, Is.EqualTo(ActivityInitiatorType.User));
            Assert.That(created.CreatedById, Is.EqualTo(metaverseObjectId));
        }
    }

    [Test]
    public async Task CreateAsync_CallerHasNoJimIdentity_ReturnsUnauthorisedAndCreatesNothingAsync()
    {
        // A principal the pipeline could not resolve to a Metaverse Object cannot be attributed, so the write is
        // refused rather than recorded against a person with no id.
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new List<Claim>
                {
                    new("sub", Guid.NewGuid().ToString()),
                    new("name", "Jay Example")
                }, "Test"))
            }
        };

        var result = await _controller.CreateAsync(new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>()
        });

        Assert.That(result, Is.InstanceOf<UnauthorizedObjectResult>());
        _mockSchedulingRepository.Verify(r => r.CreateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
    }

    private async Task<Schedule> CreateCapturingScheduleAsync()
    {
        Schedule? created = null;
        _mockSchedulingRepository.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => created = s)
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new Schedule { Id = id, Name = "New Schedule", Steps = new List<ScheduleStep>() });

        await _controller.CreateAsync(new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>()
        });

        Assert.That(created, Is.Not.Null);
        return created!;
    }

    [Test]
    public async Task CreateAsync_WithCronTriggerAndNoCronExpression_ReturnsBadRequestAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = null, // Missing cron expression
            Steps = new List<ScheduleStepRequest>()
        };

        var result = await _controller.CreateAsync(request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        var badRequest = result as BadRequestObjectResult;
        var error = badRequest?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Does.Contain("Cron expression is required"));
    }

    [Test]
    public async Task CreateAsync_WithRunProfileStepMissingConnectedSystemId_ReturnsBadRequestAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>
            {
                new()
                {
                    StepIndex = 0,
                    StepType = ScheduleStepType.RunProfile,
                    RunProfileId = 1 // Missing ConnectedSystemId
                }
            }
        };

        var result = await _controller.CreateAsync(request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        var badRequest = result as BadRequestObjectResult;
        var error = badRequest?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Does.Contain("Connected System ID is required"));
    }

    [Test]
    public async Task CreateAsync_WithRunProfileStepMissingRunProfileId_ReturnsBadRequestAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>
            {
                new()
                {
                    StepIndex = 0,
                    StepType = ScheduleStepType.RunProfile,
                    ConnectedSystemId = 1 // Missing RunProfileId
                }
            }
        };

        var result = await _controller.CreateAsync(request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        var badRequest = result as BadRequestObjectResult;
        var error = badRequest?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Does.Contain("Run Profile ID is required"));
    }

    [Test]
    public async Task CreateAsync_WithPowerShellStepMissingScriptPath_ReturnsBadRequestAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>
            {
                new()
                {
                    StepIndex = 0,
                    StepType = ScheduleStepType.PowerShell,
                    Name = "PS Step"
                    // Missing ScriptPath
                }
            }
        };

        var result = await _controller.CreateAsync(request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        var badRequest = result as BadRequestObjectResult;
        var error = badRequest?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Does.Contain("Script path is required"));
    }

    [Test]
    public async Task CreateAsync_WithExecutableStepMissingExecutablePath_ReturnsBadRequestAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>
            {
                new()
                {
                    StepIndex = 0,
                    StepType = ScheduleStepType.Executable,
                    Name = "Exe Step"
                    // Missing ExecutablePath
                }
            }
        };

        var result = await _controller.CreateAsync(request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        var badRequest = result as BadRequestObjectResult;
        var error = badRequest?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Does.Contain("Executable path is required"));
    }

    [Test]
    public async Task CreateAsync_WithSqlScriptStepMissingConnectionString_ReturnsBadRequestAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>
            {
                new()
                {
                    StepIndex = 0,
                    StepType = ScheduleStepType.SqlScript,
                    Name = "SQL Step",
                    SqlScriptPath = "/scripts/test.sql"
                    // Missing SqlConnectionString
                }
            }
        };

        var result = await _controller.CreateAsync(request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        var badRequest = result as BadRequestObjectResult;
        var error = badRequest?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Does.Contain("Connection string is required"));
    }

    [Test]
    public async Task CreateAsync_WithValidRunProfileStep_CreatesScheduleAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>
            {
                new()
                {
                    StepIndex = 0,
                    StepType = ScheduleStepType.RunProfile,
                    ConnectedSystemId = 1,
                    RunProfileId = 1
                }
            }
        };

        Schedule? capturedSchedule = null;
        _mockSchedulingRepository.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => capturedSchedule = s)
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new Schedule { Id = id, Name = request.Name, Steps = new List<ScheduleStep>() });

        await _controller.CreateAsync(request);

        Assert.That(capturedSchedule, Is.Not.Null);
        Assert.That(capturedSchedule!.Name, Is.EqualTo("New Schedule"));
        Assert.That(capturedSchedule.Steps.Count, Is.EqualTo(1));
        Assert.That(capturedSchedule.Steps[0].ConnectedSystemId, Is.EqualTo(1));
        Assert.That(capturedSchedule.Steps[0].RunProfileId, Is.EqualTo(1));
    }

    #endregion

    #region Schedule patterns through the API

    // A Cron trigger's timing can be given as a pattern, as the portal's editor and New-JIMSchedule describe it. The API
    // used to drop every pattern field and demand a raw cron expression, so New-JIMSchedule's own documented examples
    // were refused.

    [Test]
    public async Task CreateAsync_CronWithSpecificTimesPattern_StoresThePatternAndBuildsItsExpressionAsync()
    {
        Schedule? created = null;
        _mockSchedulingRepository.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => created = s).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync(() => created);
        var request = new CreateScheduleRequest
        {
            Name = "Full Synchronisation Schedule",
            TriggerType = ScheduleTriggerType.Cron,
            PatternType = SchedulePatternType.SpecificTimes,
            DaysOfWeek = "0",
            RunTimes = "01:00",
            Steps = new List<ScheduleStepRequest>()
        };

        var result = await _controller.CreateAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created!.CronExpression, Is.EqualTo("0 1 * * 0"));
            Assert.That(created.PatternType, Is.EqualTo(SchedulePatternType.SpecificTimes));
            Assert.That(created.DaysOfWeek, Is.EqualTo("0"));
            Assert.That(created.RunTimes, Is.EqualTo("01:00"));
        }
    }

    [Test]
    public async Task CreateAsync_CronWithIntervalPattern_StoresThePatternAndBuildsItsExpressionAsync()
    {
        Schedule? created = null;
        _mockSchedulingRepository.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => created = s).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync(() => created);
        var request = new CreateScheduleRequest
        {
            Name = "Delta Synchronisation Schedule",
            TriggerType = ScheduleTriggerType.Cron,
            PatternType = SchedulePatternType.Interval,
            DaysOfWeek = "1,2,3,4,5,6",
            IntervalValue = 1,
            IntervalUnit = ScheduleIntervalUnit.Hours,
            Steps = new List<ScheduleStepRequest>()
        };

        await _controller.CreateAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created!.CronExpression, Is.EqualTo("0 */1 * * 1,2,3,4,5,6"));
            Assert.That(created.PatternType, Is.EqualTo(SchedulePatternType.Interval));
            Assert.That(created.IntervalValue, Is.EqualTo(1));
            Assert.That(created.IntervalUnit, Is.EqualTo(ScheduleIntervalUnit.Hours));
        }
    }

    [Test]
    public async Task CreateAsync_CronWithAPatternNoExpressionCanHold_ReturnsBadRequestSayingWhyAsync()
    {
        var request = new CreateScheduleRequest
        {
            Name = "Twice daily",
            TriggerType = ScheduleTriggerType.Cron,
            PatternType = SchedulePatternType.SpecificTimes,
            RunTimes = "06:00,18:30",
            Steps = new List<ScheduleStepRequest>()
        };

        var result = await _controller.CreateAsync(request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        Assert.That(((result as BadRequestObjectResult)!.Value as ApiErrorResponse)!.Message, Does.Contain("same minute"));
    }

    [Test]
    public async Task CreateAsync_CronWithCustomPattern_StoresTheExpressionVerbatimAsync()
    {
        Schedule? created = null;
        _mockSchedulingRepository.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => created = s).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync(() => created);
        var request = new CreateScheduleRequest
        {
            Name = "Custom",
            TriggerType = ScheduleTriggerType.Cron,
            PatternType = SchedulePatternType.Custom,
            CronExpression = "0 */4 * * 1-5",
            Steps = new List<ScheduleStepRequest>()
        };

        await _controller.CreateAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(created!.CronExpression, Is.EqualTo("0 */4 * * 1-5"));
            Assert.That(created.PatternType, Is.EqualTo(SchedulePatternType.Custom));
        }
    }

    [Test]
    public async Task UpdateAsync_RetimedWithTheStoredExpressionStillAttached_BuildsTheExpressionFromThePatternAsync()
    {
        // Set-JIMSchedule sends the stored Schedule back with only the changed fields replaced, so a retimed Schedule
        // arrives carrying its old expression beside its new run times. The pattern is what the caller changed.
        var id = Guid.NewGuid();
        var existing = new Schedule
        {
            Id = id, Name = "Weekday Import", TriggerType = ScheduleTriggerType.Cron, CronExpression = "0 6 * * 1,2,3,4,5",
            PatternType = SchedulePatternType.SpecificTimes, DaysOfWeek = "1,2,3,4,5", RunTimes = "06:00", Steps = new List<ScheduleStep>()
        };
        Schedule? updated = null;
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existing);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => updated = s).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep>());
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id)).ReturnsAsync(existing);
        var request = new UpdateScheduleRequest
        {
            Name = "Weekday Import",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 6 * * 1,2,3,4,5",
            PatternType = SchedulePatternType.SpecificTimes,
            DaysOfWeek = "1,2,3,4,5",
            RunTimes = "08:00",
            Steps = new List<ScheduleStepRequest>()
        };

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated!.CronExpression, Is.EqualTo("0 8 * * 1,2,3,4,5"));
            Assert.That(updated.RunTimes, Is.EqualTo("08:00"));
        }
    }

    #endregion

    #region UpdateAsync tests

    [Test]
    public async Task UpdateAsync_WithValidRequest_ReturnsOkResultAsync()
    {
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Old Name", Steps = new List<ScheduleStep>() };
        var request = new UpdateScheduleRequest
        {
            Name = "New Name",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>()
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id))
            .ReturnsAsync(new List<ScheduleStep>());
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "New Name", Steps = new List<ScheduleStep>() });

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [Test]
    public async Task UpdateAsync_WithInvalidId_ReturnsNotFoundAsync()
    {
        var id = Guid.NewGuid();
        var request = new UpdateScheduleRequest { Name = "New Name", Steps = new List<ScheduleStepRequest>() };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync((Schedule?)null);

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task UpdateAsync_UpdatesSchedulePropertiesAsync()
    {
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Old Name", Steps = new List<ScheduleStep>() };
        var request = new UpdateScheduleRequest
        {
            Name = "New Name",
            Description = "New Description",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 6 * * 1-5",
            IsEnabled = true,
            Steps = new List<ScheduleStepRequest>()
        };

        Schedule? updatedSchedule = null;
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => updatedSchedule = s)
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id))
            .ReturnsAsync(new List<ScheduleStep>());
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "New Name", Steps = new List<ScheduleStep>() });

        await _controller.UpdateAsync(id, request);

        Assert.That(updatedSchedule, Is.Not.Null);
        Assert.That(updatedSchedule!.Name, Is.EqualTo("New Name"));
        Assert.That(updatedSchedule.Description, Is.EqualTo("New Description"));
        Assert.That(updatedSchedule.TriggerType, Is.EqualTo(ScheduleTriggerType.Cron));
        Assert.That(updatedSchedule.CronExpression, Is.EqualTo("0 6 * * 1-5"));
        Assert.That(updatedSchedule.IsEnabled, Is.True);
    }

    [Test]
    public async Task UpdateAsync_DeletesStepsNotInRequestAsync()
    {
        var id = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Schedule", Steps = new List<ScheduleStep>() };
        var existingStep = new ScheduleStep { Id = existingStepId, ScheduleId = id, StepIndex = 0 };
        var request = new UpdateScheduleRequest
        {
            Name = "Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>() // No steps - existing should be deleted
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id))
            .ReturnsAsync(new List<ScheduleStep> { existingStep });
        _mockSchedulingRepository.Setup(r => r.DeleteScheduleStepAsync(It.IsAny<ScheduleStep>()))
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "Schedule", Steps = new List<ScheduleStep>() });

        await _controller.UpdateAsync(id, request);

        _mockSchedulingRepository.Verify(r => r.DeleteScheduleStepAsync(It.Is<ScheduleStep>(s => s.Id == existingStepId)), Times.Once);
    }

    [Test]
    public async Task UpdateAsync_BuiltInScheduleRename_ReturnsBadRequestAsync()
    {
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep>() };
        var request = new UpdateScheduleRequest
        {
            Name = "Renamed",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 * * * *",
            Steps = new List<ScheduleStepRequest>()
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(existingSchedule);

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSchedulingRepository.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
    }

    [Test]
    public async Task UpdateAsync_BuiltInScheduleSameName_ReturnsOkResultAsync()
    {
        // Re-timing and enable/disable are allowed on a built-in schedule; only the name is locked.
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep>() };
        var request = new UpdateScheduleRequest
        {
            Name = "Temporal Scope Reconciliation",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "*/15 * * * *",
            IsEnabled = false,
            Steps = new List<ScheduleStepRequest>()
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id))
            .ReturnsAsync(new List<ScheduleStep>());
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep>() });

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        _mockSchedulingRepository.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Once);
    }

    [Test]
    public async Task UpdateAsync_WithChangeReason_RecordsReasonOnAuditActivityAsync()
    {
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Schedule", Steps = new List<ScheduleStep>() };
        var request = new UpdateScheduleRequest
        {
            Name = "Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>(),
            ChangeReason = "Paused for data centre move (CHG0077)"
        };

        Activity? capturedActivity = null;
        _mockActivityRepository.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => capturedActivity = a)
            .Returns(Task.CompletedTask);
        _mockActivityRepository.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>()))
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>())).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep>());
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "Schedule", Steps = new List<ScheduleStep>() });

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        Assert.That(capturedActivity, Is.Not.Null);
        Assert.That(capturedActivity!.ChangeReason, Is.EqualTo("Paused for data centre move (CHG0077)"));
    }

    [Test]
    public async Task UpdateAsync_BuiltInScheduleAddStep_ReturnsBadRequestAsync()
    {
        // Injecting an extra step into a built-in schedule (for example a rogue RunProfile step) must be rejected.
        var id = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep>() };
        var existingStep = new ScheduleStep { Id = existingStepId, ScheduleId = id, StepIndex = 0, StepType = ScheduleStepType.TemporalScopeReconciliation, Name = "Reconcile Temporal Scope" };
        var request = new UpdateScheduleRequest
        {
            Name = "Temporal Scope Reconciliation",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 * * * *",
            Steps = new List<ScheduleStepRequest>
            {
                new() { Id = existingStepId, StepIndex = 0, StepType = ScheduleStepType.TemporalScopeReconciliation, Name = "Reconcile Temporal Scope" },
                new() { StepIndex = 1, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 1, RunProfileId = 1 }
            }
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep> { existingStep });

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSchedulingRepository.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
        _mockSchedulingRepository.Verify(r => r.CreateScheduleStepAsync(It.IsAny<ScheduleStep>()), Times.Never);
    }

    [Test]
    public async Task UpdateAsync_BuiltInScheduleRemoveStep_ReturnsBadRequestAsync()
    {
        // Removing the reconciler step from a built-in schedule must be rejected.
        var id = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep>() };
        var existingStep = new ScheduleStep { Id = existingStepId, ScheduleId = id, StepIndex = 0, StepType = ScheduleStepType.TemporalScopeReconciliation, Name = "Reconcile Temporal Scope" };
        var request = new UpdateScheduleRequest
        {
            Name = "Temporal Scope Reconciliation",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 * * * *",
            Steps = new List<ScheduleStepRequest>()
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep> { existingStep });

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSchedulingRepository.Verify(r => r.DeleteScheduleStepAsync(It.IsAny<ScheduleStep>()), Times.Never);
        _mockSchedulingRepository.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
    }

    [Test]
    public async Task UpdateAsync_BuiltInScheduleReplaceStep_ReturnsBadRequestAsync()
    {
        // Swapping the reconciler step for a different step (different Id) must be rejected.
        var id = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();
        var replacementStepId = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep>() };
        var existingStep = new ScheduleStep { Id = existingStepId, ScheduleId = id, StepIndex = 0, StepType = ScheduleStepType.TemporalScopeReconciliation, Name = "Reconcile Temporal Scope" };
        var request = new UpdateScheduleRequest
        {
            Name = "Temporal Scope Reconciliation",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 * * * *",
            Steps = new List<ScheduleStepRequest>
            {
                new() { Id = replacementStepId, StepIndex = 0, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 1, RunProfileId = 1 }
            }
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep> { existingStep });

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSchedulingRepository.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
    }

    [Test]
    public async Task UpdateAsync_BuiltInScheduleRetimedWithUnchangedSteps_ReturnsOkAndLeavesStepsUntouchedAsync()
    {
        // Re-timing a built-in schedule is allowed; its steps come back unchanged (same Id) and must not be
        // rewritten. This is the exact request the portal sends when only the interval or enabled state changes.
        var id = Guid.NewGuid();
        var existingStepId = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep>() };
        var existingStep = new ScheduleStep { Id = existingStepId, ScheduleId = id, StepIndex = 0, StepType = ScheduleStepType.TemporalScopeReconciliation, Name = "Reconcile Temporal Scope" };
        var request = new UpdateScheduleRequest
        {
            Name = "Temporal Scope Reconciliation",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "*/15 * * * *",
            IsEnabled = true,
            Steps = new List<ScheduleStepRequest>
            {
                new() { Id = existingStepId, StepIndex = 0, StepType = ScheduleStepType.TemporalScopeReconciliation, Name = "Reconcile Temporal Scope" }
            }
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>())).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep> { existingStep });
        // Mocked so that, without the built-in skip, the reconciliation loop would rewrite this step
        // (proving the lock actually prevents field-level step edits, not just add/remove).
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepAsync(existingStepId)).ReturnsAsync(existingStep);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep> { existingStep } });

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        _mockSchedulingRepository.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Once);
        _mockSchedulingRepository.Verify(r => r.UpdateScheduleStepAsync(It.IsAny<ScheduleStep>()), Times.Never);
        _mockSchedulingRepository.Verify(r => r.DeleteScheduleStepAsync(It.IsAny<ScheduleStep>()), Times.Never);
        _mockSchedulingRepository.Verify(r => r.CreateScheduleStepAsync(It.IsAny<ScheduleStep>()), Times.Never);
    }

    #endregion

    #region Failure handling (#1787)

    [Test]
    public async Task GetAllAsync_MapsOnStepFailureAndFailedStepIndicesOntoTheDtoAsync()
    {
        var headers = new List<ScheduleHeader>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Nightly HR sync",
                OnStepFailure = ScheduleFailureBehaviour.Continue,
                LastExecutionStatus = ScheduleExecutionStatus.CompleteWithError,
                LastExecutionFailedStepIndices = [1, 2]
            }
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleHeadersAsync(1, 20, null, null, false))
            .ReturnsAsync(new PagedResultSet<ScheduleHeader> { Results = headers, TotalResults = 1, CurrentPage = 1, PageSize = 20 });

        var result = await _controller.GetAllAsync() as OkObjectResult;
        var dto = (result?.Value as PaginatedResponse<ScheduleDto>)!.Items.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.OnStepFailure, Is.EqualTo(ScheduleFailureBehaviour.Continue));
            Assert.That(dto.LastExecutionStatus, Is.EqualTo(ScheduleExecutionStatus.CompleteWithError));
            Assert.That(dto.LastExecutionFailedStepIndices, Is.EqualTo(new[] { 1, 2 }));
        }
    }

    [Test]
    public async Task GetByIdAsync_MapsScheduleAndStepFailureBehaviourAsync()
    {
        // Each step reports its own setting (onFailure), what it will actually do (continueOnFailure, effective) and
        // where that comes from. The Schedule is passed to the resolver explicitly: the steps' Schedule navigation is
        // deliberately left unset here, as it may be on a real load.
        var id = Guid.NewGuid();
        var schedule = new Schedule
        {
            Id = id,
            Name = "Nightly HR sync",
            OnStepFailure = ScheduleFailureBehaviour.Continue,
            Steps = new List<ScheduleStep>
            {
                new() { Id = Guid.NewGuid(), StepIndex = 0, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 1, RunProfileId = 1, OnFailure = ScheduleStepFailureBehaviour.FollowSchedule },
                new() { Id = Guid.NewGuid(), StepIndex = 1, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 1, RunProfileId = 2, OnFailure = ScheduleStepFailureBehaviour.Stop },
                new() { Id = Guid.NewGuid(), StepIndex = 2, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 1, RunProfileId = 3, OnFailure = ScheduleStepFailureBehaviour.Continue }
            }
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id)).ReturnsAsync(schedule);

        var result = await _controller.GetByIdAsync(id) as OkObjectResult;
        var dto = (result?.Value as ScheduleDetailDto)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto.OnStepFailure, Is.EqualTo(ScheduleFailureBehaviour.Continue));
            Assert.That(dto.LastExecutionFailedStepIndices, Is.Null, "only the list endpoint populates the last-execution fields");

            Assert.That(dto.Steps[0].OnFailure, Is.EqualTo(ScheduleStepFailureBehaviour.FollowSchedule));
            Assert.That(dto.Steps[0].ContinueOnFailure, Is.True, "follows a continuing Schedule");
            Assert.That(dto.Steps[0].FailureBehaviourSource, Is.EqualTo(ScheduleFailureBehaviourSource.Schedule));

            Assert.That(dto.Steps[1].OnFailure, Is.EqualTo(ScheduleStepFailureBehaviour.Stop));
            Assert.That(dto.Steps[1].ContinueOnFailure, Is.False);
            Assert.That(dto.Steps[1].FailureBehaviourSource, Is.EqualTo(ScheduleFailureBehaviourSource.Step));

            Assert.That(dto.Steps[2].OnFailure, Is.EqualTo(ScheduleStepFailureBehaviour.Continue));
            Assert.That(dto.Steps[2].ContinueOnFailure, Is.True);
            Assert.That(dto.Steps[2].FailureBehaviourSource, Is.EqualTo(ScheduleFailureBehaviourSource.Step));
        }
    }

    [TestCase(null, ScheduleFailureBehaviour.Stop)]
    [TestCase(ScheduleFailureBehaviour.Continue, ScheduleFailureBehaviour.Continue)]
    [TestCase(ScheduleFailureBehaviour.Stop, ScheduleFailureBehaviour.Stop)]
    public async Task CreateAsync_OnStepFailure_DefaultsToStopWhenAbsentAsync(ScheduleFailureBehaviour? requested, ScheduleFailureBehaviour expected)
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            OnStepFailure = requested,
            Steps = new List<ScheduleStepRequest>()
        };
        Schedule? captured = null;
        _mockSchedulingRepository.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => captured = s)
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new Schedule { Id = id, Name = request.Name, Steps = new List<ScheduleStep>() });

        await _controller.CreateAsync(request);

        Assert.That(captured!.OnStepFailure, Is.EqualTo(expected));
    }

    [TestCase(true, null, ScheduleStepFailureBehaviour.Continue)]
    [TestCase(false, null, ScheduleStepFailureBehaviour.FollowSchedule)]
    [TestCase(null, null, ScheduleStepFailureBehaviour.FollowSchedule)]
    [TestCase(true, ScheduleStepFailureBehaviour.Stop, ScheduleStepFailureBehaviour.Stop)]
    public async Task CreateAsync_StepFailureBehaviour_FollowsTheWriteRuleAsync(bool? continueOnFailure, ScheduleStepFailureBehaviour? onFailure, ScheduleStepFailureBehaviour expected)
    {
        var request = new CreateScheduleRequest
        {
            Name = "New Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>
            {
                new() { StepIndex = 0, StepType = ScheduleStepType.RunProfile, ConnectedSystemId = 1, RunProfileId = 1, ContinueOnFailure = continueOnFailure, OnFailure = onFailure }
            }
        };
        Schedule? captured = null;
        _mockSchedulingRepository.Setup(r => r.CreateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => captured = s)
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid id) => new Schedule { Id = id, Name = request.Name, Steps = new List<ScheduleStep>() });

        await _controller.CreateAsync(request);

        Assert.That(captured!.Steps.Single().OnFailure, Is.EqualTo(expected));
    }

    [TestCase(ScheduleFailureBehaviour.Continue, null, ScheduleFailureBehaviour.Continue)]
    [TestCase(ScheduleFailureBehaviour.Stop, null, ScheduleFailureBehaviour.Stop)]
    [TestCase(ScheduleFailureBehaviour.Stop, ScheduleFailureBehaviour.Continue, ScheduleFailureBehaviour.Continue)]
    [TestCase(ScheduleFailureBehaviour.Continue, ScheduleFailureBehaviour.Stop, ScheduleFailureBehaviour.Stop)]
    public async Task UpdateAsync_OnStepFailure_LeftUnchangedWhenAbsentAsync(
        ScheduleFailureBehaviour stored,
        ScheduleFailureBehaviour? requested,
        ScheduleFailureBehaviour expected)
    {
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Schedule", OnStepFailure = stored, Steps = new List<ScheduleStep>() };
        var request = new UpdateScheduleRequest
        {
            Name = "Schedule",
            TriggerType = ScheduleTriggerType.Manual,
            OnStepFailure = requested,
            Steps = new List<ScheduleStepRequest>()
        };
        Schedule? updated = null;
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => updated = s)
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep>());
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "Schedule", Steps = new List<ScheduleStep>() });

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        Assert.That(updated!.OnStepFailure, Is.EqualTo(expected));
    }

    [TestCase(ScheduleFailureBehaviour.Continue, ScheduleStepFailureBehaviour.FollowSchedule, true, ScheduleStepFailureBehaviour.FollowSchedule)]
    [TestCase(ScheduleFailureBehaviour.Stop, ScheduleStepFailureBehaviour.FollowSchedule, false, ScheduleStepFailureBehaviour.FollowSchedule)]
    [TestCase(ScheduleFailureBehaviour.Continue, ScheduleStepFailureBehaviour.FollowSchedule, false, ScheduleStepFailureBehaviour.Stop)]
    [TestCase(ScheduleFailureBehaviour.Stop, ScheduleStepFailureBehaviour.FollowSchedule, true, ScheduleStepFailureBehaviour.Continue)]
    public async Task UpdateAsync_ExistingStepContinueOnFailure_IsJudgedAgainstItsCurrentEffectiveBehaviourAsync(
        ScheduleFailureBehaviour storedScheduleSetting,
        ScheduleStepFailureBehaviour storedStepSetting,
        bool requestedContinueOnFailure,
        ScheduleStepFailureBehaviour expected)
    {
        // The round-trip pinning correction, end to end: a get-modify-put client echoing continueOnFailure leaves the
        // step as it was; only asking for the opposite of what it does now changes it.
        var (id, stepId, savedOnFailure) = SetUpUpdateOfOneExistingStep(storedScheduleSetting, storedStepSetting);
        var request = UpdateRequestWithOneStep(stepId, requestedContinueOnFailure, onFailure: null, onStepFailure: null);

        await _controller.UpdateAsync(id, request);

        Assert.That(savedOnFailure(), Is.EqualTo(expected));
    }

    [Test]
    public async Task UpdateAsync_ScheduleAndStepChangedTogether_JudgesTheStepAgainstTheStoredScheduleSettingAsync()
    {
        // The Schedule moves Stop -> Continue in the same request, and the step (following it) is echoed with the
        // continueOnFailure it read before the update, false. Judged against the stored Stop, false is unchanged, so the
        // step keeps following the Schedule and now continues; judged against the new Continue it would be pinned to Stop.
        var (id, stepId, savedOnFailure) = SetUpUpdateOfOneExistingStep(ScheduleFailureBehaviour.Stop, ScheduleStepFailureBehaviour.FollowSchedule);
        var request = UpdateRequestWithOneStep(stepId, continueOnFailure: false, onFailure: null, onStepFailure: ScheduleFailureBehaviour.Continue);

        await _controller.UpdateAsync(id, request);

        Assert.That(savedOnFailure(), Is.EqualTo(ScheduleStepFailureBehaviour.FollowSchedule));
    }

    [Test]
    public async Task UpdateAsync_ExistingStepWithOnFailure_TakesItVerbatimAsync()
    {
        var (id, stepId, savedOnFailure) = SetUpUpdateOfOneExistingStep(ScheduleFailureBehaviour.Continue, ScheduleStepFailureBehaviour.Continue);
        var request = UpdateRequestWithOneStep(stepId, continueOnFailure: true, onFailure: ScheduleStepFailureBehaviour.FollowSchedule, onStepFailure: null);

        await _controller.UpdateAsync(id, request);

        Assert.That(savedOnFailure(), Is.EqualTo(ScheduleStepFailureBehaviour.FollowSchedule));
    }

    [Test]
    public async Task UpdateAsync_BuiltInScheduleOnStepFailureChanged_ReturnsBadRequestAsync()
    {
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, OnStepFailure = ScheduleFailureBehaviour.Stop, Steps = new List<ScheduleStep>() };
        var request = new UpdateScheduleRequest
        {
            Name = "Temporal Scope Reconciliation",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 * * * *",
            OnStepFailure = ScheduleFailureBehaviour.Continue,
            Steps = new List<ScheduleStepRequest>()
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep>());

        var result = await _controller.UpdateAsync(id, request) as BadRequestObjectResult;

        Assert.That(result, Is.Not.Null);
        Assert.That((result!.Value as ApiErrorResponse)?.Message, Does.Contain("cannot be changed"));
        _mockSchedulingRepository.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
    }

    [Test]
    public async Task UpdateAsync_BuiltInScheduleOnStepFailureUnchanged_ReturnsOkAsync()
    {
        // Sending the stored value back is not a change, so a client that round-trips the whole Schedule still works.
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, OnStepFailure = ScheduleFailureBehaviour.Stop, Steps = new List<ScheduleStep>() };
        var request = new UpdateScheduleRequest
        {
            Name = "Temporal Scope Reconciliation",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 * * * *",
            OnStepFailure = ScheduleFailureBehaviour.Stop,
            Steps = new List<ScheduleStepRequest>()
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>())).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep>());
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id)).ReturnsAsync(existingSchedule);

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [TestCase(null, true)]
    [TestCase(ScheduleStepFailureBehaviour.Continue, null)]
    [TestCase(ScheduleStepFailureBehaviour.Stop, null)]
    public async Task UpdateAsync_BuiltInStepFailureBehaviourChanged_ReturnsBadRequestAsync(ScheduleStepFailureBehaviour? onFailure, bool? continueOnFailure)
    {
        // A built-in step follows its (Stop) Schedule; giving it a setting of its own, by either field, is a step change.
        var (id, request) = SetUpBuiltInUpdateWithItsOneStep(onFailure, continueOnFailure);

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSchedulingRepository.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
    }

    [TestCase(null, false)]
    [TestCase(ScheduleStepFailureBehaviour.FollowSchedule, null)]
    [TestCase(null, null)]
    public async Task UpdateAsync_BuiltInStepFailureBehaviourEchoed_ReturnsOkAsync(ScheduleStepFailureBehaviour? onFailure, bool? continueOnFailure)
    {
        var (id, request) = SetUpBuiltInUpdateWithItsOneStep(onFailure, continueOnFailure);

        var result = await _controller.UpdateAsync(id, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    /// <summary>
    /// Sets up an update of a built-in Schedule (Stop) whose one step follows it, sending that step back with the given
    /// failure fields.
    /// </summary>
    private (Guid Id, UpdateScheduleRequest Request) SetUpBuiltInUpdateWithItsOneStep(ScheduleStepFailureBehaviour? onFailure, bool? continueOnFailure)
    {
        var id = Guid.NewGuid();
        var stepId = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep>() };
        var existingStep = new ScheduleStep { Id = stepId, ScheduleId = id, StepIndex = 0, StepType = ScheduleStepType.TemporalScopeReconciliation, Name = "Reconcile Temporal Scope" };
        var request = new UpdateScheduleRequest
        {
            Name = "Temporal Scope Reconciliation",
            TriggerType = ScheduleTriggerType.Cron,
            CronExpression = "0 * * * *",
            Steps = new List<ScheduleStepRequest>
            {
                new() { Id = stepId, StepIndex = 0, StepType = ScheduleStepType.TemporalScopeReconciliation, Name = "Reconcile Temporal Scope", OnFailure = onFailure, ContinueOnFailure = continueOnFailure }
            }
        };
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>())).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep> { existingStep });
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true, Steps = new List<ScheduleStep> { existingStep } });
        return (id, request);
    }

    /// <summary>
    /// Sets up an update of a user Schedule holding one existing RunProfile step, and returns a reader for the OnFailure
    /// the controller saved on that step.
    /// </summary>
    private (Guid Id, Guid StepId, Func<ScheduleStepFailureBehaviour?> SavedOnFailure) SetUpUpdateOfOneExistingStep(
        ScheduleFailureBehaviour storedScheduleSetting,
        ScheduleStepFailureBehaviour storedStepSetting)
    {
        var id = Guid.NewGuid();
        var stepId = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Schedule", OnStepFailure = storedScheduleSetting, Steps = new List<ScheduleStep>() };

        // Separate instances, as the web host's untracked loads give: the list the controller compares against, and the
        // step it reloads to update.
        ScheduleStep NewStoredStep() => new()
        {
            Id = stepId,
            ScheduleId = id,
            StepIndex = 0,
            StepType = ScheduleStepType.RunProfile,
            ConnectedSystemId = 1,
            RunProfileId = 1,
            OnFailure = storedStepSetting
        };

        ScheduleStep? saved = null;
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id)).ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>())).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(() => new List<ScheduleStep> { NewStoredStep() });
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepAsync(stepId)).ReturnsAsync(NewStoredStep);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleStepAsync(It.IsAny<ScheduleStep>()))
            .Callback<ScheduleStep>(s => saved = s)
            .Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "Schedule", Steps = new List<ScheduleStep>() });

        return (id, stepId, () => saved?.OnFailure);
    }

    private static UpdateScheduleRequest UpdateRequestWithOneStep(
        Guid stepId,
        bool? continueOnFailure,
        ScheduleStepFailureBehaviour? onFailure,
        ScheduleFailureBehaviour? onStepFailure) => new()
    {
        Name = "Schedule",
        TriggerType = ScheduleTriggerType.Manual,
        OnStepFailure = onStepFailure,
        Steps = new List<ScheduleStepRequest>
        {
            new()
            {
                Id = stepId,
                StepIndex = 0,
                StepType = ScheduleStepType.RunProfile,
                ConnectedSystemId = 1,
                RunProfileId = 1,
                ContinueOnFailure = continueOnFailure,
                OnFailure = onFailure
            }
        }
    };

    #endregion

    #region DeleteAsync tests

    [Test]
    public async Task DeleteAsync_WithValidId_ReturnsNoContentAsync()
    {
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Test Schedule" };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.DeleteScheduleAsync(It.IsAny<Schedule>()))
            .Returns(Task.CompletedTask);

        var result = await _controller.DeleteAsync(id);

        Assert.That(result, Is.InstanceOf<NoContentResult>());
    }

    [Test]
    public async Task DeleteAsync_WithInvalidId_ReturnsNotFoundAsync()
    {
        var id = Guid.NewGuid();

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync((Schedule?)null);

        var result = await _controller.DeleteAsync(id);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task DeleteAsync_CallsRepositoryDeleteAsync()
    {
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Test Schedule" };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(existingSchedule);
        _mockSchedulingRepository.Setup(r => r.DeleteScheduleAsync(It.IsAny<Schedule>()))
            .Returns(Task.CompletedTask);

        await _controller.DeleteAsync(id);

        _mockSchedulingRepository.Verify(r => r.DeleteScheduleAsync(It.Is<Schedule>(s => s.Id == id)), Times.Once);
    }

    [Test]
    public async Task DeleteAsync_BuiltInSchedule_ReturnsBadRequestAsync()
    {
        var id = Guid.NewGuid();
        var existingSchedule = new Schedule { Id = id, Name = "Temporal Scope Reconciliation", BuiltIn = true };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(existingSchedule);

        var result = await _controller.DeleteAsync(id);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockSchedulingRepository.Verify(r => r.DeleteScheduleAsync(It.IsAny<Schedule>()), Times.Never);
    }

    #endregion

    #region EnableAsync tests

    [Test]
    public async Task EnableAsync_WithValidId_ReturnsOkResultAsync()
    {
        var id = Guid.NewGuid();
        var schedule = new Schedule { Id = id, Name = "Test Schedule", IsEnabled = false };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(schedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Returns(Task.CompletedTask);

        var result = await _controller.EnableAsync(id);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [Test]
    public async Task EnableAsync_SetsIsEnabledToTrueAsync()
    {
        var id = Guid.NewGuid();
        var schedule = new Schedule { Id = id, Name = "Test Schedule", IsEnabled = false };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(schedule);

        Schedule? updatedSchedule = null;
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => updatedSchedule = s)
            .Returns(Task.CompletedTask);

        await _controller.EnableAsync(id);

        Assert.That(updatedSchedule, Is.Not.Null);
        Assert.That(updatedSchedule!.IsEnabled, Is.True);
    }

    [Test]
    public async Task EnableAsync_WithInvalidId_ReturnsNotFoundAsync()
    {
        var id = Guid.NewGuid();

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync((Schedule?)null);

        var result = await _controller.EnableAsync(id);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    #endregion

    #region DisableAsync tests

    [Test]
    public async Task DisableAsync_WithValidId_ReturnsOkResultAsync()
    {
        var id = Guid.NewGuid();
        var schedule = new Schedule { Id = id, Name = "Test Schedule", IsEnabled = true };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(schedule);
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Returns(Task.CompletedTask);

        var result = await _controller.DisableAsync(id);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [Test]
    public async Task DisableAsync_SetsIsEnabledToFalseAsync()
    {
        var id = Guid.NewGuid();
        var schedule = new Schedule { Id = id, Name = "Test Schedule", IsEnabled = true };

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(schedule);

        Schedule? updatedSchedule = null;
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()))
            .Callback<Schedule>(s => updatedSchedule = s)
            .Returns(Task.CompletedTask);

        await _controller.DisableAsync(id);

        Assert.That(updatedSchedule, Is.Not.Null);
        Assert.That(updatedSchedule!.IsEnabled, Is.False);
    }

    [Test]
    public async Task DisableAsync_WithInvalidId_ReturnsNotFoundAsync()
    {
        var id = Guid.NewGuid();

        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync((Schedule?)null);

        var result = await _controller.DisableAsync(id);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    #endregion

    #region RunAsync tests

    [Test]
    public async Task RunAsync_WithInvalidId_ReturnsNotFoundAsync()
    {
        var id = Guid.NewGuid();

        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync((Schedule?)null);

        var result = await _controller.RunAsync(id);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task RunAsync_WithNoSteps_ReturnsBadRequestAsync()
    {
        var id = Guid.NewGuid();
        var schedule = new Schedule
        {
            Id = id,
            Name = "Test Schedule",
            Steps = new List<ScheduleStep>() // No steps
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(schedule);

        var result = await _controller.RunAsync(id);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        var badRequest = result as BadRequestObjectResult;
        var error = badRequest?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Does.Contain("no steps"));
    }

    // Note: Tests for successful schedule execution (RunAsync_WithValidId_ReturnsAcceptedResultAsync,
    // RunAsync_ReturnsExecutionIdAsync) require extensive mocking of the full execution pipeline
    // including ConnectedSystemRepository, TaskingRepository, and ActivityRepository.
    // These are better tested via integration tests.

    #endregion

    #region ScheduleDto Pattern Configuration tests

    [Test]
    public void ScheduleDto_FromEntity_MapsPatternTypeCorrectly()
    {
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(),
            Name = "Test Schedule",
            PatternType = SchedulePatternType.SpecificTimes,
            DaysOfWeek = "1,2,3,4,5",
            RunTimes = "09:00,12:00,15:00,18:00"
        };

        var dto = ScheduleDto.FromEntity(schedule);

        Assert.That(dto.PatternType, Is.EqualTo(SchedulePatternType.SpecificTimes));
        Assert.That(dto.DaysOfWeek, Is.EqualTo("1,2,3,4,5"));
        Assert.That(dto.RunTimes, Is.EqualTo("09:00,12:00,15:00,18:00"));
    }

    [Test]
    public void ScheduleDto_FromEntity_MapsIntervalConfigurationCorrectly()
    {
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(),
            Name = "Test Schedule",
            PatternType = SchedulePatternType.Interval,
            DaysOfWeek = "1,2,3,4,5",
            IntervalValue = 2,
            IntervalUnit = ScheduleIntervalUnit.Hours,
            IntervalWindowStart = "06:00",
            IntervalWindowEnd = "18:00"
        };

        var dto = ScheduleDto.FromEntity(schedule);

        Assert.That(dto.PatternType, Is.EqualTo(SchedulePatternType.Interval));
        Assert.That(dto.IntervalValue, Is.EqualTo(2));
        Assert.That(dto.IntervalUnit, Is.EqualTo(ScheduleIntervalUnit.Hours));
        Assert.That(dto.IntervalWindowStart, Is.EqualTo("06:00"));
        Assert.That(dto.IntervalWindowEnd, Is.EqualTo("18:00"));
    }

    [Test]
    public void ScheduleDto_FromEntity_MapsCustomPatternCorrectly()
    {
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(),
            Name = "Test Schedule",
            PatternType = SchedulePatternType.Custom,
            CronExpression = "0 9,12,15,18 * * 1-5"
        };

        var dto = ScheduleDto.FromEntity(schedule);

        Assert.That(dto.PatternType, Is.EqualTo(SchedulePatternType.Custom));
        Assert.That(dto.CronExpression, Is.EqualTo("0 9,12,15,18 * * 1-5"));
        Assert.That(dto.DaysOfWeek, Is.Null);
        Assert.That(dto.RunTimes, Is.Null);
    }

    [Test]
    public async Task GetByIdAsync_ReturnsScheduleWithPatternConfigurationAsync()
    {
        var id = Guid.NewGuid();
        var schedule = new Schedule
        {
            Id = id,
            Name = "Test Schedule",
            PatternType = SchedulePatternType.SpecificTimes,
            DaysOfWeek = "1,2,3,4,5",
            RunTimes = "09:00,12:00",
            CronExpression = "0 9,12 * * 1,2,3,4,5",
            Steps = new List<ScheduleStep>()
        };

        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(schedule);

        var result = await _controller.GetByIdAsync(id) as OkObjectResult;
        var response = result?.Value as ScheduleDetailDto;

        Assert.That(response, Is.Not.Null);
        Assert.That(response!.PatternType, Is.EqualTo(SchedulePatternType.SpecificTimes));
        Assert.That(response.DaysOfWeek, Is.EqualTo("1,2,3,4,5"));
        Assert.That(response.RunTimes, Is.EqualTo("09:00,12:00"));
    }

    #endregion

    #region Unique names (#3272)

    [TestCase("Nightly Sync")]
    [TestCase(" nightly SYNC ")]
    public async Task CreateAsync_NameTakenIgnoringCaseOrSpaces_ReturnsConflictAndCreatesNothingAsync(string name)
    {
        _mockSchedulingRepository.Setup(r => r.GetScheduleIdsAndNamesAsync())
            .ReturnsAsync(new List<NamedItem<Guid>> { new(Guid.NewGuid(), "Nightly Sync") });

        var result = await _controller.CreateAsync(new CreateScheduleRequest
        {
            Name = name,
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>()
        });

        var error = (result as ConflictObjectResult)?.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ConflictObjectResult>(), "a taken name is a conflict, not a server error");
            Assert.That(error?.Message, Does.StartWith("There is already a Schedule named 'Nightly Sync'."));
            _mockSchedulingRepository.Verify(r => r.CreateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
        }
    }

    [Test]
    public async Task UpdateAsync_RenamedToAnotherSchedulesName_ReturnsConflictAndLeavesTheStepsAloneAsync()
    {
        var id = Guid.NewGuid();
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "Hourly Delta", Steps = new List<ScheduleStep>() });
        _mockSchedulingRepository.Setup(r => r.GetScheduleIdsAndNamesAsync())
            .ReturnsAsync(new List<NamedItem<Guid>> { new(Guid.NewGuid(), "Nightly Sync"), new(id, "Hourly Delta") });
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep>());

        var result = await _controller.UpdateAsync(id, new UpdateScheduleRequest
        {
            Name = "NIGHTLY SYNC",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>()
        });

        var error = (result as ConflictObjectResult)?.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ConflictObjectResult>());
            Assert.That(error?.Message, Does.StartWith("There is already a Schedule named 'Nightly Sync'."));
            _mockSchedulingRepository.Verify(r => r.UpdateScheduleAsync(It.IsAny<Schedule>()), Times.Never);
            // The name is checked before the steps are written, so a refused rename changes nothing.
            _mockSchedulingRepository.Verify(r => r.CreateScheduleStepAsync(It.IsAny<ScheduleStep>()), Times.Never);
            _mockSchedulingRepository.Verify(r => r.UpdateScheduleStepAsync(It.IsAny<ScheduleStep>()), Times.Never);
            _mockSchedulingRepository.Verify(r => r.DeleteScheduleStepAsync(It.IsAny<ScheduleStep>()), Times.Never);
        }
    }

    [Test]
    public async Task UpdateAsync_ChangingOnlyTheCaseOfItsOwnName_ReturnsOkAsync()
    {
        var id = Guid.NewGuid();
        _mockSchedulingRepository.Setup(r => r.GetScheduleAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "Hourly Delta", Steps = new List<ScheduleStep>() });
        _mockSchedulingRepository.Setup(r => r.GetScheduleIdsAndNamesAsync())
            .ReturnsAsync(new List<NamedItem<Guid>> { new(Guid.NewGuid(), "Nightly Sync"), new(id, "Hourly Delta") });
        _mockSchedulingRepository.Setup(r => r.UpdateScheduleAsync(It.IsAny<Schedule>())).Returns(Task.CompletedTask);
        _mockSchedulingRepository.Setup(r => r.GetScheduleStepsAsync(id)).ReturnsAsync(new List<ScheduleStep>());
        _mockSchedulingRepository.Setup(r => r.GetScheduleWithStepsAsync(id))
            .ReturnsAsync(new Schedule { Id = id, Name = "HOURLY DELTA", Steps = new List<ScheduleStep>() });

        var result = await _controller.UpdateAsync(id, new UpdateScheduleRequest
        {
            Name = "HOURLY DELTA",
            TriggerType = ScheduleTriggerType.Manual,
            Steps = new List<ScheduleStepRequest>()
        });

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }
    #endregion
}
