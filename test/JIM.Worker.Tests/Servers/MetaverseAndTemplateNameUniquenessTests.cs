// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Exceptions;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.ExampleData;
using JIM.Models.Exceptions;
using JIM.Models.Utility;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Metaverse Attribute names, Metaverse Object Type names and plural names, and Data Generation Template names are unique
/// (#3298), compared ignoring case and leading or trailing spaces, as Connected System, Synchronisation Rule and Schedule
/// names are (#3271, #3272). Creating a Metaverse Object Type or Metaverse Attribute was not checked at all, and a
/// template only for an exact duplicate. Each is now refused before anything is written or recorded, an item never
/// clashes with itself, and a clash the database catches after the check is refused the same way.
/// </summary>
[TestFixture]
public class MetaverseAndTemplateNameUniquenessTests
{
    private Mock<IMetaverseRepository> _metaverse = null!;
    private Mock<IExampleDataRepository> _exampleData = null!;
    private Mock<IActivityRepository> _activities = null!;
    private JimApplication _jim = null!;
    private List<NamedItem<int>> _objectTypeNames = null!;
    private List<NamedItem<int>> _objectTypePluralNames = null!;
    private List<NamedItem<int>> _attributeNames = null!;
    private List<NamedItem<int>> _templateNames = null!;
    private List<Activity> _createdActivities = null!;
    private List<Activity> _updatedActivities = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();
        _metaverse = new Mock<IMetaverseRepository>();
        _exampleData = new Mock<IExampleDataRepository>();
        _activities = new Mock<IActivityRepository>();
        _createdActivities = [];
        _updatedActivities = [];
        _objectTypeNames = [new(1, "User"), new(2, "Device")];
        _objectTypePluralNames = [new(1, "Users"), new(2, "Devices")];
        _attributeNames = [new(10, "Display Name"), new(11, "Cost Centre")];
        _templateNames = [new(20, "Users & Groups"), new(21, "HR Demo Data")];

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.Metaverse).Returns(_metaverse.Object);
        repository.Setup(r => r.ExampleData).Returns(_exampleData.Object);
        repository.Setup(r => r.Activity).Returns(_activities.Object);
        repository.Setup(r => r.ServiceSettings).Returns(new Mock<IServiceSettingsRepository>().Object);

        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _createdActivities.Add(a))
            .Returns(Task.CompletedTask);
        _activities.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _updatedActivities.Add(a))
            .Returns(Task.CompletedTask);

        // The repository reads the live lists, so an item that wins a race is seen by the next check.
        _metaverse.Setup(r => r.GetMetaverseObjectTypeIdsAndNamesAsync()).ReturnsAsync(() => _objectTypeNames.ToList());
        _metaverse.Setup(r => r.GetMetaverseObjectTypeIdsAndPluralNamesAsync()).ReturnsAsync(() => _objectTypePluralNames.ToList());
        _metaverse.Setup(r => r.GetMetaverseAttributeIdsAndNamesAsync()).ReturnsAsync(() => _attributeNames.ToList());
        _exampleData.Setup(r => r.GetTemplateIdsAndNamesAsync()).ReturnsAsync(() => _templateNames.ToList());

        _jim = new JimApplication(repository.Object);
    }

    [TearDown]
    public void TearDown() => _jim?.Dispose();

    private Task CreateObjectTypeAsync(string name, string pluralName) =>
        _jim.Metaverse.CreateMetaverseObjectTypeAsync(new MetaverseObjectType { Name = name, PluralName = pluralName }, TestUtilities.GetInitiatedBy());

    private Task CreateAttributeAsync(string name) =>
        _jim.Metaverse.CreateMetaverseAttributeAsync(new MetaverseAttribute
        {
            Name = name,
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        }, TestUtilities.GetInitiatedBy());

    private Task RenameTemplateAsync(int id, string name) =>
        _jim.ExampleData.UpdateTemplateAsync(new ExampleDataTemplate { Id = id, Name = name }, ActivityInitiatorType.User, Guid.NewGuid(), "Ada Lovelace",
            replaceObjectTypes: false);

    #region Metaverse Object Types

    [TestCase("Device")]
    [TestCase("device")]
    [TestCase("  DEVICE ")]
    public void CreateMetaverseObjectTypeAsync_NameTakenIgnoringCaseOrSurroundingSpaces_RefusesAndRecordsNothing(string name)
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateObjectTypeAsync(name, "Gadgets"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith("There is already a Metaverse Object Type named 'Device'."));
            Assert.That(ex.Detail.Key, Is.EqualTo("ObjectTypeNameExists"));
            Assert.That(ex.IsPluralName, Is.False);
            _metaverse.Verify(r => r.CreateMetaverseObjectTypeAsync(It.IsAny<MetaverseObjectType>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused Object Type leaves no Activity behind");
        }
    }

    [Test]
    public void CreateMetaverseObjectTypeAsync_PluralNameTaken_RefusesOnThePluralName()
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateObjectTypeAsync("Gadget", " devices"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Detail.Key, Is.EqualTo("ObjectTypePluralNameExists"));
            Assert.That(ex.ExistingName, Is.EqualTo("Devices"));
            Assert.That(ex.IsPluralName, Is.True);
            Assert.That(_createdActivities, Is.Empty);
        }
    }

    [Test]
    public async Task CreateMetaverseObjectTypeAsync_FreeNames_CreatesAsync()
    {
        await CreateObjectTypeAsync("Gadget", "Gadgets");

        _metaverse.Verify(r => r.CreateMetaverseObjectTypeAsync(It.Is<MetaverseObjectType>(t => t.Name == "Gadget")), Times.Once);
    }

    [Test]
    public void CreateMetaverseObjectTypeAsync_ClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivity()
    {
        _metaverse.Setup(r => r.CreateMetaverseObjectTypeAsync(It.IsAny<MetaverseObjectType>()))
            .Callback(() => _objectTypePluralNames.Add(new NamedItem<int>(3, "GADGETS")))
            .ThrowsAsync(new NameNotUniqueException("Another Metaverse Object Type already has this plural name."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateObjectTypeAsync("Gadget", "Gadgets"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("GADGETS"), "names the Object Type that won the race, on the name it clashed on");
            Assert.That(ex.IsPluralName, Is.True);
            Assert.That(ex.InnerException, Is.TypeOf<NameNotUniqueException>());
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError));
        }
    }

    [TestCase("Device", "Devices")]
    [TestCase("DEVICE", "devices")]
    public async Task UpdateMetaverseObjectTypeAsync_KeepingItsOwnNamesOrChangingOnlyTheirCase_SavesAsync(string name, string pluralName)
    {
        await _jim.Metaverse.UpdateMetaverseObjectTypeAsync(new MetaverseObjectType { Id = 2, Name = name, PluralName = pluralName }, TestUtilities.GetInitiatedBy());

        _metaverse.Verify(r => r.UpdateMetaverseObjectTypeAsync(It.Is<MetaverseObjectType>(t => t.Id == 2)), Times.Once);
    }

    [Test]
    public void UpdateMetaverseObjectTypeAsync_ClashRefusedBySaveThatRecordsTheActivity_RefusesWithoutAnActivityToFail()
    {
        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .ThrowsAsync(new NameNotUniqueException("Another Metaverse Object Type already has this name."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() =>
            _jim.Metaverse.UpdateMetaverseObjectTypeAsync(new MetaverseObjectType { Id = 2, Name = "Gadget", PluralName = "Gadgets" }, TestUtilities.GetInitiatedBy()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.RequestedName, Is.EqualTo("Gadget"));
            Assert.That(_updatedActivities, Is.Empty, "no recorded Activity is failed");
            _metaverse.Verify(r => r.UpdateMetaverseObjectTypeAsync(It.IsAny<MetaverseObjectType>()), Times.Never);
        }
    }

    [Test]
    public async Task FindMetaverseObjectTypeNameClashes_ReportTheClashAsStoredAndNothingForTheTypeItselfAsync()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _jim.Metaverse.FindMetaverseObjectTypeNameClashAsync(" user", null), Is.EqualTo("User"));
            Assert.That(await _jim.Metaverse.FindMetaverseObjectTypeNameClashAsync("USER", 1), Is.Null, "a type never clashes with itself");
            Assert.That(await _jim.Metaverse.FindMetaverseObjectTypePluralNameClashAsync("users ", null), Is.EqualTo("Users"));
            Assert.That(await _jim.Metaverse.IsMetaverseObjectTypeNameAvailableAsync("Gadget"), Is.True);
            Assert.That(await _jim.Metaverse.IsMetaverseObjectTypePluralNameAvailableAsync(" DEVICES "), Is.False);
        }
    }

    #endregion

    #region Metaverse Attributes

    [TestCase("Cost Centre")]
    [TestCase("cost centre")]
    [TestCase(" COST CENTRE  ")]
    public void CreateMetaverseAttributeAsync_NameTakenIgnoringCaseOrSurroundingSpaces_RefusesAndRecordsNothing(string name)
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateAttributeAsync(name));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith("There is already a Metaverse Attribute named 'Cost Centre'."));
            Assert.That(ex.Detail.Key, Is.EqualTo("AttributeNameExists"));
            _metaverse.Verify(r => r.CreateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty, "a refused attribute leaves no Activity behind");
        }
    }

    [Test]
    public void CreateMetaverseAttributeAsync_ClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivity()
    {
        _metaverse.Setup(r => r.CreateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()))
            .Callback(() => _attributeNames.Add(new NamedItem<int>(12, "building code")))
            .ThrowsAsync(new NameNotUniqueException("Another Metaverse Attribute already has this name."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => CreateAttributeAsync("Building Code"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("building code"), "names the attribute that won the race");
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError));
        }
    }

    [Test]
    public async Task UpdateMetaverseAttributeAsync_KeepingItsOwnName_SavesAsync()
    {
        var attribute = new MetaverseAttribute { Id = 11, Name = "Cost Centre", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued };

        await _jim.Metaverse.UpdateMetaverseAttributeAsync(attribute, TestUtilities.GetInitiatedBy());

        _metaverse.Verify(r => r.UpdateMetaverseAttributeAsync(attribute), Times.Once);
    }

    [Test]
    public void UpdateMetaverseAttributeAsync_RenamedToAnotherAttributesName_IsRefusedAndSavesNothing()
    {
        var attribute = new MetaverseAttribute { Id = 11, Name = "display name", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued };

        var ex = Assert.ThrowsAsync<NameConflictException>(() => _jim.Metaverse.UpdateMetaverseAttributeAsync(attribute, TestUtilities.GetInitiatedBy()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("Display Name"));
            _metaverse.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty);
        }
    }

    #endregion

    #region Data Generation Templates

    [TestCase("HR Demo Data")]
    [TestCase("hr demo data")]
    [TestCase(" HR DEMO DATA ")]
    public void UpdateTemplateAsync_RenamedToAnotherTemplatesNameIgnoringCaseOrSpaces_IsRefusedAndSavesNothing(string name)
    {
        var ex = Assert.ThrowsAsync<NameConflictException>(() => RenameTemplateAsync(20, name));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.StartWith("There is already a Data Generation Template named 'HR Demo Data'."));
            Assert.That(ex.Detail.Key, Is.EqualTo("ExampleTemplateNameExists"));
            _exampleData.Verify(r => r.UpdateTemplateAsync(It.IsAny<ExampleDataTemplate>(), It.IsAny<bool>()), Times.Never);
            Assert.That(_createdActivities, Is.Empty);
        }
    }

    [Test]
    public async Task UpdateTemplateAsync_ChangingOnlyTheCaseOfItsName_SavesAsync()
    {
        await RenameTemplateAsync(21, "HR DEMO DATA");

        _exampleData.Verify(r => r.UpdateTemplateAsync(It.Is<ExampleDataTemplate>(t => t.Id == 21), false), Times.Once);
    }

    [Test]
    public void UpdateTemplateAsync_ClashSavedAfterTheCheck_IsRefusedTheSameWayAndFailsTheActivity()
    {
        _exampleData.Setup(r => r.UpdateTemplateAsync(It.IsAny<ExampleDataTemplate>(), It.IsAny<bool>()))
            .Callback(() => _templateNames.Add(new NamedItem<int>(22, "SALES DEMO")))
            .ThrowsAsync(new NameNotUniqueException("Another Data Generation Template already has this name."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => RenameTemplateAsync(21, "Sales Demo"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ExistingName, Is.EqualTo("SALES DEMO"), "names the template that won the race");
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].Status, Is.EqualTo(ActivityStatus.FailedWithError));
        }
    }

    [Test]
    public void UpdateTemplateAsync_ClashRefusedBySaveThatRecordsTheActivity_RefusesWithoutAnActivityToFail()
    {
        _activities.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .ThrowsAsync(new NameNotUniqueException("Another Data Generation Template already has this name."));

        var ex = Assert.ThrowsAsync<NameConflictException>(() => RenameTemplateAsync(21, "Sales Demo"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.RequestedName, Is.EqualTo("Sales Demo"));
            Assert.That(_updatedActivities, Is.Empty, "no recorded Activity is failed");
            _exampleData.Verify(r => r.UpdateTemplateAsync(It.IsAny<ExampleDataTemplate>(), It.IsAny<bool>()), Times.Never);
        }
    }

    [Test]
    public async Task FindTemplateNameClashAsync_ReportsTheClashAsStoredAndNothingForTheTemplateItselfAsync()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _jim.ExampleData.FindTemplateNameClashAsync(" users & groups", null), Is.EqualTo("Users & Groups"));
            Assert.That(await _jim.ExampleData.FindTemplateNameClashAsync("USERS & GROUPS", 20), Is.Null, "a template never clashes with itself");
            Assert.That(await _jim.ExampleData.FindTemplateNameClashAsync("Sales Demo", null), Is.Null);
        }
    }

    #endregion
}
