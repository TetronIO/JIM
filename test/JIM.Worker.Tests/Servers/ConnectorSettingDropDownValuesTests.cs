// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Connectors;
using JIM.Connectors.Sql;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Staging;
using JIM.TestSupport;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// A drop-down setting offers what the Connector declares on every installation. The start-up sync used to write a
/// setting's options only when it first added the setting, so an option added in a later release (a new Database Type
/// on the SQL Connector) was offered on new installations and never on upgraded ones.
/// </summary>
[TestFixture]
public class ConnectorSettingDropDownValuesTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepository = null!;
    private ConnectorDefinition _definition = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();
        _mockRepository = new Mock<IRepository>();
        _mockConnectedSystemRepository = new Mock<IConnectedSystemRepository>();
        var mockActivityRepository = new Mock<IActivityRepository>();
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepository.Object);
        _mockRepository.Setup(r => r.Activity).Returns(mockActivityRepository.Object);
        _mockRepository.Setup(r => r.ServiceSettings).Returns(InMemoryServiceSettingsRepository.WithAllFeatureFlagsEnabled());
        mockActivityRepository.Setup(r => r.CreateActivityAsync(It.IsAny<JIM.Models.Activities.Activity>())).Returns(Task.CompletedTask);
        mockActivityRepository.Setup(r => r.UpdateActivityAsync(It.IsAny<JIM.Models.Activities.Activity>())).Returns(Task.CompletedTask);
        mockActivityRepository.Setup(r => r.GetMaxConfigurationChangeVersionAsync(It.IsAny<JIM.Models.Activities.ActivityTargetType>(), It.IsAny<int>()))
            .ReturnsAsync(0);
        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemsAsync()).ReturnsAsync(new List<ConnectedSystem>());
        _mockConnectedSystemRepository
            .Setup(r => r.GetConnectorDefinitionAsync(It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync((string name, bool _) => name == ConnectorConstants.SqlConnectorName ? _definition : null);

        using var jim = new JimApplication(_mockRepository.Object);
        using var connector = new SqlConnector();
        _definition = new ConnectorDefinition { Id = 1, Name = ConnectorConstants.SqlConnectorName, BuiltIn = true };
        jim.ConnectedSystems.CopyConnectorSettingsToConnectorDefinition(connector, _definition);
    }

    private static IReadOnlyList<string>? DeclaredDatabaseTypes()
    {
        using var connector = new SqlConnector();
        return connector.GetSettings().Single(s => s.Name == SqlConnectorConstants.SettingDatabaseType).DropDownValues;
    }

    private ConnectorDefinitionSetting DatabaseType => _definition.Settings.Single(s => s.Name == SqlConnectorConstants.SettingDatabaseType);

    [Test]
    public async Task SyncBuiltInConnectorDefinitions_OptionAddedSinceInstall_IsOfferedAsync()
    {
        DatabaseType.DropDownValues = [SqlConnectorConstants.DatabaseTypeSqlServer];
        using var jim = new JimApplication(_mockRepository.Object);

        await jim.Seeding.SyncBuiltInConnectorDefinitionsAsync();

        Assert.That(DatabaseType.DropDownValues, Is.EqualTo(DeclaredDatabaseTypes()));
    }

    [Test]
    public async Task SyncBuiltInConnectorDefinitions_OptionsAlreadyCurrent_ChangesNothingAsync()
    {
        using var jim = new JimApplication(_mockRepository.Object);
        // The first start converges what the copy does not carry (the Connector's capability flags).
        await jim.Seeding.SyncBuiltInConnectorDefinitionsAsync();
        _mockConnectedSystemRepository.Invocations.Clear();

        await jim.Seeding.SyncBuiltInConnectorDefinitionsAsync();

        _mockConnectedSystemRepository.Verify(r => r.UpdateConnectorDefinitionAsync(_definition), Times.Never,
            "the same options held in a different list are not a change");
    }
}
