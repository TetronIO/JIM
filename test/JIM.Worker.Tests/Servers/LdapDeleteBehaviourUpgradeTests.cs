// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Connectors;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Covers carrying the LDAP Connector's withdrawn Delete Behaviour setting over to export Synchronisation Rules at
/// upgrade. In v1.0.0, Delete Behaviour = Disable turned every Delete export to the system into a disable; #2085 withdrew
/// the setting in favour of the rule's Disable Deprovisioning Action, so a rule still saying Delete would start deleting
/// leavers after upgrading unless it is converted.
/// </summary>
[TestFixture]
public class LdapDeleteBehaviourUpgradeTests
{
    private Mock<IRepository> _mockRepository = null!;
    private Mock<IConnectedSystemRepository> _mockConnectedSystemRepository = null!;
    private Mock<IActivityRepository> _mockActivityRepository = null!;
    private JimApplication _application = null!;
    private readonly List<Activity> _activitiesCompleted = [];
    private readonly List<SyncRule> _rulesSaved = [];
    private readonly List<int> _queuesConverted = [];

    private ConnectorDefinitionSetting _deleteBehaviour = null!;
    private ConnectorDefinitionSetting _disableAttribute = null!;
    private ConnectorDefinition _ldapDefinition = null!;
    private ConnectedSystem _directoryA = null!;
    private ConnectedSystem _directoryB = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();
        _activitiesCompleted.Clear();
        _rulesSaved.Clear();
        _queuesConverted.Clear();

        _mockRepository = new Mock<IRepository>();
        _mockConnectedSystemRepository = new Mock<IConnectedSystemRepository>();
        _mockActivityRepository = new Mock<IActivityRepository>();
        _mockRepository.Setup(r => r.ConnectedSystems).Returns(_mockConnectedSystemRepository.Object);
        _mockRepository.Setup(r => r.Activity).Returns(_mockActivityRepository.Object);

        _mockActivityRepository.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _mockActivityRepository.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => { if (a.TargetType == ActivityTargetType.SynchronisationRule) _activitiesCompleted.Add(a); })
            .Returns(Task.CompletedTask);
        _mockActivityRepository.Setup(r => r.GetMaxConfigurationChangeVersionAsync(It.IsAny<ActivityTargetType>(), It.IsAny<int>()))
            .ReturnsAsync(0);

        _mockConnectedSystemRepository.Setup(r => r.UpdateSyncRuleAsync(It.IsAny<SyncRule>()))
            .Callback<SyncRule>(rule => _rulesSaved.Add(rule))
            .Returns(Task.CompletedTask);
        _mockConnectedSystemRepository.Setup(r => r.ConvertQueuedDeletesToDisablesAsync(It.IsAny<int>()))
            .Callback<int>(id => _queuesConverted.Add(id))
            .ReturnsAsync(2);

        _deleteBehaviour = new ConnectorDefinitionSetting { Id = 10, Name = "Delete Behaviour", Type = ConnectedSystemSettingType.DropDown };
        _disableAttribute = new ConnectorDefinitionSetting { Id = 11, Name = "Disable Attribute", Type = ConnectedSystemSettingType.String };
        _ldapDefinition = new ConnectorDefinition
        {
            Id = 1,
            Name = ConnectorConstants.LdapConnectorName,
            BuiltIn = true,
            Settings = [_deleteBehaviour, _disableAttribute]
        };
        var fileDefinition = new ConnectorDefinition { Id = 2, Name = ConnectorConstants.FileConnectorName, BuiltIn = true };

        _mockConnectedSystemRepository
            .Setup(r => r.GetConnectorDefinitionAsync(It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync((string name, bool _) => name == ConnectorConstants.LdapConnectorName ? _ldapDefinition : null);

        // Directory A disabled leavers in v1.0.0; Directory B deleted them; the HR file is not LDAP at all.
        var directoryA = _directoryA = LdapSystem(100, "Directory A", "Disable", "userAccountControl");
        var directoryB = _directoryB = LdapSystem(200, "Directory B", "Delete", null);
        var hrFile = new ConnectedSystem { Id = 300, Name = "HR", ConnectorDefinition = fileDefinition };

        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemsWithConnectorDefinitionsAsync())
            .ReturnsAsync([directoryA, directoryB, hrFile]);
        _mockConnectedSystemRepository.Setup(r => r.GetConnectedSystemAsync(It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((int id, bool _) => id switch { 100 => directoryA, 200 => directoryB, 300 => hrFile, _ => null });

        var directoryARules = new List<SyncRule>
        {
            Rule(1, "A users out", 100, SyncRuleDirection.Export, OutboundDeprovisionAction.Delete),
            Rule(2, "A groups out", 100, SyncRuleDirection.Export, OutboundDeprovisionAction.Disconnect),
            Rule(3, "A users in", 100, SyncRuleDirection.Import, OutboundDeprovisionAction.Delete),
            Rule(4, "A admins out (disabled)", 100, SyncRuleDirection.Export, OutboundDeprovisionAction.Delete, enabled: false),
        };
        var directoryBRules = new List<SyncRule> { Rule(5, "B users out", 200, SyncRuleDirection.Export, OutboundDeprovisionAction.Delete) };
        _mockConnectedSystemRepository.Setup(r => r.GetSyncRulesAsync(100, It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(directoryARules);
        _mockConnectedSystemRepository.Setup(r => r.GetSyncRulesAsync(200, It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(directoryBRules);
        // Each rule to change is loaded on its own, tracked; and again to capture its new configuration.
        _mockConnectedSystemRepository.Setup(r => r.GetSyncRuleAsync(It.IsAny<int>()))
            .ReturnsAsync((int id) => directoryARules.Concat(directoryBRules).SingleOrDefault(r => r.Id == id));

        _application = new JimApplication(_mockRepository.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _application?.Dispose();
    }

    [Test]
    public async Task Convert_ExportRuleThatDeletedOnADisablingSystem_BecomesDisableAsync()
    {
        await _application.Seeding.ConvertWithdrawnLdapDeleteBehaviourAsync();

        Assert.That(_rulesSaved.Select(r => r.Name), Is.EquivalentTo(new[] { "A users out", "A admins out (disabled)" }),
            "only Directory A's export rules that said Delete should change, disabled rules included");
        Assert.That(_rulesSaved.All(r => r.OutboundDeprovisionAction == OutboundDeprovisionAction.Disable), Is.True);
    }

    [Test]
    public async Task Convert_LeavesDisconnectImportAndDeletingSystemsAloneAsync()
    {
        await _application.Seeding.ConvertWithdrawnLdapDeleteBehaviourAsync();

        Assert.That(_rulesSaved.Select(r => r.Name), Has.None.EqualTo("A groups out"), "a Disconnect rule never exported a Delete");
        Assert.That(_rulesSaved.Select(r => r.Name), Has.None.EqualTo("A users in"), "an import rule deprovisions nothing");
        Assert.That(_rulesSaved.Select(r => r.Name), Has.None.EqualTo("B users out"), "Directory B deleted in v1.0.0 and goes on deleting");
        _mockConnectedSystemRepository.Verify(r => r.GetSyncRulesAsync(300, It.IsAny<bool>(), It.IsAny<bool>()), Times.Never,
            "a Connected System on another Connector is not looked at");
    }

    [Test]
    public async Task Convert_QueuedDeletesOnlyOnTheDisablingSystemAsync()
    {
        await _application.Seeding.ConvertWithdrawnLdapDeleteBehaviourAsync();

        Assert.That(_queuesConverted, Is.EqualTo(new[] { 100 }), "v1.0.0 would have disabled Directory A's queued Deletes, and only those");
    }

    [Test]
    public async Task Convert_RecordsASystemActivityPerRuleSayingWhyAsync()
    {
        await _application.Seeding.ConvertWithdrawnLdapDeleteBehaviourAsync();

        Assert.That(_activitiesCompleted.Select(a => a.TargetName), Is.EquivalentTo(new[] { "A users out", "A admins out (disabled)" }));
        Assert.That(_activitiesCompleted, Has.All.Matches<Activity>(a =>
            a.InitiatedByType == ActivityInitiatorType.System &&
            a.TargetOperationType == ActivityTargetOperationType.Update &&
            a.TargetContext == "Directory A" &&
            a.ParentActivityId != null));
        Assert.That(_activitiesCompleted, Has.All.Matches<Activity>(a =>
            a.ChangeReason != null && a.ChangeReason.Contains("Delete Behaviour") && a.ChangeReason.Contains("Directory A")),
            "each Activity should say the rule changed because of the withdrawn setting, naming the system");
    }

    [Test]
    public async Task Convert_OnceTheSettingIsWithdrawn_DoesNothingAsync()
    {
        // After the first upgraded startup the definition sync has deleted the setting, and its values with it.
        _ldapDefinition.Settings = [];

        await _application.Seeding.ConvertWithdrawnLdapDeleteBehaviourAsync();

        Assert.That(_rulesSaved, Is.Empty);
        _mockConnectedSystemRepository.Verify(r => r.GetConnectedSystemsWithConnectorDefinitionsAsync(), Times.Never);
        _mockConnectedSystemRepository.Verify(r => r.ConvertQueuedDeletesToDisablesAsync(It.IsAny<int>()), Times.Never);
    }

    /// <summary>
    /// v1.0.0 wrote TRUE to a Disable Attribute other than userAccountControl, so a disabling system that named one keeps
    /// it as the override (#3355), which the carry after the definition sync pairs with the Disable Value TRUE.
    /// </summary>
    [Test]
    public async Task Convert_DisablingSystemWithItsOwnDisableAttribute_CarriesItAsync()
    {
        _directoryA.SettingValues.Single(v => v.Setting == _disableAttribute).StringValue = " loginDisabled ";

        var carry = await _application.Seeding.ConvertWithdrawnLdapDeleteBehaviourAsync();

        Assert.That(carry, Is.Not.Null);
        Assert.That(carry![100], Is.EqualTo("loginDisabled"), "the attribute v1.0.0 disabled through becomes the override, trimmed");
    }

    /// <summary>
    /// userAccountControl's disable bit is what the built-in method sets, and a system that did not disable in v1.0.0
    /// never used its Disable Attribute (usually just the default), so both are cleared rather than carried (#3355).
    /// </summary>
    [Test]
    public async Task Convert_UserAccountControlOrAnUnusedDisableAttribute_IsClearedAsync()
    {
        _directoryB.SettingValues.Add(new ConnectedSystemSettingValue { Setting = _disableAttribute, StringValue = "userAccountControl", ConnectedSystem = _directoryB });

        var carry = await _application.Seeding.ConvertWithdrawnLdapDeleteBehaviourAsync();

        Assert.That(carry, Is.Not.Null);
        Assert.That(carry!.Keys, Is.EquivalentTo(new[] { 100, 200 }), "only systems holding a value are touched; the HR file never is");
        Assert.That(carry[100], Is.Null, "Directory A disabled through userAccountControl, which the built-in method covers");
        Assert.That(carry[200], Is.Null, "Directory B deleted in v1.0.0, so its Disable Attribute was never used");
    }

    [Test]
    public async Task Convert_OnceTheSettingIsWithdrawn_HasNothingToCarryAsync()
    {
        _ldapDefinition.Settings = [];

        Assert.That(await _application.Seeding.ConvertWithdrawnLdapDeleteBehaviourAsync(), Is.Null);
    }

    private ConnectedSystem LdapSystem(int id, string name, string deleteBehaviour, string? disableAttribute)
    {
        var connectedSystem = new ConnectedSystem { Id = id, Name = name, ConnectorDefinition = _ldapDefinition };
        connectedSystem.SettingValues.Add(new ConnectedSystemSettingValue { Setting = _deleteBehaviour, StringValue = deleteBehaviour, ConnectedSystem = connectedSystem });
        if (disableAttribute != null)
            connectedSystem.SettingValues.Add(new ConnectedSystemSettingValue { Setting = _disableAttribute, StringValue = disableAttribute, ConnectedSystem = connectedSystem });
        return connectedSystem;
    }

    private static SyncRule Rule(int id, string name, int connectedSystemId, SyncRuleDirection direction, OutboundDeprovisionAction action, bool enabled = true) => new()
    {
        Id = id,
        Name = name,
        ConnectedSystemId = connectedSystemId,
        Direction = direction,
        OutboundDeprovisionAction = action,
        Enabled = enabled
    };
}
