// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Exceptions;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Utility;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Orchestration tests for the custom Metaverse Attribute lifecycle added in #377 (Phase 1): case-insensitive
/// uniqueness, audited rename, bind/unassign, the values-only hard block, and the references-cascade delete with
/// parent + child Activity audit. These exercise the <see cref="JIM.Application.Servers.MetaverseServer"/> logic over
/// a mocked repository; the repository queries themselves (per-type counts, reference discovery, cascade ordering,
/// case-insensitive SQL) are verified against real PostgreSQL in <c>MetaverseAttributeCustomDatabaseTests</c>.
/// </summary>
[TestFixture]
public class MetaverseServerCustomAttributeTests
{
    private Mock<IRepository> _repo = null!;
    private Mock<IMetaverseRepository> _metaverseRepo = null!;
    private Mock<IActivityRepository> _activityRepo = null!;
    private List<Activity> _createdActivities = null!;
    private JimApplication _jim = null!;

    [SetUp]
    public void SetUp()
    {
        _repo = new Mock<IRepository>();
        // Nothing reads any attribute unless a test says otherwise (#2265).
        var attributeReaderConnectedSystems = new Mock<IConnectedSystemRepository>();
        attributeReaderConnectedSystems.Setup(r => r.GetAttributeReaderCandidatesAsync()).ReturnsAsync(() => []);
        _repo.Setup(r => r.ConnectedSystems).Returns(attributeReaderConnectedSystems.Object);
        var attributeReaderExampleData = new Mock<IExampleDataRepository>();
        attributeReaderExampleData.Setup(r => r.GetAttributeReaderCandidatesAsync()).ReturnsAsync(() => []);
        _repo.Setup(r => r.ExampleData).Returns(attributeReaderExampleData.Object);
        _metaverseRepo = new Mock<IMetaverseRepository>();
        _activityRepo = new Mock<IActivityRepository>();
        _repo.Setup(r => r.Metaverse).Returns(_metaverseRepo.Object);
        _repo.Setup(r => r.Activity).Returns(_activityRepo.Object);

        _createdActivities = [];
        _activityRepo.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(_createdActivities.Add)
            .Returns(Task.CompletedTask);
        _activityRepo.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>())).Returns(Task.CompletedTask);

        _jim = new JimApplication(_repo.Object);
    }

    [TearDown]
    public void TearDown() => _jim.Dispose();

    private static MetaverseAttribute Attribute(int id = 42, string name = "costCentre", bool builtIn = false) =>
        new() { Id = id, Name = name, BuiltIn = builtIn };

    #region case-insensitive uniqueness

    private void ExistingAttributeNames(params NamedItem<int>[] attributes) =>
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeIdsAndNamesAsync()).ReturnsAsync(attributes.ToList());

    [Test]
    public async Task IsMetaverseAttributeNameUniqueAsync_ComparesIgnoringCaseAndSurroundingSpacesAsync()
    {
        ExistingAttributeNames(new NamedItem<int>(3, "CostCentre"));

        var result = await _jim.Metaverse.IsMetaverseAttributeNameUniqueAsync(" costCentre ");

        Assert.That(result, Is.False);
    }

    [Test]
    public async Task IsMetaverseAttributeNameUniqueAsync_WithWhitespaceName_ReturnsFalseWithoutQueryingAsync()
    {
        var result = await _jim.Metaverse.IsMetaverseAttributeNameUniqueAsync("   ");

        Assert.That(result, Is.False);
        _metaverseRepo.Verify(r => r.GetMetaverseAttributeIdsAndNamesAsync(), Times.Never);
    }

    #endregion

    #region rename

    [Test]
    public async Task RenameMetaverseAttributeAsync_WithCaseInsensitiveClash_ThrowsConflictAsync()
    {
        // 'CostCentre' already exists; renaming another attribute to 'costCentre' must clash case-insensitively.
        var attribute = Attribute(id: 7, name: "buildingCode");
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(7, true)).ReturnsAsync(attribute);
        ExistingAttributeNames(new NamedItem<int>(3, "CostCentre"), new NamedItem<int>(7, "buildingCode"));

        var ex = Assert.ThrowsAsync<NameConflictException>(
            () => _jim.Metaverse.RenameMetaverseAttributeAsync(7, "costCentre", TestUtilities.GetInitiatedBy()));

        Assert.That(ex!.RequestedName, Is.EqualTo("costCentre"));
        Assert.That(ex.ExistingName, Is.EqualTo("CostCentre"));
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    [Test]
    public async Task RenameMetaverseAttributeAsync_WithBuiltIn_ThrowsAsync()
    {
        var attribute = Attribute(id: 1, name: "Display Name", builtIn: true);
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(1, true)).ReturnsAsync(attribute);

        Assert.ThrowsAsync<InvalidOperationException>(
            () => _jim.Metaverse.RenameMetaverseAttributeAsync(1, "somethingElse", TestUtilities.GetInitiatedBy()));

        _metaverseRepo.Verify(r => r.GetMetaverseAttributeIdsAndNamesAsync(), Times.Never);
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    [Test]
    public async Task RenameMetaverseAttributeAsync_WithUniqueName_UpdatesThroughAuditedPathAsync()
    {
        var attribute = Attribute(id: 7, name: "oldName");
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(7, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.UpdateMetaverseAttributeAsync(attribute)).Returns(Task.CompletedTask);

        await _jim.Metaverse.RenameMetaverseAttributeAsync(7, "newName", TestUtilities.GetInitiatedBy());

        Assert.That(attribute.Name, Is.EqualTo("newName"));
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(attribute), Times.Once);
        // The audited path records an Activity for the rename.
        _activityRepo.Verify(r => r.CreateActivityAsync(It.IsAny<Activity>()), Times.AtLeastOnce);
    }

    #endregion

    #region bind

    [Test]
    public async Task BindAttributeToObjectTypeAsync_BindsAndRecordsActivityAsync()
    {
        var attribute = Attribute(id: 7);
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(7, false)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.AddAttributeObjectTypeBindingAsync(7, 3)).Returns(Task.CompletedTask);

        await _jim.Metaverse.BindAttributeToObjectTypeAsync(7, 3, TestUtilities.GetInitiatedBy());

        _metaverseRepo.Verify(r => r.AddAttributeObjectTypeBindingAsync(7, 3), Times.Once);
        Assert.That(_createdActivities, Has.Count.EqualTo(1));
        Assert.That(_createdActivities[0].TargetType, Is.EqualTo(ActivityTargetType.MetaverseAttribute));
    }

    [Test]
    public async Task BindAttributeToObjectTypeAsync_WithBuiltIn_ThrowsAsync()
    {
        var attribute = Attribute(id: 1, name: "Display Name", builtIn: true);
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(1, false)).ReturnsAsync(attribute);

        Assert.ThrowsAsync<InvalidOperationException>(
            () => _jim.Metaverse.BindAttributeToObjectTypeAsync(1, 3, TestUtilities.GetInitiatedBy()));

        _metaverseRepo.Verify(r => r.AddAttributeObjectTypeBindingAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    #endregion

    #region delete: values-only hard block

    [Test]
    public async Task DeleteMetaverseAttributeWithCascadeAsync_WithStoredValues_RefusesAndReportsPerTypeCountsAsync()
    {
        var attribute = Attribute();
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountsByTypeAsync(42)).ReturnsAsync(
        [
            new AttributeObjectTypeValueCount { MetaverseObjectTypeId = 1, MetaverseObjectTypeName = "User", ObjectCount = 1200 },
            new AttributeObjectTypeValueCount { MetaverseObjectTypeId = 2, MetaverseObjectTypeName = "Group", ObjectCount = 323 }
        ]);
        _metaverseRepo.Setup(r => r.GetAttributeReferencesAsync(42)).ReturnsAsync([]);

        var impact = await _jim.Metaverse.DeleteMetaverseAttributeWithCascadeAsync(attribute, TestUtilities.GetInitiatedBy());

        Assert.That(impact.BlockedByValues, Is.True);
        Assert.That(impact.Deleted, Is.False);
        Assert.That(impact.TotalObjectsWithValues, Is.EqualTo(1523));
        Assert.That(impact.ObjectTypeValueCounts, Has.Count.EqualTo(2));
        // No destructive action, and no audit Activity was opened.
        _metaverseRepo.Verify(r => r.CascadeDeleteMetaverseAttributeAsync(It.IsAny<int>()), Times.Never);
        Assert.That(_createdActivities, Is.Empty);
    }

    [Test]
    public async Task DeleteMetaverseAttributeWithCascadeAsync_WithBuiltIn_ThrowsAsync()
    {
        var attribute = Attribute(id: 1, name: "Display Name", builtIn: true);

        Assert.ThrowsAsync<InvalidOperationException>(
            () => _jim.Metaverse.DeleteMetaverseAttributeWithCascadeAsync(attribute, TestUtilities.GetInitiatedBy()));

        _metaverseRepo.Verify(r => r.CascadeDeleteMetaverseAttributeAsync(It.IsAny<int>()), Times.Never);
    }

    #endregion

    #region delete: references cascade with parent + child audit

    [Test]
    public async Task DeleteMetaverseAttributeWithCascadeAsync_WithReferencesNoValues_CascadesAndAuditsChildrenAsync()
    {
        var attribute = Attribute();
        var references = new List<AttributeReference>
        {
            new() { Kind = AttributeReferenceKind.Binding, Id = 1, Description = "Object Type binding: User" },
            new() { Kind = AttributeReferenceKind.ImportAttributeFlow, Id = 10, SyncRuleId = 5, SyncRuleName = "Import Users", Description = "Import Attribute Flow in Synchronisation Rule 'Import Users'" },
            new() { Kind = AttributeReferenceKind.ScopingCriterion, Id = 22, Description = "Scoping criterion 22" }
        };
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountsByTypeAsync(42)).ReturnsAsync([]);
        _metaverseRepo.Setup(r => r.GetAttributeReferencesAsync(42)).ReturnsAsync(references);
        _metaverseRepo.Setup(r => r.CascadeDeleteMetaverseAttributeAsync(42)).Returns(Task.CompletedTask);

        var impact = await _jim.Metaverse.DeleteMetaverseAttributeWithCascadeAsync(attribute, TestUtilities.GetInitiatedBy());

        Assert.That(impact.Deleted, Is.True);
        Assert.That(impact.BlockedByValues, Is.False);
        Assert.That(impact.RequiresConfirmation, Is.True);
        _metaverseRepo.Verify(r => r.CascadeDeleteMetaverseAttributeAsync(42), Times.Once);

        // Audit shape: exactly one parent (no ParentActivityId), and a child per reference plus one for the
        // attribute removal itself.
        var parents = _createdActivities.Where(a => a.ParentActivityId == null).ToList();
        Assert.That(parents, Has.Count.EqualTo(1), "there must be exactly one parent delete Activity");
        var parent = parents[0];
        Assert.That(parent.TargetType, Is.EqualTo(ActivityTargetType.MetaverseAttribute));
        Assert.That(parent.TargetOperationType, Is.EqualTo(ActivityTargetOperationType.Delete));

        var children = _createdActivities.Where(a => a.ParentActivityId == parent.Id && !ReferenceEquals(a, parent)).ToList();
        Assert.That(children, Has.Count.EqualTo(references.Count + 1),
            "one child Activity per removed reference, plus one for the attribute removal");
        Assert.That(children.Count(c => c.TargetType == ActivityTargetType.MetaverseAttribute && c.Message!.Contains("Removed Metaverse Attribute")), Is.EqualTo(1));
    }

    [Test]
    public async Task DeleteMetaverseAttributeWithCascadeAsync_WithExtendedReferenceKinds_AuditsEachAsChildWithCorrectTargetTypeAsync()
    {
        var attribute = Attribute();
        var references = new List<AttributeReference>
        {
            new() { Kind = AttributeReferenceKind.ExportAttributeFlowMapping, Id = 11, SyncRuleId = 5, SyncRuleName = "Export Users", Description = "Export mapping (source-less)" },
            new() { Kind = AttributeReferenceKind.ObjectMatchingRuleTarget, Id = 30, Description = "Object Matching Rule" },
            new() { Kind = AttributeReferenceKind.PredefinedSearchAttribute, Id = 40, Description = "Predefined Search column" },
            new() { Kind = AttributeReferenceKind.PredefinedSearchCriterion, Id = 41, Description = "Predefined Search criterion" },
            new() { Kind = AttributeReferenceKind.ExampleDataTemplateAttribute, Id = 50, Description = "Example Data template attribute" },
            new() { Kind = AttributeReferenceKind.ExampleDataTemplateAttributeDependency, Id = 51, Description = "Example Data dependency" },
            new() { Kind = AttributeReferenceKind.ServiceSettingsSsoIdentifier, Id = 1, Description = "SSO mapping (cleared)" }
        };
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountsByTypeAsync(42)).ReturnsAsync([]);
        _metaverseRepo.Setup(r => r.GetAttributeReferencesAsync(42)).ReturnsAsync(references);
        _metaverseRepo.Setup(r => r.CascadeDeleteMetaverseAttributeAsync(42)).Returns(Task.CompletedTask);

        var impact = await _jim.Metaverse.DeleteMetaverseAttributeWithCascadeAsync(attribute, TestUtilities.GetInitiatedBy());

        Assert.That(impact.Deleted, Is.True);
        _metaverseRepo.Verify(r => r.CascadeDeleteMetaverseAttributeAsync(42), Times.Once);

        var parent = _createdActivities.Single(a => a.ParentActivityId == null);
        var children = _createdActivities.Where(a => a.ParentActivityId == parent.Id && !ReferenceEquals(a, parent)).ToList();
        Assert.That(children, Has.Count.EqualTo(references.Count + 1), "one child per reference plus the attribute removal");

        // Each new reference kind is audited under the correct Activity target type.
        Assert.That(children.Count(c => c.TargetType == ActivityTargetType.PredefinedSearch), Is.EqualTo(2));
        Assert.That(children.Count(c => c.TargetType == ActivityTargetType.ExampleDataTemplate), Is.EqualTo(2));
        Assert.That(children.Count(c => c.TargetType == ActivityTargetType.ServiceSetting), Is.EqualTo(1));
        // ObjectMatchingRuleTarget maps to ObjectMatchingRule; ExportAttributeFlowMapping to SynchronisationRule.
        Assert.That(children.Count(c => c.TargetType == ActivityTargetType.ObjectMatchingRule), Is.EqualTo(1));
        Assert.That(children.Count(c => c.TargetType == ActivityTargetType.SynchronisationRule), Is.EqualTo(1));
        Assert.That(children.Count(c => c.TargetType == ActivityTargetType.MetaverseAttribute && c.Message!.Contains("Removed Metaverse Attribute")), Is.EqualTo(1));
    }

    [Test]
    public async Task DeleteMetaverseAttributeWithCascadeAsync_WithNoReferencesOrValues_DeletesWithoutConfirmationAsync()
    {
        var attribute = Attribute();
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountsByTypeAsync(42)).ReturnsAsync([]);
        _metaverseRepo.Setup(r => r.GetAttributeReferencesAsync(42)).ReturnsAsync([]);
        _metaverseRepo.Setup(r => r.CascadeDeleteMetaverseAttributeAsync(42)).Returns(Task.CompletedTask);

        var impact = await _jim.Metaverse.DeleteMetaverseAttributeWithCascadeAsync(attribute, TestUtilities.GetInitiatedBy());

        Assert.That(impact.Deleted, Is.True);
        Assert.That(impact.RequiresConfirmation, Is.False);
        _metaverseRepo.Verify(r => r.CascadeDeleteMetaverseAttributeAsync(42), Times.Once);
    }

    #endregion

    #region unassign

    private void SetUpUnassign(int attributeId, int objectTypeId, bool builtIn, int objectsWithValues, List<AttributeReference> references)
    {
        var attribute = new MetaverseAttribute
        {
            Id = attributeId, Name = "costCentre", BuiltIn = builtIn,
            MetaverseObjectTypes = [new MetaverseObjectType { Id = objectTypeId, Name = "User" }]
        };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeWithObjectTypesAsync(attributeId, false)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(objectTypeId, false)).ReturnsAsync(new MetaverseObjectType { Id = objectTypeId, Name = "User" });
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountByTypeAsync(attributeId, objectTypeId)).ReturnsAsync(objectsWithValues);
        _metaverseRepo.Setup(r => r.GetAttributeReferencesForObjectTypeAsync(attributeId, objectTypeId)).ReturnsAsync(references);
        _metaverseRepo.Setup(r => r.CascadeUnassignAttributeFromObjectTypeAsync(attributeId, objectTypeId)).Returns(Task.CompletedTask);
    }

    private static AttributeReference BindingRef(int objectTypeId = 1) =>
        new() { Kind = AttributeReferenceKind.Binding, Id = objectTypeId, MetaverseObjectTypeId = objectTypeId, MetaverseObjectTypeName = "User", Description = "Object Type binding: User" };

    [Test]
    public async Task UnassignAttributeFromObjectTypeAsync_WithValuesOfThatType_RefusesAsync()
    {
        SetUpUnassign(42, 1, builtIn: false, objectsWithValues: 450, references: [BindingRef()]);

        var impact = await _jim.Metaverse.UnassignAttributeFromObjectTypeAsync(42, 1, TestUtilities.GetInitiatedBy());

        Assert.That(impact.BlockedByValues, Is.True);
        Assert.That(impact.Unassigned, Is.False);
        Assert.That(impact.ObjectsWithValues, Is.EqualTo(450));
        _metaverseRepo.Verify(r => r.CascadeUnassignAttributeFromObjectTypeAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Test]
    public async Task UnassignAttributeFromObjectTypeAsync_BindingOnly_UnassignsWithoutConfirmationAsync()
    {
        SetUpUnassign(42, 1, builtIn: false, objectsWithValues: 0, references: [BindingRef()]);

        var impact = await _jim.Metaverse.UnassignAttributeFromObjectTypeAsync(42, 1, TestUtilities.GetInitiatedBy());

        Assert.That(impact.Unassigned, Is.True);
        Assert.That(impact.RequiresConfirmation, Is.False, "removing only the binding needs no type-the-name confirmation");
        _metaverseRepo.Verify(r => r.CascadeUnassignAttributeFromObjectTypeAsync(42, 1), Times.Once);
        // One parent Activity, one child for the binding.
        var parent = _createdActivities.Single(a => a.ParentActivityId == null);
        Assert.That(_createdActivities.Count(a => a.ParentActivityId == parent.Id), Is.EqualTo(1));
    }

    [Test]
    public async Task UnassignAttributeFromObjectTypeAsync_WithTypeScopedReferences_CascadesAndAuditsChildrenAsync()
    {
        var references = new List<AttributeReference>
        {
            BindingRef(),
            new() { Kind = AttributeReferenceKind.ImportAttributeFlow, Id = 10, SyncRuleId = 5, SyncRuleName = "Import Users (User)", Description = "Import Attribute Flow in Synchronisation Rule 'Import Users (User)'" },
            new() { Kind = AttributeReferenceKind.ScopingCriterion, Id = 22, Description = "Scoping criterion 22" }
        };
        SetUpUnassign(42, 1, builtIn: false, objectsWithValues: 0, references: references);

        var impact = await _jim.Metaverse.UnassignAttributeFromObjectTypeAsync(42, 1, TestUtilities.GetInitiatedBy());

        Assert.That(impact.Unassigned, Is.True);
        Assert.That(impact.RequiresConfirmation, Is.True, "removing references beyond the binding requires confirmation");
        _metaverseRepo.Verify(r => r.CascadeUnassignAttributeFromObjectTypeAsync(42, 1), Times.Once);

        var parent = _createdActivities.Single(a => a.ParentActivityId == null);
        var children = _createdActivities.Where(a => a.ParentActivityId == parent.Id && !ReferenceEquals(a, parent)).ToList();
        Assert.That(children, Has.Count.EqualTo(references.Count), "one child Activity per type-scoped reference, including the binding");
        // Import flow and scoping criterion both audit under the Synchronisation Rule target type.
        Assert.That(children.Count(c => c.TargetType == ActivityTargetType.SynchronisationRule), Is.EqualTo(2));
        Assert.That(children.Count(c => c.TargetType == ActivityTargetType.MetaverseObjectType), Is.EqualTo(1), "the binding removal is audited under the Object Type");
    }

    [Test]
    public async Task UnassignAttributeFromObjectTypeAsync_WithBuiltIn_ThrowsAsync()
    {
        SetUpUnassign(1, 1, builtIn: true, objectsWithValues: 0, references: [BindingRef()]);

        Assert.ThrowsAsync<InvalidOperationException>(
            () => _jim.Metaverse.UnassignAttributeFromObjectTypeAsync(1, 1, TestUtilities.GetInitiatedBy()));

        _metaverseRepo.Verify(r => r.CascadeUnassignAttributeFromObjectTypeAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    #endregion

    #region create

    [Test]
    public void CreateMetaverseAttributeAsync_MultiValuedBoolean_ThrowsAndCreatesNothingAsync()
    {
        var attribute = new MetaverseAttribute { Name = "isContractor", Type = AttributeDataType.Boolean, AttributePlurality = AttributePlurality.MultiValued };

        var ex = Assert.ThrowsAsync<UnsupportedAttributePluralityException>(
            () => _jim.Metaverse.CreateMetaverseAttributeAsync(attribute, TestUtilities.GetInitiatedBy()));

        Assert.That(ex!.DataType, Is.EqualTo(AttributeDataType.Boolean));
        _metaverseRepo.Verify(r => r.CreateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
        Assert.That(_createdActivities, Is.Empty);
    }

    [Test]
    public void CreateMetaverseAttributeAsync_MultiValuedBooleanByApiKey_ThrowsAndCreatesNothingAsync()
    {
        var attribute = new MetaverseAttribute { Name = "isContractor", Type = AttributeDataType.Boolean, AttributePlurality = AttributePlurality.MultiValued };
        var apiKey = new JIM.Models.Security.ApiKey { Id = Guid.NewGuid(), Name = "k", KeyHash = "h", KeyPrefix = "p", IsEnabled = true, Created = DateTime.UtcNow };

        Assert.ThrowsAsync<UnsupportedAttributePluralityException>(
            () => _jim.Metaverse.CreateMetaverseAttributeAsync(attribute, apiKey));

        _metaverseRepo.Verify(r => r.CreateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
        Assert.That(_createdActivities, Is.Empty);
    }

    [Test]
    public async Task CreateMetaverseAttributeAsync_SingleValuedBoolean_CreatesAsync()
    {
        var attribute = new MetaverseAttribute { Name = "isContractor", Type = AttributeDataType.Boolean, AttributePlurality = AttributePlurality.SingleValued };
        _metaverseRepo.Setup(r => r.CreateMetaverseAttributeAsync(attribute)).Returns(Task.CompletedTask);

        await _jim.Metaverse.CreateMetaverseAttributeAsync(attribute, TestUtilities.GetInitiatedBy());

        _metaverseRepo.Verify(r => r.CreateMetaverseAttributeAsync(attribute), Times.Once);
    }

    #endregion

    #region type / plurality change

    [Test]
    public async Task ChangeMetaverseAttributeSchemaAsync_WithStoredValues_RefusesAsync()
    {
        var attribute = Attribute();
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(77);

        var impact = await _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(
            42, AttributeDataType.Number, AttributePlurality.MultiValued, TestUtilities.GetInitiatedBy());

        Assert.That(impact.BlockedByValues, Is.True);
        Assert.That(impact.Applied, Is.False);
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    [Test]
    public async Task ChangeMetaverseAttributeSchemaAsync_NoValues_AppliesThroughAuditedPathAsync()
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "costCentre", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(0);
        _metaverseRepo.Setup(r => r.UpdateMetaverseAttributeAsync(attribute)).Returns(Task.CompletedTask);

        var impact = await _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(
            42, AttributeDataType.Number, AttributePlurality.MultiValued, TestUtilities.GetInitiatedBy());

        Assert.That(impact.Applied, Is.True);
        Assert.That(attribute.Type, Is.EqualTo(AttributeDataType.Number));
        Assert.That(attribute.AttributePlurality, Is.EqualTo(AttributePlurality.MultiValued));
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(attribute), Times.Once);
    }

    /// <summary>
    /// The one schema change stored values do not block (#2153, D3): same type, single-valued to multi-valued. Every
    /// value held is still a valid member of the wider set, so the change goes through the same audited path as any
    /// other schema change.
    /// </summary>
    [Test]
    public async Task ChangeMetaverseAttributeSchemaAsync_WideningWithStoredValues_AppliesThroughAuditedPathAsync()
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "dSCorePropagationData", Type = AttributeDataType.DateTime, AttributePlurality = AttributePlurality.SingleValued };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(77);
        _metaverseRepo.Setup(r => r.UpdateMetaverseAttributeAsync(attribute)).Returns(Task.CompletedTask);

        var impact = await _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(
            42, AttributeDataType.DateTime, AttributePlurality.MultiValued, TestUtilities.GetInitiatedBy(), "Widen after upgrade");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(impact.Applied, Is.True);
            Assert.That(impact.IsLosslessWidening, Is.True);
            Assert.That(impact.BlockedByValues, Is.False);
            Assert.That(impact.TotalObjectsWithValues, Is.EqualTo(77));
            Assert.That(attribute.Type, Is.EqualTo(AttributeDataType.DateTime));
            Assert.That(attribute.AttributePlurality, Is.EqualTo(AttributePlurality.MultiValued));
            Assert.That(_createdActivities.Where(a =>
                    a.TargetType == ActivityTargetType.MetaverseAttribute &&
                    a.TargetOperationType == ActivityTargetOperationType.Update &&
                    a.TargetName == "dSCorePropagationData"),
                Has.Exactly(1).Items, "the widening is audited like any other schema change");
        }
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(attribute), Times.Once);
    }

    /// <summary>
    /// Every change other than the lossless widening stays blocked by stored values, and nothing is written or audited.
    /// </summary>
    [TestCase(AttributeDataType.Text, AttributePlurality.SingleValued, AttributeDataType.Number, AttributePlurality.SingleValued, TestName = "Refuses a type change")]
    [TestCase(AttributeDataType.Text, AttributePlurality.SingleValued, AttributeDataType.Number, AttributePlurality.MultiValued, TestName = "Refuses a type change while widening")]
    [TestCase(AttributeDataType.Text, AttributePlurality.MultiValued, AttributeDataType.Text, AttributePlurality.SingleValued, TestName = "Refuses multi-valued to single-valued")]
    [TestCase(AttributeDataType.DateTime, AttributePlurality.MultiValued, AttributeDataType.Text, AttributePlurality.MultiValued, TestName = "Refuses a type change on a multi-valued attribute")]
    public async Task ChangeMetaverseAttributeSchemaAsync_AnyOtherChangeWithStoredValues_RefusesAndWritesNothingAsync(
        AttributeDataType currentType, AttributePlurality currentPlurality, AttributeDataType newType, AttributePlurality newPlurality)
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "costCentre", Type = currentType, AttributePlurality = currentPlurality };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(3);

        var impact = await _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(42, newType, newPlurality, TestUtilities.GetInitiatedBy());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(impact.Applied, Is.False);
            Assert.That(impact.BlockedByValues, Is.True);
            Assert.That(impact.IsLosslessWidening, Is.False);
            Assert.That(attribute.Type, Is.EqualTo(currentType), "a refused change must leave the attribute as it was");
            Assert.That(attribute.AttributePlurality, Is.EqualTo(currentPlurality));
            Assert.That(_createdActivities, Is.Empty);
        }
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    /// <summary>
    /// Submitting the attribute's current type and plurality is a no-op, whether or not Metaverse Objects hold values:
    /// it succeeds, writes nothing, and records no Activity, because no change happened.
    /// </summary>
    [TestCase(AttributeDataType.Text, AttributePlurality.MultiValued, 77, TestName = "No-op on a multi-valued attribute holding values")]
    [TestCase(AttributeDataType.DateTime, AttributePlurality.SingleValued, 3, TestName = "No-op on a single-valued attribute holding values")]
    [TestCase(AttributeDataType.Number, AttributePlurality.SingleValued, 0, TestName = "No-op on an attribute holding no values")]
    public async Task ChangeMetaverseAttributeSchemaAsync_UnchangedTypeAndPlurality_SucceedsAndRecordsNoChangeAsync(
        AttributeDataType type, AttributePlurality plurality, int objectsWithValues)
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "costCentre", Type = type, AttributePlurality = plurality };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(objectsWithValues);

        var impact = await _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(42, type, plurality, TestUtilities.GetInitiatedBy(), "Resubmitted");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(impact.Applied, Is.True, "the requested schema is in effect");
            Assert.That(impact.IsUnchanged, Is.True);
            Assert.That(impact.BlockedByValues, Is.False);
            Assert.That(attribute.Type, Is.EqualTo(type));
            Assert.That(attribute.AttributePlurality, Is.EqualTo(plurality));
            Assert.That(_createdActivities, Is.Empty, "a change that did not happen must not be audited");
        }
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    /// <summary>
    /// The Boolean rule runs before the no-op check, so resubmitting a multi-valued Boolean (one saved before the rule
    /// existed) is still refused rather than waved through as no change.
    /// </summary>
    [Test]
    public void ChangeMetaverseAttributeSchemaAsync_UnchangedMultiValuedBoolean_StillThrowsAsync()
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "isContractor", Type = AttributeDataType.Boolean, AttributePlurality = AttributePlurality.MultiValued };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(5);

        Assert.ThrowsAsync<UnsupportedAttributePluralityException>(
            () => _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(
                42, AttributeDataType.Boolean, AttributePlurality.MultiValued, TestUtilities.GetInitiatedBy()));

        Assert.That(_createdActivities, Is.Empty);
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    [Test]
    public async Task EvaluateAttributeSchemaChangeAsync_ReportsTheCurrentAndProposedSchemaAsync()
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "costCentre", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued };
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(5);

        var impact = await _jim.Metaverse.EvaluateAttributeSchemaChangeAsync(attribute, AttributeDataType.Text, AttributePlurality.MultiValued);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(impact.CurrentType, Is.EqualTo(AttributeDataType.Text));
            Assert.That(impact.CurrentPlurality, Is.EqualTo(AttributePlurality.SingleValued));
            Assert.That(impact.ProposedType, Is.EqualTo(AttributeDataType.Text));
            Assert.That(impact.ProposedPlurality, Is.EqualTo(AttributePlurality.MultiValued));
            Assert.That(impact.TotalObjectsWithValues, Is.EqualTo(5));
            Assert.That(impact.IsLosslessWidening, Is.True);
            Assert.That(impact.Applied, Is.False, "evaluating changes nothing");
        }
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    [Test]
    public void ChangeMetaverseAttributeSchemaAsync_ToMultiValuedBoolean_ThrowsAndChangesNothingAsync()
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "isContractor", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(0);

        var ex = Assert.ThrowsAsync<UnsupportedAttributePluralityException>(
            () => _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(
                42, AttributeDataType.Boolean, AttributePlurality.MultiValued, TestUtilities.GetInitiatedBy()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.DataType, Is.EqualTo(AttributeDataType.Boolean));
            Assert.That(attribute.Type, Is.EqualTo(AttributeDataType.Text));
            Assert.That(attribute.AttributePlurality, Is.EqualTo(AttributePlurality.SingleValued));
        }
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    [Test]
    public async Task ChangeMetaverseAttributeSchemaAsync_ToSingleValuedBoolean_AppliesAsync()
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "isContractor", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.MultiValued };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(0);
        _metaverseRepo.Setup(r => r.UpdateMetaverseAttributeAsync(attribute)).Returns(Task.CompletedTask);

        var impact = await _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(
            42, AttributeDataType.Boolean, AttributePlurality.SingleValued, TestUtilities.GetInitiatedBy());

        Assert.That(impact.Applied, Is.True);
        Assert.That(attribute.Type, Is.EqualTo(AttributeDataType.Boolean));
    }

    [Test]
    public async Task ChangeMetaverseAttributeSchemaAsync_WithBuiltIn_ThrowsAsync()
    {
        var attribute = Attribute(id: 1, name: "Display Name", builtIn: true);
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(1, true)).ReturnsAsync(attribute);

        Assert.ThrowsAsync<InvalidOperationException>(
            () => _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(
                1, AttributeDataType.Number, AttributePlurality.SingleValued, TestUtilities.GetInitiatedBy()));

        _metaverseRepo.Verify(r => r.GetAttributeValueObjectCountAsync(It.IsAny<int>()), Times.Never);
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    #endregion

    #region contribution mode (#3059)

    [Test]
    public void CreateMetaverseAttributeAsync_SingleValuedAccumulate_ThrowsAndCreatesNothingAsync()
    {
        var attribute = new MetaverseAttribute { Name = "accountAuditLog", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, ContributionMode = AttributeContributionMode.Accumulate };

        var ex = Assert.ThrowsAsync<UnsupportedContributionModeException>(
            () => _jim.Metaverse.CreateMetaverseAttributeAsync(attribute, TestUtilities.GetInitiatedBy()));

        Assert.That(ex!.Plurality, Is.EqualTo(AttributePlurality.SingleValued));
        _metaverseRepo.Verify(r => r.CreateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
        Assert.That(_createdActivities, Is.Empty);
    }

    [Test]
    public void CreateMetaverseAttributeAsync_MultiValuedReferenceAccumulateByApiKey_ThrowsAndCreatesNothingAsync()
    {
        var attribute = new MetaverseAttribute { Name = "managers", Type = AttributeDataType.Reference, AttributePlurality = AttributePlurality.MultiValued, ContributionMode = AttributeContributionMode.Accumulate };
        var apiKey = new JIM.Models.Security.ApiKey { Id = Guid.NewGuid(), Name = "k", KeyHash = "h", KeyPrefix = "p", IsEnabled = true, Created = DateTime.UtcNow };

        var ex = Assert.ThrowsAsync<UnsupportedContributionModeException>(
            () => _jim.Metaverse.CreateMetaverseAttributeAsync(attribute, apiKey));

        Assert.That(ex!.DataType, Is.EqualTo(AttributeDataType.Reference));
        _metaverseRepo.Verify(r => r.CreateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
        Assert.That(_createdActivities, Is.Empty);
    }

    [Test]
    public void CreateMetaverseAttributeAsync_MultiValuedReferenceMerge_ThrowsWithoutTheAccumulateAdviceAsync()
    {
        var attribute = new MetaverseAttribute { Name = "members", Type = AttributeDataType.Reference, AttributePlurality = AttributePlurality.MultiValued, ContributionMode = AttributeContributionMode.Merge };

        var ex = Assert.ThrowsAsync<UnsupportedContributionModeException>(
            () => _jim.Metaverse.CreateMetaverseAttributeAsync(attribute, TestUtilities.GetInitiatedBy()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ContributionMode, Is.EqualTo(AttributeContributionMode.Merge));
            Assert.That(ex.Message, Does.Not.Contain("history"), "the text-history advice is for Accumulate, not Merge");
        }
        _metaverseRepo.Verify(r => r.CreateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    [Test]
    public async Task CreateMetaverseAttributeAsync_MultiValuedTextMerge_CreatesAsync()
    {
        var attribute = new MetaverseAttribute { Name = "emailAddresses", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.MultiValued, ContributionMode = AttributeContributionMode.Merge };
        _metaverseRepo.Setup(r => r.CreateMetaverseAttributeAsync(attribute)).Returns(Task.CompletedTask);

        await _jim.Metaverse.CreateMetaverseAttributeAsync(attribute, TestUtilities.GetInitiatedBy());

        _metaverseRepo.Verify(r => r.CreateMetaverseAttributeAsync(attribute), Times.Once);
    }

    [Test]
    public async Task CreateMetaverseAttributeAsync_MultiValuedTextAccumulate_CreatesAsync()
    {
        var attribute = new MetaverseAttribute { Name = "accountAuditLog", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.MultiValued, ContributionMode = AttributeContributionMode.Accumulate };
        _metaverseRepo.Setup(r => r.CreateMetaverseAttributeAsync(attribute)).Returns(Task.CompletedTask);

        await _jim.Metaverse.CreateMetaverseAttributeAsync(attribute, TestUtilities.GetInitiatedBy());

        _metaverseRepo.Verify(r => r.CreateMetaverseAttributeAsync(attribute), Times.Once);
    }

    [Test]
    public void UpdateMetaverseAttributeAsync_SingleValuedAccumulate_ThrowsAndUpdatesNothingAsync()
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "costCentre", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued, ContributionMode = AttributeContributionMode.Accumulate };

        Assert.ThrowsAsync<UnsupportedContributionModeException>(
            () => _jim.Metaverse.UpdateMetaverseAttributeAsync(attribute, TestUtilities.GetInitiatedBy()));

        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
        Assert.That(_createdActivities, Is.Empty);
    }

    [Test]
    public void ChangeMetaverseAttributeSchemaAsync_AccumulateToSingleValued_ThrowsAndChangesNothingAsync()
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "accountAuditLog", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.MultiValued, ContributionMode = AttributeContributionMode.Accumulate };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(0);

        Assert.ThrowsAsync<UnsupportedContributionModeException>(
            () => _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(
                42, AttributeDataType.Text, AttributePlurality.SingleValued, TestUtilities.GetInitiatedBy()));

        Assert.That(attribute.AttributePlurality, Is.EqualTo(AttributePlurality.MultiValued));
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    [Test]
    public void ChangeMetaverseAttributeSchemaAsync_AccumulateToReference_ThrowsAndChangesNothingAsync()
    {
        var attribute = new MetaverseAttribute { Id = 42, Name = "managerHistory", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.MultiValued, ContributionMode = AttributeContributionMode.Accumulate };
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(42, true)).ReturnsAsync(attribute);
        _metaverseRepo.Setup(r => r.GetAttributeValueObjectCountAsync(42)).ReturnsAsync(0);

        Assert.ThrowsAsync<UnsupportedContributionModeException>(
            () => _jim.Metaverse.ChangeMetaverseAttributeSchemaAsync(
                42, AttributeDataType.Reference, AttributePlurality.MultiValued, TestUtilities.GetInitiatedBy()));

        Assert.That(attribute.Type, Is.EqualTo(AttributeDataType.Text));
        _metaverseRepo.Verify(r => r.UpdateMetaverseAttributeAsync(It.IsAny<MetaverseAttribute>()), Times.Never);
    }

    #endregion
}
