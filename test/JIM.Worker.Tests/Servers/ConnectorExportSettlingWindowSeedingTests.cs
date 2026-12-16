// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Connectors;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Staging;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// The export settling window a Connector declares (#3210) is stored on its Connector Definition with its other
/// capabilities (#3217), so the Connector's page, the API and a configuration snapshot can show it. These tests cover
/// how it gets there: when the definition is first created, and, for an installation that predates the column, at the
/// first startup after upgrading, with nothing registered again.
/// </summary>
[TestFixture]
public class ConnectorExportSettlingWindowSeedingTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepository = null!;
    private Mock<IActivityRepository> _mockActivityRepository = null!;
    private Mock<IServiceSettingsRepository> _mockServiceSettingsRepository = null!;
    private JimApplication _application = null!;

    /// <summary>The Connector Definitions "in the database", by name.</summary>
    private Dictionary<string, ConnectorDefinition> _definitions = null!;

    /// <summary>The names of the Connector Definitions written back by an update, in order.</summary>
    private List<string> _updated = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();

        _definitions = new Dictionary<string, ConnectorDefinition>();
        _updated = [];

        _mockRepository = new Mock<IRepository>();
        _mockConnectedSystemRepository = new Mock<IConnectedSystemRepository>();
        _mockActivityRepository = new Mock<IActivityRepository>();
        _mockServiceSettingsRepository = new Mock<IServiceSettingsRepository>();
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepository.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepository.Object);
        _mockRepository.Setup(r => r.ServiceSettings).Returns(_mockServiceSettingsRepository.Object);

        // Creating and updating a definition both audit themselves, so the Activity plumbing has to answer.
        _mockActivityRepository.Setup(r => r.CreateActivityAsync(It.IsAny<JIM.Models.Activities.Activity>()))
            .Returns(Task.CompletedTask);
        _mockActivityRepository.Setup(r => r.UpdateActivityAsync(It.IsAny<JIM.Models.Activities.Activity>()))
            .Returns(Task.CompletedTask);
        _mockActivityRepository.Setup(r => r.GetMaxConfigurationChangeVersionAsync(It.IsAny<JIM.Models.Activities.ActivityTargetType>(), It.IsAny<int>()))
            .ReturnsAsync(0);

        // The sync goes on to reconcile the Connected Systems built on each definition; there are none here.
        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemsAsync()).ReturnsAsync(new List<ConnectedSystem>());

        _mockConnectedSystemRepository
            .Setup(r => r.GetConnectorDefinitionAsync(It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync((string name, bool _) => _definitions.GetValueOrDefault(name));
        _mockConnectedSystemRepository
            .Setup(r => r.GetConnectorDefinitionAsync(It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((int id, bool _) => _definitions.Values.FirstOrDefault(d => d.Id == id));
        _mockConnectedSystemRepository
            .Setup(r => r.CreateConnectorDefinitionAsync(It.IsAny<ConnectorDefinition>()))
            .Callback<ConnectorDefinition>(definition =>
            {
                definition.Id = _definitions.Count + 1;
                _definitions[definition.Name] = definition;
            })
            .Returns(Task.CompletedTask);
        _mockConnectedSystemRepository
            .Setup(r => r.UpdateConnectorDefinitionAsync(It.IsAny<ConnectorDefinition>()))
            .Callback<ConnectorDefinition>(definition => _updated.Add(definition.Name))
            .Returns(Task.CompletedTask);

        _application = new JimApplication(_mockRepository.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _application?.Dispose();
    }

    [Test]
    public async Task SyncBuiltInConnectorDefinitions_OnAFreshDatabase_StoresTheWindowForTheEntraIdConnectorAloneAsync()
    {
        await _application.Seeding.SyncBuiltInConnectorDefinitionsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_definitions[ConnectorConstants.GraphConnectorName].ExportSettlingWindow, Is.EqualTo(TimeSpan.FromMinutes(10)));
            Assert.That(_definitions[ConnectorConstants.LdapConnectorName].ExportSettlingWindow, Is.Null);
            Assert.That(_definitions[ConnectorConstants.FileConnectorName].ExportSettlingWindow, Is.Null);
            Assert.That(_definitions[ConnectorConstants.ScimClientConnectorName].ExportSettlingWindow, Is.Null);
            Assert.That(_definitions[ConnectorConstants.ScimServiceProviderConnectorName].ExportSettlingWindow, Is.Null);
            Assert.That(_definitions[ConnectorConstants.SqlConnectorName].ExportSettlingWindow, Is.Null);
        }
    }

    /// <summary>
    /// The upgrade: every Connector Definition already exists and is converged in every other respect, as it is on an
    /// installation that ran the release before this one, where the column did not exist. The migration adds the
    /// column empty; the startup pass that runs straight after it fills it from the Connector and writes that
    /// definition back, and no other.
    /// </summary>
    [Test]
    public async Task SyncBuiltInConnectorDefinitions_OnAnInstallationFromBeforeTheWindowWasStored_FillsItAtStartupAsync()
    {
        await _application.Seeding.SyncBuiltInConnectorDefinitionsAsync();
        foreach (var definition in _definitions.Values)
            definition.ExportSettlingWindow = null;
        _updated.Clear();

        await _application.Seeding.SyncBuiltInConnectorDefinitionsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_definitions[ConnectorConstants.GraphConnectorName].ExportSettlingWindow, Is.EqualTo(TimeSpan.FromMinutes(10)));
            Assert.That(_updated, Is.EqualTo(new[] { ConnectorConstants.GraphConnectorName }),
                "only the Entra ID Connector's definition declares a window, so only it is written back");
        }
    }

    [Test]
    public async Task SyncBuiltInConnectorDefinitions_OnceTheWindowIsStored_WritesNothingAtTheNextStartupAsync()
    {
        await _application.Seeding.SyncBuiltInConnectorDefinitionsAsync();
        _updated.Clear();

        await _application.Seeding.SyncBuiltInConnectorDefinitionsAsync();

        Assert.That(_updated, Is.Empty);
    }
}
