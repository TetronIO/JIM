// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Exceptions;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Utility;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Orchestration tests for the audited Metaverse Object Type identity update (rename / re-icon) added in #376. This is
/// the guarded application path the UI edit dialog uses, so it must enforce built-in protection and case-insensitive
/// name / plural-name uniqueness independently of the REST controller.
/// </summary>
[TestFixture]
public class MetaverseServerObjectTypeRenameTests
{
    private Mock<IRepository> _repo = null!;
    private Mock<IMetaverseRepository> _metaverseRepo = null!;
    private Mock<IActivityRepository> _activityRepo = null!;
    private JimApplication _jim = null!;

    [SetUp]
    public void SetUp()
    {
        _repo = new Mock<IRepository>();
        _metaverseRepo = new Mock<IMetaverseRepository>();
        _activityRepo = new Mock<IActivityRepository>();
        _repo.Setup(r => r.Metaverse).Returns(_metaverseRepo.Object);
        _repo.Setup(r => r.Activity).Returns(_activityRepo.Object);
        _activityRepo.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _activityRepo.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);
        _jim = new JimApplication(_repo.Object);
    }

    [TearDown]
    public void TearDown() => _jim.Dispose();

    private static MetaverseObjectType ObjectType(int id = 5, string name = "Device", bool builtIn = false) =>
        new() { Id = id, Name = name, PluralName = name + "s", BuiltIn = builtIn };

    [Test]
    public void RenameMetaverseObjectTypeAsync_WithBuiltIn_ThrowsAsync()
    {
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(1, false)).ReturnsAsync(ObjectType(id: 1, name: "User", builtIn: true));

        Assert.ThrowsAsync<InvalidOperationException>(
            () => _jim.Metaverse.RenameMetaverseObjectTypeAsync(1, "Person", "People", null, TestUtilities.GetInitiatedBy()));

        _metaverseRepo.Verify(r => r.UpdateMetaverseObjectTypeAsync(It.IsAny<MetaverseObjectType>()), Times.Never);
    }

    [Test]
    public void RenameMetaverseObjectTypeAsync_WithNameClash_ThrowsAsync()
    {
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(5, false)).ReturnsAsync(ObjectType());
        // Another type already uses the target name, in another case and with a trailing space (#3298).
        ExistingNames(new NamedItem<int>(5, "Device"), new NamedItem<int>(9, "gadget "));

        var ex = Assert.ThrowsAsync<NameConflictException>(
            () => _jim.Metaverse.RenameMetaverseObjectTypeAsync(5, "Gadget", "Gadgets", null, TestUtilities.GetInitiatedBy()));

        Assert.That(ex!.ExistingName, Is.EqualTo("gadget "));
        Assert.That(ex.IsPluralName, Is.False);
        _metaverseRepo.Verify(r => r.UpdateMetaverseObjectTypeAsync(It.IsAny<MetaverseObjectType>()), Times.Never);
    }

    [Test]
    public void RenameMetaverseObjectTypeAsync_WithPluralNameClash_ThrowsAsync()
    {
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(5, false)).ReturnsAsync(ObjectType());
        ExistingNames(new NamedItem<int>(5, "Device"), new NamedItem<int>(9, "Widget"));
        ExistingPluralNames(new NamedItem<int>(5, "Devices"), new NamedItem<int>(9, "WIDGETS"));

        var ex = Assert.ThrowsAsync<NameConflictException>(
            () => _jim.Metaverse.RenameMetaverseObjectTypeAsync(5, "Gadget", "Widgets", null, TestUtilities.GetInitiatedBy()));

        Assert.That(ex!.ExistingName, Is.EqualTo("WIDGETS"));
        Assert.That(ex.IsPluralName, Is.True);
        _metaverseRepo.Verify(r => r.UpdateMetaverseObjectTypeAsync(It.IsAny<MetaverseObjectType>()), Times.Never);
    }

    [Test]
    public async Task RenameMetaverseObjectTypeAsync_ChangingOnlyTheCase_IsAllowedAsync()
    {
        var objectType = ObjectType();
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(5, false)).ReturnsAsync(objectType);
        ExistingNames(new NamedItem<int>(5, "Device"));
        ExistingPluralNames(new NamedItem<int>(5, "Devices"));
        _metaverseRepo.Setup(r => r.UpdateMetaverseObjectTypeAsync(objectType)).Returns(Task.CompletedTask);

        await _jim.Metaverse.RenameMetaverseObjectTypeAsync(5, "DEVICE", "DEVICES", null, TestUtilities.GetInitiatedBy());

        Assert.That(objectType.Name, Is.EqualTo("DEVICE"));
        Assert.That(objectType.PluralName, Is.EqualTo("DEVICES"));
        _metaverseRepo.Verify(r => r.UpdateMetaverseObjectTypeAsync(objectType), Times.Once);
    }

    private void ExistingNames(params NamedItem<int>[] objectTypes) =>
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeIdsAndNamesAsync()).ReturnsAsync(objectTypes.ToList());

    private void ExistingPluralNames(params NamedItem<int>[] objectTypes) =>
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeIdsAndPluralNamesAsync()).ReturnsAsync(objectTypes.ToList());

    [Test]
    public async Task RenameMetaverseObjectTypeAsync_WithUniqueNames_UpdatesThroughAuditedPathAsync()
    {
        var objectType = ObjectType();
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(5, false)).ReturnsAsync(objectType);
        _metaverseRepo.Setup(r => r.UpdateMetaverseObjectTypeAsync(objectType)).Returns(Task.CompletedTask);

        await _jim.Metaverse.RenameMetaverseObjectTypeAsync(5, "Gadget", "Gadgets", "Devices", TestUtilities.GetInitiatedBy());

        Assert.That(objectType.Name, Is.EqualTo("Gadget"));
        Assert.That(objectType.PluralName, Is.EqualTo("Gadgets"));
        Assert.That(objectType.Icon, Is.EqualTo("Devices"));
        _metaverseRepo.Verify(r => r.UpdateMetaverseObjectTypeAsync(objectType), Times.Once);
    }

    [Test]
    public async Task RenameMetaverseObjectTypeAsync_WithBlankIcon_ClearsIconAsync()
    {
        var objectType = ObjectType();
        objectType.Icon = "Devices";
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(5, false)).ReturnsAsync(objectType);
        _metaverseRepo.Setup(r => r.UpdateMetaverseObjectTypeAsync(objectType)).Returns(Task.CompletedTask);

        await _jim.Metaverse.RenameMetaverseObjectTypeAsync(5, "Device", "Devices", "  ", TestUtilities.GetInitiatedBy());

        Assert.That(objectType.Icon, Is.Null);
    }
}
