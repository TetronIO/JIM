// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Exceptions;
using JIM.Connectors;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Security;
using JIM.Models.Staging;
using JIM.Models.Utility;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Connected System and Synchronisation Rule names are unique across JIM (#3271), compared ignoring case and leading or
/// trailing spaces. The portal, the REST API and PowerShell all create and rename through <c>ConnectedSystemServer</c>,
/// so the rule is enforced there: a clash is refused before anything is written or recorded, nothing clashes with
/// itself, and a clash the database's unique index catches after the check is refused the same way.
/// </summary>
[TestFixture]
public class ConnectedSystemAndSyncRuleNameUniquenessTests
{
    private Mock<IRepository> _repository = null!;
    private Mock<IConnectedSystemRepository> _connectedSystems = null!;
    private Mock<IActivityRepository> _activities = null!;
    private JimApplication _jim = null!;
    private List<Activity> _createdActivities = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();
        _repository = new Mock<IRepository>();
        _connectedSystems = new Mock<IConnectedSystemRepository>();
        _activities = new Mock<IActivityRepository>();
        _createdActivities = [];

        _repository.Setup(r => r.ConnectedSystems).Returns(_connectedSystems.Object);
        _repository.Setup(r => r.Activity).Returns(_activities.Object);
        _repository.Setup(r => r.ServiceSettings).Returns(new Mock<IServiceSettingsRepository>().Object);
        _repository.Setup(r => r.ConfigurationTests).Returns(TestUtilities.CreateEmptyConfigurationTestRepository());

        var exampleData = new Mock<IExampleDataRepository>();
        exampleData.Setup(r => r.GetAttributeReaderCandidatesAsync()).ReturnsAsync(() => []);
        _repository.Setup(r => r.ExampleData).Returns(exampleData.Object);
        _connectedSystems.Setup(r => r.GetAttributeReaderCandidatesAsync()).ReturnsAsync(() => []);
        _connectedSystems.Setup(r => r.GetAttributeSelectionStatesAsync(It.IsAny<int>())).ReturnsAsync(() => []);
        _connectedSystems.Setup(r => r.GetSyncRuleHeadersAsync(It.IsAny<int?>(), It.IsAny<SyncRuleDirection?>()))
            .ReturnsAsync(() => new List<SyncRuleHeader>());

        var metaverse = new Mock<IMetaverseRepository>();
        metaverse.Setup(r => r.GetContributedValuesSummaryAsync(It.IsAny<int>(), It.IsAny<int?>()))
            .ReturnsAsync(new ContributedValuesSummary());
        _repository.Setup(r => r.Metaverse).Returns(metaverse.Object);

        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _createdActivities.Add(a))
            .Returns(Task.CompletedTask);
        _activities.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);

        // Connected Systems: "Panoply Directory" (1) and "Glitterband Finance" (2).
        _connectedSystems.Setup(r => r.GetConnectedSystemIdsAndNamesAsync())
            .ReturnsAsync(() => new List<NamedItem<int>> { new(1, "Panoply Directory"), new(2, "Glitterband Finance") });

        // Synchronisation Rules: "Panoply Users In" (55) on Connected System 3, and "Finance Export" (56) on Connected System 2.
        _connectedSystems.Setup(r => r.GetSyncRuleIdsAndNamesAsync())
            .ReturnsAsync(() => new List<NamedItem<int>> { new(55, "Panoply Users In"), new(56, "Finance Export") });

        _jim = new JimApplication(_repository.Object, syncRepository: TestUtilities.QueuedChangeWithdrawalSyncRepository());
    }

    [TearDown]
    public void TearDown() => _jim?.Dispose();

    private static MetaverseObject Administrator() => TestUtilities.GetInitiatedBy();

    private static ApiKey Key() => new() { Id = Guid.NewGuid(), Name = "Provisioning Pipeline" };

    /// <summary>
    /// PostgreSQL cuts an identifier to 63 bytes, so a longer index name is stored shortened and the data layer, which
    /// recognises an index's refusal by its name, would never match it: a taken name would surface as a raw database error.
    /// </summary>
    [TestCase(JIM.PostgresData.NameIndexes.ConnectedSystems)]
    [TestCase(JIM.PostgresData.NameIndexes.SyncRules)]
    [TestCase(JIM.PostgresData.NameIndexes.Schedules)]
    [TestCase(JIM.PostgresData.NameIndexes.MetaverseAttributes)]
    [TestCase(JIM.PostgresData.NameIndexes.MetaverseObjectTypes)]
    [TestCase(JIM.PostgresData.NameIndexes.MetaverseObjectTypePluralNames)]
    [TestCase(JIM.PostgresData.NameIndexes.ExampleDataTemplates)]
    public void NameUniqueIndexName_FitsPostgresIdentifierLimit(string indexName)
    {
        Assert.That(System.Text.Encoding.UTF8.GetByteCount(indexName), Is.LessThanOrEqualTo(63));
    }

    #region Connected Systems

    private static ConnectedSystem NewConnectedSystem(string name) => new()
    {
        Name = name,
        ConnectorDefinition = new ConnectorDefinition
        {
            Name = ConnectorConstants.FileConnectorName,
            Settings = [new ConnectorDefinitionSetting { Name = "File Path", Required = true, Type = ConnectedSystemSettingType.File }]
        }
    };

    private static ConnectedSystem ExistingConnectedSystem(int id, string name) => new()
    {
        Id = id,
        Name = name,
        ConnectorDefinition = new ConnectorDefinition { Name = ConnectorConstants.FileConnectorName },
        SettingValues =
        [
            new() { Id = 1, Setting = new ConnectorDefinitionSetting { Name = "File Path", Required = true, Type = ConnectedSystemSettingType.File }, StringValue = "/data/users.csv" },
            new() { Id = 2, Setting = new ConnectorDefinitionSetting { Name = "Mode", Required = true, Type = ConnectedSystemSettingType.DropDown }, StringValue = "Import Only" }
        ]
    };

    private Task CreateConnectedSystemAsync(ConnectedSystem connectedSystem, bool byApiKey) => byApiKey
        ? _jim.ConnectedSystems.CreateConnectedSystemAsync(connectedSystem, Key())
        : _jim.ConnectedSystems.CreateConnectedSystemAsync(connectedSystem, Administrator());

    private Task UpdateConnectedSystemAsync(ConnectedSystem connectedSystem, bool byApiKey) => byApiKey
        ? _jim.ConnectedSystems.UpdateConnectedSystemAsync(connectedSystem, Key())
        : _jim.ConnectedSystems.UpdateConnectedSystemAsync(connectedSystem, Administrator());

    [TestCase(false)]
    [TestCase(true)]
    public void CreateConnectedSystemAsync_NameTaken_RefusesNamingTheClashAndRecordsNothingAsync(bool byApiKey)
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateConnectedSystemAsync(NewConnectedSystem("Panoply Directory"), byApiKey));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith("There is already a Connected System named 'Panoply Directory'."));
            Assert.That(ex.Message, Does.Contain("ignoring case and leading or trailing spaces"), "the refusal says how names are compared");
            Assert.That(ex.Detail.Key, Is.EqualTo("ConnectedSystemNameNotUnique"), "the portal renders the stored message in the reader's language");
            _connectedSystems.Verify(r => r.CreateConnectedSystemAsync(It.IsAny<ConnectedSystem>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused Connected System leaves no Activity behind");
        }
    }

    [TestCase("panoply directory")]
    [TestCase("PANOPLY DIRECTORY")]
    [TestCase("Panoply Directory ")]
    [TestCase("  panoply DIRECTORY  ")]
    public void CreateConnectedSystemAsync_NameDiffersOnlyByCaseOrSurroundingSpaces_IsRefusedAsync(string name)
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateConnectedSystemAsync(NewConnectedSystem(name), byApiKey: false));

        Assert.That(ex!.ExistingName, Is.EqualTo("Panoply Directory"), "names the Connected System it clashes with, as that one is stored");
    }

    [Test]
    public async Task CreateConnectedSystemAsync_NameThatOnlyContainsAnExistingName_CreatesAsync()
    {
        await CreateConnectedSystemAsync(NewConnectedSystem("Panoply Directory (Staging)"), byApiKey: true);

        _connectedSystems.Verify(r => r.CreateConnectedSystemAsync(It.Is<ConnectedSystem>(cs => cs.Name == "Panoply Directory (Staging)")), Times.Once);
    }

    [Test]
    public void CreateConnectedSystemAsync_ClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivityAsync()
    {
        // Another save took the name between the server's check and its write: the database's unique index refuses the
        // insert, and the data layer reports it as a NameNotUniqueException.
        _connectedSystems.Setup(r => r.CreateConnectedSystemAsync(It.IsAny<ConnectedSystem>()))
            .Callback(() => _connectedSystems.Setup(r => r.GetConnectedSystemIdsAndNamesAsync())
                .ReturnsAsync(new List<NamedItem<int>> { new(1, "Panoply Directory"), new(3, "HR FEED") }))
            .ThrowsAsync(new NameNotUniqueException("There is already a Connected System named 'HR Feed'."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateConnectedSystemAsync(NewConnectedSystem("HR Feed"), byApiKey: false));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("HR FEED"), "names the Connected System that won the race");
            Assert.That(ex.InnerException, Is.TypeOf<NameNotUniqueException>());
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError), "the Activity says the create failed, and why");
            Assert.That(_createdActivities[0].ErrorMessage, Is.EqualTo(ex.Message));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void UpdateConnectedSystemAsync_RenamedToAnotherConnectedSystemsName_IsRefusedAndSavesNothingAsync(bool byApiKey)
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() =>
            UpdateConnectedSystemAsync(ExistingConnectedSystem(2, " panoply directory"), byApiKey));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("Panoply Directory"));
            _connectedSystems.Verify(r => r.UpdateConnectedSystemAsync(It.IsAny<ConnectedSystem>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused rename leaves no Activity behind");
        }
    }

    [TestCase("Panoply Directory")]
    [TestCase("PANOPLY DIRECTORY")]
    [TestCase(" panoply directory ")]
    public async Task UpdateConnectedSystemAsync_KeepingItsOwnNameOrChangingOnlyItsCase_SavesAsync(string name)
    {
        await UpdateConnectedSystemAsync(ExistingConnectedSystem(1, name), byApiKey: false);

        _connectedSystems.Verify(r => r.UpdateConnectedSystemAsync(It.Is<ConnectedSystem>(cs => cs.Id == 1)), Times.Once);
    }

    [Test]
    public void UpdateConnectedSystemAsync_ClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivityAsync()
    {
        _connectedSystems.Setup(r => r.UpdateConnectedSystemAsync(It.IsAny<ConnectedSystem>()))
            .ThrowsAsync(new NameNotUniqueException("There is already a Connected System named 'HR Feed'."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => UpdateConnectedSystemAsync(ExistingConnectedSystem(2, "HR Feed"), byApiKey: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("HR Feed"), "with the winner gone again, the requested name is the best there is");
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError));
        }
    }

    [Test]
    public void UpdateConnectedSystemAsync_ClashRefusedBySaveThatRecordsTheActivity_RefusesWithoutAnActivityToFailAsync()
    {
        // A Connected System loaded with change tracking has its rename flushed by the save that records the Activity, so
        // the database refuses that save: no Activity was recorded, so there is none to fail.
        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .ThrowsAsync(new NameNotUniqueException("There is already a Connected System named 'HR Feed'."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => UpdateConnectedSystemAsync(ExistingConnectedSystem(2, "HR Feed"), byApiKey: false));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.RequestedName, Is.EqualTo("HR Feed"));
            _activities.Verify(r => r.UpdateActivityAsync(It.IsAny<Activity>()), Times.Never, "no recorded Activity is failed");
            _connectedSystems.Verify(r => r.UpdateConnectedSystemAsync(It.IsAny<ConnectedSystem>()), Times.Never);
        }
    }

    [Test]
    public async Task FindConnectedSystemNameClashAsync_ReportsTheClashAsStoredAndNothingForAFreeNameAsync()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _jim.ConnectedSystems.FindConnectedSystemNameClashAsync("glitterband finance ", null), Is.EqualTo("Glitterband Finance"));
            Assert.That(await _jim.ConnectedSystems.FindConnectedSystemNameClashAsync("Glitterband Finance", 2), Is.Null, "a Connected System never clashes with itself");
            Assert.That(await _jim.ConnectedSystems.FindConnectedSystemNameClashAsync("Glitterband Payroll", null), Is.Null);
        }
    }

    #endregion

    #region Synchronisation Rules

    private static SyncRule SyncRule(int id, string name, int connectedSystemId = 3) => new()
    {
        Id = id,
        Name = name,
        Direction = SyncRuleDirection.Export,
        ConnectedSystem = new ConnectedSystem { Id = connectedSystemId, Name = "AD" },
        ConnectedSystemId = connectedSystemId,
        ConnectedSystemObjectType = new ConnectedSystemObjectType { Id = 7, Name = "user" },
        ConnectedSystemObjectTypeId = 7,
        MetaverseObjectType = new MetaverseObjectType { Id = 1, Name = "Person" },
        MetaverseObjectTypeId = 1
    };

    private Task<bool> SaveSyncRuleAsync(SyncRule syncRule, bool byApiKey) => byApiKey
        ? _jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, Key())
        : _jim.ConnectedSystems.CreateOrUpdateSyncRuleAsync(syncRule, Administrator());

    [TestCase(false)]
    [TestCase(true)]
    public void CreateOrUpdateSyncRuleAsync_NewRuleNameTaken_RefusesAndRecordsNothingAsync(bool byApiKey)
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => SaveSyncRuleAsync(SyncRule(0, "Panoply Users In"), byApiKey));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith("There is already a Synchronisation Rule named 'Panoply Users In'."));
            Assert.That(ex.Detail.Key, Is.EqualTo("SyncRuleNameNotUnique"));
            _connectedSystems.Verify(r => r.CreateSyncRuleAsync(It.IsAny<SyncRule>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused rule leaves no Activity behind");
        }
    }

    [Test]
    public void CreateOrUpdateSyncRuleAsync_NameTakenOnAnotherConnectedSystem_IsRefusedAsync()
    {
        // Unique across JIM, not per Connected System: Activities, Sync Preview and scripts name a rule without its
        // Connected System. "Finance Export" is on Connected System 2; this new rule is on Connected System 3.
        var ex = Assert.ThrowsAsync<NameConflictException>(() => SaveSyncRuleAsync(SyncRule(0, "FINANCE EXPORT", connectedSystemId: 3), byApiKey: false));

        Assert.That(ex!.ExistingName, Is.EqualTo("Finance Export"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CreateOrUpdateSyncRuleAsync_RenamedToAnotherRulesName_IsRefusedAndSavesNothingAsync(bool byApiKey)
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => SaveSyncRuleAsync(SyncRule(55, " finance export "), byApiKey));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("Finance Export"));
            _connectedSystems.Verify(r => r.UpdateSyncRuleAsync(It.IsAny<SyncRule>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused rename leaves no Activity behind");
        }
    }

    [TestCase("Panoply Users In")]
    [TestCase("PANOPLY USERS IN")]
    [TestCase(" panoply users in ")]
    public async Task CreateOrUpdateSyncRuleAsync_KeepingItsOwnNameOrChangingOnlyItsCase_SavesAsync(string name)
    {
        var saved = await SaveSyncRuleAsync(SyncRule(55, name), byApiKey: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved, Is.True);
            _connectedSystems.Verify(r => r.UpdateSyncRuleAsync(It.Is<SyncRule>(sr => sr.Id == 55)), Times.Once);
        }
    }

    [Test]
    public void CreateOrUpdateSyncRuleAsync_NewRuleClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivityAsync()
    {
        _connectedSystems.Setup(r => r.CreateSyncRuleAsync(It.IsAny<SyncRule>()))
            .Callback(() => _connectedSystems.Setup(r => r.GetSyncRuleIdsAndNamesAsync())
                .ReturnsAsync(new List<NamedItem<int>> { new(55, "Panoply Users In"), new(57, "HR LEAVERS") }))
            .ThrowsAsync(new NameNotUniqueException("There is already a Synchronisation Rule named 'HR Leavers'."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => SaveSyncRuleAsync(SyncRule(0, "HR Leavers"), byApiKey: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("HR LEAVERS"), "names the rule that won the race");
            Assert.That(ex.InnerException, Is.TypeOf<NameNotUniqueException>());
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError));
        }
    }

    [Test]
    public void CreateOrUpdateSyncRuleAsync_RenameClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivityAsync()
    {
        _connectedSystems.Setup(r => r.UpdateSyncRuleAsync(It.IsAny<SyncRule>()))
            .ThrowsAsync(new NameNotUniqueException("There is already a Synchronisation Rule named 'HR Leavers'."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => SaveSyncRuleAsync(SyncRule(55, "HR Leavers"), byApiKey: false));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("HR Leavers"));
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError));
        }
    }

    [Test]
    public async Task FindSyncRuleNameClashAsync_ReportsTheClashAsStoredAndNothingForAFreeNameAsync()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _jim.ConnectedSystems.FindSyncRuleNameClashAsync(" finance EXPORT", null), Is.EqualTo("Finance Export"));
            Assert.That(await _jim.ConnectedSystems.FindSyncRuleNameClashAsync("Finance Export", 56), Is.Null, "a rule never clashes with itself");
            Assert.That(await _jim.ConnectedSystems.FindSyncRuleNameClashAsync("Finance Import", null), Is.Null);
        }
    }

    #endregion
}
