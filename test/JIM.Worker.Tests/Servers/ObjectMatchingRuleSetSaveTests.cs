// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Text;
using JIM.Application;
using JIM.Application.Interfaces;
using JIM.Models.Localisation;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Logic.DTOs;
using JIM.Models.Staging;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// Saving the Simple mode Object Matching Rules of a Connected System's Object Types as a whole (#3145): one
/// Activity, one configuration snapshot and one repository write for any mix of additions, removals, reordering and
/// edits, with every refusal made before anything is written.
/// </summary>
[TestFixture]
public class ObjectMatchingRuleSetSaveTests
{
    private Mock<IRepository> _repo = null!;
    private Mock<IActivityRepository> _activityRepo = null!;
    private Mock<IServiceSettingsRepository> _settingsRepo = null!;
    private Mock<IConnectedSystemRepository> _csRepo = null!;
    private Mock<IConfigurationTestRepository> _configurationTestRepo = null!;
    private Mock<IMetaverseRepository> _metaverseRepo = null!;
    private JimApplication _jim = null!;
    private ConnectedSystem _connectedSystem = null!;
    private List<Activity> _createdActivities = null!;
    private List<IReadOnlyCollection<ObjectMatchingRuleSet>> _savedRuleSets = null!;
    private Activity? _lastUpdatedActivity;
    private int? _storedRule12MetaverseObjectTypeId = 3;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();

        _createdActivities = [];
        _savedRuleSets = [];
        _lastUpdatedActivity = null;
        _storedRule12MetaverseObjectTypeId = 3;
        _connectedSystem = new ConnectedSystem { Id = 3, Name = "AD", ObjectMatchingRuleMode = ObjectMatchingRuleMode.ConnectedSystem };

        _repo = new Mock<IRepository>();
        _activityRepo = new Mock<IActivityRepository>();
        _settingsRepo = new Mock<IServiceSettingsRepository>();
        _csRepo = new Mock<IConnectedSystemRepository>();
        _configurationTestRepo = new Mock<IConfigurationTestRepository>();
        _metaverseRepo = new Mock<IMetaverseRepository>();
        _repo.Setup(r => r.Activity).Returns(_activityRepo.Object);
        _repo.Setup(r => r.ServiceSettings).Returns(_settingsRepo.Object);
        _repo.Setup(r => r.ConnectedSystems).Returns(_csRepo.Object);
        _repo.Setup(r => r.ConfigurationTests).Returns(_configurationTestRepo.Object);
        _repo.Setup(r => r.Metaverse).Returns(_metaverseRepo.Object);

        _activityRepo.Setup(r => r.CreateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _createdActivities.Add(a))
            .Returns(Task.CompletedTask);
        _activityRepo.Setup(r => r.UpdateActivityAsync(It.IsAny<Activity>()))
            .Callback<Activity>(a => _lastUpdatedActivity = a)
            .Returns(Task.CompletedTask);
        _activityRepo.Setup(r => r.GetMaxConfigurationChangeVersionAsync(It.IsAny<ActivityTargetType>(), It.IsAny<int>())).ReturnsAsync(6);

        _csRepo.Setup(r => r.GetConnectedSystemCoreAsync(3)).ReturnsAsync(() => _connectedSystem);
        _csRepo.Setup(r => r.GetConnectedSystemAsync(3, It.IsAny<bool>())).ReturnsAsync(() => new ConnectedSystem
        {
            Id = 3, Name = "AD", SettingValues = [], RunProfiles = [], ObjectTypes = [], Partitions = []
        });
        _csRepo.Setup(r => r.GetObjectTypesAsync(3)).ReturnsAsync(() => StoredObjectTypes());
        _csRepo.Setup(r => r.GetObjectTypeAsync(7)).ReturnsAsync(() => StoredObjectTypes().Single(t => t.Id == 7));
        _csRepo.Setup(r => r.GetObjectTypeAsync(8)).ReturnsAsync(() => StoredObjectTypes().Single(t => t.Id == 8));
        _csRepo.Setup(r => r.SaveObjectMatchingRuleSetsAsync(It.IsAny<IReadOnlyCollection<ObjectMatchingRuleSet>>()))
            .Callback<IReadOnlyCollection<ObjectMatchingRuleSet>>(sets => _savedRuleSets.Add(sets))
            .Returns(Task.CompletedTask);
        IList<SyncRuleHeader> noImportRules = [];
        _csRepo.Setup(r => r.GetSyncRuleHeadersAsync(It.IsAny<int?>(), It.IsAny<SyncRuleDirection?>())).ReturnsAsync(noImportRules);

        _configurationTestRepo.Setup(r => r.GetSimpleModeMatchingTestCasesAsync(3))
            .ReturnsAsync((IReadOnlyList<ConfigurationTestCase>)[]);

        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(201, It.IsAny<bool>()))
            .ReturnsAsync(new MetaverseAttribute { Id = 201, Name = "Employee ID", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued });
        _metaverseRepo.Setup(r => r.GetMetaverseAttributeAsync(202, It.IsAny<bool>()))
            .ReturnsAsync(new MetaverseAttribute { Id = 202, Name = "Email", Type = AttributeDataType.Text, AttributePlurality = AttributePlurality.SingleValued });

        _settingsRepo.Setup(r => r.GetSettingAsync(Constants.SettingKeys.ChangeTrackingConfigurationChangesEnabled))
            .ReturnsAsync(new ServiceSetting
            {
                Key = Constants.SettingKeys.ChangeTrackingConfigurationChangesEnabled,
                DisplayName = "Track configuration changes",
                ValueType = ServiceSettingValueType.Boolean,
                Value = "true"
            });
        var protection = new FakeProtection();
        _settingsRepo.Setup(r => r.GetSettingAsync(Constants.SettingKeys.ConfigurationChangeHashKey))
            .ReturnsAsync(new ServiceSetting
            {
                Key = Constants.SettingKeys.ConfigurationChangeHashKey,
                DisplayName = "Configuration change hash key",
                ValueType = ServiceSettingValueType.StringEncrypted,
                Value = protection.Protect(Convert.ToBase64String(new byte[32]))
            });

        _jim = new JimApplication(_repo.Object, syncRepository: TestUtilities.QueuedChangeWithdrawalSyncRepository()) { CredentialProtection = protection };
    }

    [TearDown]
    public void TearDown() => _jim?.Dispose();

    #region Refusals

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_ConnectedSystemDoesNotExist_IsRefusedAsync()
    {
        _csRepo.Setup(r => r.GetConnectedSystemCoreAsync(3)).ReturnsAsync((ConnectedSystem?)null);

        Assert.That(async () => await Save(Set(7, StoredRule11())), Throws.TypeOf<InvalidDataException>().And.Message.Contains("does not exist"));
        AssertNothingWritten();
    }

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_ConnectedSystemInAdvancedMode_IsRefusedAsync()
    {
        _connectedSystem.ObjectMatchingRuleMode = ObjectMatchingRuleMode.SyncRule;

        Assert.That(async () => await Save(Set(7, StoredRule11())), Throws.TypeOf<InvalidDataException>().And.Message.Contains("Advanced"));
        AssertNothingWritten();
    }

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_ObjectTypeOfAnotherConnectedSystem_IsRefusedAsync()
    {
        Assert.That(async () => await Save(Set(99, NewRule())), Throws.TypeOf<InvalidDataException>().And.Message.Contains("99"));
        AssertNothingWritten();
    }

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_SameObjectTypeTwice_IsRefusedAsync()
    {
        Assert.That(async () => await Save(Set(7, StoredRule11()), Set(7, StoredRule12())),
            Throws.TypeOf<InvalidDataException>().And.Message.Contains("more than one rule set"));
        AssertNothingWritten();
    }

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_RuleIdNotStoredAnywhere_IsRefusedAsync()
    {
        var vanished = StoredRule11();
        vanished.Id = 999;

        Assert.That(async () => await Save(Set(7, vanished)), Throws.TypeOf<InvalidDataException>().And.Message.Contains("999"));
        AssertNothingWritten();
    }

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_RuleStoredOnAnotherObjectType_IsRefusedAsync()
    {
        var belongsToGroup = NewRule();
        belongsToGroup.Id = 21;

        Assert.That(async () => await Save(Set(7, belongsToGroup)), Throws.TypeOf<InvalidDataException>().And.Message.Contains("21"));
        AssertNothingWritten();
    }

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_RuleCarryingASyncRule_IsRefusedAsync()
    {
        var advanced = NewRule();
        advanced.SyncRuleId = 42;

        Assert.That(async () => await Save(Set(7, advanced)), Throws.TypeOf<InvalidDataException>().And.Message.Contains("Synchronisation Rule"));
        AssertNothingWritten();
    }

    #endregion

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_RulesInAnyOrder_AssignsOrderFromPositionAndStampsTheObjectTypeAsync()
    {
        var added = NewRule();
        added.Order = 40;
        var second = StoredRule12();
        second.Order = 0;
        var first = StoredRule11();
        first.Order = 9;
        first.ConnectedSystemObjectTypeId = null;

        await Save(Set(7, added, second, first));

        var saved = _savedRuleSets.Single().Single().Rules;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Select(r => r.Order), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(saved.Select(r => r.Id), Is.EqualTo(new[] { 0, 12, 11 }));
            Assert.That(saved.Select(r => r.ConnectedSystemObjectTypeId), Is.All.EqualTo(7));
        }
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_NothingDiffersFromStored_WritesNothingAndRecordsNoActivityAsync()
    {
        var result = await Save(Set(7, StoredRule11(), StoredRule12()), Set(8, StoredGroupRule21()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasChanges, Is.False);
            Assert.That(result.RulesAdded + result.RulesRemoved + result.RulesChanged, Is.Zero);
            Assert.That(result.OrderChanged, Is.False);
        }
        AssertNothingWritten();
        _csRepo.Verify(r => r.GetConnectedSystemAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never, "no snapshot is captured for a save that changes nothing");
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_UnchangedRuleThatIsUnworkable_DoesNotBlockASaveOfOthersAsync()
    {
        // A stored rule can pre-date validation; the tab lists those separately, and a save that leaves one alone must
        // not be held hostage by it.
        _storedRule12MetaverseObjectTypeId = null;
        var unchanged = StoredRule12();

        var result = await Save(Set(7, StoredRule11(), unchanged, NewRule()));

        Assert.That(result.RulesAdded, Is.EqualTo(1));
        Assert.That(_savedRuleSets, Has.Count.EqualTo(1));
    }

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_ChangedRuleThatIsUnworkable_IsRefusedAsync()
    {
        _storedRule12MetaverseObjectTypeId = null;
        var stillUnworkable = StoredRule12();
        stillUnworkable.CaseSensitive = true;

        Assert.That(async () => await Save(Set(7, StoredRule11(), stillUnworkable)),
            Throws.TypeOf<InvalidDataException>().And.Message.Contains("Metaverse Object Type"));
        AssertNothingWritten();
    }

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_UnworkableRuleThatOnlyMoves_IsRefusedAsync()
    {
        // A move is a change to the rule, so it is checked like one.
        _storedRule12MetaverseObjectTypeId = null;

        Assert.That(async () => await Save(Set(7, StoredRule12(), StoredRule11())), Throws.TypeOf<InvalidDataException>());
        AssertNothingWritten();
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_AddRemoveReorderAndToggle_IsOneActivityOneSnapshotAndOneWriteAsync()
    {
        var toggled = StoredRule12();
        toggled.CaseSensitive = true;

        // Rule 11 is removed, rule 12 moves up and changes, and one rule is new.
        var result = await Save(Set(7, toggled, NewRule()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RulesAdded, Is.EqualTo(1));
            Assert.That(result.RulesRemoved, Is.EqualTo(1));
            Assert.That(result.RulesChanged, Is.EqualTo(1));
            Assert.That(result.OrderChanged, Is.True);
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].TargetType, Is.EqualTo(ActivityTargetType.ObjectMatchingRule));
            Assert.That(_createdActivities[0].TargetOperationType, Is.EqualTo(ActivityTargetOperationType.Update));
            Assert.That(_createdActivities[0].TargetContext, Is.EqualTo("AD"));
            Assert.That(_createdActivities[0].TargetNameDetail?.ToEnglish(), Does.Contain("User"));
            Assert.That(_savedRuleSets, Has.Count.EqualTo(1));
            Assert.That(_lastUpdatedActivity?.Status, Is.EqualTo(ActivityStatus.Complete));
            Assert.That(_lastUpdatedActivity?.ConfigurationChangeSnapshot, Is.Not.Null);
            Assert.That(_lastUpdatedActivity?.ConnectedSystemId, Is.EqualTo(3));
        }
        _csRepo.Verify(r => r.GetConnectedSystemAsync(3, It.IsAny<bool>()), Times.Once, "one snapshot of the Connected System for the whole save");
        _csRepo.Verify(r => r.UpdateObjectMatchingRuleAsync(It.IsAny<ObjectMatchingRule>()), Times.Never);
        _csRepo.Verify(r => r.CreateObjectMatchingRuleAsync(It.IsAny<ObjectMatchingRule>()), Times.Never);
        _csRepo.Verify(r => r.DeleteObjectMatchingRuleAsync(It.IsAny<ObjectMatchingRule>()), Times.Never);
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_TwoObjectTypes_NamesBothOnTheOneActivityAsync()
    {
        var result = await Save(Set(7, StoredRule12(), StoredRule11()), Set(8, StoredGroupRule21(), NewRule(201)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RulesAdded, Is.EqualTo(1));
            Assert.That(result.OrderChanged, Is.True);
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_createdActivities[0].TargetNameDetail?.ToEnglish(), Does.Contain("User").And.Contain("Group"));
            Assert.That(_savedRuleSets.Single(), Has.Count.EqualTo(2));
        }
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_OnlyReordered_ReportsOrderChangedWithoutConsultingTheConfigurationTestGateAsync()
    {
        var baseline = await TestCaseReadsForASaveThatConsultsNoGateAsync();
        _configurationTestRepo.Invocations.Clear();

        var result = await Save(Set(7, StoredRule12(), StoredRule11()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.OrderChanged, Is.True);
            Assert.That(result.RulesChanged, Is.Zero);
            Assert.That(result.RulesAdded, Is.Zero);
            Assert.That(result.RulesRemoved, Is.Zero);
            Assert.That(result.HasChanges, Is.True);
            Assert.That(TestCaseReads(), Is.EqualTo(baseline),
                "moving a rule does not change what it matches, so the save gate reads no test cases for it");
        }
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_ExistingRuleDefinitionChanged_ConsultsTheConfigurationTestGateOnceAsync()
    {
        var baseline = await TestCaseReadsForASaveThatConsultsNoGateAsync();
        _configurationTestRepo.Invocations.Clear();
        var toggled = StoredRule11();
        toggled.CaseSensitive = true;

        await Save(Set(7, toggled, StoredRule12(), NewRule()));

        Assert.That(TestCaseReads(), Is.EqualTo(baseline + 1), "the save gate reads the test cases of the one rule whose definition changed");
    }

    /// <summary>
    /// How many times test cases are read by a save that adds a rule and changes none: everything but the save gate (the
    /// configuration snapshot reads them too), so a test can tell the gate's own read from that.
    /// </summary>
    private async Task<int> TestCaseReadsForASaveThatConsultsNoGateAsync()
    {
        await Save(Set(7, StoredRule11(), StoredRule12(), NewRule()));
        return TestCaseReads();
    }

    private int TestCaseReads() =>
        _configurationTestRepo.Invocations.Count(i => i.Method.Name == nameof(IConfigurationTestRepository.GetSimpleModeMatchingTestCasesAsync));

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_SourceOfExistingRuleChanged_CountsAsChangedAsync()
    {
        var edited = StoredRule11();
        edited.Sources[0].ConnectedSystemAttributeId = 103;

        var result = await Save(Set(7, edited, StoredRule12()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RulesChanged, Is.EqualTo(1));
            Assert.That(result.OrderChanged, Is.False);
            Assert.That(result.RulesAdded + result.RulesRemoved, Is.Zero);
        }
    }

    [Test]
    public void SaveObjectMatchingRuleSetsAsync_WriteFails_FailsTheActivityClearsTheTrackerAndRethrowsAsync()
    {
        _csRepo.Setup(r => r.SaveObjectMatchingRuleSetsAsync(It.IsAny<IReadOnlyCollection<ObjectMatchingRuleSet>>()))
            .ThrowsAsync(new InvalidOperationException("database is on fire"));

        Assert.That(async () => await Save(Set(7, StoredRule11(), NewRule())), Throws.TypeOf<InvalidOperationException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_createdActivities, Has.Count.EqualTo(1));
            Assert.That(_lastUpdatedActivity, Is.SameAs(_createdActivities.Single()));
            Assert.That(_lastUpdatedActivity!.Status, Is.EqualTo(ActivityStatus.FailedWithError));
            Assert.That(_lastUpdatedActivity.ErrorMessage, Does.Contain("database is on fire"));
        }
        _repo.Verify(r => r.ClearChangeTracker(), Times.Once);
        _csRepo.Verify(r => r.GetConnectedSystemAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
    }

    #region Audit fields

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_ExistingRuleSentWithoutItsCreatedValues_ReachesTheRepositoryCarryingTheStoredOnesAsync()
    {
        // A copy built from ids carries the defaults; writing it as it came would blank who created the rule and when.
        var copy = StoredRule11();
        copy.CaseSensitive = true;
        copy.Created = DateTime.UtcNow;
        copy.CreatedByType = ActivityInitiatorType.NotSet;
        copy.CreatedById = null;
        copy.CreatedByName = null;

        await Save(Set(7, copy, StoredRule12()));

        var saved = _savedRuleSets.Single().Single().Rules.Single(r => r.Id == 11);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Created, Is.EqualTo(StoredCreated));
            Assert.That(saved.CreatedByType, Is.EqualTo(ActivityInitiatorType.User));
            Assert.That(saved.CreatedById, Is.EqualTo(StoredCreatedById));
            Assert.That(saved.CreatedByName, Is.EqualTo("Alice"));
        }
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_UntouchedRuleInAChangedSet_KeepsItsStoredLastUpdatedValuesAsync()
    {
        var toggled = StoredRule11();
        toggled.CaseSensitive = true;
        var untouched = StoredRule12();
        untouched.LastUpdated = null;
        untouched.LastUpdatedByType = ActivityInitiatorType.NotSet;
        untouched.LastUpdatedById = null;
        untouched.LastUpdatedByName = null;

        await Save(Set(7, toggled, untouched));

        var saved = _savedRuleSets.Single().Single().Rules.Single(r => r.Id == 12);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.LastUpdated, Is.EqualTo(StoredLastUpdated));
            Assert.That(saved.LastUpdatedByType, Is.EqualTo(ActivityInitiatorType.ApiKey));
            Assert.That(saved.LastUpdatedById, Is.EqualTo(StoredLastUpdatedById));
            Assert.That(saved.LastUpdatedByName, Is.EqualTo("Bob"));
        }
    }

    [Test]
    public async Task SaveObjectMatchingRuleSetsAsync_TouchedRule_IsStampedAsUpdatedByTheInitiatorAsync()
    {
        var initiator = new MetaverseObject { Id = Guid.NewGuid(), CachedDisplayName = "Admin User" };
        var toggled = StoredRule11();
        toggled.CaseSensitive = true;

        await _jim.ConnectedSystems.SaveObjectMatchingRuleSetsAsync(3, [Set(7, toggled, StoredRule12())], initiator);

        var saved = _savedRuleSets.Single().Single().Rules.Single(r => r.Id == 11);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.LastUpdated, Is.Not.EqualTo(StoredLastUpdated));
            Assert.That(saved.LastUpdatedById, Is.EqualTo(initiator.Id));
            Assert.That(saved.LastUpdatedByType, Is.EqualTo(ActivityInitiatorType.User));
        }
    }

    #endregion

    #region Helpers

    private Task<ObjectMatchingRuleSetSaveResult> Save(params ObjectMatchingRuleSet[] sets) =>
        _jim.ConnectedSystems.SaveObjectMatchingRuleSetsAsync(3, sets, new MetaverseObject { Id = Guid.NewGuid(), CachedDisplayName = "Admin User" });

    private void AssertNothingWritten()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_createdActivities, Is.Empty, "a refused or empty save records no Activity");
            Assert.That(_savedRuleSets, Is.Empty, "a refused or empty save writes nothing");
        }
    }

    private static ObjectMatchingRuleSet Set(int objectTypeId, params ObjectMatchingRule[] rules) =>
        new() { ConnectedSystemObjectTypeId = objectTypeId, Rules = [.. rules] };

    private static ObjectMatchingRule Rule(int id, int order, int attributeId, int targetId, int? metaverseObjectTypeId = 3) => new()
    {
        Id = id,
        Order = order,
        ConnectedSystemObjectTypeId = null,
        MetaverseObjectTypeId = metaverseObjectTypeId,
        TargetMetaverseAttributeId = targetId,
        Sources = [new ObjectMatchingRuleSource { Id = id == 0 ? 0 : id * 10, Order = 0, ConnectedSystemAttributeId = attributeId }]
    };

    /// <summary>A rule as the portal would send it back, unchanged: employeeId matched to Employee ID.</summary>
    private static ObjectMatchingRule StoredRule11() => Rule(11, 0, 101, 201);

    /// <summary>A rule as the portal would send it back, unchanged: mail matched to Email.</summary>
    private ObjectMatchingRule StoredRule12() => Rule(12, 1, 103, 202, _storedRule12MetaverseObjectTypeId);

    private static ObjectMatchingRule StoredGroupRule21() => Rule(21, 0, 201, 201);

    /// <summary>A rule with no id: employeeId matched to Employee ID but case sensitive, so it differs from every stored rule.</summary>
    private static ObjectMatchingRule NewRule(int attributeId = 101)
    {
        var rule = Rule(0, 0, attributeId, 201);
        rule.CaseSensitive = true;
        return rule;
    }

    private List<ConnectedSystemObjectType> StoredObjectTypes() =>
    [
        new ConnectedSystemObjectType
        {
            Id = 7, Name = "User", ConnectedSystemId = 3,
            Attributes =
            [
                new ConnectedSystemObjectTypeAttribute { Id = 101, Name = "employeeId", Type = AttributeDataType.Text },
                new ConnectedSystemObjectTypeAttribute { Id = 102, Name = "employeeNumber", Type = AttributeDataType.Number },
                new ConnectedSystemObjectTypeAttribute { Id = 103, Name = "mail", Type = AttributeDataType.Text }
            ],
            ObjectMatchingRules = [StoredWithOwner(StoredRule11(), 7), StoredWithOwner(StoredRule12(), 7)]
        },
        new ConnectedSystemObjectType
        {
            Id = 8, Name = "Group", ConnectedSystemId = 3,
            Attributes = [new ConnectedSystemObjectTypeAttribute { Id = 201, Name = "gid", Type = AttributeDataType.Text }],
            ObjectMatchingRules = [StoredWithOwner(StoredGroupRule21(), 8)]
        }
    ];

    private static readonly DateTime StoredCreated = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly DateTime StoredLastUpdated = new(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    private static readonly Guid StoredCreatedById = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid StoredLastUpdatedById = Guid.Parse("22222222-2222-2222-2222-222222222222");

    /// <summary>A stored rule: owned by its Object Type and carrying the audit fields a real stored rule has.</summary>
    private static ObjectMatchingRule StoredWithOwner(ObjectMatchingRule rule, int objectTypeId)
    {
        rule.ConnectedSystemObjectTypeId = objectTypeId;
        rule.Created = StoredCreated;
        rule.CreatedByType = ActivityInitiatorType.User;
        rule.CreatedById = StoredCreatedById;
        rule.CreatedByName = "Alice";
        rule.LastUpdated = StoredLastUpdated;
        rule.LastUpdatedByType = ActivityInitiatorType.ApiKey;
        rule.LastUpdatedById = StoredLastUpdatedById;
        rule.LastUpdatedByName = "Bob";
        return rule;
    }

    private sealed class FakeProtection : ICredentialProtectionService
    {
        private const string Prefix = "$JIM$v1$";

        public string? Protect(string? plainText) =>
            string.IsNullOrEmpty(plainText) ? plainText : Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText));

        public string? Unprotect(string? protectedData) =>
            string.IsNullOrEmpty(protectedData) || !IsProtected(protectedData)
                ? protectedData
                : Encoding.UTF8.GetString(Convert.FromBase64String(protectedData[Prefix.Length..]));

        public bool IsProtected(string? value) =>
            !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);
    }

    #endregion
}
