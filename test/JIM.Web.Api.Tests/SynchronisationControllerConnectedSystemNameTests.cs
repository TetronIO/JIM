// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using JIM.Application;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Utility;
using JIM.Web.Controllers.Api;
using JIM.Web.Models.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace JIM.Web.Api.Tests;

/// <summary>
/// The REST API answers a Connected System name another Connected System already has, ignoring case and surrounding
/// spaces, with 409 Conflict naming the clash (#3271), on create and on rename.
/// </summary>
[TestFixture]
public class SynchronisationControllerConnectedSystemNameTests
{
    private Mock<IConnectedSystemRepository> _connectedSystems = null!;
    private JimApplication _application = null!;
    private SynchronisationController _controller = null!;

    [SetUp]
    public void SetUp()
    {
        var repository = new Mock<IRepository>();
        _connectedSystems = new Mock<IConnectedSystemRepository>();
        var activities = new Mock<IActivityRepository>();
        var apiKeys = new Mock<IApiKeyRepository>();
        repository.Setup(r => r.ConnectedSystems).Returns(_connectedSystems.Object);
        repository.Setup(r => r.Activity).Returns(activities.Object);
        repository.Setup(r => r.ApiKeys).Returns(apiKeys.Object);
        repository.Setup(r => r.ServiceSettings).Returns(new Mock<IServiceSettingsRepository>().Object);
        activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        activities.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);

        var apiKeyId = Guid.NewGuid();
        apiKeys.Setup(r => r.GetByIdAsync(apiKeyId)).ReturnsAsync(new JIM.Models.Security.ApiKey { Id = apiKeyId, Name = "TestApiKey" });

        _connectedSystems.Setup(r => r.GetConnectedSystemIdsAndNamesAsync())
            .ReturnsAsync(new List<NamedItem<int>> { new(1, "Panoply Directory"), new(2, "Glitterband Finance") });
        _connectedSystems.Setup(r => r.GetConnectorDefinitionAsync(It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync(() => new ConnectorDefinition
            {
                Id = 5,
                Name = "Test Connector",
                Settings = [new ConnectorDefinitionSetting { Name = "Host", Type = ConnectedSystemSettingType.String }]
            });

        _application = new JimApplication(repository.Object);
        _controller = new SynchronisationController(new Mock<ILogger<SynchronisationController>>().Object, _application,
            new DynamicExpressoEvaluator(), new Mock<ICredentialProtectionService>().Object);

        var claims = new List<Claim>
        {
            new("auth_method", "api_key"),
            new(ClaimTypes.NameIdentifier, apiKeyId.ToString()),
            new(ClaimTypes.Name, "TestApiKey")
        };
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey")) }
        };
    }

    [TearDown]
    public void TearDown() => _application.Dispose();

    [TestCase("Panoply Directory")]
    [TestCase(" panoply DIRECTORY ")]
    public async Task CreateConnectedSystemAsync_NameTaken_ReturnsConflictNamingTheClashAsync(string name)
    {
        var result = await _controller.CreateConnectedSystemAsync(new CreateConnectedSystemRequest { Name = name, ConnectorDefinitionId = 5 });

        var error = (result as ConflictObjectResult)?.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ConflictObjectResult>());
            Assert.That(error?.Message, Does.StartWith("There is already a Connected System named 'Panoply Directory'."));
            _connectedSystems.Verify(r => r.CreateConnectedSystemAsync(It.IsAny<ConnectedSystem>()), Times.Never);
        }
    }

    [Test]
    public async Task UpdateConnectedSystemAsync_RenamedToAnotherConnectedSystemsName_ReturnsConflictAsync()
    {
        _connectedSystems.Setup(r => r.GetConnectedSystemAsync(2, It.IsAny<bool>())).ReturnsAsync(ExistingConnectedSystem(2, "Glitterband Finance"));

        var result = await _controller.UpdateConnectedSystemAsync(2, new UpdateConnectedSystemRequest { Name = "PANOPLY DIRECTORY" });

        var error = (result as ConflictObjectResult)?.Value as ApiErrorResponse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ConflictObjectResult>());
            Assert.That(error?.Message, Does.StartWith("There is already a Connected System named 'Panoply Directory'."));
            _connectedSystems.Verify(r => r.UpdateConnectedSystemAsync(It.IsAny<ConnectedSystem>()), Times.Never);
        }
    }

    [Test]
    public async Task UpdateConnectedSystemAsync_ChangingOnlyTheCaseOfItsOwnName_SavesAsync()
    {
        _connectedSystems.Setup(r => r.GetConnectedSystemAsync(2, It.IsAny<bool>())).ReturnsAsync(ExistingConnectedSystem(2, "Glitterband Finance"));

        var result = await _controller.UpdateConnectedSystemAsync(2, new UpdateConnectedSystemRequest { Name = "GLITTERBAND FINANCE" });

        Assert.That(result, Is.InstanceOf<OkObjectResult>(), ((result as ObjectResult)?.Value as ApiErrorResponse)?.Message);
        _connectedSystems.Verify(r => r.UpdateConnectedSystemAsync(It.Is<ConnectedSystem>(cs => cs.Name == "GLITTERBAND FINANCE")), Times.Once);
    }

    private static ConnectedSystem ExistingConnectedSystem(int id, string name) => new()
    {
        Id = id,
        Name = name,
        ConnectorDefinition = new ConnectorDefinition { Id = 5, Name = "Test Connector" },
        SettingValues = [new ConnectedSystemSettingValue { Id = 1, Setting = new ConnectorDefinitionSetting { Id = 1, Name = "Host", Type = ConnectedSystemSettingType.String }, StringValue = "ldap.panoply.local" }]
    };
}
