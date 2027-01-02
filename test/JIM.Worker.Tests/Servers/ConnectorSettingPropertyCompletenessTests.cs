// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Reflection;
using JIM.Application;
using JIM.Connectors;
using JIM.Connectors.Sql;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.TestSupport;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Everything a Connector declares about a setting reaches the stored definition, on a new installation and on an
/// upgraded one. The copy and the start-up sync each list <see cref="ConnectorSetting"/>'s properties by hand, and a
/// property missing from either is silently never stored, or stored once and never updated.
/// </summary>
[TestFixture]
public class ConnectorSettingPropertyCompletenessTests
{
    private Mock<IRepository> _mockRepository = null!;
    private ConnectorDefinition _definition = null!;

    private static IEnumerable<PropertyInfo> DeclaredProperties =>
        typeof(ConnectorSetting).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite);

    private static IEnumerable<string> SyncedPropertyNames => DeclaredProperties.Select(p => p.Name).Where(n => n != nameof(ConnectorSetting.Name));

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();
        _mockRepository = new Mock<IRepository>();
        var mockConnectedSystemRepository = new Mock<IConnectedSystemRepository>();
        var mockActivityRepository = new Mock<IActivityRepository>();
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(mockConnectedSystemRepository.Object);
        _mockRepository.Setup(r => r.Activity).Returns(mockActivityRepository.Object);
        _mockRepository.Setup(r => r.ServiceSettings).Returns(InMemoryServiceSettingsRepository.WithAllFeatureFlagsEnabled());
        mockActivityRepository.Setup(r => r.CreateActivityAsync(It.IsAny<JIM.Models.Activities.Activity>())).Returns(Task.CompletedTask);
        mockActivityRepository.Setup(r => r.UpdateActivityAsync(It.IsAny<JIM.Models.Activities.Activity>())).Returns(Task.CompletedTask);
        mockActivityRepository.Setup(r => r.GetMaxConfigurationChangeVersionAsync(It.IsAny<JIM.Models.Activities.ActivityTargetType>(), It.IsAny<int>()))
            .ReturnsAsync(0);
        mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemsAsync()).ReturnsAsync(new List<ConnectedSystem>());
        mockConnectedSystemRepository
            .Setup(r => r.GetConnectorDefinitionAsync(It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync((string name, bool _) => name == ConnectorConstants.SqlConnectorName ? _definition : null);

        using var jim = new JimApplication(_mockRepository.Object);
        using var connector = new SqlConnector();
        _definition = new ConnectorDefinition { Id = 1, Name = ConnectorConstants.SqlConnectorName, BuiltIn = true };
        jim.ConnectedSystems.CopyConnectorSettingsToConnectorDefinition(connector, _definition);
    }

    [TestCaseSource(nameof(DeclaredPropertyNames))]
    public void CopyConnectorSettingsToConnectorDefinition_EveryProperty_IsCarried(string propertyName)
    {
        var property = typeof(ConnectorSetting).GetProperty(propertyName)!;
        var declared = new ConnectorSetting();
        property.SetValue(declared, DistinctValue(property));
        var connector = new Mock<IConnectorSettings>();
        connector.Setup(c => c.GetSettings()).Returns([declared]);
        var definition = new ConnectorDefinition { Name = "Example" };
        using var jim = new JimApplication(_mockRepository.Object);

        jim.ConnectedSystems.CopyConnectorSettingsToConnectorDefinition(connector.Object, definition);

        Assert.That(property.GetValue(definition.Settings.Single()), Is.EqualTo(DistinctValue(property)));
    }

    [TestCaseSource(nameof(SyncedPropertyNames))]
    public async Task SyncBuiltInConnectorDefinitions_AnyPropertyOutOfDate_IsBroughtIntoLineAsync(string propertyName)
    {
        var property = typeof(ConnectorSetting).GetProperty(propertyName)!;
        using var connector = new SqlConnector();
        var declared = connector.GetSettings().Single(s => s.Name == SqlConnectorConstants.SettingDatabaseName);
        var stored = _definition.Settings.Single(s => s.Name == SqlConnectorConstants.SettingDatabaseName);
        property.SetValue(stored, DistinctValue(property));
        Assume.That(property.GetValue(stored), Is.Not.EqualTo(property.GetValue(declared)));
        using var jim = new JimApplication(_mockRepository.Object);

        await jim.Seeding.SyncBuiltInConnectorDefinitionsAsync();

        Assert.That(property.GetValue(stored), Is.EqualTo(property.GetValue(declared)));
    }

    private static IEnumerable<string> DeclaredPropertyNames => DeclaredProperties.Select(p => p.Name);

    /// <summary>A value the property does not hold by default, so a copy that misses it shows.</summary>
    private static object DistinctValue(PropertyInfo property)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        if (type == typeof(string)) return "distinct";
        if (type == typeof(bool)) return true;
        if (type == typeof(int)) return 4242;
        if (type == typeof(List<string>)) return new List<string> { "distinct" };
        if (type.IsEnum) return Enum.GetValues(type).GetValue(Enum.GetValues(type).Length - 1)!;
        throw new NotSupportedException($"Teach this test a distinct value for {property.Name} ({type.Name}).");
    }
}
