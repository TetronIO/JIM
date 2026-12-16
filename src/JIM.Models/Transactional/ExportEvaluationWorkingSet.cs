// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Logic;
using JIM.Models.Sync;

namespace JIM.Models.Transactional;

/// <summary>
/// What one export evaluation run has already decided, keyed by CSO (#288 plan Phase 1a).
/// </summary>
/// <remarks>
/// The braided implementation answered "what has this run already staged for this CSO?" by reading its own
/// writes back from the database, which is both a round trip and the reason evaluation could not run without
/// persisting. With decisions accumulated here, a second evaluation path touching the same CSO in one run gets
/// the already-made decision from a dictionary instead, and the database is only consulted for Pending Exports
/// that existed <i>before</i> the run began. Owned by the orchestrator for the duration of one evaluation run;
/// the engine stays a pure function and never touches it. Not thread-safe by design: an evaluation run's
/// decision loop is sequential, and handing one working set to parallel writers would need the same care as any
/// shared dictionary, which no current caller wants.
/// </remarks>
public class ExportEvaluationWorkingSet
{
    private readonly Dictionary<Guid, MvoDeletionExportDecision> _deleteDecisionsByCsoId = [];

    /// <summary>
    /// Records the deletion-export decision made for a CSO in this run.
    /// </summary>
    public void RecordDeleteDecision(Guid connectedSystemObjectId, MvoDeletionExportDecision decision) =>
        _deleteDecisionsByCsoId[connectedSystemObjectId] = decision;

    /// <summary>
    /// Fetches the deletion-export decision this run already made for a CSO, if any.
    /// </summary>
    public bool TryGetDeleteDecision(Guid connectedSystemObjectId, out MvoDeletionExportDecision decision) =>
        _deleteDecisionsByCsoId.TryGetValue(connectedSystemObjectId, out decision);

    private readonly Dictionary<Guid, PendingExport> _stagedDeleteExportsByCsoId = [];

    /// <summary>
    /// Records a Delete Pending Export this run has staged (created, or found and reused) for a CSO. Record
    /// only after the export is persisted, so a failed batch write cannot leave the working set claiming a
    /// Pending Export that does not exist.
    /// </summary>
    public void RecordStagedDeleteExport(Guid connectedSystemObjectId, PendingExport pendingExport) =>
        _stagedDeleteExportsByCsoId[connectedSystemObjectId] = pendingExport;

    /// <summary>
    /// Fetches the Delete Pending Export this run already staged for a CSO, if any, so the caller can reuse it
    /// without reading the run's own write back from the database.
    /// </summary>
    public bool TryGetStagedDeleteExport(Guid connectedSystemObjectId, out PendingExport pendingExport) =>
        _stagedDeleteExportsByCsoId.TryGetValue(connectedSystemObjectId, out pendingExport!);

    private readonly Dictionary<Guid, SyncRule> _deprovisioningRulesByCsoId = [];

    /// <summary>
    /// Records the export Synchronisation Rule whose Deprovisioning Action queued a Delete for a CSO in this run, so
    /// the outcome reporting the Delete can name it (#1811). Several rules can cover one CSO and Delete wins, so the
    /// rule is captured from the decision that staged the Delete rather than looked up again afterwards. Record only
    /// after the Delete Pending Export is persisted, like <see cref="RecordStagedDeleteExport"/>.
    /// </summary>
    public void RecordDeprovisioningRule(Guid connectedSystemObjectId, SyncRule syncRule) =>
        _deprovisioningRulesByCsoId[connectedSystemObjectId] = syncRule;

    /// <summary>
    /// Fetches the export Synchronisation Rule whose Deprovisioning Action queued this run's Delete for a CSO, if any.
    /// </summary>
    public bool TryGetDeprovisioningRule(Guid connectedSystemObjectId, out SyncRule syncRule) =>
        _deprovisioningRulesByCsoId.TryGetValue(connectedSystemObjectId, out syncRule!);

    private readonly List<CancelledProvisioning> _cancelledProvisionings = [];

    /// <summary>
    /// Records a provisioning cancellation this run made (a still-PendingProvisioning CSO whose unsent Create
    /// Pending Export and CSO were both removed because it was never exported). Record only after both deletes
    /// succeed, so a failed batch write cannot leave the working set claiming a cancellation that never happened.
    /// </summary>
    public void RecordCancelledProvisioning(CancelledProvisioning cancelledProvisioning) =>
        _cancelledProvisionings.Add(cancelledProvisioning);

    /// <summary>
    /// The provisioning cancellations this run has made so far, for the caller to report as
    /// <see cref="JIM.Models.Activities.ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled"/>
    /// outcomes on the Activity.
    /// </summary>
    public IReadOnlyList<CancelledProvisioning> CancelledProvisionings => _cancelledProvisionings;

    private readonly List<OutboundDisconnection> _disconnections = [];

    /// <summary>
    /// Records an outbound disconnection this run made (a Disconnect Deprovisioning Action broke the join to the
    /// target system's object, on a scope exit or a Metaverse Object deletion). Record only after the broken join is
    /// persisted.
    /// </summary>
    public void RecordDisconnection(OutboundDisconnection disconnection) =>
        _disconnections.Add(disconnection);

    /// <summary>
    /// The outbound disconnections this run has made so far. Unlike a staged Delete, a disconnection leaves nothing
    /// queued, so this is the only record a caller has that the evaluation changed anything.
    /// </summary>
    public IReadOnlyList<OutboundDisconnection> Disconnections => _disconnections;

    private readonly List<NeverCoveredAccount> _neverCoveredAccounts = [];

    /// <summary>
    /// Records an account an export Synchronisation Rule left alone because it never covered it (#3170): no rule manages the
    /// account and the rule holds no coverage record for it, so a scope exit or a Metaverse Object deletion deprovisions nothing.
    /// </summary>
    public void RecordNeverCoveredAccount(NeverCoveredAccount account) =>
        _neverCoveredAccounts.Add(account);

    /// <summary>
    /// The accounts export rules have left alone so far because they never covered them, for the run to count per rule and
    /// log once at the end.
    /// </summary>
    public IReadOnlyList<NeverCoveredAccount> NeverCoveredAccounts => _neverCoveredAccounts;

    private readonly List<ExportJoinKept> _joinsKept = [];

    /// <summary>
    /// Records a join an import rule holds that an export rule's deprovisioning left in place (#3170). Once per account and
    /// export rule in one evaluation.
    /// </summary>
    public void RecordJoinKept(ExportJoinKept joinKept)
    {
        if (!_joinsKept.Any(existing => existing.ConnectedSystemObjectId == joinKept.ConnectedSystemObjectId && existing.ExportSyncRuleId == joinKept.ExportSyncRuleId))
            _joinsKept.Add(joinKept);
    }

    /// <summary>The joins this evaluation left in place because an import rule holds them (#3170).</summary>
    public IReadOnlyList<ExportJoinKept> JoinsKept => _joinsKept;

    private readonly List<PendingExportChangesWithdrawal> _withdrawals = [];

    /// <summary>
    /// Records the queued changes an export rule's scope exit withdrew from an account's Pending Export because the join is
    /// kept (#3170), for the run to report on the object's execution item. One per account and rule in one evaluation.
    /// </summary>
    public void RecordWithdrawal(PendingExportChangesWithdrawal withdrawal) =>
        _withdrawals.Add(withdrawal);

    /// <summary>The withdrawals this evaluation made because a join was kept (#3170).</summary>
    public IReadOnlyList<PendingExportChangesWithdrawal> Withdrawals => _withdrawals;

    private readonly List<ExportRuleCoverageEnd> _coverageEnds = [];

    /// <summary>
    /// Records that an export rule's coverage of an account has ended (#3170), for the run's page flush to delete the row.
    /// </summary>
    public void RecordCoverageEnded(ExportRuleCoverageEnd end) =>
        _coverageEnds.Add(end);

    /// <summary>
    /// The coverage that ended during the evaluation, to be deleted wherever the evaluation's other writes are persisted.
    /// </summary>
    public IReadOnlyList<ExportRuleCoverageEnd> CoverageEnds => _coverageEnds;

    private readonly Dictionary<int, UnrecordedCoverageRule> _unrecordedCoverageRules = [];

    /// <summary>
    /// Records an export rule whose coverage JIM has not finished recording, met for an account no rule manages (#3170).
    /// </summary>
    public void RecordUnrecordedCoverageRule(UnrecordedCoverageRule rule) =>
        _unrecordedCoverageRules[rule.SyncRuleId] = rule;

    /// <summary>
    /// The rules met so far whose coverage is not yet recorded, for the run to warn about once per rule.
    /// </summary>
    public IReadOnlyCollection<UnrecordedCoverageRule> UnrecordedCoverageRules => _unrecordedCoverageRules.Values;

    /// <summary>
    /// Adds everything <paramref name="other"/> recorded to this working set, its entries replacing any this one holds for
    /// the same Connected System Object. For an evaluation whose writes may yet be rolled back (one object's deletion inside
    /// a synchronisation page's transaction, #2848): it records into a working set of its own, merged into the run's only
    /// once its writes stand, so a rollback cannot leave the run's working set claiming writes that no longer exist.
    /// </summary>
    public void MergeFrom(ExportEvaluationWorkingSet other)
    {
        foreach (var (csoId, decision) in other._deleteDecisionsByCsoId)
            _deleteDecisionsByCsoId[csoId] = decision;
        foreach (var (csoId, pendingExport) in other._stagedDeleteExportsByCsoId)
            _stagedDeleteExportsByCsoId[csoId] = pendingExport;
        foreach (var (csoId, syncRule) in other._deprovisioningRulesByCsoId)
            _deprovisioningRulesByCsoId[csoId] = syncRule;
        _cancelledProvisionings.AddRange(other._cancelledProvisionings);
        _disconnections.AddRange(other._disconnections);
        _neverCoveredAccounts.AddRange(other._neverCoveredAccounts);
        _coverageEnds.AddRange(other._coverageEnds);
        _withdrawals.AddRange(other._withdrawals);
        foreach (var joinKept in other._joinsKept)
            RecordJoinKept(joinKept);
        foreach (var (ruleId, rule) in other._unrecordedCoverageRules)
            _unrecordedCoverageRules[ruleId] = rule;
    }
}
