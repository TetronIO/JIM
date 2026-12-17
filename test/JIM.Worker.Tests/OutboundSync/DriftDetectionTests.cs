// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Application.Services;
using JIM.Application.UniqueValues;
using JIM.Models.Core;
using JIM.Models.Expressions;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.PostgresData;
using JIM.Utilities;
using JIM.Worker.Tests.Models;
using Microsoft.EntityFrameworkCore;
using MockQueryable.Moq;
using Moq;
using SyncRepository = JIM.InMemoryData.SyncRepository;

namespace JIM.Worker.Tests.OutboundSync;

/// <summary>
/// Tests for DriftDetectionService - detecting and remediating unauthorised changes in target systems.
/// </summary>
public class DriftDetectionTests
{
    #region accessors
    private Mock<JimDbContext> MockJimDbContext { get; set; } = null!;
    private List<ConnectedSystem> ConnectedSystemsData { get; set; } = null!;
    private List<ConnectedSystemObject> ConnectedSystemObjectsData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemObject>> MockDbSetConnectedSystemObjects { get; set; } = null!;
    private Mock<DbSet<ConnectedSystem>> MockDbSetConnectedSystems { get; set; } = null!;
    private List<ConnectedSystemObjectType> ConnectedSystemObjectTypesData { get; set; } = null!;
    private Mock<DbSet<ConnectedSystemObjectType>> MockDbSetConnectedSystemObjectTypes { get; set; } = null!;
    private List<MetaverseObject> MetaverseObjectsData { get; set; } = null!;
    private Mock<DbSet<MetaverseObject>> MockDbSetMetaverseObjects { get; set; } = null!;
    private List<MetaverseObjectType> MetaverseObjectTypesData { get; set; } = null!;
    private Mock<DbSet<MetaverseObjectType>> MockDbSetMetaverseObjectTypes { get; set; } = null!;
    private List<SyncRule> SyncRulesData { get; set; } = null!;
    private Mock<DbSet<SyncRule>> MockDbSetSyncRules { get; set; } = null!;
    private List<PendingExport> PendingExportsData { get; set; } = null!;
    private Mock<DbSet<PendingExport>> MockDbSetPendingExports { get; set; } = null!;
    private JimApplication Jim { get; set; } = null!;
    private SyncRepository SyncRepo { get; set; } = null!;
    private ConnectedSystem TargetSystem { get; set; } = null!;
    private ConnectedSystemObjectType TargetUserType { get; set; } = null!;
    private MetaverseObjectType MvoUserType { get; set; } = null!;
    private MetaverseAttribute DisplayNameMvAttr { get; set; } = null!;
    private ConnectedSystemObjectTypeAttribute DisplayNameCsoAttr { get; set; } = null!;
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

        // Set up the Connected Systems mock
        ConnectedSystemsData = TestUtilities.GetConnectedSystemData();
        MockDbSetConnectedSystems = ConnectedSystemsData.BuildMockDbSet();

        // Set up the Connected System Object Types mock
        ConnectedSystemObjectTypesData = TestUtilities.GetConnectedSystemObjectTypeData();
        MockDbSetConnectedSystemObjectTypes = ConnectedSystemObjectTypesData.BuildMockDbSet();

        // Set up the Connected System Objects mock
        ConnectedSystemObjectsData = new List<ConnectedSystemObject>();
        MockDbSetConnectedSystemObjects = ConnectedSystemObjectsData.BuildMockDbSet();

        // Set up the Metaverse Objects mock
        MetaverseObjectsData = new List<MetaverseObject>();
        MockDbSetMetaverseObjects = MetaverseObjectsData.BuildMockDbSet();

        // Set up the Metaverse Object Types mock
        MetaverseObjectTypesData = TestUtilities.GetMetaverseObjectTypeData();
        MockDbSetMetaverseObjectTypes = MetaverseObjectTypesData.BuildMockDbSet();

        // Set up the Synchronisation Rules mock
        SyncRulesData = new List<SyncRule>();
        MockDbSetSyncRules = SyncRulesData.BuildMockDbSet();

        // Set up the Pending Exports mock
        PendingExportsData = new List<PendingExport>();
        MockDbSetPendingExports = PendingExportsData.BuildMockDbSet();

        // Mock entity framework calls
        MockJimDbContext = new Mock<JimDbContext>();
        TestUtilities.SetUpEmptyConnectedSystemGraphMocks(MockJimDbContext);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjectTypes).Returns(MockDbSetConnectedSystemObjectTypes.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystemObjects).Returns(MockDbSetConnectedSystemObjects.Object);
        MockJimDbContext.Setup(m => m.ConnectedSystems).Returns(MockDbSetConnectedSystems.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjects).Returns(MockDbSetMetaverseObjects.Object);
        MockJimDbContext.Setup(m => m.MetaverseObjectTypes).Returns(MockDbSetMetaverseObjectTypes.Object);
        MockJimDbContext.Setup(m => m.SyncRules).Returns(MockDbSetSyncRules.Object);
        MockJimDbContext.Setup(m => m.PendingExports).Returns(MockDbSetPendingExports.Object);

        // Instantiate Jim using the mocked db context
        SyncRepo = TestUtilities.CreateSyncRepository(syncRules: SyncRulesData);
        Jim = new JimApplication(new PostgresDataRepository(MockJimDbContext.Object), syncRepository: SyncRepo);

        // Store references to commonly used objects
        TargetSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Target System");
        TargetUserType = ConnectedSystemObjectTypesData.Single(t => t.Name == "TARGET_USER");
        MvoUserType = MetaverseObjectTypesData.Single(t => t.Name == "User");
        DisplayNameMvAttr = MvoUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.DisplayName);
        DisplayNameCsoAttr = TargetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.DisplayName.ToString());
    }

    #region Helper Methods

    private ConnectedSystemObject CreateTestCso(MetaverseObject? mvo = null)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            Type = TargetUserType,
            TypeId = TargetUserType.Id,
            Status = ConnectedSystemObjectStatus.Normal,
            AttributeValues = new(),
            MetaverseObject = mvo,
            MetaverseObjectId = mvo?.Id
        };

        ConnectedSystemObjectsData.Add(cso);
        return cso;
    }

    private MetaverseObject CreateTestMvo()
    {
        var mvo = new MetaverseObject
        {
            Id = Guid.NewGuid(),
            Type = MvoUserType,
            AttributeValues = new(),
            ConnectedSystemObjects = new List<ConnectedSystemObject>()
        };

        MetaverseObjectsData.Add(mvo);
        return mvo;
    }

    private SyncRule CreateExportRule(bool enforceState = true)
    {
        var mapping = new SyncRuleMapping
        {
            Id = 1000,
            TargetConnectedSystemAttribute = DisplayNameCsoAttr,
            TargetConnectedSystemAttributeId = DisplayNameCsoAttr.Id
        };
        mapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 10000,
            MetaverseAttribute = DisplayNameMvAttr,
            MetaverseAttributeId = DisplayNameMvAttr.Id
        });

        var exportRule = new SyncRule
        {
            Id = 100,
            Name = "Test Export Rule",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            EnforceState = enforceState,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { mapping }
        };

        SyncRulesData.Add(exportRule);
        return exportRule;
    }

    private SyncRule CreateImportRule()
    {
        var mapping = new SyncRuleMapping
        {
            Id = 2000,
            TargetMetaverseAttribute = DisplayNameMvAttr,
            TargetMetaverseAttributeId = DisplayNameMvAttr.Id
        };
        mapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 20000,
            ConnectedSystemAttribute = DisplayNameCsoAttr,
            ConnectedSystemAttributeId = DisplayNameCsoAttr.Id
        });

        var importRule = new SyncRule
        {
            Id = 200,
            Name = "Test Import Rule",
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { mapping }
        };

        SyncRulesData.Add(importRule);
        return importRule;
    }

    #endregion

    #region BuildImportMappingCache Tests

    [Test]
    public void BuildImportMappingCache_WithImportRules_ReturnsCorrectMappings()
    {
        // Arrange
        var importRule = CreateImportRule();

        // Act
        var cache = DriftDetectionService.BuildImportMappingCache(SyncRulesData);

        // Assert
        Assert.That(cache, Is.Not.Null);
        Assert.That(cache.Count, Is.GreaterThan(0));

        var key = (TargetSystem.Id, DisplayNameMvAttr.Id);
        Assert.That(cache.ContainsKey(key), Is.True);
        Assert.That(cache[key].Count, Is.EqualTo(1));
    }

    [Test]
    public void BuildImportMappingCache_WithNoImportRules_ReturnsEmptyCache()
    {
        // Arrange - only add export rules
        CreateExportRule();

        // Act
        var cache = DriftDetectionService.BuildImportMappingCache(SyncRulesData);

        // Assert
        Assert.That(cache, Is.Not.Null);
        Assert.That(cache.Count, Is.EqualTo(0));
    }

    [Test]
    public void BuildImportMappingCache_WithDisabledRules_ExcludesDisabledRules()
    {
        // Arrange
        var importRule = CreateImportRule();
        importRule.Enabled = false;

        // Act
        var cache = DriftDetectionService.BuildImportMappingCache(SyncRulesData);

        // Assert
        Assert.That(cache.Count, Is.EqualTo(0));
    }

    #endregion

    #region HasImportRuleForAttribute Tests

    [Test]
    public void HasImportRuleForAttribute_WhenSystemIsContributor_ReturnsTrue()
    {
        // Arrange
        CreateImportRule();
        var cache = DriftDetectionService.BuildImportMappingCache(SyncRulesData);

        // Act
        var result = Jim.DriftDetection.HasImportRuleForAttribute(
            TargetSystem.Id,
            DisplayNameMvAttr.Id,
            cache);

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public void HasImportRuleForAttribute_WhenSystemIsNotContributor_ReturnsFalse()
    {
        // Arrange - no import rules for this attribute
        CreateExportRule();
        var cache = DriftDetectionService.BuildImportMappingCache(SyncRulesData);

        // Act
        var result = Jim.DriftDetection.HasImportRuleForAttribute(
            TargetSystem.Id,
            DisplayNameMvAttr.Id,
            cache);

        // Assert
        Assert.That(result, Is.False);
    }

    [Test]
    public void HasImportRuleForAttribute_WhenCacheIsNull_ReturnsFalse()
    {
        // Act
        var result = Jim.DriftDetection.HasImportRuleForAttribute(
            TargetSystem.Id,
            DisplayNameMvAttr.Id,
            null);

        // Assert
        Assert.That(result, Is.False);
    }

    #endregion

    #region EvaluateDrift Tests

    [Test]
    public void EvaluateDrift_WhenNoDrift_ReturnsEmptyResult()
    {
        // Arrange
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "John Doe" // Same as MVO - no drift
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert
        Assert.That(result.HasDrift, Is.False);
        Assert.That(result.DriftedAttributes.Count, Is.EqualTo(0));
    }

    [Test]
    public void EvaluateDrift_WhenDriftDetected_ReturnsDriftedAttributes()
    {
        // Arrange
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Different from MVO - drift!
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert
        Assert.That(result.HasDrift, Is.True);
        Assert.That(result.DriftedAttributes.Count, Is.EqualTo(1));
        Assert.That(result.DriftedAttributes[0].ExpectedValue, Is.EqualTo("John Doe"));
        Assert.That(result.DriftedAttributes[0].ActualValue, Is.EqualTo("Jane Doe"));
    }

    /// <summary>
    /// An empty connector-defined value (an Exchange recipient's declared state, #2021) means "let Exchange decide",
    /// never "clear it": the Metaverse Object having no value for it while Exchange chose one is not drift, and no
    /// clearing correction is staged.
    /// </summary>
    [Test]
    public void EvaluateDrift_ConnectorDefinedAttributeTheMetaverseLeavesEmpty_IsNotDrift()
    {
        DisplayNameCsoAttr.IsConnectorDefined = true;
        var mvo = CreateTestMvo();
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "MDB-01"
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [CreateExportRule(enforceState: true)], null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty);
        }
    }

    /// <summary>
    /// Until Exchange acts, the object does not hold the declared value, which reads as drift. A correction restating a
    /// change still awaiting Exchange (#2021) would replace it and send it again on every synchronisation, so it is
    /// dropped, as a correction restating a change awaiting an Initial Password is.
    /// </summary>
    [Test]
    public void DropCorrectionsRestatingHeldChanges_CorrectionRestatingAChangeAwaitingExchange_IsDropped()
    {
        DisplayNameCsoAttr.IsConnectorDefined = true;
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = DisplayNameMvAttr, AttributeId = DisplayNameMvAttr.Id, StringValue = "Mailbox"
        });
        var cso = CreateTestCso(mvo);
        mvo.ConnectedSystemObjects.Add(cso);
        var drift = Jim.DriftDetection.EvaluateDrift(cso, mvo, [CreateExportRule(enforceState: true)], null);
        Assert.That(drift.HasDrift, Is.True, "precondition: the object does not hold the declared value yet");
        var held = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystemObjectId = cso.Id,
            ChangeType = PendingExportChangeType.Update,
            Status = PendingExportStatus.Exported,
            AttributeValueChanges =
            [
                new PendingExportAttributeValueChange
                {
                    Id = Guid.NewGuid(), Attribute = DisplayNameCsoAttr, AttributeId = DisplayNameCsoAttr.Id, StringValue = "Mailbox",
                    ChangeType = PendingExportAttributeChangeType.Update, Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
                    AwaitsExchange = true
                }
            ]
        };

        DriftDetectionService.DropCorrectionsRestatingHeldChanges(drift, held);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drift.CorrectiveExports, Is.Empty);
            Assert.That(drift.HasDrift, Is.False);
        }
    }

    /// <summary>
    /// An eventually consistent Connected System answered the import with the value from before the export, and the
    /// import held the change (#3210). The object now differs from what the Metaverse Object wants, which reads as
    /// drift; a correction restating the change would replace it and send the value a second time, so inside the window
    /// the Connector declares it is dropped. Outside the window, and for a Connector that declares none, it is drift
    /// like any other and is corrected.
    /// </summary>
    [TestCase(2, true, TestName = "DropCorrectionsRestatingHeldChanges_CorrectionRestatingAChangeExportedInsideTheSettlingWindow_IsDropped")]
    [TestCase(11, false, TestName = "DropCorrectionsRestatingHeldChanges_CorrectionRestatingAChangeExportedBeforeTheSettlingWindow_Stands")]
    public void DropCorrectionsRestatingHeldChanges_CorrectionRestatingAChangeAwaitingConfirmation_IsDroppedOnlyInsideTheSettlingWindow(
        int exportedMinutesAgo, bool held)
    {
        var synchronisationStartedAt = new DateTime(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc);
        var (drift, awaited) = DriftRestatingAChangeAwaitingConfirmation(synchronisationStartedAt.AddMinutes(-exportedMinutesAgo));

        DriftDetectionService.DropCorrectionsRestatingHeldChanges(drift, awaited,
            SyncEngine.GetExportSettlingCutoff(TimeSpan.FromMinutes(10), synchronisationStartedAt));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drift.HasDrift, Is.EqualTo(!held));
            Assert.That(drift.CorrectiveExports, held ? Is.Empty : Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void DropCorrectionsRestatingHeldChanges_CorrectionRestatingAChangeAwaitingConfirmationWithNoSettlingWindow_Stands()
    {
        var (drift, awaited) = DriftRestatingAChangeAwaitingConfirmation(DateTime.UtcNow.AddMinutes(-2));

        DriftDetectionService.DropCorrectionsRestatingHeldChanges(drift, awaited, exportSettlingCutoff: null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drift.HasDrift, Is.True, "a Connector that declares no window holds nothing");
            Assert.That(drift.CorrectiveExports, Has.Count.EqualTo(1));
        }
    }

    /// <summary>
    /// An object holding "Old Name" where the Metaverse Object wants "New Name", its drift as detection finds it, and its
    /// Pending Export asserting "New Name": sent at <paramref name="lastExportedAt"/> and awaiting confirmation.
    /// </summary>
    private (DriftDetectionResult Drift, PendingExport Awaited) DriftRestatingAChangeAwaitingConfirmation(DateTime lastExportedAt)
    {
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = DisplayNameMvAttr, AttributeId = DisplayNameMvAttr.Id, StringValue = "New Name"
        });
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.NewGuid(), ConnectedSystemObject = cso, Attribute = DisplayNameCsoAttr, AttributeId = DisplayNameCsoAttr.Id, StringValue = "Old Name"
        });
        mvo.ConnectedSystemObjects.Add(cso);
        var drift = Jim.DriftDetection.EvaluateDrift(cso, mvo, [CreateExportRule(enforceState: true)], null);
        Assert.That(drift.HasDrift, Is.True, "precondition: the object holds the value from before the export");

        var awaited = new PendingExport
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystemObjectId = cso.Id,
            ChangeType = PendingExportChangeType.Update,
            Status = PendingExportStatus.Exported,
            AttributeValueChanges =
            [
                new PendingExportAttributeValueChange
                {
                    Id = Guid.NewGuid(), Attribute = DisplayNameCsoAttr, AttributeId = DisplayNameCsoAttr.Id, StringValue = "New Name",
                    ChangeType = PendingExportAttributeChangeType.Update, Status = PendingExportAttributeChangeStatus.ExportedPendingConfirmation,
                    ExportAttemptCount = 1, LastExportedAt = lastExportedAt
                }
            ]
        };
        return (drift, awaited);
    }

    /// <summary>
    /// A distinguished name the directory reports in the case it stored names the entry JIM asked for (#2195), so
    /// Enforce State must not see a case-only difference on an identifier as drift. Without this, every import stages
    /// a corrective export of the same DN, which the LDAP Connector then skips as unchanged. An ordinary attribute, and
    /// an identifier declared case-exact, still drift on case (#2051).
    /// </summary>
    [TestCase(true, false, false)]
    [TestCase(true, true, true)]
    [TestCase(false, false, true)]
    public void EvaluateDrift_ValueDifferingOnlyInCase_IsDriftUnlessTheAttributeIsAnIdentifierThatIgnoresCase(
        bool secondaryExternalId, bool caseExact, bool expectDrift)
    {
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "CN=Joe Bloggs,DC=panoply,DC=local"
        });

        DisplayNameCsoAttr.IsSecondaryExternalId = secondaryExternalId;
        DisplayNameCsoAttr.CaseExact = caseExact;
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "CN=Joe Bloggs,DC=PANOPLY,DC=LOCAL"
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [CreateExportRule(enforceState: true)], null);

        Assert.That(result.HasDrift, Is.EqualTo(expectDrift));
    }

    /// <summary>
    /// A date the target holds to the microsecond, read back as Kind Local, is the date the Metaverse Object holds
    /// (#2153): Enforce State must not see the precision or Kind PostgreSQL returns it in as drift.
    /// </summary>
    [Test]
    public void EvaluateDrift_DateHeldToTheMicrosecond_IsNotDrift()
    {
        var mvDate = new MetaverseAttribute { Id = 9101, Name = "Start Date", Type = AttributeDataType.DateTime, AttributePlurality = AttributePlurality.SingleValued };
        var csDate = new ConnectedSystemObjectTypeAttribute { Id = 9102, Name = "startDate", Type = AttributeDataType.DateTime, AttributePlurality = AttributePlurality.SingleValued, ConnectedSystemObjectType = TargetUserType, Selected = true };
        TargetUserType.Attributes.Add(csDate);
        var sourceDate = new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc).AddTicks(1234567);

        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue { Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = mvDate, AttributeId = mvDate.Id, DateTimeValue = sourceDate });
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = cso, Attribute = csDate, AttributeId = csDate.Id, DateTimeValue = new DateTime(sourceDate.Ticks - 7, DateTimeKind.Utc).ToLocalTime() });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        var mapping = exportRule.AttributeFlowRules.Single();
        mapping.TargetConnectedSystemAttribute = csDate;
        mapping.TargetConnectedSystemAttributeId = csDate.Id;
        mapping.Sources.Single().MetaverseAttribute = mvDate;
        mapping.Sources.Single().MetaverseAttributeId = mvDate.Id;

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null);

        Assert.That(result.HasDrift, Is.False);
    }

    /// <summary>
    /// A target that holds dates to the second cannot hold the Metaverse Object's fraction of a second (#2153, D2), so
    /// the date it holds in that second is not drift; a date in another second is, and its correction is sent floored.
    /// </summary>
    [TestCase(0, false)]
    [TestCase(1, true)]
    public void EvaluateDrift_DateAtTheTargetsResolution_IsDriftOnlyWhenTheSecondDiffers(int heldSecondsLater, bool expectDrift)
    {
        var mvDate = new MetaverseAttribute { Id = 9111, Name = "Review Dates", Type = AttributeDataType.DateTime, AttributePlurality = AttributePlurality.MultiValued };
        var csDate = new ConnectedSystemObjectTypeAttribute
        {
            Id = 9112, Name = "reviewDates", Type = AttributeDataType.DateTime, AttributePlurality = AttributePlurality.MultiValued,
            ConnectedSystemObjectType = TargetUserType, Selected = true, DateTimeResolution = DateTimeResolution.Second
        };
        TargetUserType.Attributes.Add(csDate);
        var second = new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);

        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue { Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = mvDate, AttributeId = mvDate.Id, DateTimeValue = second.AddMilliseconds(100) });
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue { Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = mvDate, AttributeId = mvDate.Id, DateTimeValue = second.AddMilliseconds(700) });
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = cso, Attribute = csDate, AttributeId = csDate.Id, DateTimeValue = second.AddSeconds(heldSecondsLater) });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        var mapping = exportRule.AttributeFlowRules.Single();
        mapping.TargetConnectedSystemAttribute = csDate;
        mapping.TargetConnectedSystemAttributeId = csDate.Id;
        mapping.Sources.Single().MetaverseAttribute = mvDate;
        mapping.Sources.Single().MetaverseAttributeId = mvDate.Id;

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null);

        Assert.That(result.HasDrift, Is.EqualTo(expectDrift));
        if (expectDrift)
        {
            var added = result.CorrectiveExports.SelectMany(pe => pe.AttributeValueChanges)
                .Single(c => c.ChangeType == PendingExportAttributeChangeType.Add);
            Assert.That(added.DateTimeValue, Is.EqualTo(second), "The correction is sent at the target's resolution.");
        }
    }

    /// <summary>
    /// The Enforce State half of #492's delta convergence: a corrective export whose drifted attribute is a
    /// merged auxiliary class's contribution must add the class in the same export, exactly as ordinary export
    /// staging does. Enforce State is on by default, so this drift path is the one that staged Scenario 019's
    /// join-time exports live, and without the class add the directory refused every one of them with an
    /// objectClassViolation.
    /// </summary>
    [Test]
    public void EvaluateDrift_DriftedAttributeContributedByAMergedClass_CorrectionAddsTheClass()
    {
        // Arrange - the Connected System composes class membership, the drifted attribute belongs to a merged
        // auxiliary class, and the object carries only its structural class.
        var objectClassAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 7950, Name = "objectClass", Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.MultiValued, ClassName = TargetUserType.Name
        };
        TargetUserType.Attributes.Add(objectClassAttr);
        TargetUserType.Tags.Add(new ConnectedSystemObjectTypeTag { Key = ObjectTypeTags.Keys.ClassMembershipAttribute, Value = "objectClass" });
        var badgeHolder = new ConnectedSystemObjectType { Id = 7951, Name = "badgeHolder", ConnectedSystemId = TargetSystem.Id };
        TargetUserType.Extensions.Add(new ConnectedSystemObjectTypeExtension
        {
            BaseObjectTypeId = TargetUserType.Id,
            ExtensionObjectTypeId = badgeHolder.Id,
            ExtensionObjectType = badgeHolder
        });
        DisplayNameCsoAttr.ClassName = "badgeHolder";

        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = objectClassAttr,
            AttributeId = objectClassAttr.Id,
            StringValue = TargetUserType.Name
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, new List<SyncRule> { exportRule }, null);

        // Assert - the corrective export carries the value AND the class it obliges
        Assert.That(result.CorrectiveExports, Has.Count.EqualTo(1));
        var classChanges = result.CorrectiveExports[0].AttributeValueChanges
            .Where(avc => avc.AttributeId == objectClassAttr.Id)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(classChanges.Select(avc => avc.StringValue), Is.EqualTo(new[] { "badgeHolder" }),
                "the correction first flowing a merged class's attribute must add that class, and only that class");
            Assert.That(classChanges.Single().ChangeType, Is.EqualTo(PendingExportAttributeChangeType.Add),
                "class membership is multi-valued, and the object's existing classes must not be restated");
        }
    }

    /// <summary>
    /// Export evaluation merges into a correction's Pending Export by a key that reads each change's attribute to tell a
    /// multi-valued attribute (keyed by value) from a single-valued one. A correction's changes without their attribute were
    /// keyed as single-valued, so the class add export evaluation staged for the same value did not meet the correction's,
    /// and the export carried the class twice; the directory refused it (Scenario 019, "objectClass: value #0 provided more
    /// than once").
    /// </summary>
    [Test]
    public void EvaluateDrift_DriftedAttributeContributedByAMergedClass_ExportEvaluationsClassAddMergesIntoTheCorrectionsOne()
    {
        // Arrange - as above: the drifted attribute belongs to a merged auxiliary class the object does not carry yet.
        var objectClassAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 7960, Name = "objectClass", Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.MultiValued, ClassName = TargetUserType.Name
        };
        TargetUserType.Attributes.Add(objectClassAttr);
        TargetUserType.Tags.Add(new ConnectedSystemObjectTypeTag { Key = ObjectTypeTags.Keys.ClassMembershipAttribute, Value = "objectClass" });
        var badgeHolder = new ConnectedSystemObjectType { Id = 7961, Name = "badgeHolder", ConnectedSystemId = TargetSystem.Id };
        TargetUserType.Extensions.Add(new ConnectedSystemObjectTypeExtension
        {
            BaseObjectTypeId = TargetUserType.Id,
            ExtensionObjectTypeId = badgeHolder.Id,
            ExtensionObjectType = badgeHolder
        });
        DisplayNameCsoAttr.ClassName = "badgeHolder";

        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = DisplayNameMvAttr, AttributeId = DisplayNameMvAttr.Id, StringValue = "John Doe"
        });
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso, Attribute = objectClassAttr, AttributeId = objectClassAttr.Id, StringValue = TargetUserType.Name
        });
        mvo.ConnectedSystemObjects.Add(cso);
        var exportRule = CreateExportRule(enforceState: true);
        var correction = Jim.DriftDetection.EvaluateDrift(cso, mvo, new List<SyncRule> { exportRule }, null).CorrectiveExports.Single();

        // Act - export evaluation's own staging for the same rule: the value, and the class add it obliges, each with its attribute.
        new SyncEngine().MergeAttributeChangesIntoPendingExport(correction,
        [
            new PendingExportAttributeValueChange
            {
                Id = Guid.NewGuid(), Attribute = DisplayNameCsoAttr, AttributeId = DisplayNameCsoAttr.Id, StringValue = "John Doe",
                ChangeType = PendingExportAttributeChangeType.Update, SyncRuleId = exportRule.Id
            },
            new PendingExportAttributeValueChange
            {
                Id = Guid.NewGuid(), Attribute = objectClassAttr, AttributeId = objectClassAttr.Id, StringValue = "badgeHolder",
                ChangeType = PendingExportAttributeChangeType.Add, SyncRuleId = exportRule.Id
            }
        ]);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(correction.AttributeValueChanges.Where(c => c.AttributeId == objectClassAttr.Id).Select(c => c.StringValue),
                Is.EqualTo(new[] { "badgeHolder" }), "the class is added once");
            Assert.That(correction.AttributeValueChanges.Count(c => c.AttributeId == DisplayNameCsoAttr.Id), Is.EqualTo(1),
                "and the value is sent once");
        }
    }

    /// <summary>
    /// An Initial Export Only mapping (#223) leaves its target attribute unmanaged once the Connected
    /// System Object is past provisioning, so a diverged value must not be flagged as drift.
    /// </summary>
    [Test]
    public void EvaluateDrift_InitialExportOnlyMapping_DivergedValueIsNotDrift()
    {
        // Arrange
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Diverged from the MVO, but the attribute is unmanaged
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        exportRule.AttributeFlowRules[0].InitialExportOnly = true;

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert
        Assert.That(result.HasDrift, Is.False,
            "A diverged value on an Initial Export Only attribute must not be treated as drift");
        Assert.That(result.DriftedAttributes, Is.Empty);
    }

    [Test]
    public void EvaluateDrift_DisabledMapping_DivergedValueIsNotDrift()
    {
        // A disabled mapping (#1485) does not run at all, so a diverged value on its target attribute is not
        // drift: re-asserting it would be exactly the flow the administrator switched off.
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Diverged from the MVO, but the mapping is disabled
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        exportRule.AttributeFlowRules[0].Enabled = false;

        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False,
                "A diverged value on a disabled mapping's target attribute must not be treated as drift");
            Assert.That(result.DriftedAttributes, Is.Empty);
        }
    }

    /// <summary>
    /// Drift Correction stages Update exports, so it must not re-assert a Writable On Create attribute:
    /// rewriting the Connected System's identifier for the object is exactly the corruption that
    /// writability state exists to prevent.
    /// </summary>
    [Test]
    public void EvaluateDrift_WritableOnCreateAttribute_DivergedValueIsNotDrift()
    {
        // Arrange
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Diverged from the MVO, but the value may only be set on creation
        });
        mvo.ConnectedSystemObjects.Add(cso);

        DisplayNameCsoAttr.Writability = AttributeWritability.WritableOnCreate;
        var exportRule = CreateExportRule(enforceState: true);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert
        Assert.That(result.HasDrift, Is.False,
            "A diverged value on a Writable On Create attribute must not be treated as drift; correcting it would rewrite the identifier");
        Assert.That(result.DriftedAttributes, Is.Empty);
    }

    /// <summary>
    /// Sibling mappings on the same rule stay drift-corrected when only one mapping is Initial Export
    /// Only: the carve-out is per mapping, not per rule.
    /// </summary>
    [Test]
    public void EvaluateDrift_MixedMappings_OnlyManagedAttributeIsFlagged()
    {
        // Arrange
        var emailMvAttr = MvoUserType.Attributes.Single(a => a.Id == (int)MockMetaverseAttributeName.Email);
        var mailCsoAttr = TargetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.Mail.ToString());

        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = emailMvAttr,
            AttributeId = emailMvAttr.Id,
            StringValue = "john.doe@example.com"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Diverged, but unmanaged (Initial Export Only)
        });
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = mailCsoAttr,
            AttributeId = mailCsoAttr.Id,
            StringValue = "impostor@example.com" // Diverged and managed - genuine drift
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        exportRule.AttributeFlowRules[0].InitialExportOnly = true;

        var mailMapping = new SyncRuleMapping
        {
            Id = 1001,
            TargetConnectedSystemAttribute = mailCsoAttr,
            TargetConnectedSystemAttributeId = mailCsoAttr.Id
        };
        mailMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 10001,
            MetaverseAttribute = emailMvAttr,
            MetaverseAttributeId = emailMvAttr.Id
        });
        exportRule.AttributeFlowRules.Add(mailMapping);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert
        Assert.That(result.HasDrift, Is.True,
            "Drift on the managed sibling mapping must still be detected");
        Assert.That(result.DriftedAttributes, Has.Count.EqualTo(1),
            "Only the managed mapping must be flagged; the Initial Export Only mapping is unmanaged");
        Assert.That(result.DriftedAttributes[0].ExpectedValue, Is.EqualTo("john.doe@example.com"));
        Assert.That(result.DriftedAttributes[0].ActualValue, Is.EqualTo("impostor@example.com"));
    }

    [Test]
    public void EvaluateDrift_WhenEnforceStateFalse_SkipsRule()
    {
        // Arrange
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Different - but EnforceState = false
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: false);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert - no drift because EnforceState is false
        Assert.That(result.HasDrift, Is.False);
    }

    [Test]
    public void EvaluateDrift_WhenSystemIsContributor_DoesNotFlagAsDrift()
    {
        // Arrange
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Different - but system is a contributor
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        var importRule = CreateImportRule(); // System is also a contributor

        // Build cache with import rule
        var importMappingCache = DriftDetectionService.BuildImportMappingCache(SyncRulesData);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            importMappingCache);

        // Assert - no drift because system is a legitimate contributor
        Assert.That(result.HasDrift, Is.False);
    }

    [Test]
    public void EvaluateDrift_MultiContributor_LosingSystemDivergence_IsFlaggedAsDrift()
    {
        // Two systems import DisplayName: a higher-priority source (winner, system 99) and the target system (loser).
        // The MVO value was contributed by the winner. The target system has an import rule, but it LOST resolution,
        // so its diverged local value is not a legitimate contribution; it must be flagged as drift (#91).
        const int winningSystemId = 99;

        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe",
            ContributedBySystemId = winningSystemId // the winner contributed the MVO value
        });

        var cso = CreateTestCso(mvo); // belongs to TargetSystem (the loser)
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // diverged locally
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        var importRule = CreateImportRule(); // TargetSystem's import rule (the loser)

        var priorityContext = BuildTwoContributorContext(targetRule: importRule, targetPriority: 2, winningSystemId: winningSystemId, winningPriority: 1);
        Assert.That(priorityContext.GetContributorCount(MvoUserType.Id, DisplayNameMvAttr.Id), Is.EqualTo(2), "precondition: two contributors");

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso, mvo, new List<SyncRule> { exportRule },
            DriftDetectionService.BuildImportMappingCache(SyncRulesData), priorityContext);

        // Assert: the target lost resolution, so its diverged local value is drift to be corrected by EnforceState.
        Assert.That(result.HasDrift, Is.True, "a losing contributor's diverged local value must be flagged as drift");
    }

    [Test]
    public void EvaluateDrift_MultiContributor_WinningSystemDivergence_IsNotDrift()
    {
        // Same two-contributor topology, but this time the TARGET system won resolution (its provenance is on the MVO
        // value). A subsequent local divergence is the authoritative source updating its own value, not drift, so it
        // must still be exempt even though the attribute is multi-contributor.
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe",
            ContributedBySystemId = TargetSystem.Id // the target system won
        });

        var cso = CreateTestCso(mvo); // TargetSystem (the winner)
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe"
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        var importRule = CreateImportRule();

        var priorityContext = BuildTwoContributorContext(targetRule: importRule, targetPriority: 1, winningSystemId: 99, winningPriority: 2);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso, mvo, new List<SyncRule> { exportRule },
            DriftDetectionService.BuildImportMappingCache(SyncRulesData), priorityContext);

        // Assert: the target won resolution, so it remains a legitimate contributor and is exempt from drift.
        Assert.That(result.HasDrift, Is.False, "the winning contributor's own value must not be flagged as drift");
    }

    /// <summary>
    /// Builds an <see cref="AttributePriorityContext"/> with two contributors to DisplayName: the target system's
    /// import rule (at <paramref name="targetPriority"/>) and a second import rule on <paramref name="winningSystemId"/>
    /// (at <paramref name="winningPriority"/>), so the drift contributor check can be exercised as priority-aware.
    /// </summary>
    #region Contributor must read the diverged attribute (#1864)

    // A system with the winning import flow for a Metaverse attribute is a legitimate source for a divergence on the
    // Connected System attribute that attribute is exported to only if that import flow READS the diverged attribute:
    // only then does the out-of-band edit flow in. When it reads a different attribute (or only Metaverse attributes),
    // the edit reaches the Connected System Object and nowhere else, so skipping it as "legitimate" leaves the two
    // sides disagreeing permanently. Such a divergence is drift, and must be corrected.

    private ConnectedSystemObjectTypeAttribute JobTitleCsoAttr =>
        TargetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.JobTitle.ToString());

    private SyncRule CreateImportRuleWithSource(SyncRuleMappingSource source)
    {
        var importRule = CreateImportRule();
        var mapping = importRule.AttributeFlowRules.Single();
        mapping.Sources.Clear();
        mapping.Sources.Add(source);
        return importRule;
    }

    private (MetaverseObject Mvo, ConnectedSystemObject Cso) CreateDivergedDisplayName()
    {
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe",
            ContributedBySystemId = TargetSystem.Id
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Edited Out Of Band"
        });
        mvo.ConnectedSystemObjects.Add(cso);
        return (mvo, cso);
    }

    private DriftDetectionResult EvaluateDivergedDisplayName(SyncRule exportRule)
    {
        var (mvo, cso) = CreateDivergedDisplayName();
        return Jim.DriftDetection.EvaluateDrift(
            cso, mvo, new List<SyncRule> { exportRule },
            DriftDetectionService.BuildImportMappingCache(SyncRulesData));
    }

    [Test]
    public void EvaluateDrift_ContributorImportsADifferentAttribute_DivergenceIsDrift()
    {
        // Display Name is imported from JobTitle, but exported to DisplayName: an edit to DisplayName never flows in.
        CreateImportRuleWithSource(new SyncRuleMappingSource
        {
            Id = 20001,
            ConnectedSystemAttribute = JobTitleCsoAttr,
            ConnectedSystemAttributeId = JobTitleCsoAttr.Id
        });

        var result = EvaluateDivergedDisplayName(CreateExportRule());

        Assert.That(result.HasDrift, Is.True,
            "the system's import flow does not read DisplayName, so an out-of-band DisplayName edit is drift");
    }

    [Test]
    public void EvaluateDrift_ContributorExpressionDoesNotReadTheDivergedAttribute_DivergenceIsDrift()
    {
        CreateImportRuleWithSource(new SyncRuleMappingSource
        {
            Id = 20002,
            Expression = "cs[\"JobTitle\"] + \" (imported)\""
        });

        var result = EvaluateDivergedDisplayName(CreateExportRule());

        Assert.That(result.HasDrift, Is.True,
            "the import expression reads JobTitle only, so an out-of-band DisplayName edit is drift");
    }

    [Test]
    public void EvaluateDrift_ContributorExpressionReadsOnlyTheMetaverse_DivergenceIsDrift()
    {
        // A Metaverse-Derived Attribute Flow (#1750) hosted on the target's own rule reads nothing from the system.
        CreateImportRuleWithSource(new SyncRuleMappingSource
        {
            Id = 20003,
            Expression = "mv[\"Email\"]"
        });

        var result = EvaluateDivergedDisplayName(CreateExportRule());

        Assert.That(result.HasDrift, Is.True,
            "an import flow reading only Metaverse attributes cannot carry the system's edit inwards");
    }

    [Test]
    public void EvaluateDrift_ContributorExpressionReadsTheDivergedAttribute_DivergenceIsNotDrift()
    {
        CreateImportRuleWithSource(new SyncRuleMappingSource
        {
            Id = 20004,
            Expression = "cs[\"displayname\"] + \"\""
        });

        var result = EvaluateDivergedDisplayName(CreateExportRule());

        Assert.That(result.HasDrift, Is.False,
            "the import expression reads DisplayName (names match case-insensitively), so the edit flows in and is legitimate");
    }

    [Test]
    public void EvaluateDrift_ExportExpressionSource_ContributorDoesNotReadTheDivergedAttribute_DivergenceIsDrift()
    {
        CreateImportRuleWithSource(new SyncRuleMappingSource
        {
            Id = 20005,
            ConnectedSystemAttribute = JobTitleCsoAttr,
            ConnectedSystemAttributeId = JobTitleCsoAttr.Id
        });
        var exportRule = CreateExportRule();
        var exportSource = exportRule.AttributeFlowRules.Single().Sources.Single();
        exportSource.MetaverseAttribute = null;
        exportSource.MetaverseAttributeId = null;
        exportSource.Expression = $"mv[\"{Constants.BuiltInAttributes.DisplayName}\"]";

        var result = EvaluateDivergedDisplayName(exportRule);

        Assert.That(result.HasDrift, Is.True,
            "the export expression reads Display Name, whose import flow reads JobTitle, not DisplayName");
    }

    [Test]
    public void EvaluateDrift_ExportExpressionFails_ThrowsTheExpressionErrorForTheObjectRatherThanClearingTheTarget()
    {
        // A failing expression gives no expected value at all; reading it as "expected empty" cleared the target
        // (#2179, N5), and only logging it left the failure unreported (#2180). It is raised exactly as export staging
        // raises it, for the worker to record against the object, and nothing is staged.
        var exportRule = CreateExportRule();
        var exportSource = exportRule.AttributeFlowRules.Single().Sources.Single();
        exportSource.MetaverseAttribute = null;
        exportSource.MetaverseAttributeId = null;
        exportSource.Expression = "ToFileTime(42)";

        var exception = Assert.Throws<SyncExpressionEvaluationException>(() => EvaluateDivergedDisplayName(exportRule));

        Assert.That(exception!.TargetAttributeName, Is.EqualTo(DisplayNameCsoAttr.Name));
    }

    [Test]
    public void EvaluateDrift_ExportExpressionSource_ContributorReadsTheDivergedAttribute_DivergenceIsNotDrift()
    {
        CreateImportRule(); // DisplayName -> Display Name
        var exportRule = CreateExportRule();
        var exportSource = exportRule.AttributeFlowRules.Single().Sources.Single();
        exportSource.MetaverseAttribute = null;
        exportSource.MetaverseAttributeId = null;
        exportSource.Expression = $"mv[\"{Constants.BuiltInAttributes.DisplayName}\"]";

        var result = EvaluateDivergedDisplayName(exportRule);

        Assert.That(result.HasDrift, Is.False);
    }

    [Test]
    public void EvaluateDrift_ExportExpressionNamesAttributeInDifferentCase_ContributorIsStillRecognised()
    {
        // Attribute names in expressions ignore case (#2051): mv["display name"] names Display Name, whose import flow
        // reads DisplayName from this system, so the system's own value is legitimate rather than drift to correct.
        CreateImportRule(); // DisplayName -> Display Name
        var exportRule = CreateExportRule();
        var exportSource = exportRule.AttributeFlowRules.Single().Sources.Single();
        exportSource.MetaverseAttribute = null;
        exportSource.MetaverseAttributeId = null;
        exportSource.Expression = $"mv[\"{Constants.BuiltInAttributes.DisplayName.ToLowerInvariant()}\"]";

        var result = EvaluateDivergedDisplayName(exportRule);

        Assert.That(result.HasDrift, Is.False,
            "the contributor check must match the expression's attribute name ignoring case, as the expression itself does");
    }

    #endregion

    private AttributePriorityContext BuildTwoContributorContext(SyncRule targetRule, int targetPriority, int winningSystemId, int winningPriority)
    {
        var targetMapping = targetRule.AttributeFlowRules.Single();
        targetMapping.SyncRuleId = targetRule.Id;
        targetMapping.Priority = targetPriority;

        var winningRule = new SyncRule
        {
            Id = 300,
            Name = "Winning Import Rule",
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            ConnectedSystemId = winningSystemId,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            MetaverseObjectTypeId = MvoUserType.Id,
            AttributeFlowRules = new List<SyncRuleMapping>
            {
                new()
                {
                    Id = 3000,
                    SyncRuleId = 300,
                    Priority = winningPriority,
                    TargetMetaverseAttribute = DisplayNameMvAttr,
                    TargetMetaverseAttributeId = DisplayNameMvAttr.Id
                }
            }
        };

        return new AttributePriorityContext(new List<SyncRule> { targetRule, winningRule });
    }

    [Test]
    public void EvaluateDrift_WhenCsoNotJoined_ReturnsEmptyResult()
    {
        // Arrange
        var cso = CreateTestCso(null); // Not joined to any MVO

        var exportRule = CreateExportRule(enforceState: true);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            null,
            new List<SyncRule> { exportRule },
            null);

        // Assert
        Assert.That(result.HasDrift, Is.False);
    }

    [Test]
    public void EvaluateDrift_WhenNoApplicableExportRules_ReturnsEmptyResult()
    {
        // Arrange
        var mvo = CreateTestMvo();
        var cso = CreateTestCso(mvo);
        mvo.ConnectedSystemObjects.Add(cso);

        // Export rule for a different Connected System
        var exportRule = CreateExportRule(enforceState: true);
        exportRule.ConnectedSystemId = 999; // Different system

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert
        Assert.That(result.HasDrift, Is.False);
    }

    /// <summary>
    /// Tests that when MVO.Type is null (navigation property not loaded), drift detection
    /// logs a warning and returns an empty result rather than silently failing to find rules.
    /// This test validates the defensive check added in Phase 4 of the fix.
    /// </summary>
    [Test]
    public void EvaluateDrift_WhenMvoTypeIsNull_ReturnsEmptyResult()
    {
        // Arrange
        var mvo = CreateTestMvo();
        mvo.Type = null!; // Simulate navigation property not loaded (as happens in delta sync bug)

        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Different from MVO - would be drift if Type was loaded
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert - Should return empty result (not detect drift) when MVO.Type is null
        // This is defensive behaviour - better to not detect drift than to crash or behave unexpectedly
        Assert.That(result.HasDrift, Is.False, "When MVO.Type is null, drift detection should return empty result");
        Assert.That(result.DriftedAttributes.Count, Is.EqualTo(0));
    }

    /// <summary>
    /// Tests that when MVO.Type is properly loaded, the export rule filtering correctly
    /// matches rules by MetaverseObjectTypeId. This validates the fix works when the
    /// repository correctly loads the navigation property.
    /// </summary>
    [Test]
    public void EvaluateDrift_WhenMvoTypeIsLoaded_FindsApplicableExportRules()
    {
        // Arrange
        var mvo = CreateTestMvo();
        // Ensure MVO.Type is loaded (as it should be after the fix)
        Assert.That(mvo.Type, Is.Not.Null, "Test setup: MVO.Type should be set");
        Assert.That(mvo.Type.Id, Is.EqualTo(MvoUserType.Id), "Test setup: MVO.Type.Id should match");

        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Different from MVO - drift!
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        // Ensure export rule MetaverseObjectTypeId matches MVO.Type.Id
        Assert.That(exportRule.MetaverseObjectTypeId, Is.EqualTo(mvo.Type.Id),
            "Test setup: Export rule should target the same MVO type");

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert - Should find the applicable export rule and detect drift
        Assert.That(result.HasDrift, Is.True, "Drift detection should find applicable export rules when MVO.Type is loaded");
        Assert.That(result.DriftedAttributes.Count, Is.EqualTo(1));
        Assert.That(result.DriftedAttributes[0].ExpectedValue, Is.EqualTo("John Doe"));
        Assert.That(result.DriftedAttributes[0].ActualValue, Is.EqualTo("Jane Doe"));
    }

    /// <summary>
    /// Tests that when MVO.Type.Id doesn't match the export rule's MetaverseObjectTypeId,
    /// the rule is correctly filtered out and no drift is detected.
    /// This validates the export rule filtering logic.
    /// </summary>
    [Test]
    public void EvaluateDrift_WhenMvoTypeIdDoesNotMatch_DoesNotFindRules()
    {
        // Arrange
        var mvo = CreateTestMvo();
        Assert.That(mvo.Type, Is.Not.Null, "Test setup: MVO.Type should be set");

        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = DisplayNameMvAttr,
            AttributeId = DisplayNameMvAttr.Id,
            StringValue = "John Doe"
        });

        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = DisplayNameCsoAttr,
            AttributeId = DisplayNameCsoAttr.Id,
            StringValue = "Jane Doe" // Different - but rule won't match
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var exportRule = CreateExportRule(enforceState: true);
        // Set export rule to target a DIFFERENT MVO type
        exportRule.MetaverseObjectTypeId = 999;

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            cso,
            mvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert - Should not find any applicable rules
        Assert.That(result.HasDrift, Is.False, "Export rule with different MVO type ID should not match");
        Assert.That(result.DriftedAttributes.Count, Is.EqualTo(0));
    }

    #endregion

    #region Cross-System Drift Detection Tests

    /// <summary>
    /// Reproduces the Scenario 008 bug: when a Source system imports group members to
    /// the MVO (member → Static Members) and a Target system exports them (Static Members → member),
    /// drift detection on the Target CSO should NOT treat the Target as a non-contributor
    /// and should NOT create spurious corrective exports.
    ///
    /// The bug: during Target confirming sync, drift detection compares the MVO's Static Members
    /// against the Target CSO's member references. If any Target CSO member references have
    /// null MetaverseObjectId (unresolved during confirming import), the actual set is smaller
    /// than the expected set, causing false drift detection and member removal.
    ///
    /// Root cause: the isContributor check only considers import rules. Since the Target system
    /// has no import rules for Static Members (only the Source does), drift detection proceeds
    /// even though the attribute is managed by JIM's own export pipeline.
    /// </summary>
    [Test]
    public void EvaluateDrift_CrossSystem_TargetExportsSourceImportedAttribute_ShouldNotDetectDriftWhenCsoMembersMatchMvoAsync()
    {
        // Arrange: Two-system topology (Source imports, Target exports)
        var sourceSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Source System");

        // Create multi-valued reference attributes for group membership
        var staticMembersMvAttr = new MetaverseAttribute
        {
            Id = 7000,
            Name = "Static Members",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.Add(staticMembersMvAttr);

        var targetMemberCsoAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 7001,
            Name = "member",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued,
            ConnectedSystemObjectType = TargetUserType
        };
        TargetUserType.Attributes.Add(targetMemberCsoAttr);

        // Create Source import rule: member → Static Members
        // (this is how members flow FROM Source TO Metaverse)
        var sourceImportMapping = new SyncRuleMapping
        {
            Id = 7100,
            TargetMetaverseAttribute = staticMembersMvAttr,
            TargetMetaverseAttributeId = staticMembersMvAttr.Id
        };
        sourceImportMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 71000,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData
                .Single(t => t.Name == "SOURCE_GROUP").Attributes
                .Single(a => a.Name == "MEMBER"),
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MEMBER
        });

        var sourceImportRule = new SyncRule
        {
            Id = 710,
            Name = "Source Group Import",
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            ConnectedSystemId = sourceSystem.Id,
            ConnectedSystem = sourceSystem,
            ConnectedSystemObjectTypeId = 2, // SOURCE_GROUP
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { sourceImportMapping }
        };
        SyncRulesData.Add(sourceImportRule);

        // Create Target export rule: Static Members → member
        // (this is how members flow FROM Metaverse TO Target)
        var targetExportMapping = new SyncRuleMapping
        {
            Id = 7200,
            TargetConnectedSystemAttribute = targetMemberCsoAttr,
            TargetConnectedSystemAttributeId = targetMemberCsoAttr.Id
        };
        targetExportMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 72000,
            MetaverseAttribute = staticMembersMvAttr,
            MetaverseAttributeId = staticMembersMvAttr.Id
        });

        var targetExportRule = new SyncRule
        {
            Id = 720,
            Name = "Target Group Export",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            EnforceState = true,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { targetExportMapping }
        };
        SyncRulesData.Add(targetExportRule);

        // Create 5 member MVOs and their Target CSOs
        var memberMvos = Enumerable.Range(0, 5).Select(_ => CreateTestMvo()).ToList();
        var memberCsos = memberMvos.Select(mvo =>
        {
            var cso = CreateTestCso(mvo);
            mvo.ConnectedSystemObjects.Add(cso);
            return cso;
        }).ToList();

        // Create group MVO with all 5 members in Static Members
        var groupMvo = CreateTestMvo();
        foreach (var memberMvo in memberMvos)
        {
            groupMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                MetaverseObject = groupMvo,
                Attribute = staticMembersMvAttr,
                AttributeId = staticMembersMvAttr.Id,
                ReferenceValue = memberMvo
            });
        }

        // Create group CSO with all 5 member references (all properly resolved)
        var groupCso = CreateTestCso(groupMvo);
        foreach (var memberCso in memberCsos)
        {
            groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                ConnectedSystemObject = groupCso,
                Attribute = targetMemberCsoAttr,
                AttributeId = targetMemberCsoAttr.Id,
                ReferenceValue = memberCso
            });
        }
        groupMvo.ConnectedSystemObjects.Add(groupCso);

        // Build import mapping cache from ALL Synchronisation Rules (includes Source import rule)
        var importMappingCache = DriftDetectionService.BuildImportMappingCache(SyncRulesData);

        // Verify cache has Source system's import mapping for Static Members
        Assert.That(importMappingCache.ContainsKey((sourceSystem.Id, staticMembersMvAttr.Id)), Is.True,
            "Source system should have import mapping for Static Members");
        // Verify Target system does NOT have import mapping for Static Members
        Assert.That(importMappingCache.ContainsKey((TargetSystem.Id, staticMembersMvAttr.Id)), Is.False,
            "Target system should NOT have import mapping for Static Members");

        // Act: Run drift detection on the Target group CSO
        var result = Jim.DriftDetection.EvaluateDrift(
            groupCso,
            groupMvo,
            new List<SyncRule> { targetExportRule },
            importMappingCache);

        // Assert: No drift should be detected because all member references match
        Assert.That(result.HasDrift, Is.False,
            "No drift should be detected when Target CSO members exactly match MVO Static Members. " +
            "The Target system exports this attribute (it doesn't import it), so drift detection " +
            "should either skip it or find no differences.");
    }

    /// <summary>
    /// Regression test for dotnet/efcore#33826: verifies that after the repository-level
    /// reference repair, drift detection does not create spurious REMOVE exports when all
    /// CSO member references have MetaverseObjectId properly populated.
    /// Previously this was a bug reproducer where 2 of 5 CSOs had null MetaverseObjectId,
    /// causing drift detection to see an incomplete "actual" set.
    /// </summary>
    [Test]
    public void EvaluateDrift_CrossSystem_RepairedTargetCsoReferences_NoDriftWhenAllResolvedAsync()
    {
        // Arrange: Same two-system topology
        var sourceSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Source System");

        var staticMembersMvAttr = new MetaverseAttribute
        {
            Id = 8000,
            Name = "Static Members",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.RemoveAll(a => a.Name == "Static Members");
        MvoUserType.Attributes.Add(staticMembersMvAttr);

        var targetMemberCsoAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 8001,
            Name = "member",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued,
            ConnectedSystemObjectType = TargetUserType
        };
        TargetUserType.Attributes.RemoveAll(a => a.Name == "member");
        TargetUserType.Attributes.Add(targetMemberCsoAttr);

        // Source import rule
        var sourceImportMapping = new SyncRuleMapping
        {
            Id = 8100,
            TargetMetaverseAttribute = staticMembersMvAttr,
            TargetMetaverseAttributeId = staticMembersMvAttr.Id
        };
        sourceImportMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 81000,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData
                .Single(t => t.Name == "SOURCE_GROUP").Attributes
                .Single(a => a.Name == "MEMBER"),
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MEMBER
        });

        var sourceImportRule = new SyncRule
        {
            Id = 810,
            Name = "Source Group Import",
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            ConnectedSystemId = sourceSystem.Id,
            ConnectedSystem = sourceSystem,
            ConnectedSystemObjectTypeId = 2,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { sourceImportMapping }
        };
        SyncRulesData.Add(sourceImportRule);

        // Target export rule
        var targetExportMapping = new SyncRuleMapping
        {
            Id = 8200,
            TargetConnectedSystemAttribute = targetMemberCsoAttr,
            TargetConnectedSystemAttributeId = targetMemberCsoAttr.Id
        };
        targetExportMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 82000,
            MetaverseAttribute = staticMembersMvAttr,
            MetaverseAttributeId = staticMembersMvAttr.Id
        });

        var targetExportRule = new SyncRule
        {
            Id = 820,
            Name = "Target Group Export",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            EnforceState = true,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { targetExportMapping }
        };
        SyncRulesData.Add(targetExportRule);

        // Create 5 member MVOs
        var memberMvos = Enumerable.Range(0, 5).Select(_ => CreateTestMvo()).ToList();

        // Create Target user CSOs: all 5 properly joined with MetaverseObjectId populated
        var memberCsos = new List<ConnectedSystemObject>();
        for (var i = 0; i < 5; i++)
        {
            var cso = CreateTestCso(memberMvos[i]);
            memberMvos[i].ConnectedSystemObjects.Add(cso);
            memberCsos.Add(cso);
        }

        // Create group MVO with all 5 members
        var groupMvo = CreateTestMvo();
        foreach (var memberMvo in memberMvos)
        {
            groupMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                MetaverseObject = groupMvo,
                Attribute = staticMembersMvAttr,
                AttributeId = staticMembersMvAttr.Id,
                ReferenceValue = memberMvo
            });
        }

        // Create group CSO with all 5 member references
        var groupCso = CreateTestCso(groupMvo);
        foreach (var memberCso in memberCsos)
        {
            groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                ConnectedSystemObject = groupCso,
                Attribute = targetMemberCsoAttr,
                AttributeId = targetMemberCsoAttr.Id,
                ReferenceValue = memberCso
            });
        }
        groupMvo.ConnectedSystemObjects.Add(groupCso);

        // Build import mapping cache (includes Source import rule only)
        var importMappingCache = DriftDetectionService.BuildImportMappingCache(SyncRulesData);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            groupCso,
            groupMvo,
            new List<SyncRule> { targetExportRule },
            importMappingCache);

        // Assert: After the repository repair ensures all MetaverseObjectIds are populated,
        // drift detection should find no differences between actual and expected member sets.
        Assert.That(result.HasDrift, Is.False,
            "No drift should be detected when all CSO member references have MetaverseObjectId " +
            "properly populated (post-repair state). Previously this test demonstrated a bug where " +
            "null MetaverseObjectId caused spurious REMOVE exports.");
        Assert.That(result.CorrectiveExports, Has.Count.EqualTo(0),
            "No corrective exports should be created when all references are properly resolved.");
    }

    /// <summary>
    /// Documents the known behaviour when ReferenceValue is completely null on CSO attribute
    /// values (i.e., the repository repair did not run or failed). Drift detection will see
    /// an incomplete "actual" set and create spurious REMOVE exports. This is the raw EF Core
    /// AsSplitQuery bug behaviour (dotnet/efcore#33826) before the repair.
    /// </summary>
    [Test]
    public void EvaluateDrift_CrossSystem_NullReferenceValueNavigation_CreatesSpuriousRemovalsAsync()
    {
        // Arrange: Same two-system topology as the repaired test above
        var sourceSystem = ConnectedSystemsData.Single(s => s.Name == "Dummy Source System");

        var staticMembersMvAttr = new MetaverseAttribute
        {
            Id = 9000,
            Name = "Static Members",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.RemoveAll(a => a.Name == "Static Members");
        MvoUserType.Attributes.Add(staticMembersMvAttr);

        var targetMemberCsoAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 9001,
            Name = "member",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued,
            ConnectedSystemObjectType = TargetUserType
        };
        TargetUserType.Attributes.RemoveAll(a => a.Name == "member");
        TargetUserType.Attributes.Add(targetMemberCsoAttr);

        var sourceImportMapping = new SyncRuleMapping
        {
            Id = 9100,
            TargetMetaverseAttribute = staticMembersMvAttr,
            TargetMetaverseAttributeId = staticMembersMvAttr.Id
        };
        sourceImportMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 91000,
            ConnectedSystemAttribute = ConnectedSystemObjectTypesData
                .Single(t => t.Name == "SOURCE_GROUP").Attributes
                .Single(a => a.Name == "MEMBER"),
            ConnectedSystemAttributeId = (int)MockSourceSystemAttributeNames.MEMBER
        });
        var sourceImportRule = new SyncRule
        {
            Id = 910,
            Name = "Source Group Import",
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            ConnectedSystemId = sourceSystem.Id,
            ConnectedSystem = sourceSystem,
            ConnectedSystemObjectTypeId = 2,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { sourceImportMapping }
        };
        SyncRulesData.Add(sourceImportRule);

        var targetExportMapping = new SyncRuleMapping
        {
            Id = 9200,
            TargetConnectedSystemAttribute = targetMemberCsoAttr,
            TargetConnectedSystemAttributeId = targetMemberCsoAttr.Id
        };
        targetExportMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 92000,
            MetaverseAttribute = staticMembersMvAttr,
            MetaverseAttributeId = staticMembersMvAttr.Id
        });
        var targetExportRule = new SyncRule
        {
            Id = 920,
            Name = "Target Group Export",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            EnforceState = true,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { targetExportMapping }
        };
        SyncRulesData.Add(targetExportRule);

        // Create 5 member MVOs
        var memberMvos = Enumerable.Range(0, 5).Select(_ => CreateTestMvo()).ToList();

        // Create Target user CSOs: 3 properly joined, 2 with null ReferenceValue
        // (simulating AsSplitQuery failing to materialise the navigation)
        var memberCsos = new List<ConnectedSystemObject>();
        for (var i = 0; i < 5; i++)
        {
            if (i < 3)
            {
                var cso = CreateTestCso(memberMvos[i]);
                memberMvos[i].ConnectedSystemObjects.Add(cso);
                memberCsos.Add(cso);
            }
            else
            {
                // ReferenceValue will be null on the attribute value pointing to this CSO.
                // This simulates the AsSplitQuery materialisation failure.
                memberCsos.Add(null!); // placeholder — we'll set ReferenceValue = null directly below
            }
        }

        // Create group MVO with all 5 members
        var groupMvo = CreateTestMvo();
        foreach (var memberMvo in memberMvos)
        {
            groupMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                MetaverseObject = groupMvo,
                Attribute = staticMembersMvAttr,
                AttributeId = staticMembersMvAttr.Id,
                ReferenceValue = memberMvo,
                ReferenceValueId = memberMvo.Id
            });
        }

        // Create group CSO: 3 member refs with ReferenceValue populated, 2 with null
        var groupCso = CreateTestCso(groupMvo);
        for (var i = 0; i < 5; i++)
        {
            if (i < 3)
            {
                groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                {
                    Id = Guid.NewGuid(),
                    ConnectedSystemObject = groupCso,
                    Attribute = targetMemberCsoAttr,
                    AttributeId = targetMemberCsoAttr.Id,
                    ReferenceValue = memberCsos[i],
                    ReferenceValueId = memberCsos[i].Id
                });
            }
            else
            {
                // Simulate AsSplitQuery failure: ReferenceValueId is set but ReferenceValue is null
                groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
                {
                    Id = Guid.NewGuid(),
                    ConnectedSystemObject = groupCso,
                    Attribute = targetMemberCsoAttr,
                    AttributeId = targetMemberCsoAttr.Id,
                    ReferenceValue = null,
                    ReferenceValueId = Guid.NewGuid() // FK is set but navigation is null
                });
            }
        }
        groupMvo.ConnectedSystemObjects.Add(groupCso);

        var importMappingCache = DriftDetectionService.BuildImportMappingCache(SyncRulesData);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            groupCso,
            groupMvo,
            new List<SyncRule> { targetExportRule },
            importMappingCache);

        // Assert: Without the repository repair, drift IS detected because the actual set
        // is incomplete (3 instead of 5). This documents the known EF Core bug behaviour.
        // The 2 members with null ReferenceValue are missing from the actual set, so drift
        // detection sees them as "expected but not present" and creates corrective ADD exports.
        Assert.That(result.HasDrift, Is.True,
            "Without the repository repair, drift is incorrectly detected because 2 of 5 " +
            "CSO member references have null ReferenceValue navigation.");

        var addChanges = result.CorrectiveExports
            .SelectMany(pe => pe.AttributeValueChanges)
            .Where(c => c.ChangeType == PendingExportAttributeChangeType.Add)
            .ToList();
        Assert.That(addChanges, Has.Count.EqualTo(2),
            "2 spurious ADD changes created for the members with null ReferenceValue " +
            "(drift detection sees them as missing from the actual set).");
    }

    #endregion

    #region Multi-Valued Attribute Drift Tests

    /// <summary>
    /// Tests that drift detection correctly handles multi-valued attributes (like group membership).
    /// When the CSO has extra values not in the MVO, drift should be detected and corrective
    /// exports should remove the extra values.
    /// </summary>
    [Test]
    public void EvaluateDrift_WithMultiValuedAttribute_ExtraValueInCso_DetectsDrift()
    {
        // Arrange - Create a multi-valued attribute (like 'member' for groups)
        var memberMvAttr = new MetaverseAttribute
        {
            Id = 5000,
            Name = "Static Members",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.Add(memberMvAttr);

        var memberCsoAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 5001,
            Name = "member",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued,
            ConnectedSystemObjectType = TargetUserType
        };
        TargetUserType.Attributes.Add(memberCsoAttr);

        // Create referenced MVOs (group members)
        var member1Mvo = CreateTestMvo();
        var member2Mvo = CreateTestMvo();
        var member3Mvo = CreateTestMvo(); // Extra member - not expected

        // Create the group MVO with expected members (member1 and member2)
        var groupMvo = CreateTestMvo();
        groupMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = groupMvo,
            Attribute = memberMvAttr,
            AttributeId = memberMvAttr.Id,
            ReferenceValue = member1Mvo
        });
        groupMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = groupMvo,
            Attribute = memberMvAttr,
            AttributeId = memberMvAttr.Id,
            ReferenceValue = member2Mvo
        });

        // Create CSOs for the members
        var member1Cso = CreateTestCso(member1Mvo);
        member1Mvo.ConnectedSystemObjects.Add(member1Cso);
        var member2Cso = CreateTestCso(member2Mvo);
        member2Mvo.ConnectedSystemObjects.Add(member2Cso);
        var member3Cso = CreateTestCso(member3Mvo);
        member3Mvo.ConnectedSystemObjects.Add(member3Cso);

        // Create group CSO with actual members (includes extra member3 - drift!)
        var groupCso = CreateTestCso(groupMvo);
        groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = groupCso,
            Attribute = memberCsoAttr,
            AttributeId = memberCsoAttr.Id,
            ReferenceValue = member1Cso
        });
        groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = groupCso,
            Attribute = memberCsoAttr,
            AttributeId = memberCsoAttr.Id,
            ReferenceValue = member2Cso
        });
        groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = groupCso,
            Attribute = memberCsoAttr,
            AttributeId = memberCsoAttr.Id,
            ReferenceValue = member3Cso // Extra member - drift!
        });
        groupMvo.ConnectedSystemObjects.Add(groupCso);

        // Create export rule for the member attribute
        var memberMapping = new SyncRuleMapping
        {
            Id = 3000,
            TargetConnectedSystemAttribute = memberCsoAttr,
            TargetConnectedSystemAttributeId = memberCsoAttr.Id
        };
        memberMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 30000,
            MetaverseAttribute = memberMvAttr,
            MetaverseAttributeId = memberMvAttr.Id
        });

        var exportRule = new SyncRule
        {
            Id = 300,
            Name = "Export Group Members",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            EnforceState = true,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { memberMapping }
        };
        SyncRulesData.Add(exportRule);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            groupCso,
            groupMvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert - Should detect drift due to extra member
        Assert.That(result.HasDrift, Is.True, "Should detect drift when CSO has extra member not in MVO");
        Assert.That(result.DriftedAttributes.Count, Is.EqualTo(1));
        Assert.That(result.DriftedAttributes[0].Attribute.Name, Is.EqualTo("member"));

        // The expected value should be a HashSet with 2 members
        var expectedSet = result.DriftedAttributes[0].ExpectedValue as HashSet<object>;
        Assert.That(expectedSet, Is.Not.Null);
        Assert.That(expectedSet!.Count, Is.EqualTo(2), "Expected 2 members in MVO");

        // The actual value should be a HashSet with 3 members
        var actualSet = result.DriftedAttributes[0].ActualValue as HashSet<object>;
        Assert.That(actualSet, Is.Not.Null);
        Assert.That(actualSet!.Count, Is.EqualTo(3), "Actual has 3 members in CSO (including drift)");
    }

    /// <summary>
    /// Tests that drift detection correctly handles multi-valued attributes when the CSO
    /// is missing values that should be present. This simulates an unauthorised removal.
    /// </summary>
    [Test]
    public void EvaluateDrift_WithMultiValuedAttribute_MissingValueInCso_DetectsDrift()
    {
        // Arrange - Create a multi-valued attribute
        var memberMvAttr = new MetaverseAttribute
        {
            Id = 6000,
            Name = "Static Members",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued
        };
        // Replace any existing attribute with same name
        MvoUserType.Attributes.RemoveAll(a => a.Name == "Static Members");
        MvoUserType.Attributes.Add(memberMvAttr);

        var memberCsoAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 6001,
            Name = "member",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued,
            ConnectedSystemObjectType = TargetUserType
        };
        // Replace any existing attribute with same name
        TargetUserType.Attributes.RemoveAll(a => a.Name == "member");
        TargetUserType.Attributes.Add(memberCsoAttr);

        // Create referenced MVOs (group members)
        var member1Mvo = CreateTestMvo();
        var member2Mvo = CreateTestMvo();

        // Create the group MVO with expected members (member1 and member2)
        var groupMvo = CreateTestMvo();
        groupMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = groupMvo,
            Attribute = memberMvAttr,
            AttributeId = memberMvAttr.Id,
            ReferenceValue = member1Mvo
        });
        groupMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = groupMvo,
            Attribute = memberMvAttr,
            AttributeId = memberMvAttr.Id,
            ReferenceValue = member2Mvo
        });

        // Create CSOs for the members
        var member1Cso = CreateTestCso(member1Mvo);
        member1Mvo.ConnectedSystemObjects.Add(member1Cso);
        var member2Cso = CreateTestCso(member2Mvo);
        member2Mvo.ConnectedSystemObjects.Add(member2Cso);

        // Create group CSO with actual members - MISSING member2 (drift!)
        var groupCso = CreateTestCso(groupMvo);
        groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = groupCso,
            Attribute = memberCsoAttr,
            AttributeId = memberCsoAttr.Id,
            ReferenceValue = member1Cso
        });
        // Note: member2Cso is NOT added - simulates unauthorised removal
        groupMvo.ConnectedSystemObjects.Add(groupCso);

        // Create export rule for the member attribute
        var memberMapping = new SyncRuleMapping
        {
            Id = 4000,
            TargetConnectedSystemAttribute = memberCsoAttr,
            TargetConnectedSystemAttributeId = memberCsoAttr.Id
        };
        memberMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 40000,
            MetaverseAttribute = memberMvAttr,
            MetaverseAttributeId = memberMvAttr.Id
        });

        var exportRule = new SyncRule
        {
            Id = 400,
            Name = "Export Group Members",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            EnforceState = true,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { memberMapping }
        };
        SyncRulesData.Add(exportRule);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            groupCso,
            groupMvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert - Should detect drift due to missing member
        Assert.That(result.HasDrift, Is.True, "Should detect drift when CSO is missing a member from MVO");
        Assert.That(result.DriftedAttributes.Count, Is.EqualTo(1));
        Assert.That(result.DriftedAttributes[0].Attribute.Name, Is.EqualTo("member"));

        // The expected value should be a HashSet with 2 members
        var expectedSet = result.DriftedAttributes[0].ExpectedValue as HashSet<object>;
        Assert.That(expectedSet, Is.Not.Null);
        Assert.That(expectedSet!.Count, Is.EqualTo(2), "Expected 2 members in MVO");

        // The actual value should be a HashSet with only 1 member
        var actualSet = result.DriftedAttributes[0].ActualValue as HashSet<object>;
        Assert.That(actualSet, Is.Not.Null);
        Assert.That(actualSet!.Count, Is.EqualTo(1), "Actual has only 1 member in CSO (missing one due to drift)");
    }

    #endregion

    #region Multi-Valued Set Comparison Performance Tests

    /// <summary>
    /// Regression test for the quadratic multi-valued set comparison in ValuesEqual.
    /// The original implementation compared expected vs actual by scanning the whole actual
    /// set linearly for every expected value (O(n^2)); at Scale500k25kGroups this cost ~36s
    /// of CPU per large group during the confirming Full Synchronisation (57 groups, 2,073s
    /// total). With the hash-based fast path an identical 30,000-member comparison completes
    /// in milliseconds; the generous 2s ceiling keeps the assertion robust on slow CI hosts
    /// while still failing decisively if the quadratic path returns.
    /// </summary>
    [Test]
    public void EvaluateDrift_LargeMultiValuedReferenceSetWithNoDrift_CompletesQuickly()
    {
        // Arrange - multi-valued reference attributes (group membership shape)
        var membersMvAttr = new MetaverseAttribute
        {
            Id = 9000,
            Name = "Static Members",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.RemoveAll(a => a.Name == "Static Members");
        MvoUserType.Attributes.Add(membersMvAttr);

        var memberCsoAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 9001,
            Name = "member",
            Type = AttributeDataType.Reference,
            AttributePlurality = AttributePlurality.MultiValued,
            ConnectedSystemObjectType = TargetUserType
        };
        TargetUserType.Attributes.RemoveAll(a => a.Name == "member");
        TargetUserType.Attributes.Add(memberCsoAttr);

        // 30,000 identical member references on both sides. Scalar FK properties are used
        // directly (ReferenceValueId / ResolvedReferenceMetaverseObjectId) so the arrange
        // phase does not need 30,000 materialised member objects.
        const int memberCount = 30_000;
        var memberIds = Enumerable.Range(0, memberCount).Select(_ => Guid.NewGuid()).ToList();

        var groupMvo = CreateTestMvo();
        foreach (var memberId in memberIds)
        {
            groupMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                MetaverseObject = groupMvo,
                Attribute = membersMvAttr,
                AttributeId = membersMvAttr.Id,
                ReferenceValueId = memberId
            });
        }

        var groupCso = CreateTestCso(groupMvo);
        foreach (var memberId in memberIds)
        {
            groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                ConnectedSystemObject = groupCso,
                Attribute = memberCsoAttr,
                AttributeId = memberCsoAttr.Id,
                ResolvedReferenceMetaverseObjectId = memberId
            });
        }
        groupMvo.ConnectedSystemObjects.Add(groupCso);

        var memberMapping = new SyncRuleMapping
        {
            Id = 9100,
            TargetConnectedSystemAttribute = memberCsoAttr,
            TargetConnectedSystemAttributeId = memberCsoAttr.Id
        };
        memberMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 91000,
            MetaverseAttribute = membersMvAttr,
            MetaverseAttributeId = membersMvAttr.Id
        });
        var exportRule = new SyncRule
        {
            Id = 910,
            Name = "Export Group Members",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            EnforceState = true,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { memberMapping }
        };
        SyncRulesData.Add(exportRule);

        // Act
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = Jim.DriftDetection.EvaluateDrift(
            groupCso,
            groupMvo,
            new List<SyncRule> { exportRule },
            null);
        stopwatch.Stop();

        // Assert
        Assert.That(result.HasDrift, Is.False, "Identical 30,000-member sets must not be reported as drift");
        Assert.That(stopwatch.ElapsedMilliseconds, Is.LessThan(2000),
            $"Comparing two identical 30,000-member sets took {stopwatch.ElapsedMilliseconds}ms; " +
            "the hash-based fast path should complete in milliseconds. A time in the tens of " +
            "seconds means the O(n^2) linear-scan comparison has regressed.");
    }

    /// <summary>
    /// Guards the cross-type comparison semantics that the hash-based fast path must preserve:
    /// a Guid-typed Metaverse Attribute flowing to a Text-typed Connected System attribute
    /// produces sets of different runtime types (Guid vs string) that hash differently but are
    /// equal under SingleValueEquals' Guid-parse comparison. The fallback pairwise scan must
    /// still run when the hash comparison finds no match.
    /// </summary>
    [Test]
    public void EvaluateDrift_MultiValuedGuidToTextMappingWithEquivalentValues_DetectsNoDrift()
    {
        // Arrange - Guid-typed MVO attribute exported to a Text-typed CSO attribute
        var entitlementsMvAttr = new MetaverseAttribute
        {
            Id = 9200,
            Name = "Entitlement Ids",
            Type = AttributeDataType.Guid,
            AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.Add(entitlementsMvAttr);

        var entitlementsCsoAttr = new ConnectedSystemObjectTypeAttribute
        {
            Id = 9201,
            Name = "entitlements",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.MultiValued,
            ConnectedSystemObjectType = TargetUserType
        };
        TargetUserType.Attributes.Add(entitlementsCsoAttr);

        var entitlementIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        var userMvo = CreateTestMvo();
        foreach (var entitlementId in entitlementIds)
        {
            userMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                MetaverseObject = userMvo,
                Attribute = entitlementsMvAttr,
                AttributeId = entitlementsMvAttr.Id,
                GuidValue = entitlementId
            });
        }

        var userCso = CreateTestCso(userMvo);
        foreach (var entitlementId in entitlementIds)
        {
            userCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                ConnectedSystemObject = userCso,
                Attribute = entitlementsCsoAttr,
                AttributeId = entitlementsCsoAttr.Id,
                StringValue = entitlementId.ToString()
            });
        }
        userMvo.ConnectedSystemObjects.Add(userCso);

        var entitlementsMapping = new SyncRuleMapping
        {
            Id = 9300,
            TargetConnectedSystemAttribute = entitlementsCsoAttr,
            TargetConnectedSystemAttributeId = entitlementsCsoAttr.Id
        };
        entitlementsMapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 93000,
            MetaverseAttribute = entitlementsMvAttr,
            MetaverseAttributeId = entitlementsMvAttr.Id
        });
        var exportRule = new SyncRule
        {
            Id = 930,
            Name = "Export Entitlements",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            EnforceState = true,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { entitlementsMapping }
        };
        SyncRulesData.Add(exportRule);

        // Act
        var result = Jim.DriftDetection.EvaluateDrift(
            userCso,
            userMvo,
            new List<SyncRule> { exportRule },
            null);

        // Assert
        Assert.That(result.HasDrift, Is.False,
            "Guid values and their string representations are equivalent under SingleValueEquals; " +
            "the multi-valued comparison must fall back to the pairwise scan when hash equality fails.");
    }

    #endregion

    #region Expression Attribute Flows (#2180)

    // Drift Detection works out an expression mapping's expected state through export staging's own code, so it never
    // asserts a state export staging would not stage: the same evaluation, Missing Input Behaviour, typed conversion and
    // plurality rules, and the same comparison with what the Connected System Object holds.

    private ConnectedSystemObjectTypeAttribute AddTargetAttribute(int id, string name, AttributeDataType type, AttributePlurality plurality)
    {
        var attribute = new ConnectedSystemObjectTypeAttribute
        {
            Id = id,
            Name = name,
            Type = type,
            AttributePlurality = plurality,
            ConnectedSystemObjectType = TargetUserType
        };
        TargetUserType.Attributes.Add(attribute);
        return attribute;
    }

    private MetaverseAttribute EmailMvAttr => MvoUserType.Attributes.Single(a => a.Name == Constants.BuiltInAttributes.Email);

    private static string MvRead(string attributeName) => $"mv[\"{attributeName}\"]";

    private SyncRule CreateExpressionExportRule(ConnectedSystemObjectTypeAttribute target, string expression,
        MissingInputBehaviour missingInputBehaviour = MissingInputBehaviour.EvaluateAnyway)
    {
        var exportRule = CreateExportRule();
        var mapping = exportRule.AttributeFlowRules.Single();
        mapping.TargetConnectedSystemAttribute = target;
        mapping.TargetConnectedSystemAttributeId = target.Id;
        mapping.Sources.Clear();
        mapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = 10001,
            Expression = expression,
            MissingInputBehaviour = missingInputBehaviour
        });
        return exportRule;
    }

    private MetaverseObject CreateMvoWithText(params (MetaverseAttribute Attribute, string Value)[] values)
    {
        var mvo = CreateTestMvo();
        foreach (var (attribute, value) in values)
        {
            mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                MetaverseObject = mvo,
                Attribute = attribute,
                AttributeId = attribute.Id,
                StringValue = value
            });
        }

        return mvo;
    }

    private ConnectedSystemObject CreateCsoHolding(MetaverseObject mvo, ConnectedSystemObjectTypeAttribute target, params string[] values)
    {
        var cso = CreateTestCso(mvo);
        foreach (var value in values)
        {
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                ConnectedSystemObject = cso,
                Attribute = target,
                AttributeId = target.Id,
                StringValue = value
            });
        }

        mvo.ConnectedSystemObjects.Add(cso);
        return cso;
    }

    private DriftDetectionResult Evaluate(ConnectedSystemObject cso, MetaverseObject mvo, SyncRule exportRule) =>
        Jim.DriftDetection.EvaluateDrift(cso, mvo, new List<SyncRule> { exportRule }, null);

    /// <summary>
    /// The text values the target holds once the staged corrections are applied as a Connector applies them: an Update
    /// replaces the attribute's whole value set, an Add adds a value and a Remove removes one.
    /// </summary>
    private static List<string> TextValuesAfterCorrection(ConnectedSystemObject cso, ConnectedSystemObjectTypeAttribute target, DriftDetectionResult result)
    {
        var held = cso.AttributeValues.Where(v => v.AttributeId == target.Id).Select(v => v.StringValue!).ToList();
        foreach (var change in result.CorrectiveExports.SelectMany(pe => pe.AttributeValueChanges).Where(c => c.AttributeId == target.Id))
        {
            switch (change.ChangeType)
            {
                case PendingExportAttributeChangeType.Update:
                    held = change.StringValue == null ? [] : [change.StringValue];
                    break;
                case PendingExportAttributeChangeType.Add:
                    held.Add(change.StringValue!);
                    break;
                case PendingExportAttributeChangeType.Remove:
                    held.Remove(change.StringValue!);
                    break;
            }
        }

        return held.Distinct().ToList();
    }

    [Test]
    public void EvaluateDrift_ExpressionIntoMultiValuedTargetAlreadyHoldingTheValue_NoDriftAndNothingStaged()
    {
        var proxyAddresses = AddTargetAttribute(9400, "proxyAddresses", AttributeDataType.Text, AttributePlurality.MultiValued);
        var mvo = CreateMvoWithText((EmailMvAttr, "john@example.com"));
        var cso = CreateCsoHolding(mvo, proxyAddresses, "SMTP:john@example.com");

        var result = Evaluate(cso, mvo, CreateExpressionExportRule(proxyAddresses, "\"SMTP:\" + " + MvRead(Constants.BuiltInAttributes.Email)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False, "the target already holds exactly the value export staging writes");
            Assert.That(result.CorrectiveExports, Is.Empty, "nothing may be staged, least of all the removal of the value export staging wrote");
        }
    }

    [Test]
    public void EvaluateDrift_ExpressionIntoMultiValuedTargetHoldingOtherValues_CorrectsToExactlyTheExpectedValue()
    {
        var proxyAddresses = AddTargetAttribute(9400, "proxyAddresses", AttributeDataType.Text, AttributePlurality.MultiValued);
        var mvo = CreateMvoWithText((EmailMvAttr, "john@example.com"));
        var cso = CreateCsoHolding(mvo, proxyAddresses, "SMTP:old@example.com", "smtp:alias@example.com");

        var result = Evaluate(cso, mvo, CreateExpressionExportRule(proxyAddresses, "\"SMTP:\" + " + MvRead(Constants.BuiltInAttributes.Email)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.True);
            Assert.That(TextValuesAfterCorrection(cso, proxyAddresses, result), Is.EqualTo(new[] { "SMTP:john@example.com" }),
                "a single value into a multi-valued target is the whole set, as export staging's Update makes it");
        }
    }

    [Test]
    public void EvaluateDrift_ArrayExpressionIntoMultiValuedTargetHoldingAStrayValue_CorrectsToExactlyTheElements()
    {
        var proxyAddresses = AddTargetAttribute(9400, "proxyAddresses", AttributeDataType.Text, AttributePlurality.MultiValued);
        var mvo = CreateMvoWithText((DisplayNameMvAttr, "a;b"));
        var cso = CreateCsoHolding(mvo, proxyAddresses, "a", "stray");

        var result = Evaluate(cso, mvo, CreateExpressionExportRule(proxyAddresses, $"Split({MvRead(Constants.BuiltInAttributes.DisplayName)}, \";\")"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.True);
            Assert.That(TextValuesAfterCorrection(cso, proxyAddresses, result), Is.EquivalentTo(new[] { "a", "b" }),
                "an array result is the set of its elements");
        }
    }

    [Test]
    public void EvaluateDrift_ArrayExpressionIntoMultiValuedTargetHoldingTheElements_NoDrift()
    {
        var proxyAddresses = AddTargetAttribute(9400, "proxyAddresses", AttributeDataType.Text, AttributePlurality.MultiValued);
        var mvo = CreateMvoWithText((DisplayNameMvAttr, "a;b"));
        var cso = CreateCsoHolding(mvo, proxyAddresses, "b", "a");

        var result = Evaluate(cso, mvo, CreateExpressionExportRule(proxyAddresses, $"Split({MvRead(Constants.BuiltInAttributes.DisplayName)}, \";\")"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty);
        }
    }

    [Test]
    public void EvaluateDrift_TextExpressionResultIntoNumberTargetHoldingThatNumber_NoDrift()
    {
        // The result is converted to the target's type exactly as export staging converts it, so "512" is the number 512.
        var employeeNumber = AddTargetAttribute(9401, "employeeNumber", AttributeDataType.Number, AttributePlurality.SingleValued);
        var mvo = CreateTestMvo();
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso,
            Attribute = employeeNumber,
            AttributeId = employeeNumber.Id,
            IntValue = 512
        });

        var result = Evaluate(cso, mvo, CreateExpressionExportRule(employeeNumber, "\"512\""));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty);
        }
    }

    [Test]
    public void EvaluateDrift_ExpressionReturnsNull_StagesNothing()
    {
        // Export staging stages nothing for a null result, so the Connected System keeps its value; drift must agree.
        var mvo = CreateTestMvo();
        var cso = CreateCsoHolding(mvo, DisplayNameCsoAttr, "Kept As It Is");

        var result = Evaluate(cso, mvo, CreateExpressionExportRule(DisplayNameCsoAttr, MvRead(Constants.BuiltInAttributes.Email)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty, "a null result is no value, never an instruction to clear the target");
        }
    }

    private static string DisplayNameDotEmail =>
        MvRead(Constants.BuiltInAttributes.DisplayName) + " + \".\" + " + MvRead(Constants.BuiltInAttributes.Email);

    [Test]
    public void EvaluateDrift_MissingInputWithFailMapping_StagesNothingAndReportsTheMappingError()
    {
        var mvo = CreateMvoWithText((DisplayNameMvAttr, "John"));
        var cso = CreateCsoHolding(mvo, DisplayNameCsoAttr, "John.Smith");

        var result = Evaluate(cso, mvo, CreateExpressionExportRule(DisplayNameCsoAttr, DisplayNameDotEmail, MissingInputBehaviour.FailMapping));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty, "a structurally broken value must not overwrite the one the target holds");
            Assert.That(result.AttributeFlowErrors.Select(e => e.Kind), Is.EqualTo(new[] { AttributeFlowErrorKind.ExpressionMissingInput }));
        }
    }

    [Test]
    public void EvaluateDrift_MissingInputWithContributeNoValue_StagesNothingAndReportsNothing()
    {
        var mvo = CreateMvoWithText((DisplayNameMvAttr, "John"));
        var cso = CreateCsoHolding(mvo, DisplayNameCsoAttr, "John.Smith");

        var result = Evaluate(cso, mvo, CreateExpressionExportRule(DisplayNameCsoAttr, DisplayNameDotEmail, MissingInputBehaviour.ContributeNoValue));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty);
            Assert.That(result.AttributeFlowErrors, Is.Empty);
        }
    }

    [Test]
    public void EvaluateDrift_MissingInputWithFailObject_ThrowsTheMissingInputErrorForTheObject()
    {
        var mvo = CreateMvoWithText((DisplayNameMvAttr, "John"));
        var cso = CreateCsoHolding(mvo, DisplayNameCsoAttr, "John.Smith");
        var exportRule = CreateExpressionExportRule(DisplayNameCsoAttr, DisplayNameDotEmail, MissingInputBehaviour.FailObject);

        var exception = Assert.Throws<SyncExpressionMissingInputException>(() => Evaluate(cso, mvo, exportRule));

        Assert.That(exception!.MissingInputs, Is.EqualTo(new[] { MvRead(Constants.BuiltInAttributes.Email) }));
    }

    [Test]
    public void EvaluateDrift_MultiValuedSourceHoldingTwoValuesIntoSingleValuedTarget_StagesNothingAndReportsTheError()
    {
        // Export staging refuses to pick one of several values for a single-valued target (#435); drift must not pick one either.
        var aliasesMvAttr = new MetaverseAttribute
        {
            Id = 9500,
            Name = "Aliases",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.Add(aliasesMvAttr);
        var mvo = CreateMvoWithText((aliasesMvAttr, "first"), (aliasesMvAttr, "second"));
        var cso = CreateCsoHolding(mvo, DisplayNameCsoAttr, "something else");
        var exportRule = CreateExportRule();
        var source = exportRule.AttributeFlowRules.Single().Sources.Single();
        source.MetaverseAttribute = aliasesMvAttr;
        source.MetaverseAttributeId = aliasesMvAttr.Id;

        var result = Evaluate(cso, mvo, exportRule);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty, "whichever value happened to load first must not be written");
            Assert.That(result.AttributeFlowErrors.Select(e => e.Kind), Is.EqualTo(new[] { AttributeFlowErrorKind.MultiValuedToSingleValued }));
            Assert.That(result.AttributeFlowErrors.Select(e => e.ValueCount), Is.EqualTo(new[] { 2 }));
        }
    }

    [Test]
    public void EvaluateDrift_DifferenceThatStagesNoCorrection_ReportsNoDrift()
    {
        // The target holds one Guid in two text forms: the sets differ in size, but every value matches what is expected,
        // so no correction can be staged. Drift reported with nothing staged raised a Drift Correction item on every sync.
        var entitlementsMvAttr = new MetaverseAttribute
        {
            Id = 9600,
            Name = "Entitlement Ids",
            Type = AttributeDataType.Guid,
            AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.Add(entitlementsMvAttr);
        var entitlements = AddTargetAttribute(9601, "entitlements", AttributeDataType.Text, AttributePlurality.MultiValued);
        var entitlementId = Guid.NewGuid();
        var mvo = CreateTestMvo();
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(),
            MetaverseObject = mvo,
            Attribute = entitlementsMvAttr,
            AttributeId = entitlementsMvAttr.Id,
            GuidValue = entitlementId
        });
        var cso = CreateCsoHolding(mvo, entitlements, entitlementId.ToString().ToLowerInvariant(), entitlementId.ToString().ToUpperInvariant());
        var exportRule = CreateExportRule();
        var mapping = exportRule.AttributeFlowRules.Single();
        mapping.TargetConnectedSystemAttribute = entitlements;
        mapping.TargetConnectedSystemAttributeId = entitlements.Id;
        mapping.Sources.Single().MetaverseAttribute = entitlementsMvAttr;
        mapping.Sources.Single().MetaverseAttributeId = entitlementsMvAttr.Id;

        var result = Evaluate(cso, mvo, exportRule);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.CorrectiveExports, Is.Empty, "arrange: no correction can be staged");
            Assert.That(result.HasDrift, Is.False, "drift is reported only where a correction is staged");
        }
    }

    #endregion

    #region Generated export Attribute Flows (#242)

    // Product-owner decision 2026-10-01: a Generated Value is an ordinary Attribute Flow that generates once, so an
    // export-mode generated value is drift-checked exactly like any export Attribute Flow. The expected value is the
    // export-mode assignment for the Connected System Object, never the mapping's base expression.

    private ConnectedSystemObjectTypeAttribute SamAccountNameCsoAttr =>
        TargetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.SamAccountName.ToString());

    private ConnectedSystemObjectTypeAttribute UserAccountControlCsoAttr =>
        TargetUserType.Attributes.Single(a => a.Name == MockTargetSystemAttributeNames.UserAccountControl.ToString());

    /// <summary>
    /// An export rule whose only mapping is a generated Attribute Flow onto <paramref name="target"/>, with a base
    /// expression that deliberately evaluates to something other than any assignment a test seeds, so a test that
    /// passes cannot be comparing against the base expression.
    /// </summary>
    private SyncRule CreateGeneratedExportRule(
        ConnectedSystemObjectTypeAttribute target,
        bool enforceState = true,
        bool initialExportOnly = false,
        GeneratedValueTokenKind tokenKind = GeneratedValueTokenKind.OnlyIfTaken)
    {
        var mapping = new SyncRuleMapping
        {
            Id = 3000,
            Enabled = true,
            InitialExportOnly = initialExportOnly,
            TargetConnectedSystemAttribute = target,
            TargetConnectedSystemAttributeId = target.Id,
            Generation = new SyncRuleMappingGeneration
            {
                Id = 3100,
                TokenKind = tokenKind,
                SuffixStyle = GeneratedValueSuffixStyle.Number,
                SuffixStart = 1,
                AttemptLimit = 1000
            }
        };
        if (tokenKind == GeneratedValueTokenKind.OnlyIfTaken)
            mapping.Sources.Add(new SyncRuleMappingSource { Id = 30000, Expression = "\"base-expression-value\"" });

        var exportRule = new SyncRule
        {
            Id = 300,
            Name = "Generated Export Rule",
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            EnforceState = enforceState,
            ConnectedSystemId = TargetSystem.Id,
            ConnectedSystem = TargetSystem,
            ConnectedSystemObjectTypeId = TargetUserType.Id,
            ConnectedSystemObjectType = TargetUserType,
            MetaverseObjectTypeId = MvoUserType.Id,
            MetaverseObjectType = MvoUserType,
            AttributeFlowRules = new List<SyncRuleMapping> { mapping }
        };

        SyncRulesData.Add(exportRule);
        return exportRule;
    }

    private void SeedExportAssignment(ConnectedSystemObject cso, ConnectedSystemObjectTypeAttribute target, string value)
    {
        SyncRepo.SeedGeneratedValueAssignment(new GeneratedValueAssignment
        {
            Id = Guid.NewGuid(),
            ConnectedSystemObjectId = cso.Id,
            ConnectedSystemObjectTypeAttributeId = target.Id,
            Value = value,
            NormalisedValue = value.ToLowerInvariant(),
            State = GeneratedValueAssignmentState.Committed,
            SyncRuleMappingGenerationId = 3100,
            Created = DateTime.UtcNow,
            LastUpdated = DateTime.UtcNow,
            CommittedAt = DateTime.UtcNow
        });
    }

    /// <summary>
    /// The run-scoped cache as the worker hands it to drift detection: prefetched for the page's Connected System
    /// Objects through the real <see cref="UniqueValueGenerationServer.PrefetchAssignmentsAsync"/>.
    /// </summary>
    private async Task<UniqueValueResolveOptions> PrefetchedAssignmentsAsync(params ConnectedSystemObject[] csos)
    {
        var options = new UniqueValueResolveOptions { Reservations = new UniqueValueReservationSet(), ReservationOwnerId = Guid.NewGuid() };
        await new UniqueValueGenerationServer(SyncRepo).PrefetchAssignmentsAsync([], csos.Select(c => c.Id).ToList(), options);
        return options;
    }

    private (MetaverseObject Mvo, ConnectedSystemObject Cso) CreateJoinedPairWithTargetText(ConnectedSystemObjectTypeAttribute target, string? targetValue)
    {
        var mvo = CreateTestMvo();
        var cso = CreateTestCso(mvo);
        if (targetValue != null)
        {
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                ConnectedSystemObject = cso,
                Attribute = target,
                AttributeId = target.Id,
                StringValue = targetValue
            });
        }
        mvo.ConnectedSystemObjects.Add(cso);
        return (mvo, cso);
    }

    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_TargetDiffersFromAssignment_StagesCorrectionToTheAssignmentValueAsync()
    {
        var target = SamAccountNameCsoAttr;
        var exportRule = CreateGeneratedExportRule(target);
        var (mvo, cso) = CreateJoinedPairWithTargetText(target, "changed.outside.jim");
        SeedExportAssignment(cso, target, "jsmith2");
        var options = await PrefetchedAssignmentsAsync(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.True, "a target value differing from the assignment is drift, as for any export flow");
            Assert.That(result.DriftedAttributes.Single().ExpectedValue, Is.EqualTo("jsmith2"),
                "the expected value is the assignment's, never the base expression's");
            var correctiveExport = result.CorrectiveExports.Single();
            Assert.That(correctiveExport.ChangeType, Is.EqualTo(PendingExportChangeType.Update));
            var change = correctiveExport.AttributeValueChanges.Single(c => c.AttributeId == target.Id);
            Assert.That(change.ChangeType, Is.EqualTo(PendingExportAttributeChangeType.Update));
            Assert.That(change.StringValue, Is.EqualTo("jsmith2"));
            Assert.That(change.PendingGeneration, Is.Null,
                "a drift correction carries the resolved value, never an unresolved marker the integrity guard would reject");
        }
    }

    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_TargetMatchesAssignment_NoDriftAsync()
    {
        var target = SamAccountNameCsoAttr;
        var exportRule = CreateGeneratedExportRule(target);
        var (mvo, cso) = CreateJoinedPairWithTargetText(target, "jsmith2");
        SeedExportAssignment(cso, target, "jsmith2");
        var options = await PrefetchedAssignmentsAsync(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        Assert.That(result.HasDrift, Is.False,
            "the target holds the assigned value; it differs from the base expression, which must not matter");
    }

    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_EnforceStateOff_NoCorrectionAsync()
    {
        var target = SamAccountNameCsoAttr;
        var exportRule = CreateGeneratedExportRule(target, enforceState: false);
        var (mvo, cso) = CreateJoinedPairWithTargetText(target, "changed.outside.jim");
        SeedExportAssignment(cso, target, "jsmith2");
        var options = await PrefetchedAssignmentsAsync(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty);
        }
    }

    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_InitialExportOnly_NoCorrectionAsync()
    {
        var target = SamAccountNameCsoAttr;
        var exportRule = CreateGeneratedExportRule(target, initialExportOnly: true);
        var (mvo, cso) = CreateJoinedPairWithTargetText(target, "changed.outside.jim");
        SeedExportAssignment(cso, target, "jsmith2");
        var options = await PrefetchedAssignmentsAsync(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False, "Initial Export Only opts the value out of correction, as for any mapping");
            Assert.That(result.CorrectiveExports, Is.Empty);
        }
    }

    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_NoAssignmentYet_NoDriftAndNothingStagedAsync()
    {
        var target = SamAccountNameCsoAttr;
        var exportRule = CreateGeneratedExportRule(target);
        var (mvo, cso) = CreateJoinedPairWithTargetText(target, "pre.existing.value");
        var options = await PrefetchedAssignmentsAsync(cso); // known to this run, holding nothing

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False,
                "with no assignment there is nothing to compare against; export evaluation generates the value");
            Assert.That(result.CorrectiveExports, Is.Empty, "nothing may be staged blank");
        }
    }

    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_NoAssignmentAndEmptyTarget_NothingStagedBlankAsync()
    {
        var target = SamAccountNameCsoAttr;
        var exportRule = CreateGeneratedExportRule(target);
        var (mvo, cso) = CreateJoinedPairWithTargetText(target, null);
        var options = await PrefetchedAssignmentsAsync(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        Assert.That(result.CorrectiveExports, Is.Empty,
            "an empty target and no assignment is not drift; a blank corrective export would clear nothing and assert nothing");
    }

    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_ObjectNotPrefetched_NoDriftRatherThanAGuessAsync()
    {
        var target = SamAccountNameCsoAttr;
        var exportRule = CreateGeneratedExportRule(target);
        var (mvo, cso) = CreateJoinedPairWithTargetText(target, "changed.outside.jim");
        SeedExportAssignment(cso, target, "jsmith2");
        var options = await PrefetchedAssignmentsAsync(); // this object was never prefetched

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        Assert.That(result.HasDrift, Is.False,
            "an object the run has not prefetched is not queried per object in the hot path, and is not guessed at");
    }

    [Test]
    public void EvaluateDrift_GeneratedExportFlow_NoAssignmentCacheSupplied_NoDrift()
    {
        var target = SamAccountNameCsoAttr;
        var exportRule = CreateGeneratedExportRule(target);
        var (mvo, cso) = CreateJoinedPairWithTargetText(target, "changed.outside.jim");
        SeedExportAssignment(cso, target, "jsmith2");

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null);

        Assert.That(result.HasDrift, Is.False, "the base expression is never used as a stand-in for the assignment");
    }

    /// <summary>
    /// Case-only differences: ordinary drift compares text ordinally (case-sensitive), and export evaluation's own
    /// Sticky reassertion of a generated value does too, so a case-only change made in the target is drift for a
    /// generated flow exactly as it is for an ordinary one, and is corrected back to the assignment's casing.
    /// Uniqueness being case-insensitive governs which values may be issued, not what JIM asserts once issued.
    /// </summary>
    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_CaseOnlyDifference_IsCorrectedLikeAnOrdinaryFlowAsync()
    {
        // Ordinary-flow control: the same case-only difference on an ordinary Display Name flow.
        var controlMvo = CreateTestMvo();
        controlMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.NewGuid(), MetaverseObject = controlMvo, Attribute = DisplayNameMvAttr, AttributeId = DisplayNameMvAttr.Id, StringValue = "John Smith"
        });
        var controlCso = CreateTestCso(controlMvo);
        controlCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = controlCso, Attribute = DisplayNameCsoAttr, AttributeId = DisplayNameCsoAttr.Id, StringValue = "JOHN SMITH"
        });
        var ordinaryRule = CreateExportRule();
        var ordinaryResult = Jim.DriftDetection.EvaluateDrift(controlCso, controlMvo, [ordinaryRule], null);

        var target = SamAccountNameCsoAttr;
        var generatedRule = CreateGeneratedExportRule(target);
        var (mvo, cso) = CreateJoinedPairWithTargetText(target, "JSmith2");
        SeedExportAssignment(cso, target, "jsmith2");
        var options = await PrefetchedAssignmentsAsync(cso);
        var generatedResult = Jim.DriftDetection.EvaluateDrift(cso, mvo, [generatedRule], null, null, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ordinaryResult.HasDrift, Is.True, "precondition: ordinary drift compares text case-sensitively");
            Assert.That(generatedResult.HasDrift, Is.EqualTo(ordinaryResult.HasDrift), "a generated flow behaves exactly as the ordinary one");
            Assert.That(generatedResult.CorrectiveExports.Single().AttributeValueChanges.Single().StringValue, Is.EqualTo("jsmith2"));
        }
    }

    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_NumberTarget_CorrectsToTheAssignedNumberAsync()
    {
        var target = UserAccountControlCsoAttr;
        var exportRule = CreateGeneratedExportRule(target, tokenKind: GeneratedValueTokenKind.Sequence);
        var mvo = CreateTestMvo();
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso, Attribute = target, AttributeId = target.Id, IntValue = 7
        });
        SeedExportAssignment(cso, target, "1042");
        var options = await PrefetchedAssignmentsAsync(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.True);
            Assert.That(result.CorrectiveExports.Single().AttributeValueChanges.Single().IntValue, Is.EqualTo(1042));
        }
    }

    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_NumberTargetMatchingAssignment_NoDriftAsync()
    {
        var target = UserAccountControlCsoAttr;
        var exportRule = CreateGeneratedExportRule(target, tokenKind: GeneratedValueTokenKind.Sequence);
        var mvo = CreateTestMvo();
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso, Attribute = target, AttributeId = target.Id, IntValue = 1042
        });
        SeedExportAssignment(cso, target, "1042");
        var options = await PrefetchedAssignmentsAsync(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        Assert.That(result.HasDrift, Is.False);
    }

    /// <summary>
    /// #2319: a generated value the target holds only under another data type is not compared; the next import reads it.
    /// </summary>
    [Test]
    public async Task EvaluateDrift_GeneratedExportFlow_TargetHeldOnlyUnderAnotherType_StagesNoCorrectionAsync()
    {
        var target = UserAccountControlCsoAttr;
        var exportRule = CreateGeneratedExportRule(target, tokenKind: GeneratedValueTokenKind.Sequence);
        var mvo = CreateTestMvo();
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso, Attribute = target, AttributeId = target.Id, StringValue = "1042"
        });
        SeedExportAssignment(cso, target, "1042");
        var options = await PrefetchedAssignmentsAsync(cso);

        var result = Jim.DriftDetection.EvaluateDrift(cso, mvo, [exportRule], null, null, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty);
        }
    }

    #endregion

    #region Target held under another data type (#2319)

    /// <summary>
    /// #2319: a schema refresh changed the target attribute's data type and no import has read it since, so the
    /// Connected System Object holds its value only under the old type. Drift does not read that as no value and stage a
    /// correction: the next import reads the attribute as its new type, and drift is checked against that.
    /// </summary>
    [TestCase(AttributeDataType.Text)]
    [TestCase(AttributeDataType.Number)]
    [TestCase(AttributeDataType.LongNumber)]
    [TestCase(AttributeDataType.Decimal)]
    [TestCase(AttributeDataType.DateTime)]
    [TestCase(AttributeDataType.Boolean)]
    [TestCase(AttributeDataType.Guid)]
    public void EvaluateDrift_DirectFlowTargetHeldOnlyUnderAnotherType_StagesNoCorrection(AttributeDataType type)
    {
        var mvAttribute = new MetaverseAttribute { Id = 9001, Name = "Typed Attribute", Type = type, AttributePlurality = AttributePlurality.SingleValued };
        var target = AddTargetAttribute(9002, "typedAttribute", type, AttributePlurality.SingleValued);
        var exportRule = CreateExportRule();
        var mapping = exportRule.AttributeFlowRules.Single();
        mapping.TargetConnectedSystemAttribute = target;
        mapping.TargetConnectedSystemAttributeId = target.Id;
        var source = mapping.Sources.Single();
        source.MetaverseAttribute = mvAttribute;
        source.MetaverseAttributeId = mvAttribute.Id;

        var mvo = CreateTestMvo();
        var mvValue = new MetaverseObjectAttributeValue { Id = Guid.NewGuid(), MetaverseObject = mvo, Attribute = mvAttribute, AttributeId = mvAttribute.Id };
        switch (type)
        {
            case AttributeDataType.Text: mvValue.StringValue = "alpha"; break;
            case AttributeDataType.Number: mvValue.IntValue = 1; break;
            case AttributeDataType.LongNumber: mvValue.LongValue = 10_000_000_000L; break;
            case AttributeDataType.Decimal: mvValue.DecimalValue = 1.25m; break;
            case AttributeDataType.DateTime: mvValue.DateTimeValue = new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc); break;
            case AttributeDataType.Boolean: mvValue.BoolValue = true; break;
            case AttributeDataType.Guid: mvValue.GuidValue = Guid.NewGuid(); break;
        }
        mvo.AttributeValues.Add(mvValue);

        var cso = CreateTestCso(mvo);
        var held = new ConnectedSystemObjectAttributeValue { ConnectedSystemObject = cso, Attribute = target, AttributeId = target.Id };
        if (type == AttributeDataType.Text)
            held.IntValue = 42;
        else
            held.StringValue = "stale text";
        cso.AttributeValues.Add(held);
        mvo.ConnectedSystemObjects.Add(cso);

        var result = Evaluate(cso, mvo, exportRule);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty);
        }
    }

    /// <summary>#2319: an expression flow's target held only under another data type stages no correction either.</summary>
    [Test]
    public void EvaluateDrift_ExpressionFlowTargetHeldOnlyUnderAnotherType_StagesNoCorrection()
    {
        var exportRule = CreateExpressionExportRule(DisplayNameCsoAttr, MvRead(Constants.BuiltInAttributes.DisplayName));
        var mvo = CreateMvoWithText((DisplayNameMvAttr, "John Doe"));
        var cso = CreateTestCso(mvo);
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            ConnectedSystemObject = cso, Attribute = DisplayNameCsoAttr, AttributeId = DisplayNameCsoAttr.Id, IntValue = 42
        });
        mvo.ConnectedSystemObjects.Add(cso);

        var result = Evaluate(cso, mvo, exportRule);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False);
            Assert.That(result.CorrectiveExports, Is.Empty);
        }
    }

    #endregion

    #region Large memberships (#2658)

    // Drift Detection once compared what a large group should hold with what it holds value by value, every expected value
    // against every held one, so its cost grew with the square of the membership. These guards stage that drift at the
    // size of a large group and require it found in time that grows with the membership. The bound is generous, so a
    // return of the pairwise comparison fails loudly rather than flakily.

    private const int LargeMembershipCount = 50_000;

    private static readonly TimeSpan LargeMembershipBound = TimeSpan.FromSeconds(10);

    private static string Address(int index) => $"smtp:user{index}@panoply.local";

    /// <summary>
    /// An expression mapping's drift check (#2180) asks of each value the expression stages whether the target already
    /// holds it. Each value was compared with every value the target held, so a list of 50,000 values against as many held
    /// cost the square of the list, however few of them had drifted.
    /// </summary>
    [Test]
    public void EvaluateDrift_ExpressionListOfFiftyThousandValuesWithAHandfulDrifted_CorrectsJustThoseWithinBound()
    {
        var proxyAddresses = AddTargetAttribute(9500, "proxyAddresses", AttributeDataType.Text, AttributePlurality.MultiValued);
        var codes = new MetaverseAttribute { Id = 9501, Name = "Codes", Type = AttributeDataType.Text };
        var exportRule = CreateExpressionExportRule(proxyAddresses, "Split(" + MvRead("Codes") + ", \";\")");

        // The expression's list: every address the target holds but the first, and two new ones.
        var wanted = Enumerable.Range(1, LargeMembershipCount - 1).Select(Address)
            .Concat(["smtp:new0@panoply.local", "smtp:new1@panoply.local"]);
        var mvo = CreateMvoWithText((codes, string.Join(";", wanted)));
        var cso = CreateCsoHolding(mvo, proxyAddresses, Enumerable.Range(0, LargeMembershipCount).Select(Address).ToArray());

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = Evaluate(cso, mvo, exportRule);
        stopwatch.Stop();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.True);
            Assert.That(result.CorrectiveExports.SelectMany(pe => pe.AttributeValueChanges).Select(change => (change.ChangeType, change.StringValue)),
                Is.EquivalentTo(new[]
                {
                    (PendingExportAttributeChangeType.Add, (string?)"smtp:new0@panoply.local"),
                    (PendingExportAttributeChangeType.Add, (string?)"smtp:new1@panoply.local"),
                    (PendingExportAttributeChangeType.Remove, (string?)Address(0))
                }), "only the two new addresses and the departed one are corrected; every other address is already held");
            Assert.That(stopwatch.Elapsed, Is.LessThan(LargeMembershipBound),
                $"checking an expression's {LargeMembershipCount + 1:N0} values against {LargeMembershipCount:N0} held took {stopwatch.Elapsed.TotalSeconds:N1}s; " +
                "each value must be answered from one lookup of what the target holds, not a scan of it");
        }
    }

    /// <summary>
    /// A direct mapping's correction for a drifted group: an Add for each member the target lacks and a Remove for each it
    /// should not hold. Each expected member was compared with every held member to find the Adds, and each held member
    /// with every expected one to find the Removes, so a 50,000-member group missing two members cost the square of its
    /// membership twice over.
    /// </summary>
    [Test]
    public void EvaluateDrift_FiftyThousandMemberGroupMissingTwoMembersAndHoldingAStray_CorrectsJustThoseWithinBound()
    {
        var (membersMvAttr, memberCsoAttr) = AddGroupMembershipAttributes();
        var memberIds = Enumerable.Range(0, LargeMembershipCount).Select(_ => Guid.NewGuid()).ToList();
        var strayMemberId = Guid.NewGuid();

        var groupMvo = CreateTestMvo();
        foreach (var memberId in memberIds)
        {
            groupMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(), MetaverseObject = groupMvo, Attribute = membersMvAttr, AttributeId = membersMvAttr.Id, ReferenceValueId = memberId
            });
        }

        // The target lost the first two members and gained one nobody asked for. Members are held as the page load reads
        // them: the Metaverse Object each referenced object is joined to, without the referenced object itself.
        var groupCso = CreateTestCso(groupMvo);
        foreach (var memberId in memberIds.Skip(2).Append(strayMemberId))
        {
            groupCso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                ConnectedSystemObject = groupCso, Attribute = memberCsoAttr, AttributeId = memberCsoAttr.Id, ResolvedReferenceMetaverseObjectId = memberId
            });
        }
        groupMvo.ConnectedSystemObjects.Add(groupCso);

        var exportRule = CreateDirectExportRule(membersMvAttr, memberCsoAttr);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = Evaluate(groupCso, groupMvo, exportRule);
        stopwatch.Stop();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.True);
            Assert.That(result.CorrectiveExports.SelectMany(pe => pe.AttributeValueChanges).Select(change => (change.ChangeType, change.UnresolvedReferenceValue)),
                Is.EquivalentTo(new[]
                {
                    (PendingExportAttributeChangeType.Add, (string?)memberIds[0].ToString()),
                    (PendingExportAttributeChangeType.Add, (string?)memberIds[1].ToString()),
                    (PendingExportAttributeChangeType.Remove, (string?)strayMemberId.ToString())
                }), "only the two missing members are added and the stray removed; every other member is already held");
            Assert.That(stopwatch.Elapsed, Is.LessThan(LargeMembershipBound),
                $"correcting a {LargeMembershipCount:N0}-member group's drift took {stopwatch.Elapsed.TotalSeconds:N1}s; " +
                "each member must be answered from one lookup of the other side, not a scan of it");
        }
    }

    /// <summary>
    /// The drift check itself compares the two sets by hash first, and only a value the hash cannot find is looked for by
    /// comparing it with every held value. A Guid held as its text never hashes alike, so a target holding 50,000 such
    /// values exactly as expected, which is no drift at all, paid the square of its membership on every synchronisation.
    /// </summary>
    [Test]
    public void EvaluateDrift_FiftyThousandGuidsHeldAsTheirText_IsNoDriftFoundWithinBound()
    {
        var entitlementsMvAttr = new MetaverseAttribute
        {
            Id = 9600, Name = "Entitlement Ids", Type = AttributeDataType.Guid, AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.Add(entitlementsMvAttr);
        var entitlementsCsoAttr = AddTargetAttribute(9601, "entitlements", AttributeDataType.Text, AttributePlurality.MultiValued);

        var entitlementIds = Enumerable.Range(0, LargeMembershipCount).Select(_ => Guid.NewGuid()).ToList();
        var userMvo = CreateTestMvo();
        foreach (var entitlementId in entitlementIds)
        {
            userMvo.AttributeValues.Add(new MetaverseObjectAttributeValue
            {
                Id = Guid.NewGuid(), MetaverseObject = userMvo, Attribute = entitlementsMvAttr, AttributeId = entitlementsMvAttr.Id, GuidValue = entitlementId
            });
        }
        var userCso = CreateCsoHolding(userMvo, entitlementsCsoAttr, entitlementIds.Select(id => id.ToString()).ToArray());

        var exportRule = CreateDirectExportRule(entitlementsMvAttr, entitlementsCsoAttr);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = Evaluate(userCso, userMvo, exportRule);
        stopwatch.Stop();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasDrift, Is.False, "every Guid is held, as its text");
            Assert.That(result.CorrectiveExports, Is.Empty);
            Assert.That(stopwatch.Elapsed, Is.LessThan(LargeMembershipBound),
                $"finding no drift in {LargeMembershipCount:N0} Guids held as text took {stopwatch.Elapsed.TotalSeconds:N1}s; " +
                "each value the hash cannot find must be answered from one lookup of what the target holds, not a scan of it");
        }
    }

    private (MetaverseAttribute Members, ConnectedSystemObjectTypeAttribute Member) AddGroupMembershipAttributes()
    {
        var membersMvAttr = new MetaverseAttribute
        {
            Id = 9000, Name = "Static Members", Type = AttributeDataType.Reference, AttributePlurality = AttributePlurality.MultiValued
        };
        MvoUserType.Attributes.RemoveAll(a => a.Name == "Static Members");
        MvoUserType.Attributes.Add(membersMvAttr);

        TargetUserType.Attributes.RemoveAll(a => a.Name == "member");
        var memberCsoAttr = AddTargetAttribute(9001, "member", AttributeDataType.Reference, AttributePlurality.MultiValued);
        return (membersMvAttr, memberCsoAttr);
    }

    private SyncRule CreateDirectExportRule(MetaverseAttribute source, ConnectedSystemObjectTypeAttribute target)
    {
        var exportRule = CreateExportRule();
        var mapping = exportRule.AttributeFlowRules.Single();
        mapping.TargetConnectedSystemAttribute = target;
        mapping.TargetConnectedSystemAttributeId = target.Id;
        mapping.Sources.Clear();
        mapping.Sources.Add(new SyncRuleMappingSource { Id = 10002, MetaverseAttribute = source, MetaverseAttributeId = source.Id });
        return exportRule;
    }

    #endregion
}
