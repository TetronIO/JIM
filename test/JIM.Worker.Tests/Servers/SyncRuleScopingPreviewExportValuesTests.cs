// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Application.Servers.Preview;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.TestSupport;
using Moq;
using NUnit.Framework;
using SyncRepository = JIM.InMemoryData.SyncRepository;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// What the Configuration Change Preview of an export rule's Scoping Criteria says an identity entering scope would be
/// sent (#3228). A rule that starts covering an account that already exists sends everything it writes that the account
/// does not already hold (#2826, #3214), so the preview must name those values, not only that the identity enters scope.
///
/// The fixture seeds a real in-memory synchronisation repository, so the assertions are about the values the preview
/// engine itself reports for the proposal, not about this adapter's reading of the configuration.
/// </summary>
[TestFixture]
public class SyncRuleScopingPreviewExportValuesTests
{
    private const int RuleId = 42;
    private const int SiblingRuleId = 17;
    private const int SystemId = 5;
    private const int OtherSystemId = 6;
    private const int OtherSystemRuleId = 78;
    private const int CsoTypeId = 9;
    private const int OtherCsoTypeId = 10;
    private const int MvoTypeId = 3;
    private const int CsMailAttributeId = 101;
    private const int CsTitleAttributeId = 102;
    private const int CsDescriptionAttributeId = 103;
    private const int MvDepartmentAttributeId = 201;
    private const int MvEmailAttributeId = 202;
    private const int MvTitleAttributeId = 203;
    private const int MvDescriptionAttributeId = 204;

    private Mock<IRepository> _repo = null!;
    private Mock<IConnectedSystemRepository> _connectedSystemRepo = null!;
    private Mock<IMetaverseRepository> _metaverseRepo = null!;
    private SyncRepository _syncRepo = null!;
    private JimApplication _jim = null!;

    private SyncRule _rule = null!;
    private List<SyncRule> _rules = null!;
    private List<MetaverseObject> _mvos = null!;

    private ConnectedSystemObjectType _csoType = null!;
    private ConnectedSystemObjectTypeAttribute _csMail = null!;
    private ConnectedSystemObjectTypeAttribute _csTitle = null!;
    private ConnectedSystemObjectTypeAttribute _csDescription = null!;
    private MetaverseObjectType _mvoType = null!;
    private MetaverseAttribute _mvDepartment = null!;
    private MetaverseAttribute _mvEmail = null!;
    private MetaverseAttribute _mvTitle = null!;
    private MetaverseAttribute _mvDescription = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();

        _repo = new Mock<IRepository>();
        _connectedSystemRepo = new Mock<IConnectedSystemRepository>();
        _metaverseRepo = new Mock<IMetaverseRepository>();
        _repo.Setup(r => r.ConnectedSystems).Returns(_connectedSystemRepo.Object);
        _repo.Setup(r => r.Metaverse).Returns(_metaverseRepo.Object);
        _repo.Setup(r => r.ServiceSettings).Returns(new InMemoryServiceSettingsRepository());

        _csMail = new ConnectedSystemObjectTypeAttribute { Id = CsMailAttributeId, Name = "mail", Type = AttributeDataType.Text };
        _csTitle = new ConnectedSystemObjectTypeAttribute { Id = CsTitleAttributeId, Name = "title", Type = AttributeDataType.Text };
        _csDescription = new ConnectedSystemObjectTypeAttribute { Id = CsDescriptionAttributeId, Name = "description", Type = AttributeDataType.Text };
        _csoType = new ConnectedSystemObjectType
        {
            Id = CsoTypeId,
            Name = "User",
            ConnectedSystemId = SystemId,
            Attributes = [_csMail, _csTitle, _csDescription]
        };

        _mvDepartment = MetaverseText(MvDepartmentAttributeId, "Department");
        _mvEmail = MetaverseText(MvEmailAttributeId, "Email");
        _mvTitle = MetaverseText(MvTitleAttributeId, "Job Title");
        _mvDescription = MetaverseText(MvDescriptionAttributeId, "Description");
        _mvoType = new MetaverseObjectType
        {
            Id = MvoTypeId,
            Name = "Person",
            Attributes = [_mvDepartment, _mvEmail, _mvTitle, _mvDescription]
        };

        _rule = new SyncRule
        {
            Id = RuleId,
            Name = "Directory Export",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            ConnectedSystemObjectType = _csoType,
            MetaverseObjectTypeId = MvoTypeId,
            MetaverseObjectType = _mvoType,
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ProvisionToConnectedSystem = false,
            CoverageRecordedAt = DateTime.UtcNow.AddDays(-1)
        };
        _rule.AttributeFlowRules.Add(ExportMapping(_rule, 900, _csMail, _mvEmail));
        _rule.AttributeFlowRules.Add(ExportMapping(_rule, 901, _csTitle, _mvTitle));
        ScopeRuleToDepartment(_rule, "Sales");

        _rules = [_rule];
        _mvos = [];

        _syncRepo = new SyncRepository();
        _syncRepo.SeedConnectedSystem(new ConnectedSystem { Id = SystemId, Name = "Directory" });
        _syncRepo.SeedObjectType(_csoType);
        _syncRepo.SeedSyncRule(_rule);

        _connectedSystemRepo.Setup(r => r.GetSyncRuleAsync(RuleId)).ReturnsAsync(() => _rule);
        _connectedSystemRepo.Setup(r => r.GetSyncRulesAsync(SystemId, false, It.IsAny<bool>())).ReturnsAsync(() => _rules);
        _connectedSystemRepo.Setup(r => r.GetSyncRulesAsync()).ReturnsAsync(() => _rules);
        _connectedSystemRepo.Setup(r => r.GetObjectTypeAsync(CsoTypeId)).ReturnsAsync(() => _csoType);
        _metaverseRepo.Setup(r => r.StreamMetaverseObjectsOfType(MvoTypeId)).Returns(() => _mvos.ToAsyncEnumerable());
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(MvoTypeId, It.IsAny<bool>())).ReturnsAsync(() => _mvoType);
        _metaverseRepo.Setup(r => r.GetMetaverseObjectOfTypeCountAsync(MvoTypeId)).ReturnsAsync(() => _mvos.Count);

        _repo.Setup(r => r.Sync).Returns(_syncRepo);

        _jim = new JimApplication(_repo.Object, syncRepository: _syncRepo);
    }

    [TearDown]
    public void TearDown() => _jim?.Dispose();

    [TestCase(false, TestName = "{m}(RuleThatDoesNotProvision)")]
    [TestCase(true, TestName = "{m}(RuleThatProvisions)")]
    public async Task EvaluateDeltasAsync_ExportWideningOntoAnAccountHoldingDifferentValues_ReportsEachValueTheRuleWouldSendAsync(bool provisions)
    {
        _rule.ProvisionToConnectedSystem = provisions;
        var mvo = GivenMvo("Marketing", email: "ada@corp.local", title: "Engineer");
        var account = GivenAccount(mvo, mail: "old@corp.local", title: "Intern");

        var deltas = await EvaluateAsync(WidenedToMarketing());

        var updates = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Count(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope), Is.EqualTo(1));
            Assert.That(updates, Has.Count.EqualTo(2));
            Assert.That(deltas, Has.Count.EqualTo(3));
            var mail = updates.SingleOrDefault(d => d.AttributeName == "mail");
            var title = updates.SingleOrDefault(d => d.AttributeName == "title");
            Assert.That(mail, Is.Not.Null);
            Assert.That(title, Is.Not.Null);
            Assert.That(mail!.OldValue, Is.EqualTo("old@corp.local"));
            Assert.That(mail!.NewValue, Is.EqualTo("ada@corp.local"));
            Assert.That(title!.OldValue, Is.EqualTo("Intern"));
            Assert.That(title!.NewValue, Is.EqualTo("Engineer"));
            Assert.That(updates.Select(d => d.ConnectedSystemObjectId), Is.All.EqualTo(account.Id));
            Assert.That(updates.Select(d => d.ConnectedSystemId), Is.All.EqualTo(SystemId));
            Assert.That(updates.Select(d => d.MetaverseObjectId), Is.All.EqualTo(mvo.Id));
            Assert.That(updates.Select(d => d.ObjectTypeName), Is.All.EqualTo("Person"));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportWideningOntoAnAccountAlreadyHoldingOneOfTheValues_ReportsOnlyTheOtherAsync()
    {
        var mvo = GivenMvo("Marketing", email: "ada@corp.local", title: "Engineer");
        GivenAccount(mvo, mail: "ada@corp.local", title: "Intern");

        var deltas = await EvaluateAsync(WidenedToMarketing());

        var updates = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updates, Has.Count.EqualTo(1));
            Assert.That(updates[0].AttributeName, Is.EqualTo("title"));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportWideningOntoAnAccountAlreadyHoldingEveryValue_ReportsScopeEntryOnlyAsync()
    {
        var mvo = GivenMvo("Marketing", email: "ada@corp.local", title: "Engineer");
        GivenAccount(mvo, mail: "ada@corp.local", title: "Engineer");

        var deltas = await EvaluateAsync(WidenedToMarketing());

        Assert.That(deltas.Select(d => d.TransitionType),
            Is.EqualTo(new[] { ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope }));
    }

    [TestCase(true, ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned, TestName = "{m}(RuleThatProvisions)")]
    [TestCase(false, ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope, TestName = "{m}(RuleThatDoesNotProvision)")]
    public async Task EvaluateDeltasAsync_ExportWideningOntoAnIdentityWithNoAccount_ReportsOnlyTheScopeTransitionAsync(
        bool provisions, ActivityRunProfileExecutionItemSyncOutcomeType expected)
    {
        _rule.ProvisionToConnectedSystem = provisions;
        GivenMvo("Marketing", email: "ada@corp.local", title: "Engineer");

        var deltas = await EvaluateAsync(WidenedToMarketing());

        Assert.That(deltas.Select(d => d.TransitionType), Is.EqualTo(new[] { expected }));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportWideningWhileASiblingRuleOnTheSameSystemHasItsOwnChange_NeverListsTheSiblingsChangeAsync()
    {
        // The engine's answer for an identity carries every rule's entry; only this rule's own would be sent because of the proposal.
        var sibling = new SyncRule
        {
            Id = SiblingRuleId,
            Name = "Descriptions",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            ConnectedSystemObjectType = _csoType,
            MetaverseObjectTypeId = MvoTypeId,
            MetaverseObjectType = _mvoType,
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ProvisionToConnectedSystem = false
        };
        sibling.AttributeFlowRules.Add(ExportMapping(sibling, 910, _csDescription, _mvDescription));
        AddRule(sibling);
        var mvo = GivenMvo("Marketing", email: "ada@corp.local", title: "Engineer", description: "Wants a new description");
        GivenAccount(mvo, mail: "old@corp.local", title: "Engineer", description: "Old description");

        var deltas = await EvaluateAsync(WidenedToMarketing());

        var updates = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updates.Select(d => d.AttributeName), Is.EqualTo(new[] { "mail" }));
            Assert.That(updates.Select(d => d.AttributeName), Does.Not.Contain("description"));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportWideningWhileARuleOnAnotherSystemHasItsOwnChange_NeverListsItAsync()
    {
        var otherRule = GivenRuleOnAnotherSystemWritingTheTitle();
        var mvo = GivenMvo("Marketing", email: "ada@corp.local", title: "Engineer");
        GivenAccount(mvo, mail: "ada@corp.local", title: "Engineer");
        GivenAccountOnAnotherSystem(mvo, otherRule, title: "Stale title");

        var deltas = await EvaluateAsync(WidenedToMarketing());

        Assert.That(deltas.Select(d => d.TransitionType),
            Is.EqualTo(new[] { ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope }));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportWideningOntoMoreAccountsThanOneEngineBatch_ReportsEveryAccountAsync()
    {
        const int identities = 450;
        for (var i = 0; i < identities; i++)
        {
            var mvo = GivenMvo("Marketing", email: $"user{i}@corp.local", title: "Engineer");
            GivenAccount(mvo, mail: $"old{i}@corp.local", title: "Engineer");
        }

        var deltas = await EvaluateAsync(WidenedToMarketing());

        var updates = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Count(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope), Is.EqualTo(identities));
            Assert.That(updates, Has.Count.EqualTo(identities));
            Assert.That(updates.Select(d => d.MetaverseObjectId).Distinct().Count(), Is.EqualTo(identities));
            Assert.That(updates.Select(d => d.NewValue), Is.All.Not.Null);
        }
    }

    [TestCase(false, 0, TestName = "{m}(RuleThatDoesNotProvision)")]
    [TestCase(true, 2, TestName = "{m}(RuleThatProvisions)")]
    public async Task EvaluateDeltasAsync_ExportWideningOntoAnAccountWhoseCreateIsStillPending_ReportsWhatTheEngineAnswersAsync(
        bool provisions, int expectedUpdates)
    {
        _rule.ProvisionToConnectedSystem = provisions;
        var mvo = GivenMvo("Marketing", email: "ada@corp.local", title: "Engineer");
        var account = GivenAccount(mvo, mail: null, title: null);
        account.Status = ConnectedSystemObjectStatus.PendingProvisioning;

        var deltas = await EvaluateAsync(WidenedToMarketing());

        // Not special-cased: what the engine answers for an account not created yet is what is listed. A rule that does not
        // provision stages nothing on such an account, so the scope delta stands alone; one that provisions adds its values to
        // the account being created, and each is listed with nothing held before it.
        var updates = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Count(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope), Is.EqualTo(1));
            Assert.That(updates, Has.Count.EqualTo(expectedUpdates));
            Assert.That(deltas, Has.Count.EqualTo(1 + expectedUpdates));
            Assert.That(updates.Select(d => d.OldValue), Is.All.Null);
            Assert.That(updates.Select(d => d.ConnectedSystemObjectId), Is.All.EqualTo(account.Id));
        }
    }

    #region helpers

    private SyncRuleScopingPreviewAdapter NewAdapter() => new(_jim, new SyncEngine());

    private async Task<List<PreviewDelta>> EvaluateAsync(SyncRuleScopingProposal proposal)
    {
        var context = new PreviewContext
        {
            Surface = ConfigurationChangePreviewSurface.SynchronisationRuleScope,
            ActivityId = Guid.CreateVersion7(),
            TargetId = RuleId,
            ProposedConfiguration = proposal
        };

        var deltas = new List<PreviewDelta>();
        await foreach (var delta in NewAdapter().EvaluateDeltasAsync(context, CancellationToken.None))
            deltas.Add(delta);
        return deltas;
    }

    private static SyncRuleScopingProposal WidenedToMarketing() =>
        new([new SyncRuleScopingCriteriaGroupProposal(SearchGroupType.Any,
        [
            new SyncRuleScopingCriterionProposal(MvDepartmentAttributeId, null, SearchComparisonType.Equals, StringValue: "Sales"),
            new SyncRuleScopingCriterionProposal(MvDepartmentAttributeId, null, SearchComparisonType.Equals, StringValue: "Marketing")
        ], [])]);

    private void ScopeRuleToDepartment(SyncRule rule, string department)
    {
        var group = new SyncRuleScopingCriteriaGroup { Type = SearchGroupType.All };
        group.Criteria.Add(new SyncRuleScopingCriteria
        {
            MetaverseAttribute = _mvDepartment,
            MetaverseAttributeId = MvDepartmentAttributeId,
            ComparisonType = SearchComparisonType.Equals,
            StringValue = department
        });
        rule.ObjectScopingCriteriaGroups.Add(group);
    }

    private void AddRule(SyncRule rule)
    {
        _rules.Add(rule);
        _syncRepo.SeedSyncRule(rule);
    }

    private static MetaverseAttribute MetaverseText(int id, string name) => new()
    {
        Id = id,
        Name = name,
        Type = AttributeDataType.Text,
        AttributePlurality = AttributePlurality.SingleValued
    };

    private static SyncRuleMapping ExportMapping(SyncRule rule, int id, ConnectedSystemObjectTypeAttribute target, MetaverseAttribute source)
    {
        var mapping = new SyncRuleMapping
        {
            Id = id,
            SyncRule = rule,
            SyncRuleId = rule.Id,
            TargetConnectedSystemAttribute = target,
            TargetConnectedSystemAttributeId = target.Id
        };
        mapping.Sources.Add(new SyncRuleMappingSource
        {
            Id = id,
            Order = 1,
            MetaverseAttribute = source,
            MetaverseAttributeId = source.Id
        });
        return mapping;
    }

    private MetaverseObject GivenMvo(string department, string email, string title, string? description = null)
    {
        var mvo = new MetaverseObject { Id = Guid.CreateVersion7(), Type = _mvoType };
        AddValue(mvo, _mvDepartment, department);
        AddValue(mvo, _mvEmail, email);
        AddValue(mvo, _mvTitle, title);
        if (description != null)
            AddValue(mvo, _mvDescription, description);
        _mvos.Add(mvo);
        _syncRepo.SeedMetaverseObject(mvo);
        return mvo;
    }

    private ConnectedSystemObject GivenAccount(MetaverseObject mvo, string? mail, string? title, string? description = null)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.CreateVersion7(),
            ConnectedSystemId = SystemId,
            TypeId = CsoTypeId,
            Type = _csoType,
            Status = ConnectedSystemObjectStatus.Normal,
            MetaverseObjectId = mvo.Id,
            MetaverseObject = mvo,
            JoinType = ConnectedSystemObjectJoinType.Joined
        };
        if (mail != null)
            AddValue(cso, _csMail, mail);
        if (title != null)
            AddValue(cso, _csTitle, title);
        if (description != null)
            AddValue(cso, _csDescription, description);

        mvo.ConnectedSystemObjects.Add(cso);
        _syncRepo.SeedConnectedSystemObject(cso);
        return cso;
    }

    private SyncRule GivenRuleOnAnotherSystemWritingTheTitle()
    {
        var otherTitle = new ConnectedSystemObjectTypeAttribute { Id = 301, Name = "jobTitle", Type = AttributeDataType.Text };
        var otherType = new ConnectedSystemObjectType
        {
            Id = OtherCsoTypeId,
            Name = "Person",
            ConnectedSystemId = OtherSystemId,
            Attributes = [otherTitle]
        };
        _syncRepo.SeedConnectedSystem(new ConnectedSystem { Id = OtherSystemId, Name = "Other directory" });
        _syncRepo.SeedObjectType(otherType);

        var otherRule = new SyncRule
        {
            Id = OtherSystemRuleId,
            Name = "Other Export",
            ConnectedSystemId = OtherSystemId,
            ConnectedSystemObjectTypeId = OtherCsoTypeId,
            ConnectedSystemObjectType = otherType,
            MetaverseObjectTypeId = MvoTypeId,
            MetaverseObjectType = _mvoType,
            Direction = SyncRuleDirection.Export,
            Enabled = true,
            ProvisionToConnectedSystem = false,
            CoverageRecordedAt = DateTime.UtcNow.AddDays(-1)
        };
        otherRule.AttributeFlowRules.Add(ExportMapping(otherRule, 920, otherTitle, _mvTitle));
        AddRule(otherRule);
        _connectedSystemRepo.Setup(r => r.GetSyncRulesAsync(OtherSystemId, false, It.IsAny<bool>())).ReturnsAsync(() => _rules);
        return otherRule;
    }

    private void GivenAccountOnAnotherSystem(MetaverseObject mvo, SyncRule otherRule, string title)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.CreateVersion7(),
            ConnectedSystemId = OtherSystemId,
            TypeId = OtherCsoTypeId,
            Type = otherRule.ConnectedSystemObjectType,
            Status = ConnectedSystemObjectStatus.Normal,
            MetaverseObjectId = mvo.Id,
            MetaverseObject = mvo,
            JoinType = ConnectedSystemObjectJoinType.Joined
        };
        var attribute = otherRule.ConnectedSystemObjectType!.Attributes.Single();
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.CreateVersion7(),
            ConnectedSystemObject = cso,
            Attribute = attribute,
            AttributeId = attribute.Id,
            StringValue = title
        });
        mvo.ConnectedSystemObjects.Add(cso);
        _syncRepo.SeedConnectedSystemObject(cso);
    }

    private static void AddValue(MetaverseObject mvo, MetaverseAttribute attribute, string value) =>
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.CreateVersion7(),
            MetaverseObject = mvo,
            Attribute = attribute,
            AttributeId = attribute.Id,
            StringValue = value
        });

    private static void AddValue(ConnectedSystemObject cso, ConnectedSystemObjectTypeAttribute attribute, string value) =>
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.CreateVersion7(),
            ConnectedSystemObject = cso,
            Attribute = attribute,
            AttributeId = attribute.Id,
            StringValue = value
        });

    #endregion
}
