// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application;
using JIM.Application.Servers;
using JIM.Application.Servers.Preview;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Core.DTOs;
using JIM.Models.Enums;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Search;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using Moq;
using NUnit.Framework;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// The G1 adapter (#1436): what changing a Synchronisation Rule's Scoping Criteria would do to the objects it
/// manages.
///
/// The failures worth testing are the ones that would mislead an administrator into approving a disconnection
/// wave. Reporting no impact from a narrowing that disconnects thousands of joined objects is the worst. Counting
/// a departure that would not actually happen is the next worst: an import rule's scope exit only bites when the
/// object leaves the scope of EVERY import rule carrying criteria, so a narrowing beside a criteria-less sibling
/// rule takes nothing out of scope at all, and a confident count there is a lie about a change that does nothing.
/// </summary>
[TestFixture]
public class SyncRuleScopingPreviewAdapterTests
{
    private const int RuleId = 42;
    private const int SiblingRuleId = 17;
    private const int SystemId = 5;
    private const int CsoTypeId = 9;
    private const int MvoTypeId = 3;
    private const int CsoDeptAttributeId = 101;
    private const int MvoDeptAttributeId = 201;

    private Mock<IRepository> _repo = null!;
    private Mock<IConnectedSystemRepository> _connectedSystemRepo = null!;
    private Mock<IMetaverseRepository> _metaverseRepo = null!;
    private JimApplication _jim = null!;

    private SyncRule _rule = null!;
    private List<SyncRule> _rules = null!;
    private List<ConnectedSystemObject> _csos = null!;
    private List<MetaverseObject> _mvos = null!;
    private List<MetaverseObjectDisconnectionCandidate> _disconnectionCandidates = null!;

    private ConnectedSystemObjectType _csoType = null!;
    private ConnectedSystemObjectTypeAttribute _csoDeptAttribute = null!;
    private MetaverseObjectType _mvoType = null!;
    private MetaverseAttribute _mvoDeptAttribute = null!;

    [SetUp]
    public void SetUp()
    {
        TestUtilities.SetEnvironmentVariables();

        _repo = new Mock<IRepository>();
        _connectedSystemRepo = new Mock<IConnectedSystemRepository>();
        _metaverseRepo = new Mock<IMetaverseRepository>();
        _repo.Setup(r => r.ConnectedSystems).Returns(_connectedSystemRepo.Object);
        _repo.Setup(r => r.Metaverse).Returns(_metaverseRepo.Object);

        _csoDeptAttribute = new ConnectedSystemObjectTypeAttribute { Id = CsoDeptAttributeId, Name = "department", Type = AttributeDataType.Text };
        _csoType = new ConnectedSystemObjectType { Id = CsoTypeId, Name = "User", Attributes = [_csoDeptAttribute] };
        _mvoDeptAttribute = new MetaverseAttribute
        {
            Id = MvoDeptAttributeId,
            Name = "Department",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        };
        _mvoType = new MetaverseObjectType { Id = MvoTypeId, Name = "Person", Attributes = [_mvoDeptAttribute] };

        _rule = new SyncRule
        {
            Id = RuleId,
            Name = "HR Import",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            ConnectedSystemObjectType = _csoType,
            MetaverseObjectTypeId = MvoTypeId,
            MetaverseObjectType = _mvoType,
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect
        };
        _rules = [_rule];
        _csos = [];
        _mvos = [];
        _disconnectionCandidates = [];

        _connectedSystemRepo.Setup(r => r.GetSyncRuleAsync(RuleId)).ReturnsAsync(() => _rule);
        _connectedSystemRepo.Setup(r => r.GetSyncRulesAsync(SystemId, false, It.IsAny<bool>())).ReturnsAsync(() => _rules);
        _connectedSystemRepo.Setup(r => r.StreamConnectedSystemObjectsOfType(SystemId, CsoTypeId)).Returns(() => _csos.ToAsyncEnumerable());
        _connectedSystemRepo.Setup(r => r.GetConnectedSystemObjectCountOfTypeAsync(SystemId, CsoTypeId)).ReturnsAsync(() => _csos.Count);
        _connectedSystemRepo.Setup(r => r.GetObjectTypeAsync(CsoTypeId)).ReturnsAsync(() => _csoType);
        _metaverseRepo.Setup(r => r.StreamMetaverseObjectsOfType(MvoTypeId)).Returns(() => _mvos.ToAsyncEnumerable());
        _metaverseRepo.Setup(r => r.GetMetaverseObjectTypeAsync(MvoTypeId, It.IsAny<bool>())).ReturnsAsync(() => _mvoType);
        _metaverseRepo.Setup(r => r.GetMetaverseObjectOfTypeCountAsync(MvoTypeId)).ReturnsAsync(() => _mvos.Count);
        _metaverseRepo.Setup(r => r.GetMetaverseObjectDisconnectionCandidatesAsync(It.IsAny<IReadOnlyCollection<Guid>>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids) => _disconnectionCandidates.Where(c => ids.Contains(c.Id)).ToList());

        // An export rule only has a say over the accounts it covered or manages (#3170): by default the rule under edit has
        // covered every account asked about. A test that arranges coverage itself replaces this.
        var coverageRepo = new Mock<ISyncRepository>();
        coverageRepo.Setup(r => r.GetExportRuleCoveragesAsync(It.IsAny<IReadOnlyCollection<Guid>>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids) => ids.ToDictionary(id => id, _ => new HashSet<int> { RuleId }));
        // The import rules that can hold a join an export rule's Disconnect would break (#3170) are read from the same store.
        coverageRepo.Setup(r => r.GetSyncRulesAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(() => _rules);
        // An identity entering an export rule's scope with an account is put to the preview engine (#3228). This fixture's
        // repository is a stub that holds no accounts' values, so the engine finds nothing to answer with; the values it
        // reports are asserted in SyncRuleScopingPreviewExportValuesTests, which runs the engine over a real repository.
        coverageRepo.Setup(r => r.GetAllSyncRulesAsync(It.IsAny<bool>())).ReturnsAsync(() => _rules);
        coverageRepo.Setup(r => r.GetMetaverseObjectsByIdsNoTrackingAsync(It.IsAny<IEnumerable<Guid>>())).ReturnsAsync([]);
        coverageRepo.Setup(r => r.GetConnectorDefinitionNamesAsync(It.IsAny<IReadOnlyCollection<int>>())).ReturnsAsync([]);
        _repo.Setup(r => r.Sync).Returns(coverageRepo.Object);

        _jim = new JimApplication(_repo.Object, syncRepository: coverageRepo.Object);
    }

    [TearDown]
    public void TearDown() => _jim?.Dispose();

    // ── Validation ───────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task ValidateAsync_ProposalMatchesStoredScope_ReportsNothingChangesAsync()
    {
        GivenRuleScopedToSales(_rule);

        var findings = await NewAdapter().ValidateAsync(Context(SyncRuleScopingProposal.FromCurrentScope(_rule)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(findings, Has.Count.EqualTo(1));
            Assert.That(findings[0].Severity, Is.EqualTo(PreviewValidationSeverity.Information));
            Assert.That(findings[0].Message, Does.Contain("no object").IgnoreCase);
        }
    }

    [Test]
    public async Task ValidateAsync_ScopeRemovedEntirely_WarnsTheRuleWouldCoverEverythingAsync()
    {
        // Deleting the last criterion is one click and reads as tidying up, but it hands the rule every object of
        // its type: the widest change the Scope tab can make, and the one least likely to look like a change.
        GivenRuleScopedToSales(_rule);

        var findings = await NewAdapter().ValidateAsync(Context(new SyncRuleScopingProposal([])));

        Assert.That(findings.Any(f => f.Severity == PreviewValidationSeverity.Warning
            && f.Message.Contains("every", StringComparison.OrdinalIgnoreCase)), Is.True,
            "removing all Scoping Criteria must be called out as covering every object of the type");
    }

    [Test]
    public async Task ValidateAsync_ImportRuleBesideACriteriaLessSibling_WarnsNothingCanLeaveScopeAsync()
    {
        // The engine's scope-exit path only fires when an object is out of scope of every import rule carrying
        // criteria. A criteria-less sibling is in scope for everything, so narrowing this rule disconnects nobody,
        // and a preview that counted departures here would be confidently wrong.
        GivenRuleScopedToSales(_rule);
        _rules.Add(new SyncRule
        {
            Id = SiblingRuleId,
            Name = "Catch-all Import",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId,
            Direction = SyncRuleDirection.Import,
            Enabled = true
        });

        var findings = await NewAdapter().ValidateAsync(Context(ProposalScopedTo("Marketing")));

        Assert.That(findings.Any(f => f.Severity == PreviewValidationSeverity.Warning
            && f.Message.Contains("Catch-all Import", StringComparison.Ordinal)), Is.True,
            "the warning must name the sibling rule that keeps every object in scope");
    }

    [Test]
    public async Task ValidateAsync_DisabledRule_SaysTheCountsDescribeALaterRunAsync()
    {
        GivenRuleScopedToSales(_rule);
        _rule.Enabled = false;

        var findings = await NewAdapter().ValidateAsync(Context(ProposalScopedTo("Marketing")));

        Assert.That(findings.Any(f => f.Severity == PreviewValidationSeverity.Information
            && f.Message.Contains("disabled", StringComparison.OrdinalIgnoreCase)), Is.True);
    }

    [Test]
    public async Task ValidateAsync_CriterionNamingAnAttributeOfTheWrongSide_IsAnErrorAsync()
    {
        // An import rule reads Connected System attributes; a Metaverse Attribute on one can never be evaluated,
        // so the criterion would silently contribute nothing rather than narrowing anything.
        GivenRuleScopedToSales(_rule);
        var proposal = new SyncRuleScopingProposal([
            new SyncRuleScopingCriteriaGroupProposal(SearchGroupType.All,
                [new SyncRuleScopingCriterionProposal(MvoDeptAttributeId, null, SearchComparisonType.Equals, StringValue: "Sales")], [])
        ]);

        var findings = await NewAdapter().ValidateAsync(Context(proposal));

        Assert.That(findings.Any(f => f.Severity == PreviewValidationSeverity.Blocking), Is.True);
    }

    // ── Import: leaving scope ────────────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task EvaluateDeltasAsync_NarrowingDisconnectsAJoinedObject_ReportsTheDisconnectionAsync()
    {
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
    }

    [Test]
    public async Task EvaluateDeltasAsync_NarrowingAProvisionedObjectOutOfScope_ReportsTheScopeExitWithoutADisconnectionAsync()
    {
        // Synchronisation Rules are isolated (#2021): an export rule made this join, so leaving the import rule's scope
        // keeps it, whatever the import rule's Out-of-Scope Action, and no identity becomes deletable.
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales").RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, null, DateTime.UtcNow);

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallOutOfScope));
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_NarrowingWithRemainJoined_ReportsTheScopeExitWithoutADisconnectionAsync()
    {
        // The object stops receiving Attribute Flow but keeps its join, which is a real consequence and a
        // materially different one: nothing is recalled from the Metaverse and no identity becomes deletable.
        GivenRuleScopedToSales(_rule);
        _rule.InboundOutOfScopeAction = InboundOutOfScopeAction.RemainJoined;
        GivenJoinedCso("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallOutOfScope));
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_NarrowingAnUnjoinedObjectOutOfScope_ReportsAScopeExitOnlyAsync()
    {
        // An unjoined object leaving scope costs JIM nothing; it was never going to be anything but a projection
        // candidate. Counting it beside the disconnections would inflate the destructive headline.
        GivenRuleScopedToSales(_rule);
        GivenUnjoinedCso("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas, Has.Count.EqualTo(1));
            Assert.That(deltas[0].TransitionType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallOutOfScope));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ObjectInScopeUnderBothScopes_YieldsNoDeltaAsync()
    {
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales");

        // Widening to "Sales or Marketing" leaves the Sales object exactly where it was.
        var deltas = await EvaluateAsync(ProposalScopedToAnyOf("Sales", "Marketing"));

        Assert.That(deltas, Is.Empty);
    }

    [Test]
    public async Task EvaluateDeltasAsync_CriteriaLessSiblingKeepsEverythingInScope_ReportsNoDisconnectionsAsync()
    {
        // The counterpart to the validation warning: the honesty has to hold in the numbers too, not just in the
        // findings, or the count states a disconnection wave the next synchronisation would never perform.
        GivenRuleScopedToSales(_rule);
        _rules.Add(new SyncRule
        {
            Id = SiblingRuleId,
            Name = "Catch-all Import",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId,
            Direction = SyncRuleDirection.Import,
            Enabled = true
        });
        GivenJoinedCso("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
    }

    [Test]
    public async Task EvaluateDeltasAsync_JoinedObjectLeavesTheRuleWhileASiblingCoversIt_ReportsTheScopeExitWithoutADisconnectionAsync()
    {
        // Each rule's Out-of-Scope Action applies when the object leaves that rule (#2821): under Disconnect the values
        // this rule contributed are handed to the rules that still cover the object, and the join stays. A real change
        // to what the Metaverse Object holds, so it is counted, but never as a disconnection.
        GivenRuleScopedToSales(_rule);
        GivenRuleFlowsDepartment();
        GivenCatchAllSibling();
        GivenJoinedCso("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallOutOfScope));
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_JoinedObjectLeavesARemainJoinedRuleWhileASiblingCoversIt_ReportsNothingAsync()
    {
        // Remain Joined keeps the departed rule's values (#2821), so with the join kept too nothing changes.
        GivenRuleScopedToSales(_rule);
        GivenRuleFlowsDepartment();
        _rule.InboundOutOfScopeAction = InboundOutOfScopeAction.RemainJoined;
        GivenCatchAllSibling();
        GivenJoinedCso("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EvaluateDeltasAsync_ObjectLeavesTheLastRuleAndARemainJoinedSiblingNeverHeldIt_ReportsTheDisconnectionAsync(bool siblingFirst)
    {
        // #2823: the object leaves the last import rule covering it. The rules that held it decide: here only this rule,
        // whose value the Metaverse Object holds (the join predates recording which rule made it), so its Disconnect
        // applies even though a sibling, which never held the object, says Remain Joined. The object is streamed without
        // its Metaverse Object's values, as the database stream reads it, so the adapter must read who held it.
        GivenRuleScopedToSales(_rule);
        GivenRuleFlowsDepartment();
        var sibling = new SyncRule
        {
            Id = SiblingRuleId,
            Name = "Engineering Import",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId,
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            InboundOutOfScopeAction = InboundOutOfScopeAction.RemainJoined
        };
        var engineering = new SyncRuleScopingCriteriaGroup { Type = SearchGroupType.All };
        engineering.Criteria.Add(new SyncRuleScopingCriteria
        {
            ConnectedSystemAttribute = _csoDeptAttribute,
            ConnectedSystemAttributeId = CsoDeptAttributeId,
            ComparisonType = SearchComparisonType.Equals,
            StringValue = "Engineering"
        });
        sibling.ObjectScopingCriteriaGroups.Add(engineering);
        if (siblingFirst)
            _rules.Insert(0, sibling);
        else
            _rules.Add(sibling);

        var cso = GivenJoinedCso("Sales");
        cso.JoinSyncRuleId = null;
        var mvo = cso.MetaverseObject!;
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            AttributeId = MvoDeptAttributeId,
            Attribute = _mvoDeptAttribute,
            StringValue = "Sales",
            ContributedBySyncRuleId = RuleId,
            ContributedBySystemId = SystemId
        });
        cso.MetaverseObject = null;
        _metaverseRepo.Setup(r => r.GetMetaverseObjectsByIdsNoTrackingAsync(It.IsAny<IEnumerable<Guid>>()))
            .ReturnsAsync((IEnumerable<Guid> ids) => _mvos.Where(m => ids.Contains(m.Id)).ToList());

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
    }

    // ── Downstream ───────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task EvaluateDeltasAsync_DisconnectionLeavesItsIdentityWithNoConnectors_ReportsDeletionEligibilityAsync()
    {
        GivenRuleScopedToSales(_rule);
        var cso = GivenJoinedCso("Sales");
        GivenIdentityWouldBecomeDeletionEligible(cso.MetaverseObjectId!.Value);

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldBecomeDeletionEligible));
    }

    // ── Counts ───────────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task CreateImpactCounterAsync_FedItsOwnDeltas_CountsAsCountImpactAsyncDoesAsync()
    {
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales");
        GivenJoinedCso("Sales");

        await PreviewImpactCounterEquivalence.AssertCountsFromItsOwnDeltasAsync(NewAdapter(), Context(ProposalScopedTo("Marketing")));
    }

    [Test]
    public async Task CountImpactAsync_TwoObjectsLeavingScope_CountsBothUnderTheirTransitionAsync()
    {
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales");
        GivenJoinedCso("Sales");

        var counts = await NewAdapter().CountImpactAsync(Context(ProposalScopedTo("Marketing")));

        var disconnections = counts.SingleOrDefault(c =>
            c.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject);
        Assert.That(disconnections, Is.Not.Null);
        Assert.That(disconnections!.ObjectCount, Is.EqualTo(2));
    }

    [Test]
    public async Task CountImpactAsync_ProposalMatchesStoredScope_CountsNothingAsync()
    {
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales");

        var counts = await NewAdapter().CountImpactAsync(Context(SyncRuleScopingProposal.FromCurrentScope(_rule)));

        Assert.That(counts, Is.Empty);
    }

    [Test]
    public async Task EstimateCostAsync_CountsThePopulationTheWalkWouldRead()
    {
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales");
        GivenUnjoinedCso("Engineering");

        var estimate = await NewAdapter().EstimateCostAsync(Context(ProposalScopedTo("Marketing")));

        Assert.That(estimate.AffectedObjects, Is.EqualTo(2),
            "the walk reads every object of the type, joined or not, because a widening projects the unjoined ones");
    }

    [Test]
    public async Task EstimateCostAsync_ProposalMatchesStoredScope_IsZeroAsync()
    {
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales");

        var estimate = await NewAdapter().EstimateCostAsync(Context(SyncRuleScopingProposal.FromCurrentScope(_rule)));

        Assert.That(estimate.AffectedObjects, Is.EqualTo(0));
    }

    // ── Export ───────────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingWithDeleteAction_ReportsADeleteExportAsync()
    {
        // The destructive headline for an export rule: objects leaving scope are removed from the target system.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        GivenMvoWithTargetObject("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingWithDisableAction_ReportsADisableExportAsync()
    {
        // #2085: objects leaving scope are disabled and kept, and the preview says so rather than "removed".
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disable;
        GivenMvoWithTargetObject("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDisableExport));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingWhileASiblingExportRuleCoversTheIdentity_ReportsAScopeExitWithoutDeprovisioningAsync()
    {
        // Another export rule on the same system and Object Type still covers the identity, so it takes the account over
        // and nothing is deleted (#2822); the edited rule's change is a scope exit only.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        _rules.Add(new SyncRule
        {
            Id = SiblingRuleId,
            Name = "Catch-all Export",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId,
            Direction = SyncRuleDirection.Export,
            Enabled = true
        });
        GivenMvoWithTargetObject("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope));
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport)
                    .And.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheManagingRuleWhileOnlyARuleThatDoesNotProvisionCovers_ReportsTheDeleteAsync()
    {
        // #2826: the edited rule manages the account, and a rule that does not provision cannot keep it.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        _rules.Add(AddOnSibling());
        var mvo = GivenMvoWithTargetObject("Sales");
        mvo.ConnectedSystemObjects.Single().RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, _rule, DateTime.UtcNow);

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleOnAnAccountAnotherRuleManages_ReportsAScopeExitOnlyAsync()
    {
        // #2826: the edited rule only adds attributes to an account the sibling manages, so its Delete never applies.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        var manager = AddOnSibling();
        manager.ProvisionToConnectedSystem = true;
        GivenRuleScopedToSales(manager);
        manager.ObjectScopingCriteriaGroups.Single().Criteria.Single().StringValue = "Nobody";
        _rules.Add(manager);
        var mvo = GivenMvoWithTargetObject("Sales");
        mvo.ConnectedSystemObjects.Single().RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, manager, DateTime.UtcNow);

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport));
        }
    }

    [TestCase(OutboundOutOfScopeAction.RecallValues, true, ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
        TestName = "EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleSetToRecallThatCoveredTheAccount_ReportsTheRecallAsync")]
    [TestCase(OutboundOutOfScopeAction.LeaveValues, true, ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope,
        TestName = "EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleSetToLeave_ReportsAScopeExitOnlyAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, false, ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope,
        TestName = "EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleThatNeverCoveredTheAccount_ReportsAScopeExitOnlyAsync")]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleOnAnAccountThatStays_ReportsWhatHappensToItsValuesAsync(
        OutboundOutOfScopeAction action, bool coverageRecorded, ActivityRunProfileExecutionItemSyncOutcomeType expected)
    {
        // #2826: an add-on rule set to Recall its values clears what it wrote from an account it stops covering, but only one
        // its coverage record lists.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundOutOfScopeAction = action;
        _rule.CoverageRecordedAt = DateTime.UtcNow;
        _rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 2,
            SyncRuleId = RuleId,
            TargetConnectedSystemAttribute = _csoDeptAttribute,
            TargetConnectedSystemAttributeId = CsoDeptAttributeId
        });
        var manager = AddOnSibling();
        manager.ProvisionToConnectedSystem = true;
        _rules.Add(manager);
        var mvo = GivenMvoWithTargetObject("Sales");
        var account = mvo.ConnectedSystemObjects.Single();
        account.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, manager, DateTime.UtcNow);
        var syncRepo = new Mock<ISyncRepository>();
        syncRepo.Setup(r => r.GetExportRuleCoveragesAsync(It.IsAny<IReadOnlyCollection<Guid>>()))
            .ReturnsAsync(() => coverageRecorded ? new Dictionary<Guid, HashSet<int>> { [account.Id] = [RuleId] } : []);
        _repo.Setup(r => r.Sync).Returns(syncRepo.Object);

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType), Is.EqualTo(new[] { expected }));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleSetToLeaveValuesWithAChangeQueued_ReportsTheQueuedChangeAsWithdrawnAsync()
    {
        // #3192: a rule that stops covering an account another rule keeps has what it queued withdrawn, under either Out-of-Scope Action.
        var account = GivenAddOnRuleThatCoveredAnAccountThatStays(OutboundOutOfScopeAction.LeaveValues);
        GivenQueuedChanges(account, QueuedChange(RuleId, "Queued value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        var withdrawn = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope));
            Assert.That(withdrawn.Select(d => (d.ConnectedSystemObjectId, d.OldValue)),
                Is.EqualTo(new[] { ((Guid?)account.Id, (string?)"Queued value") }));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleSetToRecallWhoseClearReplacesTheQueuedChange_ReportsTheRecallAndNoWithdrawalAsync()
    {
        // The rule's own clear replaces the queued change in the merge, so the change is superseded, not withdrawn.
        var account = GivenAddOnRuleThatCoveredAnAccountThatStays(OutboundOutOfScopeAction.RecallValues);
        GivenAccountHolds(account, _csoDeptAttribute);
        GivenQueuedChanges(account, QueuedChange(RuleId, "Queued value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleSetToRecallWithAFirstTimeValueQueuedTheAccountDoesNotHold_ReportsTheQueuedChangeAsWithdrawnAsync()
    {
        // Recall never clears what the account does not hold, so nothing replaces the queued first-time value and it is withdrawn.
        var account = GivenAddOnRuleThatCoveredAnAccountThatStays(OutboundOutOfScopeAction.RecallValues);
        GivenAccountHolds(account);
        GivenQueuedChanges(account, QueuedChange(RuleId, "First value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        var withdrawn = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        Assert.That(withdrawn.Select(d => (d.ConnectedSystemObjectId, d.OldValue)),
            Is.EqualTo(new[] { ((Guid?)account.Id, (string?)"First value") }));
    }

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "EvaluateDeltasAsync_ExportNarrowingWithAnotherRulesChangeQueuedUnderLeave_NeverReportsItAsWithdrawnAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "EvaluateDeltasAsync_ExportNarrowingWithAnotherRulesChangeQueuedUnderRecall_NeverReportsItAsWithdrawnAsync")]
    public async Task EvaluateDeltasAsync_ExportNarrowingWithAnotherRulesChangeQueued_NeverReportsItAsWithdrawnAsync(OutboundOutOfScopeAction action)
    {
        var account = GivenAddOnRuleThatCoveredAnAccountThatStays(action);
        GivenAccountHolds(account);
        GivenQueuedChanges(account, QueuedChange(SiblingRuleId, "Another rule's value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleThatNeverCoveredTheAccount_DoesNotReportItsQueuedChangesAsWithdrawnAsync()
    {
        // The run withdraws only for a rule that covered the account; one that never did has no say over it.
        var account = GivenAddOnRuleThatCoveredAnAccountThatStays(OutboundOutOfScopeAction.LeaveValues, coverageRecorded: false);
        GivenQueuedChanges(account, QueuedChange(RuleId, "Queued value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheManagingRuleHandingTheAccountOver_ReportsTheQueuedChangeAsWithdrawnAsync()
    {
        // A hand-over withdraws what the managing rule queued, whether or not its coverage record lists the account.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundOutOfScopeAction = OutboundOutOfScopeAction.LeaveValues;
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        var successor = AddOnSibling();
        successor.ProvisionToConnectedSystem = true;
        _rules.Add(successor);
        var account = GivenMvoWithTargetObject("Sales").ConnectedSystemObjects.Single();
        account.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, _rule, DateTime.UtcNow);
        var syncRepo = new Mock<ISyncRepository>();
        syncRepo.Setup(r => r.GetExportRuleCoveragesAsync(It.IsAny<IReadOnlyCollection<Guid>>())).ReturnsAsync(() => []);
        _repo.Setup(r => r.Sync).Returns(syncRepo.Object);
        GivenQueuedChanges(account, QueuedChange(RuleId, "Queued value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn)
            .Select(d => d.OldValue), Is.EqualTo(new[] { "Queued value" }));
    }

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleSetToLeaveWhileTheAccountIsAnUnsentCreate_ReportsTheRulesValueAsWithdrawnAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleSetToRecallWhileTheAccountIsAnUnsentCreate_ReportsTheRulesValueAsWithdrawnAndNoRecallAsync")]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleWhileTheAccountIsAnUnsentCreate_ReportsTheRulesValueAsWithdrawnAsync(OutboundOutOfScopeAction action)
    {
        // #3195: an account not created yet is Pending Provisioning, and the run withdraws the rule's value from its Create. It
        // clears nothing (the account holds nothing), so the preview reports no recall.
        var account = GivenAddOnRuleThatCoveredAnAccountThatStays(action);
        account.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        GivenAccountHolds(account);
        GivenPendingExport(account, PendingExportChangeType.Create, SiblingRuleId,
            QueuedChange(RuleId, "Add-on value"), QueuedChange(SiblingRuleId, "Creating rule's value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        var withdrawn = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(withdrawn.Select(d => (d.ConnectedSystemObjectId, d.OldValue)), Is.EqualTo(new[] { ((Guid?)account.Id, (string?)"Add-on value") }));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleWhileTheAccountIsAnUnsentCreate_ReportsNoWithdrawalAsync()
    {
        // The Create cannot create the account without what its creating rule writes, so nothing is withdrawn from it.
        var account = GivenAddOnRuleThatCoveredAnAccountThatStays(OutboundOutOfScopeAction.LeaveValues);
        account.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        GivenPendingExport(account, PendingExportChangeType.Create, RuleId,
            QueuedChange(RuleId, "Creating rule's value"), QueuedChange(SiblingRuleId, "Other value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheManagingRuleWhileAProvisioningRuleCovers_ReportsTheHandOverNamingTheCoveringRuleAsync()
    {
        var account = GivenCreatingRuleThatAProvisioningRuleWouldTakeTheAccountOverFrom(OutboundOutOfScopeAction.LeaveValues);
        account.Status = ConnectedSystemObjectStatus.Normal;

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        var handOver = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handOver, Has.Count.EqualTo(1));
            Assert.That(handOver[0].SyncRuleId, Is.EqualTo(SiblingRuleId));
            Assert.That(handOver[0].SyncRuleName, Is.EqualTo("Manager Attributes"));
            Assert.That(handOver[0].OldValue, Is.EqualTo(_rule.Name));
            Assert.That(handOver[0].NewValue, Is.EqualTo("Manager Attributes"));
            Assert.That(handOver[0].ConnectedSystemObjectId, Is.EqualTo(account.Id));
            Assert.That(handOver[0].ConnectedSystemId, Is.EqualTo(SystemId));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheManagingRuleWhileTwoProvisioningRulesCover_NamesTheRuleTheRunHandsTheAccountToAsync()
    {
        // The run hands the account to its group's lead, the first provisioning rule by id (SyncEngine.PlanExportGroups), so the
        // preview must name that rule whatever order the Connected System's rules are read in.
        var account = GivenCreatingRuleThatAProvisioningRuleWouldTakeTheAccountOverFrom(OutboundOutOfScopeAction.LeaveValues);
        account.Status = ConnectedSystemObjectStatus.Normal;
        var laterRule = AddOnSibling();
        laterRule.Id = SiblingRuleId + 1;
        laterRule.Name = "Later Provisioning Rule";
        laterRule.ProvisionToConnectedSystem = true;
        _rules.Insert(0, laterRule);

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        var handOver = deltas.Single(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule);
        Assert.That(handOver.SyncRuleId, Is.EqualTo(SiblingRuleId));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheManagingRuleSetToRecallWhileAProvisioningRuleCovers_ReportsTheRecallThenTheHandOverAsync()
    {
        var account = GivenCreatingRuleThatAProvisioningRuleWouldTakeTheAccountOverFrom(OutboundOutOfScopeAction.RecallValues);
        account.Status = ConnectedSystemObjectStatus.Normal;
        GivenRuleUnderEditWritesDepartment();

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Is.EqualTo(new[]
            {
                ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
                ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule
            }));
            Assert.That(deltas.Last().SyncRuleId, Is.EqualTo(SiblingRuleId));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleOnAnAccountAnotherRuleManages_NamesNoRuleOnTheScopeExitAsync()
    {
        GivenAddOnRuleThatCoveredAnAccountThatStays(OutboundOutOfScopeAction.LeaveValues);

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        var exit = deltas.Single(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exit.SyncRuleId, Is.Null);
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
        }
    }

    [TestCase(OutboundOutOfScopeAction.LeaveValues, TestName = "EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleWhileAProvisioningRuleCoversAndTheCreateIsUnsent_ReportsTheProvisioningAsCancelledUnderLeaveAsync")]
    [TestCase(OutboundOutOfScopeAction.RecallValues, TestName = "EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleWhileAProvisioningRuleCoversAndTheCreateIsUnsent_ReportsTheProvisioningAsCancelledUnderRecallAsync")]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleWhileAProvisioningRuleCoversAndTheCreateIsUnsent_ReportsTheProvisioningAsCancelledAsync(OutboundOutOfScopeAction action)
    {
        // #3197: the account was never created, so the run cancels the Create instead of handing the account to the covering rule.
        var account = GivenCreatingRuleThatAProvisioningRuleWouldTakeTheAccountOverFrom(action);
        GivenPendingExport(account, PendingExportChangeType.Create, RuleId, QueuedChange(RuleId, "Creating rule's value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        var cancelled = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelled.Select(d => d.ConnectedSystemObjectId), Is.EqualTo(new[] { (Guid?)account.Id }), "the cancellation is listed");
            Assert.That(deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned)
                .Select(d => (d.ConnectedSystemObjectId, d.ConnectedSystemId)), Is.EqualTo(new[] { ((Guid?)null, (int?)_rule.ConnectedSystemId) }),
                "and so is the account the covering rule creates in its place, as no existing account (the run records both)");
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope),
                "and the account is not treated as kept by the covering rule");
            Assert.That(deltas.Single(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned).SyncRuleId, Is.EqualTo(SiblingRuleId),
                "and the account's creation names the rule that provisions it");
            Assert.That(deltas.Single(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned).SyncRuleName, Is.EqualTo("Manager Attributes"));
        }
    }

    [TestCase(PendingExportStatus.Pending, true, TestName = "EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleWhileTheCreateWasAttempted_DoesNotReportItAsCancelledAsync")]
    [TestCase(PendingExportStatus.Executing, false, TestName = "EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleWhileTheCreateIsExecuting_DoesNotReportItAsCancelledAsync")]
    [TestCase(PendingExportStatus.Exported, false, TestName = "EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleWhileTheCreateAwaitsConfirmation_DoesNotReportItAsCancelledAsync")]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleWhileTheCreateMayHaveBeenSent_DoesNotReportItAsCancelledAsync(PendingExportStatus status, bool attempted)
    {
        var account = GivenCreatingRuleThatAProvisioningRuleWouldTakeTheAccountOverFrom(OutboundOutOfScopeAction.LeaveValues);
        GivenPendingExport(account, PendingExportChangeType.Create, RuleId, status, attempted ? DateTime.UtcNow : null, QueuedChange(RuleId, "Creating rule's value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule), "the covering rule takes it over");
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope), "which is not a deprovisioning");
        }
    }

    [TestCase(PendingExportStatus.Pending, true, TestName = "EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleSetToRecallWhileTheCreateWasAttempted_ReportsTheRecallAsync")]
    [TestCase(PendingExportStatus.Executing, false, TestName = "EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleSetToRecallWhileTheCreateIsExecuting_ReportsTheRecallAsync")]
    [TestCase(PendingExportStatus.Exported, false, TestName = "EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleSetToRecallWhileTheCreateAwaitsConfirmation_ReportsTheRecallAsync")]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleSetToRecallWhileTheCreateMayHaveBeenSent_ReportsTheRecallAsync(PendingExportStatus status, bool attempted)
    {
        // #3209: the account may already hold what the Create carries, so the run clears the departed rule's value behind the Create.
        var account = GivenCreatingRuleThatAProvisioningRuleWouldTakeTheAccountOverFrom(OutboundOutOfScopeAction.RecallValues);
        GivenRuleUnderEditWritesDepartment();
        GivenPendingExport(account, PendingExportChangeType.Create, RuleId, status, attempted ? DateTime.UtcNow : null, QueuedChange(RuleId, "Creating rule's value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleSetToRecallWhileTheCreateWasSentWithoutTheRulesValue_ReportsTheHandOverOnlyAsync()
    {
        // The Create that may have been sent carries nothing for the attribute, so the account cannot hold a value to clear.
        var account = GivenCreatingRuleThatAProvisioningRuleWouldTakeTheAccountOverFrom(OutboundOutOfScopeAction.RecallValues);
        GivenRuleUnderEditWritesDepartment();
        GivenPendingExport(account, PendingExportChangeType.Create, RuleId, PendingExportStatus.Exported, lastAttemptedAt: null);

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfTheCreatingRuleSetToRecallWhileTheAccountHasNoPendingExport_ReportsTheRecallAsync()
    {
        // An account still Pending Provisioning with no Pending Export had its Create sent and confirmed away, so it may hold
        // everything the rule writes (#3209).
        GivenCreatingRuleThatAProvisioningRuleWouldTakeTheAccountOverFrom(OutboundOutOfScopeAction.RecallValues);
        GivenRuleUnderEditWritesDepartment();

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingOfAnAddOnRuleSetToRecallWhileTheCreateWasAttempted_ReportsTheRecallAndNoWithdrawalAsync()
    {
        // #3209: unlike an unsent Create, one a Connector has attempted may have written the add-on rule's value, so the run stages
        // its clear behind the Create, which replaces the queued value there instead of withdrawing it.
        var account = GivenAddOnRuleThatCoveredAnAccountThatStays(OutboundOutOfScopeAction.RecallValues);
        account.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        GivenAccountHolds(account);
        GivenPendingExport(account, PendingExportChangeType.Create, SiblingRuleId, PendingExportStatus.Pending, DateTime.UtcNow,
            QueuedChange(RuleId, "Add-on value"), QueuedChange(SiblingRuleId, "Creating rule's value"));

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn));
        }
    }

    /// <summary>Gives the rule under edit a mapping Recall can clear: it writes the account's department.</summary>
    private void GivenRuleUnderEditWritesDepartment() =>
        _rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 2,
            SyncRuleId = RuleId,
            TargetConnectedSystemAttribute = _csoDeptAttribute,
            TargetConnectedSystemAttributeId = CsoDeptAttributeId
        });

    /// <summary>The rule under edit created an account that is not created yet, and a sibling that provisions still covers the person.</summary>
    private ConnectedSystemObject GivenCreatingRuleThatAProvisioningRuleWouldTakeTheAccountOverFrom(OutboundOutOfScopeAction action)
    {
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundOutOfScopeAction = action;
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        var successor = AddOnSibling();
        successor.ProvisionToConnectedSystem = true;
        _rules.Add(successor);
        var account = GivenMvoWithTargetObject("Sales").ConnectedSystemObjects.Single();
        account.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        account.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, _rule, DateTime.UtcNow);
        _syncRepo = new Mock<ISyncRepository>();
        _syncRepo.Setup(r => r.GetExportRuleCoveragesAsync(It.IsAny<IReadOnlyCollection<Guid>>())).ReturnsAsync(() => []);
        _repo.Setup(r => r.Sync).Returns(_syncRepo.Object);
        return account;
    }

    /// <summary>An add-on rule (the rule under edit) whose coverage record lists an account another rule manages and keeps.</summary>
    private ConnectedSystemObject GivenAddOnRuleThatCoveredAnAccountThatStays(OutboundOutOfScopeAction action, bool coverageRecorded = true)
    {
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundOutOfScopeAction = action;
        _rule.CoverageRecordedAt = DateTime.UtcNow;
        _rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 2,
            SyncRuleId = RuleId,
            TargetConnectedSystemAttribute = _csoDeptAttribute,
            TargetConnectedSystemAttributeId = CsoDeptAttributeId
        });
        var manager = AddOnSibling();
        manager.ProvisionToConnectedSystem = true;
        _rules.Add(manager);
        var account = GivenMvoWithTargetObject("Sales").ConnectedSystemObjects.Single();
        account.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, manager, DateTime.UtcNow);
        _syncRepo = new Mock<ISyncRepository>();
        _syncRepo.Setup(r => r.GetExportRuleCoveragesAsync(It.IsAny<IReadOnlyCollection<Guid>>()))
            .ReturnsAsync(() => coverageRecorded ? new Dictionary<Guid, HashSet<int>> { [account.Id] = [RuleId] } : []);
        _repo.Setup(r => r.Sync).Returns(_syncRepo.Object);
        return account;
    }

    private Mock<ISyncRepository> _syncRepo = null!;

    /// <summary>The attributes the account holds a value for, as the repository reads them.</summary>
    private void GivenAccountHolds(ConnectedSystemObject account, params ConnectedSystemObjectTypeAttribute[] attributes) =>
        _syncRepo.Setup(r => r.GetCsoAttributeValuesByCsoIdsAsync(It.IsAny<IEnumerable<Guid>>()))
            .ReturnsAsync((IEnumerable<Guid> ids) => ids.Contains(account.Id)
                ? [.. attributes.Select(attribute => new ConnectedSystemObjectAttributeValue
                {
                    Id = Guid.CreateVersion7(), ConnectedSystemObject = account, Attribute = attribute, AttributeId = attribute.Id, StringValue = "Held"
                })]
                : []);

    private void GivenQueuedChanges(ConnectedSystemObject account, params PendingExportAttributeValueChange[] changes) =>
        GivenPendingExport(account, PendingExportChangeType.Update, null, changes);

    private void GivenPendingExport(ConnectedSystemObject account, PendingExportChangeType changeType, int? creatingRuleId,
        params PendingExportAttributeValueChange[] changes) =>
        GivenPendingExport(account, changeType, creatingRuleId, PendingExportStatus.Pending, lastAttemptedAt: null, changes);

    private void GivenPendingExport(ConnectedSystemObject account, PendingExportChangeType changeType, int? creatingRuleId,
        PendingExportStatus status, DateTime? lastAttemptedAt, params PendingExportAttributeValueChange[] changes)
    {
        var queued = new PendingExport
        {
            Id = Guid.CreateVersion7(), ConnectedSystemObjectId = account.Id, ChangeType = changeType,
            Status = status, LastAttemptedAt = lastAttemptedAt, ErrorCount = lastAttemptedAt.HasValue ? 1 : 0,
            ProvisioningSyncRuleId = creatingRuleId, AttributeValueChanges = [.. changes]
        };
        _connectedSystemRepo.Setup(r => r.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(It.IsAny<IEnumerable<Guid>>()))
            .ReturnsAsync((IEnumerable<Guid> ids) => ids.Contains(account.Id) ? new Dictionary<Guid, PendingExport> { [account.Id] = queued } : []);
    }

    private PendingExportAttributeValueChange QueuedChange(int syncRuleId, string value) => new()
    {
        Id = Guid.CreateVersion7(), AttributeId = _csoDeptAttribute.Id, Attribute = _csoDeptAttribute, StringValue = value,
        ChangeType = PendingExportAttributeChangeType.Update, SyncRuleId = syncRuleId, Status = PendingExportAttributeChangeStatus.Pending
    };

    private static SyncRule AddOnSibling() => new()
    {
        Id = SiblingRuleId,
        Name = "Manager Attributes",
        ConnectedSystemId = SystemId,
        ConnectedSystemObjectTypeId = CsoTypeId,
        MetaverseObjectTypeId = MvoTypeId,
        Direction = SyncRuleDirection.Export,
        Enabled = true,
        ProvisionToConnectedSystem = false
    };

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowedToPeopleWithAnHrAccount_DecidesFromEachIdentitysJoinsAsync()
    {
        // A connection criterion (#2021) reads the joins the stream already carries: the identity joined to an HR account
        // stays, the one without leaves, and neither is reported as a failure.
        const int hrUserTypeId = 77;
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        var staying = GivenMvoWithTargetObject("Sales");
        staying.ConnectedSystemObjects.Add(new ConnectedSystemObject { Id = Guid.CreateVersion7(), ConnectedSystemId = 99, TypeId = hrUserTypeId, MetaverseObjectId = staying.Id });
        var leaving = GivenMvoWithTargetObject("Sales");

        var deltas = await EvaluateAsync(new SyncRuleScopingProposal([new SyncRuleScopingCriteriaGroupProposal(SearchGroupType.All,
            [new SyncRuleScopingCriterionProposal(null, null, SearchComparisonType.HasValue, ConnectedObjectTypeId: hrUserTypeId)], [])]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail));
            Assert.That(deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject)
                .Select(d => d.MetaverseObjectId), Is.EqualTo(new Guid?[] { leaving.Id }));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingWithDisconnectAction_ReportsADisconnectionAsync()
    {
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        GivenMvoWithTargetObject("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingWithDisconnectWhileAnImportRuleHoldsTheJoin_ReportsTheJoinKeptNotADisconnectionAsync()
    {
        // The run asks the join-break evaluator before it disconnects (#3170): an import rule that still has the account in
        // scope holds the join, so the export rule leaving scope cannot end it, and the preview must not count a disconnection.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        GivenCatchAllSibling();
        var kept = GivenMvoWithTargetObject("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
            Assert.That(deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept)
                .Select(d => d.MetaverseObjectId), Is.EqualTo(new Guid?[] { kept.Id }));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingWithDisconnectWhileAnImportRuleHoldsTheJoin_ReportsTheQueuedChangesTheKeptJoinWithdrawsAsync()
    {
        // The run withdraws what the departing rule queued for an account whose join it keeps, and records it beside the kept join (#3191).
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        GivenCatchAllSibling();
        var kept = GivenMvoWithTargetObject("Sales");
        var account = kept.ConnectedSystemObjects.Single();
        var queued = new PendingExport
        {
            Id = Guid.CreateVersion7(), ConnectedSystemObjectId = account.Id, ChangeType = PendingExportChangeType.Update, Status = PendingExportStatus.Pending,
            AttributeValueChanges =
            [
                new PendingExportAttributeValueChange
                {
                    Id = Guid.CreateVersion7(), AttributeId = _csoDeptAttribute.Id, Attribute = _csoDeptAttribute, StringValue = "Queued value",
                    ChangeType = PendingExportAttributeChangeType.Update, SyncRuleId = RuleId, Status = PendingExportAttributeChangeStatus.Pending
                }
            ]
        };
        _connectedSystemRepo.Setup(r => r.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(It.IsAny<IEnumerable<Guid>>()))
            .ReturnsAsync((IEnumerable<Guid> ids) => ids.Contains(account.Id) ? new Dictionary<Guid, PendingExport> { [account.Id] = queued } : []);

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        var withdrawn = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept)
                .Select(d => d.ConnectedSystemObjectId), Is.EqualTo(new Guid?[] { account.Id }));
            Assert.That(withdrawn.Select(d => (d.ConnectedSystemObjectId, d.OldValue)),
                Is.EqualTo(new[] { ((Guid?)account.Id, (string?)"Queued value") }));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingWithDisconnectWhileTheImportRuleIsNotInScope_StillReportsADisconnectionAsync()
    {
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect;
        GivenMvoWithTargetObject("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportWideningOntoAnIdentityWithNoTargetObject_ReportsProvisioningAsync()
    {
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.ProvisionToConnectedSystem = true;
        GivenMvoWithoutTargetObject("Marketing");

        var deltas = await EvaluateAsync(ProposalScopedToAnyOf("Sales", "Marketing"));

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportWideningWithoutProvisioning_ReportsScopeEntryOnlyAsync()
    {
        // A rule that does not provision brings the identity into scope for Attribute Flow and creates nothing,
        // so reporting a provisioning would overstate what the change does.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.ProvisionToConnectedSystem = false;
        GivenMvoWithoutTargetObject("Marketing");

        var deltas = await EvaluateAsync(ProposalScopedToAnyOf("Sales", "Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope));
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportWideningOntoAnIdentityWithATargetObject_ReportsScopeEntryOnlyAsync()
    {
        // The target object already exists, so even a provisioning rule creates nothing; it begins flowing
        // attributes to the object that is there.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.ProvisionToConnectedSystem = true;
        GivenMvoWithTargetObject("Marketing");

        var deltas = await EvaluateAsync(ProposalScopedToAnyOf("Sales", "Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope));
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingAwayFromAnIdentityWithNoTargetObject_ReportsAScopeExitWithNothingToRemoveAsync()
    {
        // The rule never created anything for this identity, so leaving its scope removes nothing from the target
        // system. The object is a Metaverse Object leaving an EXPORT rule, so the import-side scope exit, which
        // the panel labels "Leaves import scope", would name a direction this rule does not have.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.ProvisionToConnectedSystem = false;
        GivenMvoWithoutTargetObject("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas, Has.Count.EqualTo(1));
            Assert.That(deltas[0].TransitionType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportNarrowingAwayFromAnUnprovisionedIdentityWhenProvisioning_ReportsItWouldStopProvisioningAsync()
    {
        // The mirror of the widening case above: a rule that provisions would have created a Connected System Object
        // for this identity, and under the proposal it would not. The consequence is the object that never arrives,
        // not the scope exit itself.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.ProvisionToConnectedSystem = true;
        GivenMvoWithoutTargetObject("Sales");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStopProvisioning));
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportWalk_NeverReportsTheImportScopeTransitionsAsync()
    {
        // An export rule's population is Metaverse Objects, and none of them can leave or enter import scope. The
        // import-side transitions are the ones the panel labels "import scope", so their appearance on an export
        // preview is exactly the mislabel this guards against.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.ProvisionToConnectedSystem = false;
        GivenMvoWithoutTargetObject("Sales");
        GivenMvoWithoutTargetObject("Marketing");

        var deltas = await EvaluateAsync(ProposalScopedTo("Marketing"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas, Has.Count.EqualTo(2), "one identity leaves scope and one enters it");
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallOutOfScope));
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallInScope));
        }
    }

    // ── Expression criteria (#2054) ──────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task EvaluateDeltasAsync_ExpressionProposal_IsEvaluatedAgainstEachObjectAsync()
    {
        // Narrowing to departments starting "fin", however they are cased or padded: Sales leaves scope.
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales");

        var deltas = await EvaluateAsync(ExpressionProposal("Lower(Trim(cs[\"department\"]))", SearchComparisonType.StartsWith, "fin"));

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExpressionThatCannotBeComparedForAnObject_ReportsTheObjectWouldFailAsync()
    {
        // "Sales" is not a number, so the run would stop this object rather than decide its scope; the preview
        // says so instead of failing as a whole.
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Sales");

        var proposal = new SyncRuleScopingProposal([new SyncRuleScopingCriteriaGroupProposal(SearchGroupType.All,
            [new SyncRuleScopingCriterionProposal(null, null, SearchComparisonType.GreaterThan, IntValue: 5,
                Expression: "cs[\"department\"]", CompareAs: AttributeDataType.Number)], [])]);

        var deltas = await EvaluateAsync(proposal);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Is.EqualTo(new[] { ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail }));
            Assert.That(deltas[0].NewValue, Does.Contain("Sales"));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_ExportExpressionProposal_ReadsMetaverseAttributesByNameAsync()
    {
        // The Metaverse Object stream carries values without their attribute entities; the expression reads them by
        // name, so the walk must supply them. Read as no value, Sales would leave scope and be deleted.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        var mvo = GivenMvoWithTargetObject("Sales");
        mvo.AttributeValues.Single().Attribute = null!;

        var deltas = await EvaluateAsync(ExpressionProposal("Upper(mv[\"Department\"])", SearchComparisonType.Equals, "SALES"));

        Assert.That(deltas, Is.Empty, "Sales is in scope under both, so nothing changes");
    }

    [Test]
    public async Task ValidateAsync_ExpressionCriterion_IsNotReportedAsNamingNoAttributeAsync()
    {
        GivenRuleScopedToSales(_rule);

        var findings = await NewAdapter().ValidateAsync(Context(ExpressionProposal("Lower(cs[\"department\"])", SearchComparisonType.Equals, "sales")));

        Assert.That(findings.Where(f => f.Severity == PreviewValidationSeverity.Blocking), Is.Empty);
    }

    // ── Contract ─────────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    public void Adapter_DeclaresTheScopeSurfaceAndItsProposalType()
    {
        var adapter = NewAdapter();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapter.Surface, Is.EqualTo(ConfigurationChangePreviewSurface.SynchronisationRuleScope));
            Assert.That(adapter.ProposalType, Is.EqualTo(typeof(SyncRuleScopingProposal)));
            Assert.That(adapter.ProducesDeltas, Is.True);
        }
    }

    #region helpers

    private SyncRuleScopingPreviewAdapter NewAdapter()
    {
        if (_rule.Direction == SyncRuleDirection.Export)
            _rule.CoverageRecordedAt ??= DateTime.UtcNow; // JIM has finished recording the rule's coverage (#2826)

        return new(_jim, new SyncEngine());
    }

    private PreviewContext Context(SyncRuleScopingProposal proposal) => new()
    {
        Surface = ConfigurationChangePreviewSurface.SynchronisationRuleScope,
        ActivityId = Guid.CreateVersion7(),
        TargetId = RuleId,
        ProposedConfiguration = proposal
    };

    private async Task<List<PreviewDelta>> EvaluateAsync(SyncRuleScopingProposal proposal)
    {
        var deltas = new List<PreviewDelta>();
        await foreach (var delta in NewAdapter().EvaluateDeltasAsync(Context(proposal), CancellationToken.None))
            deltas.Add(delta);
        return deltas;
    }

    private SyncRuleScopingProposal ProposalScopedTo(string department) =>
        new([new SyncRuleScopingCriteriaGroupProposal(SearchGroupType.All, [CriterionFor(department)], [])]);

    private static SyncRuleScopingProposal ExpressionProposal(string expression, SearchComparisonType comparison, string text) =>
        new([new SyncRuleScopingCriteriaGroupProposal(SearchGroupType.All,
            [new SyncRuleScopingCriterionProposal(null, null, comparison, StringValue: text, Expression: expression, CompareAs: AttributeDataType.Text)], [])]);

    private SyncRuleScopingProposal ProposalScopedToAnyOf(params string[] departments) =>
        new([new SyncRuleScopingCriteriaGroupProposal(SearchGroupType.Any, [.. departments.Select(CriterionFor)], [])]);

    private SyncRuleScopingCriterionProposal CriterionFor(string department) => _rule.Direction == SyncRuleDirection.Import
        ? new SyncRuleScopingCriterionProposal(null, CsoDeptAttributeId, SearchComparisonType.Equals, StringValue: department)
        : new SyncRuleScopingCriterionProposal(MvoDeptAttributeId, null, SearchComparisonType.Equals, StringValue: department);

    private void GivenRuleScopedToSales(SyncRule rule)
    {
        var group = new SyncRuleScopingCriteriaGroup { Type = SearchGroupType.All };
        group.Criteria.Add(rule.Direction == SyncRuleDirection.Import
            ? new SyncRuleScopingCriteria { ConnectedSystemAttribute = _csoDeptAttribute, ConnectedSystemAttributeId = CsoDeptAttributeId, ComparisonType = SearchComparisonType.Equals, StringValue = "Sales" }
            : new SyncRuleScopingCriteria { MetaverseAttribute = _mvoDeptAttribute, MetaverseAttributeId = MvoDeptAttributeId, ComparisonType = SearchComparisonType.Equals, StringValue = "Sales" });
        rule.ObjectScopingCriteriaGroups.Add(group);
    }

    private void GivenExportRule()
    {
        _rule.Direction = SyncRuleDirection.Export;
        _rule.Name = "Directory Export";
    }

    private void GivenRuleFlowsDepartment() =>
        _rule.AttributeFlowRules.Add(new SyncRuleMapping
        {
            Id = 1,
            SyncRuleId = RuleId,
            TargetMetaverseAttribute = _mvoDeptAttribute,
            TargetMetaverseAttributeId = MvoDeptAttributeId
        });

    private void GivenCatchAllSibling() =>
        _rules.Add(new SyncRule
        {
            Id = SiblingRuleId,
            Name = "Catch-all Import",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId,
            Direction = SyncRuleDirection.Import,
            Enabled = true
        });

    private ConnectedSystemObject GivenJoinedCso(string department)
    {
        var mvo = new MetaverseObject { Id = Guid.CreateVersion7(), Type = _mvoType };
        _mvos.Add(mvo);
        var cso = NewCso(department);
        cso.MetaverseObjectId = mvo.Id;
        cso.MetaverseObject = mvo;
        return cso;
    }

    private ConnectedSystemObject GivenUnjoinedCso(string department) => NewCso(department);

    private ConnectedSystemObject NewCso(string department)
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.CreateVersion7(),
            ConnectedSystemId = SystemId,
            TypeId = CsoTypeId,
            Type = _csoType,
            Status = ConnectedSystemObjectStatus.Normal
        };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            AttributeId = CsoDeptAttributeId,
            Attribute = _csoDeptAttribute,
            StringValue = department
        });
        _csos.Add(cso);
        return cso;
    }

    private MetaverseObject GivenMvoWithTargetObject(string department)
    {
        var mvo = NewMvo(department);
        mvo.ConnectedSystemObjects.Add(new ConnectedSystemObject
        {
            Id = Guid.CreateVersion7(),
            ConnectedSystemId = SystemId,
            TypeId = CsoTypeId,
            Type = _csoType,
            MetaverseObjectId = mvo.Id
        });
        return mvo;
    }

    private MetaverseObject GivenMvoWithoutTargetObject(string department) => NewMvo(department);

    private MetaverseObject NewMvo(string department)
    {
        var mvo = new MetaverseObject { Id = Guid.CreateVersion7(), Type = _mvoType };
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            AttributeId = MvoDeptAttributeId,
            Attribute = _mvoDeptAttribute,
            StringValue = department
        });
        _mvos.Add(mvo);
        return mvo;
    }

    private void GivenIdentityWouldBecomeDeletionEligible(Guid metaverseObjectId) =>
        _disconnectionCandidates.Add(new MetaverseObjectDisconnectionCandidate(
            metaverseObjectId,
            "Alice Example",
            MvoTypeId,
            "Person",
            MetaverseObjectOrigin.Projected,
            MetaverseObjectDeletionRule.WhenLastConnectorDisconnected,
            AuthoritativeSourceTriggerMode.SpecificSourcesDisconnect,
            DeletionGracePeriod: null,
            DeletionTriggerConnectedSystemIds: [],
            JoinedConnectedSystemIds: [SystemId]));

    #endregion
}
