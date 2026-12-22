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
using JIM.Application.Services;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using JIM.Models.Logic.DTOs;

namespace JIM.Web.Api.Tests;

/// <summary>
/// Tests for the CreateSyncRuleAsync endpoint. Covers persistence of the
/// optional Description field on newly created Synchronisation Rules.
/// </summary>
[TestFixture]
public class SynchronisationControllerCreateSyncRuleTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepo = null!;
    private Mock<IMetaverseRepository> _mockMetaverseRepo = null!;
    private Mock<IActivityRepository> _mockActivityRepo = null!;
    private Mock<IApiKeyRepository> _mockApiKeyRepo = null!;
    private Mock<ILogger<SynchronisationController>> _mockLogger = null!;
    private Mock<ICredentialProtectionService> _mockCredentialProtection = null!;
    private IExpressionEvaluator _expressionEvaluator = null!;
    private JimApplication _application = null!;
    private SynchronisationController _controller = null!;

    [SetUp]
    public void SetUp()
    {
        _mockRepository = new Mock<IRepository>();
        _mockConnectedSystemRepo = new Mock<IConnectedSystemRepository>();
        // Saving an export rule reads the other export rules for its Metaverse Object Type (#2820's overlap warning).
        _mockConnectedSystemRepo.Setup(r => r.GetSyncRuleHeadersAsync(It.IsAny<int?>(), It.IsAny<SyncRuleDirection?>()))
            .ReturnsAsync(() => new List<SyncRuleHeader>());
        _mockMetaverseRepo = new Mock<IMetaverseRepository>();
        _mockActivityRepo = new Mock<IActivityRepository>();
        _mockApiKeyRepo = new Mock<IApiKeyRepository>();
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepo.Object);
        _mockRepository.Setup(r => r.Metaverse).Returns(_mockMetaverseRepo.Object);
        _mockMetaverseRepo.StubExportReviewReads();
        _mockConnectedSystemRepo.StubConfigurationChangeSynchronisationReads();
        // Configuration change capture reads the setting that turns it on, and the configuration test cases covering what a
        // save changes: without them the capture cannot compare anything and every save is recorded.
        _mockRepository.Setup(r => r.ServiceSettings).Returns(new InMemoryServiceSettingsRepository());
        _mockRepository.Setup(r => r.ConfigurationTests).Returns(new EmptyConfigurationTestRepository());
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepo.Object);
        _mockRepository.Setup(r => r.ApiKeys).Returns(_mockApiKeyRepo.Object);
        _mockLogger = new Mock<ILogger<SynchronisationController>>();
        _mockCredentialProtection = new Mock<ICredentialProtectionService>();
        _expressionEvaluator = new DynamicExpressoEvaluator();
        // A sync repository is passed, as every host passes one: saving an export Synchronisation Rule checks the export
        // queue for changes the save left without authority, which reads through it. An empty in-memory store finds nothing.
        _application = new JimApplication(_mockRepository.Object, syncRepository: new JIM.InMemoryData.SyncRepository());
        _controller = new SynchronisationController(_mockLogger.Object, _application, _expressionEvaluator, _mockCredentialProtection.Object);

        var apiKeyId = Guid.NewGuid();
        var apiKey = new JIM.Models.Security.ApiKey
        {
            Id = apiKeyId,
            Name = "TestApiKey",
            KeyHash = "test-hash",
            KeyPrefix = "test",
            IsEnabled = true,
            Created = DateTime.UtcNow
        };
        _mockApiKeyRepo.Setup(r => r.GetByIdAsync(apiKeyId)).ReturnsAsync(apiKey);

        var claims = new List<Claim>
        {
            new("auth_method", "api_key"),
            new(ClaimTypes.NameIdentifier, apiKeyId.ToString()),
            new(ClaimTypes.Name, "TestApiKey")
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };

        // Common arrangement for a valid create request: the Connected System, its object
        // types and the Metaverse Object Type all resolve successfully.
        var connectedSystem = new ConnectedSystem { Id = 100, Name = "Test CS", ObjectMatchingRuleMode = ObjectMatchingRuleMode.ConnectedSystem };
        var csObjectType = new ConnectedSystemObjectType { Id = 200, Name = "user" };
        var mvObjectType = new MetaverseObjectType { Id = 300, Name = "User" };
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemCoreAsync(100, It.IsAny<bool>())).ReturnsAsync(connectedSystem);
        _mockConnectedSystemRepo.Setup(r => r.GetObjectTypesAsync(100)).ReturnsAsync([csObjectType]);
        _mockMetaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(300, It.IsAny<bool>())).ReturnsAsync(mvObjectType);
        _mockActivityRepo.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _mockActivityRepo.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);

        // Capture the created Synchronisation Rule and serve it back to the controller's
        // post-create retrieval so CreatedAtRoute can build the response header.
        SyncRule? createdSyncRule = null;
        _mockConnectedSystemRepo.Setup(r => r.CreateSyncRuleAsync(It.IsAny<SyncRule>()))
            .Callback<SyncRule>(sr => createdSyncRule = sr)
            .Returns(Task.CompletedTask);
        _mockConnectedSystemRepo.Setup(r => r.GetSyncRuleAsync(It.IsAny<int>())).ReturnsAsync(() => createdSyncRule);
    }

    private static CreateSyncRuleRequest BuildCreateRequest()
    {
        return new CreateSyncRuleRequest
        {
            Name = "Import Rule",
            ConnectedSystemId = 100,
            ConnectedSystemObjectTypeId = 200,
            MetaverseObjectTypeId = 300,
            Direction = SyncRuleDirection.Import
        };
    }

    [Test]
    public async Task CreateSyncRuleAsync_WithDescription_PersistsValue()
    {
        var request = BuildCreateRequest();
        request.Description = "Flows HR user data into the Metaverse.";

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(
            It.Is<SyncRule>(sr => sr.Description == "Flows HR user data into the Metaverse.")), Times.Once);
    }

    [Test]
    public async Task CreateSyncRuleAsync_WithoutDescription_LeavesDescriptionNull()
    {
        var request = BuildCreateRequest();

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(
            It.Is<SyncRule>(sr => sr.Description == null)), Times.Once);
    }

    [Test]
    public async Task CreateSyncRuleAsync_WithOutboundDeprovisionActionDelete_PersistsValue()
    {
        var request = BuildCreateRequest();
        request.Direction = SyncRuleDirection.Export;
        request.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(
            It.Is<SyncRule>(sr => sr.OutboundDeprovisionAction == OutboundDeprovisionAction.Delete)), Times.Once);
    }

    [Test]
    public async Task CreateSyncRuleAsync_ExportRuleWithoutOutboundOutOfScopeAction_DefaultsToRecallValuesAsync()
    {
        var request = BuildCreateRequest();
        request.Direction = SyncRuleDirection.Export;

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(
            It.Is<SyncRule>(sr => sr.OutboundOutOfScopeAction == OutboundOutOfScopeAction.RecallValues)), Times.Once);
    }

    [Test]
    public async Task CreateSyncRuleAsync_ExportRuleWithLeaveValues_PersistsValueAsync()
    {
        var request = BuildCreateRequest();
        request.Direction = SyncRuleDirection.Export;
        request.OutboundOutOfScopeAction = OutboundOutOfScopeAction.LeaveValues;

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(
            It.Is<SyncRule>(sr => sr.OutboundOutOfScopeAction == OutboundOutOfScopeAction.LeaveValues)), Times.Once);
    }

    [TestCase(null, true)]
    [TestCase(false, false)]
    public async Task CreateSyncRuleAsync_ExportRule_ReEnablesOnReturnUnlessToldNotToAsync(bool? requested, bool expected)
    {
        var request = BuildCreateRequest();
        request.Direction = SyncRuleDirection.Export;
        request.ReEnableOnReturn = requested;

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(It.Is<SyncRule>(sr => sr.ReEnableOnReturn == expected)), Times.Once);
    }

    [Test]
    public async Task CreateSyncRuleAsync_ImportRuleWithReEnableOnReturn_ReturnsBadRequestAsync()
    {
        var request = BuildCreateRequest();
        request.ReEnableOnReturn = true;

        Assert.That(await _controller.CreateSyncRuleAsync(request), Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task CreateSyncRuleAsync_ImportRuleWithOutboundOutOfScopeAction_ReturnsBadRequestAsync()
    {
        var request = BuildCreateRequest();
        request.OutboundOutOfScopeAction = OutboundOutOfScopeAction.LeaveValues;

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(It.IsAny<SyncRule>()), Times.Never);
    }

    [Test]
    public async Task CreateSyncRuleAsync_ImportRuleWithRemainJoined_PersistsValueAsync()
    {
        // The import rule's own Out-of-Scope Action could only be set by an update until #2826.
        var request = BuildCreateRequest();
        request.InboundOutOfScopeAction = InboundOutOfScopeAction.RemainJoined;

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(
            It.Is<SyncRule>(sr => sr.InboundOutOfScopeAction == InboundOutOfScopeAction.RemainJoined)), Times.Once);
    }

    [Test]
    public async Task CreateSyncRuleAsync_ExportRuleWithInboundOutOfScopeAction_ReturnsBadRequestAsync()
    {
        var request = BuildCreateRequest();
        request.Direction = SyncRuleDirection.Export;
        request.InboundOutOfScopeAction = InboundOutOfScopeAction.RemainJoined;

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task CreateSyncRuleAsync_WithoutOutboundDeprovisionAction_DefaultsToDisconnect()
    {
        var request = BuildCreateRequest();
        request.Direction = SyncRuleDirection.Export;

        var result = await _controller.CreateSyncRuleAsync(request);

        Assert.That(result, Is.InstanceOf<CreatedAtRouteResult>());
        _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(
            It.Is<SyncRule>(sr => sr.OutboundDeprovisionAction == OutboundDeprovisionAction.Disconnect)), Times.Once);
    }
    [Test]
    public async Task CreateSyncRuleAsync_ProjectingRuleFromUnlistedSystem_ReturnsDeletionSourceWarningAsync()
    {
        // #1256: a new projecting rule into a type deleted When Authoritative Source Disconnected, from a system that is
        // not one of its authoritative sources, is reported on the create response.
        var mvObjectType = new MetaverseObjectType
        {
            Id = 300,
            Name = "User",
            DeletionRule = MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected,
            DeletionTriggerConnectedSystemIds = [1]
        };
        _mockMetaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(300, It.IsAny<bool>())).ReturnsAsync(mvObjectType);
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemNamesAsync())
            .ReturnsAsync(new Dictionary<int, string> { [1] = "HR", [100] = "Test CS" });
        var request = BuildCreateRequest();
        request.ProjectToMetaverse = true;

        var result = await _controller.CreateSyncRuleAsync(request) as CreatedAtRouteResult;

        var response = result?.Value as SyncRuleSaveResponse;
        Assert.That(response, Is.Not.Null, "the create response carries the save's warnings, as the update response does");
        Assert.That(response!.DeletionSourceWarning, Does.Contain("Test CS").And.Contain("HR"));
    }

    [Test]
    public async Task CreateSyncRuleAsync_JoinOnlyRule_ReturnsNoDeletionSourceWarningAsync()
    {
        var mvObjectType = new MetaverseObjectType
        {
            Id = 300,
            Name = "User",
            DeletionRule = MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected,
            DeletionTriggerConnectedSystemIds = [1]
        };
        _mockMetaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(300, It.IsAny<bool>())).ReturnsAsync(mvObjectType);
        var request = BuildCreateRequest();
        request.ProjectToMetaverse = false;

        var result = await _controller.CreateSyncRuleAsync(request) as CreatedAtRouteResult;

        var response = result?.Value as SyncRuleSaveResponse;
        Assert.That(response, Is.Not.Null);
        Assert.That(response!.DeletionSourceWarning, Is.Null, "a join-only contributor is the normal pattern and is never flagged");
    }

    [Test]
    public async Task CreateSyncRuleAsync_EnabledImportRule_ReportsTheTypeItRecordedWithItsCostAsync()
    {
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemObjectCountAsync(100, 200, null)).ReturnsAsync(2_500);
        // The response names the system and the type, which the saved rule does not carry once it has been created.
        _mockConnectedSystemRepo.Setup(r => r.GetConnectedSystemHeaderAsync(100)).ReturnsAsync(new ConnectedSystemHeader { Id = 100, Name = "Test CS" });
        _mockConnectedSystemRepo.Setup(r => r.GetObjectTypeAsync(200)).ReturnsAsync(new ConnectedSystemObjectType { Id = 200, Name = "user", Selected = true });
        var request = BuildCreateRequest();
        request.Enabled = true;

        var actionResult = await _controller.CreateSyncRuleAsync(request);

        Assert.That(actionResult, Is.InstanceOf<CreatedAtRouteResult>(), ((actionResult as ObjectResult)?.Value as ApiErrorResponse)?.Message);
        var response = (actionResult as CreatedAtRouteResult)?.Value as SyncRuleSaveResponse;
        Assert.That(response, Is.Not.Null);
        var awaiting = response!.AwaitingSynchronisation.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(awaiting.ConnectedSystemName, Is.EqualTo("Test CS"));
            Assert.That(awaiting.ObjectTypeName, Is.EqualTo("user"));
            Assert.That(awaiting.ObjectCount, Is.EqualTo(2_500), "a new rule reaches the objects that already exist");
            Assert.That(awaiting.EstimatedDuration, Is.Null, "the system has never completed a Full Synchronisation");
        }
    }

    [Test]
    public async Task CreateSyncRuleAsync_ImportRuleCreatedDisabled_ReportsNothingAwaitingSynchronisationAsync()
    {
        var request = BuildCreateRequest();
        request.Enabled = false;

        var result = await _controller.CreateSyncRuleAsync(request) as CreatedAtRouteResult;

        var response = result?.Value as SyncRuleSaveResponse;
        Assert.That(response, Is.Not.Null);
        Assert.That(response!.AwaitingSynchronisation, Is.Empty, "a rule created disabled applies to nothing until it is enabled");
    }

    [TestCase("Finance Export")]
    [TestCase(" finance EXPORT ")]
    public async Task CreateSyncRuleAsync_NameTaken_ReturnsConflictNamingTheClashAsync(string name)
    {
        // Synchronisation Rule names are unique across JIM, ignoring case and surrounding spaces (#3271).
        _mockConnectedSystemRepo.Setup(r => r.GetSyncRuleIdsAndNamesAsync())
            .ReturnsAsync(new List<JIM.Models.Utility.NamedItem<int>> { new(56, "Finance Export") });
        var request = BuildCreateRequest();
        request.Name = name;

        var result = await _controller.CreateSyncRuleAsync(request);

        var error = (result as ConflictObjectResult)?.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ConflictObjectResult>());
            Assert.That(error?.Message, Does.StartWith("There is already a Synchronisation Rule named 'Finance Export'."));
            _mockConnectedSystemRepo.Verify(r => r.CreateSyncRuleAsync(It.IsAny<SyncRule>()), Times.Never);
        }
    }
}
