// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using JIM.Web.Controllers.Api;
using JIM.Web.Models.Api;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Application.Expressions;
using JIM.Models.Interfaces;
using JIM.Application.Services;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Security;
using JIM.Models.Staging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

[TestFixture]
public class SynchronisationControllerRunProfileTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepo = null!;
    private Mock<IActivityRepository> _mockActivityRepo = null!;
    private Mock<IApiKeyRepository> _mockApiKeyRepo = null!;
    private Mock<ILogger<SynchronisationController>> _mockLogger = null!;
    private Mock<ICredentialProtectionService> _mockCredentialProtection = null!;
    private IExpressionEvaluator _expressionEvaluator = null!;
    private JimApplication _application = null!;
    private SynchronisationController _controller = null!;
    private readonly Guid _testApiKeyId = Guid.NewGuid();

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockConnectedSystemRepo = new Mock<IConnectedSystemRepository>();
        _mockActivityRepo = new Mock<IActivityRepository>();
        _mockApiKeyRepo = new Mock<IApiKeyRepository>();
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepo.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepo.Object);
        _mockRepository.Setup(r => r.ApiKeys).Returns(_mockApiKeyRepo.Object);
        _mockApiKeyRepo.Setup(r => r.GetByIdAsync(_testApiKeyId))
            .ReturnsAsync(new JIM.Models.Security.ApiKey { Id = _testApiKeyId, Name = "TestApiKey" });
        _mockLogger = new Mock<ILogger<SynchronisationController>>();
        _mockCredentialProtection = new Mock<ICredentialProtectionService>();
        _expressionEvaluator = new DynamicExpressoEvaluator();
        _application = new JimApplication(_mockRepository.Object);
        _controller = new SynchronisationController(_mockLogger.Object, _application, _expressionEvaluator, _mockCredentialProtection.Object);

        // Set up API key authentication context for the controller
        var claims = new List<Claim>
        {
            new Claim("auth_method", "api_key"),
            new Claim(ClaimTypes.NameIdentifier, _testApiKeyId.ToString()),
            new Claim(ClaimTypes.Name, "TestApiKey")
        };
        var identity = new ClaimsIdentity(claims, "ApiKey");
        var principal = new ClaimsPrincipal(identity);

        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    #region GetRunProfilesAsync tests

    [Test]
    public async Task GetRunProfilesAsync_WithValidConnectedSystem_ReturnsOkResult()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile>());

        var result = await _controller.GetRunProfilesAsync(connectedSystemId);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [Test]
    public async Task GetRunProfilesAsync_WithNonExistentConnectedSystem_ReturnsNotFound()
    {
        var connectedSystemId = 999;
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync((ConnectedSystem?)null);

        var result = await _controller.GetRunProfilesAsync(connectedSystemId);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task GetRunProfilesAsync_WithRunProfiles_ReturnsRunProfileDtos()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfiles = new List<ConnectedSystemRunProfile>
        {
            new ConnectedSystemRunProfile
            {
                Id = 1,
                Name = "Full Import",
                ConnectedSystemId = connectedSystemId,
                RunType = ConnectedSystemRunType.FullImport,
                PageSize = 100
            },
            new ConnectedSystemRunProfile
            {
                Id = 2,
                Name = "Delta Import",
                ConnectedSystemId = connectedSystemId,
                RunType = ConnectedSystemRunType.DeltaImport,
                PageSize = 50
            }
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(runProfiles);

        var result = await _controller.GetRunProfilesAsync(connectedSystemId) as OkObjectResult;
        var dtos = result?.Value as IEnumerable<RunProfileDto>;

        Assert.That(dtos, Is.Not.Null);
        var dtosList = dtos!.ToList();
        Assert.That(dtosList.Count, Is.EqualTo(2));
        Assert.That(dtosList.First().Name, Is.EqualTo("Full Import"));
        Assert.That(dtosList.First().RunType, Is.EqualTo(ConnectedSystemRunType.FullImport));
    }

    [Test]
    public async Task GetRunProfilesAsync_MapsRunProfileFieldsCorrectly()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var partition = new ConnectedSystemPartition { Id = 1, Name = "Default Partition" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = 10,
            Name = "Export",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.Export,
            PageSize = 200,
            Partition = partition,
            FilePath = "/data/export.csv"
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.GetRunProfilesAsync(connectedSystemId) as OkObjectResult;
        var dtos = result?.Value as IEnumerable<RunProfileDto>;
        var dto = dtos?.First();

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Id, Is.EqualTo(10));
        Assert.That(dto.Name, Is.EqualTo("Export"));
        Assert.That(dto.ConnectedSystemId, Is.EqualTo(connectedSystemId));
        Assert.That(dto.RunType, Is.EqualTo(ConnectedSystemRunType.Export));
        Assert.That(dto.PageSize, Is.EqualTo(200));
        Assert.That(dto.PartitionName, Is.EqualTo("Default Partition"));
        Assert.That(dto.FilePath, Is.EqualTo("/data/export.csv"));
    }

    [Test]
    public async Task GetRunProfilesAsync_ExportRunProfile_MapsExportSafeguardsAsync()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = 10,
            Name = "Export",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.Export,
            MaxCreates = 5,
            MaxUpdates = 0,
            MaxDeletes = 100
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.GetRunProfilesAsync(connectedSystemId) as OkObjectResult;
        var dto = (result?.Value as IEnumerable<RunProfileDto>)?.Single();

        Assert.That(dto, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto!.Safeguards.MaxCreates, Is.EqualTo(5));
            Assert.That(dto!.Safeguards.MaxUpdates, Is.EqualTo(0), "a limit of zero is a real limit and must not read as unset");
            Assert.That(dto!.Safeguards.MaxDeletes, Is.EqualTo(100));
            Assert.That(dto!.Safeguards.MaxDetectedDeletions, Is.Null);
            Assert.That(dto!.Safeguards.MaxDetectedDeletionsPercent, Is.Null);
        }
    }

    [Test]
    public async Task GetRunProfilesAsync_FullImportRunProfile_MapsFullImportSettingsAsync()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = 11,
            Name = "Full Import (Object Type changes)",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            VerifyImportContentHashes = true,
            AllowObjectTypeChanges = true,
            MaxDetectedDeletions = 500,
            MaxDetectedDeletionsPercent = 10
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.GetRunProfilesAsync(connectedSystemId) as OkObjectResult;
        var dto = (result?.Value as IEnumerable<RunProfileDto>)?.Single();

        Assert.That(dto, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto!.AllowObjectTypeChanges, Is.True);
            Assert.That(dto!.VerifyImportContentHashes, Is.True);
            Assert.That(dto!.Safeguards.MaxDetectedDeletions, Is.EqualTo(500));
            Assert.That(dto!.Safeguards.MaxDetectedDeletionsPercent, Is.EqualTo(10));
        }
    }

    [Test]
    public async Task GetRunProfilesAsync_RunProfileNotAllowingObjectTypeChanges_MapsFalseAsync()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = 12,
            Name = "Full Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.GetRunProfilesAsync(connectedSystemId) as OkObjectResult;
        var dto = (result?.Value as IEnumerable<RunProfileDto>)?.Single();

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.AllowObjectTypeChanges, Is.False, "an Object Type change is refused unless a Run Profile says otherwise");
    }

    /// <summary>
    /// A Run Profile aimed at a partition the administrator has deselected cannot run. Automation has to be able to
    /// see that without executing it and reading the failure, which is the whole point of surfacing it here rather
    /// than only in the portal.
    /// </summary>
    [Test]
    public async Task GetRunProfilesAsync_RunProfileTargetsDeselectedPartition_FlagsItAsync()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = 10,
            Name = "Retired Full Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            Partition = new ConnectedSystemPartition { Id = 7, Name = "DC=retired,DC=local", Selected = false }
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.GetRunProfilesAsync(connectedSystemId) as OkObjectResult;
        var dto = (result?.Value as IEnumerable<RunProfileDto>)?.First();

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.TargetsDeselectedPartition, Is.True);
    }

    [Test]
    public async Task GetRunProfilesAsync_RunProfileTargetsSelectedPartition_IsNotFlaggedAsync()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = 10,
            Name = "Full Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            Partition = new ConnectedSystemPartition { Id = 7, Name = "DC=resurgam,DC=local", Selected = true }
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.GetRunProfilesAsync(connectedSystemId) as OkObjectResult;
        var dto = (result?.Value as IEnumerable<RunProfileDto>)?.First();

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.TargetsDeselectedPartition, Is.False);
    }

    [Test]
    public async Task GetRunProfilesAsync_WithEmptyRunProfiles_ReturnsEmptyList()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile>());

        var result = await _controller.GetRunProfilesAsync(connectedSystemId) as OkObjectResult;
        var dtos = result?.Value as IEnumerable<RunProfileDto>;

        Assert.That(dtos, Is.Not.Null);
        Assert.That(dtos!.Count(), Is.EqualTo(0));
    }

    #endregion

    #region CreateRunProfileAsync tests (SPEC-1082 D10)

    [Test]
    public async Task CreateRunProfileAsync_VerifyImportContentHashesTrueOnNonFullImport_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var request = new CreateRunProfileRequest
        {
            Name = "Delta Import",
            RunType = ConnectedSystemRunType.DeltaImport,
            VerifyImportContentHashes = true
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task CreateRunProfileAsync_VerifyImportContentHashesTrueOnFullImport_PersistsAndRoundTrips()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem
        {
            Id = connectedSystemId,
            Name = "Test System",
            ConnectorDefinition = new ConnectorDefinition { Name = "Test Connector", SupportsFullImport = true }
        };
        var request = new CreateRunProfileRequest
        {
            Name = "Full Import With Verification",
            RunType = ConnectedSystemRunType.FullImport,
            VerifyImportContentHashes = true
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()))
            .Callback<ConnectedSystemRunProfile>(rp => rp.Id = 42)
            .Returns(Task.CompletedTask);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        var dto = ((CreatedAtRouteResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.VerifyImportContentHashes, Is.True, "the DTO must round-trip VerifyImportContentHashes.");
    }

    #endregion

    #region CreateRunProfileAsync tests (Run Profile Safeguards, #1618)

    [Test]
    public async Task CreateRunProfileAsync_SafeguardsOnExportRunProfile_PersistsAndRoundTrips()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem
        {
            Id = connectedSystemId,
            Name = "Test System",
            ConnectorDefinition = new ConnectorDefinition { Name = "Test Connector", SupportsExport = true }
        };
        var request = new CreateRunProfileRequest
        {
            Name = "Export",
            RunType = ConnectedSystemRunType.Export,
            Safeguards = new RunProfileSafeguardsDto { MaxCreates = 5, MaxUpdates = null, MaxDeletes = 100 }
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()))
            .Callback<ConnectedSystemRunProfile>(rp => rp.Id = 42)
            .Returns(Task.CompletedTask);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        var dto = ((CreatedAtRouteResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Safeguards.MaxCreates, Is.EqualTo(5));
        Assert.That(dto.Safeguards.MaxUpdates, Is.Null);
        Assert.That(dto.Safeguards.MaxDeletes, Is.EqualTo(100));
    }

    [Test]
    public async Task CreateRunProfileAsync_SafeguardsOnNonExportRunProfile_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var request = new CreateRunProfileRequest
        {
            Name = "Delta Import",
            RunType = ConnectedSystemRunType.DeltaImport,
            Safeguards = new RunProfileSafeguardsDto { MaxDeletes = 10 }
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task CreateRunProfileAsync_FilePathOnExportRunProfile_ReturnsBadRequestAsync()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var request = new CreateRunProfileRequest
        {
            Name = "Export",
            RunType = ConnectedSystemRunType.Export,
            FilePath = "/connector-files/export.csv"
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task CreateRunProfileAsync_NegativeSafeguardValue_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem
        {
            Id = connectedSystemId,
            Name = "Test System",
            ConnectorDefinition = new ConnectorDefinition { Name = "Test Connector", SupportsExport = true }
        };
        var request = new CreateRunProfileRequest
        {
            Name = "Export",
            RunType = ConnectedSystemRunType.Export,
            Safeguards = new RunProfileSafeguardsDto { MaxDeletes = -1 }
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task CreateRunProfileAsync_DeletionDetectionSafeguardsOnFullImportRunProfile_PersistsAndRoundTrips()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem
        {
            Id = connectedSystemId,
            Name = "Test System",
            ConnectorDefinition = new ConnectorDefinition { Name = "Test Connector", SupportsFullImport = true }
        };
        var request = new CreateRunProfileRequest
        {
            Name = "Full Import",
            RunType = ConnectedSystemRunType.FullImport,
            Safeguards = new RunProfileSafeguardsDto { MaxDetectedDeletions = 500, MaxDetectedDeletionsPercent = 10 }
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()))
            .Callback<ConnectedSystemRunProfile>(rp => rp.Id = 42)
            .Returns(Task.CompletedTask);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        var dto = ((CreatedAtRouteResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Safeguards.MaxDetectedDeletions, Is.EqualTo(500));
        Assert.That(dto.Safeguards.MaxDetectedDeletionsPercent, Is.EqualTo(10));
    }

    [Test]
    public async Task CreateRunProfileAsync_DeletionDetectionSafeguardsOnDeltaImportRunProfile_PersistsAndRoundTrips()
    {
        // A Delta Import's limits guard the deletes its Connector reports (#2089).
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem
        {
            Id = connectedSystemId,
            Name = "Test System",
            ConnectorDefinition = new ConnectorDefinition { Name = "Test Connector", SupportsFullImport = true, SupportsDeltaImport = true }
        };
        var request = new CreateRunProfileRequest
        {
            Name = "Delta Import",
            RunType = ConnectedSystemRunType.DeltaImport,
            Safeguards = new RunProfileSafeguardsDto { MaxDetectedDeletions = 50, MaxDetectedDeletionsPercent = 5 }
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()))
            .Callback<ConnectedSystemRunProfile>(rp => rp.Id = 42)
            .Returns(Task.CompletedTask);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        var dto = ((CreatedAtRouteResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Safeguards.MaxDetectedDeletions, Is.EqualTo(50));
        Assert.That(dto.Safeguards.MaxDetectedDeletionsPercent, Is.EqualTo(5));
    }

    [Test]
    public async Task CreateRunProfileAsync_DeletionDetectionSafeguardsOnNonImportRunProfile_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var request = new CreateRunProfileRequest
        {
            Name = "Full Synchronisation",
            RunType = ConnectedSystemRunType.FullSynchronisation,
            Safeguards = new RunProfileSafeguardsDto { MaxDetectedDeletions = 500 }
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task CreateRunProfileAsync_MaxDetectedDeletionsPercentAboveOneHundred_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem
        {
            Id = connectedSystemId,
            Name = "Test System",
            ConnectorDefinition = new ConnectorDefinition { Name = "Test Connector", SupportsFullImport = true }
        };
        var request = new CreateRunProfileRequest
        {
            Name = "Full Import",
            RunType = ConnectedSystemRunType.FullImport,
            Safeguards = new RunProfileSafeguardsDto { MaxDetectedDeletionsPercent = 101 }
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    #endregion

    #region UpdateRunProfileAsync tests

    [Test]
    public async Task UpdateRunProfileAsync_WithValidRequest_ReturnsOkWithUpdatedDto()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Old Name",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100,
            FilePath = "/data/old.csv"
        };
        var request = new UpdateRunProfileRequest
        {
            Name = "New Name",
            PageSize = 200,
            FilePath = "/data/new.csv"
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var okResult = (OkObjectResult)result;
        var dto = okResult.Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Name, Is.EqualTo("New Name"));
        Assert.That(dto.PageSize, Is.EqualTo(200));
        Assert.That(dto.FilePath, Is.EqualTo("/data/new.csv"));
    }

    [Test]
    public async Task UpdateRunProfileAsync_WithNonExistentConnectedSystem_ReturnsNotFound()
    {
        var connectedSystemId = 999;
        var request = new UpdateRunProfileRequest { Name = "Updated" };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync((ConnectedSystem?)null);

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, 1, request);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task UpdateRunProfileAsync_WithNonExistentRunProfile_ReturnsNotFound()
    {
        var connectedSystemId = 1;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var request = new UpdateRunProfileRequest { Name = "Updated" };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile>());

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, 999, request);

        Assert.That(result, Is.InstanceOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task UpdateRunProfileAsync_WithPartialUpdate_OnlyUpdatesProvidedFields()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Original Name",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100,
            FilePath = "/data/original.csv"
        };
        var request = new UpdateRunProfileRequest
        {
            Name = "Updated Name"
            // PageSize and FilePath not set — should remain unchanged
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request) as OkObjectResult;
        var dto = result?.Value as RunProfileDto;

        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Name, Is.EqualTo("Updated Name"));
        Assert.That(dto.PageSize, Is.EqualTo(100));
        Assert.That(dto.FilePath, Is.EqualTo("/data/original.csv"));
    }

    [Test]
    public async Task UpdateRunProfileAsync_CallsRepositoryUpdateAsync()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Test Profile",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { Name = "Updated" };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        _mockConnectedSystemRepo.Verify(
            r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp => rp.Name == "Updated")),
            Times.Once);
    }

    [Test]
    public async Task UpdateRunProfileAsync_WithInvalidPartitionId_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Test Profile",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { PartitionId = 999 };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemPartitionsAsync(It.IsAny<ConnectedSystem>()))
            .ReturnsAsync(new List<ConnectedSystemPartition>());

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task UpdateRunProfileAsync_VerifyImportContentHashesTrueOnNonFullImportRunProfile_ReturnsBadRequestAsync()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Delta Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.DeltaImport,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { VerifyImportContentHashes = true };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task UpdateRunProfileAsync_VerifyImportContentHashesOmitted_LeavesExistingValueUnchangedAsync()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Full Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100,
            VerifyImportContentHashes = true
        };
        var request = new UpdateRunProfileRequest { Name = "Renamed" }; // VerifyImportContentHashes not set

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = ((OkObjectResult)result).Value as RunProfileDto;
        Assert.That(dto!.VerifyImportContentHashes, Is.True, "an omitted field must leave the existing value unchanged.");
    }

    #endregion

    #region UpdateRunProfileAsync tests (Run Profile Safeguards, #1618)

    [Test]
    public async Task UpdateRunProfileAsync_SafeguardsPresent_ReplacesAllThreeMembers()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Export",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.Export,
            PageSize = 100,
            MaxCreates = 1,
            MaxUpdates = 2,
            MaxDeletes = 3
        };
        // Replace-all: MaxCreates cleared (null), MaxUpdates changed, MaxDeletes left set to a new value.
        var request = new UpdateRunProfileRequest
        {
            Safeguards = new RunProfileSafeguardsDto { MaxCreates = null, MaxUpdates = 20, MaxDeletes = 30 }
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = ((OkObjectResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Safeguards.MaxCreates, Is.Null, "a null member clears the limit");
        Assert.That(dto.Safeguards.MaxUpdates, Is.EqualTo(20));
        Assert.That(dto.Safeguards.MaxDeletes, Is.EqualTo(30));
    }

    [Test]
    public async Task UpdateRunProfileAsync_SafeguardsAbsent_LeavesAllThreeMembersUnchanged()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Export",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.Export,
            PageSize = 100,
            MaxCreates = 1,
            MaxUpdates = 2,
            MaxDeletes = 3
        };
        var request = new UpdateRunProfileRequest { Name = "Renamed" }; // Safeguards not set

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = ((OkObjectResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Safeguards.MaxCreates, Is.EqualTo(1));
        Assert.That(dto.Safeguards.MaxUpdates, Is.EqualTo(2));
        Assert.That(dto.Safeguards.MaxDeletes, Is.EqualTo(3));
    }

    [Test]
    public async Task UpdateRunProfileAsync_SafeguardsOnNonExportRunProfile_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Delta Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.DeltaImport,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { Safeguards = new RunProfileSafeguardsDto { MaxDeletes = 10 } };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task UpdateRunProfileAsync_FilePathOnExportRunProfile_ReturnsBadRequestAsync()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Export",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.Export
        };
        var request = new UpdateRunProfileRequest { FilePath = "/connector-files/export.csv" };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task UpdateRunProfileAsync_NegativeSafeguardValue_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Export",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.Export,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { Safeguards = new RunProfileSafeguardsDto { MaxCreates = -5 } };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task UpdateRunProfileAsync_SafeguardsPresent_ReplacesDeletionDetectionMembersToo()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Full Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100,
            MaxDetectedDeletions = 500,
            MaxDetectedDeletionsPercent = 10
        };
        // Replace-all: MaxDetectedDeletions cleared (null), MaxDetectedDeletionsPercent changed.
        var request = new UpdateRunProfileRequest
        {
            Safeguards = new RunProfileSafeguardsDto { MaxDetectedDeletions = null, MaxDetectedDeletionsPercent = 25 }
        };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = ((OkObjectResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.Safeguards.MaxDetectedDeletions, Is.Null, "a null member clears the limit");
        Assert.That(dto.Safeguards.MaxDetectedDeletionsPercent, Is.EqualTo(25));
    }

    [Test]
    public async Task UpdateRunProfileAsync_DeletionDetectionSafeguardsOnNonImportRunProfile_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Export",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.Export,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { Safeguards = new RunProfileSafeguardsDto { MaxDetectedDeletions = 10 } };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task UpdateRunProfileAsync_MaxDetectedDeletionsPercentBelowZero_ReturnsBadRequest()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var connectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "Test System" };
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Full Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { Safeguards = new RunProfileSafeguardsDto { MaxDetectedDeletionsPercent = -1 } };

        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    #endregion

    #region Allow Object Type Changes (#2049)

    /// <summary>
    /// A Connected System whose Connector supports every Run Type, so a refusal can only come from the setting
    /// under test rather than from the Connector being unable to run the profile at all.
    /// </summary>
    private static ConnectedSystem BuildSystemSupportingEveryRunType(int connectedSystemId) => new()
    {
        Id = connectedSystemId,
        Name = "Contoso AD",
        ConnectorDefinition = new ConnectorDefinition
        {
            Name = "Test Connector",
            SupportsFullImport = true,
            SupportsDeltaImport = true,
            SupportsExport = true,
            ExternalIdsUniqueAcrossObjectTypes = true
        }
    };

    private static string? ErrorMessageOf(IActionResult result) =>
        ((result as BadRequestObjectResult)?.Value as ApiErrorResponse)?.Message;

    [TestCase(ConnectedSystemRunType.DeltaImport)]
    [TestCase(ConnectedSystemRunType.FullSynchronisation)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation)]
    [TestCase(ConnectedSystemRunType.Export)]
    public async Task CreateRunProfileAsync_AllowObjectTypeChangesOnNonFullImport_ReturnsBadRequestNamingTheFieldAsync(ConnectedSystemRunType runType)
    {
        var connectedSystemId = 1;
        var request = new CreateRunProfileRequest
        {
            Name = "Not a Full Import",
            RunType = runType,
            AllowObjectTypeChanges = true
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(connectedSystemId));

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        Assert.That(ErrorMessageOf(result), Does.Contain(nameof(ConnectedSystemRunProfile.AllowObjectTypeChanges)),
            "the refusal must name the setting that caused it, not a generic Connector or Run Type error");
        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task CreateRunProfileAsync_AllowObjectTypeChangesOnFullImport_PersistsAndRoundTripsAsync()
    {
        var connectedSystemId = 1;
        var request = new CreateRunProfileRequest
        {
            Name = "Full Import (Object Type changes)",
            RunType = ConnectedSystemRunType.FullImport,
            AllowObjectTypeChanges = true
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(connectedSystemId));
        _mockConnectedSystemRepo.Setup(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()))
            .Callback<ConnectedSystemRunProfile>(rp => rp.Id = 42)
            .Returns(Task.CompletedTask);

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        var dto = ((CreatedAtRouteResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.AllowObjectTypeChanges, Is.True, "the DTO must round-trip AllowObjectTypeChanges");
        _mockConnectedSystemRepo.Verify(
            r => r.CreateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp => rp.AllowObjectTypeChanges)),
            Times.Once);
    }

    [Test]
    public async Task CreateRunProfileAsync_AllowObjectTypeChangesOmitted_CreatesRunProfileThatRefusesObjectTypeChangesAsync()
    {
        var connectedSystemId = 1;
        var request = new CreateRunProfileRequest { Name = "Full Import", RunType = ConnectedSystemRunType.FullImport };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(connectedSystemId));

        var result = await _controller.CreateRunProfileAsync(connectedSystemId, request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        _mockConnectedSystemRepo.Verify(
            r => r.CreateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp => !rp.AllowObjectTypeChanges)),
            Times.Once);
    }

    [TestCase(ConnectedSystemRunType.DeltaImport)]
    [TestCase(ConnectedSystemRunType.FullSynchronisation)]
    [TestCase(ConnectedSystemRunType.DeltaSynchronisation)]
    [TestCase(ConnectedSystemRunType.Export)]
    public async Task UpdateRunProfileAsync_AllowObjectTypeChangesOnNonFullImportWithoutSafeguards_ReturnsBadRequestNamingTheFieldAsync(ConnectedSystemRunType runType)
    {
        // No Safeguards object in the request: the Run Type rule must be applied whatever else the request carries.
        var connectedSystemId = 1;
        var runProfileId = 10;
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Not a Full Import",
            ConnectedSystemId = connectedSystemId,
            RunType = runType,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { AllowObjectTypeChanges = true };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(connectedSystemId));
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        Assert.That(ErrorMessageOf(result), Does.Contain(nameof(ConnectedSystemRunProfile.AllowObjectTypeChanges)));
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task UpdateRunProfileAsync_AllowObjectTypeChangesFalseOnNonFullImport_IsAcceptedAsync()
    {
        // Switching the setting off is never invalid, so a script that sends false to every Run Profile succeeds.
        var connectedSystemId = 1;
        var runProfileId = 10;
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Delta Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.DeltaImport,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { AllowObjectTypeChanges = false };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(connectedSystemId));
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
    }

    [Test]
    public async Task UpdateRunProfileAsync_AllowObjectTypeChangesTrueOnFullImport_PersistsAsync()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Full Import",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100
        };
        var request = new UpdateRunProfileRequest { AllowObjectTypeChanges = true };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(connectedSystemId));
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = ((OkObjectResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.AllowObjectTypeChanges, Is.True);
        _mockConnectedSystemRepo.Verify(
            r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp => rp.AllowObjectTypeChanges)),
            Times.Once);
    }

    [Test]
    public async Task UpdateRunProfileAsync_AllowObjectTypeChangesFalse_SwitchesItOffAsync()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Full Import (Object Type changes)",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100,
            AllowObjectTypeChanges = true
        };
        var request = new UpdateRunProfileRequest { AllowObjectTypeChanges = false };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(connectedSystemId));
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        _mockConnectedSystemRepo.Verify(
            r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp => !rp.AllowObjectTypeChanges)),
            Times.Once);
    }

    [Test]
    public async Task UpdateRunProfileAsync_AllowObjectTypeChangesOmitted_LeavesExistingValueUnchangedAsync()
    {
        var connectedSystemId = 1;
        var runProfileId = 10;
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Full Import (Object Type changes)",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100,
            AllowObjectTypeChanges = true
        };
        var request = new UpdateRunProfileRequest { Name = "Renamed" }; // AllowObjectTypeChanges not set
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(connectedSystemId));
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfile> { runProfile });

        var result = await _controller.UpdateRunProfileAsync(connectedSystemId, runProfileId, request);

        Assert.That(result, Is.InstanceOf<OkObjectResult>());
        var dto = ((OkObjectResult)result).Value as RunProfileDto;
        Assert.That(dto, Is.Not.Null);
        Assert.That(dto!.AllowObjectTypeChanges, Is.True, "an omitted field must leave the existing value unchanged");
    }

    #endregion

    #region Enabled state (#2740)

    private ConnectedSystemRunProfile SetUpOneRunProfile(int connectedSystemId, int runProfileId, bool enabled = true,
        ConnectedSystemRunProfileDisabledReason? reason = null, string? disabledPartitionName = null)
    {
        var runProfile = new ConnectedSystemRunProfile
        {
            Id = runProfileId,
            Name = "Full Import (Glitterband)",
            ConnectedSystemId = connectedSystemId,
            RunType = ConnectedSystemRunType.FullImport,
            PageSize = 100,
            Enabled = enabled,
            DisabledReason = reason,
            DisabledPartitionName = disabledPartitionName
        };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(connectedSystemId, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(connectedSystemId));
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfilesAsync(connectedSystemId))
            .ReturnsAsync(() => new List<ConnectedSystemRunProfile> { runProfile });
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfileEnabledStateAsync(runProfileId))
            .ReturnsAsync(new JIM.Models.Staging.DTOs.ConnectedSystemRunProfileEnabledState(enabled, reason, disabledPartitionName));
        return runProfile;
    }

    [Test]
    public async Task GetRunProfilesAsync_DisabledRunProfile_ReturnsItsStateAndWhyAsync()
    {
        SetUpOneRunProfile(1, 10, enabled: false, ConnectedSystemRunProfileDisabledReason.PartitionRemoved, "dc=glitterband,dc=local");

        var result = await _controller.GetRunProfilesAsync(1) as OkObjectResult;
        var dto = (result?.Value as IEnumerable<RunProfileDto>)?.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto, Is.Not.Null);
            Assert.That(dto!.Enabled, Is.False);
            Assert.That(dto!.DisabledReason, Is.EqualTo(ConnectedSystemRunProfileDisabledReason.PartitionRemoved));
            Assert.That(dto!.DisabledPartitionName, Is.EqualTo("dc=glitterband,dc=local"));
        }
    }

    [Test]
    public async Task UpdateRunProfileAsync_EnabledFalse_DisablesItAsync()
    {
        SetUpOneRunProfile(1, 10);

        var result = await _controller.UpdateRunProfileAsync(1, 10, new UpdateRunProfileRequest { Enabled = false });

        var dto = (result as OkObjectResult)?.Value as RunProfileDto;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto?.Enabled, Is.False);
            Assert.That(dto?.DisabledReason, Is.EqualTo(ConnectedSystemRunProfileDisabledReason.Manual), "disabled by hand");
        }
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp => !rp.Enabled)), Times.Once);
    }

    [Test]
    public async Task UpdateRunProfileAsync_EnablingOneARemovedPartitionDisabledWithNoScope_ReturnsBadRequestNamingTheRemedyAsync()
    {
        SetUpOneRunProfile(1, 10, enabled: false, ConnectedSystemRunProfileDisabledReason.PartitionRemoved, "dc=glitterband,dc=local");

        var result = await _controller.UpdateRunProfileAsync(1, 10, new UpdateRunProfileRequest { Enabled = true });

        var error = (result as BadRequestObjectResult)?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Does.Contain("choose the partition it reads, or choose all selected partitions"),
            "re-enabling must say what it reads, and the refusal says how");
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task UpdateRunProfileAsync_EnablingOneARemovedPartitionDisabledForAllSelectedPartitions_EnablesItAsync()
    {
        SetUpOneRunProfile(1, 10, enabled: false, ConnectedSystemRunProfileDisabledReason.PartitionRemoved, "dc=glitterband,dc=local");

        var result = await _controller.UpdateRunProfileAsync(1, 10, new UpdateRunProfileRequest { Enabled = true, AllSelectedPartitions = true });

        var dto = (result as OkObjectResult)?.Value as RunProfileDto;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dto?.Enabled, Is.True);
            Assert.That(dto?.DisabledReason, Is.Null);
            Assert.That(dto?.PartitionName, Is.Null, "it reads every selected partition");
        }
    }

    [Test]
    public async Task UpdateRunProfileAsync_PartitionIdAndAllSelectedPartitions_ReturnsBadRequestAsync()
    {
        SetUpOneRunProfile(1, 10);

        var result = await _controller.UpdateRunProfileAsync(1, 10, new UpdateRunProfileRequest { PartitionId = 2, AllSelectedPartitions = true });

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task ExecuteRunProfileAsync_DisabledRunProfile_ReturnsBadRequestSayingWhyAsync()
    {
        var runProfile = SetUpOneRunProfile(1, 10, enabled: false, ConnectedSystemRunProfileDisabledReason.Manual);

        var result = await _controller.ExecuteRunProfileAsync(1, 10);

        var error = (result as BadRequestObjectResult)?.Value as ApiErrorResponse;
        Assert.That(error?.Message, Is.EqualTo(RunProfileEnablement.DescribeRunRefusal(runProfile)));
    }

    #endregion

    #region Unique names (#3269)

    /// <summary>
    /// Gives Connected System <paramref name="connectedSystemId"/> the Run Profiles the name check reads.
    /// </summary>
    private void SetUpRunProfileNames(int connectedSystemId, params (int Id, string Name)[] runProfiles) =>
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemRunProfileNamesAsync(connectedSystemId))
            .ReturnsAsync(runProfiles.Select(rp => new JIM.Models.Staging.DTOs.ConnectedSystemRunProfileName(rp.Id, rp.Name)).ToList());

    [TestCase("Full Import")]
    [TestCase("full import")]
    [TestCase(" FULL IMPORT ")]
    public async Task CreateRunProfileAsync_NameTakenOnTheConnectedSystem_ReturnsConflictNamingTheClashAsync(string name)
    {
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(1, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(1));
        SetUpRunProfileNames(1, (10, "Full Import"));

        var result = await _controller.CreateRunProfileAsync(1, new CreateRunProfileRequest { Name = name, RunType = ConnectedSystemRunType.FullImport });

        var error = (result as ConflictObjectResult)?.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ConflictObjectResult>());
            Assert.That(error?.Code, Is.EqualTo("CONFLICT"));
            Assert.That(error?.Message, Does.StartWith("'Contoso AD' already has a Run Profile named 'Full Import'."),
                "the refusal names the Connected System and the Run Profile that already has the name");
        }
        _mockConnectedSystemRepo.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [Test]
    public async Task CreateRunProfileAsync_NameFree_CreatesAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(1, It.IsAny<bool>()))
            .ReturnsAsync(BuildSystemSupportingEveryRunType(1));
        SetUpRunProfileNames(1, (10, "Full Import"));

        var result = await _controller.CreateRunProfileAsync(1, new CreateRunProfileRequest { Name = "Delta Import", RunType = ConnectedSystemRunType.DeltaImport });

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
    }

    [TestCase("Delta Import")]
    [TestCase("delta import")]
    public async Task UpdateRunProfileAsync_RenamedToAnotherRunProfilesName_ReturnsConflictAsync(string name)
    {
        SetUpOneRunProfile(1, 10);
        SetUpRunProfileNames(1, (10, "Full Import (Glitterband)"), (11, "Delta Import"));

        var result = await _controller.UpdateRunProfileAsync(1, 10, new UpdateRunProfileRequest { Name = name });

        var error = (result as ConflictObjectResult)?.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ConflictObjectResult>());
            Assert.That(error?.Code, Is.EqualTo("CONFLICT"));
            Assert.That(error?.Message, Does.StartWith("'Contoso AD' already has a Run Profile named 'Delta Import'."));
        }
        _mockConnectedSystemRepo.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
    }

    [TestCase("Full Import (Glitterband)")]
    [TestCase("FULL IMPORT (GLITTERBAND)")]
    public async Task UpdateRunProfileAsync_KeepingItsOwnNameOrChangingOnlyItsCase_UpdatesAsync(string name)
    {
        SetUpOneRunProfile(1, 10);
        SetUpRunProfileNames(1, (10, "Full Import (Glitterband)"), (11, "Delta Import"));

        var result = await _controller.UpdateRunProfileAsync(1, 10, new UpdateRunProfileRequest { Name = name });

        Assert.That(((result as OkObjectResult)?.Value as RunProfileDto)?.Name, Is.EqualTo(name));
    }

    #endregion
}
