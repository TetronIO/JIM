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
using JIM.Models.Utility;
using Moq;
using NUnit.Framework;
using JIM.Worker.Tests.Support;

namespace JIM.Worker.Tests.Servers;

/// <summary>
/// The G3 adapter (#1115): what flipping a Synchronisation Rule's Outbound Deprovision Action or Inbound
/// Out-of-Scope Action would do to the objects the rule stands over.
///
/// The failures worth testing are the ones that would mislead an administrator into approving a deletion wave:
/// reporting no impact from a toggle that converts every scope exit into a target-system deletion is the worst;
/// counting objects whose fate the edited rule does not actually govern is the next worst, because it is a
/// confident number about a change that does nothing.
/// </summary>
[TestFixture]
public class SyncRuleDestructiveTogglePreviewAdapterTests
{
    private const int RuleId = 42;
    private const int SiblingRuleId = 17;
    private const int SystemId = 5;
    private const int CsoTypeId = 9;
    private const int MvoTypeId = 3;
    private const int CsoDeptAttributeId = 101;
    private const int MvoDeptAttributeId = 201;

    private JIM.InMemoryData.SyncRepository _syncRepo = null!;
    private Mock<IRepository> _repo = null!;
    private Mock<IConnectedSystemRepository> _connectedSystemRepo = null!;
    private Mock<IMetaverseRepository> _metaverseRepo = null!;
    private JimApplication _jim = null!;

    private SyncRule _rule = null!;
    private List<SyncRule> _rules = null!;
    private List<ConnectedSystemObject> _csos = null!;
    private List<MetaverseObject> _mvos = null!;
    private List<MetaverseObjectDisconnectionCandidate> _disconnectionCandidates = null!;
    private Dictionary<Guid, PendingExport> _pendingExports = null!;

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

        _csoDeptAttribute = new ConnectedSystemObjectTypeAttribute
        {
            Id = CsoDeptAttributeId,
            Name = "department",
            Type = AttributeDataType.Text
        };
        _csoType = new ConnectedSystemObjectType { Id = CsoTypeId, Name = "User", Attributes = [_csoDeptAttribute] };
        _mvoDeptAttribute = new MetaverseAttribute
        {
            Id = MvoDeptAttributeId,
            Name = "Department",
            Type = AttributeDataType.Text,
            AttributePlurality = AttributePlurality.SingleValued
        };
        _mvoType = new MetaverseObjectType { Id = MvoTypeId, Name = "Person" };

        _rule = new SyncRule
        {
            Id = RuleId,
            Name = "HR Import",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId,
            Direction = SyncRuleDirection.Import,
            Enabled = true,
            InboundOutOfScopeAction = InboundOutOfScopeAction.RemainJoined,
            OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect
        };
        _rules = [_rule];
        _csos = [];
        _mvos = [];
        _disconnectionCandidates = [];
        _pendingExports = [];

        _connectedSystemRepo.Setup(r => r.GetSyncRuleAsync(RuleId)).ReturnsAsync(() => _rule);
        _connectedSystemRepo.Setup(r => r.GetSyncRulesAsync(SystemId, false, It.IsAny<bool>()))
            .ReturnsAsync(() => _rules);
        _connectedSystemRepo.Setup(r => r.StreamJoinedConnectedSystemObjects(SystemId, CsoTypeId))
            .Returns(() => _csos.ToAsyncEnumerable());
        _connectedSystemRepo.Setup(r => r.GetJoinedConnectedSystemObjectCountAsync(SystemId, CsoTypeId))
            .ReturnsAsync(() => _csos.Count);
        _metaverseRepo.Setup(r => r.GetMetaverseObjectsByIdsNoTrackingAsync(It.IsAny<IEnumerable<Guid>>()))
            .ReturnsAsync((IEnumerable<Guid> ids) => _mvos.Where(m => ids.Contains(m.Id)).ToList());
        _metaverseRepo.Setup(r => r.GetMetaverseObjectDisconnectionCandidatesAsync(It.IsAny<IReadOnlyCollection<Guid>>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids) => _disconnectionCandidates.Where(c => ids.Contains(c.Id)).ToList());

        _connectedSystemRepo.Setup(r => r.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(It.IsAny<IEnumerable<Guid>>()))
            .ReturnsAsync((IEnumerable<Guid> ids) => _pendingExports.Where(pe => ids.Contains(pe.Key)).ToDictionary(pe => pe.Key, pe => pe.Value));

        _syncRepo = new JIM.InMemoryData.SyncRepository();
        _repo.Setup(r => r.Sync).Returns(_syncRepo);
        _jim = new JimApplication(_repo.Object, syncRepository: _syncRepo);
    }

    [TearDown]
    public void TearDown() => _jim?.Dispose();

    private SyncRuleDestructiveTogglePreviewAdapter NewAdapter()
    {
        // An export rule only has a say over the accounts it covered or manages (#3170), so the rule under edit has covered
        // every account the test has joined to it.
        if (_rule.Direction == SyncRuleDirection.Export)
        {
            foreach (var cso in _csos.Where(cso => !_syncRepo.ConnectedSystemObjects.ContainsKey(cso.Id)))
                _syncRepo.SeedConnectedSystemObject(cso);
            _syncRepo.RecordCoverage(_rule, [.. _csos]);
        }

        return new(_jim, new SyncEngine());
    }

    private PreviewContext Context(SyncRuleDestructiveToggleProposal proposal) => new()
    {
        Surface = ConfigurationChangePreviewSurface.SynchronisationRule,
        ActivityId = Guid.CreateVersion7(),
        TargetId = RuleId,
        ProposedConfiguration = proposal
    };

    private SyncRuleDestructiveToggleProposal UnchangedProposal() =>
        new(_rule.OutboundDeprovisionAction, _rule.InboundOutOfScopeAction);

    /// <summary>
    /// Scopes <paramref name="rule"/> to department == Sales, which is what the fixture's Connected System
    /// Objects and Metaverse Objects carry or do not carry to sit inside or outside scope.
    /// </summary>
    private void GivenRuleScopedToSales(SyncRule rule)
    {
        var group = new SyncRuleScopingCriteriaGroup { Type = SearchGroupType.All };
        if (rule.Direction == SyncRuleDirection.Import)
        {
            group.Criteria.Add(new SyncRuleScopingCriteria
            {
                ConnectedSystemAttribute = _csoDeptAttribute,
                ComparisonType = SearchComparisonType.Equals,
                StringValue = "Sales"
            });
        }
        else
        {
            group.Criteria.Add(new SyncRuleScopingCriteria
            {
                MetaverseAttribute = _mvoDeptAttribute,
                ComparisonType = SearchComparisonType.Equals,
                StringValue = "Sales"
            });
        }
        rule.ObjectScopingCriteriaGroups.Add(group);
    }

    /// <summary>
    /// Scopes <paramref name="rule"/> on its side's department compared as a Number greater than 5, so an object whose
    /// department is not a number cannot have its scope decided (#2264).
    /// </summary>
    private static void GivenRuleScopedByNumericDepartment(SyncRule rule)
    {
        var group = new SyncRuleScopingCriteriaGroup { Type = SearchGroupType.All };
        group.Criteria.Add(new SyncRuleScopingCriteria
        {
            Expression = rule.Direction == SyncRuleDirection.Import ? "cs[\"department\"]" : "mv[\"Department\"]",
            CompareAs = AttributeDataType.Number,
            ComparisonType = SearchComparisonType.GreaterThan,
            IntValue = 5
        });
        rule.ObjectScopingCriteriaGroups.Add(group);
    }

    private void GivenExportRule()
    {
        _rule.Direction = SyncRuleDirection.Export;
        _rule.Name = "Directory Export";
    }

    /// <summary>
    /// A joined Connected System Object carrying the given department, joined to a Metaverse Object carrying the
    /// same department (so import scope and export scope agree about which side of Sales it sits on).
    /// </summary>
    private void GivenCatchAllImportRule() =>
        _syncRepo.SeedSyncRule(new SyncRule
        {
            Id = RuleId + 1,
            Name = "Catch-all Import",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId,
            Direction = SyncRuleDirection.Import,
            Enabled = true
        });

    private ConnectedSystemObject GivenJoinedCso(string department,
        ConnectedSystemObjectStatus status = ConnectedSystemObjectStatus.Normal)
    {
        var mvo = new MetaverseObject { Id = Guid.CreateVersion7(), Type = _mvoType };
        mvo.AttributeValues.Add(new MetaverseObjectAttributeValue
        {
            Id = Guid.CreateVersion7(),
            AttributeId = MvoDeptAttributeId,
            Attribute = _mvoDeptAttribute,
            StringValue = department
        });
        _mvos.Add(mvo);

        var cso = new ConnectedSystemObject
        {
            Id = Guid.CreateVersion7(),
            ConnectedSystemId = SystemId,
            TypeId = CsoTypeId,
            Type = _csoType,
            Status = status,
            MetaverseObjectId = mvo.Id
        };
        cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
        {
            Id = Guid.CreateVersion7(),
            AttributeId = CsoDeptAttributeId,
            Attribute = _csoDeptAttribute,
            StringValue = department
        });
        _csos.Add(cso);
        return cso;
    }

    private void GivenDeletionCandidate(Guid metaverseObjectId) =>
        _disconnectionCandidates.Add(new MetaverseObjectDisconnectionCandidate(
            metaverseObjectId, "Joe Bloggs", MvoTypeId, "Person", MetaverseObjectOrigin.Projected,
            MetaverseObjectDeletionRule.WhenLastConnectorDisconnected,
            AuthoritativeSourceTriggerMode.AllSourcesDisconnect,
            DeletionGracePeriod: null,
            DeletionTriggerConnectedSystemIds: [],
            JoinedConnectedSystemIds: [SystemId]));

    private async Task<List<PreviewDelta>> EvaluateAsync(SyncRuleDestructiveToggleProposal proposal)
    {
        var deltas = new List<PreviewDelta>();
        await foreach (var delta in NewAdapter().EvaluateDeltasAsync(Context(proposal), CancellationToken.None))
            deltas.Add(delta);
        return deltas;
    }

    #region Stage 1: the proposal itself

    [Test]
    public async Task ValidateAsync_NothingChanged_SaysSoWithoutBlockingAsync()
    {
        var findings = await NewAdapter().ValidateAsync(Context(UnchangedProposal()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(findings.Any(f => f.Severity == PreviewValidationSeverity.Blocking), Is.False);
            Assert.That(findings.Any(f => f.Severity == PreviewValidationSeverity.Information), Is.True,
                "an empty preview with no explanation reads as a broken one");
        }
    }

    [Test]
    public async Task ValidateAsync_OutboundToggleOnImportRule_SaysItHasNoEffectAsync()
    {
        var proposal = UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Delete };

        var findings = await NewAdapter().ValidateAsync(Context(proposal));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(findings.Any(f => f.Severity == PreviewValidationSeverity.Blocking), Is.False);
            Assert.That(findings.Any(f => f.PropertyName == nameof(SyncRule.OutboundDeprovisionAction)), Is.True,
                "the Outbound Deprovision Action is read only by export rules; silence here leaves an empty preview looking broken");
        }
    }

    [Test]
    public async Task ValidateAsync_DisabledRule_SaysNothingAppliesUntilEnabledAsync()
    {
        _rule.Enabled = false;
        GivenRuleScopedToSales(_rule);
        var proposal = UnchangedProposal() with { InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect };

        var findings = await NewAdapter().ValidateAsync(Context(proposal));

        Assert.That(findings.Any(f => f.Severity == PreviewValidationSeverity.Information &&
                                      f.Message.Contains("disabled", StringComparison.OrdinalIgnoreCase)), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ValidateAsync_AnotherRuleSaysRemainJoined_WarnsItKeepsTheObjectsItHeldAsync(bool siblingFirst)
    {
        // #2823: where an object leaves every import rule, the rules that held it decide, and Remain Joined from any of
        // them keeps the join. A sibling saying Remain Joined therefore keeps every object it held, whatever this rule
        // says, and the administrator needs to know that before switching this rule to Disconnect. Here nothing is
        // recorded about who held the object, so every rule counts and the sibling keeps it: no object's fate changes.
        var sibling = RemainJoinedSibling();
        GivenRuleScopedToSales(sibling);
        GivenRuleScopedToSales(_rule);
        if (siblingFirst)
            _rules.Insert(0, sibling);
        else
            _rules.Add(sibling);
        GivenJoinedCso("Engineering");

        var proposal = UnchangedProposal() with { InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect };

        var findings = await NewAdapter().ValidateAsync(Context(proposal));
        var deltas = await EvaluateAsync(proposal);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(findings.Any(f => f.Severity == PreviewValidationSeverity.Warning &&
                                          f.Message.Contains(sibling.Name)), Is.True,
                "the administrator needs to know which rule keeps its objects joined");
            Assert.That(deltas, Is.Empty, "the sibling keeps the object, whichever order the rules load in");
        }
    }

    [TestCase(false, ConnectedSystemObjectStatus.Normal)]
    [TestCase(true, ConnectedSystemObjectStatus.Normal)]
    [TestCase(false, ConnectedSystemObjectStatus.Obsolete)]
    [TestCase(true, ConnectedSystemObjectStatus.Obsolete)]
    public async Task EvaluateDeltasAsync_RemainJoinedSiblingNeverHeldTheObject_ReportsTheDisconnectionAsync(
        bool siblingFirst, ConnectedSystemObjectStatus status)
    {
        // #2823: the sibling says Remain Joined but never held the object: only the edited rule's value is on the
        // Metaverse Object (the join predates recording which rule made it). So only the edited rule decides, and
        // switching it to Disconnect disconnects the object. The streamed object carries no Metaverse values, as the
        // database stream reads it, so the adapter must read who held it.
        var sibling = RemainJoinedSibling();
        GivenRuleScopedToSales(sibling);
        GivenRuleScopedToSales(_rule);
        if (siblingFirst)
            _rules.Insert(0, sibling);
        else
            _rules.Add(sibling);
        var cso = GivenJoinedCso("Engineering", status);
        cso.JoinSyncRuleId = null;
        _mvos.Single(m => m.Id == cso.MetaverseObjectId).AttributeValues[0].ContributedBySyncRuleId = RuleId;
        _mvos.Single(m => m.Id == cso.MetaverseObjectId).AttributeValues[0].ContributedBySystemId = SystemId;

        var proposal = UnchangedProposal() with { InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect };
        var deltas = await EvaluateAsync(proposal);

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
    }

    private static SyncRule RemainJoinedSibling() => new()
    {
        Id = SiblingRuleId,
        Name = "HR Import (primary)",
        ConnectedSystemId = SystemId,
        ConnectedSystemObjectTypeId = CsoTypeId,
        MetaverseObjectTypeId = MvoTypeId,
        Direction = SyncRuleDirection.Import,
        Enabled = true,
        InboundOutOfScopeAction = InboundOutOfScopeAction.RemainJoined
    };

    #endregion

    #region Stages 2 to 4: the population

    [Test]
    public async Task EvaluateDeltasAsync_NothingChanged_ReadsNoPopulationAsync()
    {
        GivenJoinedCso("Engineering");

        var deltas = await EvaluateAsync(UnchangedProposal());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas, Is.Empty);
            _connectedSystemRepo.Verify(r => r.StreamJoinedConnectedSystemObjects(It.IsAny<int>(), It.IsAny<int>()),
                Times.Never, "no setting moved, so no object's fate can have changed and the population must not be read");
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_InboundTightenedOverAProvisionedObject_ReportsNoDisconnectionAsync()
    {
        // Synchronisation Rules are isolated (#2021): an export rule made this join, so the import rule's Out-of-Scope
        // Action never ends it, and switching that action to Disconnect cannot disconnect it.
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Engineering").RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, null, DateTime.UtcNow);

        var proposal = UnchangedProposal() with { InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect };

        var deltas = await EvaluateAsync(proposal);

        Assert.That(deltas.Select(d => d.TransitionType),
            Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
    }

    [Test]
    public async Task EvaluateDeltasAsync_InboundTightened_OutOfScopeJoinedObjectsDisconnectAndMayDieAsync()
    {
        GivenRuleScopedToSales(_rule);
        var outOfScope = GivenJoinedCso("Engineering");
        GivenJoinedCso("Sales");
        GivenDeletionCandidate(outOfScope.MetaverseObjectId!.Value);

        var proposal = UnchangedProposal() with { InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect };

        var deltas = await EvaluateAsync(proposal);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Count(d => d.TransitionType ==
                ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject), Is.EqualTo(1),
                "only the out-of-scope joined object disconnects; the in-scope one is untouched");
            var disconnect = deltas.Single(d => d.TransitionType ==
                ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject);
            Assert.That(disconnect.ConnectedSystemObjectId, Is.EqualTo(outOfScope.Id));
            Assert.That(disconnect.ConnectedSystemId, Is.EqualTo(SystemId));
            Assert.That(disconnect.OldValue, Does.Contain("Remain joined"));
            Assert.That(disconnect.NewValue, Does.Contain("Disconnect"));
            Assert.That(deltas.Count(d => d.TransitionType ==
                ActivityRunProfileExecutionItemSyncOutcomeType.WouldBecomeDeletionEligible), Is.EqualTo(1),
                "the disconnection takes the Metaverse Object's last connector, so its deletion rule fires");
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_InboundScopeUndecidableForOneObject_ReportsItWouldFailAndPreviewsTheRestAsync()
    {
        // #2264: the run stops an object whose import scope cannot be decided, joins and all, so the proposed
        // Out-of-Scope Action never reaches it. The preview says so with the reason and previews everyone else.
        GivenRuleScopedByNumericDepartment(_rule);
        var undecidable = GivenJoinedCso("Engineering");
        var outOfScope = GivenJoinedCso("3");
        GivenJoinedCso("9");

        var deltas = await EvaluateAsync(UnchangedProposal() with { InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect });

        using (Assert.EnterMultipleScope())
        {
            var failure = deltas.SingleOrDefault(d => d.ConnectedSystemObjectId == undecidable.Id);
            Assert.That(failure?.TransitionType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail));
            Assert.That(failure?.NewValue, Does.Contain("Scope could not be decided").And.Contain("Engineering"));
            Assert.That(deltas.Single(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject)
                .ConnectedSystemObjectId, Is.EqualTo(outOfScope.Id));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundScopeUndecidableForOneObject_ReportsItWouldFailAndPreviewsTheRestAsync()
    {
        // An undecidable export scope is neither imminent nor exposure: the run touches the object under neither action.
        // The rule carries its type's attributes, as GetSyncRuleAsync loads it, so an expression can tell a missing
        // value from a missing attribute.
        GivenExportRule();
        _mvoType.Attributes = [_mvoDeptAttribute];
        _rule.MetaverseObjectType = _mvoType;
        GivenRuleScopedByNumericDepartment(_rule);
        var undecidable = GivenJoinedCso("Engineering");
        var leaving = GivenJoinedCso("3");
        var managed = GivenJoinedCso("9");

        var deltas = await EvaluateAsync(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Delete });

        using (Assert.EnterMultipleScope())
        {
            var failure = deltas.SingleOrDefault(d => d.ConnectedSystemObjectId == undecidable.Id);
            Assert.That(failure?.TransitionType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail));
            Assert.That(failure?.NewValue, Does.Contain("Scope could not be decided"));
            Assert.That(deltas.Single(d => d.ConnectedSystemObjectId == leaving.Id).TransitionType,
                Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport));
            Assert.That(deltas.Single(d => d.ConnectedSystemObjectId == managed.Id).TransitionType,
                Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldChangeDeprovisionAction));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_InboundRelaxed_ObsoleteAndOutOfScopeObjectsKeepTheirJoinAsync()
    {
        _rule.InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect;
        GivenRuleScopedToSales(_rule);
        var outOfScope = GivenJoinedCso("Engineering");
        var obsolete = GivenJoinedCso("Sales", ConnectedSystemObjectStatus.Obsolete);
        GivenJoinedCso("Sales");

        var proposal = UnchangedProposal() with { InboundOutOfScopeAction = InboundOutOfScopeAction.RemainJoined };

        var deltas = await EvaluateAsync(proposal);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType).Distinct(),
                Is.EquivalentTo(new[] { ActivityRunProfileExecutionItemSyncOutcomeType.WouldRemainJoined }));
            Assert.That(deltas.Select(d => d.ConnectedSystemObjectId),
                Is.EquivalentTo(new[] { (Guid?)outOfScope.Id, obsolete.Id }),
                "the out-of-scope object and the obsoleted object were both heading for disconnection; the in-scope, " +
                "healthy object never was");
            Assert.That(deltas.All(d => d.OldValue!.Contains("Disconnect") && d.NewValue!.Contains("Remain joined")),
                Is.True);
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundRuleScopedOnAConnection_DecidesEachScopeFromTheIdentitysJoinsAsync()
    {
        // A connection criterion (#2021): the identity with an HR account stays managed; the one without is already out
        // of scope, so Delete applies to it at the next synchronisation. Neither is undecidable.
        const int hrUserTypeId = 77;
        GivenExportRule();
        _rule.ObjectScopingCriteriaGroups.Add(new SyncRuleScopingCriteriaGroup
        {
            Type = SearchGroupType.All,
            Criteria = [new SyncRuleScopingCriteria { ConnectedObjectTypeId = hrUserTypeId, ComparisonType = SearchComparisonType.HasValue }]
        });
        var leaving = GivenJoinedCso("Engineering");
        var managed = GivenJoinedCso("Sales");
        _syncRepo.SeedConnectedSystemObject(new ConnectedSystemObject
        {
            Id = Guid.CreateVersion7(), ConnectedSystemId = 99, TypeId = hrUserTypeId, MetaverseObjectId = managed.MetaverseObjectId,
            Status = ConnectedSystemObjectStatus.Normal
        });

        var deltas = await EvaluateAsync(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Delete });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType), Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail));
            Assert.That(deltas.Single(d => d.ConnectedSystemObjectId == leaving.Id).TransitionType,
                Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport));
            Assert.That(deltas.Single(d => d.ConnectedSystemObjectId == managed.Id).TransitionType,
                Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldChangeDeprovisionAction));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundDisconnectToDelete_ImminentAndExposureTiersAsync()
    {
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        var leaving = GivenJoinedCso("Engineering");
        var managed = GivenJoinedCso("Sales");

        var proposal = UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Delete };

        var deltas = await EvaluateAsync(proposal);

        using (Assert.EnterMultipleScope())
        {
            var imminent = deltas.Single(d => d.TransitionType ==
                ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport);
            Assert.That(imminent.ConnectedSystemObjectId, Is.EqualTo(leaving.Id),
                "the object whose Metaverse Object is already out of scope is deleted at the next synchronisation " +
                "instead of disconnected; that is the count the administrator is consenting to");
            Assert.That(imminent.OldValue, Does.Contain("Disconnect"));
            Assert.That(imminent.NewValue, Does.Contain("Delete"));

            var exposure = deltas.Single(d => d.TransitionType ==
                ActivityRunProfileExecutionItemSyncOutcomeType.WouldChangeDeprovisionAction);
            Assert.That(exposure.ConnectedSystemObjectId, Is.EqualTo(managed.Id),
                "every managed object's fate on a future scope exit changes, and the preview states that exposure " +
                "as its own tier rather than mixing it with the imminent deletions");
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundDisconnectToDisable_ImminentDisableNamedAsSuchAsync()
    {
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        var leaving = GivenJoinedCso("Engineering");

        var deltas = await EvaluateAsync(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Disable });

        var imminent = deltas.Single(d => d.ConnectedSystemObjectId == leaving.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(imminent.TransitionType, Is.EqualTo(ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDisableExport));
            Assert.That(imminent.OldValue, Does.Contain("Disconnect"));
            Assert.That(imminent.NewValue, Does.Contain("Disable"));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundToggleOverAnIdentityASiblingExportRuleCovers_ReportsNoImminentDeprovisioningAsync()
    {
        // Out of the edited rule's scope but covered by another export rule on the same system and Object Type: that rule
        // manages the account, so the next synchronisation deprovisions nothing whatever this rule's action says (#2822).
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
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
        var covered = GivenJoinedCso("Engineering");

        var deltas = await EvaluateAsync(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Delete });

        Assert.That(deltas.Where(d => d.ConnectedSystemObjectId == covered.Id &&
                                      d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport), Is.Empty);
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundToggleOfTheManagingRuleWhileOnlyARuleThatDoesNotProvisionCovers_ReportsTheDeleteAsync()
    {
        // #2826: a rule that does not provision cannot keep the account the edited rule manages.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        _rules.Add(new SyncRule
        {
            Id = SiblingRuleId, Name = "Manager Attributes", ConnectedSystemId = SystemId, ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId, Direction = SyncRuleDirection.Export, Enabled = true, ProvisionToConnectedSystem = false
        });
        var managed = GivenJoinedCso("Engineering");
        managed.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, _rule, DateTime.UtcNow);

        var deltas = await EvaluateAsync(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Delete });

        Assert.That(deltas.Where(d => d.ConnectedSystemObjectId == managed.Id &&
                                      d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport), Is.Not.Empty);
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundToggleOfAnAddOnRuleOnAnAccountAnotherRuleManages_ReportsNothingForItAsync()
    {
        // #2826: the edited rule only adds attributes to the account, so its Deprovisioning Action never reaches it, in
        // scope or out.
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        var manager = new SyncRule
        {
            Id = SiblingRuleId, Name = "Base Accounts", ConnectedSystemId = SystemId, ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId, Direction = SyncRuleDirection.Export, Enabled = true, ProvisionToConnectedSystem = true
        };
        _rules.Add(manager);
        var leaving = GivenJoinedCso("Engineering");
        leaving.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, manager, DateTime.UtcNow);
        var staying = GivenJoinedCso("Sales");
        staying.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, manager, DateTime.UtcNow);

        var deltas = await EvaluateAsync(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Delete });

        Assert.That(deltas.Where(d => d.ConnectedSystemObjectId == leaving.Id || d.ConnectedSystemObjectId == staying.Id), Is.Empty);
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundDeleteToDisconnect_ImminentDeletionBecomesDisconnectionAsync()
    {
        GivenExportRule();
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        GivenRuleScopedToSales(_rule);
        var leaving = GivenJoinedCso("Engineering");

        var proposal = UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect };

        var deltas = await EvaluateAsync(proposal);

        var imminent = deltas.Single(d => d.TransitionType ==
            ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(imminent.ConnectedSystemObjectId, Is.EqualTo(leaving.Id));
            Assert.That(imminent.OldValue, Does.Contain("Delete"));
            Assert.That(imminent.NewValue, Does.Contain("Disconnect"));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundDeleteToDisconnectWhileAnImportRuleHoldsTheJoin_ReportsTheJoinKeptNotADisconnectionAsync()
    {
        // The run keeps a join an import rule still holds (#3170), so switching to Disconnect disconnects nothing there.
        GivenExportRule();
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        GivenRuleScopedToSales(_rule);
        var leaving = GivenJoinedCso("Engineering");
        _syncRepo.SeedSyncRule(new SyncRule
        {
            Id = RuleId + 1,
            Name = "Catch-all Import",
            ConnectedSystemId = SystemId,
            ConnectedSystemObjectTypeId = CsoTypeId,
            MetaverseObjectTypeId = MvoTypeId,
            Direction = SyncRuleDirection.Import,
            Enabled = true
        });

        var deltas = await EvaluateAsync(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Select(d => d.TransitionType),
                Does.Not.Contain(ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject));
            Assert.That(deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept)
                .Select(d => d.ConnectedSystemObjectId), Is.EqualTo(new Guid?[] { leaving.Id }));
        }
    }

    [Test]
    public async Task EvaluateDeltasAsync_OutboundDeleteToDisconnectWhileAnImportRuleHoldsTheJoin_ReportsTheQueuedChangesTheKeptJoinWithdrawsAsync()
    {
        // The run withdraws what the departing rule queued for an account whose join it keeps, and records it beside the kept join (#3191).
        GivenExportRule();
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        GivenRuleScopedToSales(_rule);
        var leaving = GivenJoinedCso("Engineering");
        GivenCatchAllImportRule();
        _pendingExports[leaving.Id] = new PendingExport
        {
            Id = Guid.CreateVersion7(), ConnectedSystemObjectId = leaving.Id, ChangeType = PendingExportChangeType.Update, Status = PendingExportStatus.Pending,
            AttributeValueChanges =
            [
                new PendingExportAttributeValueChange
                {
                    Id = Guid.CreateVersion7(), AttributeId = _csoDeptAttribute.Id, Attribute = _csoDeptAttribute, StringValue = "Queued value",
                    ChangeType = PendingExportAttributeChangeType.Update, SyncRuleId = RuleId, Status = PendingExportAttributeChangeStatus.Pending
                }
            ]
        };

        var deltas = await EvaluateAsync(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect });

        var withdrawn = deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deltas.Where(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept)
                .Select(d => d.ConnectedSystemObjectId), Is.EqualTo(new Guid?[] { leaving.Id }));
            Assert.That(withdrawn.Select(d => (d.ConnectedSystemObjectId, d.OldValue)),
                Is.EqualTo(new[] { ((Guid?)leaving.Id, (string?)"Queued value") }));
        }
    }

    [TestCase(PendingExportStatus.Pending, true)]
    [TestCase(PendingExportStatus.Exported, false)]
    public async Task EvaluateDeltasAsync_OutboundDeleteToDisconnectWithADeleteQueued_ReportsTheDisconnectionOnlyUntilTheDeleteIsSentAsync(
        PendingExportStatus deleteStatus, bool expectDisconnection)
    {
        // An object outside scope under a Delete rule is one whose Delete is queued. Switching to Disconnect withdraws
        // that Delete while it waits; once sent, the account is going anyway and nothing changes for it (#1970).
        GivenExportRule();
        _rule.OutboundDeprovisionAction = OutboundDeprovisionAction.Delete;
        GivenRuleScopedToSales(_rule);
        var leaving = GivenJoinedCso("Engineering");
        _pendingExports[leaving.Id] = new PendingExport
        {
            Id = Guid.CreateVersion7(), ConnectedSystemObjectId = leaving.Id, ChangeType = PendingExportChangeType.Delete, Status = deleteStatus
        };

        var deltas = await EvaluateAsync(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Disconnect });

        Assert.That(deltas.Any(d => d.TransitionType == ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject &&
            d.ConnectedSystemObjectId == leaving.Id), Is.EqualTo(expectDisconnection));
    }

    [Test]
    public async Task CreateImpactCounterAsync_FedItsOwnDeltas_CountsAsCountImpactAsyncDoesAsync()
    {
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Engineering");
        GivenJoinedCso("Sales");
        GivenJoinedCso("Sales");

        await PreviewImpactCounterEquivalence.AssertCountsFromItsOwnDeltasAsync(NewAdapter(),
            Context(UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Delete }));
    }

    [Test]
    public async Task CountImpactAsync_CountsAgreeWithTheDeltasAsync()
    {
        GivenExportRule();
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Engineering");
        GivenJoinedCso("Sales");
        GivenJoinedCso("Sales");

        var proposal = UnchangedProposal() with { OutboundDeprovisionAction = OutboundDeprovisionAction.Delete };

        var counts = await NewAdapter().CountImpactAsync(Context(proposal));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counts.Single(c => c.TransitionType ==
                ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport).ObjectCount, Is.EqualTo(1));
            Assert.That(counts.Single(c => c.TransitionType ==
                ActivityRunProfileExecutionItemSyncOutcomeType.WouldChangeDeprovisionAction).ObjectCount, Is.EqualTo(2));
            Assert.That(counts.All(c => c.ConnectedSystemId == SystemId), Is.True,
                "the issue's headline reads per target system, so every count names it");
        }
    }

    [Test]
    public async Task EstimateCostAsync_ReturnsTheJoinedPopulationAsync()
    {
        GivenRuleScopedToSales(_rule);
        GivenJoinedCso("Engineering");
        GivenJoinedCso("Sales");

        var proposal = UnchangedProposal() with { InboundOutOfScopeAction = InboundOutOfScopeAction.Disconnect };

        var estimate = await NewAdapter().EstimateCostAsync(Context(proposal));

        Assert.That(estimate.AffectedObjects, Is.EqualTo(2),
            "the walk visits every joined object of the rule's type; the estimate is that population");
    }

    [Test]
    public async Task EstimateCostAsync_NothingChanged_EstimatesZeroAsync()
    {
        GivenJoinedCso("Engineering");

        var estimate = await NewAdapter().EstimateCostAsync(Context(UnchangedProposal()));

        Assert.That(estimate.AffectedObjects, Is.Zero,
            "no setting moved, so the walk reads nothing and the estimate must say so");
    }

    #endregion
}
