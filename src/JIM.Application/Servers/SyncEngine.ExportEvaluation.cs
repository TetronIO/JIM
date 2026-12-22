// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;

namespace JIM.Application.Servers;

/// <summary>
/// Outbound (export) evaluation decisions, extracted from <see cref="ExportEvaluationServer"/> as part of the
/// #288 unbraiding: the server keeps orchestration, data access and the apply step; the verdicts live here,
/// pure, so the real run and a preview call one implementation of the semantics.
/// </summary>
public partial class SyncEngine
{
    /// <summary>
    /// Decides whether deleting a Metaverse Object stages a Delete export for one of its joined CSOs, per the
    /// #655 semantics: the matching export Synchronisation Rules' OutboundDeprovisionAction drives the verdict,
    /// Delete wins a conflict, and the one-Pending-Export-per-CSO collision policy chooses reuse, replace or
    /// create. The disconnect itself is unconditional and is the orchestrator's to apply; this decision covers
    /// only the export half.
    /// </summary>
    /// <param name="cso">The joined CSO, carrying its attribute values so the secondary external identifier can
    /// be captured at decision time (the CSO may be gone before the export runs).</param>
    /// <param name="metaverseObjectTypeId">The deleted Metaverse Object's type id, or null when the object
    /// carries no type and no rule can be matched.</param>
    /// <param name="exportRulesByMetaverseObjectTypeId">Enabled export Synchronisation Rules grouped by
    /// Metaverse Object Type id, as the orchestrator's cache holds them.</param>
    /// <param name="existingPendingExport">The Pending Export already attached to the CSO, if any; the caller
    /// resolves this from its batched pre-read or the run's working set, never from a per-object query.</param>
    /// <param name="coveringRuleIds">The ids of the export rules that have covered the CSO (they hold a coverage record for it).
    /// Where no export rule manages the account, only these rules have a say: a rule that never had it does not decide what
    /// deleting its Metaverse Object does to it. Ignored for an account an export rule manages.</param>
    public MvoDeletionExportDecision DecideMvoDeletionExport(
        ConnectedSystemObject cso,
        int? metaverseObjectTypeId,
        IReadOnlyDictionary<int, List<SyncRule>> exportRulesByMetaverseObjectTypeId,
        PendingExport? existingPendingExport,
        IReadOnlyCollection<int> coveringRuleIds)
    {
        if (metaverseObjectTypeId == null)
            return MvoDeletionExportDecision.DisconnectOnly(MvoDeletionExportReason.NoMetaverseObjectType);

        if (!exportRulesByMetaverseObjectTypeId.TryGetValue(metaverseObjectTypeId.Value, out var typeExportRules))
            return MvoDeletionExportDecision.DisconnectOnly(MvoDeletionExportReason.NoMatchingExportRule);

        // A rule matches on the full (Connected System, Connected System Object Type) pair; matching on the
        // system alone would let a rule for one object type deprovision another's objects.
        var matchingRules = typeExportRules
            .Where(r => r.ConnectedSystemId == cso.ConnectedSystemId && r.ConnectedSystemObjectTypeId == cso.TypeId)
            .ToList();

        // The export rule that manages the account decides what deleting its Metaverse Object does to it (#2826): another rule
        // covering it only adds attributes, and its Deprovisioning Action does not apply. A managing rule that is disabled is
        // not among the enabled rules, so nothing decides and the account is only disconnected.
        if (ManagingExportRuleId(cso) is { } managingRuleId)
            matchingRules = matchingRules.Where(r => r.Id == managingRuleId).ToList();

        if (matchingRules.Count == 0)
            return MvoDeletionExportDecision.DisconnectOnly(MvoDeletionExportReason.NoMatchingExportRule);

        // No export rule manages the account, so only a rule that has covered it has a say over it. A rule that never had the
        // account has nothing to deprovision; the Metaverse Object's deletion only disconnects it.
        if (ManagingExportRuleId(cso) == null)
        {
            matchingRules = matchingRules.Where(r => coveringRuleIds.Contains(r.Id)).ToList();
            if (matchingRules.Count == 0)
                return MvoDeletionExportDecision.DisconnectOnly(MvoDeletionExportReason.NoCoveringExportRule);
        }

        // Where no export rule manages the account, the strongest action wins a conflict: Delete, then Disable (#2085), then
        // Disconnect (#655).
        var winningRule = matchingRules.Find(r => r.OutboundDeprovisionAction == OutboundDeprovisionAction.Delete)
                          ?? matchingRules.Find(r => r.OutboundDeprovisionAction == OutboundDeprovisionAction.Disable);
        if (winningRule == null)
        {
            // Every matching rule says Disconnect, so the first of them is named as the one that decided: the account
            // is left in place, and the outcome reporting that says which rule's action did it (#1811).
            return MvoDeletionExportDecision.DisconnectOnly(
                MvoDeletionExportReason.MatchingRulesDeclineDeletion, matchingRules.Count) with { WinningRule = matchingRules[0] };
        }

        // Captured now because the CSO is disconnected immediately after this decision and may be deleted by
        // housekeeping before the export runs; connectors like LDAP need the identifier preserved to delete the
        // right object. A CSO with none still stages: refusing would leave the object undeleted silently.
        var secondaryIdAttributeValue = cso.SecondaryExternalIdAttributeValue;
        var hasSecondaryId = secondaryIdAttributeValue?.Attribute != null &&
                             !string.IsNullOrEmpty(secondaryIdAttributeValue.StringValue);

        var changeType = ExportChangeTypeFor(winningRule.OutboundDeprovisionAction);
        var reuseExisting = existingPendingExport?.ChangeType == changeType;

        return new MvoDeletionExportDecision
        {
            ShouldStageDeprovisioningExport = true,
            ExportChangeType = changeType,
            Reason = changeType == PendingExportChangeType.Disable ? MvoDeletionExportReason.DisableRuleWon : MvoDeletionExportReason.DeleteRuleWon,
            WinningRule = winningRule,
            MatchingRuleCount = matchingRules.Count,
            RulesConflicted = matchingRules.Count > 1 &&
                              matchingRules.Exists(r => r.OutboundDeprovisionAction != winningRule.OutboundDeprovisionAction),
            ExistingPendingExportToReuse = reuseExisting ? existingPendingExport : null,
            MustReplaceExistingPendingExport = existingPendingExport != null && !reuseExisting,
            SecondaryExternalIdValue = hasSecondaryId ? secondaryIdAttributeValue!.StringValue : null,
            SecondaryExternalIdAttribute = hasSecondaryId ? secondaryIdAttributeValue!.Attribute : null
        };
    }

    /// <summary>
    /// Decides what an export Synchronisation Rule's OutboundDeprovisionAction means for a CSO that has fallen
    /// out of the rule's scope: disconnect (withdrawing a Delete queued under an earlier Delete action, unless it has
    /// already been sent), stage a Delete export (with the one-Pending-Export-per-CSO collision policy choosing reuse,
    /// replace or create), or nothing at all for an action this engine does not recognise.
    /// An unrecognised action is deliberately not defaulted to disconnect: deprovisioning semantics are never
    /// guessed at, and the orchestrator surfaces the non-action as a warning.
    /// </summary>
    /// <param name="exportRule">The export Synchronisation Rule the CSO fell out of scope for.</param>
    /// <param name="existingPendingExport">The Pending Export already attached to the CSO, if any; the caller
    /// resolves this from the run's working set or the database.</param>
    public OutOfScopeDeprovisioningDecision DecideOutOfScopeDeprovisioning(
        SyncRule exportRule,
        PendingExport? existingPendingExport)
    {
        switch (exportRule.OutboundDeprovisionAction)
        {
            case OutboundDeprovisionAction.Disconnect:
                // A Delete queued while the rule said Delete (#1970). Once sent, the object is gone or going from the
                // Connected System, so there is nothing left to disconnect and the confirming import finishes it. Until
                // then it is withdrawn: the account stays, so exporting the Delete would remove an account the run
                // reports keeping. A queued Update is not touched here: when the join is broken the export withdraws an unjoined account's changes,
                // and when it is kept (#3170) the caller withdraws the departing rule's changes (SelectQueuedChangesOfDepartingRule).
                if (existingPendingExport != null && existingPendingExport.ChangeType.IsDeprovisioning())
                {
                    return existingPendingExport.Status is PendingExportStatus.Executing or PendingExportStatus.Exported
                        ? new OutOfScopeDeprovisioningDecision { Action = OutOfScopeDeprovisioningAction.DeprovisioningAlreadySent }
                        : new OutOfScopeDeprovisioningDecision
                        {
                            Action = OutOfScopeDeprovisioningAction.Disconnect,
                            ExistingDeprovisioningToWithdraw = existingPendingExport
                        };
                }

                return new OutOfScopeDeprovisioningDecision { Action = OutOfScopeDeprovisioningAction.Disconnect };

            case OutboundDeprovisionAction.Delete:
            case OutboundDeprovisionAction.Disable:
                // A queued deprovisioning export of the other kind is replaced, not reused: the rule's action changed.
                var changeType = ExportChangeTypeFor(exportRule.OutboundDeprovisionAction);
                var reuseExisting = existingPendingExport?.ChangeType == changeType;
                return new OutOfScopeDeprovisioningDecision
                {
                    Action = OutOfScopeDeprovisioningAction.StageDeprovisioningExport,
                    ExportChangeType = changeType,
                    ExistingPendingExportToReuse = reuseExisting ? existingPendingExport : null,
                    MustReplaceExistingPendingExport = existingPendingExport != null && !reuseExisting
                };

            default:
                return new OutOfScopeDeprovisioningDecision { Action = OutOfScopeDeprovisioningAction.UnknownAction };
        }
    }

    /// <inheritdoc />
    public bool ShouldReEnableReturningAccount(
        ConnectedSystemObject cso,
        IReadOnlyCollection<SyncRule> coveringRules,
        string? disableAttributeName)
    {
        if (cso.DisabledByJimAt == null)
            return false;

        if (!coveringRules.Any(rule => rule is { OutboundDeprovisionAction: OutboundDeprovisionAction.Disable, ReEnableOnReturn: true }))
            return false;

        return disableAttributeName == null || !coveringRules
            .SelectMany(rule => rule.AttributeFlowRules)
            .Any(mapping => mapping.Enabled &&
                            string.Equals(mapping.TargetConnectedSystemAttribute?.Name, disableAttributeName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The Pending Export change a deprovisioning action stages: Disable for Disable, otherwise Delete.</summary>
    private static PendingExportChangeType ExportChangeTypeFor(OutboundDeprovisionAction action) =>
        action == OutboundDeprovisionAction.Disable ? PendingExportChangeType.Disable : PendingExportChangeType.Delete;

    /// <summary>
    /// Decides whether a CSO's provisioning was provably never exported, in which case deprovisioning it means
    /// cancelling the provisioning (removing the Create and the CSO) rather than staging a Delete or leaving the
    /// CSO behind disconnected. The object does not exist in the target system, so a Delete would ask a
    /// Connector to remove something that was never there, with no identifier to remove it by; and the CSO,
    /// holding no external ID, is invisible to import deletion detection, so nothing would ever confirm it away.
    /// "Provably" is deliberately strict, because the cost of a wrong "never exported" is an object orphaned in
    /// the target system with nothing left in JIM to delete it. The only proof is the unsent Create itself: still
    /// attached, still Pending, never attempted. Anything else means the ordinary deprovisioning decision runs.
    /// </summary>
    /// <param name="cso">The CSO being deprovisioned.</param>
    /// <param name="existingPendingExport">The Pending Export already attached to the CSO, if any. None at all is
    /// NOT never exported; it is the opposite. Provisioning always stages a Create alongside the CSO, and an
    /// auto-confirming export (the file-based path) deletes that Create the moment it succeeds while the CSO
    /// stays Pending Provisioning until an import sees the object, so a Pending Provisioning CSO with no Pending
    /// Export is one whose Create has been exported.</param>
    public bool IsProvisioningNeverExported(ConnectedSystemObject cso, PendingExport? existingPendingExport) =>
        cso.Status == ConnectedSystemObjectStatus.PendingProvisioning &&
        existingPendingExport != null && IsUnsentCreate(existingPendingExport);

    /// <inheritdoc cref="ISyncEngine.CanJoinReplacePendingProvisioning"/>
    public bool CanJoinReplacePendingProvisioning(ConnectedSystemObject waitingCso, PendingExport? existingPendingExport, int joiningObjectTypeId) =>
        JoinCanReplacePendingProvisioning(waitingCso, existingPendingExport, joiningObjectTypeId);

    /// <summary>The decision <see cref="CanJoinReplacePendingProvisioning"/> makes, for callers that hold no engine.</summary>
    internal static bool JoinCanReplacePendingProvisioning(ConnectedSystemObject waitingCso, PendingExport? existingPendingExport, int joiningObjectTypeId) =>
        waitingCso.Status == ConnectedSystemObjectStatus.PendingProvisioning &&
        waitingCso.TypeId == joiningObjectTypeId &&
        existingPendingExport is { ChangeType: PendingExportChangeType.Create, Status: PendingExportStatus.Pending or PendingExportStatus.Parked };

    /// <summary>
    /// Decides whether an exported Create Pending Export, for a Pending Provisioning CSO absent from an
    /// import that read every object in its scope, must be marked for retry. Reconciliation
    /// (<see cref="ReconcileCsoAgainstPendingExport"/>) only ever runs for a CSO an import actually
    /// returned and matched, so a CSO genuinely absent from every subsequent import never reaches it:
    /// without this decision, its exported Create sits Status Exported forever
    /// (<c>ExportExecutionServer.IsReadyForExecution</c> refuses to re-execute a Create with Status
    /// Exported, since re-sending it would normally mean asking the connector to create a duplicate of
    /// an object that already exists there), and the CSO never leaves Pending Provisioning.
    /// </summary>
    /// <param name="readEveryObjectInScope">Whether the run read every object in its scope: a Full Import, or a Delta
    /// Import whose Connector read everything instead of its changes (#2720). Only such a run can prove absence; a Delta
    /// Import that read changes reports only those, so an object missing from its payload says nothing about whether it
    /// still exists.</param>
    /// <param name="totalObjectsImported">How many objects the run read from the Connected System in
    /// total, across every object type. Mirrors the "no objects imported means do nothing" guard
    /// deletion detection applies (<c>SyncImportTaskProcessor.PerformImportAsync</c>): a complete read
    /// that read literally nothing may itself be the symptom of a connector or configuration problem,
    /// so it must not be read as proof that every outstanding Create is now absent.</param>
    /// <param name="wasSeen">Whether this Connected System Object's External Id appeared in the run's
    /// payload (or the object was otherwise processed this run).</param>
    public bool IsExportedCreateUnseenByCompleteRead(bool readEveryObjectInScope, int totalObjectsImported, bool wasSeen) =>
        readEveryObjectInScope &&
        totalObjectsImported > 0 &&
        !wasSeen;

    /// <summary>
    /// Decides whether a disconnect that removed a Metaverse Object's last connector should stamp
    /// LastConnectorDisconnectedDate, starting the deletion grace period. Only a Projected object whose Type's
    /// Deletion Rule is WhenLastConnectorDisconnected qualifies; an Internal object, or one with no Type loaded, is
    /// never marked. The caller supplies how many connectors remain, counted from what is joined to the object, never
    /// from its in-memory <c>ConnectedSystemObjects</c>, which holds only the connectors the run happened to load
    /// alongside it (#2598).
    /// </summary>
    /// <param name="mvo">The Metaverse Object the CSO was just disconnected from.</param>
    /// <param name="remainingConnectorCount">How many Connected System Objects are still joined to it once the
    /// disconnect is written.</param>
    public bool ShouldMarkLastConnectorDisconnected(MetaverseObject mvo, int remainingConnectorCount) =>
        remainingConnectorCount == 0 &&
        mvo.Origin == MetaverseObjectOrigin.Projected &&
        mvo.Type?.DeletionRule == MetaverseObjectDeletionRule.WhenLastConnectorDisconnected;
}
