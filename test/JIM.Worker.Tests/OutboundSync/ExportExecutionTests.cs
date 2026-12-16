// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.Worker.Tests.Models;
using JIM.Worker.Tests.Support;
using Microsoft.EntityFrameworkCore;
using MockQueryable.Moq;
using Moq;
using SyncRepository = JIM.InMemoryData.SyncRepository;

namespace JIM.Worker.Tests.OutboundSync;

/// <summary>
/// Tests for ExportExecutionServer - the Q5 (preview mode) and Q6 (retry with backoff) decisions.
/// </summary>
public class ExportExecutionTests
{
    #region accessors
    private Mock<JimDbContext> MockJimDbContext { get; set; } = null!;
    private List<Activity> ActivitiesData { get; set; } = null!;
    private Mock<DbSet<Activity>> MockDbSetActivities { get; set; } = null!;
    private List<ConnectedSystem> ConnectedSystemsData { get; set; } = null!;
    private List<ConnectedSystemObject> ConnectedSystemObjectsData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemObject>> MockDbSetConnectedSystemObjects { get; set; } = null!;
    private List<ConnectedSystemRunProfile> ConnectedSystemRunProfilesData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemRunProfile>> MockDbSetConnectedSystemRunProfiles { get; set; } = null!;
    private Mock<DbSet<ConnectedSystem>> MockDbSetConnectedSystems { get; set; } = null!;
    private List<ConnectedSystemObjectType> ConnectedSystemObjectTypesData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemObjectType>> MockDbSetConnectedSystemObjectTypes { get; set; } = null!;
    private List<ConnectedSystemObjectTypeAttribute> ConnectedSystemAttributesData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemObjectTypeAttribute>> MockDbSetConnectedSystemAttributes { get; set; } = null!;
    private List<ConnectedSystemPartition> ConnectedSystemPartitionsData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemPartition>> MockDbSetConnectedSystemPartitions { get; set; } = null!;
    private List<PendingExport> PendingExportsData { get; set; } = null!;
    private Mock<DbSet<PendingExport>> MockDbSetPendingExports { get; set; } = null!;
    private List<MetaverseObjectType> MetaverseObjectTypesData { get; set; } = null!;
    private Mock<DbSet<MetaverseObjectType>> MockDbSetMetaverseObjectTypes { get; set; } = null!;
    private List<MetaverseObject> MetaverseObjectsData { get; set; } = null!;
    private Mock<DbSet<MetaverseObject>> MockDbSetMetaverseObjects { get; set; } = null!;
    private List<SyncRule> SyncRulesData { get; set; } = null!;
    private Mock<DbSet<SyncRule>> MockDbSetSyncRules { get; set; } = null!;
    private JimApplication Jim { get; set; } = null!;
    private SyncRepository SyncRepo { get; set; } = null!;
    #endregion

    [TearDown]
    public void TearDown()
    {
        Jim?.Dispose();
    }

    [SetUp]
    public void Setup()
    {
        TestUtilities.SetEnvironmentVariables();

        // Set up the Connected System Run Profiles mock
        ConnectedSystemRunProfilesData = TestUtilities.GetConnectedSystemRunProfileData();
        MockDbSetConnectedSystemRunProfiles = ConnectedSystemRunProfilesData.BuildMockDbSet();

        // Set up the Activity mock
        var exportRunProfile = ConnectedSystemRunProfilesData.Single(rp => rp.Name == "Dummy Target System Export");
        ActivitiesData = TestUtilities.GetActivityData(exportRunProfile.RunType, exportRunProfile.Id);
        MockDbSetActivities = ActivitiesData.BuildMockDbSet();

        // Set up the Connected Systems mock
        ConnectedSystemsData = TestUtilities.GetConnectedSystemData();
        MockDbSetConnectedSystems = ConnectedSystemsData.BuildMockDbSet();

        // Set up the Connected System Object Types mock
        ConnectedSystemObjectTypesData = TestUtilities.GetConnectedSystemObjectTypeData();
        MockDbSetConnectedSystemObjectTypes = ConnectedSystemObjectTypesData.BuildMockDbSet();

        // Set up the Connected System Attributes mock (all attributes from all object types)
        ConnectedSystemAttributesData = ConnectedSystemObjectTypesData.SelectMany(t => t.Attributes).ToList();
        MockDbSetConnectedSystemAttributes = ConnectedSystemAttributesData.BuildMockDbSet();

        // Set up the Connected System Objects mock
        ConnectedSystemObjectsData = TestUtilities.GetConnectedSystemObjectData();
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();

        // Set up the Connected System Partitions mock
        ConnectedSystemPartitionsData = TestUtilities.GetConnectedSystemPartitionData();
        MockDbSetConnectedSystemPartitions = ConnectedSystemPartitionsData.BuildMockDbSet();

        // Set up the Pending Export objects mock
        PendingExportsData = new List<PendingExport>();
        MockDbSetPendingExports = PendingExportsData.BuildMockDbSet();

        // Set up the Metaverse Object Types mock
        MetaverseObjectTypesData = TestUtilities.GetMetaverseObjectTypeData();
        MockDbSetMetaverseObjectTypes = MetaverseObjectTypesData.BuildMockDbSet();

        // Set up the Metaverse Objects mock
        MetaverseObjectsData = TestUtilities.GetMetaverseObjectData();
        MockDbSetMetaverseObjects = MetaverseObjectsData.BuildMockDbSet();

        // Set up the Synchronisation Rule stub mocks
        SyncRulesData = TestUtilities.GetSyncRuleData();
        MockDbSetSyncRules = SyncRulesData.BuildMockDbSet();

        // Mock entity framework calls
        MockJimDbContext = new Mock<JimDbContext>();
        TestUtilities.SetUpEmptyConnectedSystemGraphMocks(MockJimDbContext);
        MockJimDbContext.Setup(m => m.Activities).Returns(MockDbSetActivities.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemAttributes).Returns(MockDbSetConnectedSystemAttributes.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjectTypes).Returns(MockDbSetConnectedSystemObjectTypes.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemPartitions).Returns(MockDbSetConnectedSystemPartitions.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemRunProfiles).Returns(MockDbSetConnectedSystemRunProfiles.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystems).Returns(MockDbSetConnectedSystems.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjectTypes).Returns(MockDbSetMetaverseObjectTypes.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);
        MockJimDbContext.Setup(m => m.PendingExports).Returns(MockDbSetPendingExports.Object);
        MockJimDbContext.Setup(m => m.SyncRules).Returns(MockDbSetSyncRules.Object);
        // Something in the export path under test dereferences ServiceSettingItems (via
        // Application.ServiceSettings); an empty mock lets it fall back to its default value
        // instead of throwing NullReferenceException.
        MockJimDbContext.Setup(m => m.ServiceSettingItems).Returns(new List<ServiceSetting>().BuildMockDbSet().Object);

        // Instantiate Jim using the mocked db context
        SyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First());
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);
    }

    /// <summary>
    /// Tests the Q5 decision: Preview Only mode returns previews without executing exports.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_PreviewOnlyMode_ReturnsPreviewsWithoutExecutingAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create a CSO to be updated
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        // Create a Pending Export
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "New Display Name"
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // Mock connector - use IConnector as the base type
        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.RunMode, Is.EqualTo(SyncRunMode.PreviewOnly));
        Assert.That(result.ProcessedPendingExportIds.Count, Is.GreaterThan(0), "Expected processed exports");
        Assert.That(result.ProcessedPendingExportIds, Does.Contain(pendingExport.Id));

        // Verify export details via the original Pending Export
        Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Update));
        Assert.That(pendingExport.AttributeValueChanges.Count, Is.EqualTo(1));
        Assert.That(pendingExport.AttributeValueChanges[0].StringValue, Is.EqualTo("New Display Name"));
    }

    /// <summary>
    /// Tests that when there are no Pending Exports, an empty result is returned.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_NoPendingExports_ReturnsEmptyResultAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Ensure no Pending Exports
        PendingExportsData.Clear();

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.TotalPendingExports, Is.EqualTo(0));
        Assert.That(result.ProcessedPendingExportIds.Count, Is.EqualTo(0));
        Assert.That(result.CompletedAt, Is.Not.Null);
    }

    /// <summary>
    /// Tests that progress callback is invoked during export execution.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WithProgressCallback_ReportsProgressAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Test Value",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        var progressReports = new List<ExportProgressInfo>();
        Func<ExportProgressInfo, Task> progressCallback = (info) =>
        {
            progressReports.Add(info);
            return Task.CompletedTask;
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly,
            null,
            CancellationToken.None,
            progressCallback);

        // Assert
        Assert.That(progressReports.Count, Is.GreaterThan(0), "Expected progress to be reported");
        Assert.That(progressReports.Any(p => p.Phase == ExportPhase.Preparing), Is.True, "Expected Preparing phase");
    }

    /// <summary>
    /// Tests that cancellation is respected during export execution.
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_WhenCancelled_ThrowsOperationCancelledException()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create multiple Pending Exports
        for (int i = 0; i < 10; i++)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id
            };
            ConnectedSystemObjectsData.Add(cso);

            var pe = new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                Status = PendingExportStatus.Pending,
                ChangeType = PendingExportChangeType.Update,
                CreatedAt = DateTime.UtcNow,
                AttributeValueChanges = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = displayNameAttr.Id,
                        Attribute = displayNameAttr,
                        StringValue = $"Test Value {i}",
                        Status = PendingExportAttributeChangeStatus.Pending
                    }
                }
            };
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Cancel immediately

        // Act & Assert
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await Jim.ExportExecution.ExecuteExportsAsync(
                targetSystem,
                mockConnector.Object,
                SyncRunMode.PreviewAndSync,
                null,
                cts.Token);
        });
    }

    /// <summary>
    /// Tests that export preview contains correct attribute change information.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_Preview_ContainsAttributeChangesAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var mailAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Mail.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            SourceMetaverseObjectId = Guid.NewGuid(),
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "John Doe"
                },
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Add,
                    AttributeId = mailAttr.Id,
                    Attribute = mailAttr,
                    StringValue = "john.doe@panoply.org"
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.ProcessedPendingExportIds.Count, Is.EqualTo(1));
        Assert.That(result.ProcessedPendingExportIds[0], Is.EqualTo(pendingExport.Id));

        // Verify export details via the original Pending Export
        Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Update));
        Assert.That(pendingExport.ConnectedSystemObject?.Id, Is.EqualTo(cso.Id));
        Assert.That(pendingExport.AttributeValueChanges.Count, Is.EqualTo(2));

        var displayNameChange = pendingExport.AttributeValueChanges.Single(ac => ac.AttributeId == displayNameAttr.Id);
        Assert.That(displayNameChange.Attribute?.Name, Is.EqualTo(MockTargetSystemAttributeNames.DisplayName.ToString()));
        Assert.That(displayNameChange.ChangeType, Is.EqualTo(PendingExportAttributeChangeType.Update));
        Assert.That(displayNameChange.StringValue, Is.EqualTo("John Doe"));

        var mailChange = pendingExport.AttributeValueChanges.Single(ac => ac.AttributeId == mailAttr.Id);
        Assert.That(mailChange.Attribute?.Name, Is.EqualTo(MockTargetSystemAttributeNames.Mail.ToString()));
        Assert.That(mailChange.ChangeType, Is.EqualTo(PendingExportAttributeChangeType.Add));
        Assert.That(mailChange.StringValue, Is.EqualTo("john.doe@panoply.org"));
    }

    /// <summary>
    /// Tests that different value types are correctly formatted in preview.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_Preview_FormatsValueTypesCorrectlyAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var uacAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.UserAccountControl.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = uacAttr.Id,
                    Attribute = uacAttr,
                    IntValue = 512 // Normal account
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result.ProcessedPendingExportIds.Count, Is.EqualTo(1));
        Assert.That(result.ProcessedPendingExportIds, Does.Contain(pendingExport.Id));

        // Verify the integer value is stored correctly in the Pending Export
        Assert.That(pendingExport.AttributeValueChanges.Count, Is.EqualTo(1));
        Assert.That(pendingExport.AttributeValueChanges[0].IntValue, Is.EqualTo(512));
    }

    /// <summary>
    /// Tests that Create change type is correctly represented in preview.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_Preview_CreateChangeType_CorrectlyRepresentedAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var mvo = MetaverseObjectsData[0];

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = null, // No CSO yet - it's a create
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result.ProcessedPendingExportIds.Count, Is.EqualTo(1));
        Assert.That(result.ProcessedPendingExportIds, Does.Contain(pendingExport.Id));

        // Verify Create change type via the original Pending Export
        Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Create));
        Assert.That(pendingExport.ConnectedSystemObject, Is.Null);
        Assert.That(pendingExport.SourceMetaverseObjectId, Is.EqualTo(mvo.Id));
    }

    /// <summary>
    /// Tests that Delete change type is correctly represented in preview.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_Preview_DeleteChangeType_CorrectlyRepresentedAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Delete,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result.ProcessedPendingExportIds.Count, Is.EqualTo(1));
        Assert.That(result.ProcessedPendingExportIds, Does.Contain(pendingExport.Id));

        // Verify Delete change type via the original Pending Export
        Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
        Assert.That(pendingExport.ConnectedSystemObject?.Id, Is.EqualTo(cso.Id));
    }

    #region Created Container Tracking Tests

    /// <summary>
    /// Tests that created container DNs are captured from connectors that implement IConnectorContainerCreation.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WithContainerCreation_CapturesCreatedContainerExternalIdsAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Add,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Test User",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // Mock connector that implements IConnector, IConnectorExportUsingCalls, and IConnectorContainerCreation
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        var mockContainerCreation = mockConnector.As<IConnectorContainerCreation>();

        mockConnector.Setup(c => c.Name).Returns("Test Container Creation Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult> { ConnectedSystemExportResult.Succeeded() });

        // Simulate that the connector created two OUs during export
        var createdContainers = new List<string>
        {
            "OU=Sales,OU=Borton Corp,DC=testdomain,DC=local",
            "OU=Marketing,OU=Borton Corp,DC=testdomain,DC=local"
        };
        mockContainerCreation.Setup(c => c.CreatedContainerExternalIds)
            .Returns(createdContainers.AsReadOnly());

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(1), "Export should have succeeded");
        Assert.That(result.CreatedContainerExternalIds.Count, Is.EqualTo(2), "Should have captured 2 created containers");
        Assert.That(result.CreatedContainerExternalIds, Does.Contain("OU=Sales,OU=Borton Corp,DC=testdomain,DC=local"));
        Assert.That(result.CreatedContainerExternalIds, Does.Contain("OU=Marketing,OU=Borton Corp,DC=testdomain,DC=local"));
    }

    /// <summary>
    /// Tests that when a connector doesn't implement IConnectorContainerCreation, CreatedContainerExternalIds remains empty.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WithoutContainerCreation_CreatedContainerExternalIdsIsEmptyAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Updated Name",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // Mock connector that only implements IConnector and IConnectorExportUsingCalls (not IConnectorContainerCreation)
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();

        mockConnector.Setup(c => c.Name).Returns("Test Regular Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult> { ConnectedSystemExportResult.Succeeded() });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(1), "Export should have succeeded");
        Assert.That(result.CreatedContainerExternalIds, Is.Empty, "CreatedContainerExternalIds should be empty when connector doesn't support container creation");
    }

    #endregion

    #region Provisioning Flow End-to-End Tests

    /// <summary>
    /// End-to-end test: When export fails, the CSO should remain in PendingProvisioning status.
    /// This ensures the CSO↔MVO relationship is preserved for retry, and the CSO doesn't become
    /// orphaned in an inconsistent state.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WhenExportFails_CsoRemainsInPendingProvisioningAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvo = MetaverseObjectsData[0];
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create a CSO in PendingProvisioning state (simulating the state after export evaluation)
        var pendingProvisioningCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            DateJoined = DateTime.UtcNow,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(pendingProvisioningCso);
        SyncRepo.SeedConnectedSystemObject(pendingProvisioningCso);

        // Create a pending Create export that references the CSO
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = pendingProvisioningCso,
            ConnectedSystemObjectId = pendingProvisioningCso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Add,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "John Doe"
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // Mock connector that implements both IConnector and IConnectorExportUsingCalls
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Failing Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult>
            {
                ConnectedSystemExportResult.Failed("Connection to target system failed")
            });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert - Export should have failed
        Assert.That(result.FailedCount, Is.EqualTo(1), "Export should have failed");
        Assert.That(result.SuccessCount, Is.EqualTo(0), "No exports should have succeeded");

        // Assert - CSO should still be in PendingProvisioning status (not Normal, not deleted)
        Assert.That(pendingProvisioningCso.Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning),
            "CSO should remain in PendingProvisioning status after export failure");

        // Assert - CSO should still be linked to MVO
        Assert.That(pendingProvisioningCso.MetaverseObjectId, Is.EqualTo(mvo.Id),
            "CSO should still be linked to MVO after export failure");
        Assert.That(pendingProvisioningCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Provisioned),
            "CSO JoinType should remain Provisioned");
    }

    /// <summary>
    /// End-to-end test: When export succeeds, the CSO should remain in PendingProvisioning status.
    /// The transition to Normal only occurs during confirming import when the object is verified
    /// to exist in the target system. This allows the confirming import to match the CSO by
    /// secondary external ID (e.g., distinguishedName) since the primary external ID (e.g., objectGUID)
    /// is typically system-assigned and not known until the confirming import.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WhenExportSucceeds_CsoRemainsPendingProvisioningAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvo = MetaverseObjectsData[0];
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create objectGUID attribute for external ID
        var objectGuidAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 999,
            Name = "objectGUID",
            Type = AttributeDataType.Guid,
            ConnectedSystemObjectType = targetUserType
        };
        targetUserType.Attributes.Add(objectGuidAttr);
        ConnectedSystemAttributesData.Add(objectGuidAttr);
        // Re-seed the object type so SyncRepo sees the new attribute
        SyncRepo.SeedObjectType(targetUserType);

        // Create a CSO in PendingProvisioning state with ExternalIdAttributeId set
        var pendingProvisioningCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            DateJoined = DateTime.UtcNow,
            ExternalIdAttributeId = objectGuidAttr.Id,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(pendingProvisioningCso);
        SyncRepo.SeedConnectedSystemObject(pendingProvisioningCso);

        // Create a pending Create export
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = pendingProvisioningCso,
            ConnectedSystemObjectId = pendingProvisioningCso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Add,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "John Doe",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // Mock connector that implements both IConnector and IConnectorExportUsingCalls
        var generatedObjectGuid = Guid.NewGuid();
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Successful Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult>
            {
                ConnectedSystemExportResult.Succeeded(generatedObjectGuid.ToString())
            });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert - Export should have succeeded
        Assert.That(result.SuccessCount, Is.EqualTo(1), "Export should have succeeded");
        Assert.That(result.FailedCount, Is.EqualTo(0), "No exports should have failed");

        // Assert - CSO should remain in PendingProvisioning status
        // The transition to Normal happens during confirming import, not during export execution.
        // This allows the confirming import to match the CSO by secondary external ID.
        Assert.That(pendingProvisioningCso.Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning),
            "CSO should remain in PendingProvisioning after export - transition to Normal happens during confirming import");

        // Assert - CSO should still be linked to MVO
        Assert.That(pendingProvisioningCso.MetaverseObjectId, Is.EqualTo(mvo.Id),
            "CSO should remain linked to MVO after successful export");
        Assert.That(pendingProvisioningCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Provisioned),
            "CSO JoinType should remain Provisioned");

        // Assert - External ID attribute should be populated with the connector-returned value
        var externalIdAttrValue = pendingProvisioningCso.AttributeValues
            .FirstOrDefault(av => av.AttributeId == objectGuidAttr.Id);
        Assert.That(externalIdAttrValue, Is.Not.Null, "External ID attribute should be created");
        Assert.That(externalIdAttrValue!.GuidValue, Is.EqualTo(generatedObjectGuid),
            "External ID should be set to the objectGUID returned by the connector");

        // Assert - PendingExport should have been updated (not deleted) with ExportedPendingConfirmation status
        // Deletion happens during import confirmation, not immediately after export
        Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported),
            "PendingExport status should be Exported after successful export");
        Assert.That(pendingExport.AttributeValueChanges[0].Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation),
            "Attribute change status should be ExportedPendingConfirmation");
        Assert.That(pendingExport.AttributeValueChanges[0].ExportAttemptCount, Is.EqualTo(1),
            "Export attempt count should be 1");
    }

    /// <summary>
    /// Issue #1386: a database-generated key returned for a Number-typed anchor must be stored in
    /// IntValue, where the confirming import's typed diff reads it. Stored as a string it is invisible
    /// to that diff, which stages a typed duplicate alongside it; the duplicate kills the confirming
    /// import and the export is re-staged every cycle, duplicating rows in the target database.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_NumberTypedAnchor_StoresGeneratedKeyInIntValueAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvo = MetaverseObjectsData[0];
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // A Number-typed anchor, the shape of a database-generated integer key (JIM SQL Connector).
        var idAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 998,
            Name = "ID",
            Type = AttributeDataType.Number,
            ConnectedSystemObjectType = targetUserType
        };
        targetUserType.Attributes.Add(idAttr);
        ConnectedSystemAttributesData.Add(idAttr);
        SyncRepo.SeedObjectType(targetUserType);

        var pendingProvisioningCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            DateJoined = DateTime.UtcNow,
            ExternalIdAttributeId = idAttr.Id,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(pendingProvisioningCso);
        SyncRepo.SeedConnectedSystemObject(pendingProvisioningCso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = pendingProvisioningCso,
            ConnectedSystemObjectId = pendingProvisioningCso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Add,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Ada Ashcroft",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // The connector returns the database-generated key, stringified, as every connector does.
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Successful Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult>
            {
                ConnectedSystemExportResult.Succeeded("1000039")
            });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(1), "Export should have succeeded");

        var externalIdAttrValue = pendingProvisioningCso.AttributeValues
            .FirstOrDefault(av => av.AttributeId == idAttr.Id);
        Assert.That(externalIdAttrValue, Is.Not.Null, "External ID attribute value should be created");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(externalIdAttrValue!.IntValue, Is.EqualTo(1000039),
                "A Number anchor must be stored in IntValue: the confirming import's typed diff only reads the typed slot, and a string-stored anchor makes it stage a duplicate (#1386).");
            Assert.That(externalIdAttrValue!.StringValue, Is.Null,
                "Nothing may be left in the untyped slot.");
        }
    }

    /// <summary>
    /// #2895: the anchor attribute's definition is a setting of the run, read for the first batch that records an external
    /// ID and remembered: a second batch reads nothing, and still stores its key in the typed slot.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_NumberTypedAnchorAcrossTwoBatches_ReadsTheAttributeDefinitionOnceForTheRunAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var idAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 998,
            Name = "ID",
            Type = AttributeDataType.Number,
            ConnectedSystemObjectType = targetUserType
        };
        targetUserType.Attributes.Add(idAttr);
        ConnectedSystemAttributesData.Add(idAttr);
        SyncRepo.SeedObjectType(targetUserType);

        var csos = new List<ConnectedSystemObject>();
        var mvo = MetaverseObjectsData[0];
        for (var person = 1; person <= 2; person++)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                MetaverseObject = mvo,
                MetaverseObjectId = mvo.Id,
                JoinType = ConnectedSystemObjectJoinType.Provisioned,
                Status = ConnectedSystemObjectStatus.PendingProvisioning,
                DateJoined = DateTime.UtcNow,
                ExternalIdAttributeId = idAttr.Id,
                AttributeValues = new()
            };
            csos.Add(cso);
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedConnectedSystemObject(cso);

            var pendingExport = new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                SourceMetaverseObjectId = mvo.Id,
                Status = PendingExportStatus.Pending,
                ChangeType = PendingExportChangeType.Create,
                CreatedAt = DateTime.UtcNow,
                AttributeValueChanges = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Add,
                        AttributeId = displayNameAttr.Id,
                        Attribute = displayNameAttr,
                        StringValue = $"Person {person}",
                        Status = PendingExportAttributeChangeStatus.Pending
                    }
                }
            };
            PendingExportsData.Add(pendingExport);
            SyncRepo.SeedPendingExport(pendingExport);
        }

        var nextKey = 1000039;
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Successful Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => ConnectedSystemExportResult.Succeeded((nextKey++).ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList());

        var result = await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, mockConnector.Object, SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 1 }, CancellationToken.None);

        var anchors = csos.Select(cso => cso.AttributeValues.Single(av => av.AttributeId == idAttr.Id)).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(2), "precondition: both batches exported");
            Assert.That(SyncRepo.GetAttributesByIdsCallCount, Is.EqualTo(1), "read for the first batch, remembered for the second");
            Assert.That(anchors.Select(av => av.IntValue), Is.EquivalentTo(new int?[] { 1000039, 1000040 }),
                "both batches store the key in the typed slot, as the definition read for each would");
            Assert.That(anchors.Select(av => av.StringValue), Is.All.Null);
        }
    }

    /// <summary>
    /// Tests that ErrorCount is incremented exactly once when an export fails.
    /// This verifies the fix for a bug where ErrorCount was being incremented twice:
    /// once in the connector's catch block and once in ExportExecutionServer.MarkExportFailed.
    /// The connector should only return ConnectedSystemExportResult.Failed() without modifying ErrorCount.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WhenExportFails_ErrorCountIsIncrementedExactlyOnceAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvo = MetaverseObjectsData[0];
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create a CSO
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);

        // Create a Pending Export with ErrorCount = 0 (first attempt)
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            ErrorCount = 0, // Starting at 0 - this is the first attempt
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Updated Name"
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // Mock connector that returns a failure
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Failing Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult>
            {
                ConnectedSystemExportResult.Failed("LDAP error: The object exists. Attribute member already exists")
            });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert - Export should have failed
        Assert.That(result.FailedCount, Is.EqualTo(1), "One export should have failed");
        Assert.That(result.SuccessCount, Is.EqualTo(0), "No exports should have succeeded");

        // Assert - ErrorCount should be incremented exactly once (from 0 to 1)
        Assert.That(pendingExport.ErrorCount, Is.EqualTo(1),
            "ErrorCount should be incremented exactly once (from 0 to 1). " +
            "If this is 2, it indicates a double-increment bug where both the connector and " +
            "ExportExecutionServer are incrementing ErrorCount.");

        // Assert - Status should be Pending (still retrying, not Failed)
        Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Pending),
            "Status should be Pending while retries remain");

        // Assert - Error message should be captured
        Assert.That(pendingExport.LastErrorMessage, Is.Not.Null.And.Contains("LDAP error"),
            "Error message should be captured from ConnectedSystemExportResult");

        // Assert - ProcessedExportItems should report ErrorCount = 1
        Assert.That(result.ProcessedExportItems.Count, Is.EqualTo(1), "Should have one processed export item");
        Assert.That(result.ProcessedExportItems[0].ErrorCount, Is.EqualTo(1),
            "ProcessedExportItem should report ErrorCount = 1 for activity tracking");
    }

    /// <summary>
    /// JIM never gives up on a Pending Export (#2119): an export the Connected System keeps refusing is attempted at every
    /// export run, including one started straight after the last, however many attempts have failed before. It stays
    /// Pending throughout, never becoming Failed and dropping out of the queue.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ExportFailsOnEveryRun_IsAttemptedAtEveryRunAndStaysPendingAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var pendingExport = SeedFailingUpdateExport(targetSystem, errorCount: 0);

        var exportCalls = 0;
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Failing Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(() =>
            {
                exportCalls++;
                return new List<ConnectedSystemExportResult> { ConnectedSystemExportResult.Failed("Access denied") };
            });

        const int runs = 8;
        for (var run = 1; run <= runs; run++)
        {
            var result = await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, mockConnector.Object, SyncRunMode.PreviewAndSync);
            Assert.That(result.FailedCount, Is.EqualTo(1), $"Run {run} should attempt the export, and report it failed");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exportCalls, Is.EqualTo(runs), "The Connector should be asked to write the export at every run");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Pending), "A failing export stays queued");
            Assert.That(pendingExport.ErrorCount, Is.EqualTo(runs), "Every failed attempt is counted");
        }
    }

    /// <summary>
    /// An export that failed many times on earlier runs is still attempted (#2119): no count of failures takes it out of
    /// the queue.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ExportFailedManyTimesBefore_IsStillAttemptedAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        SeedFailingUpdateExport(targetSystem, errorCount: 50);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        var result = await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, mockConnector.Object, SyncRunMode.PreviewOnly);

        Assert.That(result.TotalPendingExports, Is.EqualTo(1), "An export that has failed before is still due at every run");
    }

    /// <summary>
    /// Seeds an Update Pending Export with one change to send, as left by <paramref name="errorCount"/> failed attempts.
    /// </summary>
    private PendingExport SeedFailingUpdateExport(ConnectedSystem targetSystem, int errorCount)
    {
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvo = MetaverseObjectsData[0];
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            ErrorCount = errorCount,
            LastAttemptedAt = errorCount > 0 ? DateTime.UtcNow.AddMinutes(-1) : null,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Updated Name"
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);
        return pendingExport;
    }

    /// <summary>
    /// A rejection the Connector classified as a value already in use (Unique Value Generation, #242, release 4)
    /// must reach the execution item with its classification and the attribute the Connected System named, not be
    /// flattened to a general failure: Collision Remediation and the recorded export error both read it from there.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WhenExportRejectedAsValueAlreadyInUse_ExecutionItemCarriesTheClassificationAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvo = MetaverseObjectsData[0];
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "jimprobe1"
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        const string serverText = "The object exists. 00002071: samldb: sAMAccountName 'jimprobe1' already in use!";
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Classifying Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult> { ConnectedSystemExportResult.ValueAlreadyInUse(serverText, "sAMAccountName") });

        var result = await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, mockConnector.Object, SyncRunMode.PreviewAndSync);

        Assert.That(result.ProcessedExportItems, Has.Count.EqualTo(1));
        var item = result.ProcessedExportItems[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailedCount, Is.EqualTo(1));
            Assert.That(item.Succeeded, Is.False);
            Assert.That(item.ErrorType, Is.EqualTo(ConnectedSystemExportErrorType.UniqueValueAlreadyInUse));
            Assert.That(item.RejectedAttributeName, Is.EqualTo("sAMAccountName"));
            Assert.That(item.ErrorMessage, Is.EqualTo(serverText));
            Assert.That(pendingExport.LastErrorMessage, Is.EqualTo(serverText));
        }
    }

    /// <summary>
    /// Tests that ErrorCount continues to increment correctly on repeated failures.
    /// Each failure should increment ErrorCount by exactly 1.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_RepeatedFailures_ErrorCountIncrementsCorrectlyAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvo = MetaverseObjectsData[0];
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create a CSO
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);

        // Create a Pending Export that has already failed once (ErrorCount = 1)
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            ErrorCount = 1, // Already failed once
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Updated Name"
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // Mock connector that returns a failure
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Failing Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult>
            {
                ConnectedSystemExportResult.Failed("Connection timeout")
            });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert - ErrorCount should be incremented from 1 to 2
        Assert.That(pendingExport.ErrorCount, Is.EqualTo(2),
            "ErrorCount should be incremented from 1 to 2 (exactly once per failure)");

        // Assert - Status should still be Pending (retries remain)
        Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Pending),
            "Status should be Pending while retries remain");

        // Assert - ProcessedExportItems should report ErrorCount = 2
        Assert.That(result.ProcessedExportItems[0].ErrorCount, Is.EqualTo(2),
            "ProcessedExportItem should report the current ErrorCount for activity tracking");
    }

    #endregion

    #region Phase 1 - IsReadyForExecution in-memory filtering

    /// <summary>
    /// Tests that Update exports with no exportable attribute changes are skipped.
    /// This check can't be done at the database level as it requires evaluating
    /// the navigation property status values.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_UpdateWithNoExportableAttributeChanges_SkipsExportAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        // Create a Pending Export with only ExportedPendingConfirmation attribute changes (not exportable)
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Exported,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Test",
                    Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result.TotalPendingExports, Is.EqualTo(0),
            "Update export with no exportable attribute changes should be skipped");
    }

    /// <summary>
    /// Tests that Delete exports with Exported status are not re-executed.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DeleteWithExportedStatus_SkipsExportAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        // Create a Delete export that was already exported
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Exported,
            ChangeType = PendingExportChangeType.Delete,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result.TotalPendingExports, Is.EqualTo(0),
            "Delete export with Exported status should not be re-executed");
    }

    /// <summary>
    /// A Create that has already been exported is awaiting confirmation by import: re-sending it would ask
    /// the connector to create an object that already exists there. Any attribute changes appended while it
    /// waits travel later as an Update, once the Create is confirmed (SyncEngine.Reconciliation.cs).
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_CreateWithExportedStatus_SkipsExportAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        // A Create already sent, with a further change appended while it awaits confirmation.
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Exported,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Test",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result.TotalPendingExports, Is.EqualTo(0),
            "Create export with Exported status should not be re-executed, even with Pending changes queued");
    }

    /// <summary>
    /// ExportNotConfirmed (a retry after a failed or ambiguous send) is the exception: unlike Exported, it
    /// means the Create genuinely needs to go out again.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_CreateWithExportNotConfirmedStatus_IncludesExportAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.ExportNotConfirmed,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result.TotalPendingExports, Is.EqualTo(1),
            "Create export with ExportNotConfirmed status is a retry and must still be executable");
    }

    /// <summary>
    /// Tests that Update exports with Pending attribute changes are eligible.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_UpdateWithPendingAttributeChanges_IncludesExportAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Test",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result.TotalPendingExports, Is.EqualTo(1),
            "Update export with Pending attribute changes should be included");
    }

    /// <summary>
    /// Tests that Create exports are eligible even with no attribute changes.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_CreateWithNoAttributeChanges_IncludesExportAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(result.TotalPendingExports, Is.EqualTo(1),
            "Create export should be eligible even without attribute changes");
    }

    /// <summary>
    /// Tests that progress reports during deferred export processing do not double-count
    /// processed exports. Previously, ProcessDeferredBatchesSequentiallyAsync reported
    /// ProcessedExports = result.SuccessCount + result.FailedCount + processedCount,
    /// but after each batch both result.SuccessCount and processedCount were incremented
    /// for the same items, causing the numerator to exceed the denominator.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WithDeferredExports_ProgressNeverExceedsTotalAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        // Create 3 immediate exports (no unresolved references)
        for (var i = 0; i < 3; i++)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                AttributeValues = new()
            };
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedConnectedSystemObject(cso);

            var pe = new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                Status = PendingExportStatus.Pending,
                ChangeType = PendingExportChangeType.Update,
                CreatedAt = DateTime.UtcNow.AddMinutes(-10 + i),
                AttributeValueChanges = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = displayNameAttr.Id,
                        Attribute = displayNameAttr,
                        StringValue = $"Immediate User {i}",
                        Status = PendingExportAttributeChangeStatus.Pending
                    }
                }
            };
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        // Create MVOs and target CSOs that the deferred references will resolve to
        var referencedMvoIds = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var mvoId = Guid.NewGuid();
            referencedMvoIds.Add(mvoId);
            var mvo = new MetaverseObject { Id = mvoId };
            SyncRepo.SeedMetaverseObject(mvo);

            // Create a CSO in the target system linked to this MVO (for reference resolution)
            var targetCso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                MetaverseObjectId = mvoId,
                AttributeValues = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        Attribute = objectGuidAttr,
                        AttributeId = objectGuidAttr.Id,
                        GuidValue = Guid.NewGuid()
                    }
                }
            };
            SyncRepo.SeedConnectedSystemObject(targetCso);
        }

        // Create 6 deferred exports (with unresolved references) — use batch size 2
        // so they span 3 batches, exposing the double-counting bug from the second iteration onward
        for (var i = 0; i < 6; i++)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                AttributeValues = new()
            };
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedConnectedSystemObject(cso);

            var pe = new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                Status = PendingExportStatus.Pending,
                ChangeType = PendingExportChangeType.Update,
                HasUnresolvedReferences = true,
                CreatedAt = DateTime.UtcNow.AddMinutes(i),
                AttributeValueChanges = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = displayNameAttr.Id,
                        Attribute = displayNameAttr,
                        StringValue = $"Deferred User {i}",
                        Status = PendingExportAttributeChangeStatus.Pending
                    },
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = managerAttr.Id,
                        Attribute = managerAttr,
                        UnresolvedReferenceValue = referencedMvoIds[i].ToString(),
                        Status = PendingExportAttributeChangeStatus.Pending
                    }
                }
            };
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());

        var progressReports = new List<ExportProgressInfo>();
        Func<ExportProgressInfo, Task> progressCallback = info =>
        {
            progressReports.Add(new ExportProgressInfo
            {
                Phase = info.Phase,
                TotalExports = info.TotalExports,
                ProcessedExports = info.ProcessedExports,
                Message = info.Message
            });
            return Task.CompletedTask;
        };

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 1
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            progressCallback);

        // Assert — ProcessedExports must never exceed TotalExports in any progress report
        var overcountedReports = progressReports
            .Where(p => p.ProcessedExports > p.TotalExports)
            .ToList();

        Assert.That(overcountedReports, Is.Empty,
            $"Progress reports should never have ProcessedExports > TotalExports. " +
            $"Overcounted reports: {string.Join("; ", overcountedReports.Select(p => $"Phase={p.Phase}, Processed={p.ProcessedExports}, Total={p.TotalExports}, Message={p.Message}"))}");

        // Verify all exports were processed
        Assert.That(result.SuccessCount + result.FailedCount + result.DeferredCount, Is.EqualTo(9),
            "All 9 exports (3 immediate + 6 deferred) should be accounted for");
    }

    /// <summary>
    /// Parallel twin of the test above: the deferred PARALLEL batch phase must report cumulative
    /// progress (immediate-phase count + deferred progress), like the sequential deferred path
    /// already does. Reporting the phase-local count against the run-global total made the UI show
    /// "2,884 of 209,984" with a nonsense rate and ETA during the Scale200k10kGroups export
    /// (2026-07-13).
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredExports_ReportsCumulativeProgressAsync()
    {
        // Arrange - identical data shape to the sequential test: 3 immediate + 6 deferred exports
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        for (var i = 0; i < 3; i++)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                AttributeValues = new()
            };
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedConnectedSystemObject(cso);

            var pe = new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                Status = PendingExportStatus.Pending,
                ChangeType = PendingExportChangeType.Update,
                CreatedAt = DateTime.UtcNow.AddMinutes(-10 + i),
                AttributeValueChanges = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = displayNameAttr.Id,
                        Attribute = displayNameAttr,
                        StringValue = $"Immediate User {i}",
                        Status = PendingExportAttributeChangeStatus.Pending
                    }
                }
            };
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var referencedMvoIds = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var mvoId = Guid.NewGuid();
            referencedMvoIds.Add(mvoId);
            SyncRepo.SeedMetaverseObject(new MetaverseObject { Id = mvoId });

            var targetCso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                MetaverseObjectId = mvoId,
                AttributeValues = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        Attribute = objectGuidAttr,
                        AttributeId = objectGuidAttr.Id,
                        GuidValue = Guid.NewGuid()
                    }
                }
            };
            SyncRepo.SeedConnectedSystemObject(targetCso);
        }

        for (var i = 0; i < 6; i++)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                AttributeValues = new()
            };
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedConnectedSystemObject(cso);

            var pe = new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                Status = PendingExportStatus.Pending,
                ChangeType = PendingExportChangeType.Update,
                HasUnresolvedReferences = true,
                CreatedAt = DateTime.UtcNow.AddMinutes(i),
                AttributeValueChanges = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = displayNameAttr.Id,
                        Attribute = displayNameAttr,
                        StringValue = $"Deferred User {i}",
                        Status = PendingExportAttributeChangeStatus.Pending
                    },
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = managerAttr.Id,
                        Attribute = managerAttr,
                        UnresolvedReferenceValue = referencedMvoIds[i].ToString(),
                        Status = PendingExportAttributeChangeStatus.Pending
                    }
                }
            };
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());

        Func<IConnector> connectorFactory = () =>
        {
            var factoryConnector = new Mock<IConnector>();
            var factoryExportConnector = factoryConnector.As<IConnectorExportUsingCalls>();
            factoryConnector.Setup(c => c.Name).Returns("Test Connector");
            factoryExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
                .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                    exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
            return factoryConnector.Object;
        };
        Func<JIM.Data.Repositories.ISyncRepositoryScope> repositoryFactory = () => new JIM.Data.Repositories.SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var progressReports = new List<ExportProgressInfo>();
        Func<ExportProgressInfo, Task> progressCallback = info =>
        {
            lock (progressReports)
            {
                progressReports.Add(new ExportProgressInfo
                {
                    Phase = info.Phase,
                    TotalExports = info.TotalExports,
                    ProcessedExports = info.ProcessedExports,
                    Message = info.Message
                });
            }
            return Task.CompletedTask;
        };

        // BatchSize 2 spreads the 6 deferred exports over 3 batches so the parallel path engages
        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 2
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            progressCallback,
            connectorFactory: connectorFactory,
            repositoryFactory: repositoryFactory);

        // Assert - all exports accounted for, and the deferred parallel phase reported CUMULATIVE
        // progress: the highest Executing-phase report must cover immediate + deferred, not reset
        // to a phase-local count.
        Assert.That(result.SuccessCount, Is.EqualTo(9), "All 9 exports (3 immediate + 6 deferred) should succeed");

        List<ExportProgressInfo> executingReports;
        lock (progressReports)
        {
            executingReports = progressReports.Where(p => p.Phase == ExportPhase.Executing).ToList();
        }
        Assert.That(executingReports, Is.Not.Empty, "Expected Executing-phase progress reports");
        Assert.That(executingReports.Max(p => p.ProcessedExports), Is.EqualTo(9),
            "The deferred parallel phase must report cumulative processed exports (immediate + deferred), not a phase-local count");
        Assert.That(executingReports.Where(p => p.ProcessedExports > p.TotalExports), Is.Empty,
            "Progress must never exceed the total");
    }

    /// <summary>
    /// Every per-batch repository scope created by the deferred parallel path must be disposed by
    /// the time the export completes. Before scopes were disposed, each batch's JimApplication and
    /// DbContext lived until process exit and pinned one pooled connection apiece, exhausting the
    /// Npgsql pool (Max Pool Size 30) at scale: the Scale200k10kGroups export failed from batch 29
    /// onwards with "The connection pool has been exhausted" (2026-07-13).
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredExports_DisposesPerBatchRepositoryScopesAsync()
    {
        // Arrange - same shape as the cumulative progress test above: 6 deferred exports over
        // 3 batches so the parallel path engages and creates per-batch scopes
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        var referencedMvoIds = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var mvoId = Guid.NewGuid();
            referencedMvoIds.Add(mvoId);
            SyncRepo.SeedMetaverseObject(new MetaverseObject { Id = mvoId });

            var targetCso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                MetaverseObjectId = mvoId,
                AttributeValues = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        Attribute = objectGuidAttr,
                        AttributeId = objectGuidAttr.Id,
                        GuidValue = Guid.NewGuid()
                    }
                }
            };
            SyncRepo.SeedConnectedSystemObject(targetCso);
        }

        for (var i = 0; i < 6; i++)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                AttributeValues = new()
            };
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedConnectedSystemObject(cso);

            var pe = new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                Status = PendingExportStatus.Pending,
                ChangeType = PendingExportChangeType.Update,
                HasUnresolvedReferences = true,
                CreatedAt = DateTime.UtcNow.AddMinutes(i),
                AttributeValueChanges = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = displayNameAttr.Id,
                        Attribute = displayNameAttr,
                        StringValue = $"Deferred User {i}",
                        Status = PendingExportAttributeChangeStatus.Pending
                    },
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = managerAttr.Id,
                        Attribute = managerAttr,
                        UnresolvedReferenceValue = referencedMvoIds[i].ToString(),
                        Status = PendingExportAttributeChangeStatus.Pending
                    }
                }
            };
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());

        Func<IConnector> connectorFactory = () =>
        {
            var factoryConnector = new Mock<IConnector>();
            var factoryExportConnector = factoryConnector.As<IConnectorExportUsingCalls>();
            factoryConnector.Setup(c => c.Name).Returns("Test Connector");
            factoryExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
                .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                    exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
            return factoryConnector.Object;
        };

        var scopesCreated = 0;
        var scopesDisposed = 0;
        Func<JIM.Data.Repositories.ISyncRepositoryScope> repositoryFactory = () =>
        {
            Interlocked.Increment(ref scopesCreated);
            return new JIM.Data.Repositories.SyncRepositoryScope(
                TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData),
                new DisposalCounter(() => Interlocked.Increment(ref scopesDisposed)));
        };

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 2
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            connectorFactory: connectorFactory,
            repositoryFactory: repositoryFactory);

        // Assert - every created scope must be disposed
        Assert.That(result.SuccessCount, Is.EqualTo(6), "All 6 deferred exports should succeed");
        Assert.That(scopesCreated, Is.GreaterThan(0), "The deferred parallel path should create per-batch repository scopes");
        Assert.That(scopesDisposed, Is.EqualTo(scopesCreated),
            "Every per-batch repository scope must be disposed when its batch completes; an undisposed scope pins a pooled database connection for the process lifetime");
    }

    private sealed class DisposalCounter(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    #endregion

    #region Exception Handling (RPEI Blind Spot Fixes)

    /// <summary>
    /// Tests that when a file-based connector throws an exception during ExportAsync,
    /// ProcessedExportItems are created so RPEIs can be generated. Previously, the catch block
    /// in ExecuteUsingFilesWithBatchingAsync set result.FailedCount but did not create
    /// ProcessedExportItems, causing the activity to show "100 failed" with Status: Complete
    /// and no error RPEIs.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_FileConnectorThrows_CreatesProcessedExportItemsAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvo = MetaverseObjectsData[0];
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create a CSO
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);

        // Create Pending Exports
        var pendingExport1 = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = DateTime.UtcNow,
            ErrorCount = 0,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Add,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Test User"
                }
            }
        };

        var pendingExport2 = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            ErrorCount = 0,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Updated Name"
                }
            }
        };
        PendingExportsData.Add(pendingExport1);
        PendingExportsData.Add(pendingExport2);
        SyncRepo.SeedPendingExport(pendingExport1);
        SyncRepo.SeedPendingExport(pendingExport2);

        // Mock a file-based connector that throws during ExportAsync
        var mockConnector = new Mock<IConnector>();
        var mockFileConnector = mockConnector.As<IConnectorExportUsingFiles>();
        mockConnector.Setup(c => c.Name).Returns("Test File Connector");
        mockFileConnector.Setup(c => c.ExportAsync(
                It.IsAny<IList<ConnectedSystemSettingValue>>(),
                It.IsAny<IList<PendingExport>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IConnectorProgress>()))
            .ThrowsAsync(new IOException("Permission denied: /connector-files/export.csv"));

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert - FailedCount should reflect all Pending Exports
        Assert.That(result.FailedCount, Is.EqualTo(2), "Both exports should be marked as failed");
        Assert.That(result.SuccessCount, Is.EqualTo(0), "No exports should have succeeded");

        // Assert - ProcessedExportItems must be created for RPEI generation
        Assert.That(result.ProcessedExportItems, Has.Count.EqualTo(2),
            "ProcessedExportItems must be created even when connector throws, " +
            "otherwise no RPEIs are generated and the activity silently reports Status: Complete");

        // Assert - Each ProcessedExportItem must have failure information for RPEI error tracking
        foreach (var item in result.ProcessedExportItems)
        {
            Assert.That(item.Succeeded, Is.False, "Each item should be marked as not succeeded");
            Assert.That(item.ErrorMessage, Is.Not.Null.And.Not.Empty,
                "Each item must have an error message so the RPEI gets an ErrorType set");
        }
    }

    /// <summary>
    /// Tests that when a call-based connector throws a connection-level exception
    /// (e.g., LDAP connection dropped), the exception propagates to the caller so
    /// PerformExportAsync can fail the activity. Previously, the outer catch block
    /// silently swallowed the exception.
    /// </summary>
    [Test]
    public void ExecuteExportsAsync_CallConnectorThrows_RethrowsToCallerAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvo = MetaverseObjectsData[0];
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        // Create a CSO
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);

        // Create a Pending Export
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            SourceMetaverseObjectId = mvo.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            ErrorCount = 0,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Updated Name"
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // Mock a call-based connector that throws during OpenExportConnection
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Failing Connector");
        mockExportConnector.Setup(c => c.OpenExportConnection(It.IsAny<IList<ConnectedSystemSettingValue>>(), It.IsAny<string?>()))
            .Throws(new InvalidOperationException("Connection refused"));

        // Act & Assert - Exception must propagate so PerformExportAsync can fail the activity
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await Jim.ExportExecution.ExecuteExportsAsync(
                targetSystem,
                mockConnector.Object,
                SyncRunMode.PreviewAndSync);
        });
    }

    #endregion

    #region Reference Resolution Stamp (issue #1079, persisted per SPEC-1079B)

    /// <summary>
    /// Issue #1079 (optimistic export apply): when a deferred export's Reference attribute change
    /// is resolved via TryResolveReferencesFromLookup, the referenced CSO is in hand at that
    /// moment. ResolvedReferenceCsoId must be stamped onto the attribute change (and, from
    /// SPEC-1079B, persisted with it) so optimistic apply can populate
    /// ConnectedSystemObjectAttributeValue.ReferenceValueId without a further database round-trip,
    /// this run or any later one.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DeferredReferenceResolves_StampsResolvedReferenceCsoIdAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        // The referenced CSO (the "manager") that the deferred reference resolves to.
        var managerMvoId = Guid.NewGuid();
        SyncRepo.SeedMetaverseObject(new MetaverseObject { Id = managerMvoId });
        var managerCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObjectId = managerMvoId,
            AttributeValues = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    Attribute = objectGuidAttr,
                    AttributeId = objectGuidAttr.Id,
                    GuidValue = Guid.NewGuid()
                }
            }
        };
        SyncRepo.SeedConnectedSystemObject(managerCso);

        // The CSO with the deferred (unresolved) reference to the manager.
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var managerChange = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            ChangeType = PendingExportAttributeChangeType.Update,
            AttributeId = managerAttr.Id,
            Attribute = managerAttr,
            UnresolvedReferenceValue = managerMvoId.ToString(),
            Status = PendingExportAttributeChangeStatus.Pending
        };
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            HasUnresolvedReferences = true,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = [managerChange]
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());

        // Act
        await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        Assert.That(managerChange.ResolvedReferenceCsoId, Is.EqualTo(managerCso.Id),
            "Resolving a deferred reference must stamp ResolvedReferenceCsoId with the referenced " +
            "CSO's Id so optimistic apply can use it without a further lookup.");
    }

    /// <summary>
    /// #2085: a leaver deprovisioned with Disable is usually also taken out of groups by the same synchronisation. The
    /// group's export refers to the leaver by Metaverse Object, resolved only when it is sent, and it goes in the deferred
    /// pass, after the Disable has finished and disconnected the account. Nothing then joins the leaver to an account in
    /// this system, so the removal could never be written. Before letting the account go, the Disable resolves every
    /// reference still owed to it, so the removal goes out.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DisableOfAnObjectAnotherExportStillRefersTo_ThatReferenceIsWrittenAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        targetSystem.ConnectorDefinition.SupportsDisable = true;
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        var leaverMvoId = Guid.NewGuid();
        SyncRepo.SeedMetaverseObject(new MetaverseObject { Id = leaverMvoId });
        var leaverAccount = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObjectId = leaverMvoId,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            AttributeValues = [new() { Id = Guid.NewGuid(), Attribute = objectGuidAttr, AttributeId = objectGuidAttr.Id, GuidValue = Guid.NewGuid() }]
        };
        SyncRepo.SeedConnectedSystemObject(leaverAccount);
        var disable = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = leaverAccount,
            ConnectedSystemObjectId = leaverAccount.Id,
            SourceMetaverseObjectId = leaverMvoId,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Disable,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = []
        };
        PendingExportsData.Add(disable);
        SyncRepo.SeedPendingExport(disable);

        // Another object's export that takes the leaver out: a reference still owed, so it waits for the deferred pass.
        var referrer = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            AttributeValues = [new() { Id = Guid.NewGuid(), Attribute = objectGuidAttr, AttributeId = objectGuidAttr.Id, GuidValue = Guid.NewGuid() }]
        };
        ConnectedSystemObjectsData.Add(referrer);
        SyncRepo.SeedConnectedSystemObject(referrer);
        var removal = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            ChangeType = PendingExportAttributeChangeType.Remove,
            AttributeId = managerAttr.Id,
            Attribute = managerAttr,
            UnresolvedReferenceValue = leaverMvoId.ToString(),
            Status = PendingExportAttributeChangeStatus.Pending
        };
        var referringExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = referrer,
            ConnectedSystemObjectId = referrer.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            HasUnresolvedReferences = true,
            CreatedAt = DateTime.UtcNow.AddSeconds(1),
            AttributeValueChanges = [removal]
        };
        PendingExportsData.Add(referringExport);
        SyncRepo.SeedPendingExport(referringExport);

        // What each export carried when the Connector was handed it, since the instances change afterwards.
        var sent = new List<(PendingExportChangeType ChangeType, Guid? CsoId, string? Reference, string? Unresolved)>();
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
            {
                foreach (var export in exports)
                {
                    var change = export.AttributeValueChanges.SingleOrDefault();
                    sent.Add((export.ChangeType, export.ConnectedSystemObjectId, change?.StringValue, change?.UnresolvedReferenceValue));
                }
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });

        // Act
        await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, mockConnector.Object, SyncRunMode.PreviewAndSync);

        // Assert
        var sentRemoval = sent.Where(s => s.CsoId == referrer.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent.Any(s => s.ChangeType == PendingExportChangeType.Disable), Is.True, "the leaver is disabled");
            Assert.That(SyncRepo.ConnectedSystemObjects[leaverAccount.Id].MetaverseObjectId, Is.Null, "and disconnected once disabled");
            Assert.That(sentRemoval, Has.Count.EqualTo(1), "the removal is sent in the same run");
            Assert.That(sentRemoval.SingleOrDefault().Unresolved, Is.Null, "with nothing left unresolved");
            Assert.That(sentRemoval.SingleOrDefault().Reference, Is.Not.Null, "naming the leaver's account");
        }
    }

    /// <summary>
    /// #3170: an account an import rule joined, disabled by an export rule's deprovisioning, is not disconnected once the
    /// Disable is confirmed while an enabled import rule still has it in scope. The account stays disabled and joined, every
    /// coverage row it held is cleared, and the outcome is reported.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DisableOfAnImportJoinedAccountAnImportRuleStillHolds_KeepsTheJoinAndClearsCoverageAsync()
    {
        var (targetSystem, account, exportRule) = await ArrangeImportJoinedDisableAsync(withImportRule: true);

        var result = await ExecuteDisableAsync(targetSystem);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.ConnectedSystemObjects[account.Id].MetaverseObjectId, Is.Not.Null, "the join is kept");
            Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == account.Id), Is.False, "coverage is cleared");
            var kept = result.ProcessedExportItems.Where(i => i.JoinKept != null).ToList();
            Assert.That(kept, Has.Count.EqualTo(1), "the outcome is reported once");
            Assert.That(kept.Single().JoinKept!.ConnectedSystemObjectId, Is.EqualTo(account.Id));
        }

        Assert.That(exportRule.Id, Is.GreaterThan(0));
    }

    /// <summary>
    /// #3170: with no enabled import rule holding the account, the Disable's completion breaks the join as before.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DisableOfAnImportJoinedAccountNoImportRuleHolds_BreaksTheJoinAsync()
    {
        var (targetSystem, account, _) = await ArrangeImportJoinedDisableAsync(withImportRule: false);

        var result = await ExecuteDisableAsync(targetSystem);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.ConnectedSystemObjects[account.Id].MetaverseObjectId, Is.Null, "the join is broken");
            Assert.That(SyncRepo.ExportRuleCoverages.Any(c => c.ConnectedSystemObjectId == account.Id), Is.False, "no coverage outlives the join");
            Assert.That(result.ProcessedExportItems.Any(i => i.JoinKept != null), Is.False, "nothing was kept");
        }
    }

    private async Task<(ConnectedSystem System, ConnectedSystemObject Account, SyncRule ExportRule)> ArrangeImportJoinedDisableAsync(bool withImportRule)
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        targetSystem.ConnectorDefinition.SupportsDisable = true;
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        var mvoId = Guid.NewGuid();
        SyncRepo.SeedMetaverseObject(new MetaverseObject { Id = mvoId });
        var account = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObjectId = mvoId,
            JoinType = ConnectedSystemObjectJoinType.Joined,
            AttributeValues = [new() { Id = Guid.NewGuid(), Attribute = objectGuidAttr, AttributeId = objectGuidAttr.Id, GuidValue = Guid.NewGuid() }]
        };
        SyncRepo.SeedConnectedSystemObject(account);

        var exportRule = new SyncRule
        {
            Id = 9101,
            Name = "Target Export",
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystemObjectTypeId = targetUserType.Id,
            Direction = SyncRuleDirection.Export,
            Enabled = true
        };
        SyncRepo.SeedSyncRule(exportRule);
        SyncRepo.RecordCoverage(exportRule, account);

        if (withImportRule)
        {
            SyncRepo.SeedSyncRule(new SyncRule
            {
                Id = 9102,
                Name = "Target Import",
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystemObjectTypeId = targetUserType.Id,
                Direction = SyncRuleDirection.Import,
                Enabled = true
            });
        }

        var disable = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = account,
            ConnectedSystemObjectId = account.Id,
            SourceMetaverseObjectId = mvoId,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Disable,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = []
        };
        PendingExportsData.Add(disable);
        SyncRepo.SeedPendingExport(disable);
        return (targetSystem, account, exportRule);
    }

    private async Task<ExportExecutionResult> ExecuteDisableAsync(ConnectedSystem targetSystem)
    {
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
        return await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, mockConnector.Object, SyncRunMode.PreviewAndSync);
    }

    /// <summary>
    /// Spy repository counting calls to the broad and targeted deferred-reference lookups (#1102).
    /// </summary>
    private sealed class DeferredReferenceQueryCountingSyncRepository : SyncRepository
    {
        public int GetPendingExportsCalls;
        public int GetPendingExportsWithUnresolvedReferencesCalls;

        public override Task<List<PendingExport>> GetPendingExportsAsync(int connectedSystemId)
        {
            Interlocked.Increment(ref GetPendingExportsCalls);
            return base.GetPendingExportsAsync(connectedSystemId);
        }

        public override Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesAsync(int connectedSystemId)
        {
            Interlocked.Increment(ref GetPendingExportsWithUnresolvedReferencesCalls);
            return base.GetPendingExportsWithUnresolvedReferencesAsync(connectedSystemId);
        }
    }

    /// <summary>
    /// Issue #1102: at scale, loading every Pending Export for the Connected System to find the
    /// (usually zero) deferred ones cost ~11 minutes with nothing to show for it. The deferred pass
    /// must call the new SQL-filtered lookup and must never fall back to the broad
    /// <c>GetPendingExportsAsync</c> method.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DeferredExports_UsesTargetedUnresolvedReferencesQueryNotBroadGetPendingExportsAsync()
    {
        // Arrange: a fresh application wired to a query-counting repository.
        var countingRepo = new DeferredReferenceQueryCountingSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: countingRepo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());

        var managerMvoId = Guid.NewGuid();
        countingRepo.SeedMetaverseObject(new MetaverseObject { Id = managerMvoId });

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            AttributeValues = new()
        };
        countingRepo.SeedConnectedSystemObject(cso);

        var managerChange = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            ChangeType = PendingExportAttributeChangeType.Update,
            AttributeId = managerAttr.Id,
            Attribute = managerAttr,
            UnresolvedReferenceValue = managerMvoId.ToString(),
            Status = PendingExportAttributeChangeStatus.Pending
        };
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            HasUnresolvedReferences = true,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = [managerChange]
        };
        countingRepo.SeedPendingExport(pendingExport);

        var mockConnector = CreateSucceedingCallsConnector();

        // Act
        await jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert: the deferred pass must use the targeted, SQL-filtered lookup, not the broad
        // GetPendingExportsAsync method that hydrates every Pending Export for the system (#1102).
        Assert.That(countingRepo.GetPendingExportsWithUnresolvedReferencesCalls, Is.EqualTo(1),
            "ExecuteDeferredReferencesAsync must call the new targeted lookup exactly once.");
        Assert.That(countingRepo.GetPendingExportsCalls, Is.EqualTo(0),
            "ExecuteDeferredReferencesAsync must not call the broad GetPendingExportsAsync method (#1102).");
    }

    #endregion

    #region Optimistic Export Apply (issue #1079)

    /// <summary>
    /// Issue #1079: on export success, the exported attribute values are applied to the CSO's
    /// in-memory AttributeValues (D10), so the confirming import's diff finds them already present.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_SuccessfulUpdateExport_AppliesValuesToInMemoryCsoAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = ConnectedSystemObjectStatus.Normal,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Applied Name",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = CreateSucceedingCallsConnector();

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        Assert.That(cso.AttributeValues.Any(av => av.AttributeId == displayNameAttr.Id && av.StringValue == "Applied Name"), Is.True,
            "the exported value must be applied to the CSO's in-memory AttributeValues");
        Assert.That(result.OptimisticApplyAppliedCount, Is.EqualTo(1));
        Assert.That(cso.LastUpdated, Is.Null, "optimistic apply must never stamp LastUpdated (D2)");
        Assert.That(cso.Status, Is.EqualTo(ConnectedSystemObjectStatus.Normal), "optimistic apply must never touch parent CSO fields (D2)");
    }

    /// <summary>
    /// Issue #1079 (D7): a failure during optimistic apply must be swallowed, logged, and must
    /// never fail the batch, the Pending Export updates, or the Activity - the export itself
    /// already succeeded against the Connected System.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_OptimisticApplyThrows_SwallowsFailureAndDoesNotFailBatchAsync()
    {
        // Arrange
        var throwingRepo = new ThrowingOnApplySyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: throwingRepo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            AttributeValues = new()
        };
        syncRepo.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Doomed Name",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        syncRepo.SeedPendingExport(pendingExport);

        var mockConnector = CreateSucceedingCallsConnector();

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert: the export itself still succeeded despite optimistic apply throwing.
        Assert.That(result.SuccessCount, Is.EqualTo(1));
        Assert.That(result.FailedCount, Is.EqualTo(0));
        Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Exported));
        Assert.That(result.OptimisticApplyFailedCount, Is.EqualTo(1));
        Assert.That(cso.AttributeValues, Is.Empty, "a failed apply must leave the CSO untouched, not partially applied");
    }

    /// <summary>
    /// Issue #1936: an auto-confirmed file export is the only confirmation a target written in Export Only mode ever
    /// gets, since nothing imports from it. The values it wrote must therefore be recorded on the Connected System
    /// Object, or JIM's view of the target stays empty and every later removal is lost: a value cleared in the
    /// Metaverse matches the "nothing" JIM thinks the target holds, so no change is ever staged to clear it.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_AutoConfirmingFileExport_RecordsExportedValuesOnTheConnectedSystemObjectAsync()
    {
        var (targetSystem, cso, displayNameAttr) = SeedFileUpdateExport(SyncRepo, "Recorded Name");
        var connector = CreateSucceedingFileConnector(autoConfirm: true);

        var result = await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(1));
            Assert.That(cso.AttributeValues.Any(av => av.AttributeId == displayNameAttr.Id && av.StringValue == "Recorded Name"), Is.True,
                "the value the export wrote must be recorded on the Connected System Object");
            Assert.That(await SyncRepo.GetPendingExportByConnectedSystemObjectIdAsync(cso.Id), Is.Null,
                "a recorded, auto-confirmed export is complete");
            Assert.That(result.UnrecordedExportCount, Is.Zero);
        }
    }

    [Test]
    public async Task ExecuteExportsAsync_AutoConfirmedDecimalExport_LaterClearIsNotAlreadyCurrentAsync()
    {
        var (system, cso, attribute) = SeedFileUpdateExport(SyncRepo, "unused");
        attribute.Type = AttributeDataType.Decimal;
        var pending = await SyncRepo.GetPendingExportByConnectedSystemObjectIdAsync(cso.Id);
        var change = pending!.AttributeValueChanges.Single();
        change.StringValue = null;
        change.DecimalValue = 123.45m;
        var connector = CreateSucceedingFileConnector(autoConfirm: true);

        await Jim.ExportExecution.ExecuteExportsAsync(system, connector.Object, SyncRunMode.PreviewAndSync);

        Assert.That(cso.AttributeValues.SingleOrDefault(v => v.AttributeId == attribute.Id)?.DecimalValue, Is.EqualTo(123.45m));
        Assert.That(await SyncRepo.GetPendingExportByConnectedSystemObjectIdAsync(cso.Id), Is.Null);
        var clear = new PendingExportAttributeValueChange
        {
            Attribute = attribute, AttributeId = attribute.Id, ChangeType = PendingExportAttributeChangeType.Update
        };
        Assert.That(SyncEngine.IsCsoAttributeAlreadyCurrent(clear,
            cso.AttributeValues.Where(v => v.AttributeId == attribute.Id)), Is.False,
            "export staging must retain the later clear");
    }

    /// <summary>
    /// Issue #1936: a file export still awaiting its confirming import records its values too, as a calls-based
    /// export does (#1079), so the import's diff finds them already present.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_FileExportAwaitingConfirmation_RecordsExportedValuesAndKeepsTheExportAsync()
    {
        var (targetSystem, cso, displayNameAttr) = SeedFileUpdateExport(SyncRepo, "Awaiting Confirmation");
        var connector = CreateSucceedingFileConnector(autoConfirm: false);

        await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync);

        var kept = await SyncRepo.GetPendingExportByConnectedSystemObjectIdAsync(cso.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cso.AttributeValues.Any(av => av.AttributeId == displayNameAttr.Id && av.StringValue == "Awaiting Confirmation"), Is.True);
            Assert.That(kept?.Status, Is.EqualTo(PendingExportStatus.Exported), "the confirming import still owns confirmation here");
        }
    }

    /// <summary>
    /// Issue #1936: where an auto-confirmed export's values cannot be recorded, the export is not confirmed. It is
    /// left to be sent again on the next export run, which writes the same row again and retries the recording,
    /// and the run reports it. Confirming it regardless would leave JIM's view of the target empty with nothing
    /// left to repair it, because no import ever runs against an Export Only target.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_AutoConfirmingFileExportWhoseValuesCannotBeRecorded_SendsItAgainNextRunAsync()
    {
        var throwingRepo = new ThrowingOnApplySyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: throwingRepo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);
        var (targetSystem, cso, _) = SeedFileUpdateExport(syncRepo, "Unrecorded Name");
        var received = new List<PendingExport>();
        var connector = CreateSucceedingFileConnector(autoConfirm: true, received);

        var result = await jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync);

        var retained = await syncRepo.GetPendingExportByConnectedSystemObjectIdAsync(cso.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(1), "the file was written; the export did not fail");
            Assert.That(result.UnrecordedExportCount, Is.EqualTo(1), "the run must report what it could not record");
            Assert.That(retained, Is.Not.Null, "an export whose values were not recorded must not be confirmed away");
            Assert.That(retained!.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed));
            Assert.That(retained!.AttributeValueChanges.Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(cso.AttributeValues, Is.Empty);
        }

        await jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync);

        Assert.That(received.Count(pe => pe.Id == retained!.Id), Is.EqualTo(2), "the next run must send it again");
    }

    /// <summary>
    /// Issue #2183: an export Attribute Flow expression returning text for a Number attribute is staged as text, which
    /// the Connector writes but optimistic apply cannot record as a number. An auto-confirmed export carrying such a
    /// change is not confirmed (#1936's rule for values that cannot be recorded): it is left to be sent again and the run
    /// reports it, while an export in the same batch whose values were recorded is confirmed as usual. The value the
    /// Update replaced is no longer recorded, and no value holding nothing is stored in its place.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_AutoConfirmingFileExportOfAValueItsAttributeCannotHold_LeavesThatExportUnconfirmedAsync()
    {
        var (targetSystem, recordedCso, displayNameAttr) = SeedFileUpdateExport(SyncRepo, "Recorded Name");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var userAccountControlAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.UserAccountControl.ToString());
        var unrecordedCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            AttributeValues = new()
        };
        unrecordedCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), ConnectedSystemObject = unrecordedCso, AttributeId = userAccountControlAttr.Id, Attribute = userAccountControlAttr, IntValue = 514
        });
        SyncRepo.SeedConnectedSystemObject(unrecordedCso);
        SyncRepo.SeedPendingExport(new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = unrecordedCso,
            ConnectedSystemObjectId = unrecordedCso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(), ChangeType = PendingExportAttributeChangeType.Update, AttributeId = userAccountControlAttr.Id,
                    Attribute = userAccountControlAttr, StringValue = "512", Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        });
        var connector = CreateSucceedingFileConnector(autoConfirm: true);

        var result = await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync);

        var retained = await SyncRepo.GetPendingExportByConnectedSystemObjectIdAsync(unrecordedCso.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(2), "both rows were written; neither export failed");
            Assert.That(result.UnrecordedExportCount, Is.EqualTo(1), "the run must report the export it could not record");
            Assert.That(retained?.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed),
                "an export whose value was not recorded must not be confirmed away");
            Assert.That(retained?.AttributeValueChanges.Select(c => c.Status),
                Is.All.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed));
            Assert.That(unrecordedCso.AttributeValues.Where(av => av.AttributeId == userAccountControlAttr.Id), Is.Empty,
                "the replaced 514 is no longer recorded, and no value holding nothing stands in for 512");
            Assert.That(await SyncRepo.GetPendingExportByConnectedSystemObjectIdAsync(recordedCso.Id), Is.Null,
                "the export whose values were recorded is confirmed as usual");
            Assert.That(recordedCso.AttributeValues.Any(av => av.AttributeId == displayNameAttr.Id && av.StringValue == "Recorded Name"), Is.True);
        }
    }

    /// <summary>
    /// Issue #1936: an auto-confirmed Delete is the only confirmation its object will ever get on a target that is
    /// never imported from, whatever the object's status. A Pending Provisioning object was already removed at that
    /// point (see <c>IsUnconfirmedProvisioningDeleteSuccess</c>), but one an import had once confirmed (a system that
    /// ran in Bidirectional mode before Export Only) was left behind for ever, its row gone from the file.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_AutoConfirmedDeleteOfAConfirmedObject_RemovesTheConnectedSystemObjectAsync()
    {
        var cso = SeedFileDeleteExport(SyncRepo, ConnectedSystemObjectStatus.Normal, out var targetSystem);
        var connector = CreateSucceedingFileConnector(autoConfirm: true);

        var result = await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(1));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.False, "the deleted object must not outlive its confirmed Delete");
            Assert.That(await SyncRepo.GetPendingExportByConnectedSystemObjectIdAsync(cso.Id), Is.Null);
            Assert.That(result.ProcessedExportItems.Single().ConnectedSystemObjectRemoved, Is.True);
        }
    }

    /// <summary>Where a confirming import owns confirmation, a Delete still waits for it to see the object gone.</summary>
    [Test]
    public async Task ExecuteExportsAsync_DeleteOfAConfirmedObjectAwaitingConfirmation_KeepsTheConnectedSystemObjectAsync()
    {
        var cso = SeedFileDeleteExport(SyncRepo, ConnectedSystemObjectStatus.Normal, out var targetSystem);
        var connector = CreateSucceedingFileConnector(autoConfirm: false);

        await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.True);
            Assert.That((await SyncRepo.GetPendingExportByConnectedSystemObjectIdAsync(cso.Id))?.Status, Is.EqualTo(PendingExportStatus.Exported));
        }
    }

    /// <summary>A file-style Delete export for a Connected System Object with the given status.</summary>
    private ConnectedSystemObject SeedFileDeleteExport(SyncRepository syncRepo, ConnectedSystemObjectStatus status, out ConnectedSystem targetSystem)
    {
        targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = status,
            AttributeValues = new()
        };
        syncRepo.SeedConnectedSystemObject(cso);

        syncRepo.SeedPendingExport(new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Delete,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        });

        return cso;
    }

    /// <summary>A file-style Update export of DisplayName for a Connected System Object holding no values yet.</summary>
    private (ConnectedSystem TargetSystem, ConnectedSystemObject Cso, ConnectedSystemObjectTypeAttribute DisplayNameAttr) SeedFileUpdateExport(
        SyncRepository syncRepo, string displayName)
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            AttributeValues = new()
        };
        syncRepo.SeedConnectedSystemObject(cso);

        syncRepo.SeedPendingExport(new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = displayName,
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        });

        return (targetSystem, cso, displayNameAttr);
    }

    /// <summary>A file-based connector that writes every export successfully, auto-confirming or not.</summary>
    private static Mock<IConnector> CreateSucceedingFileConnector(bool autoConfirm, List<PendingExport>? received = null)
    {
        var mockConnector = new Mock<IConnector>();
        var mockFileConnector = mockConnector.As<IConnectorExportUsingFiles>();
        mockConnector.As<IConnectorCapabilities>().Setup(c => c.SupportsAutoConfirmExport).Returns(autoConfirm);
        mockConnector.Setup(c => c.Name).Returns("Test File Connector");
        mockFileConnector.Setup(c => c.ExportAsync(
                It.IsAny<IList<ConnectedSystemSettingValue>>(),
                It.IsAny<IList<PendingExport>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<ConnectedSystemSettingValue> _, IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
            {
                received?.AddRange(exports);
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });
        return mockConnector;
    }

    /// <summary>
    /// Issue #1079 (D6): Delete-ChangeType Pending Exports are skipped entirely by optimistic
    /// apply; the CSO obsolete/delete lifecycle owns that path.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DeleteChangeTypeExport_DoesNotApplyAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Delete,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = CreateSucceedingCallsConnector();

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(1));
        Assert.That(result.OptimisticApplyAppliedCount, Is.EqualTo(0));
        Assert.That(result.OptimisticApplySkippedCount, Is.EqualTo(1));
        Assert.That(cso.AttributeValues, Is.Empty);
    }

    /// <summary>
    /// Issue #1079: Preview mode short circuits before execution, so optimistic apply must never run.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_PreviewOnlyMode_DoesNotApplyAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Should Not Apply",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewOnly);

        // Assert
        Assert.That(cso.AttributeValues, Is.Empty);
        Assert.That(result.OptimisticApplyAppliedCount, Is.EqualTo(0));
    }

    /// <summary>
    /// Orchestrator review finding #1: ProcessBatchesInParallelAsync's result aggregation lock
    /// only copied SuccessCount/FailedCount/DeferredCount/ProcessedExportItems/
    /// CreatedContainerExternalIds from each batch's own ExportExecutionResult into the shared
    /// result, silently dropping the four OptimisticApply* counters whenever exports ran via the
    /// parallel path (deferred references resolved, MaxParallelism &gt; 1). The end-of-run summary
    /// log line must be truthful (Synchronisation Integrity: log summary statistics at the end of
    /// every batch operation), so a parallel run's counters must match what actually happened.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredBatches_AggregatesOptimisticApplyCountersAsync()
    {
        // Arrange: 4 deferred (reference-bearing) exports, batch size 2 -> 2 batches, so once
        // references resolve, ProcessDeferredExportsAsync routes them through the parallel path.
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        // The referenced CSO the Manager reference on each export resolves against.
        var managerMvoId = Guid.NewGuid();
        SyncRepo.SeedMetaverseObject(new MetaverseObject { Id = managerMvoId });
        var managerCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObjectId = managerMvoId,
            AttributeValues = new()
            {
                new() { Id = Guid.NewGuid(), Attribute = objectGuidAttr, AttributeId = objectGuidAttr.Id, GuidValue = Guid.NewGuid() }
            }
        };
        SyncRepo.SeedConnectedSystemObject(managerCso);

        const int exportCount = 4;
        var csos = new List<ConnectedSystemObject>();
        for (var i = 0; i < exportCount; i++)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                AttributeValues = new()
            };
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedConnectedSystemObject(cso);
            csos.Add(cso);

            var pe = new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                Status = PendingExportStatus.Pending,
                ChangeType = PendingExportChangeType.Update,
                HasUnresolvedReferences = true,
                CreatedAt = DateTime.UtcNow.AddMinutes(i),
                AttributeValueChanges = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(), ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = displayNameAttr.Id, Attribute = displayNameAttr, StringValue = $"Parallel User {i}",
                        Status = PendingExportAttributeChangeStatus.Pending
                    },
                    new()
                    {
                        Id = Guid.NewGuid(), ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = managerAttr.Id, Attribute = managerAttr, UnresolvedReferenceValue = managerMvoId.ToString(),
                        Status = PendingExportAttributeChangeStatus.Pending
                    }
                }
            };
            PendingExportsData.Add(pe);
            SyncRepo.SeedPendingExport(pe);
        }

        var primaryConnector = CreateSucceedingCallsConnector();
        Func<IConnector> connectorFactory = () => CreateSucceedingCallsConnector().Object;
        Func<JIM.Data.Repositories.ISyncRepositoryScope> repositoryFactory = () =>
            new JIM.Data.Repositories.SyncRepositoryScope(TestUtilities.CreateSyncRepository(pendingExports: PendingExportsData));

        var options = new ExportExecutionOptions
        {
            BatchSize = 2,
            MaxParallelism = 2
        };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            primaryConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            connectorFactory: connectorFactory,
            repositoryFactory: repositoryFactory);

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(exportCount));
        Assert.That(result.OptimisticApplyAppliedCount, Is.EqualTo(exportCount),
            "the parallel path must aggregate OptimisticApplyAppliedCount from each batch's own result, not drop it");
        foreach (var cso in csos)
        {
            Assert.That(cso.AttributeValues.Any(av => av.AttributeId == displayNameAttr.Id), Is.True,
                "optimistic apply must actually have run for each parallel batch (the counter is not just coincidentally right)");
        }
    }

    /// <summary>
    /// Repository that throws when optimistic apply tries to persist the delta, to prove D7's
    /// failure-containment guarantee (the batch, Pending Export updates, and Activity must not fail).
    /// </summary>
    private sealed class ThrowingOnApplySyncRepository : SyncRepository
    {
        public override Task ApplyExportedAttributeValuesAsync(
            List<ConnectedSystemObjectAttributeValue> additions, List<Guid> removalValueIds, IReadOnlyCollection<Guid> affectedCsoIds)
        {
            throw new InvalidOperationException("Simulated optimistic export apply failure");
        }
    }

    #endregion

    #region batch scan efficiency (issue #985)

    /// <summary>
    /// Spy repository that counts how many times the export batch-collection loop hits the
    /// database. Deferred (reference-bearing) exports stay Pending in the database for the
    /// whole collection loop, so a scan that restarts from the beginning for every batch
    /// degrades to O(n²) page loads at scale (issue #985).
    /// </summary>
    private sealed class BatchLoadCountingSyncRepository : SyncRepository
    {
        public int BatchLoadCalls;
        public int RemainingDeferredCalls;
        public int ExecutableProbeCalls;

        public override Task<List<ExecutableExportSummary>> GetExecutableExportBatchSummaryAsync(int connectedSystemId, int take, DateTime? afterCreatedAt, Guid? afterId,
            IReadOnlyCollection<PendingExportChangeType>? excludedChangeTypes = null)
        {
            Interlocked.Increment(ref BatchLoadCalls);
            return base.GetExecutableExportBatchSummaryAsync(connectedSystemId, take, afterCreatedAt, afterId, excludedChangeTypes);
        }

        public override Task<List<Guid>> GetRemainingDeferredExportIdsAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
        {
            Interlocked.Increment(ref RemainingDeferredCalls);
            return base.GetRemainingDeferredExportIdsAsync(connectedSystemId, afterCreatedAt, afterId);
        }

        public override Task<bool> AnyExecutableNonDeferredExportsAfterAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId)
        {
            Interlocked.Increment(ref ExecutableProbeCalls);
            return base.AnyExecutableNonDeferredExportsAfterAsync(connectedSystemId, afterCreatedAt, afterId);
        }
    }

    /// <summary>
    /// Simulates database persistence isolation for the parallel export batch path: the real
    /// ProcessBatchesInParallelAsync re-loads each batch's Pending Exports by ID on a FRESH
    /// per-batch DbContext, which only sees state that has been persisted. The plain in-memory
    /// repository returns live object references, so in-memory mutations (such as reference
    /// resolution) are visible to "re-loads" even when nothing was persisted; that masks exactly
    /// the class of bug this fake exists to expose. Here, GetPendingExportsByIdsAsync returns
    /// deep clones of the last-PERSISTED state, and only UpdatePendingExportsAsync (the persist
    /// event) refreshes that state.
    /// </summary>
    private sealed class PersistenceIsolatingSyncRepository : SyncRepository
    {
        private readonly Dictionary<Guid, PendingExport> _persistedState = new();
        private readonly object _persistLock = new();

        /// <summary>
        /// Seeds a Pending Export into the store AND snapshots it as the persisted (committed)
        /// state, as a real database row would be after the sync run that created it.
        /// </summary>
        public void SeedPendingExportAsPersisted(PendingExport pendingExport)
        {
            SeedPendingExport(pendingExport);
            lock (_persistLock)
                _persistedState[pendingExport.Id] = ClonePendingExport(pendingExport);
        }

        public override Task UpdatePendingExportsAsync(IEnumerable<PendingExport> pendingExports)
        {
            var list = pendingExports.ToList();
            lock (_persistLock)
            {
                foreach (var pe in list)
                    _persistedState[pe.Id] = ClonePendingExport(pe);
            }
            return base.UpdatePendingExportsAsync(list);
        }

        public override Task PersistResolvedReferencesAsync(IReadOnlyCollection<PendingExport> pendingExports,
            IReadOnlyCollection<PendingExportAttributeValueChange> resolvedChanges)
        {
            lock (_persistLock)
            {
                foreach (var pe in pendingExports)
                    _persistedState[pe.Id] = ClonePendingExport(pe);
            }
            return base.PersistResolvedReferencesAsync(pendingExports, resolvedChanges);
        }

        public override Task<List<PendingExport>> GetPendingExportsByIdsAsync(IReadOnlyCollection<Guid> pendingExportIds)
        {
            lock (_persistLock)
            {
                var result = pendingExportIds
                    .Where(id => _persistedState.ContainsKey(id))
                    .Select(id => ClonePendingExport(_persistedState[id]))
                    .ToList();
                return Task.FromResult(result);
            }
        }

        private static PendingExport ClonePendingExport(PendingExport source)
        {
            return new PendingExport
            {
                Id = source.Id,
                ConnectedSystemId = source.ConnectedSystemId,
                ConnectedSystem = source.ConnectedSystem,
                ConnectedSystemObject = source.ConnectedSystemObject,
                ConnectedSystemObjectId = source.ConnectedSystemObjectId,
                SourceMetaverseObjectId = source.SourceMetaverseObjectId,
                Status = source.Status,
                ChangeType = source.ChangeType,
                CreatedAt = source.CreatedAt,
                HasUnresolvedReferences = source.HasUnresolvedReferences,
                ErrorCount = source.ErrorCount,
                FailingSince = source.FailingSince,
                LastAttemptedAt = source.LastAttemptedAt,
                AttributeValueChanges = new(source.AttributeValueChanges.Select(avc => new PendingExportAttributeValueChange
                {
                    Id = avc.Id,
                    PendingExportId = avc.PendingExportId,
                    AttributeId = avc.AttributeId,
                    Attribute = avc.Attribute,
                    ChangeType = avc.ChangeType,
                    Status = avc.Status,
                    StringValue = avc.StringValue,
                    UnresolvedReferenceValue = avc.UnresolvedReferenceValue,
                    GuidValue = avc.GuidValue,
                    IntValue = avc.IntValue,
                    ExportAttemptCount = avc.ExportAttemptCount,
                    ResolvedReferenceCsoId = avc.ResolvedReferenceCsoId
                }))
            };
        }
    }

    /// <summary>
    /// #2816: a large group losing a few members is handed to the Connector with only the members its changes name,
    /// beside how many it holds, and optimistic apply records the removals on the stored object, which keeps every other
    /// member.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_LargeGroupLosingMembers_HandsOverOnlyTheNamedMembersAndRecordsTheRemovalsAsync()
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var groupType = new ConnectedSystemObjectType { Id = 9001, Name = "groupOfNames", ConnectedSystem = targetSystem, ConnectedSystemId = targetSystem.Id };
        var member = new ConnectedSystemObjectTypeAttribute
        {
            Id = 9002, Name = "member", Type = AttributeDataType.Reference, AttributePlurality = AttributePlurality.MultiValued,
            ConnectedSystemObjectType = groupType
        };
        groupType.Attributes = [member];
        SyncRepo.SeedObjectType(groupType);

        var group = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(), ConnectedSystemId = targetSystem.Id, Type = groupType, TypeId = groupType.Id, Status = ConnectedSystemObjectStatus.Normal
        };
        var members = Enumerable.Range(0, 20).Select(i => new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), Attribute = member, AttributeId = member.Id, ReferenceValueId = Guid.NewGuid(),
            UnresolvedReferenceValue = $"cn=user{i},ou=people,dc=glitterband,dc=local", ConnectedSystemObject = group
        }).ToList();
        group.AttributeValues.AddRange(members);
        SyncRepo.SeedConnectedSystemObject(group);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(), ConnectedSystemId = targetSystem.Id, ConnectedSystem = targetSystem, ConnectedSystemObject = group,
            ConnectedSystemObjectId = group.Id, Status = PendingExportStatus.Pending, ChangeType = PendingExportChangeType.Update,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new(members.Take(2).Select(removed => new PendingExportAttributeValueChange
            {
                Id = Guid.NewGuid(), ChangeType = PendingExportAttributeChangeType.Remove, AttributeId = member.Id, Attribute = member,
                StringValue = removed.UnresolvedReferenceValue, ResolvedReferenceCsoId = removed.ReferenceValueId,
                Status = PendingExportAttributeChangeStatus.Pending
            }))
        };
        SyncRepo.SeedPendingExport(pendingExport);

        var handedOver = new List<(int Loaded, int Held)>();
        var connector = new Mock<IConnector>();
        connector.Setup(c => c.Name).Returns("Test Connector");
        connector.As<IConnectorExportUsingCalls>()
            .Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
            {
                handedOver.AddRange(exports.Select(pe => (
                    pe.ConnectedSystemObject!.AttributeValues.Count(av => av.AttributeId == member.Id),
                    pe.ConnectedSystemObject.HeldValueCount("member"))));
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });

        var result = await Jim.ExportExecution.ExecuteExportsAsync(targetSystem, connector.Object, SyncRunMode.PreviewAndSync);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handedOver, Is.EqualTo(new[] { (2, 4) }), "the two named members are loaded; at least four are held");
            Assert.That(result.SuccessCount, Is.EqualTo(1));
            Assert.That(result.OptimisticApplyAppliedCount, Is.EqualTo(1));
            Assert.That(group.AttributeValues, Is.EquivalentTo(members.Skip(2)), "the stored group keeps every other member and loses the two");
        }
    }

    private static Mock<IConnector> CreateSucceedingCallsConnector()
    {
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());
        return mockConnector;
    }

    private PendingExport CreateSeededCreateExport(ConnectedSystem targetSystem, ConnectedSystemObjectType type,
        DateTime createdAt, bool hasUnresolvedReferences)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = type,
            TypeId = type.Id
        };
        ConnectedSystemObjectsData.Add(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Create,
            CreatedAt = createdAt,
            HasUnresolvedReferences = hasUnresolvedReferences,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        return pendingExport;
    }

    /// <summary>
    /// Issue #985: with N deferred (reference-bearing) exports and batch size B, batch
    /// collection must be a single forward sweep over the query (ceil(N/B) pages plus one
    /// exhaustion probe), not a restart-from-zero rescan per batch, which costs O((N/B)²)
    /// page loads and starved the connector for hours at 200K scale.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DeferredExports_BatchCollectionIsSinglePassAsync()
    {
        // Arrange: a fresh application wired to a counting repository.
        var countingRepo = new BatchLoadCountingSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: countingRepo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        const int exportCount = 250;
        const int batchSize = 100;
        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        for (var i = 0; i < exportCount; i++)
        {
            var pe = CreateSeededCreateExport(targetSystem, targetUserType,
                baseTime.AddMilliseconds(i), hasUnresolvedReferences: true);
            countingRepo.SeedPendingExport(pe);
        }

        var mockConnector = CreateSucceedingCallsConnector();
        var options = new ExportExecutionOptions { BatchSize = batchSize };

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None);

        // Assert: every export was collected...
        Assert.That(result.ProcessedPendingExportIds, Has.Count.EqualTo(exportCount));

        // ...in a single forward sweep: 3 pages of 100 + 1 exhaustion probe.
        const int maxExpectedBatchLoads = exportCount / batchSize + 2;
        Assert.That(countingRepo.BatchLoadCalls, Is.LessThanOrEqualTo(maxExpectedBatchLoads),
            $"Batch collection re-scanned the Pending Export query: {countingRepo.BatchLoadCalls} page loads " +
            $"for {exportCount} deferred exports at batch size {batchSize} (expected <= {maxExpectedBatchLoads}). " +
            "See issue #985.");
    }

    /// <summary>
    /// Issue #985 (c): once a loaded batch is discovered to contain only deferred
    /// (reference-bearing) exports and nothing executable, the collection loop must stop
    /// page-by-page scanning and collect all remaining deferred exports with a single bulk
    /// repository call, rather than continuing to page 100 at a time purely to build the
    /// deferred list. With N=1000 deferred exports and batch size 100, the first page already
    /// reveals the batch is entirely deferred, so at most one further page load plus exactly
    /// one bulk collect call are needed (previously this cost ceil(N/B)+1 = 11 page loads).
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_AllDeferredExports_FastPathsRemainingCollectionInSingleBulkCallAsync()
    {
        // Arrange: a fresh application wired to a counting repository.
        var countingRepo = new BatchLoadCountingSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: countingRepo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        const int exportCount = 1000;
        const int batchSize = 100;
        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        for (var i = 0; i < exportCount; i++)
        {
            var pe = CreateSeededCreateExport(targetSystem, targetUserType,
                baseTime.AddMilliseconds(i), hasUnresolvedReferences: true);
            countingRepo.SeedPendingExport(pe);
        }

        var mockConnector = CreateSucceedingCallsConnector();
        var options = new ExportExecutionOptions { BatchSize = batchSize };

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None);

        // Assert: every export was still collected...
        Assert.That(result.ProcessedPendingExportIds, Has.Count.EqualTo(exportCount));

        // ...via at most 2 page loads plus exactly one bulk "collect the rest" call, not
        // ceil(N/B) = 10 page loads (plus an exhaustion probe).
        Assert.That(countingRepo.BatchLoadCalls, Is.LessThanOrEqualTo(2),
            $"Batch collection paged through deferred exports instead of fast-pathing: " +
            $"{countingRepo.BatchLoadCalls} page loads for {exportCount} deferred exports at batch size {batchSize}. " +
            "See issue #985 (c).");
        Assert.That(countingRepo.RemainingDeferredCalls, Is.EqualTo(1),
            "Expected exactly one bulk GetRemainingDeferredExportIdsAsync call to collect the deferred tail.");
        Assert.That(countingRepo.ExecutableProbeCalls, Is.EqualTo(1),
            "Expected exactly one executable-exports existence probe before the fast path fired.");
    }

    /// <summary>
    /// Issue #985 (c): the fast path must only trigger for a batch that is entirely deferred.
    /// A batch mixing executable and deferred exports must execute the executable ones exactly
    /// as before (no fast path), while a later batch that is entirely deferred should still
    /// trigger the fast path for the remainder.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_MixedThenAllDeferredBatch_ExecutesImmediateNormallyAndFastPathsRestAsync()
    {
        // Arrange
        var countingRepo = new BatchLoadCountingSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: countingRepo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        const int batchSize = 4;
        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        var offset = 0;

        // Page 1 (4 rows): interleaved immediate/deferred; must NOT fast-path.
        var page1Types = new[] { false, true, false, true };
        foreach (var deferred in page1Types)
        {
            var pe = CreateSeededCreateExport(targetSystem, targetUserType,
                baseTime.AddMilliseconds(offset++), hasUnresolvedReferences: deferred);
            countingRepo.SeedPendingExport(pe);
        }

        // Page 2 (4 rows): entirely deferred; must fast-path and bulk-collect the rest.
        for (var i = 0; i < 4; i++)
        {
            var pe = CreateSeededCreateExport(targetSystem, targetUserType,
                baseTime.AddMilliseconds(offset++), hasUnresolvedReferences: true);
            countingRepo.SeedPendingExport(pe);
        }

        // Remaining tail (4 rows): all deferred, collected via the bulk call, not further pages.
        for (var i = 0; i < 4; i++)
        {
            var pe = CreateSeededCreateExport(targetSystem, targetUserType,
                baseTime.AddMilliseconds(offset++), hasUnresolvedReferences: true);
            countingRepo.SeedPendingExport(pe);
        }

        const int exportCount = 12;
        var mockConnector = CreateSucceedingCallsConnector();
        var options = new ExportExecutionOptions { BatchSize = batchSize };

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None);

        // Assert: every export accounted for and (trivially, since none reference real MVOs)
        // successfully exported, exactly as the pre-#985(c) page-by-page loop would produce.
        Assert.That(result.ProcessedPendingExportIds, Has.Count.EqualTo(exportCount));
        Assert.That(result.SuccessCount, Is.EqualTo(exportCount));

        // Only the 2 pages that were actually loaded; no further page loads once the
        // wholly-deferred second page triggered the fast path.
        Assert.That(countingRepo.BatchLoadCalls, Is.EqualTo(2),
            $"Expected exactly 2 page loads (mixed page 1, all-deferred page 2); got {countingRepo.BatchLoadCalls}.");
        Assert.That(countingRepo.RemainingDeferredCalls, Is.EqualTo(1),
            "Expected exactly one bulk GetRemainingDeferredExportIdsAsync call once page 2 was found to be entirely deferred.");
        Assert.That(countingRepo.ExecutableProbeCalls, Is.EqualTo(1),
            "Expected exactly one executable-exports existence probe (for the all-deferred page 2; " +
            "the mixed page 1 must not probe).");
    }

    /// <summary>
    /// Issue #985 (c) correctness guard: deferred and executable Pending Exports interleave in
    /// (CreatedAt, Id) order, so a contiguous run of a full batch of deferred exports can be
    /// followed by later executable ones. The fast path must NOT trigger in that case; breaking
    /// out of the scan after bulk-collecting only the deferred remainder would silently skip the
    /// executable exports for the whole run, a behaviour regression versus normal paging.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_FullDeferredBatchFollowedByExecutableExports_ExecutesExecutableExportsAsync()
    {
        // Arrange
        var countingRepo = new BatchLoadCountingSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: countingRepo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        const int batchSize = 4;
        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        var offset = 0;

        // Page 1 (exactly one full batch): entirely deferred.
        for (var i = 0; i < batchSize; i++)
        {
            var pe = CreateSeededCreateExport(targetSystem, targetUserType,
                baseTime.AddMilliseconds(offset++), hasUnresolvedReferences: true);
            countingRepo.SeedPendingExport(pe);
        }

        // Later rows: executable (non-deferred) exports created after the deferred run.
        var executableIds = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var pe = CreateSeededCreateExport(targetSystem, targetUserType,
                baseTime.AddMilliseconds(offset++), hasUnresolvedReferences: false);
            countingRepo.SeedPendingExport(pe);
            executableIds.Add(pe.Id);
        }

        const int exportCount = batchSize + 3;
        var mockConnector = CreateSucceedingCallsConnector();
        var options = new ExportExecutionOptions { BatchSize = batchSize };

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None);

        // Assert: the executable exports created after the all-deferred batch must have been
        // collected and executed in this run, exactly as page-by-page scanning would have done.
        Assert.That(result.ProcessedPendingExportIds, Is.SupersetOf(executableIds),
            "Executable exports beyond an all-deferred batch were never collected; the fast path " +
            "must not break out of the scan while executable exports remain. See issue #985 (c).");
        Assert.That(result.SuccessCount, Is.EqualTo(exportCount),
            $"All {exportCount} exports (deferred + executable) should have exported successfully in this run.");

        // The probe found executable exports beyond the cursor, so the fast path must not have
        // fired; the loop kept paging normally instead.
        Assert.That(countingRepo.RemainingDeferredCalls, Is.EqualTo(0),
            "The deferred bulk-collect must not fire while executable exports remain beyond the cursor.");
        Assert.That(countingRepo.ExecutableProbeCalls, Is.GreaterThanOrEqualTo(1),
            "Expected the all-deferred page 1 to trigger the executable-exports existence probe.");
    }

    /// <summary>
    /// Regression guard for the parallel deferred-export path: ProcessBatchesInParallelAsync
    /// re-loads each batch's Pending Exports by ID on a fresh per-batch repository/DbContext,
    /// which only sees PERSISTED state. Reference resolution happens in memory before dispatch,
    /// so the resolutions must be persisted BEFORE the parallel batches execute; otherwise each
    /// batch re-loads the stale unresolved rows and sends raw Metaverse Object identifiers to
    /// the target directory ("member: value #0 invalid per syntax" against OpenLDAP; observed
    /// 2026-07-13 when the Max Export Parallelism default first exceeded 1). The sequential path
    /// masks this by passing the in-memory objects straight to the connector. Run with the whole pass in one chunk
    /// and in chunks smaller than it, since each chunk is resolved and saved only as the batches reach it.
    /// </summary>
    [TestCase(2_000)]
    [TestCase(4)]
    public async Task ExecuteExportsAsync_ParallelDeferredExports_ConnectorReceivesResolvedReferencesAsync(int deferredChunkSize)
    {
        // Arrange: an application wired to a persistence-isolating repository, so per-batch
        // re-loads behave like a real fresh DbContext (persisted state only).
        var isolatingRepo = new PersistenceIsolatingSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: isolatingRepo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        // Referenced MVOs with target CSOs so every deferred reference resolves in this run.
        var referencedMvoIds = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var mvoId = Guid.NewGuid();
            referencedMvoIds.Add(mvoId);
            isolatingRepo.SeedMetaverseObject(new MetaverseObject { Id = mvoId });

            var referencedCso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                MetaverseObjectId = mvoId,
                AttributeValues = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        Attribute = objectGuidAttr,
                        AttributeId = objectGuidAttr.Id,
                        GuidValue = Guid.NewGuid()
                    }
                }
            };
            isolatingRepo.SeedConnectedSystemObject(referencedCso);
        }

        // Six deferred reference-bearing exports at batch size 2 = three deferred batches,
        // which is what routes execution through ProcessBatchesInParallelAsync (it requires
        // more than one batch) when MaxParallelism > 1 and both factories are supplied.
        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        for (var i = 0; i < 6; i++)
        {
            var pe = CreateSeededCreateExport(targetSystem, targetUserType,
                baseTime.AddMilliseconds(i), hasUnresolvedReferences: true);
            pe.AttributeValueChanges.Add(new PendingExportAttributeValueChange
            {
                Id = Guid.NewGuid(),
                PendingExportId = pe.Id,
                ChangeType = PendingExportAttributeChangeType.Add,
                AttributeId = managerAttr.Id,
                Attribute = managerAttr,
                UnresolvedReferenceValue = referencedMvoIds[i].ToString(),
                Status = PendingExportAttributeChangeStatus.Pending
            });
            isolatingRepo.SeedPendingExportAsPersisted(pe);
        }

        // Recording connectors: capture the reference values each batch's connector actually
        // receives, cloned AT CALL TIME so later in-memory mutations cannot mask staleness.
        var receivedReferenceValues = new System.Collections.Concurrent.ConcurrentBag<(Guid PeId, string? StringValue, string? UnresolvedReferenceValue)>();
        Mock<IConnector> CreateRecordingConnector()
        {
            var mock = new Mock<IConnector>();
            var export = mock.As<IConnectorExportUsingCalls>();
            mock.Setup(c => c.Name).Returns("Recording Test Connector");
            export.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
                .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                {
                    foreach (var pe in exports)
                        foreach (var avc in pe.AttributeValueChanges.Where(a => a.AttributeId == managerAttr.Id))
                            receivedReferenceValues.Add((pe.Id, avc.StringValue, avc.UnresolvedReferenceValue));
                    return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
                });
            return mock;
        }

        var primaryConnector = CreateRecordingConnector();
        var options = new ExportExecutionOptions { BatchSize = 2, MaxParallelism = 2, DeferredChunkSize = deferredChunkSize };

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            primaryConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            progressCallback: null,
            connectorFactory: () => CreateRecordingConnector().Object,
            repositoryFactory: () => new JIM.Data.Repositories.SyncRepositoryScope(isolatingRepo));

        // Assert: every deferred export reached a connector, and every reference the connectors
        // received was RESOLVED (StringValue populated, unresolved marker cleared). Before the
        // fix, the parallel batches re-loaded pre-resolution rows and received raw MVO GUIDs.
        Assert.That(receivedReferenceValues.Count, Is.EqualTo(6),
            "All six deferred exports should have been executed via connector batches.");
        var unresolvedReceived = receivedReferenceValues
            .Where(v => string.IsNullOrEmpty(v.StringValue) || !string.IsNullOrEmpty(v.UnresolvedReferenceValue))
            .ToList();
        Assert.That(unresolvedReceived, Is.Empty,
            "Connector received unresolved reference values; in-memory resolutions must be persisted " +
            "before parallel deferred batches re-load their exports from fresh contexts. Received: " +
            string.Join("; ", unresolvedReceived.Select(v => $"PE {v.PeId}: StringValue='{v.StringValue}', Unresolved='{v.UnresolvedReferenceValue}'")));
        Assert.That(result.FailedCount, Is.EqualTo(0), "No deferred export should fail in this scenario.");
    }

    /// <summary>
    /// Records each chunk the deferred pass loads, into a log the test's progress callback writes to as well, so the
    /// order of loads and progress reports can be read back. The pass loads its chunks through the same load as the
    /// parallel workers load their batches (#2813), and here the workers share this repository; a chunk is told apart as
    /// the load of exports still waiting on their references, since each chunk is resolved before any of its batches is
    /// handed out.
    /// </summary>
    /// <remarks>
    /// With <see cref="HoldChunk"/> set, that chunk (counted from one) is held, before it is recorded, until
    /// <see cref="ProgressMoved"/> completes or five seconds pass. With several workers, batches finish and report through
    /// the pass's gate on their own threads while later chunks are prepared ahead on the thread pool, so on a fast
    /// machine every chunk could otherwise be loaded before the first report arrived, however the pass behaved. Holding
    /// the last chunk until progress has moved asks whether the pass reports progress while it still has chunks to load,
    /// rather than which thread the scheduler ran first; a pass that only reported once every chunk was loaded still
    /// fails, once the hold runs out.
    /// </remarks>
    private sealed class DeferredChunkRecordingSyncRepository(List<string> events) : SyncRepository
    {
        public List<int> ChunkSizes { get; } = [];

        public int? HoldChunk { get; init; }

        public TaskCompletionSource ProgressMoved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _chunksSeen;

        public override async Task<List<PendingExport>> GetPendingExportsByIdsAsync(IReadOnlyCollection<Guid> pendingExportIds)
        {
            var loaded = await base.GetPendingExportsByIdsAsync(pendingExportIds);
            if (loaded.Any(pe => pe.HasUnresolvedReferences))
            {
                if (Interlocked.Increment(ref _chunksSeen) == HoldChunk)
                {
                    try
                    {
                        await ProgressMoved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch (TimeoutException)
                    {
                        // Progress never moved while the chunk was held: the test's assertions say so.
                    }
                }

                lock (events)
                {
                    ChunkSizes.Add(pendingExportIds.Count);
                    events.Add($"load:{pendingExportIds.Count}");
                }
            }
            return loaded;
        }
    }

    /// <summary>
    /// At 790k objects the deferred pass loaded all 39,907 deferred exports, fetched every object they referenced and
    /// saved every resolution before writing anything, and the Activity sat at 0% for about six minutes. The pass must
    /// work through the deferred exports a chunk at a time: each chunk loaded only once the one before it has been
    /// handed out, and the pass's own progress moving from the first chunk, rising to its total and never falling back.
    /// With several workers the next chunk is prepared as the one before it is handed out (#2605), so the pass may be up to
    /// two chunks ahead of the first batch written; five chunks leave room to see progress move before the last is loaded.
    /// </summary>
    [TestCase(1)]
    [TestCase(2)]
    public async Task ExecuteExportsAsync_DeferredExportsInChunks_LoadsEachChunkAsItIsReachedAndReportsPassProgressAsync(int maxParallelism)
    {
        // Arrange
        var events = new List<string>();
        // Nine exports in chunks of two: the fifth chunk is the last.
        var recordingRepo = new DeferredChunkRecordingSyncRepository(events) { HoldChunk = 5 };
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: recordingRepo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        const int deferredCount = 9;
        var anchors = new Dictionary<Guid, Guid>();
        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        for (var i = 0; i < deferredCount; i++)
        {
            var mvoId = Guid.NewGuid();
            var anchor = Guid.NewGuid();
            recordingRepo.SeedMetaverseObject(new MetaverseObject { Id = mvoId });
            recordingRepo.SeedConnectedSystemObject(new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                MetaverseObjectId = mvoId,
                AttributeValues = [new() { Id = Guid.NewGuid(), Attribute = objectGuidAttr, AttributeId = objectGuidAttr.Id, GuidValue = anchor }]
            });

            var pe = CreateSeededCreateExport(targetSystem, targetUserType, baseTime.AddMilliseconds(i), hasUnresolvedReferences: true);
            pe.AttributeValueChanges.Add(new PendingExportAttributeValueChange
            {
                Id = Guid.NewGuid(),
                PendingExportId = pe.Id,
                ChangeType = PendingExportAttributeChangeType.Add,
                AttributeId = managerAttr.Id,
                Attribute = managerAttr,
                UnresolvedReferenceValue = mvoId.ToString(),
                Status = PendingExportAttributeChangeStatus.Pending
            });
            recordingRepo.SeedPendingExport(pe);
            anchors[pe.Id] = anchor;
        }

        var sentManagerValues = new System.Collections.Concurrent.ConcurrentDictionary<Guid, string?>();
        Mock<IConnector> CreateRecordingConnector()
        {
            var mock = new Mock<IConnector>();
            mock.Setup(c => c.Name).Returns("Recording Test Connector");
            mock.As<IConnectorExportUsingCalls>()
                .Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
                .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                {
                    foreach (var pe in exports)
                        sentManagerValues[pe.Id] = pe.AttributeValueChanges.Single(a => a.AttributeId == managerAttr.Id).StringValue;
                    return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
                });
            return mock;
        }

        var passProgress = new List<int>();
        Task ProgressCallback(ExportProgressInfo info)
        {
            lock (events)
            {
                if (info.PassTotal.HasValue)
                {
                    Assert.That(info.PassTotal, Is.EqualTo(deferredCount), "the pass counts its own work: every deferred export");
                    passProgress.Add(info.PassProcessed ?? 0);
                    events.Add($"progress:{info.PassProcessed}");
                    if (info.PassProcessed > 0)
                        recordingRepo.ProgressMoved.TrySetResult();
                }
            }
            return Task.CompletedTask;
        }

        var options = new ExportExecutionOptions { BatchSize = 2, MaxParallelism = maxParallelism, DeferredChunkSize = 2 };

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            CreateRecordingConnector().Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None,
            ProgressCallback,
            connectorFactory: () => CreateRecordingConnector().Object,
            repositoryFactory: () => new JIM.Data.Repositories.SyncRepositoryScope(recordingRepo));

        // Assert
        var lastLoad = events.FindLastIndex(e => e.StartsWith("load:", StringComparison.Ordinal));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(deferredCount));
            Assert.That(sentManagerValues, Has.Count.EqualTo(deferredCount));
            foreach (var (peId, anchor) in anchors)
                Assert.That(sentManagerValues[peId], Is.EqualTo(anchor.ToString()), "every chunk's references are resolved before they are written");

            Assert.That(recordingRepo.ChunkSizes, Is.EqualTo(new[] { 2, 2, 2, 2, 1 }), "the pass loads its exports a chunk at a time");
            Assert.That(events.Take(lastLoad).Any(e => e.StartsWith("progress:", StringComparison.Ordinal) && e != "progress:0"), Is.True,
                $"the pass's progress must move before its last chunk is loaded. Events: {string.Join(", ", events)}");
            Assert.That(passProgress, Is.Ordered, "the pass's progress never falls back");
            Assert.That(passProgress[^1], Is.EqualTo(deferredCount), "the pass finishes at its own total");
        }
    }

    /// <summary>
    /// #2905: with several workers the deferred pass finishes no sooner than its longest batch, and only reaches that floor
    /// when the longest batch starts early enough for the others to overlap it. In queue order the largest group of the
    /// 500k load fell in the last chunk and ran alone for over two minutes at the end. The largest deferred export must be
    /// in the first wave of batches the workers start, wherever it falls in the queue.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredPass_LargestExportStartsInTheFirstWaveOfBatchesAsync()
    {
        // Arrange
        var repo = new SyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: repo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());
        var textAttributes = targetUserType.Attributes
            .Where(a => a.Type == AttributeDataType.Text && !a.IsExternalId && !a.IsSecondaryExternalId)
            .ToList();
        Assume.That(textAttributes, Has.Count.GreaterThanOrEqualTo(4), "enough attributes to make one export the largest");

        const int maxParallelism = 2;
        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        PendingExport? largest = null;
        for (var i = 0; i < 8; i++)
        {
            var mvoId = Guid.NewGuid();
            repo.SeedMetaverseObject(new MetaverseObject { Id = mvoId });
            repo.SeedConnectedSystemObject(new ConnectedSystemObject
            {
                Id = Guid.NewGuid(), ConnectedSystemId = targetSystem.Id, Type = targetUserType, TypeId = targetUserType.Id, MetaverseObjectId = mvoId,
                AttributeValues = [new() { Id = Guid.NewGuid(), Attribute = objectGuidAttr, AttributeId = objectGuidAttr.Id, GuidValue = Guid.NewGuid() }]
            });

            var pe = CreateSeededCreateExport(targetSystem, targetUserType, baseTime.AddMilliseconds(i), hasUnresolvedReferences: true);
            pe.AttributeValueChanges.Add(new PendingExportAttributeValueChange
            {
                Id = Guid.NewGuid(), PendingExportId = pe.Id, ChangeType = PendingExportAttributeChangeType.Add,
                AttributeId = managerAttr.Id, Attribute = managerAttr, UnresolvedReferenceValue = mvoId.ToString(),
                Status = PendingExportAttributeChangeStatus.Pending
            });

            // The last in the queue carries by far the most work.
            if (i == 7)
            {
                foreach (var change in TextChanges(pe, textAttributes))
                    pe.AttributeValueChanges.Add(change);
                largest = pe;
            }
            repo.SeedPendingExport(pe);
        }

        // The first wave's batches are held until every worker has started one, so no worker can finish its first batch and
        // start another before a slower worker reaches its first: the first calls are exactly the first wave.
        var batchesStarted = new List<List<Guid>>();
        var firstWaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IConnector> CreateRecordingConnector()
        {
            var mock = new Mock<IConnector>();
            mock.Setup(c => c.Name).Returns("Recording Test Connector");
            mock.As<IConnectorExportUsingCalls>()
                .Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
                .Returns(async (IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                {
                    lock (batchesStarted)
                    {
                        batchesStarted.Add(exports.Select(pe => pe.Id).ToList());
                        if (batchesStarted.Count == maxParallelism)
                            firstWaveStarted.TrySetResult();
                    }
                    await firstWaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
                });
            return mock;
        }

        var options = new ExportExecutionOptions { BatchSize = 2, MaxParallelism = maxParallelism, DeferredChunkSize = 2 };

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(targetSystem, CreateRecordingConnector().Object, SyncRunMode.PreviewAndSync,
            options, CancellationToken.None, progressCallback: null,
            connectorFactory: () => CreateRecordingConnector().Object,
            repositoryFactory: () => new JIM.Data.Repositories.SyncRepositoryScope(repo));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(8));
            Assert.That(batchesStarted.Take(maxParallelism).Any(batch => batch.Contains(largest!.Id)), Is.True,
                $"the largest export must start in the first wave. Batches in the order started: " +
                string.Join(" | ", batchesStarted.Select(batch => string.Join(",", batch.Select(id => id == largest!.Id ? "LARGEST" : "x")))));
        }
    }

    /// <summary>
    /// A change adding a value to each of the given text attributes, to make an export heavier than the others.
    /// </summary>
    private static IEnumerable<PendingExportAttributeValueChange> TextChanges(PendingExport pe, IEnumerable<ConnectedSystemObjectTypeAttribute> attributes) =>
        attributes.Select(attribute => new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(), PendingExportId = pe.Id, ChangeType = PendingExportAttributeChangeType.Add,
            AttributeId = attribute.Id, Attribute = attribute, StringValue = $"value {attribute.Name}",
            Status = PendingExportAttributeChangeStatus.Pending
        }).ToList();

    /// <summary>
    /// Resolves the referenced objects as the in-memory store does, except that one object's anchor exists only once its
    /// own Create has been written: an anchor the target system generates, as a database's identity column does.
    /// </summary>
    private sealed class GeneratedAnchorSyncRepository(Guid generatedAnchorMvoId, Guid generatedAnchorCsoId) : SyncRepository
    {
        private volatile bool _written;

        public const string GeneratedAnchor = "generated-anchor-of-the-referenced-group";

        public void MarkWritten() => _written = true;

        public override async Task<Dictionary<Guid, ReferenceAnchorSummary>> GetReferenceAnchorsByMetaverseObjectIdsAsync(
            IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId)
        {
            var anchors = await base.GetReferenceAnchorsByMetaverseObjectIdsAsync(metaverseObjectIds, connectedSystemId);
            if (metaverseObjectIds.Contains(generatedAnchorMvoId))
                anchors[generatedAnchorMvoId] = new ReferenceAnchorSummary(generatedAnchorCsoId, _written ? GeneratedAnchor : null, IsSecondaryExternalId: false);
            return anchors;
        }
    }

    /// <summary>
    /// #2905: largest first must not resolve fewer references within the run. An export referencing another export of the
    /// pass whose anchor the target system generates can resolve only once that export has been written. Queue order wrote
    /// it first when it was queued first, but with several workers the next chunk was resolved as soon as the last batch
    /// before it was taken, not finished, so the reference resolved only if that batch happened to finish first. The waiting
    /// export, though larger, must be resolved after the export it waits on has been written.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredPass_ExportWaitingOnAnotherForItsAnchor_ResolvesWithinTheRunAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());
        var textAttributes = targetUserType.Attributes
            .Where(a => a.Type == AttributeDataType.Text && !a.IsExternalId && !a.IsSecondaryExternalId)
            .ToList();

        var baseTime = DateTime.UtcNow.AddMinutes(-10);

        // The referenced export: a Create whose object has no anchor until it is written, itself waiting on a user whose
        // anchor is held, so it is deferred and resolves in its chunk.
        var targetMvoId = Guid.NewGuid();
        var target = CreateSeededCreateExport(targetSystem, targetUserType, baseTime, hasUnresolvedReferences: true);
        target.ConnectedSystemObject!.MetaverseObjectId = targetMvoId;

        var repo = new GeneratedAnchorSyncRepository(targetMvoId, target.ConnectedSystemObject.Id);
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: repo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var userMvoId = Guid.NewGuid();
        repo.SeedMetaverseObject(new MetaverseObject { Id = userMvoId });
        repo.SeedMetaverseObject(new MetaverseObject { Id = targetMvoId });
        repo.SeedConnectedSystemObject(new ConnectedSystemObject
        {
            Id = Guid.NewGuid(), ConnectedSystemId = targetSystem.Id, Type = targetUserType, TypeId = targetUserType.Id, MetaverseObjectId = userMvoId,
            AttributeValues = [new() { Id = Guid.NewGuid(), Attribute = objectGuidAttr, AttributeId = objectGuidAttr.Id, GuidValue = Guid.NewGuid() }]
        });
        target.AttributeValueChanges.Add(new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(), PendingExportId = target.Id, ChangeType = PendingExportAttributeChangeType.Add,
            AttributeId = managerAttr.Id, Attribute = managerAttr, UnresolvedReferenceValue = userMvoId.ToString(),
            Status = PendingExportAttributeChangeStatus.Pending
        });
        repo.SeedPendingExport(target);

        // The waiting export, queued after it and larger, so largest first alone would put it ahead.
        var waiting = CreateSeededCreateExport(targetSystem, targetUserType, baseTime.AddMilliseconds(1), hasUnresolvedReferences: true);
        waiting.AttributeValueChanges.Add(new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(), PendingExportId = waiting.Id, ChangeType = PendingExportAttributeChangeType.Add,
            AttributeId = managerAttr.Id, Attribute = managerAttr, UnresolvedReferenceValue = targetMvoId.ToString(),
            Status = PendingExportAttributeChangeStatus.Pending
        });
        foreach (var change in TextChanges(waiting, textAttributes))
            waiting.AttributeValueChanges.Add(change);
        repo.SeedPendingExport(waiting);

        var managerSent = new System.Collections.Concurrent.ConcurrentDictionary<Guid, string?>();
        Mock<IConnector> CreateConnector()
        {
            var mock = new Mock<IConnector>();
            mock.Setup(c => c.Name).Returns("Generating Test Connector");
            mock.As<IConnectorExportUsingCalls>()
                .Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
                .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                {
                    foreach (var pe in exports)
                    {
                        managerSent[pe.Id] = pe.AttributeValueChanges.SingleOrDefault(a => a.AttributeId == managerAttr.Id)?.StringValue;
                        if (pe.Id == target.Id)
                            repo.MarkWritten();
                    }
                    return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
                });
            return mock;
        }

        var options = new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2, DeferredChunkSize = 1 };

        // Act
        await jim.ExportExecution.ExecuteExportsAsync(targetSystem, CreateConnector().Object, SyncRunMode.PreviewAndSync,
            options, CancellationToken.None, progressCallback: null,
            connectorFactory: () => CreateConnector().Object,
            repositoryFactory: () => new JIM.Data.Repositories.SyncRepositoryScope(repo));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(managerSent.Keys, Is.EquivalentTo(new[] { target.Id, waiting.Id }), "both exports are written");
            Assert.That(managerSent[waiting.Id], Is.EqualTo(GeneratedAnchorSyncRepository.GeneratedAnchor),
                "the waiting export's reference resolves against the anchor its target's write generated, within the run");
        }
    }

    /// <summary>
    /// Seeds <paramref name="count"/> deferred Creates, each referring by manager to <paramref name="referencedMvoId"/>,
    /// in queue order; equal in weight, so the deferred pass keeps that order.
    /// </summary>
    private List<PendingExport> SeedDeferredExportsReferringTo(SyncRepository repo, ConnectedSystem targetSystem, ConnectedSystemObjectType type,
        ConnectedSystemObjectTypeAttribute managerAttr, Guid referencedMvoId, int count)
    {
        var baseTime = DateTime.UtcNow.AddMinutes(-10);
        var exports = new List<PendingExport>();
        for (var i = 0; i < count; i++)
        {
            var pe = CreateSeededCreateExport(targetSystem, type, baseTime.AddMilliseconds(i), hasUnresolvedReferences: true);
            pe.AttributeValueChanges.Add(new PendingExportAttributeValueChange
            {
                Id = Guid.NewGuid(), PendingExportId = pe.Id, ChangeType = PendingExportAttributeChangeType.Add,
                AttributeId = managerAttr.Id, Attribute = managerAttr, UnresolvedReferenceValue = referencedMvoId.ToString(),
                Status = PendingExportAttributeChangeStatus.Pending
            });
            repo.SeedPendingExport(pe);
            exports.Add(pe);
        }
        return exports;
    }

    /// <summary>
    /// Seeds a user already in the target system, holding its anchor; returns its Metaverse Object's id.
    /// </summary>
    private static Guid SeedAnchoredUser(SyncRepository repo, ConnectedSystem targetSystem, ConnectedSystemObjectType type, ConnectedSystemObjectTypeAttribute objectGuidAttr)
    {
        var mvoId = Guid.NewGuid();
        repo.SeedMetaverseObject(new MetaverseObject { Id = mvoId });
        repo.SeedConnectedSystemObject(new ConnectedSystemObject
        {
            Id = Guid.NewGuid(), ConnectedSystemId = targetSystem.Id, Type = type, TypeId = type.Id, MetaverseObjectId = mvoId,
            AttributeValues = [new() { Id = Guid.NewGuid(), Attribute = objectGuidAttr, AttributeId = objectGuidAttr.Id, GuidValue = Guid.NewGuid() }]
        });
        return mvoId;
    }

    private static Mock<IConnector> CreateSucceedingConnector(Func<IList<PendingExport>, Task>? onExport = null)
    {
        var mock = new Mock<IConnector>();
        mock.Setup(c => c.Name).Returns("Succeeding Test Connector");
        mock.As<IConnectorExportUsingCalls>()
            .Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .Returns(async (IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
            {
                if (onExport != null)
                    await onExport(exports);
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });
        return mock;
    }

    /// <summary>
    /// #2605: users are members of many groups, so the deferred pass's chunks name the same objects again and again
    /// (7.68 million lookups for about 790,000 objects at Scale750k40kGroups). An anchor the pass has read once, of an
    /// object no export of the pass gives an anchor, is not read again for a later chunk.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_DeferredChunksNamingTheSameObject_ReadItsAnchorOnceAsync()
    {
        // Arrange
        var repo = new AnchorRequestRecordingSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: repo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());
        var managerMvoId = SeedAnchoredUser(repo, targetSystem, targetUserType, objectGuidAttr);
        SeedDeferredExportsReferringTo(repo, targetSystem, targetUserType, managerAttr, managerMvoId, count: 3);

        var options = new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 1, DeferredChunkSize = 1 };

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(targetSystem, CreateSucceedingConnector().Object, SyncRunMode.PreviewAndSync,
            options, CancellationToken.None);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(3));
            Assert.That(repo.Requested.Count(id => id == managerMvoId), Is.EqualTo(1), "the manager's anchor is read for the first chunk only");
        }
    }

    /// <summary>
    /// #2605: a chunk prepared ahead, off the gate, that fails to prepare fails the run, exactly as a chunk failing to
    /// prepare on demand always has, and leaves no task behind whose failure nobody observed. In chunks of one, the chunk
    /// that fails is the second worker's first batch, taken while the first worker is already running.
    /// </summary>
    [TestCase(2, 3)]
    [TestCase(1, 1)]
    public async Task ExecuteExportsAsync_ParallelDeferredPass_ChunkFailsToPrepare_FailsTheRunAsync(int chunkSize, int failingExport)
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        var repo = new ChunkLoadSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: repo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);
        var managerMvoId = SeedAnchoredUser(repo, targetSystem, targetUserType, objectGuidAttr);
        var exports = SeedDeferredExportsReferringTo(repo, targetSystem, targetUserType, managerAttr, managerMvoId, count: 4);
        repo.FailLoadOf = exports[failingExport].Id;

        var unobserved = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) => Interlocked.Increment(ref unobserved);
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var options = new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2, DeferredChunkSize = chunkSize };

            // Act
            var thrown = Assert.ThrowsAsync<InvalidOperationException>(() => jim.ExportExecution.ExecuteExportsAsync(targetSystem,
                CreateSucceedingConnector().Object, SyncRunMode.PreviewAndSync, options, CancellationToken.None, progressCallback: null,
                connectorFactory: () => CreateSucceedingConnector().Object,
                repositoryFactory: () => new JIM.Data.Repositories.SyncRepositoryScope(repo)));

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(thrown!.Message, Is.EqualTo(ChunkLoadSyncRepository.FailureMessage));
                Assert.That(unobserved, Is.Zero, "every task the pass started was observed");
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    /// <summary>
    /// #2605: a run cancelled while the next chunk is being prepared ahead does not return until that preparation has
    /// finished, so nothing the pass started is still using the database after the run has stopped.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredPass_CancelledWhileAChunkIsPreparedAhead_WaitsForItAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        var repo = new ChunkLoadSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: repo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);
        var managerMvoId = SeedAnchoredUser(repo, targetSystem, targetUserType, objectGuidAttr);
        var exports = SeedDeferredExportsReferringTo(repo, targetSystem, targetUserType, managerAttr, managerMvoId, count: 4);
        repo.HoldLoadOf = exports[3].Id;

        using var cancellation = new CancellationTokenSource();
        async Task CancelOnceTheNextChunkIsBeingPrepared(IList<PendingExport> batch)
        {
            try
            {
                await repo.HeldLoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                // Never prepared ahead: cancel anyway, and the assertion below says so.
            }
            await cancellation.CancelAsync();
            _ = Task.Delay(300).ContinueWith(_ => repo.ReleaseHeldLoad.TrySetResult(), TaskScheduler.Default);
        }

        var options = new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2, DeferredChunkSize = 2 };

        // Act
        Assert.That(() => jim.ExportExecution.ExecuteExportsAsync(targetSystem, CreateSucceedingConnector(CancelOnceTheNextChunkIsBeingPrepared).Object,
                SyncRunMode.PreviewAndSync, options, cancellation.Token, progressCallback: null,
                connectorFactory: () => CreateSucceedingConnector(CancelOnceTheNextChunkIsBeingPrepared).Object,
                repositoryFactory: () => new JIM.Data.Repositories.SyncRepositoryScope(repo)),
            Throws.InstanceOf<OperationCanceledException>());

        // Assert
        Assert.That(repo.HeldLoadFinished, Is.True, "the run returned only once the chunk being prepared ahead had finished loading");
    }

    /// <summary>
    /// #2605: each worker starts on its first batch as soon as that batch is taken, not once every worker's first batch has
    /// been taken. At 500,000 objects the largest export, alone in the first chunk, was ready 16.5 seconds in but waited
    /// 14.5 seconds more while the second chunk was prepared for the second worker's first batch. Here the second chunk's
    /// load is held until the first worker has started writing the largest export.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredPass_FirstWorkerStartsWhileTheNextWorkersFirstBatchIsTakenAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());
        var textAttributes = targetUserType.Attributes
            .Where(a => a.Type == AttributeDataType.Text && !a.IsExternalId && !a.IsSecondaryExternalId)
            .ToList();

        var repo = new ChunkLoadSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: repo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);
        var managerMvoId = SeedAnchoredUser(repo, targetSystem, targetUserType, objectGuidAttr);

        // Queue order: three small exports, then the largest.
        var exports = SeedDeferredExportsReferringTo(repo, targetSystem, targetUserType, managerAttr, managerMvoId, count: 4);
        foreach (var change in TextChanges(exports[3], textAttributes))
            exports[3].AttributeValueChanges.Add(change);
        repo.HoldLoadOf = exports[0].Id;

        var largestStartedWhileTheNextChunkWasHeld = false;
        async Task OnExport(IList<PendingExport> batch)
        {
            if (batch.Any(pe => pe.Id == exports[3].Id))
            {
                // The next chunk is prepared on the thread pool, so on a busy machine the first worker can reach here before
                // that preparation has started its load. Wait for the load to begin rather than reading whether it already
                // has: the claim is that the first worker was not waiting for it to finish. Had it waited, the held load
                // would have run out its own timeout before this, and HeldLoadFinished would read true.
                try
                {
                    await repo.HeldLoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    // Never prepared ahead: the assertion below says so.
                }
                largestStartedWhileTheNextChunkWasHeld = repo.HeldLoadEntered.Task.IsCompleted && !repo.HeldLoadFinished;
                repo.ReleaseHeldLoad.TrySetResult();
            }
        }

        // A chunk per export: the largest first, then the small ones in queue order.
        var options = new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2, DeferredChunkSize = 1 };

        // Act
        var result = await jim.ExportExecution.ExecuteExportsAsync(targetSystem, CreateSucceedingConnector(OnExport).Object,
            SyncRunMode.PreviewAndSync, options, CancellationToken.None, progressCallback: null,
            connectorFactory: () => CreateSucceedingConnector(OnExport).Object,
            repositoryFactory: () => new JIM.Data.Repositories.SyncRepositoryScope(repo));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(4));
            Assert.That(largestStartedWhileTheNextChunkWasHeld, Is.True,
                "the first worker started the largest export while the second worker's first batch was still being prepared");
        }
    }

    /// <summary>
    /// #2912: a stage's second chunk is prepared alongside its first, not once the first has been prepared. At 500,000
    /// objects the first chunk took 12.8 seconds to prepare and left only two batches, so two of four workers waited 23.5
    /// seconds for the second. Here the first chunk's load is held, under the gate, until the second chunk's load has begun.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_ParallelDeferredPass_PreparesTheSecondChunkWhileTheFirstIsPreparedAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var managerAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Manager.ToString());
        var objectGuidAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.ObjectGuid.ToString());

        var repo = new ChunkLoadSyncRepository();
        var syncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), repository: repo);
        using var jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: syncRepo);
        var managerMvoId = SeedAnchoredUser(repo, targetSystem, targetUserType, objectGuidAttr);

        // Equal weights, so the plan keeps queue order: chunks [0, 1] and [2, 3], one stage.
        var exports = SeedDeferredExportsReferringTo(repo, targetSystem, targetUserType, managerAttr, managerMvoId, count: 4);
        repo.HoldLoadOf = exports[0].Id;
        repo.WatchLoadOf = exports[2].Id;

        var options = new ExportExecutionOptions { BatchSize = 1, MaxParallelism = 2, DeferredChunkSize = 2 };

        // Act
        var run = jim.ExportExecution.ExecuteExportsAsync(targetSystem, CreateSucceedingConnector().Object,
            SyncRunMode.PreviewAndSync, options, CancellationToken.None, progressCallback: null,
            connectorFactory: () => CreateSucceedingConnector().Object,
            repositoryFactory: () => new JIM.Data.Repositories.SyncRepositoryScope(repo));

        await repo.HeldLoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await repo.WatchedLoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            // Not prepared alongside: the assertion below says so.
        }
        var secondChunkStartedWhileTheFirstWasHeld = repo.WatchedLoadEntered.Task.IsCompleted && !repo.HeldLoadFinished;
        repo.ReleaseHeldLoad.TrySetResult();
        var result = await run;

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondChunkStartedWhileTheFirstWasHeld, Is.True, "the second chunk's preparation began while the first chunk was being prepared");
            Assert.That(result.SuccessCount, Is.EqualTo(4));
            Assert.That(result.FailedCount, Is.Zero);
        }
    }

    /// <summary>
    /// Records every Metaverse Object id whose reference anchor is asked for.
    /// </summary>
    private sealed class AnchorRequestRecordingSyncRepository : SyncRepository
    {
        public System.Collections.Concurrent.ConcurrentQueue<Guid> Requested { get; } = new();

        public override Task<Dictionary<Guid, ReferenceAnchorSummary>> GetReferenceAnchorsByMetaverseObjectIdsAsync(
            IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId)
        {
            foreach (var id in metaverseObjectIds)
                Requested.Enqueue(id);
            return base.GetReferenceAnchorsByMetaverseObjectIdsAsync(metaverseObjectIds, connectedSystemId);
        }
    }

    /// <summary>
    /// Fails, or holds until released, the first load of Pending Exports that includes a given one: a deferred chunk's
    /// preparation, which loads the chunk before any batch of it is loaded.
    /// </summary>
    private sealed class ChunkLoadSyncRepository : SyncRepository
    {
        public const string FailureMessage = "Simulated failure loading a deferred chunk";

        public Guid? FailLoadOf { get; set; }

        public Guid? HoldLoadOf { get; set; }

        public TaskCompletionSource HeldLoadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseHeldLoad { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool HeldLoadFinished;

        public Guid? WatchLoadOf { get; set; }

        public TaskCompletionSource WatchedLoadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<List<PendingExport>> GetPendingExportsByIdsAsync(IReadOnlyCollection<Guid> pendingExportIds)
        {
            if (WatchLoadOf is { } watchFor && pendingExportIds.Contains(watchFor))
                WatchedLoadEntered.TrySetResult();

            if (FailLoadOf is { } failOn && pendingExportIds.Contains(failOn))
                throw new InvalidOperationException(FailureMessage);

            if (HoldLoadOf is { } holdOn && pendingExportIds.Contains(holdOn) && HeldLoadEntered.TrySetResult())
            {
                try
                {
                    await ReleaseHeldLoad.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (TimeoutException)
                {
                    // Never released: carry on, and the test's assertions say so.
                }
                var loaded = await base.GetPendingExportsByIdsAsync(pendingExportIds);
                HeldLoadFinished = true;
                return loaded;
            }

            return await base.GetPendingExportsByIdsAsync(pendingExportIds);
        }
    }

    /// <summary>
    /// Guard for keyset tie-handling (issue #985): exports sharing a single CreatedAt instant
    /// must all be collected exactly once when paging splits the tie across batches.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_IdenticalCreatedAt_AllExportedExactlyOnceAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var sharedCreatedAt = DateTime.UtcNow.AddMinutes(-5);
        var seededIds = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var pe = CreateSeededCreateExport(targetSystem, targetUserType, sharedCreatedAt,
                hasUnresolvedReferences: false);
            SyncRepo.SeedPendingExport(pe);
            seededIds.Add(pe.Id);
        }

        var exportedIds = new List<Guid>();
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
            {
                lock (exportedIds)
                {
                    exportedIds.AddRange(exports.Select(pe => pe.Id));
                }
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });

        var options = new ExportExecutionOptions { BatchSize = 2 };

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            options,
            CancellationToken.None);

        // Assert: all five exported, no duplicates, no skips.
        Assert.That(result.SuccessCount, Is.EqualTo(5));
        Assert.That(exportedIds, Is.EquivalentTo(seededIds));
    }

    #endregion

    #region Connector sub-phase progress

    /// <summary>
    /// Issue #637: a file-based connector's internal phases (load, merge, write) are opaque to JIM,
    /// so at scale the Activity message sat on "0 of N" for the whole connector call. The server must
    /// hand the connector a callback and surface whatever it narrates as Executing-phase progress,
    /// keeping the counts it owns.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_FileConnectorReportsSubPhase_SurfacesItAsExecutingProgressAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var pendingExport = CreateSeededCreateExport(targetSystem, targetUserType, DateTime.UtcNow, hasUnresolvedReferences: false);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        var mockFileConnector = mockConnector.As<IConnectorExportUsingFiles>();
        mockConnector.Setup(c => c.Name).Returns("Test File Connector");
        mockFileConnector.Setup(c => c.ExportAsync(
                It.IsAny<IList<ConnectedSystemSettingValue>>(),
                It.IsAny<IList<PendingExport>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IConnectorProgress>()))
            .Returns(async (IList<ConnectedSystemSettingValue> _, IList<PendingExport> exports, CancellationToken _, IConnectorProgress progress) =>
            {
                await progress.EnterPhaseAsync("write", "Writing 1 rows to output file...");
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });

        var progressReports = new List<ExportProgressInfo>();

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            null,
            CancellationToken.None,
            info =>
            {
                progressReports.Add(new ExportProgressInfo
                {
                    Phase = info.Phase,
                    Message = info.Message,
                    TotalExports = info.TotalExports,
                    ProcessedExports = info.ProcessedExports,
                    ConnectorPhaseKey = info.ConnectorPhaseKey
                });
                return Task.CompletedTask;
            });

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(1));
        var subPhaseReport = progressReports.SingleOrDefault(p => p.Message == "Writing 1 rows to output file...");
        Assert.That(subPhaseReport, Is.Not.Null, "The connector's sub-phase message should reach the caller's progress callback");
        Assert.That(subPhaseReport!.ConnectorPhaseKey, Is.EqualTo("write"),
            "A Connector entering one of its declared phases must carry the key, so the worker can advance the step (#454)");
        Assert.That(subPhaseReport!.Phase, Is.EqualTo(ExportPhase.Executing),
            "Sub-phase detail rides in the message; the orchestration-level phase stays JIM's");
        Assert.That(subPhaseReport.TotalExports, Is.EqualTo(result.TotalPendingExports),
            "The server owns the counts, not the connector");
    }

    /// <summary>
    /// The same contract on the calls path, where per-batch progress already exists: a connector's
    /// pre-flight narration must reach the caller without disturbing the counts.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_CallConnectorReportsSubPhase_SurfacesItAsExecutingProgressAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var pendingExport = CreateSeededCreateExport(targetSystem, targetUserType, DateTime.UtcNow, hasUnresolvedReferences: false);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(
                It.IsAny<IList<PendingExport>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IConnectorProgress>()))
            .Returns(async (IList<PendingExport> exports, CancellationToken _, IConnectorProgress progress) =>
            {
                await progress.ReportAsync("Creating parent containers...");
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });

        var progressReports = new List<ExportProgressInfo>();

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync,
            new ExportExecutionOptions { BatchSize = 100, MaxParallelism = 1 },
            CancellationToken.None,
            info =>
            {
                progressReports.Add(new ExportProgressInfo
                {
                    Phase = info.Phase,
                    Message = info.Message,
                    TotalExports = info.TotalExports,
                    ProcessedExports = info.ProcessedExports,
                    ConnectorPhaseKey = info.ConnectorPhaseKey
                });
                return Task.CompletedTask;
            });

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(1));
        var subPhaseReport = progressReports.SingleOrDefault(p => p.Message == "Creating parent containers...");
        Assert.That(subPhaseReport, Is.Not.Null, "The connector's sub-phase message should reach the caller's progress callback");
        Assert.That(subPhaseReport!.Phase, Is.EqualTo(ExportPhase.Executing));
        Assert.That(subPhaseReport.TotalExports, Is.EqualTo(result.TotalPendingExports));
    }

    /// <summary>
    /// A Connector never has to check whether anybody is listening: it is always handed a reporter,
    /// even when the caller wants no progress, and narrating into that reporter is a no-op rather
    /// than a crash.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_WithoutProgressCallback_StillHandsTheConnectorAReporterAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var pendingExport = CreateSeededCreateExport(targetSystem, targetUserType, DateTime.UtcNow, hasUnresolvedReferences: false);
        SyncRepo.SeedPendingExport(pendingExport);

        IConnectorProgress? receivedProgress = null;
        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(
                It.IsAny<IList<PendingExport>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IConnectorProgress>()))
            .Returns(async (IList<PendingExport> exports, CancellationToken _, IConnectorProgress progress) =>
            {
                receivedProgress = progress;
                await progress.EnterPhaseAsync("write", "Writing 1 rows to output file...");
                await progress.ReportAsync("Merging 1 changes into file...");
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        Assert.That(result.SuccessCount, Is.EqualTo(1), "Narrating into a reporter nobody is listening to must not disturb the export");
        Assert.That(receivedProgress, Is.Not.Null, "Connectors are always handed a reporter, so they never have to null-check it");
    }

    #endregion

    #region Unconfirmed Provisioning Delete Tests

    /// <summary>
    /// A Connected System Object is created PendingProvisioning alongside a Create Pending Export. If
    /// the Create is exported but the Metaverse Object is withdrawn before any confirming import, JIM
    /// stages a Delete Pending Export for the still-PendingProvisioning CSO. Once that Delete exports
    /// successfully, the CSO must be removed immediately: import deletion detection deliberately
    /// excludes PendingProvisioning CSOs, so nothing would otherwise ever obsolete or delete it.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_SuccessfulDeleteOfUnconfirmedProvisioningCso_RemovesCsoAndPendingExportAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Delete,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult> { ConnectedSystemExportResult.Succeeded() });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(1));
            Assert.That(result.FailedCount, Is.EqualTo(0));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.False,
                "A successful Delete of a PendingProvisioning CSO must remove the CSO immediately: it can never be obsoleted by an import otherwise");
            Assert.That(SyncRepo.PendingExports.ContainsKey(pendingExport.Id), Is.False,
                "The Pending Export must be removed alongside the CSO rather than left Exported");
        }

        var item = result.ProcessedExportItems.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Succeeded, Is.True);
            Assert.That(item.ConnectedSystemObjectRemoved, Is.True,
                "The processed item must flag the removal so RPEI persistence does not FK to a deleted row");
        }
    }

    /// <summary>
    /// Pins today's ordinary behaviour: a successful Delete of a Normal-status CSO (the common case,
    /// e.g. an object leaving scope after it was fully provisioned and confirmed) is left Exported for
    /// the confirming import to obsolete, exactly as before this change.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_SuccessfulDeleteOfNormalCso_LeavesCsoAndMarksExportExportedAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = ConnectedSystemObjectStatus.Normal,
            JoinType = ConnectedSystemObjectJoinType.Joined,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Delete,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult> { ConnectedSystemExportResult.Succeeded() });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(1));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.True,
                "A Normal CSO's existing lifecycle (import marks Obsolete, sync deletes) is unaffected by this change");
            Assert.That(SyncRepo.PendingExports.TryGetValue(pendingExport.Id, out var storedExport), Is.True,
                "The Pending Export is untouched by removal logic for a Normal CSO");
            Assert.That(storedExport!.Status, Is.EqualTo(PendingExportStatus.Exported));
        }

        var item = result.ProcessedExportItems.Single();
        Assert.That(item.ConnectedSystemObjectRemoved, Is.False);
    }

    /// <summary>
    /// A failed Delete against a PendingProvisioning CSO must never reach the removal path: the CSO
    /// and its Pending Export are kept exactly as the ordinary retry/backoff path leaves them.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_FailedDeleteOfUnconfirmedProvisioningCso_KeepsCsoAndPendingExportAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Delete,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        var mockExportConnector = mockConnector.As<IConnectorExportUsingCalls>();
        mockConnector.Setup(c => c.Name).Returns("Test Failing Connector");
        mockExportConnector.Setup(c => c.ExportAsync(It.IsAny<IList<PendingExport>>(), It.IsAny<CancellationToken>(), It.IsAny<IConnectorProgress>()))
            .ReturnsAsync(new List<ConnectedSystemExportResult> { ConnectedSystemExportResult.Failed("Connection to target system failed") });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.FailedCount, Is.EqualTo(1));
            Assert.That(result.SuccessCount, Is.EqualTo(0));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.True,
                "A failed Delete export must never remove the CSO");
            Assert.That(SyncRepo.PendingExports.ContainsKey(pendingExport.Id), Is.True,
                "A failed Delete export must never remove the Pending Export");
            Assert.That(cso.Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning));
        }
    }

    /// <summary>
    /// File-connector path, auto-confirm enabled: a successful Delete of a PendingProvisioning CSO
    /// removes the CSO, not merely the Pending Export that auto-confirm would otherwise delete alone.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_FileConnectorAutoConfirm_DeleteOfUnconfirmedProvisioningCso_RemovesCsoAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Delete,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var mockConnector = new Mock<IConnector>();
        var mockFileConnector = mockConnector.As<IConnectorExportUsingFiles>();
        var mockCapabilities = mockConnector.As<IConnectorCapabilities>();
        mockConnector.Setup(c => c.Name).Returns("Test Auto-Confirm File Connector");
        mockCapabilities.Setup(c => c.SupportsAutoConfirmExport).Returns(true);
        mockFileConnector.Setup(c => c.ExportAsync(
                It.IsAny<IList<ConnectedSystemSettingValue>>(),
                It.IsAny<IList<PendingExport>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<ConnectedSystemSettingValue> _, IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(1));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.False,
                "Auto-confirm must not stop at deleting the Pending Export; the unconfirmed-provisioning CSO must go too");
            Assert.That(SyncRepo.PendingExports.ContainsKey(pendingExport.Id), Is.False);
        }
    }

    /// <summary>
    /// File-connector path, auto-confirm NOT enabled: a successful Delete of a PendingProvisioning CSO
    /// still removes the CSO and its Pending Export, rather than leaving the export Exported to await
    /// a confirming import that (per the whole point of this rule) will never come.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_FileConnectorWithoutAutoConfirm_DeleteOfUnconfirmedProvisioningCso_RemovesCsoAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Delete,
            CreatedAt = DateTime.UtcNow,
            AttributeValueChanges = new()
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // No IConnectorCapabilities implemented, so autoConfirm defaults false.
        var mockConnector = new Mock<IConnector>();
        var mockFileConnector = mockConnector.As<IConnectorExportUsingFiles>();
        mockConnector.Setup(c => c.Name).Returns("Test Non-Auto-Confirm File Connector");
        mockFileConnector.Setup(c => c.ExportAsync(
                It.IsAny<IList<ConnectedSystemSettingValue>>(),
                It.IsAny<IList<PendingExport>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<ConnectedSystemSettingValue> _, IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
                exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList());

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SuccessCount, Is.EqualTo(1));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.False,
                "Without auto-confirm the export would ordinarily be left Exported; an unconfirmed-provisioning Delete must remove the CSO instead");
            Assert.That(SyncRepo.PendingExports.ContainsKey(pendingExport.Id), Is.False);
        }
    }

    /// <summary>
    /// File-connector path (#2182): an export carrying two changes for one single-valued attribute contradicts itself,
    /// and the File Connector applies changes in turn, so an add followed by a removal would leave the column empty.
    /// It is refused against its own object before the file is written, as on the call-based path, and the rest of
    /// the batch is still sent.
    /// </summary>
    [Test]
    public async Task ExecuteExportsAsync_FileConnector_AnExportCarryingTwoChangesForOneSingleValuedAttributeIsRefusedAndNeverSentAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        Assert.That(displayNameAttr.AttributePlurality, Is.EqualTo(AttributePlurality.SingleValued));

        PendingExport UpdateOf(params (PendingExportAttributeChangeType ChangeType, string Value)[] changes)
        {
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                Type = targetUserType,
                TypeId = targetUserType.Id,
                Status = ConnectedSystemObjectStatus.Normal,
                AttributeValues = new()
            };
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedConnectedSystemObject(cso);

            var pendingExport = new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                ConnectedSystem = targetSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                Status = PendingExportStatus.Pending,
                ChangeType = PendingExportChangeType.Update,
                CreatedAt = DateTime.UtcNow,
                AttributeValueChanges = [.. changes.Select(change => new PendingExportAttributeValueChange
                {
                    Id = Guid.NewGuid(),
                    ChangeType = change.ChangeType,
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = change.Value
                })]
            };
            PendingExportsData.Add(pendingExport);
            SyncRepo.SeedPendingExport(pendingExport);
            return pendingExport;
        }

        var contradictory = UpdateOf((PendingExportAttributeChangeType.Add, "Ada Lovelace"), (PendingExportAttributeChangeType.Remove, "Ada"));
        var sound = UpdateOf((PendingExportAttributeChangeType.Update, "Grace Hopper"));

        var sent = new List<PendingExport>();
        var mockConnector = new Mock<IConnector>();
        var mockFileConnector = mockConnector.As<IConnectorExportUsingFiles>();
        mockConnector.Setup(c => c.Name).Returns("Test File Connector");
        mockFileConnector.Setup(c => c.ExportAsync(
                It.IsAny<IList<ConnectedSystemSettingValue>>(),
                It.IsAny<IList<PendingExport>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IConnectorProgress>()))
            .ReturnsAsync((IList<ConnectedSystemSettingValue> _, IList<PendingExport> exports, CancellationToken _, IConnectorProgress _) =>
            {
                sent.AddRange(exports);
                return exports.Select(_ => ConnectedSystemExportResult.Succeeded()).ToList();
            });

        // Act
        var result = await Jim.ExportExecution.ExecuteExportsAsync(
            targetSystem,
            mockConnector.Object,
            SyncRunMode.PreviewAndSync);

        // Assert
        var refusedItem = result.ProcessedExportItems.SingleOrDefault(item => !item.Succeeded);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent.Select(export => export.Id), Is.EqualTo(new[] { sound.Id }),
                "only the export that does not contradict itself reaches the Connector");
            Assert.That(result.SuccessCount, Is.EqualTo(1));
            Assert.That(result.FailedCount, Is.EqualTo(1));
            Assert.That(result.SingleValuedContradictionRefusedCount, Is.EqualTo(1));
            Assert.That(refusedItem?.ConnectedSystemObject?.Id, Is.EqualTo(contradictory.ConnectedSystemObjectId));
            Assert.That(refusedItem?.ErrorMessage, Does.Contain($"'{displayNameAttr.Name}'"));
        }
    }

    #endregion
}
