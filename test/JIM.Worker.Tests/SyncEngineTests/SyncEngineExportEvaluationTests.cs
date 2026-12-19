// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Servers;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using NUnit.Framework;

namespace JIM.Worker.Tests.SyncEngineTests;

/// <summary>
/// The MVO-deletion export decision, extracted from <c>ExportEvaluationServer</c> into the pure engine as the
/// first slice of the #288 outbound unbraiding (plan Phase 1a/1c). The decision under test is the one #655
/// settled: deprovisioning is driven by each matching export Synchronisation Rule's OutboundDeprovisionAction,
/// Delete wins a conflict, and the one-Pending-Export-per-CSO collision policy chooses reuse, replace or create.
/// These tests pin the extracted decision to the behaviour the braided implementation had, so the extraction is
/// provably behaviour-preserving before the orchestrator swaps over to it.
/// </summary>
[TestFixture]
public class SyncEngineExportEvaluationTests
{
    private SyncEngine _engine = null!;
    private static readonly List<int> RuleIdsBuiltInThisTest = [];
    private static int _nextGeneratedRuleId = 1000;

    [SetUp]
    public void SetUp()
    {
        _engine = new SyncEngine();
        RuleIdsBuiltInThisTest.Clear();
    }

    /// <summary>
    /// Coverage for tests about everything except coverage: every export rule the test built has covered the account, so the
    /// verdict is the one the rules' Deprovisioning Actions give. Tests of coverage itself pass their own ids.
    /// </summary>
    private static IReadOnlyCollection<int> CoveredByEveryRuleBuilt => RuleIdsBuiltInThisTest.ToList();

    [Test]
    public void DecideMvoDeletionExport_NoRuleMatchesTheCso_DisconnectsOnly()
    {
        var cso = Cso();
        var rules = RulesByMvoType(100, ExportRule(connectedSystemId: 99, csoTypeId: 5, OutboundDeprovisionAction.Delete));

        var decision = _engine.DecideMvoDeletionExport(cso, 100, rules, existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.False);
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.NoMatchingExportRule));
        }
    }

    [Test]
    public void DecideMvoDeletionExport_MvoHasNoType_DisconnectsOnlyAndSaysWhy()
    {
        // An MVO with no Type cannot be matched to any export Synchronisation Rule; the braided code logged a
        // warning and disconnected only. The reason is distinct from "no matching rule" because the remedy is
        // different: fix the object, not the rules.
        var decision = _engine.DecideMvoDeletionExport(Cso(), null, RulesByMvoType(100), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.False);
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.NoMetaverseObjectType));
        }
    }

    [Test]
    public void DecideMvoDeletionExport_MatchingRulesAllSayDisconnect_DisconnectsOnly()
    {
        var rules = RulesByMvoType(100, ExportRule(1, 5, OutboundDeprovisionAction.Disconnect));

        var decision = _engine.DecideMvoDeletionExport(Cso(), 100, rules, existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.False);
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.MatchingRulesDeclineDeletion));
            Assert.That(decision.MatchingRuleCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void DecideMvoDeletionExport_MatchingRulesAllSayDisconnect_NamesTheRuleThatDecided()
    {
        // A Disconnect leaves the account in place, and the administrator needs to know which rule's
        // Deprovisioning Action did that, exactly as they do for a Delete (#1811).
        var disconnectRule = ExportRule(1, 5, OutboundDeprovisionAction.Disconnect);
        var rules = RulesByMvoType(100, disconnectRule, ExportRule(1, 5, OutboundDeprovisionAction.Disconnect));

        var decision = _engine.DecideMvoDeletionExport(Cso(), 100, rules, existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        Assert.That(decision.WinningRule, Is.SameAs(disconnectRule));
    }

    [Test]
    public void DecideMvoDeletionExport_NoRuleMatchesTheCso_NamesNoRule()
    {
        var rules = RulesByMvoType(100, ExportRule(connectedSystemId: 99, csoTypeId: 5, OutboundDeprovisionAction.Disconnect));

        var decision = _engine.DecideMvoDeletionExport(Cso(), 100, rules, existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        Assert.That(decision.WinningRule, Is.Null);
    }

    [Test]
    public void DecideMvoDeletionExport_ADeleteRuleMatches_StagesADeleteCarryingTheSecondaryExternalId()
    {
        // The secondary external id (the DN, for LDAP) must travel on the decision: the CSO is disconnected
        // right after this and may be deleted by housekeeping before the export runs, so the connector can only
        // delete the right object if the identifier was preserved at decision time.
        var deleteRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete);
        var cso = Cso(secondaryExternalId: "cn=alice,ou=People,dc=corp");

        var decision = _engine.DecideMvoDeletionExport(cso, 100, RulesByMvoType(100, deleteRule), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.DeleteRuleWon));
            Assert.That(decision.WinningRule, Is.SameAs(deleteRule));
            Assert.That(decision.SecondaryExternalIdValue, Is.EqualTo("cn=alice,ou=People,dc=corp"));
            Assert.That(decision.SecondaryExternalIdAttribute, Is.Not.Null);
            Assert.That(decision.ExistingPendingExportToReuse, Is.Null);
            Assert.That(decision.MustReplaceExistingPendingExport, Is.False);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_RulesConflict_DeleteWinsAndTheConflictIsVisible()
    {
        // #655: Delete wins when matching rules disagree. The conflict is surfaced on the decision so the
        // orchestrator can log it; a silently-resolved conflict is how two administrators each believe their
        // rule is in charge.
        var deleteRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete);
        var disconnectRule = ExportRule(1, 5, OutboundDeprovisionAction.Disconnect);

        var decision = _engine.DecideMvoDeletionExport(
            Cso(), 100, RulesByMvoType(100, disconnectRule, deleteRule), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.WinningRule, Is.SameAs(deleteRule));
            Assert.That(decision.MatchingRuleCount, Is.EqualTo(2));
            Assert.That(decision.RulesConflicted, Is.True);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_AnAddOnRuleSaysDeleteOnAnAccountADisconnectRuleManages_OnlyDisconnects()
    {
        // #2826: the rule that manages an account decides what deleting its Metaverse Object does to it. An add-on rule
        // that only writes attributes never deletes an account another rule manages, whatever its own action says.
        var managingRule = ExportRule(1, 5, OutboundDeprovisionAction.Disconnect, id: 10);
        var addOnRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete, id: 11);
        var cso = Cso();
        cso.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, managingRule, DateTime.UtcNow);

        var decision = _engine.DecideMvoDeletionExport(cso, 100, RulesByMvoType(100, managingRule, addOnRule), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.False);
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.MatchingRulesDeclineDeletion));
            Assert.That(decision.WinningRule, Is.SameAs(managingRule));
            Assert.That(decision.RulesConflicted, Is.False, "only the managing rule decides, so there is nothing to resolve");
        }
    }

    [Test]
    public void DecideMvoDeletionExport_TheManagingRuleSaysDeleteAndAnAddOnSaysDisconnect_Deletes()
    {
        var managingRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete, id: 10);
        var addOnRule = ExportRule(1, 5, OutboundDeprovisionAction.Disconnect, id: 11);
        var cso = Cso();
        cso.RecordJoin(ConnectedSystemObjectJoinMethod.ExportMatching, managingRule, DateTime.UtcNow);

        var decision = _engine.DecideMvoDeletionExport(cso, 100, RulesByMvoType(100, addOnRule, managingRule), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.ExportChangeType, Is.EqualTo(PendingExportChangeType.Delete));
            Assert.That(decision.WinningRule, Is.SameAs(managingRule));
            Assert.That(decision.RulesConflicted, Is.False);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_TheManagingRuleIsDisabled_AnAddOnRuleStillDoesNotDelete()
    {
        // A disabled managing rule is paused, not gone: the account is still its to decide, so an add-on rule's Delete does
        // not take over. Deleting the Metaverse Object disconnects the account, as it does when no enabled rule matches.
        var disabledManagingRule = ExportRule(1, 5, OutboundDeprovisionAction.Disconnect, id: 10);
        var addOnRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete, id: 11);
        var cso = Cso();
        cso.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, disabledManagingRule, DateTime.UtcNow);

        var decision = _engine.DecideMvoDeletionExport(cso, 100, RulesByMvoType(100, addOnRule), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.False);
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.NoMatchingExportRule));
        }
    }

    [Test]
    public void DecideMvoDeletionExport_ADisableRuleMatches_StagesADisable()
    {
        var disableRule = ExportRule(1, 5, OutboundDeprovisionAction.Disable);

        var decision = _engine.DecideMvoDeletionExport(Cso(), 100, RulesByMvoType(100, disableRule), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.ExportChangeType, Is.EqualTo(PendingExportChangeType.Disable));
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.DisableRuleWon));
            Assert.That(decision.WinningRule, Is.SameAs(disableRule));
        }
    }

    [Test]
    public void DecideMvoDeletionExport_DeleteAndDisableRulesConflict_DeleteWins()
    {
        var deleteRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete);
        var disableRule = ExportRule(1, 5, OutboundDeprovisionAction.Disable);

        var decision = _engine.DecideMvoDeletionExport(Cso(), 100, RulesByMvoType(100, disableRule, deleteRule), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExportChangeType, Is.EqualTo(PendingExportChangeType.Delete));
            Assert.That(decision.WinningRule, Is.SameAs(deleteRule));
            Assert.That(decision.RulesConflicted, Is.True);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_DisableAndDisconnectRulesConflict_DisableWins()
    {
        // The stronger action wins, as Delete beats Disconnect (#655): an account one rule wants unusable is not
        // left enabled because another rule would only disconnect it.
        var disconnectRule = ExportRule(1, 5, OutboundDeprovisionAction.Disconnect);
        var disableRule = ExportRule(1, 5, OutboundDeprovisionAction.Disable);

        var decision = _engine.DecideMvoDeletionExport(Cso(), 100, RulesByMvoType(100, disconnectRule, disableRule), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.ExportChangeType, Is.EqualTo(PendingExportChangeType.Disable));
            Assert.That(decision.WinningRule, Is.SameAs(disableRule));
            Assert.That(decision.RulesConflicted, Is.True);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_AnExistingDeleteWhenTheRuleSaysDisable_IsReplaced()
    {
        var existing = new PendingExport { Id = Guid.NewGuid(), ChangeType = PendingExportChangeType.Delete };

        var decision = _engine.DecideMvoDeletionExport(
            Cso(), 100, RulesByMvoType(100, ExportRule(1, 5, OutboundDeprovisionAction.Disable)), existing, CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExistingPendingExportToReuse, Is.Null);
            Assert.That(decision.MustReplaceExistingPendingExport, Is.True);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_AnExistingDeletePendingExport_IsReusedNotDuplicated()
    {
        // PendingExports carries a unique index on ConnectedSystemObjectId, so a second Delete for the same CSO
        // is not merely wasteful: it is an INSERT that fails. Reuse is the collision policy.
        var existing = new PendingExport { Id = Guid.NewGuid(), ChangeType = PendingExportChangeType.Delete };

        var decision = _engine.DecideMvoDeletionExport(
            Cso(), 100, RulesByMvoType(100, ExportRule(1, 5, OutboundDeprovisionAction.Delete)), existing, CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.ExistingPendingExportToReuse, Is.SameAs(existing));
            Assert.That(decision.MustReplaceExistingPendingExport, Is.False);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_AnExistingPendingExportOfAnotherChangeType_IsReplaced()
    {
        var existing = new PendingExport { Id = Guid.NewGuid(), ChangeType = PendingExportChangeType.Update };

        var decision = _engine.DecideMvoDeletionExport(
            Cso(), 100, RulesByMvoType(100, ExportRule(1, 5, OutboundDeprovisionAction.Delete)), existing, CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.MustReplaceExistingPendingExport, Is.True);
            Assert.That(decision.ExistingPendingExportToReuse, Is.Null);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_CsoWithNoSecondaryExternalId_StillStagesButCarriesNoIdentifier()
    {
        // The braided code warned and staged anyway: a delete export without the identifier may still succeed
        // while the CSO row survives, and refusing to stage would leave the object undeleted silently.
        var decision = _engine.DecideMvoDeletionExport(
            Cso(secondaryExternalId: null), 100,
            RulesByMvoType(100, ExportRule(1, 5, OutboundDeprovisionAction.Delete)), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.SecondaryExternalIdValue, Is.Null);
            Assert.That(decision.SecondaryExternalIdAttribute, Is.Null);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_UnmanagedAccountAndTheDeleteRuleNeverCoveredIt_DisconnectsOnlyAndStagesNothing()
    {
        var deleteRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete, id: 20);

        var decision = _engine.DecideMvoDeletionExport(
            Cso(), 100, RulesByMvoType(100, deleteRule), existingPendingExport: null, coveringRuleIds: []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.False);
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.NoCoveringExportRule));
            Assert.That(decision.WinningRule, Is.Null);
            Assert.That(decision.MatchingRuleCount, Is.Zero);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_UnmanagedAccountAndTheDeleteRuleCoveredIt_StagesTheDelete()
    {
        var deleteRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete, id: 20);

        var decision = _engine.DecideMvoDeletionExport(
            Cso(), 100, RulesByMvoType(100, deleteRule), existingPendingExport: null, coveringRuleIds: [20]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.DeleteRuleWon));
            Assert.That(decision.WinningRule, Is.SameAs(deleteRule));
        }
    }

    [Test]
    public void DecideMvoDeletionExport_UnmanagedAccountAndOnlyTheDisconnectRuleCoveredIt_DisconnectsAndTheDeleteRuleHasNoSay()
    {
        var disconnectRule = ExportRule(1, 5, OutboundDeprovisionAction.Disconnect, id: 20);
        var deleteRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete, id: 21);

        var decision = _engine.DecideMvoDeletionExport(
            Cso(), 100, RulesByMvoType(100, deleteRule, disconnectRule), existingPendingExport: null, coveringRuleIds: [20]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.False);
            Assert.That(decision.Reason, Is.EqualTo(MvoDeletionExportReason.MatchingRulesDeclineDeletion));
            Assert.That(decision.WinningRule, Is.SameAs(disconnectRule));
            Assert.That(decision.MatchingRuleCount, Is.EqualTo(1));
            Assert.That(decision.RulesConflicted, Is.False);
        }
    }

    [Test]
    public void DecideMvoDeletionExport_ManagedAccountAndTheManagingRuleHasNoCoverageRow_StillDecidesByTheManagingRule()
    {
        // Coverage is for accounts no export rule manages; the managing rule decides by managing.
        var managingRule = ExportRule(1, 5, OutboundDeprovisionAction.Delete, id: 10);
        var cso = Cso();
        cso.RecordJoin(ConnectedSystemObjectJoinMethod.Provisioning, managingRule, DateTime.UtcNow);

        var decision = _engine.DecideMvoDeletionExport(
            cso, 100, RulesByMvoType(100, managingRule), existingPendingExport: null, coveringRuleIds: []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ShouldStageDeprovisioningExport, Is.True);
            Assert.That(decision.WinningRule, Is.SameAs(managingRule));
        }
    }

    [Test]
    public void DecideMvoDeletionExport_RuleMatchingIsOnSystemAndObjectTypeTogether_NotSystemAlone()
    {
        // A rule for the right system but the wrong Connected System Object Type must not match; the braided
        // filter was on the (system, object type) pair and the extraction must not widen it.
        var wrongTypeRule = ExportRule(connectedSystemId: 1, csoTypeId: 6, OutboundDeprovisionAction.Delete);

        var decision = _engine.DecideMvoDeletionExport(Cso(), 100, RulesByMvoType(100, wrongTypeRule), existingPendingExport: null, coveringRuleIds: CoveredByEveryRuleBuilt);

        Assert.That(decision.ShouldStageDeprovisioningExport, Is.False);
    }

    [Test]
    public void IsProvisioningNeverExported_PendingProvisioningCsoWithAnUnattemptedCreate_IsNeverExported()
    {
        // The object does not exist in the target system: the Create that would have made it has never been
        // sent. Deprovisioning it must cancel the Create, not stage a Delete for an object that was never there.
        var cso = Cso();
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        var unattemptedCreate = new PendingExport { ChangeType = PendingExportChangeType.Create, Status = PendingExportStatus.Pending };

        Assert.That(_engine.IsProvisioningNeverExported(cso, unattemptedCreate), Is.True);
    }

    [Test]
    public void IsProvisioningNeverExported_PendingProvisioningCsoWithNoPendingExport_HasBeenExportedSoIsNotNeverExported()
    {
        // No Pending Export does NOT mean nothing was sent; it means the opposite. Provisioning always stages a
        // Create with the CSO, and an auto-confirming export (the file-based path) deletes that Create the moment
        // it succeeds, while the CSO stays Pending Provisioning until an import sees the object. So a Pending
        // Provisioning CSO with no Pending Export is one whose Create WAS exported: the object exists in the
        // target system. Treating it as never exported cancelled the CSO and staged no Delete, orphaning a live
        // object in the target (reproduced on the dev stack: export, withdraw before the confirming import).
        var cso = Cso();
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;

        Assert.That(_engine.IsProvisioningNeverExported(cso, existingPendingExport: null), Is.False);
    }

    [TestCase(PendingExportStatus.Exported)]
    [TestCase(PendingExportStatus.ExportNotConfirmed)]
    [TestCase(PendingExportStatus.Executing)]
    public void IsProvisioningNeverExported_TheCreateHasLeftPendingStatus_MayExistInTheTargetSoIsNotNeverExported(PendingExportStatus status)
    {
        // Once a Create has been handed to a Connector the object may exist in the target system, confirmed or
        // not. Cancelling would strand it there, so the ordinary deprovisioning path must run.
        var cso = Cso();
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        var sentCreate = new PendingExport { ChangeType = PendingExportChangeType.Create, Status = status };

        Assert.That(_engine.IsProvisioningNeverExported(cso, sentCreate), Is.False);
    }

    [Test]
    public void IsProvisioningNeverExported_ThePendingCreateHasBeenAttempted_IsNotNeverExported()
    {
        // A Create that errored returns to Pending for retry, but the Connector was called: a partial success
        // in the target system cannot be ruled out, so this is not provably "never exported".
        var cso = Cso();
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        var attemptedCreate = new PendingExport
        {
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Pending,
            ErrorCount = 1,
            LastAttemptedAt = DateTime.UtcNow
        };

        Assert.That(_engine.IsProvisioningNeverExported(cso, attemptedCreate), Is.False);
    }

    [Test]
    public void IsProvisioningNeverExported_ExportedCreateWithAppendedPendingChanges_IsNotNeverExported()
    {
        // The append-not-replace staging path (ExportEvaluationServer.CreateOrUpdatePendingExportWithNoNetChangeAsync)
        // leaves a sent Create's Status at Exported and adds the new change as Pending on the SAME row -
        // never touching Status. A withdrawal in this window must still stage a Delete, never a cancellation
        // (cancelling would strand a live object in the target with nothing left in JIM to delete it).
        var cso = Cso();
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        var exportedCreateWithAppendedChange = new PendingExport
        {
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Exported,
            AttributeValueChanges =
            [
                new PendingExportAttributeValueChange
                {
                    AttributeId = 1,
                    Status = PendingExportAttributeChangeStatus.Pending,
                    StringValue = "Appended Value"
                }
            ]
        };

        Assert.That(_engine.IsProvisioningNeverExported(cso, exportedCreateWithAppendedChange), Is.False);
    }

    [Test]
    public void IsProvisioningNeverExported_ACsoThatIsNotPendingProvisioning_IsNotNeverExported()
    {
        // A Normal CSO represents a live object in the target system, whatever Pending Export it carries.
        var cso = Cso();
        cso.Status = ConnectedSystemObjectStatus.Normal;
        var create = new PendingExport { ChangeType = PendingExportChangeType.Create, Status = PendingExportStatus.Pending };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_engine.IsProvisioningNeverExported(cso, create), Is.False);
            Assert.That(_engine.IsProvisioningNeverExported(cso, existingPendingExport: null), Is.False);
        }
    }

    #region CanJoinReplacePendingProvisioning (#3318)

    private static ConnectedSystemObject WaitingCso()
    {
        var cso = Cso();
        cso.Status = ConnectedSystemObjectStatus.PendingProvisioning;
        return cso;
    }

    [Test]
    public void CanJoinReplacePendingProvisioning_AnUnsentCreate_GivesWay()
    {
        // The object waiting for a Create JIM never sent is not in the target system: an object an import found there,
        // matched to the same Metaverse Object, takes its place.
        var waiting = WaitingCso();
        var create = new PendingExport { ChangeType = PendingExportChangeType.Create, Status = PendingExportStatus.Pending };

        Assert.That(_engine.CanJoinReplacePendingProvisioning(waiting, create, waiting.TypeId), Is.True);
    }

    [Test]
    public void CanJoinReplacePendingProvisioning_ACreateTheTargetRefused_GivesWay()
    {
        // The restored-account case: the Create was sent and refused (an account restored in Microsoft Entra ID holds
        // the user principal name), and it is back at Pending to retry. The target never accepted it, so the waiting
        // object stands for nothing there, unlike IsProvisioningNeverExported, which must rule out a partial success
        // before it cancels without a Delete. Here the join keeps the account the import found, so nothing is stranded.
        var waiting = WaitingCso();
        var refused = new PendingExport
        {
            ChangeType = PendingExportChangeType.Create,
            Status = PendingExportStatus.Pending,
            ErrorCount = 3,
            LastAttemptedAt = DateTime.UtcNow,
            LastErrorMessage = "Another object with the same value for property userPrincipalName already exists."
        };

        Assert.That(_engine.CanJoinReplacePendingProvisioning(waiting, refused, waiting.TypeId), Is.True);
    }

    [Test]
    public void CanJoinReplacePendingProvisioning_AParkedCreate_GivesWay()
    {
        // A Parked Create waits on something before it is sent: the target has not accepted it either.
        var waiting = WaitingCso();
        var parked = new PendingExport { ChangeType = PendingExportChangeType.Create, Status = PendingExportStatus.Parked };

        Assert.That(_engine.CanJoinReplacePendingProvisioning(waiting, parked, waiting.TypeId), Is.True);
    }

    [TestCase(PendingExportStatus.Exported)]
    [TestCase(PendingExportStatus.ExportNotConfirmed)]
    [TestCase(PendingExportStatus.Executing)]
    public void CanJoinReplacePendingProvisioning_ACreateTheTargetMayHaveAccepted_DoesNotGiveWay(PendingExportStatus status)
    {
        // Once the target may have made the object, the waiting object may stand for it: a second object matching the
        // same Metaverse Object is still refused the join, as before.
        var waiting = WaitingCso();
        var create = new PendingExport { ChangeType = PendingExportChangeType.Create, Status = status };

        Assert.That(_engine.CanJoinReplacePendingProvisioning(waiting, create, waiting.TypeId), Is.False);
    }

    [Test]
    public void CanJoinReplacePendingProvisioning_NoPendingExport_DoesNotGiveWay()
    {
        // No Pending Export on a Pending Provisioning object means an auto-confirming export sent its Create: the object
        // exists in the target.
        var waiting = WaitingCso();

        Assert.That(_engine.CanJoinReplacePendingProvisioning(waiting, existingPendingExport: null, waiting.TypeId), Is.False);
    }

    [Test]
    public void CanJoinReplacePendingProvisioning_APendingUpdateRatherThanACreate_DoesNotGiveWay()
    {
        var waiting = WaitingCso();
        var update = new PendingExport { ChangeType = PendingExportChangeType.Update, Status = PendingExportStatus.Pending };

        Assert.That(_engine.CanJoinReplacePendingProvisioning(waiting, update, waiting.TypeId), Is.False);
    }

    [Test]
    public void CanJoinReplacePendingProvisioning_AnObjectNotPendingProvisioning_DoesNotGiveWay()
    {
        // A Normal object stands for a live object in the target, whatever Pending Export it carries.
        var joined = Cso();
        joined.Status = ConnectedSystemObjectStatus.Normal;
        var create = new PendingExport { ChangeType = PendingExportChangeType.Create, Status = PendingExportStatus.Pending };

        Assert.That(_engine.CanJoinReplacePendingProvisioning(joined, create, joined.TypeId), Is.False);
    }

    [Test]
    public void CanJoinReplacePendingProvisioning_AnObjectOfAnotherObjectType_DoesNotGiveWay()
    {
        // A group found by an import never takes the place of the user account waiting for the same Metaverse Object.
        var waiting = WaitingCso();
        var create = new PendingExport { ChangeType = PendingExportChangeType.Create, Status = PendingExportStatus.Pending };

        Assert.That(_engine.CanJoinReplacePendingProvisioning(waiting, create, waiting.TypeId + 1), Is.False);
    }

    #endregion

    #region IsExportedCreateUnseenByCompleteRead

    [Test]
    public void IsExportedCreateUnseenByCompleteRead_CompleteReadSawObjectsButNotThisOne_ReturnsTrue()
    {
        Assert.That(_engine.IsExportedCreateUnseenByCompleteRead(readEveryObjectInScope: true, totalObjectsImported: 1, wasSeen: false),
            Is.True);
    }

    [Test]
    public void IsExportedCreateUnseenByCompleteRead_ObjectWasSeen_ReturnsFalse()
    {
        // Whatever this run read, if it included this object (by External Id, or the CSO was otherwise
        // processed this run), it is confirmed present and must never be marked for retry.
        Assert.That(_engine.IsExportedCreateUnseenByCompleteRead(readEveryObjectInScope: true, totalObjectsImported: 1, wasSeen: true),
            Is.False);
    }

    [Test]
    public void IsExportedCreateUnseenByCompleteRead_RunReadOnlyChanges_ReturnsFalseEvenWhenUnseen()
    {
        // A Delta Import that read only changes says nothing about an object missing from its payload: unlike a Full
        // Import, or a Delta Import whose Connector read every object instead (#2720), it is not a complete snapshot.
        Assert.That(_engine.IsExportedCreateUnseenByCompleteRead(readEveryObjectInScope: false, totalObjectsImported: 1, wasSeen: false),
            Is.False);
    }

    [Test]
    public void IsExportedCreateUnseenByCompleteRead_NoObjectsImportedAtAll_ReturnsFalse()
    {
        // Mirrors deletion detection's own "no objects imported means do nothing" guard: a complete read
        // that returned literally nothing may itself be the symptom of a connector/configuration problem, so
        // it must not be read as proof that every outstanding Create is now absent.
        Assert.That(_engine.IsExportedCreateUnseenByCompleteRead(readEveryObjectInScope: true, totalObjectsImported: 0, wasSeen: false),
            Is.False);
    }

    #endregion

    [Test]
    public void WorkingSet_ADecisionRecordedForACso_IsReturnedOnTheSecondAsk()
    {
        // The in-run working set is what replaces reading back this run's own staged decisions from the
        // database: "what have we already decided about this CSO" becomes a dictionary hit, and a second
        // evaluation path touching the same CSO in one run cannot stage a duplicate.
        var workingSet = new ExportEvaluationWorkingSet();
        var csoId = Guid.NewGuid();
        var decision = MvoDeletionExportDecision.DisconnectOnly(MvoDeletionExportReason.NoMatchingExportRule);

        workingSet.RecordDeleteDecision(csoId, decision);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(workingSet.TryGetDeleteDecision(csoId, out var found), Is.True);
            Assert.That(found, Is.EqualTo(decision));
        }
    }

    [Test]
    public void WorkingSet_ACsoNoDecisionWasRecordedFor_ReportsNone()
    {
        Assert.That(new ExportEvaluationWorkingSet().TryGetDeleteDecision(Guid.NewGuid(), out _), Is.False);
    }

    [Test]
    public void WorkingSet_ACancelledProvisioningIsRecorded_IsReturnedInCancelledProvisionings()
    {
        // The working set is what lets the worker report every provisioning cancellation an evaluation run made
        // (real run or per-MVO fallback alike) as a ProvisioningCancelled outcome once the run finishes.
        var workingSet = new ExportEvaluationWorkingSet();
        var cancellation = new CancelledProvisioning(Guid.NewGuid(), ConnectedSystemId: 3, Guid.NewGuid(), ConnectedSystemObjectTypeId: 30);

        workingSet.RecordCancelledProvisioning(cancellation);

        Assert.That(workingSet.CancelledProvisionings, Is.EquivalentTo(new[] { cancellation }));
    }

    [Test]
    public void WorkingSet_NoCancellationsRecorded_CancelledProvisioningsIsEmpty()
    {
        Assert.That(new ExportEvaluationWorkingSet().CancelledProvisionings, Is.Empty);
    }

    private static ConnectedSystemObject Cso(string? secondaryExternalId = "cn=test,dc=corp")
    {
        var cso = new ConnectedSystemObject
        {
            Id = Guid.NewGuid(),
            ConnectedSystemId = 1,
            TypeId = 5
        };

        if (secondaryExternalId != null)
        {
            const int secondaryIdAttributeId = 42;
            cso.SecondaryExternalIdAttributeId = secondaryIdAttributeId;
            cso.AttributeValues.Add(new ConnectedSystemObjectAttributeValue
            {
                Id = Guid.NewGuid(),
                AttributeId = secondaryIdAttributeId,
                Attribute = new ConnectedSystemObjectTypeAttribute { Id = secondaryIdAttributeId, Name = "dn" },
                StringValue = secondaryExternalId
            });
        }

        return cso;
    }

    private static SyncRule ExportRule(int connectedSystemId, int csoTypeId, OutboundDeprovisionAction action, int id = 0)
    {
        // Rules built without an id get a unique one, so coverage can name each of them.
        var ruleId = id != 0 ? id : Interlocked.Increment(ref _nextGeneratedRuleId);
        RuleIdsBuiltInThisTest.Add(ruleId);
        return NewExportRule(connectedSystemId, csoTypeId, action, ruleId);
    }

    private static SyncRule NewExportRule(int connectedSystemId, int csoTypeId, OutboundDeprovisionAction action, int id) => new()
    {
        Id = id,
        Name = $"Export rule ({action})",
        ConnectedSystemId = connectedSystemId,
        ConnectedSystemObjectTypeId = csoTypeId,
        MetaverseObjectTypeId = 100,
        Direction = SyncRuleDirection.Export,
        Enabled = true,
        OutboundDeprovisionAction = action
    };

    private static Dictionary<int, List<SyncRule>> RulesByMvoType(int mvoTypeId, params SyncRule[] rules) =>
        rules.Length == 0 ? new Dictionary<int, List<SyncRule>>() : new Dictionary<int, List<SyncRule>> { [mvoTypeId] = rules.ToList() };
}
