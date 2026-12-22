// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System;
using System.Collections.Generic;
using System.Linq;
using JIM.Models.Activities;
using NUnit.Framework;

namespace JIM.Models.Tests.Activities;

/// <summary>
/// <see cref="ActivityRunProfileExecutionItemSyncOutcomeType"/> is persisted by ordinal, and its rows are the audit
/// record of what synchronisation did. Inserting a value in the middle, or reordering two, silently re-labels every
/// historical outcome already in a customer's database: a run that projected objects would read back as having
/// deleted them, and nothing would fail. The enum is therefore append-only, and this pins every existing ordinal so
/// that a reorder fails here rather than in production.
///
/// Adding a value is expected; add it to the end, and add its ordinal to the map below in the same change.
/// </summary>
[TestFixture]
public class SyncOutcomeTypeOrdinalTests
{
    /// <summary>
    /// Every value and the ordinal it is stored as. Do not edit an existing entry; append.
    /// </summary>
    private static readonly Dictionary<ActivityRunProfileExecutionItemSyncOutcomeType, int> ExpectedOrdinals = new()
    {
        [ActivityRunProfileExecutionItemSyncOutcomeType.CsoAdded] = 0,
        [ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated] = 1,
        [ActivityRunProfileExecutionItemSyncOutcomeType.CsoDeleted] = 2,
        [ActivityRunProfileExecutionItemSyncOutcomeType.DeletionDetected] = 3,
        [ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed] = 4,
        [ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed] = 5,
        [ActivityRunProfileExecutionItemSyncOutcomeType.Projected] = 6,
        [ActivityRunProfileExecutionItemSyncOutcomeType.Joined] = 7,
        [ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow] = 8,
        [ActivityRunProfileExecutionItemSyncOutcomeType.Disconnected] = 9,
        [ActivityRunProfileExecutionItemSyncOutcomeType.DisconnectedOutOfScope] = 10,
        [ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted] = 11,
        [ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection] = 12,
        [ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned] = 13,
        [ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated] = 14,
        [ActivityRunProfileExecutionItemSyncOutcomeType.Exported] = 15,
        [ActivityRunProfileExecutionItemSyncOutcomeType.Deprovisioned] = 16,
        [ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionScheduled] = 17,
        [ActivityRunProfileExecutionItemSyncOutcomeType.AssertedNull] = 18,
        [ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor] = 19,

        // Configuration change preview (#827). These describe what *would* happen and are never written by a
        // synchronisation run; they exist here rather than in a parallel enum so a preview delta and a sync outcome
        // speak one vocabulary.
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallInScope] = 20,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldFallOutOfScope] = 21,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldBecomeDeletionEligible] = 22,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldCeaseToBeDeletionEligible] = 23,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldChangeDeletionEligibleDate] = 24,

        // The delete-flavoured sibling of PendingExportCreated (14): staging a Pending Export whose
        // ChangeType is Delete. Before this existed, a deprovisioning cascade was indistinguishable
        // from an attribute update in the causality views.
        [ActivityRunProfileExecutionItemSyncOutcomeType.DeprovisionQueued] = 25,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldDisconnectFromMetaverseObject] = 26,

        // Synchronisation Rule destructive-toggle preview (#1115): the fates the two Class A toggles decide.
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDeleteExport] = 27,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldRemainJoined] = 28,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldChangeDeprovisionAction] = 29,

        // Synchronisation Rule Attribute Flow preview (#1437): the proposed mapping that would not evaluate at all,
        // so the attribute it targets is not written.
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldFailAttributeFlow] = 30,

        // Object Matching preview (#1457): how a matching rule change moves an unjoined object's join.
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldJoinDifferentMetaverseObject] = 31,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldJoinInsteadOfProject] = 32,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldProjectInsteadOfJoin] = 33,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldMatchAmbiguously] = 34,

        // Synchronisation Rule behaviour toggle preview (#1462): what a rule stops doing.
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldStopProjecting] = 35,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldStopProvisioning] = 36,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldStopCorrectingDrift] = 37,

        // Connected System schema selection preview (#1475): what deselecting stops, and what the obsoletion recall
        // toggle does to the values already contributed.
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldStopBeingImported] = 38,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldResumeBeingImported] = 39,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldWithdrawContributedValues] = 40,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldRetainContributedValues] = 41,

        // Recall gate observability (#1570): values preserved as last known state because no import source remains.
        [ActivityRunProfileExecutionItemSyncOutcomeType.ValuesPreserved] = 42,

        // The cancellation counterpart of MvoDeletionScheduled (17): a rejoin undid the disconnection that
        // scheduled a grace-period deletion (#1620).
        [ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionCancelled] = 43,

        // Export-side scope transitions for the Synchronisation Rule scope preview: a Metaverse Object leaving or
        // entering an export rule's scope was reported through the import-side values (20, 21) and labelled as
        // import scope, a direction an export rule does not have.
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldLeaveExportScope] = 44,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldEnterExportScope] = 45,

        // Provisioning withdrawn before it was ever exported: a Metaverse Object deletion or a
        // scope exit cancelled a still-PendingProvisioning Connected System Object outright rather than
        // deprovisioning it.
        [ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled] = 46,

        // Unique Value Generation (#242): generation, retirement and Collision Remediation outcomes (Adopted is
        // retired, never written, and kept only so the ordinals after it stay fixed).
        [ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAssigned] = 47,
        [ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAdopted] = 48,
        [ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRetired] = 49,
        [ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRemediated] = 50,

        // A joined Connected System Object left import scope under an Inbound Out-of-Scope Action of RemainJoined
        // and kept its Metaverse Object join (#1649). It used to be recorded as a stray AttributeFlow (8).
        [ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin] = 51,

        // Connected System deletion impact preview (#134): a contributed value taken over by another Connected System,
        // with a changed or an identical value, and a corrective update staged to a target Connected System.
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldTakeOverContributedValue] = 52,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldTakeOverSameValue] = 53,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageUpdateExport] = 54,

        // A scope exit under a Disconnect Deprovisioning Action broke the join to the object in the target system and
        // left it in place (#1966): the Disconnect sibling of DeprovisionQueued (25), with nothing exported.
        [ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected] = 55,

        // Full Synchronisation preview (#1530): an object the run would leave as it is, and one it would fail with an
        // error no more specific transition names.
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldNotChange] = 56,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldFail] = 57,
        [ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn] = 58,

        // Generated Value Forms (#2023): a generated value held back until the values built from it can be worked out,
        // and the candidates passed over because a value built from them was already held.
        [ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueWaiting] = 59,
        [ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueCandidatesSkipped] = 60,
        [ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule] = 61,
        [ActivityRunProfileExecutionItemSyncOutcomeType.WouldStageDisableExport] = 62,
        [ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled] = 63,
        [ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept] = 64,

        // An exported change the import does not show, held while an eventually consistent Connected System settles (#3210).
        [ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation] = 65,
        [ActivityRunProfileExecutionItemSyncOutcomeType.AccountReEnableQueued] = 66
    };

    [Test]
    public void SyncOutcomeType_EveryValue_KeepsItsPersistedOrdinal()
    {
        var drifted = ExpectedOrdinals
            .Where(pair => (int)pair.Key != pair.Value)
            .Select(pair => $"{pair.Key} is {(int)pair.Key}, expected {pair.Value}")
            .ToList();

        Assert.That(drifted, Is.Empty,
            "an outcome type's ordinal changed, which silently re-labels every outcome row already persisted: " +
            string.Join("; ", drifted));
    }

    [Test]
    public void SyncOutcomeType_EveryDeclaredValue_IsPinned()
    {
        var unpinned = Enum.GetValues<ActivityRunProfileExecutionItemSyncOutcomeType>()
            .Where(value => !ExpectedOrdinals.ContainsKey(value))
            .ToList();

        Assert.That(unpinned, Is.Empty,
            "new outcome type(s) not pinned in this test: " + string.Join(", ", unpinned) +
            ". Append them here with the ordinal they were assigned, so a later reorder is caught.");
    }
}
