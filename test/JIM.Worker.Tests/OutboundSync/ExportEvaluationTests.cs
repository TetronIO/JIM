// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Application.Servers;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.Utilities;
using JIM.Worker.Processors;
using JIM.Worker.Tests.Models;
using JIM.Worker.Tests.Support;
using Microsoft.EntityFrameworkCore;
using MockQueryable.Moq;
using Moq;
using SyncRepository = JIM.InMemoryData.SyncRepository;

namespace JIM.Worker.Tests.OutboundSync;

/// <summary>
/// Tests for ExportEvaluationServer - the Q1 decision to create PendingExports when MVO changes.
/// </summary>
public class ExportEvaluationTests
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
        MockJimDbContext.Setup(m => m.ConnectedSystemObjectTypes).Returns(MockDbSetConnectedSystemObjectTypes.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemPartitions).Returns(MockDbSetConnectedSystemPartitions.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemRunProfiles).Returns(MockDbSetConnectedSystemRunProfiles.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystems).Returns(MockDbSetConnectedSystems.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjectTypes).Returns(MockDbSetMetaverseObjectTypes.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);
        MockJimDbContext.Setup(m => m.PendingExports).Returns(MockDbSetPendingExports.Object);
        MockJimDbContext.Setup(m => m.SyncRules).Returns(MockDbSetSyncRules.Object);

        // Instantiate Jim using the mocked db context.
        // Pass SyncRulesData so the same instances that tests modify are seeded into SyncRepo.
        SyncRepo = TestUtilities.CreateSyncRepository(
            activity: ActivitiesData.First(),
            syncRules: SyncRulesData);
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);
    }

    /// <summary>
    /// Tests that export rules are evaluated based on MVO type matching.
    /// This validates the basic logic of finding applicable export rules for an MVO.
    /// Note: A full integration test would require more complex mocking of repository methods.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_WhenNoExportRulesMatchMvoType_ReturnsEmptyListAsync()
    {
        // Arrange - use an MVO with type that doesn't match any enabled export rules
        var mvo = MetaverseObjectsData[0];

        // Set the MVO type to User
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        // Ensure no export rules match this type by changing all export rules to point to a different type
        foreach (var rule in SyncRulesData.Where(sr => sr.Direction == SyncRuleDirection.Export))
        {
            rule.MetaverseObjectTypeId = 9999; // Non-existent type ID
        }

        var changedAttributes = new List<MetaverseObjectAttributeValue>
        {
            mvo.AttributeValues.First()
        };

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert - no rules should match
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(0), "Expected no PendingExports when no export rules match MVO type");
    }

    /// <summary>
    /// The uncached overload must evaluate a rule targeting the change-origin system too (#1284).
    /// This inverts the original Q3 whole-system-skip test: circular sync is prevented at value level
    /// by no-net-change detection on the production path, not by excluding the system, so the rule is
    /// evaluated and the writeback staged. The production-path suppression of a genuine echo is pinned
    /// by EvaluateExportRulesWithNoNetChangeDetectionAsync_EchoOfCurrentValueToSourceSystem_StagesNothingAsync.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_RuleTargetsChangeOriginSystem_StagesExportAsync()
    {
        // Arrange - the same writeback topology the cached tests use, evaluated without a cache
        var (mvo, _, _, csEmployeeIdAttr, cso, _) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: null);
        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert - the rule was evaluated and the writeback staged onto the joined object
        Assert.That(result, Has.Count.EqualTo(1),
            "A rule targeting the system the change originated from must be evaluated (#1284)");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(cso.Id));
            Assert.That(result[0].AttributeValueChanges.Any(avc => avc.AttributeId == csEmployeeIdAttr.Id && avc.StringValue == "EMP001"),
                Is.True, "The staged change must carry the flowed value");
        }
    }

    /// <summary>
    /// Arranges the writeback-to-source topology (#1284): the seeded user export Synchronisation Rule
    /// repointed at the Dummy Source System with one direct Employee ID flow, a Metaverse Object
    /// carrying an Employee ID value the source system itself contributed, and a JOINED Connected
    /// System Object in that same system, wired into a hand-built evaluation cache. The CSO's stored
    /// value for the flowed attribute is the knob the tests turn: absent or different means the flow
    /// is a genuine change; equal means it is an echo.
    /// </summary>
    private (MetaverseObject Mvo, ConnectedSystem SourceSystem, SyncRule ExportRule,
        ConnectedSystemObjectTypeAttribute CsEmployeeIdAttr, ConnectedSystemObject Cso, ExportEvaluationCache Cache)
        ArrangeWritebackToSourceFixture(string? csoStoredEmployeeId)
    {
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var sourceSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Source System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var csEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == "EmployeeId");
        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        // The value was contributed by the very system the export rule targets. That is the ordinary
        // writeback shape (the source system is where the value came from), and it must not by itself
        // suppress the export; only the target already holding the value may do that.
        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdAttr,
            AttributeId = employeeIdAttr.Id,
            StringValue = "EMP001",
            ContributedBySystem = sourceSystem,
            ContributedBySystemId = sourceSystem.Id
        });

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = sourceSystem.Id;
        exportRule.ConnectedSystem = sourceSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.ObjectMatchingRules = new List<ObjectMatchingRule>();

        exportRule.AttributeFlowRules.Clear();
        var employeeIdMapping = new SyncRuleMapping
        {
            Id = 7001,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = csEmployeeIdAttr,
            TargetConnectedSystemAttributeId = csEmployeeIdAttr.Id
        };
        employeeIdMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 7001,
            Order = 1,
            MetaverseAttribute = employeeIdAttr,
            MetaverseAttributeId = employeeIdAttr.Id
        });
        exportRule.AttributeFlowRules.Add(employeeIdMapping);

        // A JOINED object in the source system, so evaluation takes the Update path (writeback), not
        // provisioning. Its stored value for the flowed attribute is supplied by the caller.
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = sourceSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = ConnectedSystemObjectStatus.Normal,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Joined
        };
        SyncRepo.SeedConnectedSystemObject(cso);

        var csoAttributeValues = new List<ConnectedSystemObjectAttributeValue>();
        if (csoStoredEmployeeId != null)
        {
            csoAttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                ConnectedSystemObject = cso,
                Attribute = csEmployeeIdAttr,
                AttributeId = csEmployeeIdAttr.Id,
                StringValue = csoStoredEmployeeId
            });
        }

        // Attach the stored values to the CSO entity too: the hand-built cache below serves the cached
        // evaluation tests, while the preview tests build their own cache through the repository, which
        // reads the entity's own values.
        foreach (var av in csoAttributeValues)
            cso.AttributeValues.Add(av);

        var cache = new ExportEvaluationCache(
            new Dictionary<int, List<SyncRule>> { { mvUserType.Id, new List<SyncRule> { exportRule } } },
            new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject> { { (mvo.Id, sourceSystem.Id), cso } },
            csoAttributeValues.ToLookup(av => (av.ConnectedSystemObject.Id, av.AttributeId)),
            new List<int> { sourceSystem.Id });

        return (mvo, sourceSystem, exportRule, csEmployeeIdAttr, cso, cache);
    }

    /// <summary>
    /// The heart of #1284: an outbound Synchronisation Rule whose target is the very system the
    /// synchronisation run is reading from must still be evaluated, and a value the target does not
    /// yet hold must stage a writeback. The whole-system Q3 skip suppressed this unconditionally.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_RuleTargetsSourceSystem_StagesWritebackAsync()
    {
        // Arrange - the source system's object does NOT hold the flowed value yet
        var (mvo, _, _, csEmployeeIdAttr, cso, cache) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: null);
        var changedAttributes = mvo.AttributeValues.ToList();

        // Act - the run's source system is also the rule's target
        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes, cache);

        // Assert - the writeback is staged as an Update to the joined object
        Assert.That(result.PendingExports, Has.Count.EqualTo(1),
            "A writeback into the Connected System being synchronised must be staged when the target does not hold the value (#1284)");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.PendingExports[0].ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(result.PendingExports[0].ConnectedSystemObjectId, Is.EqualTo(cso.Id));
            Assert.That(result.PendingExports[0].AttributeValueChanges.Any(avc => avc.AttributeId == csEmployeeIdAttr.Id && avc.StringValue == "EMP001"),
                Is.True, "The staged change must carry the flowed value");
        }
    }

    /// <summary>
    /// The loop-prevention half of #1284's fix: an echo (the target already holds exactly the value
    /// the flow produces) stages nothing, and it must be suppressed by no-net-change detection with
    /// the rule EVALUATED, not by skipping the rule blind. CsoAlreadyCurrentCount is what tells the
    /// two apart: a skipped rule counts nothing, an evaluated-and-suppressed flow counts one.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_EchoOfCurrentValueToSourceSystem_StagesNothingAsync()
    {
        // Arrange - the source system's object already holds the flowed value
        var (mvo, _, _, _, _, cache) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: "EMP001");
        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes, cache);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.PendingExports, Is.Empty,
                "Echoing a value back to the system that already holds it must stage nothing (circular sync prevention)");
            Assert.That(result.CsoAlreadyCurrentCount, Is.EqualTo(1),
                "The echo must be suppressed by no-net-change detection (rule evaluated, value compared), not by skipping the rule");
        }
    }

    /// <summary>
    /// The delta-convergence half of #492: an update that first flows a merged auxiliary class's attribute to
    /// an object lacking the class must add the class in the same export, or the directory refuses the whole
    /// modify with an objectClassViolation. This staging overload is the one the synchronisation engine's
    /// per-page path uses, and it was the only one of the three not calling AddClassMembershipChanges: found
    /// live by Scenario 019, whose convergence export went out carrying jimBadgeNumber with no class add.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_FirstFlowOfAMergedClassesAttribute_AddsTheClassInTheSameExportAsync()
    {
        // Arrange - the writeback fixture, made class-membership-aware: the Connected System composes
        // objectClass, the flowed attribute is a merged auxiliary class's contribution, and the object
        // carries only its structural class (imported, per the documented configuration).
        var (mvo, _, exportRule, csEmployeeIdAttr, cso, cache) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: null);
        var targetUserType = exportRule.ConnectedSystemObjectType!;

        var objectClassAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 7900, Name = "objectClass", Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.MultiValued, ClassName = targetUserType.Name
        };
        targetUserType.Attributes.Add(objectClassAttr);
        targetUserType.Tags.Add(new ConnectedSystemObjectTypeTag { Key = ObjectTypeTags.Keys.ClassMembershipAttribute, Value = "objectClass" });
        var badgeHolder = new ConnectedSystemObjectType { Id = 7901, Name = "badgeHolder", ConnectedSystemId = targetUserType.ConnectedSystemId };
        targetUserType.Extensions.Add(new ConnectedSystemObjectTypeExtension
        {
            BaseObjectTypeId = targetUserType.Id,
            ExtensionObjectTypeId = badgeHolder.Id,
            ExtensionObjectType = badgeHolder
        });
        csEmployeeIdAttr.ClassName = "badgeHolder";

        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            ConnectedSystemObject = cso,
            Attribute = objectClassAttr,
            AttributeId = objectClassAttr.Id,
            StringValue = targetUserType.Name
        });

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes, cache);

        // Assert - one export carrying the attribute AND the class it obliges
        Assert.That(result.PendingExports, Has.Count.EqualTo(1));
        var classChanges = result.PendingExports[0].AttributeValueChanges
            .Where(avc => avc.AttributeId == objectClassAttr.Id)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(classChanges.Select(avc => avc.StringValue), Is.EqualTo(new[] { "badgeHolder" }),
                "the first flow of a merged class's attribute must add that class, and only that class, in the same export");
            Assert.That(classChanges.Single().ChangeType, Is.EqualTo(PendingExportAttributeChangeType.Add),
                "class membership is multi-valued, and the object's existing classes must not be restated");
        }
    }

    /// <summary>
    /// A PendingProvisioning CSO whose Create has already been exported (Status Exported, awaiting
    /// confirmation) must never have that row deleted and replaced when a further attribute change
    /// arrives: that would mean sending a second Create, which most connectors reject for an object that
    /// already exists. The change must instead be appended onto the SAME row, keeping its id, ChangeType
    /// (Create) and Status (Exported) untouched, with the new change queued Pending and any prior
    /// still-awaiting-confirmation change for the same attribute superseded.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_ExistingExportedCreate_AppendsRatherThanReplacesAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;
        var displayNameMvAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.DisplayName);

        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = displayNameMvAttr,
            AttributeId = displayNameMvAttr.Id,
            StringValue = "New Name"
        });

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameCsAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.ObjectMatchingRules = new List<ObjectMatchingRule>();
        exportRule.AttributeFlowRules.Clear();
        exportRule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 9101,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = displayNameCsAttr,
            TargetConnectedSystemAttributeId = displayNameCsAttr.Id,
            Sources = { new SyncRuleMappingSource { Id = 9101, Order = 0, MetaverseAttribute = displayNameMvAttr, MetaverseAttributeId = displayNameMvAttr.Id } }
        });

        // The target CSO: PendingProvisioning, its Create already sent and awaiting confirmation.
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
        SyncRepo.SeedConnectedSystemObject(pendingProvisioningCso);

        // The Create's own exported changes, still awaiting confirmation; the DisplayName one is what the
        // new evaluation must supersede, the unrelated one must survive the append untouched.
        var supersededChange = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            AttributeId = displayNameCsAttr.Id,
            Attribute = displayNameCsAttr,
            StringValue = "Old Name",
            ChangeType = PendingExportAttributeChangeType.Update,
            Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation
        };
        var unrelatedAttr = new ConnectedSystemObjectTypeAttribute { Id = 88001, Name = "Unrelated", Type = AttributeDataType.Text };
        var unrelatedChange = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            AttributeId = unrelatedAttr.Id,
            Attribute = unrelatedAttr,
            StringValue = "Untouched",
            ChangeType = PendingExportAttributeChangeType.Update,
            Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation
        };
        var existingCreatePe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystemObjectId = pendingProvisioningCso.Id,
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Exported,
            SourceMetaverseObjectId = mvo.Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            AttributeValueChanges = [supersededChange, unrelatedChange]
        };
        SyncRepo.SeedPendingExport(existingCreatePe);

        var cache = new ExportEvaluationCache(
            new Dictionary<int, List<SyncRule>> { { mvUserType.Id, new List<SyncRule> { exportRule } } },
            new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject> { { (mvo.Id, targetSystem.Id), pendingProvisioningCso } },
            Array.Empty<ConnectedSystemObjectAttributeValue>().ToLookup(x => (x.ConnectedSystemObject.Id, x.AttributeId)),
            new List<int> { targetSystem.Id });

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(mvo, changedAttributes, cache);

        // Assert - nothing new staged; the existing Create row absorbs the change in place
        Assert.That(result.PendingExports, Is.Empty,
            "the change must be appended onto the existing exported Create, not returned as a new Pending Export");
        Assert.That(SyncRepo.PendingExports.Count, Is.EqualTo(1), "no second Pending Export row for this CSO");

        var persisted = SyncRepo.PendingExports[existingCreatePe.Id];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(persisted.Id, Is.EqualTo(existingCreatePe.Id), "row id preserved");
            Assert.That(persisted.ChangeType, Is.EqualTo(PendingExportChangeType.Create), "ChangeType untouched: never a second Create");
            Assert.That(persisted.Status, Is.EqualTo(PendingExportStatus.Exported), "Status untouched: the Create is still awaiting confirmation");
        }

        var newChange = persisted.AttributeValueChanges.SingleOrDefault(avc => avc.AttributeId == displayNameCsAttr.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(newChange, Is.Not.Null, "the new DisplayName change must be present");
            Assert.That(newChange!.Status, Is.EqualTo(PendingExportAttributeChangeStatus.Pending), "queued, not yet sent");
            Assert.That(newChange.StringValue, Is.EqualTo("New Name"));
            Assert.That(newChange.Id, Is.Not.EqualTo(supersededChange.Id), "a genuinely new change, not the old one mutated in place");
            Assert.That(persisted.AttributeValueChanges.Any(avc => avc.Id == supersededChange.Id), Is.False,
                "the superseded same-attribute change must be removed");
            Assert.That(persisted.AttributeValueChanges.Any(avc => avc.Id == unrelatedChange.Id), Is.True,
                "an unrelated attribute's still-awaiting-confirmation change must survive the append untouched");
        }
    }

    /// <summary>
    /// The append branch's face of the #2039 Phase 2 merge guard: an exported Create whose change was written with an
    /// interim value until an Initial Password is delivered keeps that held change when a further evaluation restates
    /// the very value it asserts. Appended over it, the restatement would be queued Pending and sent the moment the
    /// Create is confirmed, to an account the target will not enable without its password.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_ExistingExportedCreateWithAHeldChange_KeepsItAgainstAnEqualRestatementAsync()
    {
        // Arrange: the scenario of the test above, the Create's DisplayName change held and asserting the value the
        // Metaverse Object still has.
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;
        var displayNameMvAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.DisplayName);
        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = displayNameMvAttr, AttributeId = displayNameMvAttr.Id, StringValue = "Same Name"
        });

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var displayNameCsAttr = targetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.ObjectMatchingRules = new List<ObjectMatchingRule>();
        exportRule.AttributeFlowRules.Clear();
        exportRule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 9101,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = displayNameCsAttr,
            TargetConnectedSystemAttributeId = displayNameCsAttr.Id,
            Sources = { new SyncRuleMappingSource { Id = 9101, Order = 0, MetaverseAttribute = displayNameMvAttr, MetaverseAttributeId = displayNameMvAttr.Id } }
        });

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
        SyncRepo.SeedConnectedSystemObject(pendingProvisioningCso);

        var heldChange = new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            AttributeId = displayNameCsAttr.Id,
            Attribute = displayNameCsAttr,
            StringValue = "Same Name",
            ChangeType = PendingExportAttributeChangeType.Update,
            Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
            ExportAttemptCount = 1,
            AwaitsInitialPassword = true
        };
        var existingCreatePe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystemObjectId = pendingProvisioningCso.Id,
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Exported,
            SourceMetaverseObjectId = mvo.Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            AttributeValueChanges = [heldChange]
        };
        SyncRepo.SeedPendingExport(existingCreatePe);

        var cache = new ExportEvaluationCache(
            new Dictionary<int, List<SyncRule>> { { mvUserType.Id, new List<SyncRule> { exportRule } } },
            new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject> { { (mvo.Id, targetSystem.Id), pendingProvisioningCso } },
            Array.Empty<ConnectedSystemObjectAttributeValue>().ToLookup(x => (x.ConnectedSystemObject.Id, x.AttributeId)),
            new List<int> { targetSystem.Id });

        // Act
        await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(mvo, mvo.AttributeValues.ToList(), cache);

        // Assert
        var displayNameChanges = SyncRepo.PendingExports[existingCreatePe.Id].AttributeValueChanges
            .Where(avc => avc.AttributeId == displayNameCsAttr.Id)
            .ToList();
        Assert.That(displayNameChanges, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(displayNameChanges[0].Id, Is.EqualTo(heldChange.Id), "the held change stands; nothing replaced it");
            Assert.That(displayNameChanges[0].AwaitsInitialPassword, Is.True);
            Assert.That(displayNameChanges[0].Status, Is.EqualTo(PendingExportAttributeChangeStatus.ExportedPendingConfirmation));
        }
    }

    /// <summary>
    /// The deprovisioning face of #1284: a Metaverse Object that falls out of an outbound rule's scope
    /// must be deprovisioned from the rule's target system even when that system is the one being
    /// synchronised. The whole-system Q3 skip silently suppressed scope-out deprovisioning too.
    /// </summary>
    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_ScopedOutOfSourceSystem_DeprovisionsAsync()
    {
        // Arrange - scope the rule so the Metaverse Object fails it, and make scope-out destructive
        var (mvo, _, exportRule, _, cso, cache) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: "EMP001");
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        exportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = new List<SyncRuleScopingCriteria>
            {
                new()
                {
                    MetaverseAttribute = employeeIdAttr,
                    MetaverseAttributeId = employeeIdAttr.Id,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "SOMEBODY_ELSE",
                    CaseSensitive = true
                }
            }
        });

        SyncRepo.RecordCoverage(exportRule, cso); // the rule has covered the account it now deprovisions (#3170)

        // Act - the run's source system is also the rule's target
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo, cache);

        // Assert - the out-of-scope object is deprovisioned from its own source system
        Assert.That(result, Has.Count.EqualTo(1),
            "Scope-out must deprovision from the rule's target system even when that system is the run's source (#1284)");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
            Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(cso.Id));
        }
    }

    /// <summary>
    /// A scope exit records which rule's Deprovisioning Action decided the account's fate, whichever way it went,
    /// so the run can name it on the Deprovision Queued or Target Disconnected outcome it reports (#1811).
    /// </summary>
    [TestCase(OutboundDeprovisionAction.Delete)]
    [TestCase(OutboundDeprovisionAction.Disconnect)]
    public async Task EvaluateOutOfScopeExportsAsync_ScopeExit_RecordsTheRuleThatDecidedAsync(OutboundDeprovisionAction action)
    {
        // Arrange - scope the rule so the Metaverse Object fails it
        var (mvo, _, exportRule, _, cso, cache) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: "EMP001");
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        exportRule.OutboundDeprovisionAction = action;
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = new List<SyncRuleScopingCriteria>
            {
                new()
                {
                    MetaverseAttribute = employeeIdAttr,
                    MetaverseAttributeId = employeeIdAttr.Id,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "SOMEBODY_ELSE",
                    CaseSensitive = true
                }
            }
        });
        var workingSet = new ExportEvaluationWorkingSet();

        SyncRepo.RecordCoverage(exportRule, cso); // the rule has covered the account it now deprovisions (#3170)

        // Act
        await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo, cache, workingSet);

        // Assert
        if (action == OutboundDeprovisionAction.Delete)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(workingSet.TryGetDeprovisioningRule(cso.Id, out var decidingRule), Is.True);
                Assert.That(decidingRule.Id, Is.EqualTo(exportRule.Id));
                Assert.That(decidingRule.Name, Is.EqualTo(exportRule.Name));
            }
        }
        else
        {
            Assert.That(workingSet.Disconnections, Has.Count.EqualTo(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(workingSet.Disconnections[0].SyncRuleId, Is.EqualTo(exportRule.Id));
                Assert.That(workingSet.Disconnections[0].SyncRuleName, Is.EqualTo(exportRule.Name));
            }
        }
    }

    /// <summary>
    /// Repoints the seeded user export Synchronisation Rule at the Dummy Target System and its
    /// TARGET_USER object type, with the given deprovisioning action. The seeded export rules all
    /// point at the source system, so without this the MVO-deletion cascade finds no rule matching
    /// a target-system CSO. Returns the rule so callers can tweak it further.
    /// </summary>
    private SyncRule ArrangeDeletionExportRule(OutboundDeprovisionAction action)
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.MetaverseObjectType = mvUserType;
        exportRule.OutboundDeprovisionAction = action;
        return exportRule;
    }

    /// <summary>
    /// Creates a CSO of the given join type in the Dummy Target System, joined to the MVO,
    /// and seeds it into both data stores.
    /// </summary>
    private ConnectedSystemObject ArrangeJoinedTargetCso(MetaverseObject mvo, ConnectedSystemObjectJoinType joinType)
    {
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = joinType
        };

        ConnectedSystemObjectsData.Add(cso);
        SyncRepo.SeedConnectedSystemObject(cso);

        // Every enabled export rule for the account's system and Object Type has covered it, so each one's Deprovisioning Action
        // applies when it is deprovisioned (#3170): no export rule manages these accounts.
        foreach (var coveringRule in SyncRulesData.Where(rule => rule.Enabled && rule.Direction == SyncRuleDirection.Export &&
                                                                 rule.ConnectedSystemId == cso.ConnectedSystemId &&
                                                                 rule.ConnectedSystemObjectTypeId == cso.TypeId))
            SyncRepo.RecordCoverage(coveringRule, cso);

        return cso;
    }

    /// <summary>
    /// Tests that the MVO-deletion cascade honours the export Synchronisation Rule's
    /// OutboundDeprovisionAction (issue #655): a Provisioned CSO under a Delete-action rule
    /// gets a delete Pending Export.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_ProvisionedCsoWithDeleteActionRule_CreatesDeleteExportAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var provisionedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.GreaterThan(0), "Expected delete PendingExport for CSO under a Delete-action rule");
        Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
        Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(provisionedCso.Id));
    }

    /// <summary>
    /// Deleting a Metaverse Object whose provisioning was never exported cancels that provisioning outright,
    /// whatever the export Synchronisation Rule's deprovisioning action (or with no matching rule at all): the
    /// object does not exist in the target system, so there is nothing to delete there and nothing to leave
    /// behind. Found live in Scenario 004's leftover data: the unsent Create was being replaced with a Delete that
    /// carried no identifier, which failed the export and left a CSO no import could ever confirm away.
    /// </summary>
    [TestCase(OutboundDeprovisionAction.Delete)]
    [TestCase(OutboundDeprovisionAction.Disconnect)]
    public async Task EvaluateMvoDeletionAsync_PendingProvisioningCsoNeverExported_CancelsTheProvisioningAsync(OutboundDeprovisionAction action)
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(action);
        var cso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        var unsentCreate = ArrangePendingExport(cso, mvo, PendingExportChangeType.Create, PendingExportStatus.Pending);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Empty, "Nothing exists in the target system, so no Delete may be staged");
            Assert.That(SyncRepo.PendingExports.ContainsKey(unsentCreate.Id), Is.False, "The unsent Create must be cancelled");
            Assert.That(SyncRepo.PendingExports.Values.Any(pe => pe.ConnectedSystemObjectId == cso.Id), Is.False,
                "No Pending Export of any kind may remain for the cancelled CSO");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.False,
                "The never-provisioned CSO must be removed, not left stranded in the connector space");
        }
    }

    /// <summary>
    /// The cancellation is confined to provisioning that was provably never exported. A Create already handed to
    /// a Connector may have produced an object in the target system, so the Delete must still be staged.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_PendingProvisioningCsoWhoseCreateWasSent_StillStagesADeleteAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var cso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        ArrangePendingExport(cso, mvo, PendingExportChangeType.Create, PendingExportStatus.Exported);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        Assert.That(result, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.True);
        }
    }

    /// <summary>
    /// A Pending Provisioning CSO carrying NO Pending Export has been exported, not skipped: an auto-confirming
    /// export (the file-based path) deletes the Create the moment it succeeds, while the CSO stays Pending
    /// Provisioning until an import sees the object. The object exists in the target system, so deleting the
    /// Metaverse Object must deprovision it. Cancelling here removed the CSO and staged nothing, orphaning a live
    /// object in the target with nothing left in JIM to delete it (reproduced on the dev stack).
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_PendingProvisioningCsoWithNoPendingExport_WasExportedSoStagesADeleteAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var cso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        Assert.That(result, Has.Count.EqualTo(1), "The exported object must be deprovisioned, not abandoned in the target system");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
            Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(cso.Id));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.True,
                "The CSO is JIM's only handle on the target object; it must survive until the Delete is dealt with");
        }
    }

    /// <summary>
    /// A cancelled CSO must not disturb its siblings: a live CSO joined to the same Metaverse Object is
    /// handled exactly as before.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_NeverExportedCsoBesideALiveOne_CancelsOneAndDisconnectsTheOtherAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var neverExportedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);
        neverExportedCso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        ArrangePendingExport(neverExportedCso, mvo, PendingExportChangeType.Create, PendingExportStatus.Pending);

        // The live sibling sits in the source system (one CSO per Metaverse Object per Connected System), which
        // no export Synchronisation Rule targets here, so its fate is disconnect-only.
        var sourceSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Source System");
        var sourceUserType = ConnectedSystemObjectTypesData.First(t => t.ConnectedSystemId == sourceSystem.Id);
        var liveCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = sourceSystem.Id,
            Type = sourceUserType,
            TypeId = sourceUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Joined
        };
        ConnectedSystemObjectsData.Add(liveCso);
        SyncRepo.SeedConnectedSystemObject(liveCso);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Empty);
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(neverExportedCso.Id), Is.False);
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(liveCso.Id), Is.True, "A live CSO is never removed by the cancellation");
            Assert.That(SyncRepo.ConnectedSystemObjects[liveCso.Id].MetaverseObjectId, Is.Null, "The live CSO is still disconnected as before");
        }
    }

    /// <summary>
    /// Tests the headline issue #655 behaviour: a Joined (not Provisioned) CSO under a Delete-action
    /// export Synchronisation Rule now gets a delete Pending Export when its MVO is deleted. The
    /// CSO's join type no longer gates deprovisioning; the rule's action does.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_JoinedCsoWithDeleteActionRule_CreatesDeleteExportAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var joinedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Joined);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(1), "Expected a delete PendingExport for a Joined CSO under a Delete-action rule (issue #655)");
        Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
        Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(joinedCso.Id));
    }

    /// <summary>
    /// Tests the deliberate issue #655 behaviour change: a Provisioned CSO under a Disconnect-action
    /// (default) export Synchronisation Rule is disconnected only; no delete Pending Export is
    /// created, even though JIM originally provisioned the CSO.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_ProvisionedCsoWithDisconnectActionRule_DisconnectsWithoutDeleteExportAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Disconnect);
        var provisionedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(0), "Expected no delete PendingExport when the rule's action is Disconnect");
        Assert.That(provisionedCso.MetaverseObjectId, Is.Null, "The CSO must still be disconnected from its MVO");
        Assert.That(provisionedCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined));
    }

    /// <summary>
    /// A Disconnect leaves the account in place, unmanaged, and queues nothing, so the working set is the only
    /// record that the deletion did anything to it. It names the rule whose Deprovisioning Action decided that,
    /// so the run can report the account left behind rather than recording nothing at all (#1811).
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_DisconnectActionRule_RecordsTheDisconnectionNamingTheRuleAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var exportRule = ArrangeDeletionExportRule(OutboundDeprovisionAction.Disconnect);
        var provisionedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);
        var workingSet = new ExportEvaluationWorkingSet();

        // Act
        await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo, workingSet: workingSet);

        // Assert
        Assert.That(workingSet.Disconnections, Has.Count.EqualTo(1));
        var disconnection = workingSet.Disconnections[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(disconnection.ConnectedSystemObjectId, Is.EqualTo(provisionedCso.Id));
            Assert.That(disconnection.ConnectedSystemId, Is.EqualTo(provisionedCso.ConnectedSystemId));
            Assert.That(disconnection.MetaverseObjectId, Is.EqualTo(mvo.Id));
            Assert.That(disconnection.SyncRuleId, Is.EqualTo(exportRule.Id));
            Assert.That(disconnection.SyncRuleName, Is.EqualTo(exportRule.Name));
        }
    }

    /// <summary>
    /// The Delete side of the same question: which rule's Deprovisioning Action queued the delete. Several rules
    /// can cover one account and Delete wins, so it is captured from the decision rather than guessed later (#1811).
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_DeleteActionRule_RecordsTheRuleThatQueuedTheDeleteAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var exportRule = ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var provisionedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);
        var workingSet = new ExportEvaluationWorkingSet();

        // Act
        await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo, workingSet: workingSet);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(workingSet.TryGetDeprovisioningRule(provisionedCso.Id, out var decidingRule), Is.True);
            Assert.That(decidingRule.Id, Is.EqualTo(exportRule.Id));
            Assert.That(decidingRule.Name, Is.EqualTo(exportRule.Name));
            Assert.That(workingSet.Disconnections, Is.Empty, "A queued delete is reported as a delete, not also as a disconnection");
        }
    }

    /// <summary>
    /// A joined object no export rule covers (a source system's record, or one whose rule has gone) is still
    /// disconnected, but no Deprovisioning Action decided anything about it, so it is not reported as an account
    /// left in place in a target system.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_NoMatchingExportRule_RecordsNoDisconnectionAsync()
    {
        // Arrange: deliberately no ArrangeDeletionExportRule call
        var mvo = MetaverseObjectsData[0];
        ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);
        var workingSet = new ExportEvaluationWorkingSet();

        // Act
        await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo, workingSet: workingSet);

        // Assert
        Assert.That(workingSet.Disconnections, Is.Empty);
    }

    /// <summary>
    /// Tests the safe default: when no export Synchronisation Rule matches the CSO's system and
    /// object type, the CSO is disconnected only; no delete Pending Export is created.
    /// The seeded export rules point at the source system, so nothing matches the target CSO.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_NoMatchingExportRule_DisconnectsWithoutDeleteExportAsync()
    {
        // Arrange: deliberately no ArrangeDeletionExportRule call
        var mvo = MetaverseObjectsData[0];
        var provisionedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(0), "Expected no delete PendingExport when no export rule matches the CSO");
        Assert.That(provisionedCso.MetaverseObjectId, Is.Null, "The CSO must still be disconnected from its MVO");
    }

    /// <summary>
    /// Tests conflict resolution: when two enabled export Synchronisation Rules match the same CSO
    /// with different deprovisioning actions, Delete wins (the most explicit admin intent).
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_ConflictingDeprovisionActions_DeleteWinsAsync()
    {
        // Arrange: rule 1 says Disconnect, a second rule with the same triple says Delete
        var mvo = MetaverseObjectsData[0];
        var disconnectRule = ArrangeDeletionExportRule(OutboundDeprovisionAction.Disconnect);
        var deleteRule = new SyncRule
        {
            Id = 99,
            ConnectedSystemId = disconnectRule.ConnectedSystemId,
            ConnectedSystem = disconnectRule.ConnectedSystem,
            Name = "Dummy User Export Synchronisation Rule 2",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ConnectedSystemObjectTypeId = disconnectRule.ConnectedSystemObjectTypeId,
            ConnectedSystemObjectType = disconnectRule.ConnectedSystemObjectType,
            MetaverseObjectTypeId = disconnectRule.MetaverseObjectTypeId,
            MetaverseObjectType = disconnectRule.MetaverseObjectType,
            OutboundDeprovisionAction = OutboundDeprovisionAction.Delete
        };
        SyncRulesData.Add(deleteRule);
        SyncRepo.SeedSyncRule(deleteRule);

        var joinedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Joined);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(1), "Expected Delete to win when matching rules conflict");
        Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
        Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(joinedCso.Id));
    }

    /// <summary>
    /// Tests the defensive path: an MVO with no Type cannot be matched to any export
    /// Synchronisation Rule, so its CSOs are disconnected without delete Pending Exports.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_MvoWithNoType_DisconnectsWithoutDeleteExportAsync()
    {
        // Arrange: a Delete-action rule exists, but the MVO has no Type to match it by
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var typelessMvo = new MetaverseObject { Id = Guid.NewGuid() };
        MetaverseObjectsData.Add(typelessMvo);
        SyncRepo.SeedMetaverseObject(typelessMvo);
        var provisionedCso = ArrangeJoinedTargetCso(typelessMvo, ConnectedSystemObjectJoinType.Provisioned);
        typelessMvo.ConnectedSystemObjects.Add(provisionedCso);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(typelessMvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(0), "Expected no delete PendingExport for an MVO with no Type");
        Assert.That(provisionedCso.MetaverseObjectId, Is.Null, "The CSO must still be disconnected from its MVO");
    }

    /// <summary>
    /// Tests that all join types are treated equally under a Delete-action rule (issue #655):
    /// Provisioned, Joined and Projected CSOs joined to the same MVO all get delete Pending
    /// Exports, and all are disconnected.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionsAsync_MixedJoinTypesWithDeleteActionRule_CreatesDeleteExportsForAllJoinedCsosAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var csos = new List<ConnectedSystemObject>
        {
            ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned),
            ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Joined),
            ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Projected)
        };

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionsAsync(new[] { mvo });

        // Assert
        Assert.That(result, Has.Count.EqualTo(3), "Expected one delete PendingExport per CSO regardless of join type");
        Assert.That(result.All(pe => pe.ChangeType == PendingExportChangeType.Delete), Is.True);
        foreach (var cso in csos)
        {
            Assert.That(result.Any(pe => pe.ConnectedSystemObjectId == cso.Id), Is.True,
                $"Expected a delete PendingExport for CSO with join type {cso.JoinType}");
            Assert.That(cso.MetaverseObjectId, Is.Null, $"CSO {cso.Id} must be disconnected from its MVO");
        }
    }

    /// <summary>
    /// Tests that when MVO deletion creates a delete export for a Provisioned CSO,
    /// the secondary external ID (e.g., DN for LDAP) is stored in AttributeValueChanges.
    /// This is critical for synchronous MVO deletion scenarios where the CSO may be deleted
    /// before the export runs.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_WhenCsoHasSecondaryExternalId_StoresItInAttributeValueChangesAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var deleteRule = ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var dnAttribute = targetUserType.Attributes.Single(a => a.Name == "distinguishedName");

        // Create a provisioned CSO joined to the MVO with a DN value
        var provisionedCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned,
            SecondaryExternalIdAttributeId = dnAttribute.Id
        };

        // Add the DN attribute value to the CSO
        var expectedDn = "CN=Test User,OU=Users,DC=example,DC=com";
        provisionedCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            Attribute = dnAttribute,
            AttributeId = dnAttribute.Id,
            StringValue = expectedDn
        });

        ConnectedSystemObjectsData.Add(provisionedCso);
        SyncRepo.SeedConnectedSystemObject(provisionedCso);
        SyncRepo.RecordCoverage(deleteRule, provisionedCso); // the rule has covered the account (#3170)

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(1), "Expected one delete PendingExport");
        Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
        Assert.That(result[0].AttributeValueChanges, Is.Not.Empty, "Expected AttributeValueChanges to contain the DN");
        Assert.That(result[0].AttributeValueChanges.Count, Is.EqualTo(1));
        Assert.That(result[0].AttributeValueChanges[0].AttributeId, Is.EqualTo(dnAttribute.Id));
        Assert.That(result[0].AttributeValueChanges[0].StringValue, Is.EqualTo(expectedDn), "DN should be stored in AttributeValueChanges");
    }

    /// <summary>
    /// Tests that EvaluateMvoDeletionAsync skips creating a duplicate Delete PE when one already exists.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_WhenDeletePeAlreadyExists_SkipsDuplicateCreationAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var provisionedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);

        // Pre-populate with an existing Delete PE for this CSO
        // Must set ConnectedSystemObject navigation property because mock DbSet doesn't auto-load it
        var existingDeletePe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystemObjectId = provisionedCso.Id,
            ConnectedSystemObject = provisionedCso,
            ChangeType = PendingExportChangeType.Delete,
            Status = PendingExportStatus.Exported,
            SourceMetaverseObjectId = mvo.Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        PendingExportsData.Add(existingDeletePe);
        SyncRepo.SeedPendingExport(existingDeletePe);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert — should return the existing PE, not create a new one
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(1), "Should return exactly one PE");
        Assert.That(result[0].Id, Is.EqualTo(existingDeletePe.Id), "Should return the existing Delete PE, not a new one");
        Assert.That(SyncRepo.PendingExports.Count, Is.EqualTo(1), "Should NOT create a new PE when Delete PE already exists");
    }

    /// <summary>
    /// Tests that EvaluateMvoDeletionAsync replaces an existing Create PE with a Delete PE.
    /// This can happen when a CSO was provisioned but never exported before the MVO is deleted.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_WhenCreatePeExists_ReplacesWithDeletePeAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var provisionedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);

        // Pre-populate with an existing Create PE for this CSO (not yet exported)
        // Must set ConnectedSystemObject navigation property because mock DbSet doesn't auto-load it
        var existingCreatePe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystemObjectId = provisionedCso.Id,
            ConnectedSystemObject = provisionedCso,
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Pending,
            SourceMetaverseObjectId = mvo.Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        PendingExportsData.Add(existingCreatePe);
        SyncRepo.SeedPendingExport(existingCreatePe);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert — should create a new Delete PE (replacing the Create PE)
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(1), "Should return exactly one PE");
        Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete), "Should be a Delete PE");
        Assert.That(result[0].Id, Is.Not.EqualTo(existingCreatePe.Id), "Should be a new PE, not the old Create PE");
        Assert.That(SyncRepo.PendingExports.Values.Count(pe => pe.ChangeType == PendingExportChangeType.Delete), Is.EqualTo(1),
            "Should create exactly one new Delete PE");
    }

    /// <summary>
    /// Tests that when EvaluateMvoDeletionAsync replaces an existing non-Delete Pending Export, the
    /// replaced Pending Export is removed from the store together with its attribute value changes;
    /// none of them may leak onto the replacement Delete Pending Export. Pins the delete-path fetch
    /// behaviour across the lean-fetch call-site change (issue #986): child-row disposal on delete
    /// relies on the fetched entity having its AttributeValueChanges loaded.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_WhenCreatePeWithAttributeChangesExists_ReplacementDisposesOldPeAndChangesAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var targetAttribute = targetUserType.Attributes.First(a => a.Type == AttributeDataType.Text);
        var provisionedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);

        // Pre-populate with an existing Create PE carrying attribute value changes
        // Must set ConnectedSystemObject navigation property because mock DbSet doesn't auto-load it
        var existingCreatePe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystemObjectId = provisionedCso.Id,
            ConnectedSystemObject = provisionedCso,
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Pending,
            SourceMetaverseObjectId = mvo.Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        existingCreatePe.AttributeValueChanges.Add(new PendingExportAttributeValueChange
        {
            Id = Guid.NewGuid(),
            PendingExportId = existingCreatePe.Id,
            Attribute = targetAttribute,
            AttributeId = targetAttribute.Id,
            ChangeType = PendingExportAttributeChangeType.Add,
            StringValue = "stale value from the replaced Create PE"
        });
        PendingExportsData.Add(existingCreatePe);
        SyncRepo.SeedPendingExport(existingCreatePe);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert: the old Create PE and its changes are gone; the replacement carries none of them
        Assert.That(result.Count, Is.EqualTo(1), "Should return exactly one PE");
        Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete), "Should be a Delete PE");
        Assert.That(SyncRepo.PendingExports.ContainsKey(existingCreatePe.Id), Is.False,
            "The replaced Create PE should be removed from the store");
        Assert.That(SyncRepo.PendingExports.Count, Is.EqualTo(1), "Only the replacement Delete PE should remain");
        Assert.That(result[0].AttributeValueChanges.Any(avc => avc.StringValue == "stale value from the replaced Create PE"),
            Is.False, "No attribute value change from the replaced PE may leak onto the replacement");
    }

    /// <summary>
    /// Tests that a supplied export evaluation cache is honoured (issue #655): the cache's rules
    /// drive the deprovisioning decisions and no Synchronisation Rule reload hits the repository.
    /// The repository's rules deliberately match nothing; only the cache carries a matching
    /// Delete-action rule.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionsAsync_WithProvidedCache_UsesCacheRulesAsync()
    {
        // Arrange: repository rules untouched (they point at the source system, matching nothing)
        var mvo = MetaverseObjectsData[0];
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        var joinedCso = ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Joined);

        var cacheOnlyRule = new SyncRule
        {
            Id = 98,
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Name = "Cache-Only User Export Synchronisation Rule",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ConnectedSystemObjectTypeId = targetUserType.Id,
            ConnectedSystemObjectType = targetUserType,
            MetaverseObjectTypeId = mvUserType.Id,
            MetaverseObjectType = mvUserType,
            OutboundDeprovisionAction = OutboundDeprovisionAction.Delete
        };
        SyncRepo.RecordCoverage(cacheOnlyRule, joinedCso); // the rule has covered the account (#3170)
        var cache = new ExportEvaluationCache(
            new Dictionary<int, List<SyncRule>> { [mvUserType.Id] = [cacheOnlyRule] },
            new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>(),
            Array.Empty<ConnectedSystemObjectAttributeValue>().ToLookup(x => (x.ConnectedSystemObject.Id, x.AttributeId)),
            new List<int> { targetSystem.Id });

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionsAsync([mvo], cache);

        // Assert
        Assert.That(result, Has.Count.EqualTo(1), "Expected the cache's Delete-action rule to drive the deprovisioning decision");
        Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(joinedCso.Id));
        Assert.That(SyncRepo.GetAllSyncRulesCallCount, Is.EqualTo(0),
            "No Synchronisation Rule reload may hit the repository when a cache is supplied");
    }

    /// <summary>
    /// Tests the set-based deletion evaluation (issue #993) with a genuinely mixed batch: three
    /// MVOs whose CSOs fall under a Delete-action export Synchronisation Rule and are respectively
    /// fresh (no Pending Export), carrying an existing Delete Pending Export (must be reused), and
    /// carrying an existing Create Pending Export (must be replaced), plus a fourth MVO whose CSO
    /// has a different object type that no export rule matches (disconnect only, no delete PE).
    /// The per-CSO collision policy must be applied independently within the one call, and every
    /// CSO must end up disconnected from its MVO.
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionsAsync_MixedCollisionStates_AppliesPolicyPerCsoAsync()
    {
        // Arrange
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var sourceGroupType = ConnectedSystemObjectTypesData.Single(t => t.Name == "SOURCE_GROUP");
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        var deleteRule = ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);

        var mvos = new List<MetaverseObject>();
        var csos = new List<ConnectedSystemObject>();
        for (var i = 0; i < 4; i++)
        {
            var mvo = new MetaverseObject { Id = Guid.NewGuid(), Type = mvUserType };
            // the fourth CSO's object type is not matched by any export rule: disconnect only, no delete PE
            var csoType = i < 3 ? targetUserType : sourceGroupType;
            var cso = new ConnectedSystemObject
            {
                Id = Guid.NewGuid(),
                ConnectedSystemId = targetSystem.Id,
                Type = csoType,
                TypeId = csoType.Id,
                MetaverseObject = mvo,
                MetaverseObjectId = mvo.Id,
                JoinType = i < 3 ? ConnectedSystemObjectJoinType.Provisioned : ConnectedSystemObjectJoinType.Joined,
                DateJoined = DateTime.UtcNow
            };
            mvo.ConnectedSystemObjects.Add(cso);
            MetaverseObjectsData.Add(mvo);
            ConnectedSystemObjectsData.Add(cso);
            SyncRepo.SeedMetaverseObject(mvo);
            SyncRepo.SeedConnectedSystemObject(cso);
            mvos.Add(mvo);
            csos.Add(cso);
        }

        // The rule has covered the three accounts of its Object Type (#3170); the fourth is not its to decide
        SyncRepo.RecordCoverage(deleteRule, csos.Take(3).ToArray());

        // CSO 1 carries an existing Delete PE (must be reused)
        var existingDeletePe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystemObjectId = csos[1].Id,
            ConnectedSystemObject = csos[1],
            ChangeType = PendingExportChangeType.Delete,
            Status = PendingExportStatus.Exported,
            SourceMetaverseObjectId = mvos[1].Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        SyncRepo.SeedPendingExport(existingDeletePe);

        // CSO 2 carries an existing Create PE (must be replaced with a Delete PE)
        var existingCreatePe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystemObjectId = csos[2].Id,
            ConnectedSystemObject = csos[2],
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Pending,
            SourceMetaverseObjectId = mvos[2].Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        SyncRepo.SeedPendingExport(existingCreatePe);

        // Act: one set-based call for the whole batch
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionsAsync(mvos);

        // Assert: three Delete PEs (fresh create, reuse, replacement); the unmatched CSO gets none
        Assert.That(result, Has.Count.EqualTo(3), "Expected one Delete PE per CSO matched by the Delete-action rule");
        Assert.That(result.All(pe => pe.ChangeType == PendingExportChangeType.Delete), Is.True);

        var freshPe = result.SingleOrDefault(pe => pe.ConnectedSystemObjectId == csos[0].Id);
        Assert.That(freshPe, Is.Not.Null, "Expected a new Delete PE for the fresh CSO");

        var reusedPe = result.SingleOrDefault(pe => pe.ConnectedSystemObjectId == csos[1].Id);
        Assert.That(reusedPe, Is.Not.Null);
        Assert.That(reusedPe!.Id, Is.EqualTo(existingDeletePe.Id), "The existing Delete PE must be reused, not duplicated");

        var replacementPe = result.SingleOrDefault(pe => pe.ConnectedSystemObjectId == csos[2].Id);
        Assert.That(replacementPe, Is.Not.Null);
        Assert.That(replacementPe!.Id, Is.Not.EqualTo(existingCreatePe.Id), "The Create PE must be replaced by a new Delete PE");
        Assert.That(SyncRepo.PendingExports.ContainsKey(existingCreatePe.Id), Is.False, "The replaced Create PE must be removed");

        Assert.That(result.Any(pe => pe.ConnectedSystemObjectId == csos[3].Id), Is.False,
            "The CSO with no matching export rule must not get a delete PE");

        // Assert: every CSO is disconnected from its MVO
        foreach (var cso in csos)
        {
            Assert.That(cso.MetaverseObjectId, Is.Null, $"CSO {cso.Id} must be disconnected from its MVO");
            Assert.That(cso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined));
            Assert.That(cso.DateJoined, Is.Null);
        }
    }

    #region EvaluateOutOfScopeExportsAsync (cascade) — Delete-PE collision handling

    /// <summary>
    /// Pushes the MVO out of the export rule's scope (so the cascade fires) and configures
    /// the rule with <c>OutboundDeprovisionAction.Delete</c>. Returns the provisioned CSO so
    /// callers can pre-seed an existing PendingExport on it.
    /// </summary>
    private ConnectedSystemObject ArrangeCascadeDeleteWithOutOfScopeMvo(MetaverseObject mvo)
    {
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;

        // Scope criterion that the MVO cannot satisfy (its EmployeeId is "E123").
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = new List<SyncRuleScopingCriteria>
            {
                new()
                {
                    MetaverseAttribute = employeeIdAttr,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "OUT-OF-SCOPE-MARKER"
                }
            }
        });

        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // The Rule must target the same Connected System Object Type as the object it deprovisions, as the
        // sibling arrange helpers in this fixture already do. A Rule pointed at a different Object Type would
        // be deprovisioning an object it does not own, which #1331 now detects and refuses.
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;

        var provisionedCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = exportRule.ConnectedSystemId,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Provisioned
        };

        ConnectedSystemObjectsData.Add(provisionedCso);
        SyncRepo.SeedConnectedSystemObject(provisionedCso);
        SyncRepo.RecordCoverage(exportRule, provisionedCso); // the rule has covered the account it now deprovisions (#3170)
        return provisionedCso;
    }

    /// <summary>
    /// Tests the bug repro: when the cascade fires and the target CSO still has an
    /// <c>Exported</c>-status PE from a prior export (the next confirming import hasn't
    /// reconciled it away yet), creating a Delete PE used to throw a unique-constraint
    /// violation against PostgreSQL's PendingExports index. After the fix, the cascade
    /// reuses the existing Delete PE rather than duplicating it.
    /// </summary>
    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_WhenDeletePeAlreadyExistsOnTargetCso_ReusesItAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var cso = ArrangeCascadeDeleteWithOutOfScopeMvo(mvo);

        var existingDeletePe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = cso.ConnectedSystemId,
            ConnectedSystemObjectId = cso.Id,
            ConnectedSystemObject = cso,
            ChangeType = PendingExportChangeType.Delete,
            Status = PendingExportStatus.Exported,
            SourceMetaverseObjectId = mvo.Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        PendingExportsData.Add(existingDeletePe);
        SyncRepo.SeedPendingExport(existingDeletePe);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(1), "Cascade should still report exactly one PE");
        Assert.That(result[0].Id, Is.EqualTo(existingDeletePe.Id), "Cascade should reuse the existing Delete PE, not duplicate it");
        Assert.That(SyncRepo.PendingExports.Count, Is.EqualTo(1), "Repo must still contain exactly one PE");
    }

    /// <summary>
    /// When a non-Delete PE (typically a stale Create from provisioning that never
    /// completed an export round-trip) is attached to the target CSO at cascade time,
    /// it is deleted and replaced with a Delete PE.
    /// </summary>
    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_WhenCreatePeExistsOnTargetCso_ReplacesWithDeletePeAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var cso = ArrangeCascadeDeleteWithOutOfScopeMvo(mvo);

        var existingCreatePe = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = cso.ConnectedSystemId,
            ConnectedSystemObjectId = cso.Id,
            ConnectedSystemObject = cso,
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Pending,
            SourceMetaverseObjectId = mvo.Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5)
        };
        PendingExportsData.Add(existingCreatePe);
        SyncRepo.SeedPendingExport(existingCreatePe);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(1), "Cascade should produce exactly one PE");
        Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete), "Cascade should produce a Delete PE");
        Assert.That(result[0].Id, Is.Not.EqualTo(existingCreatePe.Id), "The Create PE should have been replaced");
        Assert.That(SyncRepo.PendingExports.Values.Count(pe => pe.ChangeType == PendingExportChangeType.Delete), Is.EqualTo(1),
            "Repo should contain exactly one Delete PE");
        Assert.That(SyncRepo.PendingExports.Values.Any(pe => pe.Id == existingCreatePe.Id), Is.False,
            "The original Create PE should have been removed");
    }

    /// <summary>
    /// Baseline cascade behaviour: no existing PE, a fresh Delete PE is created.
    /// </summary>
    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_WhenNoExistingPe_CreatesNewDeletePeAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var cso = ArrangeCascadeDeleteWithOutOfScopeMvo(mvo);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(1), "Cascade should produce exactly one PE");
        Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
        Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(cso.Id));
        Assert.That(result[0].SourceMetaverseObjectId, Is.EqualTo(mvo.Id));
    }

    /// <summary>
    /// A Pending Provisioning CSO whose Create was never sent has no counterpart in the target system. When its
    /// Metaverse Object falls out of scope, the provisioning is cancelled outright: staging a Delete would send a
    /// Connector a delete for an object that was never created, carrying no identifier to delete it by, and the
    /// CSO could then never be confirmed away (deletion detection cannot see a CSO with no external ID).
    /// </summary>
    [TestCase(OutboundDeprovisionAction.Delete)]
    [TestCase(OutboundDeprovisionAction.Disconnect)]
    public async Task EvaluateOutOfScopeExportsAsync_PendingProvisioningCsoNeverExported_CancelsTheProvisioningAsync(OutboundDeprovisionAction action)
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var cso = ArrangeCascadeDeleteWithOutOfScopeMvo(mvo);
        SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1").OutboundDeprovisionAction = action;
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        mvo.ConnectedSystemObjects.Add(cso);
        var unsentCreate = ArrangePendingExport(cso, mvo, PendingExportChangeType.Create, PendingExportStatus.Pending);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Empty, "Nothing exists in the target system, so nothing may be exported to it");
            Assert.That(SyncRepo.PendingExports.ContainsKey(unsentCreate.Id), Is.False, "The unsent Create must be cancelled");
            Assert.That(SyncRepo.PendingExports.Values.Any(pe => pe.ConnectedSystemObjectId == cso.Id), Is.False,
                "No Pending Export of any kind may remain for the cancelled CSO");
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.False,
                "The never-provisioned CSO must be removed, not left stranded in the connector space");
            Assert.That(mvo.ConnectedSystemObjects, Does.Not.Contain(cso));
        }
    }

    /// <summary>
    /// Once the Create has been handed to a Connector the object may exist in the target system, so the ordinary
    /// deprovisioning path must still run: cancelling would strand a live object there.
    /// </summary>
    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_PendingProvisioningCsoWhoseCreateWasSent_StillStagesADeleteAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var cso = ArrangeCascadeDeleteWithOutOfScopeMvo(mvo);
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        ArrangePendingExport(cso, mvo, PendingExportChangeType.Create, PendingExportStatus.Exported);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo);

        // Assert
        Assert.That(result, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.True);
        }
    }

    /// <summary>
    /// Seeds a Pending Export of the given change type and status against the CSO.
    /// </summary>
    private PendingExport ArrangePendingExport(ConnectedSystemObject cso, MetaverseObject mvo, PendingExportChangeType changeType, PendingExportStatus status)
    {
        var pendingExport = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = cso.ConnectedSystemId,
            ConnectedSystemObjectId = cso.Id,
            ConnectedSystemObject = cso,
            ChangeType = changeType,
            Status = status,
            SourceMetaverseObjectId = mvo.Id,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            LastAttemptedAt = status == PendingExportStatus.Pending ? null : DateTime.UtcNow.AddMinutes(-1)
        };
        PendingExportsData.Add(pendingExport);
        SyncRepo.SeedPendingExport(pendingExport);
        return pendingExport;
    }

    #endregion

    /// <summary>
    /// Tests that MVOs without a type set are handled gracefully.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_WhenMvoHasNoType_ReturnsEmptyListAsync()
    {
        // Arrange
        var mvo = new MetaverseObject
        {
            Id = Guid.NewGuid(),
            Type = null! // No type set
        };

        var changedAttributes = new List<MetaverseObjectAttributeValue>();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result.Count, Is.EqualTo(0), "Expected no PendingExports when MVO has no type");
    }

    /// <summary>
    /// Tests that scoping criteria are evaluated correctly - MVO in scope.
    /// </summary>
    [Test]
    public void IsMvoInScopeForExportRule_WhenMvoMatchesCriteria_ReturnsTrue()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");

        // Add scoping criteria: EmployeeId equals "E123"
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = new List<SyncRuleScopingCriteria>
            {
                new()
                {
                    MetaverseAttribute = employeeIdAttr,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "E123"
                }
            }
        });

        // Act
        var result = Jim.ExportEvaluation.IsMvoInScopeForExportRule(mvo, exportRule);

        // Assert
        Assert.That(result, Is.True, "Expected MVO to be in scope when criteria matches");
    }

    /// <summary>
    /// Tests that scoping criteria are evaluated correctly - MVO not in scope.
    /// </summary>
    [Test]
    public void IsMvoInScopeForExportRule_WhenMvoDoesNotMatchCriteria_ReturnsFalse()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");

        // Add scoping criteria: EmployeeId equals "DIFFERENT_VALUE"
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = new List<SyncRuleScopingCriteria>
            {
                new()
                {
                    MetaverseAttribute = employeeIdAttr,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "DIFFERENT_VALUE"
                }
            }
        });

        // Act
        var result = Jim.ExportEvaluation.IsMvoInScopeForExportRule(mvo, exportRule);

        // Assert
        Assert.That(result, Is.False, "Expected MVO to be out of scope when criteria does not match");
    }

    /// <summary>
    /// Tests that when no scoping criteria exist, all MVOs are in scope.
    /// </summary>
    [Test]
    public void IsMvoInScopeForExportRule_WhenNoScopingCriteria_ReturnsTrue()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");

        // Ensure no scoping criteria
        exportRule.ObjectScopingCriteriaGroups.Clear();

        // Act
        var result = Jim.ExportEvaluation.IsMvoInScopeForExportRule(mvo, exportRule);

        // Assert
        Assert.That(result, Is.True, "Expected MVO to be in scope when no criteria defined");
    }

    #region Provisioning Flow End-to-End Tests

    /// <summary>
    /// A provisioning Create records which Synchronisation Rule produced it (#1121).
    /// <para>
    /// The rule is knowable only here, when the provisioning decision is made, and is needed much later, when
    /// the account exists and can be given its first password. Working it out again at export time would mean
    /// re-evaluating scope against rules that may have been edited since, which can reach a different answer
    /// than the one that created the account.
    /// </para>
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_WhenProvisioning_RecordsTheRuleThatProvisionedAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();

        ConnectedSystemObjectsData.RemoveAll(cso => cso.MetaverseObjectId == mvo.Id && cso.ConnectedSystemId == targetSystem.Id);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, mvo.AttributeValues.ToList());

        // Assert
        Assert.That(result, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(result[0].ProvisioningSyncRuleId, Is.EqualTo(exportRule.Id));
        }
    }

    /// <summary>
    /// An export that is not a provisioning Create records no rule.
    /// <para>
    /// Only a Create brings an account into existence, and only a newly created account has a first password to
    /// be given. A stamp on anything else would make delivery fire again later in the account's life, on a
    /// change that has nothing to do with provisioning.
    /// </para>
    /// </summary>
    [Test]
    public async Task EvaluateMvoDeletionAsync_DeleteExport_RecordsNoProvisioningRuleAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        ArrangeDeletionExportRule(OutboundDeprovisionAction.Delete);
        ArrangeJoinedTargetCso(mvo, ConnectedSystemObjectJoinType.Provisioned);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo);

        // Assert
        Assert.That(result, Is.Not.Empty, "This test is only meaningful if an export was actually produced.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete));
            Assert.That(result.Where(pe => pe.ProvisioningSyncRuleId != null), Is.Empty);
        }
    }

    /// <summary>
    /// End-to-end test: When MVO changes and no CSO exists for the target system,
    /// a new CSO should be created with Status=PendingProvisioning and JoinType=Provisioned,
    /// and a Create PendingExport should be generated.
    /// This tests the happy path of provisioning flow.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_WhenNoCsoExistsAndProvisioningEnabled_CreatesPendingProvisioningCsoAndCreateExportAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Configure export rule for provisioning
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();

        // Ensure no CSO exists for this MVO in the target system
        ConnectedSystemObjectsData.RemoveAll(cso => cso.MetaverseObjectId == mvo.Id && cso.ConnectedSystemId == targetSystem.Id);

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert - CSO should be created with PendingProvisioning status
        // CSOs are now created via SyncRepo.CreateConnectedSystemObjectAsync, not the mock DbSet
        var createdCsos = SyncRepo.ConnectedSystemObjects.Values.ToList();
        Assert.That(createdCsos, Has.Count.EqualTo(1), "Expected exactly one CSO to be created");
        var newCso = createdCsos[0];
        Assert.That(newCso.Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning),
            "CSO should have PendingProvisioning status before export");
        Assert.That(newCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Provisioned),
            "CSO should have Provisioned JoinType");
        Assert.That(newCso.MetaverseObjectId, Is.EqualTo(mvo.Id),
            "CSO should be linked to the MVO");
        Assert.That(newCso.ConnectedSystemId, Is.EqualTo(targetSystem.Id),
            "CSO should be in the target system");

        // Assert - PendingExport should be created with Create change type
        Assert.That(result, Has.Count.EqualTo(1), "Expected exactly one PendingExport");
        var pendingExport = result[0];
        Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Create),
            "PendingExport should be a Create operation");
        Assert.That(pendingExport.ConnectedSystemObjectId, Is.EqualTo(newCso.Id),
            "PendingExport should reference the newly created CSO");
    }

    /// <summary>
    /// Tests that a thrown outbound (export) attribute-flow expression is surfaced as a
    /// SyncExpressionEvaluationException rather than being silently swallowed (#842).
    /// </summary>
    [Test]
    public void EvaluateExportRulesAsync_WhenExpressionThrows_ThrowsSyncExpressionEvaluationExceptionAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();

        // add an expression-based export mapping whose expression cannot be parsed, so the evaluator throws
        var targetCsAttribute = targetUserType.Attributes.First();
        var badExpressionMapping = new SyncRuleMapping
        {
            Id = 9001,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = targetCsAttribute,
            TargetConnectedSystemAttributeId = targetCsAttribute.Id
        };
        badExpressionMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 9001,
            Expression = "@@@ not a valid expression @@@",
            Order = 1
        });
        exportRule.AttributeFlowRules.Add(badExpressionMapping);

        // Ensure no CSO exists for this MVO so provisioning (Create) includes all mapped attributes
        ConnectedSystemObjectsData.RemoveAll(cso => cso.MetaverseObjectId == mvo.Id && cso.ConnectedSystemId == targetSystem.Id);

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act + Assert — the failure is surfaced, not swallowed
        var ex = Assert.ThrowsAsync<SyncExpressionEvaluationException>(async () =>
            await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes));
        Assert.That(ex!.TargetAttributeName, Is.EqualTo(targetCsAttribute.Name));
        Assert.That(ex.Expression, Is.EqualTo("@@@ not a valid expression @@@"));
    }

    /// <summary>
    /// End-to-end test: When MVO changes and an existing CSO already exists and is joined,
    /// an Update PendingExport should be generated (not Create).
    /// This tests the scenario where provisioning finds an existing joined object.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_WhenCsoAlreadyExistsAndJoined_CreatesUpdateExportAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Create an existing CSO that is already joined to the MVO
        var existingCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Joined, // Already joined via import
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow.AddDays(-1),
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(existingCso);
        SyncRepo.SeedConnectedSystemObject(existingCso);

        // Configure export rule
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();

        // Add a mapping so attribute changes are generated
        var displayNameCsAttr = targetUserType.Attributes.SingleOrDefault(a => a.Name == "displayName");
        var displayNameMvAttr = mvUserType.Attributes.SingleOrDefault(a => a.Name == Constants.BuiltInAttributes.DisplayName);

        if (displayNameCsAttr != null && displayNameMvAttr != null)
        {
            exportRule.AttributeFlowRules.Clear();
            var mapping = new SyncRuleMapping
            {
                Id = 1,
                TargetConnectedSystemAttribute = displayNameCsAttr,
                TargetConnectedSystemAttributeId = displayNameCsAttr.Id
            };
            mapping.Sources.Add(new SyncRuleMappingSource
            {
                Id = 1,
                MetaverseAttribute = displayNameMvAttr,
                MetaverseAttributeId = displayNameMvAttr.Id
            });
            exportRule.AttributeFlowRules.Add(mapping);
        }

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert - No new CSO should be created (only the pre-seeded existingCso should be in SyncRepo)
        // CSOs are now created via SyncRepo.CreateConnectedSystemObjectAsync, not the mock DbSet
        Assert.That(SyncRepo.ConnectedSystemObjects.Count, Is.EqualTo(1), "No new CSO should be created when one already exists");

        // Assert - existing CSO should remain unchanged
        Assert.That(existingCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined),
            "Existing CSO JoinType should remain Joined");
        Assert.That(existingCso.Status, Is.EqualTo(ConnectedSystemObjectStatus.Normal),
            "Existing CSO status should remain Normal");

        // Assert - PendingExport should be Update (not Create) if there are attribute changes
        // Note: May be 0 if no mapped attributes have changes
        if (result.Count > 0)
        {
            Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Update),
                "PendingExport should be Update, not Create, when CSO already exists");
            Assert.That(result[0].ConnectedSystemObject?.Id, Is.EqualTo(existingCso.Id),
                "PendingExport should reference the existing CSO");
        }
    }

    /// <summary>
    /// End-to-end test: When provisioning is disabled on the export rule and no CSO exists,
    /// no CSO or PendingExport should be created.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_WhenProvisioningDisabledAndNoCso_DoesNotCreateCsoOrExportAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Configure export rule with provisioning DISABLED
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = false; // Provisioning disabled
        exportRule.ObjectScopingCriteriaGroups.Clear();

        // Ensure no CSO exists
        ConnectedSystemObjectsData.RemoveAll(cso => cso.MetaverseObjectId == mvo.Id && cso.ConnectedSystemId == targetSystem.Id);

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert - No CSO should be created when provisioning is disabled
        // CSOs are now created via SyncRepo.CreateConnectedSystemObjectAsync, not the mock DbSet
        Assert.That(SyncRepo.ConnectedSystemObjects.Count, Is.EqualTo(0),
            "No CSO should be created when ProvisionToConnectedSystem is false");

        // Assert - No PendingExport should be created
        Assert.That(result, Has.Count.EqualTo(0),
            "No PendingExport should be created when no CSO exists and provisioning is disabled");
    }

    /// <summary>
    /// End-to-end test: When MVO changes and CSO exists in PendingProvisioning state,
    /// the existing PendingProvisioning CSO should be used (not a new one created).
    /// This tests the scenario where export evaluation runs twice before export execution.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_WhenCsoInPendingProvisioning_UsesExistingCsoAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Create an existing CSO in PendingProvisioning state (from previous export evaluation)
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
            Status = ConnectedSystemObjectStatus.PendingProvisioning, // Not yet exported
            DateJoined = DateTime.UtcNow,
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(pendingProvisioningCso);
        SyncRepo.SeedConnectedSystemObject(pendingProvisioningCso);

        // Configure export rule
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert - No new CSO should be created (should use existing PendingProvisioning CSO)
        // CSOs are now created via SyncRepo.CreateConnectedSystemObjectAsync, not the mock DbSet
        Assert.That(SyncRepo.ConnectedSystemObjects.Count, Is.EqualTo(1),
            "No new CSO should be created when one already exists in PendingProvisioning state");

        // The existing CSO should still be PendingProvisioning
        Assert.That(pendingProvisioningCso.Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning),
            "Existing CSO should remain in PendingProvisioning state");

        // If a Pending Export is created, it should be Create (PendingProvisioning means object doesn't exist in target yet)
        if (result.Count > 0)
        {
            Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Create),
                "PendingExport should be Create when CSO is PendingProvisioning (object doesn't exist in target system yet)");
            // Check FK property (not navigation property, which isn't populated to avoid EF Core issues)
            Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(pendingProvisioningCso.Id),
                "PendingExport should reference the existing PendingProvisioning CSO");
        }
    }

    /// <summary>
    /// Q1.Expression: Tests that expression-based export mappings correctly evaluate and create Pending Exports.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_WithExpressionBasedMapping_CreatesCorrectPendingExportAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        // Set up MVO attribute values that will be used in the expression
        var displayNameAttr = mvo.Type.Attributes.Single(a => a.Name == "Display Name");
        // Display Name is single-valued: replace the fixture's value rather than give the object a second one, which an
        // expression now reads as two values (#2053) instead of silently taking the last.
        mvo.AttributeValues.RemoveAll(av => av.AttributeId == displayNameAttr.Id);
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = displayNameAttr,
            AttributeId = displayNameAttr.Id,
            StringValue = "Test User"
        });

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Add a DN attribute to the target system
        var dnAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 999,
            ConnectedSystemObjectType = targetUserType,
            Name = "distinguishedName",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        };
        targetUserType.Attributes.Add(dnAttr);

        // Configure export rule with expression-based mapping
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.AttributeFlowRules.Clear();

        // Add expression-based mapping for DN generation
        var expressionMapping = new SyncRuleMapping
        {
            Id = 888,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = dnAttr,
            TargetConnectedSystemAttributeId = dnAttr.Id
        };
        expressionMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 777,
            Order = 1,
            Expression = "\"CN=\" + EscapeDN(mv[\"Display Name\"]) + \",CN=Users,DC=testdomain,DC=local\""
        });
        exportRule.AttributeFlowRules.Add(expressionMapping);

        // CSOs are now created via SyncRepo.CreateConnectedSystemObjectAsync, not the mock DbSet

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert
        Assert.That(result, Has.Count.EqualTo(1), "Should create one Pending Export");
        var pendingExport = result[0];

        Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Create),
            "Should be a Create operation since no CSO exists");

        Assert.That(pendingExport.AttributeValueChanges, Has.Count.EqualTo(1),
            "Should have one attribute change for the expression-based DN");

        var dnChange = pendingExport.AttributeValueChanges.First();
        Assert.That(dnChange.AttributeId, Is.EqualTo(dnAttr.Id),
            "Attribute change should be for the DN attribute");

        Assert.That(dnChange.StringValue, Is.EqualTo("CN=Test User,CN=Users,DC=testdomain,DC=local"),
            "DN should be correctly generated from the expression using Display Name");

        // Verify a PendingProvisioning CSO was created via SyncRepo
        var createdCsos = SyncRepo.ConnectedSystemObjects.Values.ToList();
        Assert.That(createdCsos, Has.Count.EqualTo(1),
            "Should create one PendingProvisioning CSO for the new provision");
        Assert.That(createdCsos[0].Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning),
            "CSO should be in PendingProvisioning state");
    }

    #endregion

    #region Out-of-Scope Deprovisioning Tests

    /// <summary>
    /// Tests that when MVO falls out of scope and OutboundDeprovisionAction is Disconnect,
    /// the CSO is disconnected from MVO but no delete Pending Export is created.
    /// </summary>
    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_WithDisconnectAction_DisconnectsCsoAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;
        mvo.Origin = MetaverseObjectOrigin.Projected;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Create existing CSO that was previously in scope
        var existingCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Joined,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow.AddDays(-30),
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(existingCso);
        SyncRepo.SeedConnectedSystemObject(existingCso);
        mvo.ConnectedSystemObjects.Add(existingCso);

        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        // Configure export rule with scoping criteria that MVO no longer matches
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        exportRule.ObjectScopingCriteriaGroups.Clear();

        // Add scoping criteria: EmployeeId = "NOT_MATCHING" (MVO has "E123")
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = new List<SyncRuleScopingCriteria>
            {
                new()
                {
                    MetaverseAttribute = employeeIdAttr,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "NOT_MATCHING_VALUE"
                }
            }
        });

        SyncRepo.RecordCoverage(exportRule, existingCso); // the rule has covered the account it now deprovisions (#3170)

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo);

        // Assert - No delete Pending Export should be created for Disconnect action
        Assert.That(result, Has.Count.EqualTo(0), "Disconnect action should not create a delete Pending Export");

        // Assert - CSO should be disconnected from MVO
        Assert.That(existingCso.MetaverseObject, Is.Null, "CSO should be disconnected from MVO");
        Assert.That(existingCso.MetaverseObjectId, Is.Null, "CSO MetaverseObjectId should be null");
        Assert.That(existingCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "CSO JoinType should be NotJoined");

        // Assert - MVO should no longer have the CSO in its collection
        Assert.That(mvo.ConnectedSystemObjects, Does.Not.Contain(existingCso), "MVO should not contain the disconnected CSO");
    }

    /// <summary>
    /// Tests that when MVO falls out of scope and OutboundDeprovisionAction is Delete,
    /// a delete Pending Export is created.
    /// </summary>
    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_WithDeleteAction_CreatesDeletePendingExportAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;
        mvo.Origin = MetaverseObjectOrigin.Projected;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Create existing CSO that was previously in scope
        var existingCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Joined,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow.AddDays(-30),
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(existingCso);
        SyncRepo.SeedConnectedSystemObject(existingCso);
        mvo.ConnectedSystemObjects.Add(existingCso);

        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        // Configure export rule with Delete action
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        exportRule.ObjectScopingCriteriaGroups.Clear();

        // Add scoping criteria that MVO no longer matches
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = new List<SyncRuleScopingCriteria>
            {
                new()
                {
                    MetaverseAttribute = employeeIdAttr,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "NOT_MATCHING_VALUE"
                }
            }
        });

        SyncRepo.RecordCoverage(exportRule, existingCso); // the rule has covered the account it now deprovisions (#3170)

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo);

        // Assert - Delete Pending Export should be created
        Assert.That(result, Has.Count.EqualTo(1), "Delete action should create a delete Pending Export");
        Assert.That(result[0].ChangeType, Is.EqualTo(PendingExportChangeType.Delete), "Pending Export should be a Delete operation");
        Assert.That(result[0].ConnectedSystemObjectId, Is.EqualTo(existingCso.Id), "Pending Export should reference the CSO");
    }

    /// <summary>
    /// Tests that when MVO is still in scope, no deprovisioning occurs.
    /// </summary>
    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_WhenMvoStillInScope_NoDeprovisioningAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Create existing CSO
        var existingCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Joined,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow.AddDays(-30),
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(existingCso);
        SyncRepo.SeedConnectedSystemObject(existingCso);
        mvo.ConnectedSystemObjects.Add(existingCso);

        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        // Configure export rule with scoping criteria that MVO DOES match
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete; // Even with Delete action
        exportRule.ObjectScopingCriteriaGroups.Clear();

        // Add scoping criteria that MVO matches (E123)
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = new List<SyncRuleScopingCriteria>
            {
                new()
                {
                    MetaverseAttribute = employeeIdAttr,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "E123"
                }
            }
        });

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo);

        // Assert - No deprovisioning should occur when MVO is in scope
        Assert.That(result, Has.Count.EqualTo(0), "No deprovisioning should occur when MVO is in scope");
        Assert.That(existingCso.MetaverseObject, Is.Not.Null, "CSO should still be joined to MVO");
        Assert.That(existingCso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined), "CSO should still be Joined");
    }

    /// <summary>
    /// Tests that when MVO falls out of scope and is the last connector,
    /// LastConnectorDisconnectedDate is set on the MVO for Disconnect action.
    /// </summary>
    [Test]
    public async Task EvaluateOutOfScopeExportsAsync_WhenLastConnectorDisconnected_SetsLastConnectorDateAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvUserType.DeletionRule = MetaverseObjectDeletionRule.WhenLastConnectorDisconnected;
        mvo.Type = mvUserType;
        mvo.Origin = MetaverseObjectOrigin.Projected;
        mvo.LastConnectorDisconnectedDate = null;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Create existing CSO - this will be the only connector
        var existingCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Joined,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow.AddDays(-30),
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(existingCso);
        SyncRepo.SeedConnectedSystemObject(existingCso);
        mvo.ConnectedSystemObjects.Clear();
        mvo.ConnectedSystemObjects.Add(existingCso);

        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        // Configure export rule with Disconnect action
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        exportRule.ObjectScopingCriteriaGroups.Clear();

        // Add scoping criteria that MVO no longer matches
        exportRule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = new List<SyncRuleScopingCriteria>
            {
                new()
                {
                    MetaverseAttribute = employeeIdAttr,
                    ComparisonType = SearchComparisonType.Equals,
                    StringValue = "NOT_MATCHING_VALUE"
                }
            }
        });

        SyncRepo.RecordCoverage(exportRule, existingCso); // the rule has covered the account it now deprovisions (#3170)

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutOfScopeExportsAsync(mvo);

        // Assert - LastConnectorDisconnectedDate should be set
        Assert.That(mvo.LastConnectorDisconnectedDate, Is.Not.Null, "LastConnectorDisconnectedDate should be set when last connector disconnected");
        Assert.That(mvo.ConnectedSystemObjects, Has.Count.EqualTo(0), "MVO should have no connectors after disconnect");
    }

    #endregion

    #region Create vs Update Attribute Inclusion Tests

    /// <summary>
    /// Tests that Create operations include ALL mapped attributes, not just changed ones.
    /// This ensures new objects are fully provisioned with all their attribute values.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_ForCreateOperation_IncludesAllMappedAttributesAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        // Set up multiple MVO attribute values
        var displayNameAttr = mvo.Type.Attributes.Single(a => a.Name == "Display Name");
        var employeeIdAttr = mvo.Type.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        mvo.AttributeValues.Clear();
        var displayNameValue = new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = displayNameAttr,
            AttributeId = displayNameAttr.Id,
            StringValue = "Test User"
        };
        var employeeIdValue = new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdAttr,
            AttributeId = employeeIdAttr.Id,
            StringValue = "E12345"
        };
        mvo.AttributeValues.Add(displayNameValue);
        mvo.AttributeValues.Add(employeeIdValue);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Add target attributes
        var targetDisplayNameAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 1001,
            ConnectedSystemObjectType = targetUserType,
            Name = "displayName",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        };
        var targetEmployeeIdAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 1002,
            ConnectedSystemObjectType = targetUserType,
            Name = "employeeID",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        };
        targetUserType.Attributes.Add(targetDisplayNameAttr);
        targetUserType.Attributes.Add(targetEmployeeIdAttr);

        // Configure export rule with multiple mappings
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.AttributeFlowRules.Clear();

        // Add mapping for displayName
        var displayNameMapping = new SyncRuleMapping
        {
            Id = 2001,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = targetDisplayNameAttr,
            TargetConnectedSystemAttributeId = targetDisplayNameAttr.Id
        };
        displayNameMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 3001,
            Order = 1,
            MetaverseAttribute = displayNameAttr,
            MetaverseAttributeId = displayNameAttr.Id
        });
        exportRule.AttributeFlowRules.Add(displayNameMapping);

        // Add mapping for employeeID
        var employeeIdMapping = new SyncRuleMapping
        {
            Id = 2002,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = targetEmployeeIdAttr,
            TargetConnectedSystemAttributeId = targetEmployeeIdAttr.Id
        };
        employeeIdMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 3002,
            Order = 1,
            MetaverseAttribute = employeeIdAttr,
            MetaverseAttributeId = employeeIdAttr.Id
        });
        exportRule.AttributeFlowRules.Add(employeeIdMapping);

        // Ensure no CSO exists (so this will be a Create)
        ConnectedSystemObjectsData.RemoveAll(cso => cso.MetaverseObjectId == mvo.Id && cso.ConnectedSystemId == targetSystem.Id);

        // Track CSOs created
        MockDbSetConnectedSystemObjects.Setup(set => set.Add(It.IsAny<ConnectedSystemObject>()))
            .Callback((ConnectedSystemObject entity) =>
            {
                if (entity.Id == Guid.Empty) entity.Id = Guid.NewGuid();
                ConnectedSystemObjectsData.Add(entity);
            });

        // Only pass ONE changed attribute (displayName), but both should be included for Create
        var changedAttributes = new List<MetaverseObjectAttributeValue> { displayNameValue };

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert
        Assert.That(result, Has.Count.EqualTo(1), "Should create one Pending Export");
        var pendingExport = result[0];

        Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Create),
            "Should be a Create operation since no CSO exists");

        // CRITICAL: For Create, ALL mapped attributes should be included, not just the changed one
        Assert.That(pendingExport.AttributeValueChanges, Has.Count.EqualTo(2),
            "Create operation should include ALL mapped attributes (2), not just changed ones (1)");

        var displayNameChange = pendingExport.AttributeValueChanges.FirstOrDefault(c => c.AttributeId == targetDisplayNameAttr.Id);
        var employeeIdChange = pendingExport.AttributeValueChanges.FirstOrDefault(c => c.AttributeId == targetEmployeeIdAttr.Id);

        Assert.That(displayNameChange, Is.Not.Null, "displayName attribute should be included");
        Assert.That(displayNameChange!.StringValue, Is.EqualTo("Test User"));

        Assert.That(employeeIdChange, Is.Not.Null, "employeeID attribute should be included (even though not in changedAttributes)");
        Assert.That(employeeIdChange!.StringValue, Is.EqualTo("E12345"));
    }

    /// <summary>
    /// Tests that Update operations include ONLY the changed attributes, not all mapped attributes.
    /// This ensures updates are efficient and only modify what actually changed.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_ForUpdateOperation_IncludesOnlyChangedAttributesAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        // Set up multiple MVO attribute values
        var displayNameAttr = mvo.Type.Attributes.Single(a => a.Name == "Display Name");
        var employeeIdAttr = mvo.Type.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);

        mvo.AttributeValues.Clear();
        var displayNameValue = new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = displayNameAttr,
            AttributeId = displayNameAttr.Id,
            StringValue = "Updated User Name"
        };
        var employeeIdValue = new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdAttr,
            AttributeId = employeeIdAttr.Id,
            StringValue = "E12345"
        };
        mvo.AttributeValues.Add(displayNameValue);
        mvo.AttributeValues.Add(employeeIdValue);

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Add target attributes
        var targetDisplayNameAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 1001,
            ConnectedSystemObjectType = targetUserType,
            Name = "displayName",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        };
        var targetEmployeeIdAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 1002,
            ConnectedSystemObjectType = targetUserType,
            Name = "employeeID",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        };
        targetUserType.Attributes.Add(targetDisplayNameAttr);
        targetUserType.Attributes.Add(targetEmployeeIdAttr);

        // Create an existing CSO (so this will be an Update, not Create)
        var existingCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Joined,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow.AddDays(-1),
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(existingCso);
        SyncRepo.SeedConnectedSystemObject(existingCso);

        // Configure export rule with multiple mappings
        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.AttributeFlowRules.Clear();

        // Add mapping for displayName
        var displayNameMapping = new SyncRuleMapping
        {
            Id = 2001,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = targetDisplayNameAttr,
            TargetConnectedSystemAttributeId = targetDisplayNameAttr.Id
        };
        displayNameMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 3001,
            Order = 1,
            MetaverseAttribute = displayNameAttr,
            MetaverseAttributeId = displayNameAttr.Id
        });
        exportRule.AttributeFlowRules.Add(displayNameMapping);

        // Add mapping for employeeID
        var employeeIdMapping = new SyncRuleMapping
        {
            Id = 2002,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = targetEmployeeIdAttr,
            TargetConnectedSystemAttributeId = targetEmployeeIdAttr.Id
        };
        employeeIdMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 3002,
            Order = 1,
            MetaverseAttribute = employeeIdAttr,
            MetaverseAttributeId = employeeIdAttr.Id
        });
        exportRule.AttributeFlowRules.Add(employeeIdMapping);

        // Only pass ONE changed attribute (displayName)
        // For Update, only this one should be included
        var changedAttributes = new List<MetaverseObjectAttributeValue> { displayNameValue };

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert
        Assert.That(result, Has.Count.EqualTo(1), "Should create one Pending Export");
        var pendingExport = result[0];

        Assert.That(pendingExport.ChangeType, Is.EqualTo(PendingExportChangeType.Update),
            "Should be an Update operation since CSO exists");

        // CRITICAL: For Update, ONLY the changed attribute should be included
        Assert.That(pendingExport.AttributeValueChanges, Has.Count.EqualTo(1),
            "Update operation should include ONLY changed attributes (1), not all mapped ones (2)");

        var displayNameChange = pendingExport.AttributeValueChanges.FirstOrDefault(c => c.AttributeId == targetDisplayNameAttr.Id);
        var employeeIdChange = pendingExport.AttributeValueChanges.FirstOrDefault(c => c.AttributeId == targetEmployeeIdAttr.Id);

        Assert.That(displayNameChange, Is.Not.Null, "displayName attribute should be included (it changed)");
        Assert.That(displayNameChange!.StringValue, Is.EqualTo("Updated User Name"));

        Assert.That(employeeIdChange, Is.Null, "employeeID attribute should NOT be included (it didn't change)");
    }

    /// <summary>
    /// Tests that Update operations with NO changed attributes that have mappings
    /// do not create a Pending Export.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_ForUpdateWithNoMappedChanges_DoesNotCreateExportAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        // Create an existing CSO
        var existingCso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            ConnectedSystem = targetSystem,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            MetaverseObject = mvo,
            MetaverseObjectId = mvo.Id,
            JoinType = ConnectedSystemObjectJoinType.Joined,
            Status = ConnectedSystemObjectStatus.Normal,
            DateJoined = DateTime.UtcNow.AddDays(-1),
            AttributeValues = new()
        };
        ConnectedSystemObjectsData.Add(existingCso);
        SyncRepo.SeedConnectedSystemObject(existingCso);

        // Configure export rule with a mapping for displayName
        var displayNameAttr = mvo.Type.Attributes.Single(a => a.Name == "Display Name");
        var targetDisplayNameAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 1001,
            ConnectedSystemObjectType = targetUserType,
            Name = "displayName",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        };
        targetUserType.Attributes.Add(targetDisplayNameAttr);

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.AttributeFlowRules.Clear();

        // Add mapping for displayName only
        var displayNameMapping = new SyncRuleMapping
        {
            Id = 2001,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = targetDisplayNameAttr,
            TargetConnectedSystemAttributeId = targetDisplayNameAttr.Id
        };
        displayNameMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 3001,
            Order = 1,
            MetaverseAttribute = displayNameAttr,
            MetaverseAttributeId = displayNameAttr.Id
        });
        exportRule.AttributeFlowRules.Add(displayNameMapping);

        // Pass an attribute that is NOT mapped (Employee ID changed, but it's not in the export rule mappings)
        var employeeIdAttr = mvo.Type.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);
        var unmappedChangedValue = new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdAttr,
            AttributeId = employeeIdAttr.Id,
            StringValue = "NewEmployeeId"
        };
        var changedAttributes = new List<MetaverseObjectAttributeValue> { unmappedChangedValue };

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, changedAttributes);

        // Assert - No Pending Export should be created for Update with no mapped attribute changes
        Assert.That(result, Has.Count.EqualTo(0),
            "No Pending Export should be created when changed attributes don't have export mappings");
    }

    #endregion

    #region Export Matching Concurrency Tests (#1051)

    /// <summary>
    /// In-memory <see cref="SyncRepository"/> whose <see cref="TryClaimConnectedSystemObjectForJoinAsync"/>
    /// always reports the claim as lost, simulating another Metaverse Object's overlapping export
    /// evaluation winning the race for the same Connected System Object (#1051).
    /// </summary>
    private sealed class ClaimLostSyncRepository : SyncRepository
    {
        public override Task<bool> TryClaimConnectedSystemObjectForJoinAsync(Guid connectedSystemObjectId, Guid metaverseObjectId, DateTime dateJoined, int joinSyncRuleId, string joinSyncRuleName,
            int? joinObjectMatchingRuleId, string? joinMatchValue)
            => Task.FromResult(false);
    }

    /// <summary>
    /// Builds a standard inbound-shaped Object Matching Rule for the Dummy Target System's
    /// TARGET_USER type (source sets only ConnectedSystemAttribute, target sets
    /// TargetMetaverseAttribute); mirrors <c>ObjectMatchingServerTests.BuildInboundShapedMatchingRule</c>.
    /// The Dummy Target System runs in Advanced (SyncRule) matching mode, so the caller attaches
    /// the returned rule to <c>exportRule.ObjectMatchingRules</c>.
    /// </summary>
    private static ObjectMatchingRule BuildExportMatchingRule(
        ConnectedSystemObjectType targetUserType,
        ConnectedSystemObjectTypeAttribute csEmployeeIdAttr,
        MetaverseAttribute targetMetaverseAttribute)
    {
        return new ObjectMatchingRule
        {
            Id = 5001,
            Order = 1,
            ConnectedSystemObjectTypeId = targetUserType.Id,
            ConnectedSystemObjectType = targetUserType,
            TargetMetaverseAttribute = targetMetaverseAttribute,
            TargetMetaverseAttributeId = targetMetaverseAttribute.Id,
            Sources = new List<ObjectMatchingRuleSource>
            {
                new()
                {
                    Id = 5001,
                    Order = 1,
                    ConnectedSystemAttribute = csEmployeeIdAttr,
                    ConnectedSystemAttributeId = csEmployeeIdAttr.Id
                }
            }
        };
    }

    /// <summary>
    /// Seeds an unclaimed, Normal-status CSO with a single matching attribute value into the given
    /// SyncRepo; mirrors <c>ObjectMatchingServerTests.SeedTargetCso</c>.
    /// </summary>
    private static ConnectedSystemObject SeedUnclaimedTargetCso(
        SyncRepository syncRepo,
        ConnectedSystem targetSystem,
        ConnectedSystemObjectType targetUserType,
        ConnectedSystemObjectTypeAttribute csEmployeeIdAttr,
        string attributeValue)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = ConnectedSystemObjectStatus.Normal,
            AttributeValues = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    Attribute = csEmployeeIdAttr,
                    AttributeId = csEmployeeIdAttr.Id,
                    StringValue = attributeValue
                }
            }
        };

        syncRepo.SeedConnectedSystemObject(cso);
        return cso;
    }

    /// <summary>
    /// Happy-path pin: when export matching finds an unclaimed CSO, the MVO should join it rather
    /// than a duplicate being provisioned. This test passes both before and after the #1051 fix
    /// (the pre-fix code also performed the join, just without the concurrency guard); it exists to
    /// pin the happy path so the guard's addition cannot regress it.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_ExportMatchingFindsUnclaimedCso_JoinsInsteadOfProvisioningAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);
        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdAttr,
            AttributeId = employeeIdAttr.Id,
            StringValue = "EMP001"
        });

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var csEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == "EmployeeId");

        var cso = SeedUnclaimedTargetCso(SyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.ObjectMatchingRules = new List<ObjectMatchingRule>
        {
            BuildExportMatchingRule(targetUserType, csEmployeeIdAttr, employeeIdAttr)
        };

        // An Update-typed Pending Export is only emitted when at least one attribute mapping
        // produces a change, so add a mapping for the EmployeeId flow (existingCso is deliberately
        // null here, since it is the join-before-provision path, so no-net-change detection has
        // nothing to compare against and the mapped value always flows).
        exportRule.AttributeFlowRules.Clear();
        var employeeIdMapping = new SyncRuleMapping
        {
            Id = 6001,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = csEmployeeIdAttr,
            TargetConnectedSystemAttributeId = csEmployeeIdAttr.Id
        };
        employeeIdMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 6001,
            Order = 1,
            MetaverseAttribute = employeeIdAttr,
            MetaverseAttributeId = employeeIdAttr.Id
        });
        exportRule.AttributeFlowRules.Add(employeeIdMapping);

        // The join-before-provision path (AttemptExportMatchingAsync) is only reached via
        // CreateOrUpdatePendingExportWithNoNetChangeAsync, i.e. the cached evaluation entry point;
        // the uncached EvaluateExportRulesAsync overload provisions directly without matching.
        // CsoLookup is empty (no existing join) so the export evaluation goes down the
        // needsProvisioning path and attempts export matching, finding the seeded CSO.
        var cache = new ExportEvaluationCache(
            new Dictionary<int, List<SyncRule>> { { mvUserType.Id, new List<SyncRule> { exportRule } } },
            new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>(),
            Array.Empty<ConnectedSystemObjectAttributeValue>().ToLookup(av => (av.ConnectedSystemObject.Id, av.AttributeId)),
            new List<int> { targetSystem.Id });

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes, cache);

        // Assert - export matching joined the seeded CSO instead of creating a new one
        Assert.That(SyncRepo.ConnectedSystemObjects.Count, Is.EqualTo(1),
            "No new CSO should be created; the unclaimed CSO should be joined instead");
        Assert.That(cso.MetaverseObjectId, Is.EqualTo(mvo.Id), "The unclaimed CSO should be joined to the MVO");
        Assert.That(cso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined));
        Assert.That(cso.Status, Is.EqualTo(ConnectedSystemObjectStatus.Normal));

        Assert.That(result.PendingExports, Has.Count.EqualTo(1), "Expected exactly one PendingExport");
        Assert.That(result.PendingExports[0].ChangeType, Is.EqualTo(PendingExportChangeType.Update),
            "PendingExport should be an Update operation since the CSO was joined, not provisioned");
        Assert.That(result.PendingExports[0].ConnectedSystemObjectId, Is.EqualTo(cso.Id));
    }

    /// <summary>
    /// #348: a join made by export matching records the export Synchronisation Rule whose Object Matching Rules found
    /// the object, so the Connections tab can say which rule joined it without relying on Activity history (export
    /// matching writes no Joined Run Profile Execution Item at all).
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_ExportMatchingJoinsCso_RecordsMatchingRuleOnJoinAsync()
    {
        // Arrange: as the export matching happy path above.
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);
        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdAttr,
            AttributeId = employeeIdAttr.Id,
            StringValue = "EMP001"
        });

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var csEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == "EmployeeId");
        var cso = SeedUnclaimedTargetCso(SyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        var matchingRule = BuildExportMatchingRule(targetUserType, csEmployeeIdAttr, employeeIdAttr);
        exportRule.ObjectMatchingRules = new List<ObjectMatchingRule> { matchingRule };

        var cache = new ExportEvaluationCache(
            new Dictionary<int, List<SyncRule>> { { mvUserType.Id, new List<SyncRule> { exportRule } } },
            new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>(),
            Array.Empty<ConnectedSystemObjectAttributeValue>().ToLookup(av => (av.ConnectedSystemObject.Id, av.AttributeId)),
            new List<int> { targetSystem.Id });

        // Act
        await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(mvo, mvo.AttributeValues.ToList(), cache);

        // Assert: both the evaluated instance and the stored row carry the rule, and (#2052) the Object Matching
        // Rule and the value it matched on.
        var stored = SyncRepo.ConnectedSystemObjects[cso.Id];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cso.MetaverseObjectId, Is.EqualTo(mvo.Id), "the unclaimed object should be joined");
            Assert.That(cso.JoinMethod, Is.EqualTo(ConnectedSystemObjectJoinMethod.ExportMatching));
            Assert.That(stored.JoinMethod, Is.EqualTo(ConnectedSystemObjectJoinMethod.ExportMatching));
            Assert.That(cso.JoinSyncRuleId, Is.EqualTo(exportRule.Id));
            Assert.That(cso.JoinSyncRuleName, Is.EqualTo(exportRule.Name));
            Assert.That(stored.JoinSyncRuleId, Is.EqualTo(exportRule.Id));
            Assert.That(stored.JoinSyncRuleName, Is.EqualTo(exportRule.Name));
            Assert.That(stored.JoinObjectMatchingRuleId, Is.EqualTo(matchingRule.Id));
            Assert.That(stored.JoinMatchValue, Is.EqualTo("EMP001"));
        }
    }

    /// <summary>
    /// #348: an object created by provisioning records the export Synchronisation Rule that provisioned it.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesAsync_WhenProvisioning_RecordsProvisioningRuleOnJoinAsync()
    {
        // Arrange: as the provisioning happy path.
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        ConnectedSystemObjectsData.RemoveAll(c => c.MetaverseObjectId == mvo.Id && c.ConnectedSystemId == targetSystem.Id);

        // Act
        await Jim.ExportEvaluation.EvaluateExportRulesAsync(mvo, mvo.AttributeValues.ToList());

        // Assert
        var provisioned = SyncRepo.ConnectedSystemObjects.Values.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provisioned.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Provisioned));
            Assert.That(provisioned.JoinMethod, Is.EqualTo(ConnectedSystemObjectJoinMethod.Provisioning));
            Assert.That(provisioned.JoinSyncRuleId, Is.EqualTo(exportRule.Id));
            Assert.That(provisioned.JoinSyncRuleName, Is.EqualTo(exportRule.Name));
        }
    }

    /// <summary>
    /// Red-first regression: on the export-matching rejoin path, class membership (#492) must be planned
    /// against the matched Connected System Object, not against the null <c>existingCso</c> that routed
    /// evaluation into provisioning in the first place. Planned against null, the planner sees an object
    /// carrying no classes and stages the structural class as an Add; the directory entry already carries
    /// it, so the export fails with "objectClass: value #0 already exists" (found by Scenario 004's
    /// DeprovisionJoinedDelete arrange, where a disconnect then re-add rejoins the surviving entry).
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_ExportMatchingRejoin_DoesNotRestateAClassTheObjectAlreadyCarriesAsync()
    {
        // Arrange - as the join happy-path above, plus a Connected System that has the concept of class
        // membership: the Object Type declares its class membership attribute and carries it in its schema.
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);
        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdAttr,
            AttributeId = employeeIdAttr.Id,
            StringValue = "EMP001"
        });

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var csEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == "EmployeeId");

        var objectClassAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 9101,
            Name = "objectClass",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.MultiValued,
            Selected = true
        };
        targetUserType.Attributes.Add(objectClassAttr);
        targetUserType.Tags.Add(new ConnectedSystemObjectTypeTag
        {
            ConnectedSystemObjectType = targetUserType,
            ConnectedSystemObjectTypeId = targetUserType.Id,
            Key = ObjectTypeTags.Keys.ClassMembershipAttribute,
            Value = "objectClass"
        });

        // The entry JIM is about to rejoin already exists at the Connected System and already carries its
        // structural class, exactly as a disconnected-then-re-added directory entry does.
        var cso = SeedUnclaimedTargetCso(SyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            Attribute = objectClassAttr,
            AttributeId = objectClassAttr.Id,
            StringValue = targetUserType.Name
        });

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.ObjectMatchingRules = new List<ObjectMatchingRule>
        {
            BuildExportMatchingRule(targetUserType, csEmployeeIdAttr, employeeIdAttr)
        };

        exportRule.AttributeFlowRules.Clear();
        var employeeIdMapping = new SyncRuleMapping
        {
            Id = 6002,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = csEmployeeIdAttr,
            TargetConnectedSystemAttributeId = csEmployeeIdAttr.Id
        };
        employeeIdMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 6002,
            Order = 1,
            MetaverseAttribute = employeeIdAttr,
            MetaverseAttributeId = employeeIdAttr.Id
        });
        exportRule.AttributeFlowRules.Add(employeeIdMapping);

        var cache = new ExportEvaluationCache(
            new Dictionary<int, List<SyncRule>> { { mvUserType.Id, new List<SyncRule> { exportRule } } },
            new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>(),
            Array.Empty<ConnectedSystemObjectAttributeValue>().ToLookup(av => (av.ConnectedSystemObject.Id, av.AttributeId)),
            new List<int> { targetSystem.Id });

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes, cache);

        // Assert - the rejoin staged an Update, and that Update must not restate the class the entry
        // already carries: the directory refuses a duplicate objectClass value and the export fails.
        Assert.That(result.PendingExports, Has.Count.EqualTo(1), "Expected exactly one PendingExport");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.PendingExports[0].ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(result.PendingExports[0].AttributeValueChanges.Where(c =>
                    c.Attribute?.Name.Equals("objectClass", StringComparison.OrdinalIgnoreCase) == true),
                Is.Empty,
                "Class membership must be planned against the matched Connected System Object, which " +
                "already carries its structural class; staging it again is an Add the directory refuses.");
        }
    }

    /// <summary>
    /// Red-first regression for #1051: when the atomic claim reports the CSO was claimed by another
    /// Metaverse Object first, export evaluation must fall back to provisioning a new CSO rather than
    /// leaving the seeded CSO in a stolen or inconsistent state. Uses a repository whose claim always
    /// fails to deterministically simulate the lost race.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_ExportMatchingClaimLost_FallsBackToProvisioningAsync()
    {
        // Arrange - a dedicated fixture wired to a repository that always loses the claim race.
        var claimLostRepo = new ClaimLostSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(
            activity: ActivitiesData.First(),
            syncRules: SyncRulesData,
            repository: claimLostRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);
        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdAttr,
            AttributeId = employeeIdAttr.Id,
            StringValue = "EMP001"
        });

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var csEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == "EmployeeId");

        var cso = SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.ObjectMatchingRules = new List<ObjectMatchingRule>
        {
            BuildExportMatchingRule(targetUserType, csEmployeeIdAttr, employeeIdAttr)
        };

        var cache = new ExportEvaluationCache(
            new Dictionary<int, List<SyncRule>> { { mvUserType.Id, new List<SyncRule> { exportRule } } },
            new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>(),
            Array.Empty<ConnectedSystemObjectAttributeValue>().ToLookup(av => (av.ConnectedSystemObject.Id, av.AttributeId)),
            new List<int> { targetSystem.Id });

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes, cache);

        // Assert - the claim was lost, so the seeded CSO must remain unclaimed...
        Assert.That(cso.MetaverseObjectId, Is.Null, "The CSO must remain unclaimed when the claim is lost to another Metaverse Object");
        Assert.That(cso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.NotJoined), "The CSO's join state must not change when the claim is lost");

        // ...and export evaluation must fall back to provisioning a brand new CSO.
        var createdCsos = localSyncRepo.ConnectedSystemObjects.Values.Where(c => c.Id != cso.Id).ToList();
        Assert.That(createdCsos, Has.Count.EqualTo(1), "A new CSO should be provisioned as a fallback when the claim is lost");
        Assert.That(createdCsos[0].Status, Is.EqualTo(ConnectedSystemObjectStatus.PendingProvisioning));
        Assert.That(createdCsos[0].JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Provisioned));

        Assert.That(result.PendingExports, Has.Count.EqualTo(1), "Expected exactly one PendingExport");
        Assert.That(result.PendingExports[0].ChangeType, Is.EqualTo(PendingExportChangeType.Create),
            "PendingExport should be a Create operation for the newly provisioned CSO");
        Assert.That(result.PendingExports[0].ConnectedSystemObjectId, Is.EqualTo(createdCsos[0].Id));
    }

    /// <summary>
    /// Issue #1085 (opportunistic Provisioned attribution): when export evaluation provisions a new
    /// CSO with deferred saving, the result must record which export Synchronisation Rule caused the
    /// provisioning, keyed by the provisioning CSO's id, so the worker can attribute the Provisioned
    /// outcome node to that rule.
    /// </summary>
    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_ProvisioningCsoDeferred_RecordsProvisioningSyncRuleAsync()
    {
        // Arrange
        var mvo = MetaverseObjectsData[0];
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        mvo.Type = mvUserType;

        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);
        mvo.AttributeValues.Clear();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = employeeIdAttr,
            AttributeId = employeeIdAttr.Id,
            StringValue = "EMP001"
        });

        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var csEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == "EmployeeId");

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.ObjectMatchingRules.Clear();

        exportRule.AttributeFlowRules.Clear();
        var employeeIdMapping = new SyncRuleMapping
        {
            Id = 6002,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = csEmployeeIdAttr,
            TargetConnectedSystemAttributeId = csEmployeeIdAttr.Id
        };
        employeeIdMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 6002,
            Order = 1,
            MetaverseAttribute = employeeIdAttr,
            MetaverseAttributeId = employeeIdAttr.Id
        });
        exportRule.AttributeFlowRules.Add(employeeIdMapping);

        // Empty CsoLookup: no existing join, so evaluation goes down the provisioning path.
        var cache = new ExportEvaluationCache(
            new Dictionary<int, List<SyncRule>> { { mvUserType.Id, new List<SyncRule> { exportRule } } },
            new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>(),
            Array.Empty<ConnectedSystemObjectAttributeValue>().ToLookup(av => (av.ConnectedSystemObject.Id, av.AttributeId)),
            new List<int> { targetSystem.Id });

        var changedAttributes = mvo.AttributeValues.ToList();

        // Act
        var result = await Jim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, changedAttributes, cache, deferSave: true);

        // Assert
        Assert.That(result.ProvisioningCsosToCreate, Has.Count.EqualTo(1),
            "A provisioning CSO should be deferred for batch creation");
        var provisioningCso = result.ProvisioningCsosToCreate[0];
        Assert.That(result.ProvisioningSyncRulesByCsoId.TryGetValue(provisioningCso.Id, out var attributedRule), Is.True,
            "The result should record the export Synchronisation Rule that provisioned the CSO");
        Assert.That(attributedRule, Is.SameAs(exportRule),
            "The attributed Synchronisation Rule should be the export rule that caused provisioning");
    }

    /// <summary>
    /// Repository-level twin semantics: claiming an unclaimed CSO succeeds and sets all four join
    /// fields; a second claim attempt for a different Metaverse Object fails and leaves the first
    /// claim's values intact.
    /// </summary>
    [Test]
    public async Task TryClaimConnectedSystemObjectForJoinAsync_UnclaimedThenContested_FirstClaimWinsSecondLosesAsync()
    {
        // Arrange
        var repo = new SyncRepository();
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var csEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == "EmployeeId");
        var cso = SeedUnclaimedTargetCso(repo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");

        var firstMvoId = Guid.NewGuid();
        var secondMvoId = Guid.NewGuid();
        var firstDateJoined = DateTime.UtcNow;

        // Act - first claim succeeds
        var firstResult = await repo.TryClaimConnectedSystemObjectForJoinAsync(cso.Id, firstMvoId, firstDateJoined, 7, "Export Rule", null, null);

        // Assert
        Assert.That(firstResult, Is.True, "The first claim on an unclaimed CSO must succeed");
        Assert.That(cso.MetaverseObjectId, Is.EqualTo(firstMvoId));
        Assert.That(cso.JoinType, Is.EqualTo(ConnectedSystemObjectJoinType.Joined));
        Assert.That(cso.DateJoined, Is.EqualTo(firstDateJoined));
        Assert.That(cso.Status, Is.EqualTo(ConnectedSystemObjectStatus.Normal));

        // Act - second claim for a different MVO must lose
        var secondResult = await repo.TryClaimConnectedSystemObjectForJoinAsync(cso.Id, secondMvoId, DateTime.UtcNow.AddSeconds(1), 7, "Export Rule", null, null);

        // Assert - the first claim's values are untouched
        Assert.That(secondResult, Is.False, "A second claim on an already-claimed CSO must fail");
        Assert.That(cso.MetaverseObjectId, Is.EqualTo(firstMvoId), "The CSO must remain claimed by the first Metaverse Object");
        Assert.That(cso.DateJoined, Is.EqualTo(firstDateJoined), "The first claim's DateJoined must be untouched by the failed second claim");
    }

    #endregion

    #region Export Match Candidate Prefetch Tests (page-scoped batch export matching)

    /// <summary>
    /// In-memory <see cref="SyncRepository"/> that counts candidate queries, so tests can assert whether export
    /// matching answered from the page's prefetch or looked a Metaverse Object's candidates up itself.
    /// </summary>
    private sealed class CountingSyncRepository : SyncRepository
    {
        public int CandidateQueryCallCount { get; private set; }

        /// <summary>
        /// Every value passed to <see cref="GetExportMatchCandidateIdsAsync"/> across every call, so tests
        /// can assert on exactly what the prefetch queried for, independent of
        /// <see cref="ExportEvaluationCache.ExportMatchCandidates"/>'s own lifecycle (the worker clears it
        /// back to null once the page's evaluation loop finishes, so it cannot be inspected afterwards).
        /// </summary>
        public List<object> CapturedValues { get; } = [];

        public int ExpressionIndexStreamCallCount { get; private set; }

        public override IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamUnjoinedConnectedSystemObjectValues(
            int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds)
        {
            ExpressionIndexStreamCallCount++;
            return base.StreamUnjoinedConnectedSystemObjectValues(connectedSystemId, connectedSystemObjectTypeId, attributeIds);
        }

        public override Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId)>> GetExportMatchCandidateIdsAsync(
            int connectedSystemId,
            int connectedSystemObjectTypeId,
            string connectedSystemAttributeName,
            AttributeDataType dataType,
            bool caseSensitive,
            IReadOnlyCollection<object> values)
        {
            CandidateQueryCallCount++;
            CapturedValues.AddRange(values);
            return base.GetExportMatchCandidateIdsAsync(connectedSystemId, connectedSystemObjectTypeId, connectedSystemAttributeName, dataType, caseSensitive, values);
        }
    }

    /// <summary>
    /// Builds a fresh Metaverse Object of the seeded User type carrying a single EmployeeId value, and
    /// wires up the shared "Dummy User Export Synchronisation Rule 1" as a provisioning-enabled export
    /// rule targeting the Dummy Target System with one Object Matching Rule and one Attribute Flow Rule
    /// mapping EmployeeId. Every prefetch test builds on this shape.
    /// </summary>
    private (MetaverseObject Mvo, ConnectedSystem TargetSystem, ConnectedSystemObjectType TargetUserType,
        ConnectedSystemObjectTypeAttribute CsEmployeeIdAttr, MetaverseAttribute EmployeeIdAttr, SyncRule ExportRule)
        ArrangePrefetchFixture(string employeeIdValue = "EMP001")
    {
        var mvUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        var employeeIdAttr = mvUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.EmployeeId);
        var targetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        var targetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        var csEmployeeIdAttr = targetUserType.Attributes.Single(a => a.Name == "EmployeeId");

        var mvo = new MetaverseObject
        {
            Id = Guid.NewGuid(),
            Type = mvUserType,
            AttributeValues = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    Attribute = employeeIdAttr,
                    AttributeId = employeeIdAttr.Id,
                    StringValue = employeeIdValue
                }
            }
        };

        var exportRule = SyncRulesData.Single(sr => sr.Name == "Dummy User Export Synchronisation Rule 1");
        exportRule.Enabled = true;
        exportRule.Direction = SyncRuleDirection.Export;
        exportRule.MetaverseObjectTypeId = mvUserType.Id;
        exportRule.ConnectedSystemId = targetSystem.Id;
        exportRule.ConnectedSystem = targetSystem;
        exportRule.ConnectedSystemObjectTypeId = targetUserType.Id;
        exportRule.ConnectedSystemObjectType = targetUserType;
        exportRule.ProvisionToConnectedSystem = true;
        exportRule.ObjectScopingCriteriaGroups.Clear();
        exportRule.ObjectMatchingRules = new List<ObjectMatchingRule>
        {
            BuildExportMatchingRule(targetUserType, csEmployeeIdAttr, employeeIdAttr)
        };

        exportRule.AttributeFlowRules.Clear();
        var employeeIdMapping = new SyncRuleMapping
        {
            Id = 7001,
            SyncRule = exportRule,
            TargetConnectedSystemAttribute = csEmployeeIdAttr,
            TargetConnectedSystemAttributeId = csEmployeeIdAttr.Id
        };
        employeeIdMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 7001,
            Order = 1,
            MetaverseAttribute = employeeIdAttr,
            MetaverseAttributeId = employeeIdAttr.Id
        });
        exportRule.AttributeFlowRules.Add(employeeIdMapping);

        return (mvo, targetSystem, targetUserType, csEmployeeIdAttr, employeeIdAttr, exportRule);
    }

    /// <summary>
    /// Builds an <see cref="ExportEvaluationCache"/> whose stable tiers reflect the given rule and target
    /// system(s); <c>CsoLookup</c> defaults to empty (no existing join anywhere), matching most tests here.
    /// </summary>
    private static ExportEvaluationCache BuildPrefetchCache(
        MetaverseObjectType mvoType,
        SyncRule exportRule,
        IReadOnlyList<int> targetSystemIds,
        Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>? csoLookup = null)
        => new(
            new Dictionary<int, List<SyncRule>> { { mvoType.Id, new List<SyncRule> { exportRule } } },
            csoLookup ?? new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>(),
            Array.Empty<ConnectedSystemObjectAttributeValue>().ToLookup(av => (av.ConnectedSystemObject.Id, av.AttributeId)),
            targetSystemIds);

    [Test]
    public async Task PrefetchExportMatchCandidatesForPageAsync_RuleTargetsSystemNotInTargetSystemIds_ExcludedFromCoverageAsync()
    {
        // Arrange - the rule's Connected System is deliberately left out of TargetSystemIds, as though it
        // were the run's own source system and never a genuine export target for this rule.
        var (mvo, _, _, _, _, exportRule) = ArrangePrefetchFixture();
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, targetSystemIds: []);

        // Act
        await Jim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo });

        // Assert
        Assert.That(cache.ExportMatchCandidates!.IsCovered(mvo.Id, exportRule.Id), Is.False,
            "A rule whose Connected System is not a target must not be covered by the prefetch");
    }

    [Test]
    public async Task PrefetchExportMatchCandidatesForPageAsync_ProvisioningDisabled_ExcludedFromCoverageAsync()
    {
        // Arrange
        var (mvo, targetSystem, _, _, _, exportRule) = ArrangePrefetchFixture();
        exportRule.ProvisionToConnectedSystem = false;
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);

        // Act
        await Jim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo });

        // Assert
        Assert.That(cache.ExportMatchCandidates!.IsCovered(mvo.Id, exportRule.Id), Is.False,
            "A rule with provisioning disabled must not be covered by the prefetch");
    }

    [Test]
    public async Task PrefetchExportMatchCandidatesForPageAsync_MvoAlreadyHasCsoInTarget_ExcludedFromCoverageAsync()
    {
        // Arrange - CsoLookup already carries an entry for this (MVO, Connected System) pair, exactly as
        // it would once the Metaverse Object is already joined there.
        var (mvo, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture();
        var existingCso = SeedUnclaimedTargetCso(SyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");
        existingCso.MetaverseObjectId = mvo.Id;

        var csoLookup = new Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>
        {
            { (mvo.Id, targetSystem.Id), existingCso }
        };
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id], csoLookup);

        // Act
        await Jim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo });

        // Assert
        Assert.That(cache.ExportMatchCandidates!.IsCovered(mvo.Id, exportRule.Id), Is.False,
            "A Metaverse Object that already has a Connected System Object in the target must not be covered by the prefetch");
    }

    [Test]
    public async Task PrefetchExportMatchCandidatesForPageAsync_EligiblePair_CoversItAndPopulatesCandidatesViaOneBatchQueryAsync()
    {
        // Arrange
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (mvo, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture();
        var cso = SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);

        // Act
        await localJim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo });

        // Assert
        var matchingRule = exportRule.ObjectMatchingRules.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.ExportMatchCandidates!.IsCovered(mvo.Id, exportRule.Id), Is.True);
            Assert.That(cache.ExportMatchCandidates.GetCandidates(matchingRule.Id, "EMP001"), Does.Contain(cso.Id));
            Assert.That(countingRepo.CandidateQueryCallCount, Is.EqualTo(1), "One matching-rule group should issue exactly one batch query");
        }
    }

    [Test]
    public async Task PrefetchExportMatchCandidatesForPageAsync_TwoMvosSameRuleAndValue_IssuesOneBatchQueryAsync()
    {
        // Arrange - two Metaverse Objects resolve the same rule and value; the batch grouping must
        // collapse them into a single database round trip rather than one per object.
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (mvo1, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture();
        var (mvo2, _, _, _, _, _) = ArrangePrefetchFixture();
        SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");
        var cache = BuildPrefetchCache(mvo1.Type!, exportRule, [targetSystem.Id]);

        // Act
        await localJim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo1, mvo2 });

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.ExportMatchCandidates!.IsCovered(mvo1.Id, exportRule.Id), Is.True);
            Assert.That(cache.ExportMatchCandidates.IsCovered(mvo2.Id, exportRule.Id), Is.True);
            Assert.That(countingRepo.CandidateQueryCallCount, Is.EqualTo(1),
                "Two Metaverse Objects resolving the same rule and value must still issue only one batch query");
        }
    }

    [Test]
    public async Task PrefetchExportMatchCandidatesForPageAsync_CalledAgain_ReplacesPreviousPageCandidatesAsync()
    {
        // Arrange
        var (mvo, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture();
        SeedUnclaimedTargetCso(SyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);

        await Jim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo });
        var firstPageCandidates = cache.ExportMatchCandidates;
        Assert.That(firstPageCandidates!.IsCovered(mvo.Id, exportRule.Id), Is.True, "Sanity check on the first page");

        // Act - the next page has no Metaverse Objects needing export matching at all.
        await Jim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, Array.Empty<MetaverseObject>());

        // Assert - a fresh instance, and the first page's coverage does not survive into it.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.ExportMatchCandidates, Is.Not.SameAs(firstPageCandidates));
            Assert.That(cache.ExportMatchCandidates!.IsCovered(mvo.Id, exportRule.Id), Is.False,
                "The previous page's covered pairs must not survive into the new page's candidates");
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_PrefetchedCoveredWithCandidate_JoinsWithoutPerObjectQueryAsync()
    {
        // Arrange
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (mvo, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture();
        var cso = SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);

        await localJim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo });
        var queriesAfterPrefetch = countingRepo.CandidateQueryCallCount;

        // Act
        var result = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, mvo.AttributeValues.ToList(), cache);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cso.MetaverseObjectId, Is.EqualTo(mvo.Id), "The prefetched candidate should be joined");
            Assert.That(result.PendingExports, Has.Count.EqualTo(1));
            Assert.That(result.PendingExports[0].ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(countingRepo.CandidateQueryCallCount, Is.EqualTo(queriesAfterPrefetch),
                "A covered pair with a prefetched candidate must never look its candidates up again");
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_PrefetchedCoveredNoCandidate_ProvisionsWithoutPerObjectQueryAsync()
    {
        // Arrange - no CSO seeded: the prefetch covers the pair but finds nothing.
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (mvo, targetSystem, _, _, _, exportRule) = ArrangePrefetchFixture();
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);

        await localJim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo });
        var queriesAfterPrefetch = countingRepo.CandidateQueryCallCount;

        // Act
        var result = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, mvo.AttributeValues.ToList(), cache);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.PendingExports, Has.Count.EqualTo(1));
            Assert.That(result.PendingExports[0].ChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(countingRepo.CandidateQueryCallCount, Is.EqualTo(queriesAfterPrefetch),
                "A covered pair with no prefetched candidate must provision without looking its candidates up again");
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_PrefetchedSecondValueHeld_JoinsTheObjectHoldingItAsync()
    {
        // #2052: the prefetch looked up only the first value a Metaverse Object held, so an account holding the second
        // was never found and a duplicate was provisioned beside it.
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (mvo, targetSystem, targetUserType, csEmployeeIdAttr, employeeIdAttr, exportRule) = ArrangePrefetchFixture("EMP001");
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(), Attribute = employeeIdAttr, AttributeId = employeeIdAttr.Id, StringValue = "EMP002"
        });
        var cso = SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP002");
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);

        await localJim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo });
        var result = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, mvo.AttributeValues.ToList(), cache);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(countingRepo.CapturedValues, Is.EquivalentTo(new[] { "EMP001", "EMP002" }), "every value is looked up");
            Assert.That(cso.MetaverseObjectId, Is.EqualTo(mvo.Id));
            Assert.That(cso.JoinMatchValue, Is.EqualTo("EMP002"));
            Assert.That(result.ProvisioningCsosToCreate, Is.Empty);
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_ExpressionRule_BuildsTheRunIndexOnceAndForgetsTheClaimedObjectAsync()
    {
        // #2052: a rule computing its value with an expression is answered from an index built once for the run, not by
        // the page prefetch's attribute query; the first Metaverse Object's claim takes its account out of the index.
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (joiner, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture("emp001");
        var (provisioner, _, _, _, _, _) = ArrangePrefetchFixture("emp001");
        var matchingRule = exportRule.ObjectMatchingRules.Single();
        matchingRule.CaseSensitive = true;
        matchingRule.Sources.Single().ConnectedSystemAttribute = null;
        matchingRule.Sources.Single().ConnectedSystemAttributeId = null;
        matchingRule.Sources.Single().Expression = "Lower(cs[\"EmployeeId\"])";
        var account = SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");
        var cache = BuildPrefetchCache(joiner.Type!, exportRule, [targetSystem.Id]);

        await localJim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { joiner, provisioner });
        var joined = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(joiner, joiner.AttributeValues.ToList(), cache);
        var index = cache.ExpressionMatchIndexes.Single().Value;
        var heldAfterClaim = index.GetCandidates("emp001").ToList();
        var provisioned = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(provisioner, provisioner.AttributeValues.ToList(), cache);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(countingRepo.CandidateQueryCallCount, Is.Zero, "an expression rule has no attribute for the prefetch to query");
            Assert.That(countingRepo.ExpressionIndexStreamCallCount, Is.EqualTo(1), "the index is built once for the run");
            Assert.That(account.MetaverseObjectId, Is.EqualTo(joiner.Id));
            Assert.That(account.JoinMatchValue, Is.EqualTo("emp001"));
            Assert.That(joined.PendingExports.Single().ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(heldAfterClaim, Is.Empty, "the claim takes the account out of the run's index");
            Assert.That(provisioned.PendingExports.Single().ChangeType, Is.EqualTo(PendingExportChangeType.Create));
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_NotCoveredByPrefetch_UsesPerObjectPathAsync()
    {
        // Arrange - no prefetch is performed for this cache, so ExportMatchCandidates stays null (the
        // default), exactly as every non-worker caller (recall, deprovisioning, preview) leaves it.
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (mvo, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture();
        var cso = SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);

        // Act
        var result = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, mvo.AttributeValues.ToList(), cache);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cso.MetaverseObjectId, Is.EqualTo(mvo.Id), "Export matching should still join by looking its candidates up");
            Assert.That(result.PendingExports[0].ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(countingRepo.CandidateQueryCallCount, Is.EqualTo(1),
                "With no prefetch performed, export matching must look the Metaverse Object's candidates up itself");
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_TwoMvosSameValueOneCandidate_FirstJoinsSecondProvisionsAsync()
    {
        // Arrange
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (mvo1, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture();
        var (mvo2, _, _, _, _, _) = ArrangePrefetchFixture();
        var cso = SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");
        var cache = BuildPrefetchCache(mvo1.Type!, exportRule, [targetSystem.Id]);

        await localJim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo1, mvo2 });
        var queriesAfterPrefetch = countingRepo.CandidateQueryCallCount;

        // Act - evaluate in page order
        var result1 = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(mvo1, mvo1.AttributeValues.ToList(), cache);
        var result2 = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(mvo2, mvo2.AttributeValues.ToList(), cache);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cso.MetaverseObjectId, Is.EqualTo(mvo1.Id), "The first Metaverse Object should claim the only candidate");
            Assert.That(result1.PendingExports[0].ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(result2.PendingExports[0].ChangeType, Is.EqualTo(PendingExportChangeType.Create),
                "The second Metaverse Object must provision once the only candidate has been claimed");
            Assert.That(countingRepo.CandidateQueryCallCount, Is.EqualTo(queriesAfterPrefetch),
                "Both Metaverse Objects were covered by the prefetch; neither should look its candidates up again");
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_TwoMvosSameValueTwoCandidates_BothAreAmbiguousAndNothingIsClaimedAsync()
    {
        // #2052: previously the first Metaverse Object took the lower-id account and the second the other, so which
        // identity received which account was decided by ids. Two accounts holding the value is ambiguous for each.
        // Arrange
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (mvo1, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture();
        var (mvo2, _, _, _, _, _) = ArrangePrefetchFixture();

        ConnectedSystemObject BuildCso(Guid id) => new()
        {
            Id = id,
            ConnectedSystemId = targetSystem.Id,
            Type = targetUserType,
            TypeId = targetUserType.Id,
            Status = ConnectedSystemObjectStatus.Normal,
            AttributeValues = new()
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    Attribute = csEmployeeIdAttr,
                    AttributeId = csEmployeeIdAttr.Id,
                    StringValue = "EMP001"
                }
            }
        };
        var firstCso = BuildCso(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var secondCso = BuildCso(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        localSyncRepo.SeedConnectedSystemObject(firstCso);
        localSyncRepo.SeedConnectedSystemObject(secondCso);

        var cache = BuildPrefetchCache(mvo1.Type!, exportRule, [targetSystem.Id]);
        await localJim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo1, mvo2 });

        // Act
        var result1 = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(mvo1, mvo1.AttributeValues.ToList(), cache);
        var result2 = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(mvo2, mvo2.AttributeValues.ToList(), cache);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstCso.MetaverseObjectId, Is.Null, "Neither account may be claimed while two match");
            Assert.That(secondCso.MetaverseObjectId, Is.Null);
            foreach (var (result, mvo) in new[] { (result1, mvo1), (result2, mvo2) })
            {
                Assert.That(result.PendingExports, Is.Empty, "Nothing is staged: neither a join's Update nor a provisioning Create");
                Assert.That(result.ProvisioningCsosToCreate, Is.Empty);
                var error = result.ProvisioningMatchErrors.SingleOrDefault();
                Assert.That(error?.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.AmbiguousProvisioningMatch));
                Assert.That(error?.MetaverseObjectId, Is.EqualTo(mvo.Id));
                Assert.That(error?.SyncRuleId, Is.EqualTo(exportRule.Id));
                Assert.That(error?.Candidates.Select(c => c.CandidateId), Is.EquivalentTo(new[] { firstCso.Id, secondCso.Id }));
            }
        }
    }

    [Test]
    public async Task EvaluateExportRulesWithNoNetChangeDetectionAsync_PrefetchedMisconfiguredRule_ReportsTheFailureAndDoesNotProvisionAsync()
    {
        // Arrange - the rule's only source carries no Connected System attribute (a configuration fault). #2052:
        // previously treated as no match, so every Metaverse Object provisioned a duplicate of an existing account.
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (mvo, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture();
        exportRule.ObjectMatchingRules.Single().Sources.Single().ConnectedSystemAttribute = null;
        exportRule.ObjectMatchingRules.Single().Sources.Single().ConnectedSystemAttributeId = null;

        // A CSO exists that WOULD match on EmployeeId if the rule were configured correctly, proving the
        // rule genuinely never got to compare it (matching "by luck" would be a worse bug than never matching).
        SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");

        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);
        await localJim.ExportEvaluation.PrefetchExportMatchCandidatesForPageAsync(cache, new[] { mvo });

        // Act
        var result = await localJim.ExportEvaluation.EvaluateExportRulesWithNoNetChangeDetectionAsync(
            mvo, mvo.AttributeValues.ToList(), cache);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.PendingExports, Is.Empty, "A rule that cannot be worked out must not let the object provision");
            Assert.That(result.ProvisioningCsosToCreate, Is.Empty);
            var error = result.ProvisioningMatchErrors.SingleOrDefault();
            Assert.That(error?.ErrorType, Is.EqualTo(ActivityRunProfileExecutionItemErrorType.ObjectMatchingRuleFailed));
            Assert.That(error?.Message, Does.Contain("provisioned"));
            Assert.That(error?.Candidates, Is.Empty);
        }
    }

    #endregion

    #region Export Match Candidate Lifecycle Tests (SyncTaskProcessorBase.EvaluatePendingExportsAsync)

    /// <summary>
    /// Exposes <see cref="SyncTaskProcessorBase"/>'s protected export-evaluation state so tests can drive
    /// <c>EvaluatePendingExportsAsync</c> directly and assert on
    /// <see cref="ExportEvaluationCache.ExportMatchCandidates"/>'s lifecycle without running a full
    /// synchronisation.
    /// </summary>
    private sealed class TestableSyncFullSyncTaskProcessor : SyncFullSyncTaskProcessor
    {
        public TestableSyncFullSyncTaskProcessor(
            ISyncEngine syncEngine,
            ISyncServer syncServer,
            ISyncRepository syncRepository,
            ConnectedSystem connectedSystem,
            ConnectedSystemRunProfile connectedSystemRunProfile,
            Activity activity,
            CancellationTokenSource cancellationTokenSource)
            : base(syncEngine, syncServer, syncRepository, connectedSystem, connectedSystemRunProfile, activity, cancellationTokenSource)
        {
        }

        public ExportEvaluationCache? Cache
        {
            get => _exportEvaluationCache;
            set => _exportEvaluationCache = value;
        }

        public void QueuePendingExportEvaluation(MetaverseObject mvo, List<MetaverseObjectAttributeValue> changedAttributes)
            => _pendingExportEvaluations.Add((mvo, changedAttributes, null));

        public void QueuePendingMvoDeletion(MetaverseObject mvo)
            => _pendingMvoDeletions.Add((mvo, []));

        public Task RunEvaluatePendingExportsAsync() => EvaluatePendingExportsAsync();
    }

    [Test]
    public async Task EvaluatePendingExportsAsync_NormalCompletion_ClearsExportMatchCandidatesAsync()
    {
        // Arrange
        var (mvo, targetSystem, _, _, _, exportRule) = ArrangePrefetchFixture();
        SyncRepo.SeedMetaverseObject(mvo);
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);

        var runProfile = ConnectedSystemRunProfilesData.Single(rp => rp.Name == "Dummy Target System Export");
        var processor = new TestableSyncFullSyncTaskProcessor(
            new SyncEngine(), new SyncServer(Jim), SyncRepo, targetSystem, runProfile, ActivitiesData.First(), new CancellationTokenSource())
        {
            Cache = cache
        };
        processor.QueuePendingExportEvaluation(mvo, mvo.AttributeValues.ToList());

        // Act
        await processor.RunEvaluatePendingExportsAsync();

        // Assert
        Assert.That(processor.Cache!.ExportMatchCandidates, Is.Null,
            "Page-scoped export-matching candidates must not survive past the page's own evaluation");
    }

    [Test]
    public async Task EvaluatePendingExportsAsync_EvaluationThrows_StillClearsExportMatchCandidatesAsync()
    {
        // Arrange - a mocked ISyncServer whose export evaluation throws, simulating an unhandled failure
        // partway through the page's evaluation loop. PrefetchExportMatchCandidatesForPageAsync's mock
        // populates the cache exactly as the real implementation would, so the test proves the finally
        // block clears a genuinely populated instance, not one that was already empty.
        var mockSyncServer = new Mock<ISyncServer>();
        mockSyncServer
            .Setup(s => s.RefreshExportEvaluationCacheForEvaluationsAsync(It.IsAny<ExportEvaluationCache>(),
                It.IsAny<IReadOnlyCollection<(MetaverseObject Mvo, IReadOnlyCollection<MetaverseObjectAttributeValue> ChangedAttributes)>>()))
            .Returns(Task.CompletedTask);
        mockSyncServer
            .Setup(s => s.PrefetchExportMatchCandidatesForPageAsync(It.IsAny<ExportEvaluationCache>(), It.IsAny<IReadOnlyCollection<MetaverseObject>>()))
            .Callback<ExportEvaluationCache, IReadOnlyCollection<MetaverseObject>>((c, _) => c.ExportMatchCandidates = new ExportMatchCandidates())
            .Returns(Task.CompletedTask);
        mockSyncServer
            .Setup(s => s.EvaluateExportRulesWithNoNetChangeDetectionAsync(
                It.IsAny<MetaverseObject>(), It.IsAny<List<MetaverseObjectAttributeValue>>(), It.IsAny<ExportEvaluationCache>(),
                It.IsAny<bool>(), It.IsAny<HashSet<MetaverseObjectAttributeValue>>(), It.IsAny<List<PendingExport>>()))
            .ThrowsAsync(new InvalidOperationException("simulated export evaluation failure"));

        var (mvo, targetSystem, _, _, _, exportRule) = ArrangePrefetchFixture();
        var cache = BuildPrefetchCache(mvo.Type!, exportRule, [targetSystem.Id]);

        var runProfile = ConnectedSystemRunProfilesData.Single(rp => rp.Name == "Dummy Target System Export");
        var processor = new TestableSyncFullSyncTaskProcessor(
            new SyncEngine(), mockSyncServer.Object, SyncRepo, targetSystem, runProfile, ActivitiesData.First(), new CancellationTokenSource())
        {
            Cache = cache
        };
        processor.QueuePendingExportEvaluation(mvo, mvo.AttributeValues.ToList());

        // Act & Assert
        Assert.ThrowsAsync<InvalidOperationException>(async () => await processor.RunEvaluatePendingExportsAsync());
        Assert.That(processor.Cache!.ExportMatchCandidates, Is.Null,
            "Even when evaluation throws, page-scoped export-matching candidates must be cleared before the exception propagates");
    }

    /// <summary>
    /// The worker call that actually delivers the speed-up: a real page, run through the real
    /// <see cref="SyncFullSyncTaskProcessor.EvaluatePendingExportsAsync"/>, with two Metaverse Objects that
    /// both reach <see cref="OutboundStagingOutcome.ProvisionNewCso"/> against the same Object Matching
    /// Rule. One resolves to a value a seeded Connected System Object holds (joins); the other resolves to
    /// a value nothing holds (provisions). Both must be answered from a single page-wide batch query, and
    /// neither may look its candidates up again.
    /// </summary>
    [Test]
    public async Task EvaluatePendingExportsAsync_PageReachesProvisionNewCsoWithMatchingRule_PrefetchesOncePerPageAndNeverQueriesPerObjectAsync()
    {
        // Arrange
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (joiningMvo, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture(employeeIdValue: "EMP001");
        var (provisioningMvo, _, _, _, _, _) = ArrangePrefetchFixture(employeeIdValue: "EMP002");
        localSyncRepo.SeedMetaverseObject(joiningMvo);
        localSyncRepo.SeedMetaverseObject(provisioningMvo);

        // Only EMP001 has a candidate; EMP002 has none. Both values share the same rule, Connected System,
        // Connected System Object Type and attribute, so a correct prefetch groups them into one query.
        var cso = SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP001");

        var cache = BuildPrefetchCache(joiningMvo.Type!, exportRule, [targetSystem.Id]);
        var runProfile = ConnectedSystemRunProfilesData.Single(rp => rp.Name == "Dummy Target System Export");
        var processor = new TestableSyncFullSyncTaskProcessor(
            new SyncEngine(), new SyncServer(localJim), localSyncRepo, targetSystem, runProfile, ActivitiesData.First(), new CancellationTokenSource())
        {
            Cache = cache
        };
        processor.QueuePendingExportEvaluation(joiningMvo, joiningMvo.AttributeValues.ToList());
        processor.QueuePendingExportEvaluation(provisioningMvo, provisioningMvo.AttributeValues.ToList());

        // Act
        await processor.RunEvaluatePendingExportsAsync();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cso.MetaverseObjectId, Is.EqualTo(joiningMvo.Id), "The Metaverse Object whose value matched should have joined the seeded CSO");
            Assert.That(countingRepo.CandidateQueryCallCount, Is.EqualTo(1),
                "The page's export matching should be answered by one batch query covering both Metaverse Objects, not one per object");
        }
    }

    /// <summary>
    /// A page's own deletion queue must not leak into what the prefetch queries for: a Metaverse Object
    /// queued via <see cref="SyncTaskProcessorBase.EvaluatePendingExportsAsync"/>'s pending-deletion set is
    /// already skipped for evaluation, and this pins that its value is also never sent to
    /// <see cref="ISyncRepository.GetExportMatchCandidateIdsAsync"/>. Asserted on the values the batch
    /// query actually received, not on <see cref="ExportEvaluationCache.ExportMatchCandidates"/> after the
    /// call: the worker's own finally block clears that back to null once the page's evaluation loop
    /// finishes, so it carries no information by the time a test could inspect it.
    /// </summary>
    [Test]
    public async Task EvaluatePendingExportsAsync_MvoPendingImmediateDeletion_ExcludedFromPrefetchValuesAsync()
    {
        // Arrange
        var countingRepo = new CountingSyncRepository();
        var localSyncRepo = TestUtilities.CreateSyncRepository(activity: ActivitiesData.First(), syncRules: SyncRulesData, repository: countingRepo);
        using var localJim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: localSyncRepo);

        var (survivingMvo, targetSystem, targetUserType, csEmployeeIdAttr, _, exportRule) = ArrangePrefetchFixture(employeeIdValue: "EMP001");
        var (doomedMvo, _, _, _, _, _) = ArrangePrefetchFixture(employeeIdValue: "EMP999");
        localSyncRepo.SeedMetaverseObject(survivingMvo);
        localSyncRepo.SeedMetaverseObject(doomedMvo);

        // A candidate exists for the doomed Metaverse Object's own value. Both Metaverse Objects resolve
        // the same rule, Connected System, Connected System Object Type and attribute, so if the doomed
        // one's value leaked into the prefetch despite the deletion queue, it would land in the very same
        // batch query as the surviving one's value, and CapturedValues would show it.
        SeedUnclaimedTargetCso(localSyncRepo, targetSystem, targetUserType, csEmployeeIdAttr, "EMP999");

        var cache = BuildPrefetchCache(survivingMvo.Type!, exportRule, [targetSystem.Id]);
        var runProfile = ConnectedSystemRunProfilesData.Single(rp => rp.Name == "Dummy Target System Export");
        var processor = new TestableSyncFullSyncTaskProcessor(
            new SyncEngine(), new SyncServer(localJim), localSyncRepo, targetSystem, runProfile, ActivitiesData.First(), new CancellationTokenSource())
        {
            Cache = cache
        };
        processor.QueuePendingExportEvaluation(survivingMvo, survivingMvo.AttributeValues.ToList());
        processor.QueuePendingExportEvaluation(doomedMvo, doomedMvo.AttributeValues.ToList());
        processor.QueuePendingMvoDeletion(doomedMvo);

        // Act
        await processor.RunEvaluatePendingExportsAsync();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(countingRepo.CapturedValues, Does.Contain("EMP001"),
                "The surviving Metaverse Object's value should still reach the batch query");
            Assert.That(countingRepo.CapturedValues, Does.Not.Contain("EMP999"),
                "A Metaverse Object pending immediate deletion must be excluded from the prefetch's queried values");
            Assert.That(countingRepo.CandidateQueryCallCount, Is.EqualTo(1), "The surviving Metaverse Object is answered from the prefetch");
        }
    }

    #endregion

    #region Outbound preview evaluation (#288 plan Phase 2)

    [Test]
    public async Task EvaluateOutboundPreviewAsync_JoinedCsoMissingTheFlowedValue_ReportsAnUpdateWithTheDeltaAndPersistsNothing()
    {
        // Arrange - the writeback topology: a joined CSO that does not hold the flowed value
        var (mvo, sourceSystem, exportRule, csEmployeeIdAttr, cso, _) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: null);
        SyncRepo.SeedMetaverseObject(mvo);
        var pendingExportCountBefore = PendingExportsData.Count;

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutboundPreviewAsync([mvo.Id]);

        // Assert - the decision record says an Update would be staged, and nothing was
        Assert.That(result.Entries, Has.Count.EqualTo(1));
        var entry = result.Entries[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Kind, Is.EqualTo(OutboundPreviewEntryKind.Staging));
            Assert.That(entry.MetaverseObjectId, Is.EqualTo(mvo.Id));
            Assert.That(entry.ConnectedSystemId, Is.EqualTo(sourceSystem.Id));
            Assert.That(entry.SyncRuleId, Is.EqualTo(exportRule.Id));
            Assert.That(entry.StagingOutcome, Is.EqualTo(OutboundStagingOutcome.UpdateExistingCso));
            Assert.That(entry.EffectiveChangeType, Is.EqualTo(PendingExportChangeType.Update));
            Assert.That(entry.ExistingTargetCsoId, Is.EqualTo(cso.Id));
            Assert.That(entry.AttributeChanges.Any(avc => avc.AttributeId == csEmployeeIdAttr.Id && avc.StringValue == "EMP001"),
                Is.True, "The previewed change must carry the flowed value");
            Assert.That(PendingExportsData, Has.Count.EqualTo(pendingExportCountBefore), "A preview must persist nothing");
        }
    }

    [Test]
    public async Task EvaluateOutboundPreviewAsync_TargetAlreadyHoldsTheValue_ReportsNoChangesNeeded()
    {
        // Arrange - the CSO already holds EMP001, so a real evaluation would stage nothing (no net change)
        var (mvo, _, _, _, _, _) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: "EMP001");
        SyncRepo.SeedMetaverseObject(mvo);

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutboundPreviewAsync([mvo.Id]);

        // Assert - the entry is still reported (the administrator sees the rule was evaluated), carrying no changes
        Assert.That(result.Entries, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Entries[0].AttributeChanges, Is.Empty);
            Assert.That(result.Entries[0].NoNetChangeSkippedCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task EvaluateOutboundPreviewAsync_NoTargetPresenceAndProvisioningEnabled_ReportsACreateWithoutCreatingAnything()
    {
        // Arrange - remove the joined CSO so the provisioning path is taken
        var (mvo, _, _, csEmployeeIdAttr, cso, _) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: null);
        SyncRepo.SeedMetaverseObject(mvo);
        SyncRepo.RemoveConnectedSystemObject(cso);
        var csoCountBefore = SyncRepo.ConnectedSystemObjectCount;

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutboundPreviewAsync([mvo.Id]);

        // Assert - a Create decision record; no pending provisioning CSO and no Pending Export were created
        Assert.That(result.Entries, Has.Count.EqualTo(1));
        var entry = result.Entries[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.StagingOutcome, Is.EqualTo(OutboundStagingOutcome.ProvisionNewCso));
            Assert.That(entry.EffectiveChangeType, Is.EqualTo(PendingExportChangeType.Create));
            Assert.That(entry.AttributeChanges.Any(avc => avc.AttributeId == csEmployeeIdAttr.Id && avc.StringValue == "EMP001"),
                Is.True, "A Create preview must carry the mapped attributes");
            Assert.That(SyncRepo.ConnectedSystemObjectCount, Is.EqualTo(csoCountBefore),
                "A preview must not create a pending provisioning CSO");
            Assert.That(PendingExportsData, Is.Empty, "A preview must persist nothing");
        }
    }

    [Test]
    public async Task EvaluateOutboundPreviewAsync_MvoOutOfScopeWithAJoinedCso_ReportsTheDeprovisioningVerdict()
    {
        // Arrange - scope the rule so the MVO falls outside it; the joined CSO would be deprovisioned
        var (mvo, _, exportRule, _, cso, _) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: null);
        SyncRepo.SeedMetaverseObject(mvo);
        exportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        var scopingGroup = new SyncRuleScopingCriteriaGroup();
        scopingGroup.Criteria.Add(new SyncRuleScopingCriteria
        {
            MetaverseAttribute = MetaverseObjectTypesData.Single( t => t.Name == "User").Attributes
                .Single(a => a.Name == Constants.BuiltInAttributes.DisplayName),
            ComparisonType = SearchComparisonType.Equals,
            StringValue = "a display name this Metaverse Object does not have"
        });
        exportRule.ObjectScopingCriteriaGroups.Add(scopingGroup);

        SyncRepo.RecordCoverage(exportRule, cso); // the rule has covered the account it now deprovisions (#3170)

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutboundPreviewAsync([mvo.Id]);

        // Assert - a deprovisioning decision record; the CSO is untouched
        Assert.That(result.Entries, Has.Count.EqualTo(1));
        var entry = result.Entries[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Kind, Is.EqualTo(OutboundPreviewEntryKind.Deprovisioning));
            Assert.That(entry.DeprovisioningDecision!.Value.Action, Is.EqualTo(OutOfScopeDeprovisioningAction.StageDeprovisioningExport));
            Assert.That(cso.MetaverseObjectId, Is.EqualTo(mvo.Id), "A preview must not disconnect the CSO");
            Assert.That(PendingExportsData, Is.Empty, "A preview must persist nothing");
        }
    }

    /// <summary>
    /// The scope-out cancellation, mirrored in preview: a joined target CSO that is still
    /// Pending Provisioning with no export ever sent has nothing to deprovision, so the real run cancels the
    /// provisioning outright rather than staging a Delete. The preview must report the same verdict as its own
    /// entry kind, not as an ordinary Deprovisioning decision, and must propose nothing and touch nothing.
    /// </summary>
    [Test]
    public async Task EvaluateOutboundPreviewAsync_MvoOutOfScopeWithNeverExportedProvisioningCso_ReportsProvisioningCancelledAsync()
    {
        // Arrange - scope the rule so the MVO falls outside it; the joined CSO is still Pending Provisioning
        // with an unsent Create Pending Export, so nothing was ever exported. The scope-out cancellation
        // (unlike the Metaverse Object deletion path) needs the Pending Export itself as proof the CSO is
        // persisted and safe to remove; see ScopeOutCancelsNeverExportedProvisioning.
        var (mvo, _, exportRule, _, cso, _) = ArrangeWritebackToSourceFixture(csoStoredEmployeeId: null);
        SyncRepo.SeedMetaverseObject(mvo);
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        ArrangePendingExport(cso, mvo, PendingExportChangeType.Create, PendingExportStatus.Pending);
        exportRule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        var scopingGroup = new SyncRuleScopingCriteriaGroup();
        scopingGroup.Criteria.Add(new SyncRuleScopingCriteria
        {
            MetaverseAttribute = MetaverseObjectTypesData.Single(t => t.Name == "User").Attributes
                .Single(a => a.Name == Constants.BuiltInAttributes.DisplayName),
            ComparisonType = SearchComparisonType.Equals,
            StringValue = "a display name this Metaverse Object does not have"
        });
        exportRule.ObjectScopingCriteriaGroups.Add(scopingGroup);

        SyncRepo.RecordCoverage(exportRule, cso); // the rule has covered the account it now deprovisions (#3170)

        // Act
        var result = await Jim.ExportEvaluation.EvaluateOutboundPreviewAsync([mvo.Id]);

        // Assert - a ProvisioningCancelled decision record; the CSO is left exactly as it was
        Assert.That(result.Entries, Has.Count.EqualTo(1));
        var entry = result.Entries[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Kind, Is.EqualTo(OutboundPreviewEntryKind.ProvisioningCancelled));
            Assert.That(entry.ConnectedSystemId, Is.EqualTo(exportRule.ConnectedSystemId));
            Assert.That(entry.ExistingTargetCsoId, Is.EqualTo(cso.Id));
            Assert.That(SyncRepo.ConnectedSystemObjects.ContainsKey(cso.Id), Is.True, "A preview must not remove the CSO");
            Assert.That(cso.MetaverseObjectId, Is.EqualTo(mvo.Id), "A preview must not disconnect the CSO");
            Assert.That(PendingExportsData, Has.Count.EqualTo(1), "A preview must not touch the seeded unsent Create");
        }
    }

    #endregion
}
