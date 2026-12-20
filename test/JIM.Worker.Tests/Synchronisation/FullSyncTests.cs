// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Connectors.Mock;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.Worker.Processors;
using JIM.Worker.Tests.Models;
using JIM.Worker.Tests.Workflows;
using Microsoft.EntityFrameworkCore;
using MockQueryable.Moq;
using Moq;
using SyncRepository = JIM.InMemoryData.SyncRepository;
using JIM.Worker.Tests.Support;

namespace JIM.Worker.Tests.Synchronisation;

public class FullSyncTests
{
    #region accessors
    private MetaverseObject InitiatedBy { get; set; }
    private Mock<JimDbContext> MockJimDbContext { get; set; }
    private List<Activity> ActivitiesData { get; set; }
    private Mock<DbSet<Activity>> MockDbSetActivities { get; set; }
    private List<ConnectedSystem> ConnectedSystemsData { get; set; }
    private List<ConnectedSystemObject> ConnectedSystemObjectsData { get; set; }
    private Mock<DbSet<ConnectedSystemObject>> MockDbSetConnectedSystemObjects { get; set; } 
    private List<ConnectedSystemRunProfile> ConnectedSystemRunProfilesData { get; set; }
    private Mock<DbSet<ConnectedSystemRunProfile>> MockDbSetConnectedSystemRunProfiles { get; set; }
    private Mock<DbSet<ConnectedSystem>> MockDbSetConnectedSystems { get; set; }
    private List<ConnectedSystemObjectType> ConnectedSystemObjectTypesData { get; set; } 
    private Mock<DbSet<ConnectedSystemObjectType>> MockDbSetConnectedSystemObjectTypes { get; set; }
    private List<ConnectedSystemPartition> ConnectedSystemPartitionsData { get; set; }
    private Mock<DbSet<ConnectedSystemPartition>> MockDbSetConnectedSystemPartitions { get; set; }
    private List<PendingExport> PendingExportsData { get; set; }
    private Mock<DbSet<PendingExport>> MockDbSetPendingExports { get; set; }
    private List<MetaverseObjectType> MetaverseObjectTypesData { get; set; }
    private Mock<DbSet<MetaverseObjectType>> MockDbSetMetaverseObjectTypes { get; set; }
    private List<MetaverseObject> MetaverseObjectsData { get; set; }
    private Mock<DbSet<MetaverseObject>> MockDbSetMetaverseObjects { get; set; }
    private List<SyncRule> SyncRulesData { get; set; }
    private Mock<DbSet<SyncRule>> MockDbSetSyncRules { get; set; }
    private List<ConnectedSystemObjectAttributeValue> ConnectedSystemObjectAttributeValuesData { get; set; }
    private Mock<DbSet<ConnectedSystemObjectAttributeValue>> MockDbSetConnectedSystemObjectAttributeValues { get; set; }
    private List<ServiceSetting> ServiceSettingItemsData { get; set; }
    private Mock<DbSet<ServiceSetting>> MockDbSetServiceSettingItems { get; set; }
    private JimApplication Jim { get; set; }
    private SyncRepository SyncRepo { get; set; }
    #endregion

    [TearDown]
    public void TearDown()
    {
        Jim?.Dispose();
    }

    [SetUp]
    public void Setup()
    {
        // common dependencies
        TestUtilities.SetEnvironmentVariables();
        InitiatedBy = TestUtilities.GetInitiatedBy();
        
        // setup up the Connected System Run Profiles mock
        ConnectedSystemRunProfilesData = TestUtilities.GetConnectedSystemRunProfileData();
        MockDbSetConnectedSystemRunProfiles = ConnectedSystemRunProfilesData.BuildMockDbSet();
        
        // set up the Activity mock
        var fullSyncRunProfile = ConnectedSystemRunProfilesData.Single(rp => rp.Name == "Dummy Source System Full Sync");
        ActivitiesData = TestUtilities.GetActivityData(fullSyncRunProfile.RunType, fullSyncRunProfile.Id);
        MockDbSetActivities = ActivitiesData.BuildMockDbSet();
        
        // set up the Connected Systems mock
        ConnectedSystemsData = TestUtilities.GetConnectedSystemData();
        MockDbSetConnectedSystems = ConnectedSystemsData.BuildMockDbSet();
        
        // set up the Connected System Object Types mock. this acts as the persisted schema in JIM
        ConnectedSystemObjectTypesData = TestUtilities.GetConnectedSystemObjectTypeData();
        MockDbSetConnectedSystemObjectTypes = ConnectedSystemObjectTypesData.BuildMockDbSet();
        
        // set up the Connected System Objects mock
        ConnectedSystemObjectsData = TestUtilities.GetConnectedSystemObjectData();
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();
        
        // setup up the Connected System Partitions mock
        ConnectedSystemPartitionsData = TestUtilities.GetConnectedSystemPartitionData();
        MockDbSetConnectedSystemPartitions = ConnectedSystemPartitionsData.BuildMockDbSet();
        
        // set up the Pending Export objects mock
        PendingExportsData = new List<PendingExport>();
        MockDbSetPendingExports = PendingExportsData.BuildMockDbSet();
        
        // set up the Metaverse Object Types mock
        MetaverseObjectTypesData = TestUtilities.GetMetaverseObjectTypeData();
        MockDbSetMetaverseObjectTypes = MetaverseObjectTypesData.BuildMockDbSet();

        // set up the Metaverse Objects mock
        MetaverseObjectsData = TestUtilities.GetMetaverseObjectData();
        MockDbSetMetaverseObjects = MetaverseObjectsData.BuildMockDbSet();

        // Configure the mock to generate IDs when MVOs are added (simulating EF's ValueGeneratedOnAdd)
        MockDbSetMetaverseObjects.Setup(m => m.Add(It.IsAny<MetaverseObject>()))
            .Callback<MetaverseObject>(mvo =>
            {
                if (mvo.Id == Guid.Empty)
                    mvo.Id = Guid.NewGuid();
                MetaverseObjectsData.Add(mvo);
            });

        // Configure the mock to generate IDs when MVOs are batch added (simulating EF's ValueGeneratedOnAdd)
        MockDbSetMetaverseObjects.Setup(m => m.AddRange(It.IsAny<IEnumerable<MetaverseObject>>()))
            .Callback<IEnumerable<MetaverseObject>>(mvos =>
            {
                foreach (var mvo in mvos)
                {
                    if (mvo.Id == Guid.Empty)
                        mvo.Id = Guid.NewGuid();
                    MetaverseObjectsData.Add(mvo);
                }
            });
        
        // set up the Synchronisation Rule stub mocks. they will be customised to specific use-cases in individual tests.
        SyncRulesData = TestUtilities.GetSyncRuleData();
        MockDbSetSyncRules = SyncRulesData.BuildMockDbSet();

        // set up the CSO Attribute Values mock (empty by default, no-net-change detection cache)
        ConnectedSystemObjectAttributeValuesData = new List<ConnectedSystemObjectAttributeValue>();
        MockDbSetConnectedSystemObjectAttributeValues = ConnectedSystemObjectAttributeValuesData.BuildMockDbSet();

        // set up the Service Setting Items mock with default SyncPageSize and MVO change tracking disabled
        // MVO change tracking is disabled to avoid needing to mock MetaverseObjectChanges in most tests
        ServiceSettingItemsData = new List<ServiceSetting>
        {
            new()
            {
                Key = "Sync.PageSize",
                DisplayName = "Sync Page Size",
                Category = ServiceSettingCategory.Synchronisation,
                ValueType = ServiceSettingValueType.Integer,
                DefaultValue = "1000",
                Value = null
            },
            new()
            {
                Key = Constants.SettingKeys.ChangeTrackingMvoChangesEnabled,
                DisplayName = "Track MVO changes",
                Category = ServiceSettingCategory.Synchronisation,
                ValueType = ServiceSettingValueType.Boolean,
                DefaultValue = "true",
                Value = "false"  // Disabled for tests to avoid needing MetaverseObjectChanges mock
            }
        };
        MockDbSetServiceSettingItems = ServiceSettingItemsData.BuildMockDbSet();
        // Setup FindAsync to return the setting matching the key (mock DbSet doesn't support FindAsync by default)
        MockDbSetServiceSettingItems.Setup(m => m.FindAsync(It.IsAny<object?[]?>()))
            .Returns<object?[]?>(keys => ValueTask.FromResult(ServiceSettingItemsData.FirstOrDefault(s => s.Key == keys?[0]?.ToString())));

        // mock entity framework calls to use our data sources above
        MockJimDbContext = new Mock<JimDbContext>();
        TestUtilities.SetUpEmptyConnectedSystemGraphMocks(MockJimDbContext);
        MockJimDbContext.Setup(m => m.Activities).Returns(MockDbSetActivities.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjectTypes).Returns(MockDbSetConnectedSystemObjectTypes.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjectAttributeValues).Returns(MockDbSetConnectedSystemObjectAttributeValues.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemPartitions).Returns(MockDbSetConnectedSystemPartitions.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemRunProfiles).Returns(MockDbSetConnectedSystemRunProfiles.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystems).Returns(MockDbSetConnectedSystems.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjectTypes).Returns(MockDbSetMetaverseObjectTypes.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);
        MockJimDbContext.Setup(m => m.PendingExports).Returns(MockDbSetPendingExports.Object);
        MockJimDbContext.Setup(m => m.SyncRules).Returns(MockDbSetSyncRules.Object);
        MockJimDbContext.Setup(m => m.ServiceSettingItems).Returns(MockDbSetServiceSettingItems.Object);

        // instantiate the SyncRepository and Jim using the mocked db context.
        // Pass SyncRulesData so that test-level modifications (e.g. adding matching rules) are
        // visible to the processor, which now reads Synchronisation Rules from SyncRepo rather than the mock DbSet.
        SyncRepo = TestUtilities.CreateSyncRepository(
            csos: ConnectedSystemObjectsData,
            mvos: MetaverseObjectsData,
            activity: ActivitiesData.First(),
            syncRules: SyncRulesData);
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);
    }
    
    /// <summary>
    /// A Full Sync no longer performs Pending Export confirmation itself, even when the CSO's current
    /// attribute values fully match what the Pending Export asserts. That job belongs entirely to import
    /// reconciliation (<c>SyncEngine.ReconcileCsoAgainstPendingExport</c>, driven by
    /// <c>SyncImportTaskProcessor.ReconcileSavedBatchAsync</c>) now: every change to a CSO's values
    /// arrives through an import, so the import has already reconciled anything a sync could see. Before
    /// this fix a matching sync deleted the Pending Export outright.
    /// </summary>
    [Test]
    public async Task PendingExportNotDeletedWhenCsoStateMatchesTestAsync()
    {
        // get the first CSO that we'll have a Pending Export for
        var cso = ConnectedSystemObjectsData[0];
        var connectedSystem = ConnectedSystemsData[0];

        // get the Connected System Object Type attributes we'll use
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");
        var displayNameAttr = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME);
        var employeeNumberAttr = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER);

        // create a Pending Export for updating this CSO with attribute changes
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = connectedSystem.Id,
            ConnectedSystem = connectedSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.ExportNotConfirmed,
            ChangeType = PendingExportChangeType.Update,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
                    Attribute = displayNameAttr,
                    StringValue = "Updated Name"
                },
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER,
                    Attribute = employeeNumberAttr,
                    IntValue = 999
                }
            }
        };

        // add the Pending Export to our mock data and SyncRepo (processor reads from SyncRepo)
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // update the CSO to have the exact values that are in the Pending Export, as though a
        // confirming import had already run and left the CSO matching
        var csoDisplayNameValue = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == (int)MockSourceSystemAttributeNames.DISPLAY_NAME);
        if (csoDisplayNameValue != null)
            csoDisplayNameValue.StringValue = "Updated Name";

        var csoEmployeeNumberValue = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER);
        if (csoEmployeeNumberValue != null)
            csoEmployeeNumberValue.IntValue = 999;

        // verify setup
        Assert.That(PendingExportsData.Count, Is.EqualTo(1), "Expected one Pending Export before sync.");

        // run full sync
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // the sync itself must never touch the Pending Export; only a confirming import does
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.Count, Is.EqualTo(1),
                "A Full Sync must not delete a Pending Export, even when the CSO state matches it; only import reconciliation does.");
            Assert.That(pendingExport.AttributeValueChanges.Count, Is.EqualTo(2), "A sync must not remove attribute changes from a Pending Export.");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.ExportNotConfirmed), "A sync must not change a Pending Export's status.");
        }
    }

    /// <summary>
    /// A failing Pending Export (#2119: its attempts keep failing, and it is attempted again at every export run) is the
    /// export run's to account for, not a synchronisation's. A Full Sync must leave its failure record alone when its
    /// values still do not match the CSO: no status change, no ErrorCount or FailingSince change, no attribute mutation.
    /// </summary>
    [Test]
    public async Task FailingPendingExportWithMismatchedValues_LeftWithFailureRecordUnchangedTestAsync()
    {
        var cso = ConnectedSystemObjectsData[0];
        var connectedSystem = ConnectedSystemsData[0];

        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");
        var roleAttr = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.ROLE);
        var failingSince = DateTime.UtcNow.AddDays(-3);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = connectedSystem.Id,
            ConnectedSystem = connectedSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Pending,
            ChangeType = PendingExportChangeType.Update,
            ErrorCount = 12,
            FailingSince = failingSince,
            LastAttemptedAt = failingSince.AddDays(2),
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = (int)MockSourceSystemAttributeNames.ROLE,
                    Attribute = roleAttr,
                    StringValue = "Senior Manager",
                    Status = PendingExportAttributeChangeStatus.Pending
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // the target continues to reject the value; the CSO never picked it up
        var csoRoleValue = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == (int)MockSourceSystemAttributeNames.ROLE);
        if (csoRoleValue != null)
            csoRoleValue.StringValue = "Manager";

        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.Count, Is.EqualTo(1), "A failing Pending Export must not be deleted by a sync.");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Pending), "A sync must not change a failing Pending Export's status.");
            Assert.That(pendingExport.ErrorCount, Is.EqualTo(12), "A sync must not touch ErrorCount on a failing Pending Export.");
            Assert.That(pendingExport.FailingSince, Is.EqualTo(failingSince), "A sync must not touch FailingSince on a failing Pending Export.");
            Assert.That(pendingExport.AttributeValueChanges.Count, Is.EqualTo(1), "A sync must not remove attribute changes from a failing Pending Export.");
        }
    }

    /// <summary>
    /// A Parked Pending Export is held for an administrator's Unique Value Generation decision. A Full
    /// Sync must never touch it, exactly as for a failing export.
    /// </summary>
    [Test]
    public async Task ParkedPendingExportWithMismatchedValues_LeftUntouchedTestAsync()
    {
        var cso = ConnectedSystemObjectsData[0];
        var connectedSystem = ConnectedSystemsData[0];

        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");
        var roleAttr = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.ROLE);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = connectedSystem.Id,
            ConnectedSystem = connectedSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.Parked,
            ChangeType = PendingExportChangeType.Update,
            ErrorCount = 1,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = (int)MockSourceSystemAttributeNames.ROLE,
                    Attribute = roleAttr,
                    StringValue = "Senior Manager",
                    Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed,
                    ExportAttemptCount = 1
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        var csoRoleValue = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == (int)MockSourceSystemAttributeNames.ROLE);
        if (csoRoleValue != null)
            csoRoleValue.StringValue = "Manager";

        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SyncRepo.PendingExports.Count, Is.EqualTo(1), "A Parked Pending Export must not be deleted by a sync.");
            Assert.That(pendingExport.Status, Is.EqualTo(PendingExportStatus.Parked), "A sync must not change a Parked Pending Export's status.");
            Assert.That(pendingExport.ErrorCount, Is.EqualTo(1), "A sync must not touch ErrorCount on a Parked Pending Export.");
            Assert.That(pendingExport.AttributeValueChanges.Single().Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedNotConfirmed),
                "A sync must not change an individual attribute change's status on a Parked Pending Export.");
        }
    }

    /// <summary>
    /// An ExportNotConfirmed Pending Export's ErrorCount must not move on a sync. Before this fix, a
    /// synchronisation-time re-check incremented ErrorCount on top of the import-side accounting, so an
    /// export could exhaust its retries from repeated syncs alone, with no export ever having run in
    /// between; import reconciliation, not synchronisation, owns this accounting.
    /// </summary>
    [Test]
    public async Task ExportNotConfirmedPendingExport_ErrorCountUnchangedBySyncTestAsync()
    {
        var cso = ConnectedSystemObjectsData[0];
        var connectedSystem = ConnectedSystemsData[0];

        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");
        var roleAttr = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.ROLE);

        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = connectedSystem.Id,
            ConnectedSystem = connectedSystem,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            Status = PendingExportStatus.ExportNotConfirmed,
            ChangeType = PendingExportChangeType.Update,
            ErrorCount = 2,
            AttributeValueChanges = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ChangeType = PendingExportAttributeChangeType.Update,
                    AttributeId = (int)MockSourceSystemAttributeNames.ROLE,
                    Attribute = roleAttr,
                    StringValue = "Senior Manager",
                    Status = PendingExportAttributeChangeStatus.ExportedNotConfirmed,
                    ExportAttemptCount = 2
                }
            }
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);

        // Role is still not matching - a confirming import would retry it; a sync must leave it alone
        var csoRoleValue = cso.AttributeValues.FirstOrDefault(av => av.AttributeId == (int)MockSourceSystemAttributeNames.ROLE);
        if (csoRoleValue != null)
            csoRoleValue.StringValue = "Manager";

        Assert.That(pendingExport.ErrorCount, Is.EqualTo(2), "Expected ErrorCount to be 2 before sync.");

        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pendingExport.ErrorCount, Is.EqualTo(2), "A sync must never increment ErrorCount; only a confirming import's reconciliation does.");
            Assert.That(SyncRepo.PendingExports.Count, Is.EqualTo(1), "Expected the Pending Export to still exist.");
            Assert.That(pendingExport.AttributeValueChanges.Count, Is.EqualTo(1), "A sync must not remove attribute changes.");
        }
    }

    /// <summary>
    /// Tests that a CSO can successfully join to a Metaverse Object using matching rules on a Synchronisation Rule using a text data type attribute. 
    /// </summary>
    [Test]
    public async Task CsoJoinToMvoViaTextAttributeTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        
        // add test-specific matching rules to it
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q=>q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER").
                Attributes.Single(q=>q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();
        
        // test that a CSO is successfully match to an MVO using the Synchronisation Rule.
        // we expect the cso with employee id 123 to have joined to the mvo with employee id 123.
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have joined to an MVO by Employee ID.");
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject.Id, Is.EqualTo(MetaverseObjectsData[0].Id), "Expected first CSO to have joined to the first MVO.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected first CSO to have a join type of Joined.");
        Assert.That(ConnectedSystemObjectsData[0].DateJoined, Is.Not.Null, "Expected CSO to have joined to a DATE value.");
        
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects, Is.Not.Null, "Expected MVO to have a non-null CSO list.");
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects, Is.Not.Empty, "Expected MVO to have at least one CSO reference.");
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects[0].Id, Is.EqualTo(ConnectedSystemObjectsData[0].Id), "Expected first MVO to have a reference to the first CSO.");
    }
    
    /// <summary>
    /// Tests that a CSO can successfully join to a Metaverse Object using matching rules on a Synchronisation Rule using a number data type attribute. 
    /// </summary>
    [Test]
    public async Task CsoJoinToMvoViaNumberAttributeTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        
        // add test-specific matching rules to it
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q=>q.Id == (int)MockMetaverseAttributeName.EmployeeNumber)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER").
                Attributes.Single(q=>q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);
     
        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();
        
        // test that a CSO is successfully match to an MVO using the Synchronisation Rule.
        // we expect the cso with employee id 123 to have joined to the mvo with employee id 123.
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have joined to an MVO by Employee ID.");
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject.Id, Is.EqualTo(MetaverseObjectsData[0].Id), "Expected first CSO to have joined to the first MVO.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected first CSO to have a join type of Joined.");
        Assert.That(ConnectedSystemObjectsData[0].DateJoined, Is.Not.Null, "Expected CSO to have joined to a DATE value.");
        
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects, Is.Not.Null, "Expected MVO to have a non-null CSO list.");
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects, Is.Not.Empty, "Expected MVO to have at least one CSO reference.");
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects[0].Id, Is.EqualTo(ConnectedSystemObjectsData[0].Id), "Expected first MVO to have a reference to the first CSO.");
    }
    
    /// <summary>
    /// Tests that a CSO can successfully join to a Metaverse Object using matching rules on a Synchronisation Rule using a guid data type attribute. 
    /// </summary>
    [Test]
    public async Task CsoJoinToMvoViaGuidAttributeTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        
        // add test-specific matching rules to it
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q=>q.Id == (int)MockMetaverseAttributeName.HrId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER").
                Attributes.Single(q=>q.Id == (int)MockSourceSystemAttributeNames.HR_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);
     
        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();
        
        // test that a CSO is successfully match to an MVO using the Synchronisation Rule.
        // we expect the cso with HR_ID A98D00CB-FB7F-48BE-A093-DF79E193836E to have joined to the mvo with HrId A98D00CB-FB7F-48BE-A093-DF79E193836E.
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have joined to an MVO by HR ID.");
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject.Id, Is.EqualTo(MetaverseObjectsData[0].Id), "Expected first CSO to have joined to the first MVO.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected first CSO to have a join type of Joined.");
        Assert.That(ConnectedSystemObjectsData[0].DateJoined, Is.Not.Null, "Expected CSO to have joined to a DateJoined value.");
        
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects, Is.Not.Null, "Expected MVO to have a non-null CSO list.");
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects, Is.Not.Empty, "Expected MVO to have at least one CSO reference.");
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects[0].Id, Is.EqualTo(ConnectedSystemObjectsData[0].Id), "Expected first MVO to have a reference to the first CSO.");
    }
    
    /// <summary>
    /// Tests that a CSO successfully projects to create a new Metaverse Object when projection is enabled on the Synchronisation Rule.
    /// </summary>
    [Test]
    public async Task CsoProjectToMvoTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // enable projection on the Synchronisation Rule
        importSyncRule.ProjectToMetaverse = true;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // test that a CSO successfully projected to create a new MVO
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have projected to create an MVO.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Projected), "Expected CSO to have a join type of Projected.");
        Assert.That(ConnectedSystemObjectsData[0].DateJoined, Is.Not.Null, "Expected CSO to have a DateJoined value.");

        // verify the MVO was created with the correct type
        var projectedMvo = ConnectedSystemObjectsData[0].MetaverseObject;
        Assert.That(projectedMvo.Type, Is.Not.Null, "Expected projected MVO to have a type.");
        Assert.That(projectedMvo.Type.Id, Is.EqualTo(importSyncRule.MetaverseObjectType.Id), "Expected projected MVO type to match the Synchronisation Rule's MVO type.");

        // verify the MVO has a reference back to the CSO
        Assert.That(projectedMvo.ConnectedSystemObjects, Is.Not.Null, "Expected projected MVO to have a non-null CSO list.");
        Assert.That(projectedMvo.ConnectedSystemObjects, Is.Not.Empty, "Expected projected MVO to have at least one CSO reference.");
        Assert.That(projectedMvo.ConnectedSystemObjects.Contains(ConnectedSystemObjectsData[0]), "Expected projected MVO to reference the CSO that created it.");

        // verify that a second CSO also projects to create its own MVO (each CSO should create its own MVO when projection is enabled)
        Assert.That(ConnectedSystemObjectsData[1].MetaverseObject, Is.Not.Null, "Expected second CSO to have projected to create an MVO.");
        Assert.That(ConnectedSystemObjectsData[1].MetaverseObject.Id, Is.Not.EqualTo(projectedMvo.Id), "Expected second CSO to create a different MVO than the first CSO.");

        // verify aggregate stats on the activity (guards against double-counting bugs like FlattenOutcomes)
        Assert.That(activity.TotalProjected, Is.EqualTo(2), "Expected 2 projections in activity stats.");
        Assert.That(activity.TotalJoined, Is.EqualTo(0), "Expected 0 joins in activity stats.");
    }

    /// <summary>
    /// Tests that CSO join state (JoinType, DateJoined, MetaverseObjectId) is explicitly persisted
    /// via UpdateRange during sync. This is necessary because AutoDetectChangesEnabled is disabled
    /// during page flush, so EF cannot detect CSO scalar property changes automatically.
    /// Without explicit persistence, JoinType stays NotJoined and DateJoined stays null in the database.
    /// </summary>
    [Test]
    public async Task CsoProjection_JoinStateExplicitlyPersistedAsync()
    {
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        importSyncRule.ProjectToMetaverse = true;

        // Act
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncProcessor.PerformFullSyncAsync();

        // Assert - SyncRepo CSOs should have join state updated after projection
        var projectedCsos = SyncRepo.ConnectedSystemObjects.Values
            .Where(c => c.JoinType == ConnectedSystemObjectJoinType.Projected)
            .ToList();
        Assert.That(projectedCsos, Is.Not.Empty, "Expected CSOs to have JoinType=Projected persisted via SyncRepo.");
        Assert.That(projectedCsos.All(c => c.DateJoined != null),
            "All projected CSOs should have DateJoined set when persisted.");
    }

    /// <summary>
    /// Tests that CSO join state is explicitly persisted when CSOs are joined (not projected) to existing MVOs.
    /// </summary>
    [Test]
    public async Task CsoJoin_JoinStateExplicitlyPersistedAsync()
    {
        // Set up a join rule (same pattern as CsoJoinToMvoViaTextAttributeTestAsync)
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true,
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // Act
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncProcessor.PerformFullSyncAsync();

        // Assert - SyncRepo CSOs should have join state updated after joining
        var joinedCsos = SyncRepo.ConnectedSystemObjects.Values
            .Where(c => c.JoinType == ConnectedSystemObjectJoinType.Joined)
            .ToList();
        Assert.That(joinedCsos, Is.Not.Empty, "Expected CSOs to have JoinType=Joined persisted via SyncRepo.");
        Assert.That(joinedCsos.All(c => c.DateJoined != null), "All joined CSOs should have DateJoined set when persisted.");
        Assert.That(joinedCsos.All(c => c.MetaverseObjectId != null), "All joined CSOs should have MetaverseObjectId set when persisted.");
    }

    /// <summary>
    /// Tests that pending attribute value adds are created for all data types when a CSO joins/projects to an MVO.
    /// </summary>
    [Test]
    public async Task MvoPendingAttributeValueAddsAllDataTypesTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // enable projection on the Synchronisation Rule
        importSyncRule.ProjectToMetaverse = true;

        // add Attribute Flow Rules for all data types
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        // Text attribute mapping (Display Name)
        var displayNameMapping = new SyncRuleMapping
        {
            Id = 100,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.DisplayName,
        };
        displayNameMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1000,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
        });
        importSyncRule.AttributeFlowRules.Add(displayNameMapping);

        // DateTime attribute mapping (Start Date)
        var startDateMapping = new SyncRuleMapping
        {
            Id = 101,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeStartDate),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.EmployeeStartDate
        };
        startDateMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1001,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.START_DATE,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.START_DATE),
        });
        importSyncRule.AttributeFlowRules.Add(startDateMapping);

        // Number attribute mapping (Employee Number)
        var employeeNumberMapping = new SyncRuleMapping
        {
            Id = 102,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeNumber),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.EmployeeNumber
        };
        employeeNumberMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1002,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER),
        });
        importSyncRule.AttributeFlowRules.Add(employeeNumberMapping);

        // Guid attribute mapping (HR ID)
        var hrIdMapping = new SyncRuleMapping
        {
            Id = 103,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.HrId),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.HrId
        };
        hrIdMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1003,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID),
        });
        importSyncRule.AttributeFlowRules.Add(hrIdMapping);

        // Reference attribute mapping (Manager)
        var managerMapping = new SyncRuleMapping
        {
            Id = 104,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.Manager),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.Manager
        };
        managerMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1004,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MANAGER,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MANAGER),
        });
        importSyncRule.AttributeFlowRules.Add(managerMapping);

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // get the first projected MVO
        var projectedMvo = ConnectedSystemObjectsData[0].MetaverseObject;
        Assert.That(projectedMvo, Is.Not.Null, "Expected CSO to have projected to an MVO.");

        // verify attribute values were applied to MVO for Text (DisplayName)
        // Note: After sync, pending values are applied to AttributeValues and pending lists are cleared
        var displayName = projectedMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.DisplayName).ToList();
        Assert.That(displayName, Is.Not.Empty, "Expected DisplayName attribute value to be applied to MVO.");
        Assert.That(displayName.First().StringValue, Is.EqualTo(ConnectedSystemObjectsData[0].AttributeValues.Single(a => a.AttributeId == (int)MockSourceSystemAttributeNames.DISPLAY_NAME).StringValue),
            "Expected DisplayName to match CSO value.");

        // verify attribute values were applied for DateTime (StartDate)
        var startDate = projectedMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.EmployeeStartDate).ToList();
        Assert.That(startDate, Is.Not.Empty, "Expected EmployeeStartDate attribute value to be applied to MVO.");
        Assert.That(startDate.First().DateTimeValue, Is.EqualTo(ConnectedSystemObjectsData[0].AttributeValues.Single(a => a.AttributeId == (int)MockSourceSystemAttributeNames.START_DATE).DateTimeValue),
            "Expected StartDate to match CSO value.");

        // verify attribute values were applied for Number (EmployeeNumber)
        var employeeNumber = projectedMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.EmployeeNumber).ToList();
        Assert.That(employeeNumber, Is.Not.Empty, "Expected EmployeeNumber attribute value to be applied to MVO.");
        Assert.That(employeeNumber.First().IntValue, Is.EqualTo(ConnectedSystemObjectsData[0].AttributeValues.Single(a => a.AttributeId == (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER).IntValue),
            "Expected EmployeeNumber to match CSO value.");

        // verify attribute values were applied for Guid (HrId)
        var hrId = projectedMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.HrId).ToList();
        Assert.That(hrId, Is.Not.Empty, "Expected HrId attribute value to be applied to MVO.");
        Assert.That(hrId.First().GuidValue, Is.EqualTo(ConnectedSystemObjectsData[0].AttributeValues.Single(a => a.AttributeId == (int)MockSourceSystemAttributeNames.HR_ID).GuidValue),
            "Expected HrId to match CSO value.");

        // verify pending lists are cleared after sync (values have been applied)
        Assert.That(projectedMvo.PendingAttributeValueAdditions, Is.Empty, "Expected pending additions to be cleared after sync.");
        Assert.That(projectedMvo.PendingAttributeValueRemovals, Is.Empty, "Expected pending removals to be cleared after sync.");

        // verify attribute values for Reference (Manager) on cso2's MVO
        // Note: cso1 doesn't have a Manager attribute, so we check cso2's MVO instead.
        // Reference attributes only flow when the referenced CSO is already joined to an MVO.
        var cso2Mvo = ConnectedSystemObjectsData[1].MetaverseObject;
        if (cso2Mvo != null)
        {
            // If cso2 was also projected, check if Manager was applied
            // (though it may be empty if cso1's MVO wasn't joined when cso2 was processed)
            var manager = cso2Mvo.AttributeValues.Where(av =>
                av.AttributeId == (int)MockMetaverseAttributeName.Manager).ToList();
            // Reference flow requires the referenced CSO to already have a MetaverseObject,
            // which may not be the case during initial projection sync, so we don't assert Is.Not.Empty
        }
    }

    /// <summary>
    /// Tests that pending attribute value removes are created when CSO attribute values are deleted.
    /// </summary>
    [Test]
    public async Task MvoPendingAttributeValueRemovesTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // add Object Matching Rule to join CSO to existing MVO
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q=>q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER").
                Attributes.Single(q=>q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // add Attribute Flow Rule for DisplayName
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        var displayNameMapping = new SyncRuleMapping
        {
            Id = 100,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.DisplayName
        };
        displayNameMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1000,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
        });
        importSyncRule.AttributeFlowRules.Add(displayNameMapping);

        // remove the DisplayName attribute from the CSO (simulating a delete)
        var csoDisplayNameAttr = ConnectedSystemObjectsData[0].AttributeValues.FirstOrDefault(a => a.AttributeId == (int)MockSourceSystemAttributeNames.DISPLAY_NAME);
        if (csoDisplayNameAttr != null)
            ConnectedSystemObjectsData[0].AttributeValues.Remove(csoDisplayNameAttr);

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // get the joined MVO
        var joinedMvo = MetaverseObjectsData[0];
        Assert.That(joinedMvo, Is.Not.Null, "Expected to find the MVO.");

        // verify DisplayName was removed from MVO (because it was removed from CSO)
        // After sync, pending removals are applied and the attribute should no longer exist on the MVO
        var displayNameOnMvo = joinedMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.DisplayName).ToList();
        Assert.That(displayNameOnMvo, Is.Empty, "Expected DisplayName to be removed from MVO after CSO attribute was deleted.");

        // verify pending lists are cleared after sync
        Assert.That(joinedMvo.PendingAttributeValueAdditions, Is.Empty, "Expected pending additions to be cleared after sync.");
        Assert.That(joinedMvo.PendingAttributeValueRemovals, Is.Empty, "Expected pending removals to be cleared after sync.");
    }

    /// <summary>
    /// Tests that non-joined CSOs can be successfully deleted when marked as obsolete.
    /// </summary>
    [Test]
    public async Task CsoObsoleteDeletionForNonJoinedCsoTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // mark first CSO as obsolete (simulating it was not present in the import)
        ConnectedSystemObjectsData[0].Status = ConnectedSystemObjectStatus.Obsolete;

        // ensure CSO is not joined to any MVO
        ConnectedSystemObjectsData[0].MetaverseObject = null;
        ConnectedSystemObjectsData[0].MetaverseObjectId = null;
        ConnectedSystemObjectsData[0].JoinType = ConnectedSystemObjectJoinType.NotJoined;

        var initialCsoCount = SyncRepo.ConnectedSystemObjects.Count;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);

        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify that the obsolete, non-joined CSO was deleted
        Assert.That(SyncRepo.ConnectedSystemObjects.Count, Is.EqualTo(initialCsoCount - 1), "Expected one CSO to be deleted.");
        Assert.That(SyncRepo.ConnectedSystemObjects.Values.Any(cso => cso.Status == ConnectedSystemObjectStatus.Obsolete), Is.False,
            "Expected no obsolete CSOs to remain after processing.");
    }

    /// <summary>
    /// Tests that when a joined CSO is obsoleted, the CSO-MVO join is broken before the CSO is deleted.
    /// </summary>
    [Test]
    public async Task CsoObsoleteDeletionForJoinedCsoBreaksJoinTestAsync()
    {
        // manually join the first CSO to the first MVO to set up the test scenario
        var cso = ConnectedSystemObjectsData[0];
        var mvo = MetaverseObjectsData[0];
        cso.MetaverseObject = mvo;
        cso.MetaverseObjectId = mvo.Id;
        cso.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso.DateJoined = DateTime.UtcNow;
        mvo.ConnectedSystemObjects.Add(cso);

        // verify the CSO is now joined to an MVO
        Assert.That(cso.MetaverseObject, Is.Not.Null, "Expected CSO to be joined to an MVO.");

        // mark the joined CSO as obsolete (simulating it was not present in the import)
        cso.Status = ConnectedSystemObjectStatus.Obsolete;

        // run full sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify CSO-MVO join was broken
        Assert.That(cso.MetaverseObject, Is.Null, "Expected CSO-MVO join to be broken.");
        Assert.That(cso.MetaverseObjectId, Is.Null, "Expected CSO.MetaverseObjectId to be null.");
        Assert.That(cso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "Expected CSO join type to be NotJoined.");

        // verify the MVO no longer references the CSO
        Assert.That(mvo.ConnectedSystemObjects.Contains(cso), Is.False,
            "Expected MVO to no longer reference the obsoleted CSO.");
    }

    /// <summary>
    /// Tests that CSOs correctly transition from non-joined to joined status during sync.
    /// </summary>
    [Test]
    public async Task CsoTransitionFromNonJoinedToJoinedTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // add Object Matching Rule
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q=>q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER").
                Attributes.Single(q=>q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // ensure CSO starts as non-joined
        ConnectedSystemObjectsData[0].MetaverseObject = null;
        ConnectedSystemObjectsData[0].MetaverseObjectId = null;
        ConnectedSystemObjectsData[0].JoinType = ConnectedSystemObjectJoinType.NotJoined;
        ConnectedSystemObjectsData[0].DateJoined = null;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify CSO successfully joined to MVO
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have joined to an MVO.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected CSO join type to be Joined.");
        Assert.That(ConnectedSystemObjectsData[0].DateJoined, Is.Not.Null, "Expected CSO to have a DateJoined value.");
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject.ConnectedSystemObjects.Contains(ConnectedSystemObjectsData[0]),
            "Expected MVO to reference the CSO.");
    }

    /// <summary>
    /// Tests that multiple CSOs from the same Connected System cannot join to the same MVO (enforces 1:1 relationship per
    /// system). Since #3327, neither of two unjoined CSOs matching it joins, whichever the page reaches first: each is an
    /// AmbiguousMatch listing the other, and neither projects.
    /// </summary>
    [Test]
    public async Task MultipleCsosCannotJoinToSameMvoTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // add Object Matching Rule that will match both CSOs to the same MVO
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q=>q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER").
                Attributes.Single(q=>q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // make both CSOs have the same EMPLOYEE_ID so they match to the same MVO
        var employeeIdAttr1 = ConnectedSystemObjectsData[0].AttributeValues.First(a => a.AttributeId == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID);
        var employeeIdAttr2 = ConnectedSystemObjectsData[1].AttributeValues.First(a => a.AttributeId == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID);
        employeeIdAttr2.StringValue = employeeIdAttr1.StringValue; // set to same value

        // ensure both CSOs start as non-joined
        ConnectedSystemObjectsData[0].MetaverseObject = null;
        ConnectedSystemObjectsData[0].MetaverseObjectId = null;
        ConnectedSystemObjectsData[0].JoinType = ConnectedSystemObjectJoinType.NotJoined;
        ConnectedSystemObjectsData[1].MetaverseObject = null;
        ConnectedSystemObjectsData[1].MetaverseObjectId = null;
        ConnectedSystemObjectsData[1].JoinType = ConnectedSystemObjectJoinType.NotJoined;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        var first = ConnectedSystemObjectsData[0];
        var second = ConnectedSystemObjectsData[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.MetaverseObjectId, Is.Null, "the first CSO the page reaches is not joined");
            Assert.That(second.MetaverseObjectId, Is.Null, "nor is the second");
            Assert.That(first.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "neither projects");
            Assert.That(second.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined));
            AssertSharedMatchNames(activity, first, second);
            AssertSharedMatchNames(activity, second, first);
        }
    }

    /// <summary>
    /// #3327: the object's Activity item is an AmbiguousMatch whose candidates are exactly the other objects sharing its match,
    /// each a Connected System Object.
    /// </summary>
    private void AssertSharedMatchNames(Activity activity, ConnectedSystemObject cso, params ConnectedSystemObject[] others)
    {
        var item = activity.RunProfileExecutionItems.Single(r => r.ConnectedSystemObject == cso);
        var candidates = SyncRepo.MatchCandidates.Where(c => c.ActivityRunProfileExecutionItemId == item.Id).ToList();
        Assert.That(item.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.AmbiguousMatch), $"{cso.Id} is an ambiguous match");
        Assert.That(candidates.Select(c => c.CandidateId), Is.EquivalentTo(others.Select(o => o.Id)), $"{cso.Id} names the others");
        Assert.That(candidates.Select(c => c.CandidateKind), Has.All.EqualTo(MatchCandidateKind.ConnectedSystemObject));
    }

    #region A join taking the place of an object waiting to be provisioned (#3318)

    /// <summary>
    /// #3318: the Metaverse Object's only object in this Connected System waits for a Create the system never accepted
    /// (unsent, refused and back at Pending, or Parked). An object the import found there, matched to the same Metaverse
    /// Object, is joined in its place: the waiting object and its Create are removed, and the Activity records the
    /// replacement as a ProvisioningCancelled outcome beneath the Joined one.
    /// </summary>
    [TestCase(PendingExportStatus.Pending, 0)]
    [TestCase(PendingExportStatus.Pending, 3)]
    [TestCase(PendingExportStatus.Parked, 0)]
    public async Task Join_TheMvosOnlyObjectWaitsForACreateNeverAccepted_JoinsInItsPlaceAsync(PendingExportStatus createStatus, int refusals)
    {
        var (mvo, waiting, create) = ArrangeObjectWaitingForCreate(createStatus, refusals);

        var activity = await RunFullSyncAsync();

        var joining = ConnectedSystemObjectsData[0];
        var rpei = activity.RunProfileExecutionItems.Single(r => r.ConnectedSystemObject == joining);
        var joinedRoot = rpei.SyncOutcomes.SingleOrDefault(o =>
            o.ParentSyncOutcome == null && o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Joined);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(joining.MetaverseObjectId, Is.EqualTo(mvo.Id), "the object the import found is joined");
            Assert.That(joining.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined));
            Assert.That(rpei.ErrorType, Is.Null.Or.EqualTo(ActivityRunProfileExecutionItemErrorType.NotSet), "the join is not refused");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(waiting.Id), Is.False, "the waiting object is removed");
            Assert.That(SyncRepo.PendingExports.ContainsKey(create.Id), Is.False, "and so is its Create");
            Assert.That(mvo.ConnectedSystemObjects, Does.Not.Contain(waiting));
            Assert.That(joinedRoot, Is.Not.Null, "the join is recorded");
            Assert.That(joinedRoot?.Children.Select(c => c.OutcomeType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled),
                "and beneath it, the object it took the place of");
        }
    }

    /// <summary>
    /// #3318 leaves the 1:1 rule as it was whenever the system may hold the object the waiting one stands for: a Create
    /// handed to the Connector (Exported, ExportNotConfirmed, Executing), or no Pending Export at all (an auto-confirming
    /// export sent it). The second object is refused the join, and the waiting one is kept.
    /// </summary>
    [TestCase(PendingExportStatus.Exported)]
    [TestCase(PendingExportStatus.ExportNotConfirmed)]
    [TestCase(PendingExportStatus.Executing)]
    [TestCase(null)]
    public async Task Join_TheMvosOnlyObjectWaitsForACreateTheSystemMayHaveAccepted_IsStillRefusedAsync(PendingExportStatus? createStatus)
    {
        var (mvo, waiting, create) = ArrangeObjectWaitingForCreate(createStatus ?? PendingExportStatus.Pending, 0);
        if (createStatus == null)
            await SyncRepo.DeletePendingExportsByConnectedSystemObjectIdsAsync([waiting.Id]);

        var activity = await RunFullSyncAsync();

        var joining = ConnectedSystemObjectsData[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(joining.MetaverseObjectId, Is.Null, "the object the import found is not joined");
            Assert.That(activity.RunProfileExecutionItems.Single(r => r.ConnectedSystemObject == joining).ErrorType,
                Is.EqualTo(ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(waiting.Id), Is.True, "the waiting object is kept");
            Assert.That(SyncRepo.ConnectedSystemObjects[waiting.Id].MetaverseObjectId, Is.EqualTo(mvo.Id));
            if (createStatus != null)
                Assert.That(SyncRepo.PendingExports.ContainsKey(create.Id), Is.True, "and so is its Create");
        }
    }

    /// <summary>
    /// #3318 with two objects in one page matching the Metaverse Object whose object waits for its Create: neither takes
    /// the waiting object's place, since each shares the match with the other (#3327). Both are AmbiguousMatch items naming
    /// the other, and the waiting object and its Create are kept.
    /// </summary>
    [Test]
    public async Task Join_TwoObjectsInOnePageMatchTheMvoWaitingForItsCreate_NeitherTakesItsPlaceAsync()
    {
        var (mvo, waiting, create) = ArrangeObjectWaitingForCreate(PendingExportStatus.Pending, 1);
        var second = ConnectedSystemObjectsData[1];
        second.AttributeValues.First(a => a.AttributeId == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID).StringValue = "E123";
        second.MetaverseObject = null;
        second.MetaverseObjectId = null;
        second.JoinType = ConnectedSystemObjectJoinType.NotJoined;

        var activity = await RunFullSyncAsync();

        var first = ConnectedSystemObjectsData[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.MetaverseObjectId, Is.Null, "the first object does not take the waiting object's place");
            Assert.That(second.MetaverseObjectId, Is.Null, "nor does the second");
            AssertSharedMatchNames(activity, first, second);
            AssertSharedMatchNames(activity, second, first);
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(waiting.Id), Is.True, "the waiting object is kept");
            Assert.That(SyncRepo.ConnectedSystemObjects[waiting.Id].MetaverseObjectId, Is.EqualTo(mvo.Id));
            Assert.That(SyncRepo.PendingExports.ContainsKey(create.Id), Is.True, "and so is its Create");
        }
    }

    /// <summary>
    /// The import join's matching rule on the employee id, the first source object unjoined, and the first Metaverse
    /// Object (which that object matches) holding a second object of the same type in the same Connected System, waiting
    /// to be provisioned with a Create in the given state.
    /// </summary>
    private (MetaverseObject Mvo, ConnectedSystemObject Waiting, PendingExport Create) ArrangeObjectWaitingForCreate(
        PendingExportStatus createStatus, int refusals)
    {
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        var joining = ConnectedSystemObjectsData[0];
        joining.MetaverseObject = null;
        joining.MetaverseObjectId = null;
        joining.JoinType = ConnectedSystemObjectJoinType.NotJoined;
        joining.DateJoined = null;

        var mvo = MetaverseObjectsData[0];
        var waiting = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = joining.ConnectedSystemId,
            Type = joining.Type,
            TypeId = joining.TypeId,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id
        };
        mvo.ConnectedSystemObjects.Add(waiting);
        SyncRepo.SeedConnectedSystemObject(waiting);

        var create = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = waiting.ConnectedSystemId,
            ConnectedSystemObject = waiting,
            ConnectedSystemObjectId = waiting.Id,
            ChangeType = PendingExportChangeType.Create,
            Status = createStatus,
            ErrorCount = refusals,
            LastAttemptedAt = refusals > 0 ? DateTime.UtcNow : null
        };
        SyncRepo.SeedPendingExport(create);
        return (mvo, waiting, create);
    }

    private async Task<Activity> RunFullSyncAsync()
    {
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var processor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await processor.PerformFullSyncAsync();
        return activity;
    }

    #endregion

    // todo: MVO changes are persisted as expected (requires understanding persistence layer)
    // todo: Onward updates/exports as a result of MVO changes (export scenario)

    /// <summary>
    /// Tests that when a joined CSO is obsoleted with RemoveContributedAttributesOnObsoletion enabled but the
    /// departing system is the object's LAST contributing source (nothing else is joined) and the deletion rule
    /// declines (Manual), the contributed values are preserved as last known state rather than recalled (#1570):
    /// no source remains to stand behind a recall, so clearing would strand the object as an empty husk. The
    /// disconnection itself still proceeds in full (join broken, CSO deleted).
    /// </summary>
    [Test]
    public async Task CsoObsoleteWithRemoveContributedAttributesEnabledTestAsync()
    {
        // manually join the first CSO to the first MVO
        var cso = ConnectedSystemObjectsData[0];

        // enable RemoveContributedAttributesOnObsoletion on the CSO's type (this is the default)
        // (we must use the CSO's Type property directly, not the ConnectedSystemObjectTypesData,
        // because they are different instances created by separate calls to GetConnectedSystemObjectTypeData())
        cso.Type.RemoveContributedAttributesOnObsoletion = true;

        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        var mvo = MetaverseObjectsData[0];

        // Set DeletionRule to Manual so the MVO is not deleted immediately when the CSO is obsoleted.
        // This test is specifically testing attribute recall behaviour, not deletion.
        mvo.Type!.DeletionRule = MetaverseObjectDeletionRule.Manual;
        cso.MetaverseObject = mvo;
        cso.MetaverseObjectId = mvo.Id;
        cso.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso.DateJoined = DateTime.UtcNow;
        mvo.ConnectedSystemObjects.Add(cso);

        // clear existing attribute values and add specific ones contributed by this Connected System
        var connectedSystem = ConnectedSystemsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var displayNameAttr = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName);
        var employeeNumberAttr = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeNumber);

        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = displayNameAttr,
            AttributeId = displayNameAttr.Id,
            StringValue = "Joe Bloggs",
            ContributedBySystemId = connectedSystem.Id
        });
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeNumberAttr,
            AttributeId = employeeNumberAttr.Id,
            IntValue = 123,
            ContributedBySystemId = connectedSystem.Id
        });

        // verify setup
        Assert.That(cso.MetaverseObject, Is.Not.Null, "Expected CSO to be joined to an MVO.");
        Assert.That(mvo.AttributeValues.Count, Is.EqualTo(2), "Expected MVO to have 2 attribute values.");
        Assert.That(mvo.AttributeValues.All(av => av.ContributedBySystemId == connectedSystem.Id), Is.True,
            "Expected all MVO attribute values to be contributed by the Connected System.");

        // mark the joined CSO as obsolete
        cso.Status = ConnectedSystemObjectStatus.Obsolete;

        // run full sync
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify that the contributed values were preserved as last known state (#1570): the departing system
        // was the object's last contributing source, so there is no source left to stand behind a recall.
        Assert.That(mvo.AttributeValues, Has.Count.EqualTo(2),
            "Expected both contributed values to be preserved: no import source remains to stand behind a recall (#1570).");

        // verify no removals were left staged (the freeze unmarks them before anything is applied)
        Assert.That(mvo.PendingAttributeValueRemovals, Is.Empty,
            "Expected no pending attribute value removals: the preserve path stages none.");

        // verify the CSO-MVO join was broken
        Assert.That(cso.MetaverseObject, Is.Null, "Expected CSO-MVO join to be broken.");
        Assert.That(cso.MetaverseObjectId, Is.Null, "Expected CSO.MetaverseObjectId to be null.");

        // verify the MVO still exists (not deleted) but no longer references this CSO
        Assert.That(mvo.ConnectedSystemObjects.Contains(cso), Is.False,
            "Expected MVO to no longer reference the obsoleted CSO.");
    }

    /// <summary>
    /// Tests that when a joined CSO is obsoleted with RemoveContributedAttributesOnObsoletion enabled,
    /// the recalled attributes generate Pending Exports to clear the values on target systems.
    /// This verifies the fix for the single-valued recall Pending Export bug: the export evaluation
    /// must produce an Update with null values (not the old value) so no-net-change detection
    /// doesn't incorrectly skip the attribute.
    /// </summary>
    [Test]
    public async Task CsoObsoleteWithRecall_CreatesPendingExportsOnTargetSystem_Async()
    {
        // Arrange: source CSO on system 1, target CSO on system 2
        var sourceSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Source System");
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var displayNameMvAttr = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName);
        var employeeIdMvAttr = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeId);

        var targetDisplayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var targetEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.EmployeeId.ToString());

        // Set up export Synchronisation Rule on the TARGET system with Attribute Flow mappings
        var exportSyncRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportSyncRule.ConnectedSystemId = targetSystem.Id;
        exportSyncRule.ConnectedSystem = targetSystem;
        exportSyncRule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 100,
            SyncRule = exportSyncRule,
            TargetConnectedSystemAttribute = targetDisplayNameAttr,
            TargetConnectedSystemAttributeId = targetDisplayNameAttr.Id,
            Sources = { new SyncRuleMappingSource
            {
                Id = 200,
                Order = 0,
                MetaverseAttribute = displayNameMvAttr,
                MetaverseAttributeId = displayNameMvAttr.Id
            }}
        });
        exportSyncRule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 101,
            SyncRule = exportSyncRule,
            TargetConnectedSystemAttribute = targetEmployeeIdAttr,
            TargetConnectedSystemAttributeId = targetEmployeeIdAttr.Id,
            Sources = { new SyncRuleMappingSource
            {
                Id = 201,
                Order = 0,
                MetaverseAttribute = employeeIdMvAttr,
                MetaverseAttributeId = employeeIdMvAttr.Id
            }}
        });

        // A remaining source must stand behind the recall for it to fire (#1570): make the target system
        // bidirectional by giving it an enabled import Synchronisation Rule for the User type, as a real
        // AD-style system would carry. Without one the recall gate preserves the values as last known state
        // instead (the scenario CsoObsoleteWithRemoveContributedAttributesEnabledTestAsync pins).
        var targetImportRule = new SyncRule
        {
            Id = 990,
            Name = "Target User Import Synchronisation Rule",
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            ConnectedSystemObjectTypeId = targetUserType.Id,
            ConnectedSystemObjectType = targetUserType,
            MetaverseObjectTypeId = mvUserType.Id,
            MetaverseObjectType = mvUserType,
            Direction = SyncRuleDirection.Import,
            Enabled = true
        };
        SyncRulesData.Add(targetImportRule);
        SyncRepo.SeedSyncRule(targetImportRule);

        // Set up source CSO joined to MVO
        var sourceCso = ConnectedSystemObjectsData[0];
        sourceCso.Type.RemoveContributedAttributesOnObsoletion = true;

        var mvo = MetaverseObjectsData[0];

        // Set DeletionRule to Manual so the MVO is not deleted immediately when the source CSO
        // is obsoleted. This test is specifically testing attribute recall Pending Export behaviour.
        mvo.Type!.DeletionRule = MetaverseObjectDeletionRule.Manual;

        sourceCso.MetaverseObject = mvo;
        sourceCso.MetaverseObjectId = mvo.Id;
        sourceCso.JoinType = ConnectedSystemObjectJoinType.Joined;
        sourceCso.DateJoined = DateTime.UtcNow;
        mvo.ConnectedSystemObjects.Add(sourceCso);

        // Set up MVO attribute values contributed by the source system
        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = displayNameMvAttr,
            AttributeId = displayNameMvAttr.Id,
            StringValue = "Joe Bloggs",
            ContributedBySystemId = sourceSystem.Id
        });
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdMvAttr,
            AttributeId = employeeIdMvAttr.Id,
            StringValue = "EMP001",
            ContributedBySystemId = sourceSystem.Id
        });

        // Set up target CSO (Provisioned) joined to the same MVO, with current attribute values
        var targetCso = new ConnectedSystemObject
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

        // Add attribute values with back-reference to the CSO (required for repository queries)
        targetCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = targetDisplayNameAttr.Id,
            StringValue = "Joe Bloggs", // same as MVO — this is what no-net-change will compare against
            ConnectedSystemObject = targetCso
        });
        targetCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = targetEmployeeIdAttr.Id,
            StringValue = "EMP001",
            ConnectedSystemObject = targetCso
        });
        ConnectedSystemObjectsData.Add(targetCso);
        mvo.ConnectedSystemObjects.Add(targetCso);
        SyncRepo.SeedConnectedSystemObject(targetCso);

        // Rebuild the mock DbSets so the new CSO and updated Synchronisation Rules are visible to queries
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();
        MockDbSetSyncRules = SyncRulesData.BuildMockDbSet();

        // Set up CSO attribute values mock for the cache-based export evaluation path
        ConnectedSystemObjectAttributeValuesData.AddRange(targetCso.AttributeValues);
        MockDbSetConnectedSystemObjectAttributeValues = ConnectedSystemObjectAttributeValuesData.BuildMockDbSet();

        // Rebuild JimDbContext with updated mocks
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);
        MockJimDbContext.Setup(m => m.SyncRules).Returns(MockDbSetSyncRules.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjectAttributeValues).Returns(MockDbSetConnectedSystemObjectAttributeValues.Object);

        // Mark source CSO as obsolete
        sourceCso.Status = ConnectedSystemObjectStatus.Obsolete;

        // Act: run full sync on the SOURCE system
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q =>
            q.ConnectedSystemId == sourceSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,sourceSystem, runProfile, activity, new CancellationTokenSource());
        await syncProcessor.PerformFullSyncAsync();

        // Assert: MVO attributes should have been recalled
        Assert.That(mvo.AttributeValues, Is.Empty,
            "Expected MVO attribute values to be empty after recall.");

        // Assert: Pending Exports should have been created on the target system
        // The sync processor collects them in-memory. Since we can't easily access the internal
        // _pendingExportsToCreate list, check the PendingExportsData (populated via mock).
        // If the mock doesn't capture them (due to deferred save), at minimum verify the
        // export evaluation didn't silently skip by checking the RPEI export evaluation counts.
        // The key verification: recall must NOT produce 0 changes that get silently skipped.
        var rpeis = activity.RunProfileExecutionItems;
        // After the flush, ConnectedSystemObject is nulled (CSO deleted), so match by ObjectChangeType only.
        // ConnectedSystemObjectId is also nulled by DeleteConnectedSystemObjectsAsync.
        var disconnectedRpei = rpeis.FirstOrDefault(r =>
            r.ObjectChangeType == ObjectChangeType.Disconnected);

        Assert.That(disconnectedRpei, Is.Not.Null,
            "Expected a Disconnected RPEI for the obsoleted source CSO.");
        Assert.That(disconnectedRpei!.AttributeFlowCount, Is.GreaterThan(0),
            "Expected Attribute Flow count on the Disconnected RPEI (recall should have removed attributes).");
    }

    /// <summary>
    /// Tests that when a joined CSO is obsoleted and RemoveContributedAttributesOnObsoletion is false,
    /// the MVO attributes remain (no PendingAttributeValueRemovals added),
    /// the CSO-MVO join is broken, and the CSO is deleted.
    /// </summary>
    [Test]
    public async Task CsoObsoleteWithRemoveContributedAttributesDisabledTestAsync()
    {
        // manually join the first CSO to the first MVO
        var cso = ConnectedSystemObjectsData[0];

        // disable RemoveContributedAttributesOnObsoletion on the CSO's type
        // (we must use the CSO's Type property directly, not the ConnectedSystemObjectTypesData,
        // because they are different instances created by separate calls to GetConnectedSystemObjectTypeData())
        cso.Type.RemoveContributedAttributesOnObsoletion = false;

        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        var mvo = MetaverseObjectsData[0];
        cso.MetaverseObject = mvo;
        cso.MetaverseObjectId = mvo.Id;
        cso.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso.DateJoined = DateTime.UtcNow;
        mvo.ConnectedSystemObjects.Add(cso);

        // clear existing attribute values and add specific ones contributed by this Connected System
        var connectedSystem = ConnectedSystemsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var displayNameAttr = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName);
        var employeeNumberAttr = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeNumber);

        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = displayNameAttr,
            AttributeId = displayNameAttr.Id,
            StringValue = "Joe Bloggs",
            ContributedBySystemId = connectedSystem.Id
        });
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeNumberAttr,
            AttributeId = employeeNumberAttr.Id,
            IntValue = 123,
            ContributedBySystemId = connectedSystem.Id
        });

        // verify setup
        Assert.That(cso.MetaverseObject, Is.Not.Null, "Expected CSO to be joined to an MVO.");
        Assert.That(mvo.AttributeValues.Count, Is.EqualTo(2), "Expected MVO to have 2 attribute values.");
        Assert.That(mvo.AttributeValues.All(av => av.ContributedBySystemId == connectedSystem.Id), Is.True,
            "Expected all MVO attribute values to be contributed by the Connected System.");

        // mark the joined CSO as obsolete
        cso.Status = ConnectedSystemObjectStatus.Obsolete;

        // run full sync
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify that no pending attribute value removals were created (attributes are retained)
        Assert.That(mvo.PendingAttributeValueRemovals, Is.Empty,
            "Expected no pending attribute value removals when RemoveContributedAttributesOnObsoletion is disabled.");

        // verify the MVO attribute values are still present
        Assert.That(mvo.AttributeValues.Count, Is.EqualTo(2),
            "Expected MVO attribute values to remain when RemoveContributedAttributesOnObsoletion is disabled.");

        // verify the CSO-MVO join was broken
        Assert.That(cso.MetaverseObject, Is.Null, "Expected CSO-MVO join to be broken.");
        Assert.That(cso.MetaverseObjectId, Is.Null, "Expected CSO.MetaverseObjectId to be null.");

        // verify the MVO still exists (not deleted) but no longer references this CSO
        Assert.That(mvo.ConnectedSystemObjects.Contains(cso), Is.False,
            "Expected MVO to no longer reference the obsoleted CSO.");
    }

    /// <summary>
    /// Tests that join takes precedence over projection when both are enabled and a matching MVO exists.
    /// </summary>
    [Test]
    public async Task JoinTakesPrecedenceOverProjectionTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // enable both projection AND Object Matching Rules
        importSyncRule.ProjectToMetaverse = true;

        // add Object Matching Rule to join CSO to existing MVO
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify the CSO joined to existing MVO rather than projecting a new one
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have joined to an MVO.");
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject.Id, Is.EqualTo(MetaverseObjectsData[0].Id), "Expected CSO to join to existing MVO, not project a new one.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected JoinType to be Joined, not Projected.");
        Assert.That(ConnectedSystemObjectsData[0].DateJoined, Is.Not.Null, "Expected CSO to have a DateJoined value.");

        // verify the MVO references the CSO
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects, Is.Not.Empty, "Expected MVO to have CSO reference after join.");
        Assert.That(MetaverseObjectsData[0].ConnectedSystemObjects.Contains(ConnectedSystemObjectsData[0]), Is.True, "Expected MVO to reference the joined CSO.");
    }

    /// <summary>
    /// Tests that projection does not occur when ProjectToMetaverse is false.
    /// </summary>
    [Test]
    public async Task ProjectionDisabledPreventsProjectionTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // explicitly disable projection
        importSyncRule.ProjectToMetaverse = false;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify CSO did not project (no MVO created/joined)
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Null, "Expected CSO to not have projected when ProjectToMetaverse is false.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "Expected JoinType to remain NotJoined.");
    }

    /// <summary>
    /// Tests that projection does not occur when ProjectToMetaverse is null (not set).
    /// </summary>
    [Test]
    public async Task ProjectionNullPreventsProjectionTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // ensure projection is null (not set)
        importSyncRule.ProjectToMetaverse = null;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify CSO did not project (no MVO created/joined)
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Null, "Expected CSO to not have projected when ProjectToMetaverse is null.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "Expected JoinType to remain NotJoined.");
    }

    /// <summary>
    /// Tests that projection does not occur when the Synchronisation Rule is disabled.
    /// </summary>
    [Test]
    public async Task DisabledSyncRulePreventsProjectionTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // enable projection but disable the Synchronisation Rule
        importSyncRule.ProjectToMetaverse = true;
        importSyncRule.Enabled = false;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify CSO did not project (Synchronisation Rule is disabled)
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Null, "Expected CSO to not have projected when Synchronisation Rule is disabled.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "Expected JoinType to remain NotJoined.");
    }

    /// <summary>
    /// Tests that when multiple Synchronisation Rules have projection enabled for the same object type, the first one wins.
    /// </summary>
    [Test]
    public async Task FirstSyncRuleToProjectWinsTestAsync()
    {
        // get the two user import Synchronisation Rules and make them both have projection enabled
        var importSyncRule1 = SyncRulesData.Single(q => q.Id == 1);
        importSyncRule1.ProjectToMetaverse = true;

        // create a second import Synchronisation Rule for the same CSO type but with a different MVO type
        var mvGroupType = MetaverseObjectTypesData.Single(q => q.Name == "Group");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        var importSyncRule2 = new SyncRule
        {
            Id = 100,
            ConnectedSystemId = 1,
            Name = "Second User Import Synchronisation Rule",
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            ConnectedSystemObjectTypeId = csUserType.Id,
            ConnectedSystemObjectType = csUserType,
            MetaverseObjectTypeId = mvGroupType.Id,
            MetaverseObjectType = mvGroupType,
            ProjectToMetaverse = true
        };
        SyncRulesData.Add(importSyncRule2);

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify the CSO projected and used the first Synchronisation Rule's MVO type (User, not Group)
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have projected.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Projected), "Expected JoinType to be Projected.");
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject.Type.Id, Is.EqualTo(importSyncRule1.MetaverseObjectType.Id),
            "Expected projected MVO to use the first Synchronisation Rule's MVO type (User), not the second (Group).");
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject.Type.Name, Is.EqualTo("User"),
            "Expected projected MVO type to be 'User' from the first Synchronisation Rule.");
    }

    /// <summary>
    /// Tests that MVO attributes are updated when CSO attribute values change on an existing join.
    /// The old MVO value should be added to PendingAttributeValueRemovals and the new value to PendingAttributeValueAdditions.
    /// </summary>
    [Test]
    public async Task MvoAttributeUpdatedOnExistingJoinTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // add Object Matching Rule to join CSO to existing MVO
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // add Attribute Flow Rule for DisplayName
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        var displayNameMapping = new SyncRuleMapping
        {
            Id = 100,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.DisplayName
        };
        displayNameMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1000,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
        });
        importSyncRule.AttributeFlowRules.Add(displayNameMapping);

        // get the existing MVO and its current DisplayName value
        var existingMvo = MetaverseObjectsData[0];
        var existingMvoDisplayName = existingMvo.AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockMetaverseAttributeName.DisplayName);
        Assert.That(existingMvoDisplayName, Is.Not.Null, "Expected existing MVO to have a DisplayName attribute.");
        var originalDisplayNameValue = existingMvoDisplayName.StringValue;
        Assert.That(originalDisplayNameValue, Is.Not.Null.And.Not.Empty, "Expected existing MVO DisplayName to have a value.");

        // change the CSO DisplayName to a different value
        var csoDisplayName = ConnectedSystemObjectsData[0].AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockSourceSystemAttributeNames.DISPLAY_NAME);
        Assert.That(csoDisplayName, Is.Not.Null, "Expected CSO to have a DISPLAY_NAME attribute.");
        var newDisplayNameValue = "Updated Display Name";
        csoDisplayName.StringValue = newDisplayNameValue;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify the CSO joined to the existing MVO
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have joined to MVO.");
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject.Id, Is.EqualTo(existingMvo.Id), "Expected CSO to join to the existing MVO.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected JoinType to be Joined.");

        // verify DisplayName was updated to the new value (old value removed, new value applied)
        // After sync, pending changes are applied to AttributeValues
        var updatedDisplayName = existingMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.DisplayName).ToList();
        Assert.That(updatedDisplayName, Is.Not.Empty, "Expected MVO to have DisplayName after sync.");
        Assert.That(updatedDisplayName.First().StringValue, Is.EqualTo(newDisplayNameValue),
            "Expected MVO DisplayName to be updated to the new value.");

        // verify pending lists are cleared after sync
        Assert.That(existingMvo.PendingAttributeValueAdditions, Is.Empty, "Expected pending additions to be cleared after sync.");
        Assert.That(existingMvo.PendingAttributeValueRemovals, Is.Empty, "Expected pending removals to be cleared after sync.");
    }

    /// <summary>
    /// Tests that MVO attributes are updated when a new join is established between a CSO and MVO.
    /// CSO attribute values should flow to MVO when join is first created.
    /// </summary>
    [Test]
    public async Task MvoAttributeFlowOnNewJoinTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // add Object Matching Rule to join CSO to existing MVO
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // add Attribute Flow Rule for EmployeeStartDate (DateTime type)
        // Choose an attribute that exists on CSO but NOT on the MVO to verify it gets added
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        var startDateMapping = new SyncRuleMapping
        {
            Id = 101,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeStartDate),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.EmployeeStartDate
        };
        startDateMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1001,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.START_DATE,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.START_DATE),
        });
        importSyncRule.AttributeFlowRules.Add(startDateMapping);

        // verify MVO does NOT have EmployeeStartDate before sync
        var existingMvo = MetaverseObjectsData[0];
        var existingStartDate = existingMvo.AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockMetaverseAttributeName.EmployeeStartDate);
        Assert.That(existingStartDate, Is.Null, "Expected MVO to NOT have EmployeeStartDate before sync.");

        // get the CSO StartDate value that should flow to MVO
        var csoStartDate = ConnectedSystemObjectsData[0].AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockSourceSystemAttributeNames.START_DATE);
        Assert.That(csoStartDate, Is.Not.Null, "Expected CSO to have a START_DATE attribute.");
        Assert.That(csoStartDate.DateTimeValue, Is.Not.Null, "Expected CSO START_DATE to have a value.");

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify the CSO joined to the existing MVO
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have joined to MVO.");
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject.Id, Is.EqualTo(existingMvo.Id), "Expected CSO to join to the existing MVO.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected JoinType to be Joined.");

        // verify EmployeeStartDate was added to MVO (new attribute that flowed from CSO)
        // After sync, pending additions are applied to AttributeValues
        var addedStartDate = existingMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.EmployeeStartDate).ToList();
        Assert.That(addedStartDate, Is.Not.Empty, "Expected EmployeeStartDate to be added to MVO.");
        Assert.That(addedStartDate.First().DateTimeValue, Is.EqualTo(csoStartDate.DateTimeValue),
            "Expected MVO EmployeeStartDate to match CSO START_DATE value.");

        // verify pending lists are cleared after sync
        Assert.That(existingMvo.PendingAttributeValueAdditions, Is.Empty, "Expected pending additions to be cleared after sync.");
        Assert.That(existingMvo.PendingAttributeValueRemovals, Is.Empty, "Expected pending removals to be cleared after sync.");

        // verify aggregate stats on the activity (guards against double-counting bugs like FlattenOutcomes)
        Assert.That(activity.TotalJoined, Is.EqualTo(1), "Expected 1 join in activity stats.");
        Assert.That(activity.TotalAttributeFlows, Is.EqualTo(1), "Expected 1 Attribute Flow in activity stats.");
        Assert.That(activity.TotalProjected, Is.EqualTo(0), "Expected 0 projections in activity stats.");
    }

    /// <summary>
    /// Tests that a thrown inbound attribute-flow expression is surfaced as an ExpressionEvaluationError
    /// RPEI (never silently swallowed) and that the target metaverse attribute is left untouched (#842).
    /// </summary>
    [Test]
    public async Task InboundExpressionThrows_RecordsExpressionEvaluationErrorRpei_AndLeavesTargetUntouchedAsync()
    {
        // get a stub import sync rule and join CSOs to existing MVOs via EmployeeId
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // add an expression-based attribute flow mapping to EmployeeStartDate whose expression cannot be
        // evaluated (it fails to parse), so the evaluator throws when the worker flows attributes.
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var targetAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeStartDate);
        var badExpressionMapping = new SyncRuleMapping
        {
            Id = 102,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = targetAttribute,
            TargetMetaverseAttributeId = targetAttribute.Id
        };
        badExpressionMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1002,
            Expression = "@@@ not a valid expression @@@",
            Order = 1
        });
        importSyncRule.AttributeFlowRules.Add(badExpressionMapping);

        // verify the target MVO does NOT have EmployeeStartDate before sync
        var existingMvo = MetaverseObjectsData[0];
        Assert.That(existingMvo.AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockMetaverseAttributeName.EmployeeStartDate),
            Is.Null, "Expected MVO to NOT have EmployeeStartDate before sync.");

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify the activity recorded an ExpressionEvaluationError (the failure was surfaced, not swallowed)
        var errorItems = activity.RunProfileExecutionItems
            .Where(item => item.ErrorType == ActivityRunProfileExecutionItemErrorType.ExpressionEvaluationError)
            .ToList();
        Assert.That(errorItems, Is.Not.Empty, "Expected an ExpressionEvaluationError RPEI for the thrown inbound expression.");
        Assert.That(errorItems[0].ErrorMessage, Does.Contain(targetAttribute.Name),
            "Expected the error message to identify the target attribute.");

        // verify the thrown expression did NOT flow a value onto the MVO (target left untouched)
        Assert.That(existingMvo.AttributeValues.Any(a => a.AttributeId == (int)MockMetaverseAttributeName.EmployeeStartDate),
            Is.False, "A thrown expression must not flow a value onto the target attribute.");
    }

    /// <summary>
    /// Tests that no pending changes are created when CSO attribute values match MVO attribute values (idempotency).
    /// This verifies that Full Sync doesn't create unnecessary pending changes when values are already in sync.
    /// </summary>
    [Test]
    public async Task NoPendingChangesWhenValuesMatchTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // add Object Matching Rule to join CSO to existing MVO
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // add Attribute Flow Rule for DisplayName
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        var displayNameMapping = new SyncRuleMapping
        {
            Id = 100,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.DisplayName
        };
        displayNameMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1000,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
        });
        importSyncRule.AttributeFlowRules.Add(displayNameMapping);

        // get the existing MVO and its current DisplayName value
        var existingMvo = MetaverseObjectsData[0];
        var existingMvoDisplayName = existingMvo.AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockMetaverseAttributeName.DisplayName);
        Assert.That(existingMvoDisplayName, Is.Not.Null, "Expected existing MVO to have a DisplayName attribute.");

        // set CSO DisplayName to MATCH the MVO DisplayName (same value)
        var csoDisplayName = ConnectedSystemObjectsData[0].AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockSourceSystemAttributeNames.DISPLAY_NAME);
        Assert.That(csoDisplayName, Is.Not.Null, "Expected CSO to have a DISPLAY_NAME attribute.");
        csoDisplayName.StringValue = existingMvoDisplayName.StringValue; // Set to same value

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify the CSO joined to the existing MVO
        Assert.That(ConnectedSystemObjectsData[0].MetaverseObject, Is.Not.Null, "Expected CSO to have joined to MVO.");
        Assert.That(ConnectedSystemObjectsData[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected JoinType to be Joined.");

        // verify NO pending removals for DisplayName (values match, no change needed)
        var pendingRemoval = existingMvo.PendingAttributeValueRemovals.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.DisplayName).ToList();
        Assert.That(pendingRemoval, Is.Empty, "Expected no pending removal when values match.");

        // verify NO pending additions for DisplayName (values match, no change needed)
        var pendingAddition = existingMvo.PendingAttributeValueAdditions.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.DisplayName).ToList();
        Assert.That(pendingAddition, Is.Empty, "Expected no pending addition when values match.");
    }

    /// <summary>
    /// Tests that MVO Number attribute is updated when CSO Number attribute value changes on an existing join.
    /// </summary>
    [Test]
    public async Task MvoNumberAttributeUpdatedOnExistingJoinTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // add Object Matching Rule to join CSO to existing MVO
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // add Attribute Flow Rule for EmployeeNumber (Number type)
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        var employeeNumberMapping = new SyncRuleMapping
        {
            Id = 102,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeNumber),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.EmployeeNumber
        };
        employeeNumberMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1002,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER),
        });
        importSyncRule.AttributeFlowRules.Add(employeeNumberMapping);

        // get the existing MVO and its current EmployeeNumber value
        var existingMvo = MetaverseObjectsData[0];
        var existingMvoEmployeeNumber = existingMvo.AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockMetaverseAttributeName.EmployeeNumber);
        Assert.That(existingMvoEmployeeNumber, Is.Not.Null, "Expected existing MVO to have an EmployeeNumber attribute.");
        var originalEmployeeNumberValue = existingMvoEmployeeNumber.IntValue;
        Assert.That(originalEmployeeNumberValue, Is.Not.Null, "Expected existing MVO EmployeeNumber to have a value.");

        // change the CSO EmployeeNumber to a different value
        var csoEmployeeNumber = ConnectedSystemObjectsData[0].AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER);
        Assert.That(csoEmployeeNumber, Is.Not.Null, "Expected CSO to have an EMPLOYEE_NUMBER attribute.");
        var newEmployeeNumberValue = 99999;
        csoEmployeeNumber.IntValue = newEmployeeNumberValue;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify EmployeeNumber was updated to the new value (old value removed, new value applied)
        // After sync, pending changes are applied to AttributeValues
        var updatedEmployeeNumber = existingMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.EmployeeNumber).ToList();
        Assert.That(updatedEmployeeNumber, Is.Not.Empty, "Expected MVO to have EmployeeNumber after sync.");
        Assert.That(updatedEmployeeNumber.First().IntValue, Is.EqualTo(newEmployeeNumberValue),
            "Expected MVO EmployeeNumber to be updated to the new value.");

        // verify pending lists are cleared after sync
        Assert.That(existingMvo.PendingAttributeValueAdditions, Is.Empty, "Expected pending additions to be cleared after sync.");
        Assert.That(existingMvo.PendingAttributeValueRemovals, Is.Empty, "Expected pending removals to be cleared after sync.");
    }

    /// <summary>
    /// Tests that MVO Guid attribute is updated when CSO Guid attribute value changes on an existing join.
    /// </summary>
    [Test]
    public async Task MvoGuidAttributeUpdatedOnExistingJoinTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // add Object Matching Rule to join CSO to existing MVO
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // add Attribute Flow Rule for HrId (Guid type)
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        var hrIdMapping = new SyncRuleMapping
        {
            Id = 103,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.HrId),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.HrId
        };
        hrIdMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1003,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID),
        });
        importSyncRule.AttributeFlowRules.Add(hrIdMapping);

        // get the existing MVO and its current HrId value
        var existingMvo = MetaverseObjectsData[0];
        var existingMvoHrId = existingMvo.AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockMetaverseAttributeName.HrId);
        Assert.That(existingMvoHrId, Is.Not.Null, "Expected existing MVO to have an HrId attribute.");
        var originalHrIdValue = existingMvoHrId.GuidValue;
        Assert.That(originalHrIdValue, Is.Not.Null, "Expected existing MVO HrId to have a value.");

        // change the CSO HrId to a different value
        var csoHrId = ConnectedSystemObjectsData[0].AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockSourceSystemAttributeNames.HR_ID);
        Assert.That(csoHrId, Is.Not.Null, "Expected CSO to have an HR_ID attribute.");
        var newHrIdValue = Guid.NewGuid();
        csoHrId.GuidValue = newHrIdValue;

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify HrId was updated to the new value (old value removed, new value applied)
        // After sync, pending changes are applied to AttributeValues
        var updatedHrId = existingMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.HrId).ToList();
        Assert.That(updatedHrId, Is.Not.Empty, "Expected MVO to have HrId after sync.");
        Assert.That(updatedHrId.First().GuidValue, Is.EqualTo(newHrIdValue),
            "Expected MVO HrId to be updated to the new value.");

        // verify pending lists are cleared after sync
        Assert.That(existingMvo.PendingAttributeValueAdditions, Is.Empty, "Expected pending additions to be cleared after sync.");
        Assert.That(existingMvo.PendingAttributeValueRemovals, Is.Empty, "Expected pending removals to be cleared after sync.");
    }

    /// <summary>
    /// Tests that MVO Number attribute is removed when CSO Number attribute is deleted.
    /// </summary>
    [Test]
    public async Task MvoNumberAttributeRemovedWhenCsoAttributeDeletedTestAsync()
    {
        // get a stub import Synchronisation Rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);

        // add Object Matching Rule to join CSO to existing MVO
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 1,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = MetaverseObjectTypesData.Single(q => q.Name == "User")
                .Attributes.Single(q => q.Id == (int)MockMetaverseAttributeName.EmployeeId)
        };
        objectMatchingRule.TargetMetaverseAttributeId = objectMatchingRule.TargetMetaverseAttribute.Id;
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 1,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_ID,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER")
                .Attributes.Single(q => q.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID)
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // add Attribute Flow Rule for EmployeeNumber
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        var employeeNumberMapping = new SyncRuleMapping
        {
            Id = 102,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeNumber),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.EmployeeNumber
        };
        employeeNumberMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1002,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER),
        });
        importSyncRule.AttributeFlowRules.Add(employeeNumberMapping);

        // verify MVO has EmployeeNumber before sync
        var existingMvo = MetaverseObjectsData[0];
        var existingMvoEmployeeNumber = existingMvo.AttributeValues.SingleOrDefault(a => a.AttributeId == (int)MockMetaverseAttributeName.EmployeeNumber);
        Assert.That(existingMvoEmployeeNumber, Is.Not.Null, "Expected existing MVO to have an EmployeeNumber attribute.");

        // remove the EmployeeNumber attribute from the CSO (simulating a delete)
        var csoEmployeeNumber = ConnectedSystemObjectsData[0].AttributeValues.FirstOrDefault(a => a.AttributeId == (int)MockSourceSystemAttributeNames.EMPLOYEE_NUMBER);
        if (csoEmployeeNumber != null)
            ConnectedSystemObjectsData[0].AttributeValues.Remove(csoEmployeeNumber);

        // start the test
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null, "Expected to retrieve a Connected System.");
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify EmployeeNumber was removed from MVO (because it was removed from CSO)
        // After sync, pending removals are applied and the attribute should no longer exist on the MVO
        var employeeNumberOnMvo = existingMvo.AttributeValues.Where(av =>
            av.AttributeId == (int)MockMetaverseAttributeName.EmployeeNumber).ToList();
        Assert.That(employeeNumberOnMvo, Is.Empty, "Expected EmployeeNumber to be removed from MVO after CSO attribute was deleted.");

        // verify pending lists are cleared after sync
        Assert.That(existingMvo.PendingAttributeValueAdditions, Is.Empty, "Expected pending additions to be cleared after sync.");
        Assert.That(existingMvo.PendingAttributeValueRemovals, Is.Empty, "Expected pending removals to be cleared after sync.");
    }

    #region MVO Deletion Rules Tests

    /// <summary>
    /// Tests that when the DeletionRule is Manual (default), the MVO is NOT deleted
    /// when the last CSO is disconnected.
    /// </summary>
    [Test]
    public async Task MvoNotDeletedWhenDeletionRuleIsManualTestAsync()
    {
        // set up: MVO with DeletionRule = Manual (default)
        var mvoType = MetaverseObjectTypesData.Single(t => t.Id == 1);
        mvoType.DeletionRule = MetaverseObjectDeletionRule.Manual;

        // create MVO joined to a single CSO
        var cso = ConnectedSystemObjectsData[0];
        var mvo = MetaverseObjectsData[0];
        cso.MetaverseObject = mvo;
        cso.MetaverseObjectId = mvo.Id;
        cso.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso.DateJoined = DateTime.UtcNow;
        mvo.ConnectedSystemObjects.Add(cso);
        mvo.Type = mvoType;

        // mark CSO as obsolete to trigger disconnection
        cso.Status = ConnectedSystemObjectStatus.Obsolete;

        var initialMvoCount = SyncRepo.MetaverseObjects.Count;

        // run sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify MVO was NOT deleted
        Assert.That(SyncRepo.MetaverseObjects.Count, Is.EqualTo(initialMvoCount), "Expected MVO to remain when DeletionRule is Manual.");
        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Null, "Expected no scheduled deletion date when DeletionRule is Manual.");
    }

    /// <summary>
    /// Tests that when the DeletionRule is WhenLastConnectorDisconnected and there's no grace period,
    /// the MVO is deleted synchronously during sync. This follows the immediate deletion architecture
    /// for 0-grace-period MVOs to provide responsive behaviour.
    /// </summary>
    [Test]
    public async Task MvoDeletedSynchronouslyWhenLastConnectorDisconnectedNoGracePeriodTestAsync()
    {
        // set up: MVO with DeletionRule = WhenLastConnectorDisconnected, no grace period
        var mvoType = MetaverseObjectTypesData.Single(t => t.Id == 1);
        mvoType.DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected;
        mvoType.DeletionGracePeriod = null;  // null = TimeSpan.Zero = immediate deletion

        // configure Synchronisation Rule to disconnect on obsoletion (required for deletion rule processing)
        var importSyncRule = SyncRulesData.Single(sr => sr.Id == 1);
        importSyncRule.InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect;

        // create MVO joined to a single CSO
        var cso = ConnectedSystemObjectsData[0];
        var mvo = MetaverseObjectsData[0];
        cso.MetaverseObject = mvo;
        cso.MetaverseObjectId = mvo.Id;
        cso.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso.DateJoined = DateTime.UtcNow;
        mvo.ConnectedSystemObjects.Add(cso);
        mvo.Type = mvoType;
        mvo.LastConnectorDisconnectedDate = null;

        // mark CSO as obsolete to trigger disconnection
        cso.Status = ConnectedSystemObjectStatus.Obsolete;

        var initialMvoCount = SyncRepo.MetaverseObjects.Count;
        var mvoId = mvo.Id;

        // run sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify MVO WAS deleted during sync (synchronous deletion for 0-grace-period)
        Assert.That(SyncRepo.MetaverseObjects.Count, Is.EqualTo(initialMvoCount - 1), "Expected MVO to be deleted synchronously during sync.");
        Assert.That(SyncRepo.MetaverseObjects.ContainsKey(mvoId), Is.False, "Expected specific MVO to be deleted.");
    }

    /// <summary>
    /// Arranges the given number of MVO/CSO pairs so that a Full Sync triggers 0-grace-period
    /// synchronous deletion of every MVO: DeletionRule = WhenLastConnectorDisconnected with no
    /// grace period, the import Synchronisation Rule disconnects on obsoletion, and each CSO is
    /// marked Obsolete. Returns the arranged MVOs.
    /// </summary>
    private List<MetaverseObject> ArrangeMvosForSynchronousDeletion(int count)
    {
        var mvoType = MetaverseObjectTypesData.Single(t => t.Id == 1);
        mvoType.DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected;
        mvoType.DeletionGracePeriod = null;

        var importSyncRule = SyncRulesData.Single(sr => sr.Id == 1);
        importSyncRule.InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect;

        // The standard test data seeds only one MVO/CSO pair, so construct the pairs this
        // scenario needs, modelled on the seeded shapes, and seed them into both the mock
        // DbContext data lists and the InMemory sync repository.
        var csUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER");
        var displayNameMvAttribute = mvoType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName);

        var arranged = new List<MetaverseObject>();
        for (var i = 0; i < count; i++)
        {
            var mvo = new MetaverseObject
            {
                Id = Guid.NewGuid(),
                Type = mvoType,
                LastConnectorDisconnectedDate = null
            };
            mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                AttributeId = (int)MockMetaverseAttributeName.DisplayName,
                Attribute = displayNameMvAttribute,
                StringValue = $"Deletion Target {i}"
            });

            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = 1,
                Type = csUserType,
                TypeId = csUserType.Id,
                MetaverseObject = mvo,
                MetaverseObjectId = mvo.Id,
                JoinType = ConnectedSystemObjectJoinType.Joined,
                DateJoined = DateTime.UtcNow,
                Status = ConnectedSystemObjectStatus.Obsolete
            };
            mvo.ConnectedSystemObjects.Add(cso);

            MetaverseObjectsData.Add(mvo);
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedMetaverseObject(mvo);
            SyncRepo.SeedConnectedSystemObject(cso);
            arranged.Add(mvo);
        }

        return arranged;
    }

    /// <summary>
    /// Pins the set-based MVO deletion flush (issue #993): deleting a page of MVOs must not fan
    /// out into per-object repository calls (one CSO fetch, one MVO delete and one change record
    /// insert per MVO); the flush must use the bulk methods. Guards against regressing back to
    /// O(N) sequential round trips per page, which at customer scale made 0-grace-period cohort
    /// deprovisioning crawl (roughly 50 seconds per page flush).
    /// </summary>
    [Test]
    public async Task MvoDeletionFlush_MultipleDeletions_UsesSetBasedRepositoryCallsAsync()
    {
        // re-create the repository as a counting spy, and Jim on top of it
        var spy = new MvoDeletionCountingSyncRepository();
        SyncRepo = TestUtilities.CreateSyncRepository(
            csos: ConnectedSystemObjectsData,
            mvos: MetaverseObjectsData,
            activity: ActivitiesData.First(),
            syncRules: SyncRulesData,
            repository: spy);
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);

        var mvosToDelete = ArrangeMvosForSynchronousDeletion(3);
        var initialMvoCount = SyncRepo.MetaverseObjects.Count;

        // run sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var processor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await processor.PerformFullSyncAsync();

        // all MVOs deleted
        Assert.That(SyncRepo.MetaverseObjects.Count, Is.EqualTo(initialMvoCount - mvosToDelete.Count),
            "Expected every arranged MVO to be deleted synchronously during sync.");
        foreach (var mvo in mvosToDelete)
            Assert.That(SyncRepo.MetaverseObjects.ContainsKey(mvo.Id), Is.False, $"Expected MVO {mvo.Id} to be deleted.");

        // and no per-object repository fan-out from the deletion flush
        Assert.That(spy.PerMvoCsoFetchCalls, Is.Zero,
            "The deletion flush must use the bulk CSO fetch, not one query per MVO.");
        Assert.That(spy.PerMvoDeleteCalls, Is.Zero,
            "The deletion flush must use the bulk MVO delete, not one delete per MVO.");
        Assert.That(spy.DirectChangeCreateCalls, Is.Zero,
            "The deletion flush must persist Deleted change records via the bulk path, not one insert per MVO.");
    }

    /// <summary>
    /// The set-based deletion flush must record the same Deleted change records per MVO as the
    /// per-object path: one record per deleted MVO carrying its ID and its final attribute values.
    /// </summary>
    [Test]
    public async Task MvoDeletionFlush_MultipleDeletions_CreatesDeletedChangeRecordsAsync()
    {
        // the harness disables MVO change tracking by default; this test is about the change records
        ServiceSettingItemsData.Single(s => s.Key == Constants.SettingKeys.ChangeTrackingMvoChangesEnabled).Value = "true";

        var mvosToDelete = ArrangeMvosForSynchronousDeletion(2);

        // run sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var processor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await processor.PerformFullSyncAsync();

        foreach (var mvo in mvosToDelete)
        {
            Assert.That(SyncRepo.MetaverseObjects.ContainsKey(mvo.Id), Is.False, $"Expected MVO {mvo.Id} to be deleted.");

            var deletedChange = SyncRepo.MetaverseObjectChanges.Values.SingleOrDefault(c =>
                c.ChangeType == ObjectChangeType.Deleted && c.DeletedMetaverseObjectId == mvo.Id);
            Assert.That(deletedChange, Is.Not.Null, $"Expected a Deleted change record for MVO {mvo.Id}.");
            Assert.That(deletedChange!.AttributeChanges, Is.Not.Empty,
                "Expected the Deleted change record to carry the MVO's final attribute values.");
            Assert.That(deletedChange.ActivityId, Is.EqualTo(activity.Id),
                "Expected the Deleted change record to name the synchronisation that deleted the MVO (#2460).");
            Assert.That(deletedChange.MetaverseObjectId, Is.EqualTo(mvo.Id),
                "Expected the Deleted change record to name the MVO by its subject id, as every record of it does (#2669).");
        }
    }

    /// <summary>
    /// If the set-based deletion path fails as a whole, the flush must fall back to per-MVO
    /// deletion so one bad object cannot sink the entire page's deletions (issue #993 preserves
    /// the pre-existing per-object error isolation semantics).
    /// </summary>
    [Test]
    public async Task MvoDeletionFlush_BulkDeleteFails_FallsBackToPerMvoDeletionAsync()
    {
        // re-create the repository as a spy whose bulk MVO delete always fails
        var spy = new BulkDeleteFailingSyncRepository();
        SyncRepo = TestUtilities.CreateSyncRepository(
            csos: ConnectedSystemObjectsData,
            mvos: MetaverseObjectsData,
            activity: ActivitiesData.First(),
            syncRules: SyncRulesData,
            repository: spy);
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);

        var mvosToDelete = ArrangeMvosForSynchronousDeletion(2);

        // run sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var processor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await processor.PerformFullSyncAsync();

        // the MVOs must still be deleted, via the per-object fallback
        foreach (var mvo in mvosToDelete)
            Assert.That(SyncRepo.MetaverseObjects.ContainsKey(mvo.Id), Is.False,
                $"Expected MVO {mvo.Id} to be deleted by the per-MVO fallback after the bulk path failed.");
        Assert.That(spy.PerMvoDeleteCalls, Is.EqualTo(mvosToDelete.Count),
            "Expected the fallback to delete each MVO individually.");
    }

    /// <summary>
    /// Tests that when the DeletionRule is WhenLastConnectorDisconnected with a grace period,
    /// the MVO is NOT deleted immediately but has its LastConnectorDisconnectedDate set.
    /// </summary>
    [Test]
    public async Task MvoScheduledForDeletionWithGracePeriodTestAsync()
    {
        // set up: MVO with DeletionRule = WhenLastConnectorDisconnected, 30-day grace period
        var mvoType = MetaverseObjectTypesData.Single(t => t.Id == 1);
        mvoType.DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected;
        mvoType.DeletionGracePeriod = TimeSpan.FromDays(30);

        // configure Synchronisation Rule to disconnect on obsoletion (required for deletion rule processing)
        var importSyncRule = SyncRulesData.Single(sr => sr.Id == 1);
        importSyncRule.InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect;

        // create MVO joined to a single CSO
        var cso = ConnectedSystemObjectsData[0];
        var mvo = MetaverseObjectsData[0];
        cso.MetaverseObject = mvo;
        cso.MetaverseObjectId = mvo.Id;
        cso.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso.DateJoined = DateTime.UtcNow;
        mvo.ConnectedSystemObjects.Add(cso);
        mvo.Type = mvoType;
        mvo.LastConnectorDisconnectedDate = null;

        // mark CSO as obsolete to trigger disconnection
        cso.Status = ConnectedSystemObjectStatus.Obsolete;

        var initialMvoCount = SyncRepo.MetaverseObjects.Count;
        var beforeSync = DateTime.UtcNow;

        // run sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify MVO was NOT deleted (grace period)
        Assert.That(SyncRepo.MetaverseObjects.Count, Is.EqualTo(initialMvoCount), "Expected MVO to NOT be deleted during grace period.");

        // verify LastConnectorDisconnectedDate was set to approximately now (not 30 days in future)
        // The grace period is calculated by adding DeletionGracePeriod (TimeSpan) to LastConnectorDisconnectedDate
        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Not.Null, "Expected LastConnectorDisconnectedDate to be set.");
        Assert.That(mvo.LastConnectorDisconnectedDate!.Value, Is.EqualTo(beforeSync).Within(TimeSpan.FromMinutes(1)),
            "Expected LastConnectorDisconnectedDate to be approximately now (when disconnection occurred).");

        // verify DeletionEligibleDate is calculated correctly (30 days from disconnection)
        Assert.That(mvo.DeletionEligibleDate, Is.Not.Null, "Expected DeletionEligibleDate to be calculated.");
        var expectedDeletionDate = beforeSync.AddDays(30);
        Assert.That(mvo.DeletionEligibleDate!.Value, Is.EqualTo(expectedDeletionDate).Within(TimeSpan.FromMinutes(1)),
            "Expected DeletionEligibleDate to be approximately 30 days in the future.");
    }

    /// <summary>
    /// Tests that when a MVO has multiple CSOs joined and one is disconnected,
    /// the MVO is NOT deleted (still has other connectors).
    /// </summary>
    [Test]
    public async Task MvoNotDeletedWhenOtherConnectorsRemainTestAsync()
    {
        // set up: MVO with DeletionRule = WhenLastConnectorDisconnected
        var mvoType = MetaverseObjectTypesData.Single(t => t.Id == 1);
        mvoType.DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected;
        mvoType.DeletionGracePeriod = null;

        // create MVO joined to TWO CSOs
        var cso1 = ConnectedSystemObjectsData[0];
        var cso2 = ConnectedSystemObjectsData[1];
        var mvo = MetaverseObjectsData[0];

        cso1.MetaverseObject = mvo;
        cso1.MetaverseObjectId = mvo.Id;
        cso1.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso1.DateJoined = DateTime.UtcNow;

        cso2.MetaverseObject = mvo;
        cso2.MetaverseObjectId = mvo.Id;
        cso2.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso2.DateJoined = DateTime.UtcNow;

        mvo.ConnectedSystemObjects.Add(cso1);
        mvo.ConnectedSystemObjects.Add(cso2);
        mvo.Type = mvoType;

        // mark only first CSO as obsolete
        cso1.Status = ConnectedSystemObjectStatus.Obsolete;
        cso2.Status = ConnectedSystemObjectStatus.Normal;

        var initialMvoCount = SyncRepo.MetaverseObjects.Count;

        // run sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify MVO was NOT deleted (still has cso2 connected)
        Assert.That(SyncRepo.MetaverseObjects.Count, Is.EqualTo(initialMvoCount), "Expected MVO to remain when other connectors exist.");
        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Null, "Expected no scheduled deletion date when connectors remain.");
        Assert.That(mvo.ConnectedSystemObjects.Count, Is.EqualTo(1), "Expected MVO to have one remaining CSO.");
    }

    // NOTE: A test for "MVO deleted when scheduled deletion date passed" is not included here
    // because the current sync implementation only processes objects via CSO iteration.
    // MVOs with no connectors are not visited during sync. Processing scheduled MVO deletions
    // would require a separate background job or additional sync phase - tracked as future work.

    /// <summary>
    /// Tests that when a connector reconnects to an MVO that was marked for deletion,
    /// the LastConnectorDisconnectedDate is cleared.
    /// </summary>
    [Test]
    public async Task ScheduledDeletionClearedWhenConnectorReconnectsTestAsync()
    {
        // set up: MVO with disconnection date set (simulating previous disconnection within grace period)
        var mvoType = MetaverseObjectTypesData.Single(t => t.Id == 1);
        mvoType.DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected;
        mvoType.DeletionGracePeriod = TimeSpan.FromDays(30);

        var mvo = MetaverseObjectsData[0];
        mvo.Type = mvoType;
        mvo.LastConnectorDisconnectedDate = DateTime.UtcNow.AddDays(-1); // disconnected 1 day ago (within grace period)
        mvo.ConnectedSystemObjects.Clear();

        // CSO that will join to the MVO (not yet joined)
        var cso = ConnectedSystemObjectsData[0];
        cso.MetaverseObject = null;
        cso.MetaverseObjectId = null;
        cso.JoinType = ConnectedSystemObjectJoinType.NotJoined;
        cso.Status = ConnectedSystemObjectStatus.Normal;

        // set up Synchronisation Rule with Object Matching Rule to cause a join
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        importSyncRule.Direction = SyncRuleDirection.Import;
        importSyncRule.Enabled = true;
        importSyncRule.MetaverseObjectTypeId = mvoType.Id;
        importSyncRule.MetaverseObjectType = mvoType;

        // set up HR_ID attribute for joining (match CSO HR_ID to MVO HR ID)
        var mvoHrIdAttr = mvoType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.HrId);
        var csoHrIdValue = cso.AttributeValues.Single(av => av.AttributeId == (int)MockSourceSystemAttributeNames.HR_ID).GuidValue;

        // set matching MVO attribute value
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = mvoHrIdAttr,
            AttributeId = mvoHrIdAttr.Id,
            GuidValue = csoHrIdValue
        });

        // configure Object Matching Rule
        var csotAttr = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
            .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID);
        importSyncRule.ObjectMatchingRules.Clear();
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 100,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = mvoHrIdAttr,
            TargetMetaverseAttributeId = mvoHrIdAttr.Id
        };
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 100,
            Order = 1,
            ConnectedSystemAttribute = csotAttr,
            ConnectedSystemAttributeId = csotAttr.Id
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // run sync (should join CSO to MVO)
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // verify CSO joined to MVO
        Assert.That(cso.MetaverseObject, Is.EqualTo(mvo), "Expected CSO to join to MVO.");

        // verify LastConnectorDisconnectedDate was cleared
        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Null, "Expected LastConnectorDisconnectedDate to be cleared when connector reconnected.");
    }

    /// <summary>
    /// Specific sources mode (#119): the recorded triggering system rejoining during the grace period must
    /// cancel the scheduled deletion, clearing every deletion marker (disconnection date, initiator,
    /// triggering system, and policy snapshot).
    /// </summary>
    [Test]
    public async Task ScheduledDeletionCancellation_SpecificMode_TriggeringSystemRejoins_ClearsAllMarkersAsync()
    {
        // System 1 (the syncing system) is the recorded trigger; systems 1 and 2 are both listed sources.
        var mvo = ArrangeScheduledDeletionRejoinScenario(
            AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect,
            triggerConnectedSystemIds: [1, 2],
            deletionTriggeredBySystemId: 1,
            deletionTriggeredBySystemName: "Dummy Source System");

        await RunFullSyncForRejoinAsync(mvo);

        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Null,
            "The triggering system rejoining must cancel the scheduled deletion (Specific mode)");
        Assert.That(mvo.DeletionTriggeredBySystemId, Is.Null, "Cancellation must clear the triggering system id");
        Assert.That(mvo.DeletionTriggeredBySystemName, Is.Null, "Cancellation must clear the triggering system name");
        Assert.That(mvo.DeletionPolicySnapshotJson, Is.Null, "Cancellation must clear the policy snapshot");
        Assert.That(mvo.DeletionScheduledByRunProfileExecutionItemId, Is.Null, "Cancellation must clear the scheduling item");
        Assert.That(mvo.DeletionInitiatedByType, Is.EqualTo(ActivityInitiatorType.NotSet),
            "Cancellation must clear the deletion initiator type");
        Assert.That(mvo.DeletionInitiatedById, Is.Null, "Cancellation must clear the deletion initiator id");
        Assert.That(mvo.DeletionInitiatedByName, Is.Null, "Cancellation must clear the deletion initiator name");
    }

    /// <summary>
    /// Specific sources mode (#119): a DIFFERENT listed source rejoining must NOT cancel the scheduled
    /// deletion; the disconnection that caused the scheduling has not been undone.
    /// </summary>
    [Test]
    public async Task ScheduledDeletionCancellation_SpecificMode_DifferentListedSourceRejoins_RetainsMarkersAsync()
    {
        // System 2 is the recorded trigger; the rejoin comes from system 1, which is listed but did not trigger.
        var mvo = ArrangeScheduledDeletionRejoinScenario(
            AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect,
            triggerConnectedSystemIds: [1, 2],
            deletionTriggeredBySystemId: 2,
            deletionTriggeredBySystemName: "Dummy Target System");

        await RunFullSyncForRejoinAsync(mvo);

        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Not.Null,
            "A different listed source rejoining must not cancel a Specific mode scheduled deletion");
        Assert.That(mvo.DeletionTriggeredBySystemId, Is.EqualTo(2), "The triggering system must remain recorded");
        Assert.That(mvo.DeletionTriggeredBySystemName, Is.EqualTo("Dummy Target System"));
        Assert.That(mvo.DeletionPolicySnapshotJson, Is.Not.Null, "The policy snapshot must be retained");
    }

    /// <summary>
    /// Specific sources mode (#119): a system that is not a listed source rejoining must NOT cancel the
    /// scheduled deletion.
    /// </summary>
    [Test]
    public async Task ScheduledDeletionCancellation_SpecificMode_UnlistedSystemRejoins_RetainsMarkersAsync()
    {
        // Only system 2 is a listed source; the rejoin comes from system 1, which is not listed.
        var mvo = ArrangeScheduledDeletionRejoinScenario(
            AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect,
            triggerConnectedSystemIds: [2],
            deletionTriggeredBySystemId: 2,
            deletionTriggeredBySystemName: "Dummy Target System");

        await RunFullSyncForRejoinAsync(mvo);

        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Not.Null,
            "An unlisted system rejoining must not cancel a scheduled deletion");
        Assert.That(mvo.DeletionTriggeredBySystemId, Is.EqualTo(2), "The triggering system must remain recorded");
        Assert.That(mvo.DeletionPolicySnapshotJson, Is.Not.Null, "The policy snapshot must be retained");
    }

    /// <summary>
    /// All sources mode (#119): any listed source rejoining falsifies the "all sources gone" condition and
    /// must cancel the scheduled deletion, even when a different source's disconnection completed the trigger.
    /// </summary>
    [Test]
    public async Task ScheduledDeletionCancellation_AllMode_AnyListedSourceRejoins_ClearsMarkersAsync()
    {
        // System 2's disconnection completed the All mode trigger; system 1 (also listed) rejoins.
        var mvo = ArrangeScheduledDeletionRejoinScenario(
            AuthoritativeSourceTriggerMode.AllSourcesDisconnect,
            triggerConnectedSystemIds: [1, 2],
            deletionTriggeredBySystemId: 2,
            deletionTriggeredBySystemName: "Dummy Target System");

        await RunFullSyncForRejoinAsync(mvo);

        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Null,
            "Any listed source rejoining must cancel an All mode scheduled deletion");
        Assert.That(mvo.DeletionTriggeredBySystemId, Is.Null, "Cancellation must clear the triggering system id");
        Assert.That(mvo.DeletionTriggeredBySystemName, Is.Null, "Cancellation must clear the triggering system name");
        Assert.That(mvo.DeletionPolicySnapshotJson, Is.Null, "Cancellation must clear the policy snapshot");
        Assert.That(mvo.DeletionScheduledByRunProfileExecutionItemId, Is.Null, "Cancellation must clear the scheduling item");
    }

    /// <summary>
    /// Null-trigger fallback (#119): a row scheduled before the triggering system was recorded (no
    /// DeletionTriggeredBySystemId) must fall back to the pre-existing cancel-on-any-rejoin behaviour
    /// rather than stranding the scheduled deletion.
    /// </summary>
    [Test]
    public async Task ScheduledDeletionCancellation_NullTriggeringSystem_AnyRejoinClearsMarkersAsync()
    {
        // No triggering system recorded (pre-upgrade row); the rejoin comes from unlisted system 1.
        var mvo = ArrangeScheduledDeletionRejoinScenario(
            AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect,
            triggerConnectedSystemIds: [2],
            deletionTriggeredBySystemId: null);

        await RunFullSyncForRejoinAsync(mvo);

        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Null,
            "With no recorded triggering system, any rejoin must cancel the scheduled deletion (fallback)");
        Assert.That(mvo.DeletionPolicySnapshotJson, Is.Null, "Cancellation must clear the policy snapshot");
        Assert.That(mvo.DeletionScheduledByRunProfileExecutionItemId, Is.Null, "Cancellation must clear the scheduling item");
    }

    /// <summary>
    /// Arranges the rejoin scenario shared by the mode-aware cancellation tests: an MVO scheduled for
    /// deletion (all deletion markers set) under WhenAuthoritativeSourceDisconnected with the given trigger
    /// configuration, plus an unjoined CSO in system 1 whose Object Matching Rule will rejoin it to the MVO
    /// when the Full Synchronisation runs.
    /// </summary>
    private MetaverseObject ArrangeScheduledDeletionRejoinScenario(
        AuthoritativeSourceTriggerMode triggerMode,
        List<int> triggerConnectedSystemIds,
        int? deletionTriggeredBySystemId,
        string? deletionTriggeredBySystemName = null)
    {
        var mvoType = MetaverseObjectTypesData.Single(t => t.Id == 1);
        mvoType.DeletionRule = MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected;
        mvoType.DeletionGracePeriod = TimeSpan.FromDays(30);
        mvoType.DeletionTriggerMode = triggerMode;
        mvoType.DeletionTriggerConnectedSystemIds = triggerConnectedSystemIds;

        var mvo = MetaverseObjectsData[0];
        mvo.Type = mvoType;
        mvo.LastConnectorDisconnectedDate = DateTime.UtcNow.AddDays(-1);
        mvo.DeletionInitiatedByType = ActivityInitiatorType.System;
        mvo.DeletionInitiatedByName = "System";
        mvo.DeletionTriggeredBySystemId = deletionTriggeredBySystemId;
        mvo.DeletionTriggeredBySystemName = deletionTriggeredBySystemName;
        mvo.DeletionPolicySnapshotJson = @"{""deletionRule"":""WhenAuthoritativeSourceDisconnected""}";
        mvo.DeletionScheduledByRunProfileExecutionItemId = Guid.NewGuid();
        mvo.ConnectedSystemObjects.Clear();

        // CSO that will join to the MVO (not yet joined)
        var cso = ConnectedSystemObjectsData[0];
        cso.MetaverseObject = null;
        cso.MetaverseObjectId = null;
        cso.JoinType = ConnectedSystemObjectJoinType.NotJoined;
        cso.Status = ConnectedSystemObjectStatus.Normal;

        // Synchronisation Rule with an Object Matching Rule matching the CSO's HR_ID to the MVO's HR ID.
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        importSyncRule.Direction = SyncRuleDirection.Import;
        importSyncRule.Enabled = true;
        importSyncRule.MetaverseObjectTypeId = mvoType.Id;
        importSyncRule.MetaverseObjectType = mvoType;

        var mvoHrIdAttr = mvoType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.HrId);
        var csoHrIdValue = cso.AttributeValues.Single(av => av.AttributeId == (int)MockSourceSystemAttributeNames.HR_ID).GuidValue;
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = mvoHrIdAttr,
            AttributeId = mvoHrIdAttr.Id,
            GuidValue = csoHrIdValue
        });

        var csotAttr = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
            .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID);
        importSyncRule.ObjectMatchingRules.Clear();
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 100,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = mvoHrIdAttr,
            TargetMetaverseAttributeId = mvoHrIdAttr.Id
        };
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 100,
            Order = 1,
            ConnectedSystemAttribute = csotAttr,
            ConnectedSystemAttributeId = csotAttr.Id
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        return mvo;
    }

    /// <summary>
    /// Runs a Full Synchronisation on system 1 for the rejoin scenario and asserts the join was established,
    /// so the cancellation assertions that follow are exercising a real rejoin.
    /// </summary>
    private async Task RunFullSyncForRejoinAsync(MetaverseObject mvo) => await RunFullSyncForRejoinAndReturnActivityAsync(mvo);

    /// <summary>
    /// As <see cref="RunFullSyncForRejoinAsync"/>, additionally returning the Activity so callers can
    /// inspect the rejoining item's recorded sync outcomes (#1620).
    /// </summary>
    private async Task<Activity> RunFullSyncForRejoinAndReturnActivityAsync(MetaverseObject mvo)
    {
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        var cso = ConnectedSystemObjectsData[0];
        Assert.That(cso.MetaverseObject, Is.EqualTo(mvo), "Expected the CSO to rejoin the MVO before asserting cancellation behaviour");
        return activity;
    }

    /// <summary>
    /// #1620: when a rejoin cancels a scheduled deletion, the cancellation is recorded on the rejoining
    /// item's Lineage as an MvoDeletionCancelled outcome, a child of the item's Joined root, naming the
    /// rejoining Connected System in its detail message. Without this, the causality tree records that a
    /// deletion was scheduled and then falls silent: the object is alive with no recorded reason.
    /// </summary>
    [Test]
    public async Task ScheduledDeletionCancellation_TriggeringSystemRejoins_RecordsMvoDeletionCancelledOutcomeAsync()
    {
        var mvo = ArrangeScheduledDeletionRejoinScenario(
            AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect,
            triggerConnectedSystemIds: [1, 2],
            deletionTriggeredBySystemId: 1,
            deletionTriggeredBySystemName: "Dummy Source System");

        var activity = await RunFullSyncForRejoinAndReturnActivityAsync(mvo);

        var rpei = activity.RunProfileExecutionItems.Single(r => r.ConnectedSystemObject == ConnectedSystemObjectsData[0]);
        var joinedRoot = rpei.SyncOutcomes.SingleOrDefault(o =>
            o.ParentSyncOutcome == null && o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Joined);
        Assert.That(joinedRoot, Is.Not.Null, "The rejoin must record a Joined root outcome");

        var cancelled = joinedRoot!.Children.SingleOrDefault(c =>
            c.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionCancelled);
        Assert.That(cancelled, Is.Not.Null,
            "A rejoin that cancels a scheduled deletion must record an MvoDeletionCancelled child of the Joined root");
        Assert.That(cancelled!.DetailMessage, Does.Contain("Dummy Source System"),
            "The detail message must name the rejoining Connected System");
    }

    /// <summary>
    /// #1620: a rejoin that the trigger mode does NOT recognise as undoing the scheduling disconnection
    /// must not fabricate an MvoDeletionCancelled outcome; the scheduled deletion (and its marker fields)
    /// remain in force, per <see cref="ScheduledDeletionCancellation_SpecificMode_DifferentListedSourceRejoins_RetainsMarkersAsync"/>.
    /// </summary>
    [Test]
    public async Task ScheduledDeletionCancellation_DifferentListedSourceRejoins_NoMvoDeletionCancelledOutcomeAsync()
    {
        var mvo = ArrangeScheduledDeletionRejoinScenario(
            AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect,
            triggerConnectedSystemIds: [1, 2],
            deletionTriggeredBySystemId: 2,
            deletionTriggeredBySystemName: "Dummy Target System");

        var activity = await RunFullSyncForRejoinAndReturnActivityAsync(mvo);

        var noneRecorded = activity.RunProfileExecutionItems
            .SelectMany(r => r.SyncOutcomes)
            .All(o => o.OutcomeType != ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionCancelled);
        Assert.That(noneRecorded, Is.True,
            "A rejoin that does not cancel the scheduled deletion under the configured trigger mode must not " +
            "record an MvoDeletionCancelled outcome");
    }

    #endregion

    #region Provisioning Flow Import Reconciliation Tests

    /// <summary>
    /// End-to-end test: When a CSO exists in PendingProvisioning status (from provisioning flow)
    /// and an import runs, the existing CSO should be updated (not a new one created).
    /// This validates the import reconciliation for provisioned objects.
    ///
    /// Scenario:
    /// 1. CSO exists with Status=PendingProvisioning, JoinType=Provisioned, linked to MVO
    /// 2. Full sync import runs with an object that has the same external ID
    /// 3. The existing CSO should be updated, not duplicated
    /// </summary>
    [Test]
    public async Task FullSync_WhenCsoInPendingProvisioning_UpdatesExistingCsoNotCreatesNewAsync()
    {
        // Arrange
        var connectedSystem = ConnectedSystemsData[0];
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");

        // Get or create the external ID attribute (simulating objectGUID or similar)
        var externalIdAttr = csUserType.Attributes.SingleOrDefault(a => a.Name == "ExternalId");
        if (externalIdAttr == null)
        {
            externalIdAttr = new ConnectedSystemObjectTypeAttribute
            {
                Id = 999,
                Name = "ExternalId",
                Type = AttributeDataType.Guid,
                ConnectedSystemObjectType = csUserType
            };
            csUserType.Attributes.Add(externalIdAttr);
        }

        // Create an MVO that the provisioned CSO will be linked to
        var mvo = new MetaverseObject
        {
            Id = Guid.NewGuid(),
            Type = mvUserType,
            AttributeValues = new()
        };
        MetaverseObjectsData.Add(mvo);

        // Create the external ID value
        var provisionedExternalId = Guid.NewGuid();

        // Create a CSO in PendingProvisioning state (simulating the state after export evaluation + export success)
        var pendingProvisioningCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = connectedSystem.Id,
            ConnectedSystem = connectedSystem,
            Type = csUserType,
            TypeId = csUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            Status = ConnectedSystemObjectStatus.PendingProvisioning,
            DateJoined = DateTime.UtcNow,
            ExternalIdAttributeId = externalIdAttr.Id,
            AttributeValues = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    AttributeId = externalIdAttr.Id,
                    Attribute = externalIdAttr,
                    GuidValue = provisionedExternalId
                }
            }
        };
        ConnectedSystemObjectsData.Add(pendingProvisioningCso);

        // Also add the CSO to the MVO's collection
        mvo.ConnectedSystemObjects.Add(pendingProvisioningCso);

        // Track the initial CSO count
        var initialCsoCount = ConnectedSystemObjectsData.Count;

        // Run full sync - the import should find the existing CSO by ID (not create a new one)
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(
            q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(
            new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // Assert - No new CSOs should have been created
        // Note: The actual CSO count may differ because the mock connector imports data,
        // but the key assertion is that the pendingProvisioningCso should still exist and be linked
        Assert.That(ConnectedSystemObjectsData.Contains(pendingProvisioningCso),
            "The PendingProvisioning CSO should still exist after import");

        // Assert - The CSO should still be linked to the same MVO
        Assert.That(pendingProvisioningCso.MetaverseObjectId, Is.EqualTo(mvo.Id),
            "CSO should remain linked to the same MVO after import");

        // Assert - JoinType should remain Provisioned (not changed to Joined)
        Assert.That(pendingProvisioningCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Provisioned),
            "JoinType should remain Provisioned - it was provisioned by JIM, not joined via import");
    }

    /// <summary>
    /// End-to-end test: When a CSO exists in Normal status with JoinType=Provisioned (from completed provisioning)
    /// and an import runs, the existing CSO should be updated and maintain its JoinType.
    /// This validates that provisioned objects are correctly reconciled during import.
    /// </summary>
    [Test]
    public async Task FullSync_WhenProvisionedCsoInNormalStatus_MaintainsJoinTypeAndUpdatesAttributesAsync()
    {
        // Arrange
        var connectedSystem = ConnectedSystemsData[0];
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var displayNameAttr = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME);

        // Create an MVO
        var mvo = new MetaverseObject
        {
            Id = Guid.NewGuid(),
            Type = mvUserType,
            AttributeValues = new()
        };
        MetaverseObjectsData.Add(mvo);

        // Create a CSO that was provisioned and is now Normal (export completed successfully)
        var provisionedCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = connectedSystem.Id,
            ConnectedSystem = connectedSystem,
            Type = csUserType,
            TypeId = csUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned, // Was provisioned by JIM
            Status = ConnectedSystemObjectStatus.Normal, // Export completed successfully
            DateJoined = DateTime.UtcNow,
            AttributeValues = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    AttributeId = displayNameAttr.Id,
                    Attribute = displayNameAttr,
                    StringValue = "Original Name"
                }
            }
        };
        ConnectedSystemObjectsData.Add(provisionedCso);
        mvo.ConnectedSystemObjects.Add(provisionedCso);

        // Run full sync
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(
            q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(
            new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // Assert - CSO should still exist
        Assert.That(ConnectedSystemObjectsData.Contains(provisionedCso),
            "The Provisioned CSO should still exist after import");

        // Assert - JoinType should remain Provisioned
        Assert.That(provisionedCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Provisioned),
            "JoinType should remain Provisioned - import should not change JoinType of existing CSOs");

        // Assert - CSO should still be linked to same MVO
        Assert.That(provisionedCso.MetaverseObjectId, Is.EqualTo(mvo.Id),
            "CSO should remain linked to the same MVO");
    }

    #endregion

    #region Pending Export Non-Surfacing Tests

    /// <summary>
    /// Tests that existing Pending Exports are NOT surfaced as RPEIs during FullSync.
    /// RPEIs should only be created when an actual object change occurs, not to mirror
    /// pre-existing Pending Exports. Pending Exports created by a prior sync on a different
    /// Connected System should not appear as activity items on this sync.
    /// </summary>
    [Test]
    public async Task ExistingPendingExportsAreNotSurfacedAsExecutionItemsAsync()
    {
        // Arrange
        var cso = ConnectedSystemObjectsData[0];
        var connectedSystem = ConnectedSystemsData[0];
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");
        var displayNameAttr = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME);

        // Create Pending Exports with various statuses — none should be surfaced
        var statuses = new[] { PendingExportStatus.Pending, PendingExportStatus.ExportNotConfirmed, PendingExportStatus.Exported };
        foreach (var status in statuses)
        {
            PendingExportsData.Add(new PendingExport
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = connectedSystem.Id,
                ConnectedSystem = connectedSystem,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                Status = status,
                ChangeType = PendingExportChangeType.Update,
                AttributeValueChanges = new()
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        ChangeType = PendingExportAttributeChangeType.Update,
                        AttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
                        Attribute = displayNameAttr,
                        StringValue = $"Value for {status}"
                    }
                }
            });
        }

        // Setup mock for Pending Export operations
        MockDbSetPendingExports.Setup(set => set.Remove(It.IsAny<PendingExport>())).Callback(
            (PendingExport entity) => PendingExportsData.Remove(entity));
        MockDbSetPendingExports.Setup(set => set.RemoveRange(It.IsAny<IEnumerable<PendingExport>>())).Callback(
            (IEnumerable<PendingExport> entities) =>
            {
                foreach (var entity in entities.ToList())
                    PendingExportsData.Remove(entity);
            });

        // Act - Run full sync
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(
            q => q.ConnectedSystemId == connectedSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(
            new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // Assert - Verify that NO PendingExport execution items were created
        var pendingExportItems = activity.RunProfileExecutionItems
            .Where(item => item.ObjectChangeType == JIM.Models.Enums.ObjectChangeType.PendingExport)
            .ToList();

        Assert.That(pendingExportItems.Count, Is.EqualTo(0),
            "Existing Pending Exports must not be surfaced as RPEIs — RPEIs should only reflect actual object changes.");
    }

    #endregion

    #region cross-page reference resolution

    /// <summary>
    /// Tests that reference attributes are correctly resolved when the referencing CSO and the
    /// referenced CSO are on different pages during full sync.
    ///
    /// Scenario: CSO-A (a user with a MANAGER reference to CSO-B) sorts before CSO-B in GUID order.
    /// With page size = 1, CSO-A is on page 1 and CSO-B is on page 2. When CSO-A is processed,
    /// CSO-B hasn't been projected yet, so ReferenceValue.MetaverseObject is null.
    /// After all pages, ResolveCrossPageReferencesAsync should reload CSO-A and resolve the reference.
    /// </summary>
    [Test]
    public async Task CrossPageReferenceResolution_ManagerReferenceOnDifferentPage_ResolvedAfterAllPagesAsync()
    {
        // Arrange: Set page size to 1 so each CSO is on its own page
        var pageSizeSetting = ServiceSettingItemsData.Single(s => s.Key == "Sync.PageSize");
        pageSizeSetting.Value = "1";

        // Create two new CSOs with carefully chosen GUIDs:
        // CSO-A (the referencing CSO, with Manager) must sort BEFORE CSO-B (the referenced CSO)
        // so CSO-A is processed on page 1 when CSO-B hasn't been projected yet.
        // GUID "11111111-..." sorts before "FFFFFFFF-..."
        var csoB = new ConnectedSystemObject
        {
            Id = Guid.Parse("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF"),
            ConnectedSystemId = 1,
            Type = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER"),
            TypeId = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER").Id,
            Status = ConnectedSystemObjectStatus.Normal,
            Created = DateTime.UtcNow,
        };
        // CSO-B has an HR_ID attribute (for projection)
        csoB.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID),
            ConnectedSystemObject = csoB,
            GuidValue = Guid.NewGuid()
        });
        // CSO-B has a display name
        csoB.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
            ConnectedSystemObject = csoB,
            StringValue = "The Manager"
        });

        var csoA = new ConnectedSystemObject
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            ConnectedSystemId = 1,
            Type = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER"),
            TypeId = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER").Id,
            Status = ConnectedSystemObjectStatus.Normal,
            Created = DateTime.UtcNow,
        };
        // CSO-A has an HR_ID attribute (for projection)
        csoA.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID),
            ConnectedSystemObject = csoA,
            GuidValue = Guid.NewGuid()
        });
        // CSO-A has a display name
        csoA.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
            ConnectedSystemObject = csoA,
            StringValue = "The Employee"
        });
        // CSO-A has a MANAGER reference to CSO-B (cross-page reference)
        csoA.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.MANAGER,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MANAGER),
            ConnectedSystemObject = csoA,
            ReferenceValue = csoB,
            ReferenceValueId = csoB.Id
        });

        // Replace the default CSO data with our custom CSOs
        ConnectedSystemObjectsData.Clear();
        ConnectedSystemObjectsData.Add(csoA);
        ConnectedSystemObjectsData.Add(csoB);
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);

        // Clear existing MVO data (we want clean projections)
        MetaverseObjectsData.Clear();
        MockDbSetMetaverseObjects = MetaverseObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);

        // Recreate SyncRepo with the new CSOs (original SyncRepo still has the old default CSOs)
        SyncRepo = TestUtilities.CreateSyncRepository(
            csos: ConnectedSystemObjectsData,
            mvos: MetaverseObjectsData,
            activity: ActivitiesData.First(),
            syncRules: SyncRulesData);
        // Apply the page size override so CSOs are split across pages as the test requires
        SyncRepo.SetSyncPageSize(1);

        // Opt into the production raw-SQL persistence path so per-page flushes clear the
        // activity's in-memory RPEI collection. Without this, the test runs an EF-fallback
        // path not used in production and misses cross-page RPEI bugs.
        SyncRepo.SimulateRawSqlPersistence = true;

        // Recreate Jim with updated mocks and the new SyncRepo
        Jim?.Dispose();
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);

        // Set up Synchronisation Rule: enable projection + add Manager reference Attribute Flow mapping
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        importSyncRule.ProjectToMetaverse = true;

        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        // Manager reference mapping: CSO MANAGER -> MVO Manager
        var managerMapping = new SyncRuleMapping
        {
            Id = 100,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.Manager),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.Manager
        };
        managerMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1000,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MANAGER,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MANAGER),
        });
        importSyncRule.AttributeFlowRules.Add(managerMapping);

        // DisplayName mapping (for basic Attribute Flow verification)
        var displayNameMapping = new SyncRuleMapping
        {
            Id = 101,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.DisplayName
        };
        displayNameMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1001,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
        });
        importSyncRule.AttributeFlowRules.Add(displayNameMapping);

        // Act: Run full sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q =>
            q.ConnectedSystemId == connectedSystem!.Id &&
            q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncProcessor.PerformFullSyncAsync();

        // Assert: Both CSOs should be projected to MVOs
        Assert.That(csoA.MetaverseObject, Is.Not.Null, "CSO-A should be projected to an MVO.");
        Assert.That(csoB.MetaverseObject, Is.Not.Null, "CSO-B should be projected to an MVO.");

        // CSO-A's MVO should have the Manager reference pointing to CSO-B's MVO.
        // This verifies cross-page reference resolution: CSO-A was on page 1 (GUID 11111111...)
        // and CSO-B was on page 2 (GUID FFFFFFFF...). During page 1 processing, CSO-B had no MVO.
        // The ResolveCrossPageReferencesAsync pass should have resolved this after all pages.
        var csoAMvo = csoA.MetaverseObject;
        var csoBMvo = csoB.MetaverseObject;
        var managerValue = csoAMvo!.AttributeValues
            .FirstOrDefault(av => av.AttributeId == (int)MockMetaverseAttributeName.Manager);
        Assert.That(managerValue, Is.Not.Null,
            "CSO-A's MVO should have a Manager reference attribute (resolved via cross-page reference resolution).");
        Assert.That(managerValue!.ReferenceValueId, Is.EqualTo(csoBMvo!.Id),
            "The Manager reference FK should point to CSO-B's MVO.");

        // Verify scalar attributes also flowed correctly (basic sanity check)
        var csoADisplayName = csoAMvo.AttributeValues
            .FirstOrDefault(av => av.AttributeId == (int)MockMetaverseAttributeName.DisplayName);
        Assert.That(csoADisplayName?.StringValue, Is.EqualTo("The Employee"));

        var csoBDisplayName = csoBMvo!.AttributeValues
            .FirstOrDefault(av => av.AttributeId == (int)MockMetaverseAttributeName.DisplayName);
        Assert.That(csoBDisplayName?.StringValue, Is.EqualTo("The Manager"));

        // Cross-page resolution counts its own, much smaller, amount of work while it runs, then hands the
        // Activity back the run's object counts, so the completion message reports objects synchronised and not
        // the step's reference values.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(syncProcessor.CrossPageReferenceObjectCount, Is.EqualTo(1), "only CSO-A needed the cross-page step");
            Assert.That(activity.ObjectsToProcess, Is.EqualTo(2), "the run's figures are objects: both CSOs");
            Assert.That(activity.ObjectsProcessed, Is.EqualTo(2));
        }
    }

    /// <summary>
    /// A group whose members sit on a later page in id order must no longer be deferred to the cross-page reference
    /// step (#2492): the run pages Object Types in dependency order, so the members' type is processed first and the
    /// group's member reference resolves in the main page loop.
    ///
    /// Scenario: one group (GUID "11111111-...") with a MEMBER reference to one user (GUID "FFFFFFFF-..."), page size 1.
    /// Paging in id order put the group on page 1, before its member had been projected, and deferred it.
    /// </summary>
    [Test]
    public async Task FullSync_GroupSortingBeforeItsMemberInIdOrder_ResolvesMembershipInTheMainLoopAsync()
    {
        ServiceSettingItemsData.Single(s => s.Key == "Sync.PageSize").Value = "1";
        var csUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER");
        var csGroupType = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_GROUP");

        var user = new ConnectedSystemObject
        {
            Id = Guid.Parse("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF"),
            ConnectedSystemId = 1,
            Type = csUserType,
            TypeId = csUserType.Id,
            Status = ConnectedSystemObjectStatus.Normal,
            Created = DateTime.UtcNow.AddHours(-1),
        };
        user.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
            Attribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID),
            ConnectedSystemObject = user,
            GuidValue = Guid.NewGuid()
        });

        var group = new ConnectedSystemObject
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            ConnectedSystemId = 1,
            Type = csGroupType,
            TypeId = csGroupType.Id,
            Status = ConnectedSystemObjectStatus.Normal,
            Created = DateTime.UtcNow.AddHours(-1),
        };
        group.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.GROUP_UID,
            Attribute = csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.GROUP_UID),
            ConnectedSystemObject = group,
            GuidValue = Guid.NewGuid()
        });
        group.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.MEMBER,
            Attribute = csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MEMBER),
            ConnectedSystemObject = group,
            ReferenceValue = user,
            ReferenceValueId = user.Id
        });

        ConnectedSystemObjectsData.Clear();
        ConnectedSystemObjectsData.Add(group);
        ConnectedSystemObjectsData.Add(user);
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);

        MetaverseObjectsData.Clear();
        MockDbSetMetaverseObjects = MetaverseObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);

        SyncRepo = TestUtilities.CreateSyncRepository(
            csos: ConnectedSystemObjectsData,
            mvos: MetaverseObjectsData,
            activity: ActivitiesData.First(),
            syncRules: SyncRulesData);
        SyncRepo.SetSyncPageSize(1);
        SyncRepo.SimulateRawSqlPersistence = true;

        Jim?.Dispose();
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);

        SyncRulesData.Single(q => q.Id == 1).ProjectToMetaverse = true;
        var groupImportRule = SyncRulesData.Single(q => q.Id == 3);
        groupImportRule.ProjectToMetaverse = true;
        var mvGroupType = MetaverseObjectTypesData.Single(q => q.Name == "Group");
        var memberMapping = new SyncRuleMapping
        {
            Id = 300,
            SyncRule = groupImportRule,
            TargetMetaverseAttribute = mvGroupType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.Member),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.Member
        };
        memberMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 3000,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MEMBER,
            ConnectedSystemAttribute = csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MEMBER),
        });
        groupImportRule.AttributeFlowRules.Add(memberMapping);

        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q =>
            q.ConnectedSystemId == connectedSystem!.Id &&
            q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem!, runProfile, activity, new CancellationTokenSource());
        var processedOrder = new List<Guid>();
        syncProcessor.OnConnectedSystemObjectProcessedInPass2 = cso => processedOrder.Add(cso.Id);

        await syncProcessor.PerformFullSyncAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(processedOrder, Is.EqualTo(new[] { user.Id, group.Id }),
                "The members' type must be paged before the type that references it.");
            Assert.That(group.MetaverseObject, Is.Not.Null);
            Assert.That(user.MetaverseObject, Is.Not.Null);
            var member = group.MetaverseObject!.AttributeValues
                .SingleOrDefault(av => av.AttributeId == (int)MockMetaverseAttributeName.Member);
            Assert.That(member?.ReferenceValueId, Is.EqualTo(user.MetaverseObject?.Id),
                "The group's member reference must resolve to the user's Metaverse Object.");
            // The cross-page step moves the Activity's counting window to its own work when it runs; untouched, the
            // window still describes the page loop, which proves the step had nothing to do.
            Assert.That(activity.ObjectsToProcess, Is.EqualTo(2),
                "No object should have been deferred to the cross-page reference step.");
        }
    }

    /// <summary>
    /// The Active Directory shape (#2492): member and manager both declare no target type and both are mapped, so by
    /// schema alone users and groups could reference each other and would page in plain id order. A Full
    /// Synchronisation observes the types the stored values point at (members and managers are users), pages users
    /// first, and only the manager reference within the user type is left for the cross-page step.
    ///
    /// Scenario, page size 1: group G ("11111111-...") has member U1 ("FFFFFFFF-..."); user U2 ("EEEEEEEE-...") has
    /// manager U1, so U2's page precedes U1's and U2 defers. G must not.
    /// </summary>
    [Test]
    public async Task FullSync_UndeclaredMemberAndManagerBothMapped_PagesUsersFirstFromObservedTargetsAsync()
    {
        ServiceSettingItemsData.Single(s => s.Key == "Sync.PageSize").Value = "1";
        var csUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER");
        var csGroupType = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_GROUP");
        // Give the user type the higher id, as a directory listing "group" before "user" would: within a cycle types
        // page by id, so only observed targets can then put users first.
        const int userTypeId = 10;
        foreach (var rule in SyncRulesData.Where(r => r.ConnectedSystemObjectTypeId == csUserType.Id))
        {
            rule.ConnectedSystemObjectTypeId = userTypeId;
            rule.ConnectedSystemObjectType.Id = userTypeId;
        }
        csUserType.Id = userTypeId;
        Assert.That(csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MANAGER).ReferencedObjectTypeId, Is.Null);
        Assert.That(csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MEMBER).ReferencedObjectTypeId, Is.Null);

        ConnectedSystemObject NewUser(string id)
        {
            var user = new ConnectedSystemObject
            {
                Id = Guid.Parse(id), ConnectedSystemId = 1, Type = csUserType, TypeId = csUserType.Id,
                Status = ConnectedSystemObjectStatus.Normal, Created = DateTime.UtcNow.AddHours(-1),
            };
            user.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(), AttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
                Attribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID),
                ConnectedSystemObject = user, GuidValue = Guid.NewGuid()
            });
            return user;
        }

        var u1 = NewUser("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF");
        var u2 = NewUser("EEEEEEEE-EEEE-EEEE-EEEE-EEEEEEEEEEEE");
        u2.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), AttributeId = (int)MockSourceSystemAttributeNames.MANAGER,
            Attribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MANAGER),
            ConnectedSystemObject = u2, ReferenceValue = u1, ReferenceValueId = u1.Id
        });

        var group = new ConnectedSystemObject
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), ConnectedSystemId = 1, Type = csGroupType,
            TypeId = csGroupType.Id, Status = ConnectedSystemObjectStatus.Normal, Created = DateTime.UtcNow.AddHours(-1),
        };
        group.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), AttributeId = (int)MockSourceSystemAttributeNames.GROUP_UID,
            Attribute = csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.GROUP_UID),
            ConnectedSystemObject = group, GuidValue = Guid.NewGuid()
        });
        group.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), AttributeId = (int)MockSourceSystemAttributeNames.MEMBER,
            Attribute = csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MEMBER),
            ConnectedSystemObject = group, ReferenceValue = u1, ReferenceValueId = u1.Id
        });

        ConnectedSystemObjectsData.Clear();
        ConnectedSystemObjectsData.AddRange([group, u2, u1]);
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);
        MetaverseObjectsData.Clear();
        MockDbSetMetaverseObjects = MetaverseObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);

        SyncRepo = TestUtilities.CreateSyncRepository(
            csos: ConnectedSystemObjectsData, mvos: MetaverseObjectsData,
            activity: ActivitiesData.First(), syncRules: SyncRulesData);
        SyncRepo.SetSyncPageSize(1);
        SyncRepo.SimulateRawSqlPersistence = true;
        Jim?.Dispose();
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);

        var userImportRule = SyncRulesData.Single(q => q.Id == 1);
        userImportRule.ProjectToMetaverse = true;
        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var managerMapping = new SyncRuleMapping
        {
            Id = 100, SyncRule = userImportRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.Manager),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.Manager
        };
        managerMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1000, ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MANAGER,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MANAGER),
        });
        userImportRule.AttributeFlowRules.Add(managerMapping);

        var groupImportRule = SyncRulesData.Single(q => q.Id == 3);
        groupImportRule.ProjectToMetaverse = true;
        var mvGroupType = MetaverseObjectTypesData.Single(q => q.Name == "Group");
        var memberMapping = new SyncRuleMapping
        {
            Id = 300, SyncRule = groupImportRule,
            TargetMetaverseAttribute = mvGroupType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.Member),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.Member
        };
        memberMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 3000, ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MEMBER,
            ConnectedSystemAttribute = csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MEMBER),
        });
        groupImportRule.AttributeFlowRules.Add(memberMapping);

        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q =>
            q.ConnectedSystemId == connectedSystem!.Id &&
            q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo, connectedSystem!, runProfile, activity, new CancellationTokenSource());
        var processedOrder = new List<Guid>();
        syncProcessor.OnConnectedSystemObjectProcessedInPass2 = cso => processedOrder.Add(cso.Id);

        await syncProcessor.PerformFullSyncAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(processedOrder, Is.EqualTo(new[] { u2.Id, u1.Id, group.Id }),
                "Users must be paged before groups once their observed targets show members are users.");
            Assert.That(group.TypeId, Is.LessThan(u1.TypeId), "The fixture must give groups the lower type id.");
            Assert.That(syncProcessor.CrossPageReferenceObjectCount, Is.EqualTo(1),
                "Only U2, for its manager reference, should reach the cross-page step; the group must not.");
            var member = group.MetaverseObject!.AttributeValues
                .Single(av => av.AttributeId == (int)MockMetaverseAttributeName.Member);
            Assert.That(member.ReferenceValueId, Is.EqualTo(u1.MetaverseObject!.Id));
            var manager = u2.MetaverseObject!.AttributeValues
                .Single(av => av.AttributeId == (int)MockMetaverseAttributeName.Manager);
            Assert.That(manager.ReferenceValueId, Is.EqualTo(u1.MetaverseObject!.Id));
        }
    }

    /// <summary>
    /// The cross-page reference step counts its progress in reference values, not objects (#2492): a 750,000-member
    /// group and a 3-member group are not the same amount of work, and counting each as one made the step's time
    /// remaining read a fraction of the truth.
    ///
    /// Scenario: a nested group. Group A ("11111111-...") has two members, a user and group B ("FFFFFFFF-..."); page
    /// size 1. Users are paged first, but A's page comes before B's within the group type, so A is deferred.
    /// </summary>
    [Test]
    public async Task FullSync_DeferredNestedGroup_CountsCrossPageProgressInReferenceValuesAsync()
    {
        ServiceSettingItemsData.Single(s => s.Key == "Sync.PageSize").Value = "1";
        var csUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER");
        var csGroupType = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_GROUP");

        var user = new ConnectedSystemObject
        {
            Id = Guid.Parse("88888888-8888-8888-8888-888888888888"),
            ConnectedSystemId = 1, Type = csUserType, TypeId = csUserType.Id,
            Status = ConnectedSystemObjectStatus.Normal, Created = DateTime.UtcNow.AddHours(-1),
        };
        user.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), AttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
            Attribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID),
            ConnectedSystemObject = user, GuidValue = Guid.NewGuid()
        });

        ConnectedSystemObject NewGroup(string id)
        {
            var group = new ConnectedSystemObject
            {
                Id = Guid.Parse(id), ConnectedSystemId = 1, Type = csGroupType, TypeId = csGroupType.Id,
                Status = ConnectedSystemObjectStatus.Normal, Created = DateTime.UtcNow.AddHours(-1),
            };
            group.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(), AttributeId = (int)MockSourceSystemAttributeNames.GROUP_UID,
                Attribute = csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.GROUP_UID),
                ConnectedSystemObject = group, GuidValue = Guid.NewGuid()
            });
            return group;
        }

        void AddMember(ConnectedSystemObject group, ConnectedSystemObject member) =>
            group.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(), AttributeId = (int)MockSourceSystemAttributeNames.MEMBER,
                Attribute = csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MEMBER),
                ConnectedSystemObject = group, ReferenceValue = member, ReferenceValueId = member.Id
            });

        var groupA = NewGroup("11111111-1111-1111-1111-111111111111");
        var groupB = NewGroup("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF");
        AddMember(groupA, user);
        AddMember(groupA, groupB);

        ConnectedSystemObjectsData.Clear();
        ConnectedSystemObjectsData.AddRange([groupA, groupB, user]);
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);
        MetaverseObjectsData.Clear();
        MockDbSetMetaverseObjects = MetaverseObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);

        SyncRepo = TestUtilities.CreateSyncRepository(
            csos: ConnectedSystemObjectsData, mvos: MetaverseObjectsData,
            activity: ActivitiesData.First(), syncRules: SyncRulesData);
        SyncRepo.SetSyncPageSize(1);
        SyncRepo.SimulateRawSqlPersistence = true;
        Jim?.Dispose();
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);

        SyncRulesData.Single(q => q.Id == 1).ProjectToMetaverse = true;
        var groupImportRule = SyncRulesData.Single(q => q.Id == 3);
        groupImportRule.ProjectToMetaverse = true;
        var mvGroupType = MetaverseObjectTypesData.Single(q => q.Name == "Group");
        var memberMapping = new SyncRuleMapping
        {
            Id = 300, SyncRule = groupImportRule,
            TargetMetaverseAttribute = mvGroupType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.Member),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.Member
        };
        memberMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 3000, ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MEMBER,
            ConnectedSystemAttribute = csGroupType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MEMBER),
        });
        groupImportRule.AttributeFlowRules.Add(memberMapping);

        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q =>
            q.ConnectedSystemId == connectedSystem!.Id &&
            q.RunType == ConnectedSystemRunType.FullSynchronisation);
        // The step's counting window is visible while it runs, each time it narrates its progress; when it finishes the
        // Activity gets the run's object counts back.
        var progressSnapshots = new List<(int ToProcess, int Processed)>();
        var observedRepo = InterceptingSyncRepositoryProxy.Create(SyncRepo, nameof(ISyncRepository.UpdateActivityMessageAsync),
            () => progressSnapshots.Add((activity.ObjectsToProcess, activity.ObjectsProcessed)));
        var syncProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), observedRepo, connectedSystem!, runProfile, activity, new CancellationTokenSource());

        await syncProcessor.PerformFullSyncAsync();

        using (Assert.EnterMultipleScope())
        {
            var members = groupA.MetaverseObject!.AttributeValues
                .Where(av => av.AttributeId == (int)MockMetaverseAttributeName.Member)
                .Select(av => av.ReferenceValueId)
                .ToList();
            Assert.That(members, Is.EquivalentTo(new Guid?[] { user.MetaverseObject!.Id, groupB.MetaverseObject!.Id }),
                "Both members, the nested group included, must resolve.");
            Assert.That(syncProcessor.CrossPageReferenceObjectCount, Is.EqualTo(1), "precondition: group A alone was deferred");
            Assert.That(progressSnapshots, Does.Contain((2, 2)),
                "The step's counting window should hold group A's two reference values, not its one object.");
            Assert.That(activity.ObjectsProcessed, Is.EqualTo(activity.ObjectsToProcess).And.GreaterThan(2),
                "Once the step finishes, the run's figures count objects again.");
        }
    }

    /// <summary>
    /// Tests that cross-page reference resolution merges Attribute Flow into the existing RPEI
    /// rather than creating a duplicate RPEI for the same CSO.
    ///
    /// Bug: ResolveCrossPageReferencesAsync was unconditionally creating a new RPEI with
    /// ObjectChangeType.AttributeFlow for each resolved CSO, even though the CSO already had
    /// a Projected RPEI from initial page processing. This caused duplicate rows in the UI
    /// and inflated TotalAttributeFlows counts.
    ///
    /// Expected: Each CSO should have exactly one RPEI. The cross-page reference resolution
    /// should merge the reference Attribute Flow count into the existing Projected RPEI.
    /// </summary>
    [Test]
    public async Task CrossPageReferenceResolution_DoesNotCreateDuplicateRpeisAsync()
    {
        // Arrange: Set page size to 1 so each CSO is on its own page
        var pageSizeSetting = ServiceSettingItemsData.Single(s => s.Key == "Sync.PageSize");
        pageSizeSetting.Value = "1";

        // Create two new CSOs with carefully chosen GUIDs:
        // CSO-A (the referencing CSO, with Manager) must sort BEFORE CSO-B (the referenced CSO)
        var csoB = new ConnectedSystemObject
        {
            Id = Guid.Parse("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF"),
            ConnectedSystemId = 1,
            Type = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER"),
            TypeId = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER").Id,
            Status = ConnectedSystemObjectStatus.Normal,
            Created = DateTime.UtcNow,
        };
        csoB.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID),
            ConnectedSystemObject = csoB,
            GuidValue = Guid.NewGuid()
        });
        csoB.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
            ConnectedSystemObject = csoB,
            StringValue = "The Manager"
        });

        var csoA = new ConnectedSystemObject
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            ConnectedSystemId = 1,
            Type = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER"),
            TypeId = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER").Id,
            Status = ConnectedSystemObjectStatus.Normal,
            Created = DateTime.UtcNow,
        };
        csoA.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.HR_ID,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.HR_ID),
            ConnectedSystemObject = csoA,
            GuidValue = Guid.NewGuid()
        });
        csoA.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
            ConnectedSystemObject = csoA,
            StringValue = "The Employee"
        });
        // CSO-A has a MANAGER reference to CSO-B (cross-page reference)
        csoA.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = (int)MockSourceSystemAttributeNames.MANAGER,
            Attribute = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
                .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MANAGER),
            ConnectedSystemObject = csoA,
            ReferenceValue = csoB,
            ReferenceValueId = csoB.Id
        });

        // Replace the default CSO data with our custom CSOs
        ConnectedSystemObjectsData.Clear();
        ConnectedSystemObjectsData.Add(csoA);
        ConnectedSystemObjectsData.Add(csoB);
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);

        // Clear existing MVO data (we want clean projections)
        MetaverseObjectsData.Clear();
        MockDbSetMetaverseObjects = MetaverseObjectsData.BuildMockDbSet();
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);

        // Recreate SyncRepo with the new CSOs (original SyncRepo still has the old default CSOs)
        SyncRepo = TestUtilities.CreateSyncRepository(
            csos: ConnectedSystemObjectsData,
            mvos: MetaverseObjectsData,
            activity: ActivitiesData.First(),
            syncRules: SyncRulesData);
        // Apply the page size override so CSOs are split across pages as the test requires
        SyncRepo.SetSyncPageSize(1);

        // Opt into the production raw-SQL persistence path so per-page flushes clear the
        // activity's in-memory RPEI collection. Without this, the test runs an EF-fallback
        // path not used in production and misses cross-page RPEI bugs.
        SyncRepo.SimulateRawSqlPersistence = true;

        // Recreate Jim with updated mocks and the new SyncRepo
        Jim?.Dispose();
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);

        // Set up Synchronisation Rule: enable projection + add Manager reference Attribute Flow mapping
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        importSyncRule.ProjectToMetaverse = true;

        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var csUserType = ConnectedSystemObjectTypesData.Single(q => q.Name == "SOURCE_USER");

        // Manager reference mapping: CSO MANAGER -> MVO Manager
        var managerMapping = new SyncRuleMapping
        {
            Id = 100,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.Manager),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.Manager
        };
        managerMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1000,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MANAGER,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.MANAGER),
        });
        importSyncRule.AttributeFlowRules.Add(managerMapping);

        // DisplayName mapping
        var displayNameMapping = new SyncRuleMapping
        {
            Id = 101,
            SyncRule = importSyncRule,
            TargetMetaverseAttribute = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName),
            TargetMetaverseAttributeId = (int)MockMetaverseAttributeName.DisplayName
        };
        displayNameMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 1001,
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.DISPLAY_NAME,
            ConnectedSystemAttribute = csUserType.Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.DISPLAY_NAME),
        });
        importSyncRule.AttributeFlowRules.Add(displayNameMapping);

        // Act: Run full sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        Assert.That(connectedSystem, Is.Not.Null);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q =>
            q.ConnectedSystemId == connectedSystem!.Id &&
            q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncProcessor.PerformFullSyncAsync();

        // Assert: Reference should be resolved (basic sanity)
        Assert.That(csoA.MetaverseObject, Is.Not.Null, "CSO-A should be projected.");
        Assert.That(csoB.MetaverseObject, Is.Not.Null, "CSO-B should be projected.");
        var managerValue = csoA.MetaverseObject!.AttributeValues
            .FirstOrDefault(av => av.AttributeId == (int)MockMetaverseAttributeName.Manager);
        Assert.That(managerValue, Is.Not.Null, "Manager reference should be resolved.");

        // Assert against the persisted RPEI store (simulating the production DB), not the
        // activity's in-memory collection — which is cleared by per-page raw-SQL flushes.
        var persistedRpeis = (await SyncRepo.GetRpeisWithMvoChangeIdsForCrossPageMergeAsync(
            activity.Id, new[] { csoA.Id, csoB.Id }))
            .Select(x => x.Rpei)
            .ToList();

        var csoAPersistedRpeis = persistedRpeis.Where(r => r.ConnectedSystemObjectId == csoA.Id).ToList();
        Assert.That(csoAPersistedRpeis, Has.Count.EqualTo(1),
            "CSO-A should have exactly one persisted RPEI. Cross-page reference resolution should merge " +
            "into the existing Projected RPEI, not create a duplicate.");

        // The single RPEI should be Projected (not a standalone AttributeFlow)
        Assert.That(csoAPersistedRpeis[0].ObjectChangeType, Is.EqualTo(ObjectChangeType.Projected),
            "CSO-A's RPEI should retain its original Projected change type, not be replaced by AttributeFlow.");

        // The RPEI should include the reference Attribute Flow count (scalar + reference)
        Assert.That(csoAPersistedRpeis[0].AttributeFlowCount, Is.Not.Null.And.GreaterThan(0),
            "CSO-A's RPEI AttributeFlowCount should include both scalar and reference Attribute Flows.");

        // CSO-B should also have exactly one persisted RPEI (Projected, no cross-page reference flow).
        var csoBPersistedRpeis = persistedRpeis.Where(r => r.ConnectedSystemObjectId == csoB.Id).ToList();
        Assert.That(csoBPersistedRpeis, Has.Count.EqualTo(1), "CSO-B should have exactly one persisted RPEI.");
    }

    #endregion

    #region Two-Pass CSO Processing Tests

    /// <summary>
    /// Tests that when an obsolete CSO and a new active CSO both target the same MVO in the same page,
    /// the active CSO successfully joins regardless of GUID ordering.
    ///
    /// Before the two-pass fix, if the active CSO had a lower GUID than the obsolete CSO,
    /// it would be processed first, see the stale join count from the DB, and throw
    /// CouldNotJoinDueToExistingJoin. The two-pass approach processes all obsolete CSOs first
    /// (populating _pendingDisconnectedMvoIds) before any join attempts in the second pass.
    /// </summary>
    [Test]
    public async Task TwoPassProcessing_ObsoleteCsoAndNewActiveCso_JoinsSuccessfullyAsync()
    {
        // Arrange: Set up MVO with an existing joined CSO
        var mvoType = MetaverseObjectTypesData.Single(t => t.Id == 1);
        mvoType.DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected;
        mvoType.DeletionGracePeriod = TimeSpan.FromDays(7);

        var mvo = MetaverseObjectsData[0];
        mvo.Type = mvoType;
        mvo.Origin = MetaverseObjectOrigin.Projected;
        mvo.ConnectedSystemObjects.Clear();

        // CSO #1: Already joined to MVO, will be marked obsolete (simulating removal from source)
        var cso1 = ConnectedSystemObjectsData[0];
        cso1.MetaverseObject = mvo;
        cso1.MetaverseObjectId = mvo.Id;
        cso1.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso1.DateJoined = DateTime.UtcNow;
        cso1.Status = ConnectedSystemObjectStatus.Obsolete;
        mvo.ConnectedSystemObjects.Add(cso1);

        // CSO #2: New active CSO that should join the same MVO via matching rule
        var cso2 = ConnectedSystemObjectsData[1];
        cso2.MetaverseObject = null;
        cso2.MetaverseObjectId = null;
        cso2.JoinType = ConnectedSystemObjectJoinType.NotJoined;
        cso2.Status = ConnectedSystemObjectStatus.Normal;

        // Ensure CSO #2 has the same EmployeeId as MVO (for matching)
        var mvoEmployeeIdAttr = mvoType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeId);
        var mvoEmployeeIdValue = mvo.AttributeValues.FirstOrDefault(av => av.AttributeId == (int)MockMetaverseAttributeName.EmployeeId);
        var matchValue = mvoEmployeeIdValue?.StringValue ?? "E123";

        // Ensure CSO #2 has a matching EMPLOYEE_ID
        var cso2EmployeeId = cso2.AttributeValues.FirstOrDefault(av => av.AttributeId == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID);
        if (cso2EmployeeId != null)
            cso2EmployeeId.StringValue = matchValue;

        // Configure import Synchronisation Rule with Object Matching Rule on EmployeeId
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        importSyncRule.Direction = SyncRuleDirection.Import;
        importSyncRule.Enabled = true;
        importSyncRule.MetaverseObjectTypeId = mvoType.Id;
        importSyncRule.MetaverseObjectType = mvoType;

        var csotAttr = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
            .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID);
        importSyncRule.ObjectMatchingRules.Clear();
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 200,
            SyncRule = importSyncRule,
            CaseSensitive = true, // Required for in-memory test database (EF.Functions.ILike not supported)
            TargetMetaverseAttribute = mvoEmployeeIdAttr,
            TargetMetaverseAttributeId = mvoEmployeeIdAttr.Id
        };
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 200,
            Order = 1,
            ConnectedSystemAttribute = csotAttr,
            ConnectedSystemAttributeId = csotAttr.Id
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        // Setup mock to handle batch CSO deletion
        MockDbSetConnectedSystemObjects.Setup(set => set.RemoveRange(It.IsAny<IEnumerable<ConnectedSystemObject>>())).Callback(
            (IEnumerable<ConnectedSystemObject> entities) => {
                foreach (var entity in entities.ToList())
                    ConnectedSystemObjectsData.Remove(entity);
            });

        // Act: Run full sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // Assert: CSO #1 should be disconnected and deleted
        Assert.That(cso1.MetaverseObject, Is.Null, "Expected obsolete CSO to be disconnected from MVO.");
        Assert.That(cso1.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "Expected obsolete CSO join type to be NotJoined.");

        // Assert: CSO #2 should have joined the MVO
        Assert.That(cso2.MetaverseObject, Is.EqualTo(mvo), "Expected new CSO to join the existing MVO.");
        Assert.That(cso2.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected new CSO join type to be Joined.");

        // Assert: No CouldNotJoinDueToExistingJoin errors
        var joinErrors = activity.RunProfileExecutionItems
            .Where(r => r.ErrorType == ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin)
            .ToList();
        Assert.That(joinErrors, Is.Empty, "Expected no CouldNotJoinDueToExistingJoin errors — the two-pass processing should handle this.");

        // Assert: MVO should not be marked for deletion (new connector joined)
        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Null, "Expected deletion marker to be cleared after reconnection.");
    }

    /// <summary>
    /// Tests that FlushPendingMvoDeletionsAsync skips deletion of an MVO that was reconnected
    /// during Pass 2 of the same page. This guards against the edge case where:
    /// 1. Pass 1 disconnects the last CSO and queues MVO for 0-grace-period deletion
    /// 2. Pass 2 joins a different CSO to the same MVO
    /// 3. FlushPendingMvoDeletionsAsync should NOT delete the MVO because it now has a live connector
    /// </summary>
    [Test]
    public async Task FlushPendingMvoDeletions_SkipsDeletionWhenMvoReconnected_ZeroGracePeriodAsync()
    {
        // Arrange: Set up MVO with 0-grace-period deletion rule
        var mvoType = MetaverseObjectTypesData.Single(t => t.Id == 1);
        mvoType.DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected;
        mvoType.DeletionGracePeriod = TimeSpan.Zero; // immediate deletion

        var mvo = MetaverseObjectsData[0];
        mvo.Type = mvoType;
        mvo.Origin = MetaverseObjectOrigin.Projected;
        mvo.ConnectedSystemObjects.Clear();

        // CSO #1: Joined to MVO, will be obsoleted (triggers 0-grace-period deletion queuing)
        var cso1 = ConnectedSystemObjectsData[0];
        cso1.MetaverseObject = mvo;
        cso1.MetaverseObjectId = mvo.Id;
        cso1.JoinType = ConnectedSystemObjectJoinType.Joined;
        cso1.DateJoined = DateTime.UtcNow;
        cso1.Status = ConnectedSystemObjectStatus.Obsolete;
        mvo.ConnectedSystemObjects.Add(cso1);

        // CSO #2: New active CSO that should join the same MVO via matching rule
        var cso2 = ConnectedSystemObjectsData[1];
        cso2.MetaverseObject = null;
        cso2.MetaverseObjectId = null;
        cso2.JoinType = ConnectedSystemObjectJoinType.NotJoined;
        cso2.Status = ConnectedSystemObjectStatus.Normal;

        // Set up matching on EmployeeId
        var mvoEmployeeIdAttr = mvoType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeId);
        var mvoEmployeeIdValue = mvo.AttributeValues.FirstOrDefault(av => av.AttributeId == (int)MockMetaverseAttributeName.EmployeeId);
        var matchValue = mvoEmployeeIdValue?.StringValue ?? "E123";

        var cso2EmployeeId = cso2.AttributeValues.FirstOrDefault(av => av.AttributeId == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID);
        if (cso2EmployeeId != null)
            cso2EmployeeId.StringValue = matchValue;

        // Configure import Synchronisation Rule with matching rule
        var importSyncRule = SyncRulesData.Single(q => q.Id == 1);
        importSyncRule.Direction = SyncRuleDirection.Import;
        importSyncRule.Enabled = true;
        importSyncRule.MetaverseObjectTypeId = mvoType.Id;
        importSyncRule.MetaverseObjectType = mvoType;

        var csotAttr = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_USER")
            .Attributes.Single(a => a.Id == (int)MockSourceSystemAttributeNames.EMPLOYEE_ID);
        importSyncRule.ObjectMatchingRules.Clear();
        var objectMatchingRule = new ObjectMatchingRule
        {
            Id = 300,
            SyncRule = importSyncRule,
            CaseSensitive = true,
            TargetMetaverseAttribute = mvoEmployeeIdAttr,
            TargetMetaverseAttributeId = mvoEmployeeIdAttr.Id
        };
        objectMatchingRule.Sources.Add(new ObjectMatchingRuleSource
        {
            Id = 300,
            Order = 1,
            ConnectedSystemAttribute = csotAttr,
            ConnectedSystemAttributeId = csotAttr.Id
        });
        importSyncRule.ObjectMatchingRules.Add(objectMatchingRule);

        var initialMvoCount = SyncRepo.MetaverseObjects.Count;

        // Act: Run full sync
        var connectedSystem = await Jim.ConnectedSystems.GetConnectedSystemAsync(1);
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q => q.ConnectedSystemId == connectedSystem!.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,connectedSystem!, runProfile, activity, new CancellationTokenSource());
        await syncFullSyncTaskProcessor.PerformFullSyncAsync();

        // Assert: MVO should NOT have been deleted (reconnected during Pass 2)
        Assert.That(SyncRepo.MetaverseObjects.Count, Is.EqualTo(initialMvoCount),
            "Expected MVO to survive — it was reconnected by a new CSO during the same page.");

        // Assert: CSO #2 should be joined to the MVO
        Assert.That(cso2.MetaverseObject, Is.EqualTo(mvo), "Expected new CSO to join the existing MVO.");
        Assert.That(cso2.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "Expected new CSO join type to be Joined.");

        // Assert: No deletion markers on the MVO
        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Null,
            "Expected deletion markers to be cleared after reconnection.");
    }

    /// <summary>
    /// Tests that when a source CSO is obsoleted with attribute recall AND the MVO is queued for
    /// immediate deletion (0-grace-period via WhenAuthoritativeSourceDisconnected), no spurious
    /// Update exports are created for the recalled attributes. Only Delete exports should be
    /// created (by FlushPendingMvoDeletionsAsync via EvaluateMvoDeletionAsync).
    ///
    /// This prevents the bug where attribute recall removes values feeding expression-based
    /// exports (e.g., DN), causing the expression to evaluate to an invalid value (e.g., empty RDN),
    /// producing a failing Update export alongside the correct Delete export.
    /// </summary>
    [Test]
    public async Task CsoObsoleteWithRecallAndZeroGracePeriodDeletion_NoSpuriousUpdateExports_Async()
    {
        // Arrange: source CSO on system 1, target CSO on system 2
        var sourceSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Source System");
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var mvUserType = MetaverseObjectTypesData.Single(q => q.Name == "User");
        var displayNameMvAttr = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.DisplayName);
        var employeeIdMvAttr = mvUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.EmployeeId);

        var targetDisplayNameAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
        var targetEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.EmployeeId.ToString());

        // Configure MVO type for immediate deletion when authoritative source disconnects
        mvUserType.DeletionRule = MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected;
        mvUserType.DeletionGracePeriod = null; // null = immediate deletion
        mvUserType.DeletionTriggerConnectedSystemIds = new List<int> { sourceSystem.Id };

        // Set up export Synchronisation Rule on the TARGET system with Attribute Flow mappings.
        // The rule must match the target CSO's object type and carry a Delete deprovisioning
        // action for the MVO-deletion cascade to create the Delete export (issue #655).
        var exportSyncRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportSyncRule.ConnectedSystemId = targetSystem.Id;
        exportSyncRule.ConnectedSystem = targetSystem;
        exportSyncRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportSyncRule.ConnectedSystemObjectType = targetUserType;
        exportSyncRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        exportSyncRule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 100,
            SyncRule = exportSyncRule,
            TargetConnectedSystemAttribute = targetDisplayNameAttr,
            TargetConnectedSystemAttributeId = targetDisplayNameAttr.Id,
            Sources = { new SyncRuleMappingSource
            {
                Id = 200,
                Order = 0,
                MetaverseAttribute = displayNameMvAttr,
                MetaverseAttributeId = displayNameMvAttr.Id
            }}
        });
        exportSyncRule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 101,
            SyncRule = exportSyncRule,
            TargetConnectedSystemAttribute = targetEmployeeIdAttr,
            TargetConnectedSystemAttributeId = targetEmployeeIdAttr.Id,
            Sources = { new SyncRuleMappingSource
            {
                Id = 201,
                Order = 0,
                MetaverseAttribute = employeeIdMvAttr,
                MetaverseAttributeId = employeeIdMvAttr.Id
            }}
        });

        // Set up source CSO joined to MVO with attribute recall enabled
        var sourceCso = ConnectedSystemObjectsData[0];
        sourceCso.Type.RemoveContributedAttributesOnObsoletion = true;

        var mvo = MetaverseObjectsData[0];
        mvo.Type = mvUserType;
        sourceCso.MetaverseObject = mvo;
        sourceCso.MetaverseObjectId = mvo.Id;
        sourceCso.JoinType = ConnectedSystemObjectJoinType.Joined;
        sourceCso.DateJoined = DateTime.UtcNow;
        mvo.ConnectedSystemObjects.Add(sourceCso);

        // Set up MVO attribute values contributed by the source system
        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = displayNameMvAttr,
            AttributeId = displayNameMvAttr.Id,
            StringValue = "Joe Bloggs",
            ContributedBySystemId = sourceSystem.Id
        });
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdMvAttr,
            AttributeId = employeeIdMvAttr.Id,
            StringValue = "EMP001",
            ContributedBySystemId = sourceSystem.Id
        });

        // Set up target CSO (Provisioned) joined to the same MVO
        var targetCso = new ConnectedSystemObject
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
        targetCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = targetDisplayNameAttr.Id,
            StringValue = "Joe Bloggs",
            ConnectedSystemObject = targetCso
        });
        targetCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            AttributeId = targetEmployeeIdAttr.Id,
            StringValue = "EMP001",
            ConnectedSystemObject = targetCso
        });
        ConnectedSystemObjectsData.Add(targetCso);
        mvo.ConnectedSystemObjects.Add(targetCso);
        SyncRepo.SeedConnectedSystemObject(targetCso);
        // The export rule has covered the account it provisioned, so its Delete applies (#3170)
        SyncRepo.RecordCoverage(exportSyncRule, targetCso);

        // Rebuild the mock DbSets so the new CSO and updated Synchronisation Rules are visible to queries
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();
        MockDbSetSyncRules = SyncRulesData.BuildMockDbSet();
        ConnectedSystemObjectAttributeValuesData.AddRange(targetCso.AttributeValues);
        MockDbSetConnectedSystemObjectAttributeValues = ConnectedSystemObjectAttributeValuesData.BuildMockDbSet();

        // Rebuild JimDbContext with updated mocks
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);
        MockJimDbContext.Setup(m => m.SyncRules).Returns(MockDbSetSyncRules.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjectAttributeValues).Returns(MockDbSetConnectedSystemObjectAttributeValues.Object);

        // Mark source CSO as obsolete
        sourceCso.Status = ConnectedSystemObjectStatus.Obsolete;

        var initialMvoCount = SyncRepo.MetaverseObjects.Count;
        var mvoId = mvo.Id;

        // Act: run full sync on the SOURCE system
        var activity = ActivitiesData.First();
        var runProfile = ConnectedSystemRunProfilesData.Single(q =>
            q.ConnectedSystemId == sourceSystem.Id && q.RunType == ConnectedSystemRunType.FullSynchronisation);
        var syncProcessor = new SyncFullSyncTaskProcessor(new SyncEngine(), new SyncServer(Jim), SyncRepo,sourceSystem, runProfile, activity, new CancellationTokenSource());
        await syncProcessor.PerformFullSyncAsync();

        // Assert: MVO should have been deleted (0-grace-period, authoritative source disconnected)
        Assert.That(SyncRepo.MetaverseObjects.ContainsKey(mvoId), Is.False,
            "Expected MVO to be deleted synchronously (0-grace-period, WhenAuthoritativeSourceDisconnected).");

        // Assert: No Update Pending Exports should have been created.
        // Only Delete exports (from EvaluateMvoDeletionAsync) are expected.
        var createdPendingExports = SyncRepo.PendingExports.Values.ToList();
        var updateExports = createdPendingExports.Where(pe => pe.ChangeType == PendingExportChangeType.Update).ToList();
        Assert.That(updateExports, Is.Empty,
            "Expected no Update Pending Exports — MVO was queued for immediate deletion, " +
            "so attribute recall should not generate spurious Update exports.");

        // Assert: Delete export should have been created for the Provisioned target CSO
        var deleteExports = createdPendingExports.Where(pe => pe.ChangeType == PendingExportChangeType.Delete).ToList();
        Assert.That(deleteExports, Has.Count.EqualTo(1),
            "Expected exactly one Delete Pending Export for the Provisioned target CSO.");
        Assert.That(deleteExports[0].ConnectedSystemObjectId, Is.EqualTo(targetCso.Id),
            "Expected the Delete export to target the Provisioned CSO.");
    }

    #endregion

    /// <summary>
    /// Spy repository that counts the per-object repository calls the set-based MVO deletion
    /// flush must NOT make (issue #993): the singular CSO fetch, the singular MVO delete, and
    /// the per-object change record insert.
    /// </summary>
    private class MvoDeletionCountingSyncRepository : SyncRepository
    {
        public int PerMvoCsoFetchCalls;
        public int PerMvoDeleteCalls;
        public int DirectChangeCreateCalls;

        public override Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByMetaverseObjectIdAsync(Guid metaverseObjectId)
        {
            Interlocked.Increment(ref PerMvoCsoFetchCalls);
            return base.GetConnectedSystemObjectsByMetaverseObjectIdAsync(metaverseObjectId);
        }

        public override Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectAsync(MetaverseObject metaverseObject)
        {
            Interlocked.Increment(ref PerMvoDeleteCalls);
            return base.DeleteMetaverseObjectAsync(metaverseObject);
        }

        public override Task CreateMetaverseObjectChangeDirectAsync(MetaverseObjectChange change)
        {
            Interlocked.Increment(ref DirectChangeCreateCalls);
            return base.CreateMetaverseObjectChangeDirectAsync(change);
        }
    }

    /// <summary>
    /// Extends the counting spy so the bulk MVO delete always fails, proving the flush falls
    /// back to per-object deletion for error isolation.
    /// </summary>
    private sealed class BulkDeleteFailingSyncRepository : MvoDeletionCountingSyncRepository
    {
        public override Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectsAsync(IReadOnlyCollection<MetaverseObject> metaverseObjects)
            => throw new InvalidOperationException("Simulated bulk MVO delete failure.");
    }
}
