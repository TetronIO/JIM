// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Exceptions;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Security;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Run Profile names are unique within a Connected System (#3269), compared ignoring case and leading or trailing spaces.
/// The portal, the REST API and PowerShell all create and rename through <c>ConnectedSystemServer</c>, so the rule is
/// enforced there: a clash is refused before anything is written or recorded, a Run Profile never clashes with itself,
/// and a clash the database's unique index catches after the check is refused the same way.
/// </summary>
[TestFixture]
public class ConnectedSystemRunProfileNameUniquenessTests
{
    private const int ConnectedSystemId = 1;
    private const int OtherConnectedSystemId = 2;
    private const string ConnectedSystemName = "Panoply Directory";

    private Mock<IConnectedSystemRepository> _connectedSystems = null!;
    private Mock<IActivityRepository> _activities = null!;
    private JimApplication _jim = null!;
    private List<Activity> _createdActivities = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();
        _connectedSystems = new Mock<IConnectedSystemRepository>();
        _activities = new Mock<IActivityRepository>();
        _createdActivities = [];
        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _createdActivities.Add(a))
            .Returns(Task.CompletedTask);

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.ConnectedSystems).Returns(_connectedSystems.Object);
        repository.Setup(r => r.Activity).Returns(_activities.Object);

        _connectedSystems.Setup(r => r.GetConnectedSystemCoreAsync(It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((int id, bool _) => new ConnectedSystem
            {
                Id = id,
                Name = id == ConnectedSystemId ? ConnectedSystemName : "Glitterband Finance",
                ConnectorDefinition = new ConnectorDefinition { Name = "LDAP", SupportsFullImport = true, SupportsDeltaImport = true, SupportsExport = true }
            });

        // Connected System 1 has "Full Import" (Id 10) and "Delta Import" (Id 11); Connected System 2 has an "Export".
        _connectedSystems.Setup(r => r.GetConnectedSystemRunProfileNamesAsync(ConnectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfileName> { new(10, "Full Import"), new(11, "Delta Import") });
        _connectedSystems.Setup(r => r.GetConnectedSystemRunProfileNamesAsync(OtherConnectedSystemId))
            .ReturnsAsync(new List<ConnectedSystemRunProfileName> { new(20, "Export") });

        _jim = new JimApplication(repository.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _jim.Dispose();
    }

    private static MetaverseObject Administrator() => new() { Id = Guid.NewGuid(), CachedDisplayName = "Ada Lovelace" };

    private static ApiKey Key() => new() { Id = Guid.NewGuid(), Name = "Provisioning Pipeline" };

    private static ConnectedSystemRunProfile NewRunProfile(string name, int connectedSystemId = ConnectedSystemId) => new()
    {
        Name = name,
        ConnectedSystemId = connectedSystemId,
        RunType = ConnectedSystemRunType.FullImport
    };

    private static ConnectedSystemRunProfile ExistingRunProfile(int id, string name) => new()
    {
        Id = id,
        Name = name,
        ConnectedSystemId = ConnectedSystemId,
        RunType = ConnectedSystemRunType.FullImport
    };

    private Task CreateAsync(ConnectedSystemRunProfile runProfile, bool byApiKey) => byApiKey
        ? _jim.ConnectedSystems.CreateConnectedSystemRunProfileAsync(runProfile, Key())
        : _jim.ConnectedSystems.CreateConnectedSystemRunProfileAsync(runProfile, Administrator());

    private Task UpdateAsync(ConnectedSystemRunProfile runProfile, bool byApiKey) => byApiKey
        ? _jim.ConnectedSystems.UpdateConnectedSystemRunProfileAsync(runProfile, Key())
        : _jim.ConnectedSystems.UpdateConnectedSystemRunProfileAsync(runProfile, Administrator());

    #region Create

    [TestCase(false)]
    [TestCase(true)]
    public void CreateConnectedSystemRunProfileAsync_NameTaken_RefusesNamingTheClashAsync(bool byApiKey)
    {
        var ex = Assert.ThrowsAsync<RunProfileNameConflictException>(() => CreateAsync(NewRunProfile("Full Import"), byApiKey));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith($"'{ConnectedSystemName}' already has a Run Profile named 'Full Import'."));
            Assert.That(ex.Message, Does.Contain("ignoring case and leading or trailing spaces"), "the refusal says how names are compared");
            Assert.That(ex.Detail.Key, Is.EqualTo("RunProfileNameNotUnique"), "the portal renders the stored message in the reader's language");
            Assert.That(ex.RequestedName, Is.EqualTo("Full Import"));
            Assert.That(ex.ExistingName, Is.EqualTo("Full Import"));
        }
    }

    [TestCase("full import")]
    [TestCase("FULL IMPORT")]
    [TestCase("Full Import ")]
    [TestCase("  full IMPORT  ")]
    public void CreateConnectedSystemRunProfileAsync_NameDiffersOnlyByCaseOrSurroundingSpaces_IsRefusedAsync(string name)
    {
        var ex = Assert.ThrowsAsync<RunProfileNameConflictException>(() => CreateAsync(NewRunProfile(name), byApiKey: false));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("Full Import"), "names the Run Profile it clashes with, as that one is stored");
            Assert.That(ex.RequestedName, Is.EqualTo(name));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CreateConnectedSystemRunProfileAsync_NameTaken_SavesAndRecordsNothingAsync(bool byApiKey)
    {
        Assert.ThrowsAsync<RunProfileNameConflictException>(() => CreateAsync(NewRunProfile("full import"), byApiKey));

        using (Assert.EnterMultipleScope())
        {
            _connectedSystems.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused Run Profile leaves no Activity behind");
        }
    }

    /// <summary>
    /// PostgreSQL cuts an identifier to 63 bytes, so a longer index name is stored shortened and the repository, which
    /// recognises the index's refusal by its name, would never match it: a taken name would surface as a raw database error.
    /// </summary>
    [Test]
    public void RunProfileNameUniqueIndexName_FitsPostgresIdentifierLimit()
    {
        Assert.That(System.Text.Encoding.UTF8.GetByteCount(JIM.PostgresData.Repositories.ConnectedSystemRepository.RunProfileNameUniqueIndexName),
            Is.LessThanOrEqualTo(63));
    }

    [Test]
    public async Task CreateConnectedSystemRunProfileAsync_NameOnlyOnAnotherConnectedSystem_CreatesAsync()
    {
        // "Export" exists on Connected System 2; names only have to be unique within a Connected System.
        await CreateAsync(NewRunProfile("Export"), byApiKey: false);

        _connectedSystems.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp => rp.Name == "Export")), Times.Once);
    }

    [Test]
    public async Task CreateConnectedSystemRunProfileAsync_NameTakenOnThisConnectedSystemCreatedOnAnother_CreatesAsync()
    {
        await CreateAsync(NewRunProfile("Full Import", OtherConnectedSystemId), byApiKey: true);

        _connectedSystems.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp =>
            rp.Name == "Full Import" && rp.ConnectedSystemId == OtherConnectedSystemId)), Times.Once);
    }

    [Test]
    public async Task CreateConnectedSystemRunProfileAsync_NameThatOnlyContainsAnExistingName_CreatesAsync()
    {
        await CreateAsync(NewRunProfile("Full Import (Glitterband)"), byApiKey: false);

        _connectedSystems.Verify(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Once);
    }

    [Test]
    public void CreateConnectedSystemRunProfileAsync_ClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivityAsync()
    {
        // Another save took the name between the server's check and its write: the database's unique index refuses the
        // insert, and the repository reports it as a RunProfileNameNotUniqueException.
        _connectedSystems.Setup(r => r.CreateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()))
            .Callback(() => _connectedSystems.Setup(r => r.GetConnectedSystemRunProfileNamesAsync(ConnectedSystemId))
                .ReturnsAsync(new List<ConnectedSystemRunProfileName> { new(10, "Full Import"), new(12, "SCHEMA REFRESH") }))
            .ThrowsAsync(new RunProfileNameNotUniqueException("Connected System 1 already has a Run Profile named 'Schema Refresh'."));

        var ex = Assert.ThrowsAsync<RunProfileNameConflictException>(() => CreateAsync(NewRunProfile("Schema Refresh"), byApiKey: false));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("SCHEMA REFRESH"), "names the Run Profile that won the race");
            Assert.That(ex.InnerException, Is.TypeOf<RunProfileNameNotUniqueException>());
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError), "the Activity says the create failed, and why");
            Assert.That(_createdActivities[0].ErrorMessage, Is.EqualTo(ex.Message));
        }
    }

    #endregion

    #region Rename

    [TestCase(false)]
    [TestCase(true)]
    public void UpdateConnectedSystemRunProfileAsync_RenamedToAnotherRunProfilesName_IsRefusedAndSavesNothingAsync(bool byApiKey)
    {
        var ex = Assert.ThrowsAsync<RunProfileNameConflictException>(() => UpdateAsync(ExistingRunProfile(11, "Full Import"), byApiKey));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith($"'{ConnectedSystemName}' already has a Run Profile named 'Full Import'."));
            _connectedSystems.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused rename leaves no Activity behind");
        }
    }

    [TestCase("full import")]
    [TestCase(" FULL IMPORT ")]
    public void UpdateConnectedSystemRunProfileAsync_RenamedToAnotherRunProfilesNameInAnotherCase_IsRefusedAsync(string name)
    {
        var ex = Assert.ThrowsAsync<RunProfileNameConflictException>(() => UpdateAsync(ExistingRunProfile(11, name), byApiKey: false));

        Assert.That(ex!.ExistingName, Is.EqualTo("Full Import"));
    }

    [TestCase("Full Import")]
    [TestCase("FULL IMPORT")]
    [TestCase("full import")]
    [TestCase(" Full Import ")]
    public async Task UpdateConnectedSystemRunProfileAsync_KeepingItsOwnNameOrChangingOnlyItsCase_SavesAsync(string name)
    {
        await UpdateAsync(ExistingRunProfile(10, name), byApiKey: false);

        _connectedSystems.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp => rp.Id == 10 && rp.Name == name)), Times.Once);
    }

    [Test]
    public async Task UpdateConnectedSystemRunProfileAsync_RenamedToAFreeName_SavesAsync()
    {
        await UpdateAsync(ExistingRunProfile(11, "Delta Import (Panoply)"), byApiKey: true);

        _connectedSystems.Verify(r => r.UpdateConnectedSystemRunProfileAsync(It.Is<ConnectedSystemRunProfile>(rp => rp.Name == "Delta Import (Panoply)")), Times.Once);
    }

    [Test]
    public void UpdateConnectedSystemRunProfileAsync_ClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivityAsync()
    {
        _connectedSystems.Setup(r => r.UpdateConnectedSystemRunProfileAsync(It.IsAny<ConnectedSystemRunProfile>()))
            .ThrowsAsync(new RunProfileNameNotUniqueException("Connected System 1 already has a Run Profile named 'Schema Refresh'."));

        var ex = Assert.ThrowsAsync<RunProfileNameConflictException>(() => UpdateAsync(ExistingRunProfile(11, "Schema Refresh"), byApiKey: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("Schema Refresh"), "with the winner gone again, the requested name is the best there is");
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError));
        }
    }

    #endregion
}
