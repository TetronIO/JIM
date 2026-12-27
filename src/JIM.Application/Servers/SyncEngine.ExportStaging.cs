// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Application.Expressions;
using JIM.Application.Staging;
using JIM.Models.Core;
using JIM.Models.Expressions;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.Utilities;
using Serilog;

namespace JIM.Application.Servers;

/// <summary>
/// Outbound staging decisions (#288 plan Phase 1b), extracted from <see cref="ExportEvaluationServer"/>'s
/// <c>CreateOrUpdatePendingExport*</c> entry points: what kind of export a Metaverse Object change stages
/// against an export Synchronisation Rule's target, and how newly evaluated attribute changes merge into a
/// Pending Export the run has already staged. Export matching, CSO creation and persistence stay with the
/// orchestrator.
/// </summary>
public partial class SyncEngine
{
    /// <summary>
    /// Decides what kind of export, if any, a Metaverse Object change stages against one export
    /// Synchronisation Rule's target: nothing (a reported Object Type conflict, provisioning declined, a
    /// reference recall against no exportable presence, or changes irrelevant to a pending provisioning), a
    /// Create (provision new, or restage the pending provisioning CSO's Create), or an Update. The
    /// orchestrator interposes export matching before acting on
    /// <see cref="OutboundStagingOutcome.ProvisionNewCso"/>: a matched and claimed CSO becomes an Update.
    /// </summary>
    /// <param name="mvo">The Metaverse Object whose change is being evaluated.</param>
    /// <param name="exportRule">The export Synchronisation Rule under evaluation.</param>
    /// <param name="existingCso">The Metaverse Object's CSO in the rule's Connected System, if any; the caller
    /// resolves this from its cache or the repository.</param>
    /// <param name="changedAttributes">The Metaverse Object attributes that changed, for the pending
    /// provisioning relevance check.</param>
    /// <param name="recallSemantics">True when evaluating a reference recall (#1003), which must never
    /// provision: an object with no presence in the target has nothing there to remove a member from.</param>
    /// <param name="existingPendingExport">The Pending Export already attached to <paramref name="existingCso"/>,
    /// if any; the caller resolves this only for a PendingProvisioning CSO (it is irrelevant otherwise), from
    /// the run's in-memory batch first and the database second. Distinguishes a Create that has never been
    /// sent (<see cref="IsProvisioningNeverExported"/>) from one that has already been sent (or auto-confirmed
    /// away): a change arriving after the Create is sent must stage an Update, never a second Create.</param>
    /// <param name="groupCreateStagedThisEvaluation">True when another rule covering the same account staged its Create
    /// in this evaluation (#2826): the account is being created now, so this rule contributes every attribute it writes,
    /// whichever changed.</param>
    /// <param name="stagesRegardlessOfWhatChanged">True for a rule sending everything it writes (it has started covering the
    /// account) and for a recall's clears (#3209), neither of which depends on which Metaverse attribute changed, so the
    /// relevance check against <paramref name="changedAttributes"/> is skipped.</param>
    public OutboundStagingDecision DecideOutboundStaging(
        MetaverseObject mvo,
        SyncRule exportRule,
        ConnectedSystemObject? existingCso,
        List<MetaverseObjectAttributeValue> changedAttributes,
        bool recallSemantics,
        PendingExport? existingPendingExport,
        bool groupCreateStagedThisEvaluation = false,
        bool stagesRegardlessOfWhatChanged = false)
    {
        // #1331: the Metaverse Object's one CSO in this system may be of a different Object Type than the
        // rule targets; exporting onto it would write this rule's attribute values to the wrong object.
        var conflict = DetectExportObjectTypeConflict(mvo, exportRule, existingCso);
        if (conflict != null)
        {
            return new OutboundStagingDecision
            {
                Outcome = OutboundStagingOutcome.ObjectTypeConflict,
                Conflict = conflict
            };
        }

        // A PendingProvisioning CSO means the object does not exist in the target system yet: it was created
        // by a previous synchronisation to establish the CSO-MVO relationship before export, and it needs a
        // Create operation, not an Update.
        var needsProvisioning = existingCso == null ||
                                existingCso.Status == ConnectedSystemObjectStatus.PendingProvisioning;

        // Reference recall must never provision (#1003): nothing exists in the target to remove a member
        // from, and the guard also protects a pending Create export from being merged away and lost.
        if (recallSemantics && needsProvisioning)
            return new OutboundStagingDecision { Outcome = OutboundStagingOutcome.RecallSkippedNoTargetPresence };

        if (!needsProvisioning)
        {
            return new OutboundStagingDecision
            {
                Outcome = OutboundStagingOutcome.UpdateExistingCso,
                ChangeType = PendingExportChangeType.Update
            };
        }

        // A rule that does not provision stages nothing for an account that does not exist yet, unless another rule
        // manages it (#2826): then the account is that rule's to create, and this rule adds its attributes to it.
        if (exportRule.ProvisionToConnectedSystem != true &&
            !(existingCso != null && ManagingExportRuleId(existingCso) is { } managingRuleId && managingRuleId != exportRule.Id))
            return new OutboundStagingDecision { Outcome = OutboundStagingOutcome.ProvisioningDeclined };

        if (existingCso == null)
        {
            return new OutboundStagingDecision
            {
                Outcome = OutboundStagingOutcome.ProvisionNewCso,
                ChangeType = PendingExportChangeType.Create
            };
        }

        // Reuse the existing PendingProvisioning CSO only when the changes are relevant to this rule:
        // restaging an identical Create export would misattribute it to this synchronisation in the
        // causality tree. Applies whether the Create is still unsent or has already gone out, below.
        if (!groupCreateStagedThisEvaluation && !stagesRegardlessOfWhatChanged && !HasRelevantChangedAttributes(changedAttributes, exportRule))
            return new OutboundStagingDecision { Outcome = OutboundStagingOutcome.PendingProvisioningChangesIrrelevant };

        // The Create is still unsent (never attempted): absorb the change into it in place, still a
        // Create, exactly as before.
        if (IsProvisioningNeverExported(existingCso, existingPendingExport))
        {
            return new OutboundStagingDecision
            {
                Outcome = OutboundStagingOutcome.ReusePendingProvisioningCso,
                ChangeType = PendingExportChangeType.Create
            };
        }

        // The Create has already been sent: it is gone (existingPendingExport is null, an auto-confirming
        // file export deleted it the moment it succeeded), it is a Create sitting Exported/ExportNotConfirmed
        // awaiting a confirming import, or it was attempted and is retrying. Either way the object may
        // already exist in the target, so the change must travel as an Update, never a second Create - most
        // connectors reject a Create for an object that already exists. The orchestrator never sends this
        // Update before the Create is confirmed by import (ExportExecutionServer's exportability guard), and
        // once confirmed, SyncEngine.Reconciliation.cs flips this very Pending Export's ChangeType from
        // Create to Update so the queued change goes out on the next export.
        return new OutboundStagingDecision
        {
            Outcome = OutboundStagingOutcome.UpdateExportedProvisioningCso,
            ChangeType = PendingExportChangeType.Update
        };
    }

    /// <summary>
    /// Selects the Object Matching Rules export matching should try for an export Synchronisation Rule, in
    /// the order to try them (#288 plan item 1e). The Connected System's matching mode chooses the source:
    /// Connected System mode reads the Connected System Object Type's shared rules, Advanced mode reads the
    /// Synchronisation Rule's own. An empty answer means matching is not attempted and provisioning proceeds
    /// as though no match existed; a rule whose Connected System or Connected System Object Type navigation is
    /// not loaded answers empty for the same reason, because the mode cannot be read. The per-rule candidate
    /// query stays with the orchestrator, where the data access is.
    /// </summary>
    /// <param name="exportRule">The export Synchronisation Rule about to provision, with its Connected System
    /// and Connected System Object Type navigations loaded.</param>
    public IReadOnlyList<ObjectMatchingRule> SelectExportMatchingRules(SyncRule exportRule)
    {
        if (exportRule.ConnectedSystem == null || exportRule.ConnectedSystemObjectType == null)
            return [];

        var rules = exportRule.ConnectedSystem.ObjectMatchingRuleMode == ObjectMatchingRuleMode.ConnectedSystem
            ? exportRule.ConnectedSystemObjectType.ObjectMatchingRules
            : exportRule.ObjectMatchingRules;

        return rules.OrderBy(r => r.Order).ToList();
    }

    /// <summary>
    /// Decides whether an outbound Synchronisation Rule may export to the Connected System Object already
    /// occupying a Metaverse Object's single slot in the target Connected System, returning a conflict when
    /// that Object is of a different Connected System Object Type than the Rule targets (#1331).
    /// </summary>
    /// <remarks>
    /// A Metaverse Object holds at most one Connected System Object per Connected System (an application
    /// invariant that IX_ConnectedSystemObjects_ConnectedSystemId_MetaverseObjectId_Unique also backs), so a
    /// second Rule wanting a different Object Type has nowhere to put one. Pending Provisioning Objects count
    /// as occupying the slot. An Object joined to no Metaverse Object occupies nothing, so export matching is
    /// still free to claim it. An unset Object Type on either side is missing information, not a conflict:
    /// blocking every export on it would turn a partially configured Synchronisation Rule into a silent
    /// system-wide export outage.
    /// </remarks>
    internal static ExportObjectTypeConflict? DetectExportObjectTypeConflict(
        MetaverseObject mvo,
        SyncRule exportRule,
        ConnectedSystemObject? existingCso)
    {
        if (existingCso == null || !existingCso.MetaverseObjectId.HasValue)
            return null;

        if (exportRule.ConnectedSystemObjectTypeId == 0 || existingCso.TypeId == 0)
            return null;

        if (existingCso.TypeId == exportRule.ConnectedSystemObjectTypeId)
            return null;

        return new ExportObjectTypeConflict
        {
            MetaverseObjectId = mvo.Id,
            SyncRuleName = exportRule.Name,
            TargetObjectTypeName = exportRule.ConnectedSystemObjectType?.Name ?? exportRule.ConnectedSystemObjectTypeId.ToString(),
            ExistingConnectedSystemObjectId = existingCso.Id,
            ExistingObjectTypeName = existingCso.Type?.Name ?? existingCso.TypeId.ToString()
        };
    }

    /// <summary>
    /// Finds the attributes two or more export Synchronisation Rules covering the Metaverse Object both write, in the same
    /// Connected System and Connected System Object Type (#2826). The rules share the one Connected System Object the
    /// Metaverse Object holds there; a contested attribute is staged by neither of them, and is reported. Rules writing
    /// different attributes are not an overlap. Rules targeting different Object Types in one system are not either: that is
    /// the Object Type conflict (#1331), decided per rule.
    /// </summary>
    /// <param name="mvo">The Metaverse Object being evaluated.</param>
    /// <param name="inScopeExportRules">The enabled export rules that have the Metaverse Object in scope, in evaluation order.</param>
    /// <param name="existingCsoInSystem">Returns the Connected System Object the Metaverse Object holds in a Connected System, if any.</param>
    /// <returns>One overlap per Connected System and Object Type with a contested attribute; empty when nothing is contested.</returns>
    internal static List<ExportRuleOverlap> FindExportRuleOverlaps(
        MetaverseObject mvo,
        IReadOnlyList<SyncRule> inScopeExportRules,
        Func<int, ConnectedSystemObject?> existingCsoInSystem) =>
        DescribeExportRuleOverlaps(mvo, PlanExportGroups(inScopeExportRules, existingCsoInSystem), existingCsoInSystem);

    /// <summary>
    /// The overlaps <paramref name="groups"/> record: one for each group with a contested attribute (#2826).
    /// </summary>
    internal static List<ExportRuleOverlap> DescribeExportRuleOverlaps(MetaverseObject mvo, IReadOnlyList<ExportGroupPlan> groups,
        Func<int, ConnectedSystemObject?> existingCsoInSystem) =>
        groups
            .Where(group => group.ClashedAttributeIds.Count > 0)
            .Select(group =>
            {
                var first = group.OrderedRules[0];
                return new ExportRuleOverlap
                {
                    MetaverseObjectId = mvo.Id,
                    ConnectedSystemId = group.ConnectedSystemId,
                    ConnectedSystemName = first.ConnectedSystem?.Name ?? group.ConnectedSystemId.ToString(CultureInfo.InvariantCulture),
                    ObjectTypeName = first.ConnectedSystemObjectType?.Name ?? group.ConnectedSystemObjectTypeId.ToString(CultureInfo.InvariantCulture),
                    SyncRuleNames = group.ClashingRules.Select(rule => rule.Name).ToList(),
                    AttributeNames = group.ClashedAttributeNames.ToList(),
                    ExistingConnectedSystemObjectId = existingCsoInSystem(group.ConnectedSystemId)?.Id
                };
            })
            .ToList();

    /// <summary>
    /// Whether a join or projection of an account of the given Object Type puts its Metaverse Object through export
    /// evaluation although no attribute changed (#3170): true when an enabled export rule writes to that type. Evaluating
    /// is what lets the rule record that it covers the account, and send it everything the rule writes (#2826), so a
    /// rule can later deprovision an account an import rule joined. The run and the preview both call this, so they
    /// cannot disagree. A join LOST is not covered here: breaking a join clears its coverage already.
    /// </summary>
    /// <param name="connectedSystemObjectTypeId">The Object Type of the account that was joined or projected.</param>
    /// <param name="exportTargetObjectTypeIds">The Object Types the enabled export rules write to.</param>
    public static bool JoinNeedsExportEvaluation(int connectedSystemObjectTypeId, IReadOnlySet<int> exportTargetObjectTypeIds) =>
        exportTargetObjectTypeIds.Contains(connectedSystemObjectTypeId);

    /// <summary>
    /// The export rule that manages a Connected System Object: the one recorded on its join, when an export rule made the
    /// join by provisioning the object or matching it on export (#2826). Only that rule decides whether the account exists;
    /// every other export rule covering it only adds attributes. Null for a join an import rule made, and for one whose
    /// managing rule was deleted (the join record's rule is cleared then), so such an account is managed by no export rule.
    /// </summary>
    public static int? ManagingExportRuleId(ConnectedSystemObject connectedSystemObject) =>
        IsJoinMadeByExportRule(connectedSystemObject) ? connectedSystemObject.JoinSyncRuleId : null;

    /// <summary>
    /// What <paramref name="departingRule"/> leaving a Metaverse Object's scope does to <paramref name="account"/>, the
    /// object of the rule's type the Metaverse Object holds in the rule's Connected System (#2822, #2826):
    /// <list type="bullet">
    /// <item>Another export rule manages the account: the departing rule only added attributes, so it deprovisions nothing,
    /// whatever its Deprovisioning Action says. The managing rule's own scope decides.</item>
    /// <item>The departing rule manages the account: another covering rule keeps it only if it provisions, by taking it
    /// over. A rule that only adds attributes never keeps an account alive.</item>
    /// <item>No export rule manages the account (an import rule joined it) and the departing rule never covered it: the rule has
    /// no say over an account it never had anything to do with, so nothing is deprovisioned
    /// (<see cref="ExportScopeExitOutcome.NeverCovered"/>), whether or not a sibling covers it.</item>
    /// <item>No export rule manages the account and the departing rule covered it: any covering rule keeps it, as before.</item>
    /// </list>
    /// Otherwise the departing rule's Deprovisioning Action applies.
    /// </summary>
    /// <param name="coveringCandidates">The export rules that still cover the Metaverse Object (in scope, or whose scope a
    /// preview cannot decide). Rules for another Connected System or Object Type, and the departing rule, are ignored.</param>
    /// <param name="coveredByDepartingRule">Whether the departing rule has covered the account (it holds a coverage record for
    /// it). Required, so every caller decides it from real coverage; it matters only for an account no export rule manages.</param>
    public static ExportScopeExitDecision DecideExportScopeExit(SyncRule departingRule, ConnectedSystemObject account,
        IReadOnlyList<SyncRule> coveringCandidates, bool coveredByDepartingRule) =>
        DecideExportScopeExit(departingRule, ManagingExportRuleId(account), coveringCandidates, coveredByDepartingRule);

    /// <summary>
    /// The changes that recall what <paramref name="departingRule"/> wrote to an account it stops covering while the account
    /// stays (#2826), for a rule set to Recall its values: one clearing change per attribute it writes, attributed to it. A
    /// single-valued attribute is cleared by an all-null Update and a multi-valued one by a RemoveAll. Nothing is staged for
    /// an attribute a rule in <paramref name="stillCovering"/> also writes (its value stands), one Recall never clears
    /// (<see cref="RecallCanClear"/>), or one the account holds no value for.
    /// </summary>
    /// <param name="stillCovering">The export rules still covering the account, its managing rule included.</param>
    /// <param name="accountHoldsValue">Whether the account holds any value for an attribute, by attribute id.</param>
    public static List<PendingExportAttributeValueChange> PlanExportRuleRecall(SyncRule departingRule, IEnumerable<SyncRule> stillCovering,
        Func<int, bool> accountHoldsValue)
    {
        var writtenByAnother = stillCovering
            .Where(rule => rule.Id != departingRule.Id)
            .SelectMany(rule => rule.AttributeFlowRules)
            .Select(mapping => mapping.ResolveTargetConnectedSystemAttributeId())
            .OfType<int>()
            .ToHashSet();

        return departingRule.AttributeFlowRules
            .Where(RecallCanClear)
            .Select(mapping => mapping.TargetConnectedSystemAttribute!)
            .DistinctBy(attribute => attribute.Id)
            .Where(attribute => !writtenByAnother.Contains(attribute.Id) && accountHoldsValue(attribute.Id))
            .Select(attribute => new PendingExportAttributeValueChange
            {
                Id = TimeOrderedIds.New(),
                Attribute = attribute,
                AttributeId = attribute.Id,
                ChangeType = attribute.AttributePlurality == AttributePlurality.MultiValued
                    ? PendingExportAttributeChangeType.RemoveAll
                    : PendingExportAttributeChangeType.Update,
                SyncRuleId = departingRule.Id,
                SyncRuleName = departingRule.Name
            })
            .ToList();
    }

    /// <summary>
    /// Whether <paramref name="account"/> may already hold what export Synchronisation Rules wrote to it (#3209): true for an
    /// account that exists, and for one not created yet whose Create may have been sent (attempted, sent and awaiting
    /// confirmation, or sent and auto-confirmed away, which leaves no Pending Export, or a Create confirmed since, which leaves an
    /// Update). Coverage changes then travel as changes behind the Create, as for any account that exists. Only an account whose
    /// Create is provably unsent (<see cref="IsProvisioningNeverExported"/>) holds nothing, which #3195 and #3197 handle by editing
    /// or cancelling the Create.
    /// </summary>
    /// <param name="account">The account.</param>
    /// <param name="pendingExport">The account's Pending Export, if any; read only for an account not created yet.</param>
    internal static bool MayHoldExportedValues(ConnectedSystemObject account, PendingExport? pendingExport)
    {
        ArgumentNullException.ThrowIfNull(account);

        return account.Status switch
        {
            ConnectedSystemObjectStatus.Normal => true,
            ConnectedSystemObjectStatus.PendingProvisioning => pendingExport == null || !IsUnsentCreate(pendingExport),
            _ => false
        };
    }

    /// <summary>
    /// Whether a recall should treat an attribute as held by <paramref name="account"/> (#3209), and so clear it. The account's
    /// own values answer for one that exists. One not created yet holds nothing of its own, so the answer comes from what was
    /// sent: when its Create is still there, the attribute is held if the Create carries a value for it (a change that is not a
    /// removal or an all-null clear); when it is not there, or is no longer a Create, the Create has been sent and confirmed away,
    /// so what it wrote is unknown and the rule's values are read as held.
    /// </summary>
    /// <param name="account">The account.</param>
    /// <param name="pendingExport">The account's Pending Export, if any; read only for an account not created yet.</param>
    /// <param name="attributeId">The Connected System attribute.</param>
    /// <param name="accountHoldsValue">Whether the account holds a value for the attribute in its own values.</param>
    internal static bool MayHoldValue(ConnectedSystemObject account, PendingExport? pendingExport, int attributeId, bool accountHoldsValue)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (accountHoldsValue)
            return true;

        if (account.Status != ConnectedSystemObjectStatus.PendingProvisioning)
            return false;

        return pendingExport is not { ChangeType: PendingExportChangeType.Create } ||
               pendingExport.AttributeValueChanges.Any(change => change.AttributeId == attributeId && CarriesValue(change));
    }

    /// <summary>
    /// Whether a change sets a value, as opposed to removing one or clearing the attribute (a Remove, a RemoveAll, or an Update
    /// carrying no value at all).
    /// </summary>
    private static bool CarriesValue(PendingExportAttributeValueChange change) =>
        change.ChangeType is PendingExportAttributeChangeType.Add or PendingExportAttributeChangeType.Update &&
        (change.StringValue != null || change.DateTimeValue != null || change.IntValue != null || change.LongValue != null ||
         change.DecimalValue != null || change.ByteValue != null || change.GuidValue != null || change.BoolValue != null ||
         !string.IsNullOrEmpty(change.UnresolvedReferenceValue) || change.ResolvedReferenceCsoId != null || change.PendingGeneration != null);

    /// <summary>
    /// Whether Recall can clear what an export mapping writes (#2826). Never an anchor or naming attribute, which identify the
    /// account; never one the target accepts only on create, or a mapping written only on create (Initial Export Only), since
    /// either would be cleared by an Update the target refuses or that severs the account; and never a connector-defined
    /// attribute, where no value means "let the target decide".
    /// </summary>
    public static bool RecallCanClear(SyncRuleMapping mapping) =>
        mapping.TargetConnectedSystemAttribute is { IsExternalId: false, IsSecondaryExternalId: false, IsConnectorDefined: false } &&
        mapping.FlowsOnUpdateExport();

    /// <summary>
    /// Whether an export rule's deprovisioning may break the join of <paramref name="account"/> (#3170). A join an export rule
    /// made is the export rules' to end. A join an import rule made is the import rule's: while an enabled import rule for the
    /// account's Connected System and Object Type still has the account in scope, the join is kept. When no rule is known to
    /// hold it but the scope of one could not be decided, the join is kept too, to be decided again next time.
    /// </summary>
    /// <param name="importRuleScopes">The import rules to consider, each with whether it has the account in scope (null when that
    /// could not be decided). Rules that are disabled, not import rules, or for another Connected System or Object Type are ignored.</param>
    public static ExportJoinBreakDecision DecideExportJoinBreak(ConnectedSystemObject account,
        IReadOnlyList<(SyncRule ImportRule, bool? InScope)> importRuleScopes)
    {
        if (IsJoinMadeByExportRule(account))
            return new ExportJoinBreakDecision(ExportJoinBreakOutcome.BreakJoin);

        var relevant = importRuleScopes
            .Where(entry => entry.ImportRule.Enabled &&
                            entry.ImportRule.Direction == SyncRuleDirection.Import &&
                            entry.ImportRule.ConnectedSystemId == account.ConnectedSystemId &&
                            entry.ImportRule.ConnectedSystemObjectTypeId == account.TypeId)
            .ToList();

        var holding = relevant.Where(entry => entry.InScope == true).OrderBy(entry => entry.ImportRule.Id).Select(entry => entry.ImportRule).FirstOrDefault();
        if (holding != null)
            return new ExportJoinBreakDecision(ExportJoinBreakOutcome.KeptByImportRule, holding);

        return relevant.Any(entry => entry.InScope == null)
            ? new ExportJoinBreakDecision(ExportJoinBreakOutcome.KeptScopeUndecided)
            : new ExportJoinBreakDecision(ExportJoinBreakOutcome.BreakJoin);
    }

    /// <summary>
    /// <see cref="DecideExportScopeExit(SyncRule, ConnectedSystemObject, IReadOnlyList{SyncRule}, bool)"/>, given the account's
    /// managing rule as it stood before anything acted on it. Several rules can leave in one evaluation, and the first to
    /// disconnect the account clears its join record; every one of them must still be judged against the rule that managed it.
    /// </summary>
    public static ExportScopeExitDecision DecideExportScopeExit(SyncRule departingRule, int? managingRuleId,
        IReadOnlyList<SyncRule> coveringCandidates, bool coveredByDepartingRule)
    {
        if (managingRuleId.HasValue && managingRuleId.Value != departingRule.Id)
            return new ExportScopeExitDecision(ExportScopeExitOutcome.ManagedByAnotherRule);

        // An export rule has a say over an account only if it manages it or has covered it. Checked before looking for a
        // covering sibling: a rule that never had the account has nothing to deprovision, and nothing for a sibling to keep.
        if (!managingRuleId.HasValue && !coveredByDepartingRule)
            return new ExportScopeExitDecision(ExportScopeExitOutcome.NeverCovered);

        var coveringRule = coveringCandidates.FirstOrDefault(rule =>
            rule.Id != departingRule.Id &&
            rule.ConnectedSystemId == departingRule.ConnectedSystemId &&
            rule.ConnectedSystemObjectTypeId == departingRule.ConnectedSystemObjectTypeId &&
            (!managingRuleId.HasValue || rule.ProvisionToConnectedSystem == true));

        return coveringRule != null
            ? new ExportScopeExitDecision(ExportScopeExitOutcome.KeptByCoveringRule, coveringRule)
            : new ExportScopeExitDecision(ExportScopeExitOutcome.Deprovision);
    }

    /// <summary>
    /// Whether <paramref name="account"/> is being deprovisioned because the export rule that manages it no longer covers its
    /// Metaverse Object and no rule that provisions takes it over (#2826). While it is, the add-on rules still covering the
    /// Metaverse Object stage nothing for it: their changes would be sent to an account that is being disconnected or deleted,
    /// and would collide with the deprovisioning export on the account's one Pending Export.
    /// </summary>
    /// <param name="exportRules">The enabled export rules for the Metaverse Object's type. A disabled managing rule is not among
    /// them; it is paused, and deprovisions nothing.</param>
    /// <param name="inScopeExportRules">The enabled export rules that have the Metaverse Object in scope.</param>
    public static bool IsLeavingWithItsManagingRule(ConnectedSystemObject? account, IReadOnlyList<SyncRule> exportRules,
        IReadOnlyList<SyncRule> inScopeExportRules)
    {
        if (account == null || ManagingExportRuleId(account) is not { } managingRuleId)
            return false;

        var managingRule = exportRules.FirstOrDefault(rule => rule.Id == managingRuleId);
        if (managingRule == null || inScopeExportRules.Any(rule => rule.Id == managingRuleId))
            return false;

        // The account is managed (checked above), so the departing rule's coverage does not enter into the decision.
        return DecideExportScopeExit(managingRule, account, inScopeExportRules, coveredByDepartingRule: false).Outcome == ExportScopeExitOutcome.Deprovision;
    }

    /// <summary>
    /// Whether <paramref name="coveringRule"/> takes over the Metaverse Object's Connected System Object (#2822): the covering
    /// rule provisions (#2826: a rule that only adds attributes never takes an account over), the object is joined to it and
    /// of the rule's Object Type, an export rule made the join (provisioning or export matching), and the rule recorded as
    /// managing it is another export rule on the same system and type that no longer covers the Metaverse Object. A join an
    /// import rule made, or one recording no rule, is never re-pointed.
    /// </summary>
    /// <returns>The hand-over, or null when the object stays with the rule that manages it.</returns>
    internal static ExportRuleHandOver? FindExportRuleHandOver(MetaverseObject mvo, SyncRule coveringRule, ConnectedSystemObject? existingCso,
        IReadOnlyList<SyncRule> exportRules, IReadOnlyList<SyncRule> inScopeExportRules)
    {
        if (coveringRule.ProvisionToConnectedSystem != true ||
            existingCso is not { JoinSyncRuleId: { } managingRuleId } ||
            existingCso.MetaverseObjectId != mvo.Id ||
            existingCso.TypeId != coveringRule.ConnectedSystemObjectTypeId ||
            managingRuleId == coveringRule.Id ||
            existingCso.JoinMethod is not (ConnectedSystemObjectJoinMethod.Provisioning or ConnectedSystemObjectJoinMethod.ExportMatching))
            return null;

        var departedRule = exportRules.FirstOrDefault(rule => rule.Id == managingRuleId &&
                                                              rule.ConnectedSystemId == coveringRule.ConnectedSystemId &&
                                                              rule.ConnectedSystemObjectTypeId == coveringRule.ConnectedSystemObjectTypeId);
        if (departedRule == null || inScopeExportRules.Any(rule => rule.Id == departedRule.Id))
            return null;

        return new ExportRuleHandOver
        {
            ConnectedSystemObjectId = existingCso.Id,
            MetaverseObjectId = mvo.Id,
            ConnectedSystemId = coveringRule.ConnectedSystemId,
            DepartedSyncRuleId = departedRule.Id,
            DepartedSyncRuleName = departedRule.Name,
            CoveringSyncRuleId = coveringRule.Id,
            CoveringSyncRuleName = coveringRule.Name
        };
    }

    /// <summary>
    /// What becomes of an account <paramref name="handOver"/> says a covering rule would take over (#2822, #3197). The one verdict
    /// the run and both previews share, so they cannot drift.
    /// <para>
    /// An account that has not been created yet, whose Create was provably never sent (<see cref="IsProvisioningNeverExported"/>),
    /// has nothing to hand over: the Create carries the departed rule's values, and the placeholder account its identifier, and
    /// neither is the covering rule's. It is provisioned afresh instead, which is what the covering rule would have done had the
    /// object been in its scope from the start. Anything a Connector may have sent, and anything not provably unsent (no
    /// persisted Pending Export, which is an account created earlier on the same page or one whose Create was sent and
    /// auto-confirmed away), is handed over as it always was.
    /// </para>
    /// </summary>
    /// <param name="handOver">The hand-over <see cref="FindExportRuleHandOver"/> found.</param>
    /// <param name="account">The account the covering rule would take over.</param>
    /// <param name="existingPendingExport">The Pending Export persisted for <paramref name="account"/>, if any; read only for an
    /// account that is Pending Provisioning, as no other account's verdict depends on it.</param>
    internal static ExportRuleHandOverVerdict DecideExportRuleHandOver(ExportRuleHandOver handOver, ConnectedSystemObject account,
        PendingExport? existingPendingExport)
    {
        ArgumentNullException.ThrowIfNull(handOver);
        ArgumentNullException.ThrowIfNull(account);

        return account.Status == ConnectedSystemObjectStatus.PendingProvisioning &&
               account.Id == handOver.ConnectedSystemObjectId &&
               existingPendingExport?.ConnectedSystemObjectId == account.Id &&
               IsUnsentCreate(existingPendingExport)
            ? ExportRuleHandOverVerdict.ProvisionAfresh
            : ExportRuleHandOverVerdict.HandOver;
    }

    /// <summary>
    /// Groups the export rules covering a Metaverse Object by Connected System and Connected System Object Type, the one
    /// account they share there, and plans how they stage into it together (#2826): which rule goes first, and which target
    /// attributes more than one of them writes. A Metaverse Object holds one Connected System Object per Connected System,
    /// so every rule in a group writes to the same object and its changes merge into the object's one Pending Export.
    /// </summary>
    /// <param name="inScopeExportRules">The enabled export rules that have the Metaverse Object in scope.</param>
    /// <param name="accountInSystem">Returns the Connected System Object the Metaverse Object holds in a Connected System,
    /// if any, so the rule that manages it can lead its group.</param>
    public static List<ExportGroupPlan> PlanExportGroups(IReadOnlyList<SyncRule> inScopeExportRules,
        Func<int, ConnectedSystemObject?> accountInSystem)
    {
        return inScopeExportRules
            .GroupBy(rule => (rule.ConnectedSystemId, rule.ConnectedSystemObjectTypeId))
            .Select(group =>
            {
                var account = accountInSystem(group.Key.ConnectedSystemId);
                var managingRuleId = account != null && account.TypeId == group.Key.ConnectedSystemObjectTypeId
                    ? ManagingExportRuleId(account)
                    : null;
                var byId = group.OrderBy(rule => rule.Id).ToList();
                var lead = byId.FirstOrDefault(rule => rule.Id == managingRuleId)
                           ?? byId.FirstOrDefault(rule => rule.ProvisionToConnectedSystem == true)
                           ?? byId[0];
                var orderedRules = byId.Where(rule => rule != lead).Prepend(lead).ToList();

                var writesByAttributeId = orderedRules
                    .SelectMany(rule => rule.AttributeFlowRules
                        .Where(mapping => mapping.Enabled)
                        .Select(mapping => (Rule: rule, AttributeId: mapping.ResolveTargetConnectedSystemAttributeId(),
                            Name: mapping.TargetConnectedSystemAttribute?.Name)))
                    .Where(write => write.AttributeId.HasValue)
                    .GroupBy(write => write.AttributeId!.Value)
                    .ToDictionary(writes => writes.Key, writes => writes.ToList());
                var clashed = writesByAttributeId
                    .Where(pair => pair.Value.Select(write => write.Rule).Distinct().Count() > 1)
                    .OrderBy(pair => pair.Key)
                    .ToList();
                var clashingRules = clashed.SelectMany(pair => pair.Value.Select(write => write.Rule)).ToHashSet();

                return new ExportGroupPlan
                {
                    ConnectedSystemId = group.Key.ConnectedSystemId,
                    ConnectedSystemObjectTypeId = group.Key.ConnectedSystemObjectTypeId,
                    OrderedRules = orderedRules,
                    ClashedAttributeIds = clashed.Select(pair => pair.Key).ToHashSet(),
                    ClashedAttributeNames = clashed
                        .Select(pair => pair.Value.Select(write => write.Name).FirstOrDefault(name => name != null)
                                        ?? pair.Key.ToString(CultureInfo.InvariantCulture))
                        .ToList(),
                    ClashingRules = orderedRules.Where(clashingRules.Contains).ToList()
                };
            })
            .ToList();
    }

    /// <summary>
    /// The export rules that stand alone for this Metaverse Object: each in-scope rule that no other in-scope rule shares a
    /// Connected System and Object Type with. Only these may stage anything for the object; the rest are reported by
    /// <see cref="FindExportRuleOverlaps"/>.
    /// </summary>
    internal static List<SyncRule> StandaloneExportRules(IReadOnlyList<SyncRule> inScopeExportRules) =>
        inScopeExportRules
            .Where(rule => inScopeExportRules.Count(other =>
                other.ConnectedSystemId == rule.ConnectedSystemId &&
                other.ConnectedSystemObjectTypeId == rule.ConnectedSystemObjectTypeId) == 1)
            .ToList();

    /// <summary>
    /// Checks whether any of the changed MVO attributes are relevant to the given export rule: a changed
    /// attribute is relevant when it is a direct source for one of the rule's Attribute Flow mappings, and an
    /// expression-based mapping may depend on any attribute, so any change is conservatively relevant to it.
    /// </summary>
    internal static bool HasRelevantChangedAttributes(
        List<MetaverseObjectAttributeValue> changedAttributes,
        SyncRule exportRule)
    {
        if (changedAttributes.Count == 0)
            return false;

        var changedAttributeIds = new HashSet<int>(changedAttributes.Select(av => av.AttributeId));

        // A disabled mapping (#1485) reads nothing at all, so it must not make changes relevant; left in,
        // a disabled expression mapping would keep forcing evaluation of every change.
        foreach (var source in exportRule.AttributeFlowRules.Where(mapping => mapping.Enabled).SelectMany(mapping => mapping.Sources))
        {
            // Expression-based mappings may depend on any MVO attribute, so conservatively
            // treat them as relevant when any attribute has changed.
            if (!string.IsNullOrWhiteSpace(source.Expression))
                return true;

            // Direct attribute mapping: check if the source MVO attribute is in the changed set
            if (source.MetaverseAttribute != null && changedAttributeIds.Contains(source.MetaverseAttribute.Id))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Merges newly evaluated attribute changes into a Pending Export this run has already staged for the
    /// same CSO (typically by drift detection), mutating the staged export in place. Export evaluation wins a
    /// merge-key collision because it derives from the latest Metaverse Object state; an incoming
    /// whole-attribute replace (Update or RemoveAll) first supersedes every staged change for that attribute,
    /// whatever its value or change type (#1199). Sets the staged export's unresolved-references flag when an
    /// incoming change carries one. Pure in-memory mutation: nothing is persisted here.
    /// </summary>
    /// <remarks>
    /// A single-valued attribute holds one value, so it leaves the merge with exactly one change (#2182): incoming
    /// changes that name such an attribute more than once are first folded into one Update by
    /// <see cref="WithOneChangePerSingleValuedAttribute"/>. Keyed by the attribute alone, the merge would otherwise keep
    /// whichever came last, and an Add of the new value followed by a Remove of the old one left only the Remove, which
    /// cleared the target.
    /// </remarks>
    /// <param name="stagedPendingExport">The Pending Export already staged for the CSO, mutated in place.</param>
    /// <param name="newChanges">The newly evaluated attribute changes to merge in.</param>
    public PendingExportMergeResult MergeAttributeChangesIntoPendingExport(
        PendingExport stagedPendingExport,
        List<PendingExportAttributeValueChange> newChanges)
    {
        newChanges = WithOneChangePerSingleValuedAttribute(newChanges);

        // Merge keys: single-valued attributes key by attribute id only (newest wins), multi-valued attributes key by
        // attribute id plus value (each distinct value preserved). Every change is keyed once and the superseded staged
        // changes leave in one pass (#2658): re-keying every staged change for each incoming one that collided, and
        // removing them one at a time, cost the square of a large group's membership. The outcome is the one merging
        // the incoming changes in order gives, each replacing whatever already holds its key: the staged changes left
        // keep their order, then the incoming changes follow in theirs, a later one for the same key taking the place of
        // an earlier one.
        var incomingKeys = newChanges.Select(GetAttributeChangeMergeKey).ToList();
        var lastIncomingIndexByKey = new Dictionary<string, int>(incomingKeys.Count);
        for (var i = 0; i < incomingKeys.Count; i++)
            lastIncomingIndexByKey[incomingKeys[i]] = i;

        // The staged changes this evaluation supersedes wholesale (#1199): an incoming Update or RemoveAll sets the
        // attribute's entire value set, so any staged change for that attribute is void whatever its own value or change
        // type, and the value-level keys cannot see that. Such a change takes no part in the value-level merge below.
        var wholeAttributeReplacementIds = GetWholeAttributeReplacementAttributeIds(newChanges);
        var superseded = new HashSet<PendingExportAttributeValueChange>(
            stagedPendingExport.AttributeValueChanges.Where(staged => wholeAttributeReplacementIds.Contains(staged.AttributeId)),
            ReferenceEqualityComparer.Instance);

        // The staged changes an incoming change replaces (same attribute, or attribute and value): export evaluation
        // wins, because it derives from the latest Metaverse Object state. Their keys are the incoming keys already held.
        var heldKeys = new HashSet<string>();
        foreach (var (replacedChange, key) in stagedPendingExport.AttributeValueChanges
                     .Where(staged => !wholeAttributeReplacementIds.Contains(staged.AttributeId))
                     .Select(staged => (Change: staged, Key: GetAttributeChangeMergeKey(staged)))
                     .Where(keyed => lastIncomingIndexByKey.ContainsKey(keyed.Key)))
        {
            superseded.Add(replacedChange);
            heldKeys.Add(key);
        }

        stagedPendingExport.AttributeValueChanges.RemoveAll(superseded.Contains);

        // An incoming change replaces when its key is already held, by a staged change or an earlier incoming one, and is
        // added otherwise; only the last for each key stays.
        var replacedCount = 0;
        var addedCount = 0;
        for (var i = 0; i < newChanges.Count; i++)
        {
            if (heldKeys.Add(incomingKeys[i]))
                addedCount++;
            else
                replacedCount++;

            if (lastIncomingIndexByKey[incomingKeys[i]] == i)
                stagedPendingExport.AttributeValueChanges.Add(newChanges[i]);
        }

        if (newChanges.Any(ac => !string.IsNullOrEmpty(ac.UnresolvedReferenceValue)))
            stagedPendingExport.HasUnresolvedReferences = true;

        // A run of imports that found an exported change not confirmed (#3247) describes that change: once a new value has
        // superseded every such change, the run ends with it.
        if (superseded.Count > 0)
            stagedPendingExport.ClearNotConfirmedRunIfSuperseded();

        return new PendingExportMergeResult { ReplacedCount = replacedCount, AddedCount = addedCount };
    }

    /// <summary>
    /// Withdraws the changes staged on <paramref name="stagedPendingExport"/> that an export evaluation has just
    /// found unnecessary: <paramref name="alreadyCurrentChanges"/> are the changes the evaluation skipped because the
    /// target Connected System Object already holds what they would set (no-net-change detection, #244). The
    /// Metaverse and the target already agree on those, so any change still queued for the same attribute (or,
    /// for a multi-valued attribute, the same value) no longer reflects the Metaverse and must not be exported:
    /// a staged "set B" when the Metaverse has returned to the "A" the target holds, a staged clear when another
    /// source has since supplied the value the target holds, a staged "remove cn=alice" when the Metaverse wants
    /// cn=alice again. It is the same supersede rule <see cref="MergeAttributeChangesIntoPendingExport"/> applies to
    /// a newly evaluated change (merge keys, and #1199's whole-attribute rule), applied when the evaluation's answer
    /// for the attribute is "no change". A change already sent and awaiting its confirming import is kept: it is
    /// the confirmation of what the target now holds; one held until an Initial Password is delivered is not exempt
    /// (#2039, see <see cref="SelectSurvivingDriftChanges"/>). A class add the withdrawal leaves nothing to oblige goes
    /// with it (see <see cref="SelectChangesWithdrawnAsAlreadyCurrent"/>). Mutates in place; returns the staged changes
    /// withdrawn.
    /// </summary>
    public List<PendingExportAttributeValueChange> WithdrawChangesAlreadyCurrent(
        PendingExport stagedPendingExport,
        IReadOnlyCollection<PendingExportAttributeValueChange> alreadyCurrentChanges,
        ConnectedSystemObjectType? objectType)
    {
        ArgumentNullException.ThrowIfNull(stagedPendingExport);
        ArgumentNullException.ThrowIfNull(alreadyCurrentChanges);

        var withdrawn = SelectChangesWithdrawnAsAlreadyCurrent([], stagedPendingExport.AttributeValueChanges, alreadyCurrentChanges, objectType);
        foreach (var change in withdrawn)
            stagedPendingExport.AttributeValueChanges.Remove(change);

        return withdrawn;
    }

    /// <summary>
    /// The queued changes an export evaluation withdraws because the target already holds what the Metaverse now
    /// wants (#2001): the changes on <paramref name="existingChanges"/> that would survive a merge with
    /// <paramref name="incomingChanges"/> but not the evaluation's <paramref name="alreadyCurrentChanges"/>. A queued
    /// change the evaluation's own new change supersedes is replaced, not withdrawn, so it is not among them; neither
    /// is one already sent and awaiting confirmation, unless it is held until an Initial Password is delivered (#2039).
    /// The same rules as <see cref="SelectSurvivingDriftChanges"/>,
    /// which is what the run applies, so the run and the previews agree on what is withdrawn.
    /// <para>
    /// A queued class add goes with the attribute changes that obliged it (#492). Class membership is never compared with
    /// the target on its own, because JIM computes it from the attributes an export writes (see
    /// <c>AddClassMembershipChanges</c>), so no-net-change detection never finds it current. Once the withdrawal leaves no
    /// queued or incoming change for any attribute of a merged class, the class add left behind asks the Connected System
    /// to add a class that nothing gives a value, whose required attributes nothing writes, and the export is refused on
    /// every run. So the classes are planned again from what is left, and a queued add for a class no longer obliged is
    /// withdrawn too; one already sent and awaiting confirmation is kept, as any such change is.
    /// </para>
    /// </summary>
    /// <param name="incomingChanges">The changes the evaluation stages.</param>
    /// <param name="existingChanges">The changes already queued on the object's Pending Export.</param>
    /// <param name="alreadyCurrentChanges">The changes the evaluation skipped as already current on the target.</param>
    /// <param name="objectType">The Object Type the Pending Export writes, which says whether the Connected System has
    /// class membership and which attributes each merged class contributes. Null where it is not known; then class adds
    /// are left as they are.</param>
    /// <returns>The withdrawn changes, in their original order.</returns>
    internal static List<PendingExportAttributeValueChange> SelectChangesWithdrawnAsAlreadyCurrent(
        IReadOnlyCollection<PendingExportAttributeValueChange> incomingChanges,
        IReadOnlyCollection<PendingExportAttributeValueChange> existingChanges,
        IReadOnlyCollection<PendingExportAttributeValueChange> alreadyCurrentChanges,
        ConnectedSystemObjectType? objectType = null)
    {
        ArgumentNullException.ThrowIfNull(incomingChanges);
        ArgumentNullException.ThrowIfNull(existingChanges);
        ArgumentNullException.ThrowIfNull(alreadyCurrentChanges);

        if (alreadyCurrentChanges.Count == 0 || existingChanges.Count == 0)
            return [];

        var survivors = SelectSurvivingDriftChanges(incomingChanges, existingChanges, alreadyCurrentChanges).ToHashSet();
        List<PendingExportAttributeValueChange> withdrawn =
            [.. SelectSurvivingDriftChanges(incomingChanges, existingChanges).Where(change => !survivors.Contains(change))];

        if (withdrawn.Count == 0 || objectType == null)
            return withdrawn;

        var classesNoLongerObliged = SelectClassAddsNoLongerObliged(objectType, incomingChanges, survivors);
        if (classesNoLongerObliged.Count == 0)
            return withdrawn;

        // In the queued order, as the rest of the withdrawal is.
        var withdrawnSet = withdrawn.Concat(classesNoLongerObliged).ToHashSet();
        return [.. existingChanges.Where(withdrawnSet.Contains)];
    }

    /// <summary>
    /// The queued class adds among <paramref name="survivors"/> that no change left on the Pending Export obliges, for
    /// <see cref="SelectChangesWithdrawnAsAlreadyCurrent"/>: what is left is <paramref name="survivors"/> and
    /// <paramref name="incomingChanges"/>, and the classes it obliges are planned exactly as staging plans them
    /// (<see cref="ClassMembershipPlanner.ClassesObligedBy"/>). Empty where the Connected System has no class membership.
    /// </summary>
    private static List<PendingExportAttributeValueChange> SelectClassAddsNoLongerObliged(
        ConnectedSystemObjectType objectType,
        IReadOnlyCollection<PendingExportAttributeValueChange> incomingChanges,
        HashSet<PendingExportAttributeValueChange> survivors)
    {
        var classAttributeName = objectType.ClassMembershipAttributeName();
        if (string.IsNullOrEmpty(classAttributeName))
            return [];

        var attributeNamesById = new Dictionary<int, string>();
        foreach (var attribute in objectType.Attributes ?? [])
            attributeNamesById.TryAdd(attribute.Id, attribute.Name);

        // No such attribute in the schema matches no change by id; a change naming it is still recognised by name.
        var classAttributeId = (objectType.Attributes ?? [])
            .FirstOrDefault(a => a.Name.Equals(classAttributeName, StringComparison.OrdinalIgnoreCase))?.Id ?? -1;

        var queuedClassAdds = survivors
            .Where(change => IsClassAdd(change, classAttributeId, classAttributeName) && change.Status != PendingExportAttributeChangeStatus.ExportedPendingConfirmation)
            .ToList();
        if (queuedClassAdds.Count == 0)
            return [];

        // Named from the Object Type's schema, which is what the classes are planned from, by id: a Pending Export read
        // lightweight from the database carries ids only. The change's own attribute is the fallback.
        var attributesLeft = survivors.Concat(incomingChanges)
            .Where(change => !IsClassAdd(change, classAttributeId, classAttributeName))
            .Select(change => attributeNamesById.GetValueOrDefault(change.AttributeId) ?? change.Attribute?.Name)
            .OfType<string>();
        var obliged = new HashSet<string>(ClassMembershipPlanner.ClassesObligedBy(objectType, attributesLeft), StringComparer.OrdinalIgnoreCase);

        return [.. queuedClassAdds.Where(change => change.StringValue == null || !obliged.Contains(change.StringValue))];
    }

    private static bool IsClassAdd(PendingExportAttributeValueChange change, int classAttributeId, string classAttributeName) =>
        change.ChangeType == PendingExportAttributeChangeType.Add &&
        (change.AttributeId == classAttributeId ||
         string.Equals(change.Attribute?.Name, classAttributeName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Creates PendingExportAttributeValueChange objects based on export rule mappings.
    /// Maps MVO attributes → CSO attributes.
    /// For export rules:
    /// - Sources[].MetaverseAttribute = the source MVO attribute
    /// - TargetConnectedSystemAttribute = the target CSO attribute
    /// For Create operations: includes all mapped attributes (to provision the full object)
    /// For Update operations: only includes attributes that actually changed
    /// </summary>
    /// <param name="mvo">The Metaverse Object to create changes for.</param>
    /// <param name="exportRule">The export rule containing attribute mappings.</param>
    /// <param name="changedAttributes">The MVO attributes that changed.</param>
    /// <param name="changeType">Whether this is a Create or Update operation.</param>
    /// <param name="existingCso">The existing CSO (for Update operations only) to compare values against.</param>
    /// <param name="csoAttributeCache">Optional cache of CSO attribute values for no-net-change detection.
    /// Uses ILookup to support multi-valued attributes where a single (CsoId, AttributeId) can have multiple values.</param>
    /// <param name="csoAlreadyCurrentCount">Output: count of attributes skipped because CSO already has the value.</param>
    /// <param name="removedAttributes">Optional set of attribute values that were removed from the MVO.
    /// Where both the source and the target attribute are multi-valued, values in this set create Remove changes
    /// instead of Add changes. Everywhere else the target is sent one Update carrying the value that survives, so a
    /// removed value is never it, and an attribute left with none gets a null-clearing Update (#2182).</param>
    /// <param name="mvAttributeDictionary">Optional pre-built MVO attribute dictionary for expression evaluation.</param>
    /// <param name="preResolvedReferenceValues">Optional map of referenced Metaverse Object ID to its resolved
    /// reference in this export rule's Connected System (reference recall, #908). When a reference points
    /// at an object in this map, the change is staged with the resolved value, naming the Connected System Object
    /// it was captured from (#2809), instead of an unresolved Metaverse Object ID, because export-time resolution
    /// cannot resolve a deleted object.</param>
    /// <param name="noNetChangeSkipped">Optional collector for the changes skipped because the Connected System
    /// Object already holds the value (#1443). The value a change was skipped for IS the target's current state for
    /// that attribute, and it is the only thing that can put an old-to-new pair on a configuration change preview:
    /// a preview diffs what two configurations would stage, and where the stored one stages nothing because the
    /// target is already correct, the pair would otherwise have no old side. Opt-in like <paramref name="flowErrors"/>
    /// beside it, so the export hot path allocates nothing and behaves identically when no caller asks.</param>
    /// <returns>List of attribute value changes to export.</returns>
    public List<PendingExportAttributeValueChange> ComputeAttributeValueChanges(
        MetaverseObject mvo,
        SyncRule exportRule,
        List<MetaverseObjectAttributeValue> changedAttributes,
        PendingExportChangeType changeType,
        ConnectedSystemObject? existingCso,
        ILookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue>? csoAttributeCache,
        out int csoAlreadyCurrentCount,
        IExpressionEvaluator? expressionEvaluator = null,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes = null,
        Dictionary<string, object?>? mvAttributeDictionary = null,
        IReadOnlyDictionary<Guid, ResolvedRecallReference>? preResolvedReferenceValues = null,
        List<AttributeFlowError>? flowErrors = null,
        List<PendingExportAttributeValueChange>? noNetChangeSkipped = null,
        bool stageEveryMapping = false)
    {
        var changes = new List<PendingExportAttributeValueChange>();
        var isCreateOperation = changeType == PendingExportChangeType.Create;

        // A Create stages every value it writes, whatever changed; so does an Update for a rule that has just started
        // covering the account (#2826), which no-net-change detection still trims to what the account does not hold.
        var selectsEveryValue = isCreateOperation || stageEveryMapping;
        csoAlreadyCurrentCount = 0;

        // The engine holds no evaluator (stateless, zero-dependency by design); callers pass theirs, and a
        // caller that passes none gets a per-call default rather than a shared static, because the
        // interpreter is not guaranteed thread-safe across concurrent evaluations.
        expressionEvaluator ??= new DynamicExpressoEvaluator();

        // For no-net-change detection, we need both the CSO and the attribute cache
        var canDetectNoNetChange = !isCreateOperation && existingCso != null && csoAttributeCache != null;

        // Pre-build O(1) lookup sets from removedAttributes for multi-valued removal detection.
        // Without this, the removal check is O(N) per value — for a 50K-member group that's 50K × 50K = 2.5B comparisons.
        // Three matching strategies in priority order:
        //   1. By ReferenceValueId (most common for group membership)
        //   2. By persisted entity Id (for saved values without ReferenceValueId)
        //   3. By value content (fallback for unsaved non-reference values)
        HashSet<Guid>? removedReferenceValueIds = null;
        HashSet<Guid>? removedEntityIds = null;
        HashSet<(string?, int?, long?, decimal?, Guid?, bool?, long?)>? removedValueContents = null;

        if (removedAttributes is { Count: > 0 })
        {
            removedReferenceValueIds = new HashSet<Guid>();
            removedEntityIds = new HashSet<Guid>();
            removedValueContents = new HashSet<(string?, int?, long?, decimal?, Guid?, bool?, long?)>();

            foreach (var rv in removedAttributes)
            {
                if (rv.ReferenceValueId.HasValue)
                    removedReferenceValueIds.Add(rv.ReferenceValueId.Value);

                if (rv.Id != Guid.Empty)
                    removedEntityIds.Add(rv.Id);

                if (!rv.ReferenceValueId.HasValue && rv.Id == Guid.Empty)
                    removedValueContents.Add((rv.StringValue, rv.IntValue, rv.LongValue, rv.DecimalValue, rv.GuidValue, rv.BoolValue, DateKey(rv.DateTimeValue)));
            }
        }

        // Some mappings flow solely during the provisioning (Create) export and must be skipped for Update
        // exports before any evaluation: Initial Export Only mappings (#223), whose target attribute is
        // unmanaged by JIM once the object is past provisioning, and mappings whose target attribute is
        // WritableOnCreate, which the Connected System accepts only as part of creating the object.
        // FlowsOnUpdateExport() carries both rules; see its documentation for why the second one is a
        // synchronisation integrity guard rather than an optimisation. A disabled mapping (#1485) is skipped
        // on Create as much as Update, which is why Enabled sits outside the isCreateOperation escape.
        foreach (var mapping in exportRule.AttributeFlowRules.Where(m => m.Enabled && (isCreateOperation || m.FlowsOnUpdateExport())))
        {
            // For export rules, the target is the CSO attribute
            if (mapping.TargetConnectedSystemAttribute == null)
            {
                Log.Warning("CreateAttributeValueChanges: Export mapping has no TargetConnectedSystemAttribute set");
                continue;
            }

            // A credential attribute (password, unicodePwd) is never staged, on any Connector, whatever the mapping
            // says (#2091). A mapping from before the attribute was denied would otherwise keep writing the secret into
            // Pending Exports until the schema was refreshed. Checked before evaluation, so an Expression producing a
            // password is never run either; the value is never logged or recorded.
            if (CredentialAttributes.IsCredentialAttribute(mapping.TargetConnectedSystemAttribute.Name))
            {
                Log.Warning("CreateAttributeValueChanges: Export mapping targets credential attribute {TargetAttribute}; nothing is staged for it. MVO {MvoId}",
                    LogSanitiser.Sanitise(mapping.TargetConnectedSystemAttribute.Name), mvo.Id);
                flowErrors?.Add(new AttributeFlowError
                {
                    Kind = AttributeFlowErrorKind.CredentialAttributeTarget,
                    TargetAttributeName = mapping.TargetConnectedSystemAttribute.Name
                });
                continue;
            }

            // Unique Value Generation (#242, Phase 2 work package H): a generated mapping evaluates its base
            // expression exactly as an ordinary expression mapping does, but never resolves a value here (the
            // engine performs no I/O, plan decision 6) - it stages a marked, unresolved change for the worker
            // to resolve before the Pending Export is persisted. No-net-change detection cannot decide a
            // pending generation (the value is unknown), so this bypasses it entirely, unconditionally.
            if (mapping.Generation != null)
            {
                mvAttributeDictionary ??= BuildAttributeDictionary(mvo);
                var generatedChange = StageGeneratedExportMapping(mapping, exportRule, mvAttributeDictionary, expressionEvaluator, flowErrors);
                if (generatedChange != null)
                    changes.Add(generatedChange);
                continue;
            }

            foreach (var source in mapping.Sources)
            {
                // Handle expression-based mappings
                if (!string.IsNullOrWhiteSpace(source.Expression))
                {
                    // For Update operations with expressions, we need to check if any source attributes changed
                    // For simplicity, always include expression results for Create, but for Update we include them
                    // because expression results may depend on the changed attributes
                    // TODO (#880): Consider optimising by tracking which MVO attributes the expression depends on

                    // Build expression context with MVO attributes (lazy initialization - only build once)
                    mvAttributeDictionary ??= BuildAttributeDictionary(mvo);

                    // Every change an expression stages is for its one target attribute, so the Connected System
                    // Object's values for it are read once, for staging and for no-net-change detection alike.
                    var heldValues = canDetectNoNetChange
                        ? csoAttributeCache![(existingCso!.Id, mapping.TargetConnectedSystemAttribute.Id)].ToList()
                        : null;

                    // The whole evaluation pipeline (#2055), the same code the Attribute Flow tester runs, then what
                    // export staging stages from it; Drift Detection stages through the same method (#2180).
                    var expressionChanges = StageExportExpressionMapping(mapping, source, exportRule, mvAttributeDictionary,
                        expressionEvaluator, heldValues, flowErrors);

                    // No-net-change detection for expression-based mappings. A list for a multi-valued target stages one
                    // change per value, so each is answered from one lookup of the held values, never a scan of them
                    // (#2645), and the changes kept are those not found current, by identity, again without a scan.
                    List<PendingExportAttributeValueChange> alreadyCurrent = [];
                    if (heldValues != null)
                    {
                        var heldLookup = new HeldAttributeValues(heldValues);
                        alreadyCurrent = expressionChanges.Where(change => IsCsoAttributeAlreadyCurrent(change, heldLookup)).ToList();
                    }

                    foreach (var change in alreadyCurrent)
                    {
                        Log.Debug("CreateAttributeValueChanges: Skipping attribute {AttrId} for CSO {CsoId} - CSO already has current value (expression)",
                            change.AttributeId, existingCso!.Id);
                    }

                    csoAlreadyCurrentCount += alreadyCurrent.Count;
                    noNetChangeSkipped?.AddRange(alreadyCurrent);
                    var alreadyCurrentChanges = alreadyCurrent.ToHashSet();
                    changes.AddRange(expressionChanges.Where(change => !alreadyCurrentChanges.Contains(change)));
                    continue;
                }

                // Handle direct Attribute Flow mappings
                if (source.MetaverseAttribute == null)
                    continue;

                // MVA -> SVA guard (#435), shared with Drift Detection (#2180): no Pending Export is generated for this
                // attribute and an error is recorded; the object's other attributes still export.
                var multiValuedToSingleValuedError = FindMultiValuedToSingleValuedError(mvo, mapping, source);
                if (multiValuedToSingleValuedError != null)
                {
                    flowErrors?.Add(multiValuedToSingleValuedError);
                    continue;
                }

                // The change's shape follows the plurality of the attribute it is written to (#2182), never the
                // plurality of the Metaverse Attribute it comes from: the merge key, every Connector and export
                // confirmation all go by the target's. Per-value Add and Remove only where both are multi-valued.
                // Everywhere else the mapping stages one Update carrying the value the attribute should now hold, or an
                // all-null Update when it should hold none. A single-valued target holds one value, so it is told that
                // value: an Add and a Remove for one became two assignments to one SQL column, and a merge keyed by the
                // attribute kept only the Remove. A multi-valued target fed by a single-valued source is told its whole
                // set is that one value, which is what an Update means to every Connector.
                var perValue = source.MetaverseAttribute.AttributePlurality == AttributePlurality.MultiValued &&
                               mapping.TargetConnectedSystemAttribute.AttributePlurality == AttributePlurality.MultiValued;

                List<(MetaverseObjectAttributeValue? Value, PendingExportAttributeChangeType ChangeType)> stagedValues;
                if (perValue && source.MetaverseAttribute.Type == AttributeDataType.DateTime)
                {
                    // Dates into a multi-valued target are diffed as sets at the target's resolution (#2153, D2).
                    stagedValues = StageDateSetAtTargetResolution(mvo, source.MetaverseAttribute, mapping.TargetConnectedSystemAttribute,
                        changedAttributes, selectsEveryValue, PerValueChangeType, flowErrors);
                }
                else if (perValue)
                {
                    IEnumerable<MetaverseObjectAttributeValue> mvoValues;
                    if (selectsEveryValue)
                    {
                        // A Create provisions the whole object, so it carries every value the Metaverse Object holds,
                        // whatever this pass changed (#2832): synchronisation queues only the values that changed, and
                        // a group provisioned because one member was added must still be created with all of them.
                        // This pass's changed values come first, its removals among them, so an unsent Create rebuilt
                        // from the change still supersedes the Add it carried for a departed member; each value the
                        // Metaverse Object holds is then added once. Asserted-null markers (#91) carry no value and
                        // are invisible here exactly as an absent row.
                        mvoValues = WholeSetForCreate(mvo, source.MetaverseAttribute.Id, changedAttributes);
                    }
                    else
                    {
                        // For Update operations, only include attributes that actually changed (excluding
                        // asserted-null markers, #91, which carry no value to export)
                        var matchingChangedValues = changedAttributes
                            .Where(av => av.AttributeId == source.MetaverseAttribute.Id && !av.NullValue)
                            .ToList();

                        Log.Debug("CreateAttributeValueChanges: Multi-valued Update for attr {AttrName} (Id={AttrId}): " +
                            "changedAttributes has {TotalCount} items, {MatchCount} match this attribute. " +
                            "removedAttributes has {RemovedCount} items",
                            source.MetaverseAttribute.Name, source.MetaverseAttribute.Id,
                            changedAttributes.Count, matchingChangedValues.Count,
                            removedAttributes?.Count ?? 0);

                        mvoValues = matchingChangedValues;
                    }

                    // Each value is added, or removed if it was removed from the MVO. An Update (a replace) per value
                    // would have each value overwrite the one before, exporting only the last.
                    stagedValues = [.. mvoValues.Select(mvoValue => ((MetaverseObjectAttributeValue?)mvoValue, PerValueChangeType(mvoValue)))];
                }
                else
                {
                    var (stage, wholeValue) = SelectWholeAttributeValue(mvo, source.MetaverseAttribute.Id, changedAttributes,
                        removedAttributes, selectsEveryValue);
                    stagedValues = stage ? [(wholeValue, PendingExportAttributeChangeType.Update)] : [];

                    if (stage && wholeValue == null)
                    {
                        Log.Debug("CreateAttributeValueChanges: Attribute {AttrName} holds no value any more - creating a null-clearing export change",
                            source.MetaverseAttribute.Name);
                    }
                }

                // What the Connected System Object holds for the target attribute, gathered on the first value that needs
                // no-net-change detection and kept for this mapping's values alone (#2645). A multi-valued attribute stages
                // one change per value, and checking each against every held value cost the square of a large group's
                // membership; the lookup answers each in constant time.
                HeldAttributeValues? heldTargetValues = null;

                foreach (var (mvoValue, attrChangeType) in stagedValues)
                {
                    // The target Attribute navigation is set deliberately, not just AttributeId: the single-valued
                    // fold in the merge (WithOneChangePerSingleValuedAttribute), the whole-set Update checks
                    // (IsWholeSetUpdate) and the pre-send SingleValuedAttributeChangeValidator all read its
                    // plurality (#2182), and would silently stop working without it.
                    var attributeChange = new PendingExportAttributeValueChange
                    {
                        Id = TimeOrderedIds.New(),
                        Attribute = mapping.TargetConnectedSystemAttribute,
                        AttributeId = mapping.TargetConnectedSystemAttribute.Id,
                        ChangeType = attrChangeType,
                        SyncRuleId = exportRule.Id,
                        SyncRuleName = exportRule.Name
                    };

                    // Set the appropriate value based on data type. A clear carries no value: all fields remain
                    // null, which tells the target system to clear the attribute.
                    if (mvoValue != null)
                    {
                        switch (source.MetaverseAttribute.Type)
                        {
                            case AttributeDataType.Text:
                                attributeChange.StringValue = mvoValue.StringValue;
                                break;
                            case AttributeDataType.Number:
                                attributeChange.IntValue = mvoValue.IntValue;
                                break;
                            case AttributeDataType.DateTime:
                                // A Pending Export carries the date as the target holds it (#2153): canonical, then
                                // floored to the target's resolution, so the target is never sent a value it would
                                // change on the way in.
                                attributeChange.DateTimeValue = DateAtResolution(mvoValue.DateTimeValue, mapping.TargetConnectedSystemAttribute.DateTimeResolution);
                                break;
                            case AttributeDataType.Boolean:
                                attributeChange.BoolValue = mvoValue.BoolValue;
                                break;
                            case AttributeDataType.Guid:
                                attributeChange.GuidValue = mvoValue.GuidValue;
                                break;
                            case AttributeDataType.Binary:
                                attributeChange.ByteValue = mvoValue.ByteValue;
                                break;
                            case AttributeDataType.LongNumber:
                                attributeChange.LongValue = mvoValue.LongValue;
                                break;
                            case AttributeDataType.Decimal:
                                attributeChange.DecimalValue = mvoValue.DecimalValue;
                                break;
                            case AttributeDataType.Reference:
                                // For reference attributes, store the MVO ID as unresolved reference — will be
                                // resolved during export execution. Use navigation with scalar FK fallback for
                                // test compatibility.
                                // Reference recall (#908) supplies pre-resolved values instead: the referenced
                                // Metaverse Object is being deleted, so export-time resolution (which walks
                                // MVO -> joined CSO) can never succeed for it. In that case store the resolved
                                // target value (for example the DN) directly, exactly as export execution would.
                                var referencedMvoId = mvoValue.ReferenceValue?.Id ?? mvoValue.ReferenceValueId;
                                if (!referencedMvoId.HasValue)
                                {
                                    // A reference row with no referenced object carries nothing exportable, for
                                    // example a ghost row left by a pre-#1019 Metaverse Object deletion; emitting
                                    // it would stage an all-null change. A clear never reaches here (it carries no
                                    // value), so the clearing change is unaffected.
                                    Log.Debug("CreateAttributeValueChanges: Skipping valueless reference row {MvoValueId} for attribute {AttrName}",
                                        mvoValue.Id, source.MetaverseAttribute.Name);
                                    continue;
                                }
                                if (preResolvedReferenceValues != null &&
                                    preResolvedReferenceValues.TryGetValue(referencedMvoId.Value, out var preResolvedReference))
                                {
                                    // Named by the object it was captured from too, as export resolution would name it
                                    // (#2809): no-net-change detection and reconciliation then match a resolved row by
                                    // that object, and only an unresolved one by the DN.
                                    attributeChange.StringValue = preResolvedReference.Value;
                                    attributeChange.ResolvedReferenceCsoId = preResolvedReference.ConnectedSystemObjectId;
                                }
                                else
                                {
                                    attributeChange.UnresolvedReferenceValue = referencedMvoId.Value.ToString();
                                }
                                break;
                        }
                    }

                    // A connector-defined attribute (an Exchange recipient's declared state, #2021) is never cleared: an
                    // empty value means "let Exchange decide", so a flow with nothing to give it says nothing (#2021).
                    if (IsConnectorDefinedClear(attributeChange))
                    {
                        Log.Debug("CreateAttributeValueChanges: Attribute {AttrName} is connector-defined and the flow gives it no value; " +
                            "nothing is staged, leaving the choice to Exchange", mapping.TargetConnectedSystemAttribute.Name);
                        continue;
                    }

                    // No-net-change detection for direct attribute mappings
                    // Reference attributes: the change names the referenced MVO by its id in UnresolvedReferenceValue,
                    // and a resolved CSO value is matched by the MVO its referenced CSO is joined to, never by its DN
                    // (ReferenceValueMatches, #2803).
                    if (canDetectNoNetChange)
                    {
                        var targetCsoId = existingCso!.Id;
                        heldTargetValues ??= new HeldAttributeValues(csoAttributeCache![(targetCsoId, attributeChange.AttributeId)]);

                        if (IsCsoAttributeAlreadyCurrent(attributeChange, heldTargetValues))
                        {
                            Log.Debug("CreateAttributeValueChanges: Skipping attribute {AttrId} for CSO {CsoId} - CSO already has current value (direct)",
                                attributeChange.AttributeId, targetCsoId);
                            csoAlreadyCurrentCount++;

                            // The held object it matched is recorded too (#3350): a removal queued when the Metaverse Object
                            // this one replaces was deleted names only that object, so that is what withdraws it.
                            attributeChange.AlreadyHeldReferenceCsoId = heldTargetValues.ReferencedObjectIdFor(attributeChange);
                            noNetChangeSkipped?.Add(attributeChange);
                            continue;
                        }
                    }

                    changes.Add(attributeChange);
                }
            }
        }

        return changes;

        // Whether a value of a multi-valued source, exported per value, is a removal: matched against the removals by
        // the pre-built O(1) lookup sets, in priority order (referenced object, persisted row, then value content).
        PendingExportAttributeChangeType PerValueChangeType(MetaverseObjectAttributeValue mvoValue)
        {
            var isRemoval = removedReferenceValueIds != null && (
                (mvoValue.ReferenceValueId.HasValue && removedReferenceValueIds.Contains(mvoValue.ReferenceValueId.Value)) ||
                (mvoValue.Id != Guid.Empty && removedEntityIds!.Contains(mvoValue.Id)) ||
                (!mvoValue.ReferenceValueId.HasValue && mvoValue.Id == Guid.Empty &&
                    removedValueContents!.Contains((mvoValue.StringValue, mvoValue.IntValue, mvoValue.LongValue,
                        mvoValue.DecimalValue, mvoValue.GuidValue, mvoValue.BoolValue, DateKey(mvoValue.DateTimeValue)))));

            Log.Debug("CreateAttributeValueChanges: Processing MVO value Id={MvoValueId}, RefValueId={RefValueId}, isRemoval={IsRemoval}",
                mvoValue.Id, mvoValue.ReferenceValueId, isRemoval);

            return isRemoval ? PendingExportAttributeChangeType.Remove : PendingExportAttributeChangeType.Add;
        }
    }

    /// <summary>
    /// The values a Create stages for a multi-valued source flowing to a multi-valued target (#2832): this pass's changed
    /// values for the attribute (its removals among them), then every other value the Metaverse Object holds for it, each
    /// once. A value that is both changed and held is the same row, so it is matched by identity.
    /// </summary>
    private static List<MetaverseObjectAttributeValue> WholeSetForCreate(
        MetaverseObject mvo,
        int sourceAttributeId,
        List<MetaverseObjectAttributeValue> changedAttributes)
    {
        var values = changedAttributes
            .Where(av => av.AttributeId == sourceAttributeId && !av.NullValue)
            .ToList();
        var staged = new HashSet<MetaverseObjectAttributeValue>(values, ReferenceEqualityComparer.Instance);

        values.AddRange(mvo.AttributeValues.Where(av => av.AttributeId == sourceAttributeId && !av.NullValue && staged.Add(av)));
        return values;
    }

    /// <summary>
    /// The MVA -> SVA guard (#435): a multi-valued Metaverse source flowing to a single-valued Connected System attribute
    /// can only carry one value. When the Metaverse Object holds more than one value for the source attribute, JIM will
    /// not pick one arbitrarily, since an arbitrary export could never be reconciled on the next import (JIM would not
    /// know which value is authoritative). Export staging and Drift Detection (#2180) both refuse the mapping through
    /// this one predicate, so neither writes a value the other would not.
    /// </summary>
    /// <returns>The error to record when the mapping must stage nothing; null when it may flow.</returns>
    internal static AttributeFlowError? FindMultiValuedToSingleValuedError(MetaverseObject mvo, SyncRuleMapping mapping, SyncRuleMappingSource source)
    {
        var target = mapping.TargetConnectedSystemAttribute;
        if (target == null || source.MetaverseAttribute == null ||
            target.AttributePlurality != AttributePlurality.SingleValued ||
            source.MetaverseAttribute.AttributePlurality != AttributePlurality.MultiValued)
            return null;

        var sourceAttributeId = source.MetaverseAttribute.Id;
        var mvoValueCount = mvo.AttributeValues.Count(av => av.AttributeId == sourceAttributeId && !av.NullValue);
        if (mvoValueCount <= 1)
            return null;

        Log.Error("CreateAttributeValueChanges: Multi-valued source attribute '{SourceAttr}' has {ValueCount} values but " +
            "target attribute '{TargetAttr}' is single-valued. No Pending Export generated for this attribute. MVO {MvoId}",
            source.MetaverseAttribute.Name, mvoValueCount, target.Name, mvo.Id);

        return new AttributeFlowError
        {
            Kind = AttributeFlowErrorKind.MultiValuedToSingleValued,
            SourceAttributeName = source.MetaverseAttribute.Name,
            TargetAttributeName = target.Name,
            ValueCount = mvoValueCount
        };
    }

    /// <summary>
    /// The value a mapping exports as a whole (#2182): the one change it stages where the source and target are not both
    /// multi-valued, so the target is told what the attribute now holds rather than which values came and went. That is
    /// the value this pass gave the attribute (additions precede removals in <paramref name="changedAttributes"/>), else
    /// the one the Metaverse Object holds; a value removed this pass is never it. Removals are matched by identity, not by
    /// content: a reference removed and given again is a new row naming the same object, and it survives.
    /// </summary>
    /// <param name="mvo">The Metaverse Object, holding its values as this pass leaves them.</param>
    /// <param name="sourceAttributeId">The mapping's source Metaverse Attribute.</param>
    /// <param name="changedAttributes">The values this pass changed: additions, then removals.</param>
    /// <param name="removedAttributes">The values this pass removed.</param>
    /// <param name="isCreateOperation">True for a Create, which provisions every mapped attribute whether or not it changed.</param>
    /// <returns>Whether anything is staged, and the value to carry: null for a clear, which is staged when the attribute
    /// changed and no value survives. An Update stages nothing for an attribute this pass did not change, and a Create
    /// nothing for one with no value to provision.</returns>
    private static (bool Stage, MetaverseObjectAttributeValue? Value) SelectWholeAttributeValue(
        MetaverseObject mvo,
        int sourceAttributeId,
        List<MetaverseObjectAttributeValue> changedAttributes,
        HashSet<MetaverseObjectAttributeValue>? removedAttributes,
        bool isCreateOperation)
    {
        // Asserted-null markers (#91) carry no value, so they are invisible here exactly as an absent row.
        var changedValues = changedAttributes
            .Where(av => av.AttributeId == sourceAttributeId && !av.NullValue)
            .ToList();

        if (!isCreateOperation && changedValues.Count == 0)
            return (false, null);

        var survivor = changedValues.Find(av => !IsRemoved(av)) ??
                       mvo.AttributeValues.FirstOrDefault(av => av.AttributeId == sourceAttributeId && !av.NullValue && !IsRemoved(av));

        return survivor != null
            ? (true, survivor)
            : (changedValues.Count > 0, null);

        bool IsRemoved(MetaverseObjectAttributeValue value) => removedAttributes?.Contains(value) == true;
    }

    /// <summary>
    /// The per-value changes a multi-valued date source stages for a multi-valued target (#2153, decision D2): deltas
    /// computed on floored sets, never by flooring each delta. Every date is taken to the target's resolution first;
    /// the target is then told to add each floored value the new set has and the old one lacked, and to remove each the
    /// old set had and the new one lacks. So with {A, B} in one second, for a target that holds the second, removing A
    /// stages nothing: B still needs that second. At the microsecond (no resolution) this is the ordinary set diff.
    /// </summary>
    /// <remarks>
    /// The new set is what the Metaverse Object holds as this pass leaves it (its values, less those removed this pass,
    /// plus those added); the old set is the new set less this pass's additions, plus its removals. Dates that are one
    /// date at the resolution are sent as one, and that is reported (<see cref="AttributeFlowErrorKind.DatesCollapseAtTargetResolution"/>)
    /// so the merging is never silent. An Update stages nothing for an attribute this pass did not change.
    /// </remarks>
    /// <returns>Transient values carrying the floored dates, each with its change type, in ascending date order.</returns>
    private static List<(MetaverseObjectAttributeValue? Value, PendingExportAttributeChangeType ChangeType)> StageDateSetAtTargetResolution(
        MetaverseObject mvo,
        MetaverseAttribute sourceAttribute,
        ConnectedSystemObjectTypeAttribute target,
        List<MetaverseObjectAttributeValue> changedAttributes,
        bool isCreateOperation,
        Func<MetaverseObjectAttributeValue, PendingExportAttributeChangeType> perValueChangeType,
        List<AttributeFlowError>? flowErrors)
    {
        var sourceAttributeId = sourceAttribute.Id;
        var resolution = target.DateTimeResolution;

        // Asserted-null markers (#91) and value-less rows carry no date, so they are invisible here as an absent row.
        var addedKeys = new HashSet<long>();
        var removedKeys = new HashSet<long>();
        var removedRows = new HashSet<MetaverseObjectAttributeValue>(ReferenceEqualityComparer.Instance);
        foreach (var changed in changedAttributes.Where(av => av.AttributeId == sourceAttributeId && !av.NullValue && av.DateTimeValue.HasValue))
        {
            if (perValueChangeType(changed) == PendingExportAttributeChangeType.Remove)
            {
                removedKeys.Add(DateTimeAttributeValue.Key(changed.DateTimeValue!.Value));
                removedRows.Add(changed);
            }
            else
            {
                addedKeys.Add(DateTimeAttributeValue.Key(changed.DateTimeValue!.Value));
            }
        }

        if (!isCreateOperation && addedKeys.Count == 0 && removedKeys.Count == 0)
            return [];

        // The new set: what the Metaverse Object holds, less this pass's removals, plus its additions.
        var newKeys = new HashSet<long>(addedKeys);
        newKeys.UnionWith(mvo.AttributeValues
            .Where(av => av.AttributeId == sourceAttributeId && !av.NullValue && av.DateTimeValue.HasValue &&
                         !removedRows.Contains(av) && perValueChangeType(av) != PendingExportAttributeChangeType.Remove)
            .Select(av => DateTimeAttributeValue.Key(av.DateTimeValue!.Value)));

        // The old set: the new set less this pass's additions, plus its removals. A Create provisions from nothing.
        var oldKeys = new HashSet<long>();
        if (!isCreateOperation)
        {
            oldKeys.UnionWith(newKeys);
            oldKeys.ExceptWith(addedKeys);
            oldKeys.UnionWith(removedKeys);
        }

        var step = DateTimeAttributeValue.ResolutionTicks(resolution);
        var newFloored = newKeys.Select(key => key - key % step).ToHashSet();
        var oldFloored = oldKeys.Select(key => key - key % step).ToHashSet();

        if (newFloored.Count < newKeys.Count)
        {
            Log.Warning("CreateAttributeValueChanges: {ValueCount} dates of '{SourceAttr}' are {TargetCount} at the {Resolution} resolution of " +
                "target attribute '{TargetAttr}', so the target is sent {TargetCount}. MVO {MvoId}",
                newKeys.Count, sourceAttribute.Name, newFloored.Count, resolution, target.Name, newFloored.Count, mvo.Id);
            flowErrors?.Add(new AttributeFlowError
            {
                Kind = AttributeFlowErrorKind.DatesCollapseAtTargetResolution,
                SourceAttributeName = sourceAttribute.Name,
                TargetAttributeName = target.Name,
                ValueCount = newKeys.Count,
                TargetValueCount = newFloored.Count,
                TargetDateTimeResolution = resolution
            });
        }

        var staged = new List<(MetaverseObjectAttributeValue? Value, PendingExportAttributeChangeType ChangeType)>();
        staged.AddRange(newFloored.Where(key => !oldFloored.Contains(key)).Order()
            .Select(key => (TransientDate(key), PendingExportAttributeChangeType.Add)));
        staged.AddRange(oldFloored.Where(key => !newFloored.Contains(key)).Order()
            .Select(key => (TransientDate(key), PendingExportAttributeChangeType.Remove)));
        return staged;

        MetaverseObjectAttributeValue? TransientDate(long ticks) => new()
        {
            AttributeId = sourceAttributeId,
            Attribute = sourceAttribute,
            DateTimeValue = new DateTime(ticks, DateTimeKind.Utc)
        };
    }

    /// <summary>
    /// The Pending Export changes an export Expression mapping stages for a Metaverse Object whose values are
    /// <paramref name="mvAttributeDictionary"/>: the evaluation pipeline (#2055), then what export staging does with its
    /// outcome. Missing Input Behaviour (#1361) and the expression's own exception mapping are shared with a generated
    /// mapping's base expression (Unique Value Generation, #242) through <see cref="ContinueAfterExportSource"/>.
    /// Stopped (FailMapping, its <see cref="AttributeFlowError"/> already recorded) and no value (ContributeNoValue, or a
    /// null result, expected when the referenced attribute does not exist on this Metaverse Object) alike stage nothing,
    /// so the Connected System keeps whatever it holds; the difference is whether it is reported. Drift Detection stages
    /// its corrections for an expression mapping through here too (#2180), so it never asserts a state export staging
    /// would not stage.
    /// </summary>
    /// <param name="heldValues">The Connected System Object's current values for the target attribute, or null when
    /// there is no object yet (a Create) or none was supplied.</param>
    /// <exception cref="SyncExpressionMissingInputException">An input is missing and Missing Input Behaviour is
    /// FailObject.</exception>
    /// <exception cref="SyncExpressionEvaluationException">The expression failed to evaluate.</exception>
    internal static List<PendingExportAttributeValueChange> StageExportExpressionMapping(
        SyncRuleMapping mapping,
        SyncRuleMappingSource source,
        SyncRule exportRule,
        Dictionary<string, object?> mvAttributeDictionary,
        IExpressionEvaluator expressionEvaluator,
        IEnumerable<ConnectedSystemObjectAttributeValue>? heldValues,
        List<AttributeFlowError>? flowErrors)
    {
        var evaluation = AttributeFlowPipeline.EvaluateExport(mvAttributeDictionary, mapping, source, expressionEvaluator);

        if (!ContinueAfterExportSource(evaluation.Source, mapping, source, mvAttributeDictionary, flowErrors) ||
            evaluation.Outcome == AttributeFlowOutcome.NoValue)
            return [];

        return StageExportExpressionResult(mapping, source, exportRule, evaluation, heldValues, flowErrors);
    }

    /// <summary>
    /// The Pending Export changes an export Expression's result stages (#2179), resolved through the one result
    /// handler: every value converted to the target attribute's type, so text a Number attribute cannot hold is
    /// reported rather than sent and "512" stages the number 512, and several values never become their type name.
    /// <list type="bullet">
    /// <item>No value (an empty collection, or blank text for a typed attribute): nothing, the same as a null result.</item>
    /// <item>A value the target's type cannot hold: nothing, and an <see cref="AttributeFlowErrorKind.ExpressionResultNotConvertible"/> error.</item>
    /// <item>Several values for a single-valued target: nothing, and an <see cref="AttributeFlowErrorKind.ExpressionResultMultiValued"/> error.</item>
    /// <item>A single value (not a list), or the one value a single-valued target takes: one Update, as an expression
    /// has always staged.</item>
    /// <item>A list for a multi-valued target, whatever its length: an Add for each value and a Remove for each value
    /// the Connected System Object holds that the result does not, so the target ends up holding exactly the
    /// result. A list of one value is the whole set as much as a list of two is.</item>
    /// </list>
    /// </summary>
    /// <param name="evaluation">The pipeline's evaluation, which produced a result to resolve.</param>
    /// <param name="heldValues">The Connected System Object's current values for the target attribute, or null when
    /// there is no object yet (a Create) or none was supplied.</param>
    private static List<PendingExportAttributeValueChange> StageExportExpressionResult(
        SyncRuleMapping mapping,
        SyncRuleMappingSource source,
        SyncRule exportRule,
        AttributeFlowEvaluation evaluation,
        IEnumerable<ConnectedSystemObjectAttributeValue>? heldValues,
        List<AttributeFlowError>? flowErrors)
    {
        var target = mapping.TargetConnectedSystemAttribute!;

        // Resolved by the pipeline (AttributeFlowPipeline.EvaluateExport): an export expression into a Reference
        // attribute supplies the reference's text (for example a DN), staged as text exactly as it always has been;
        // every other type converts to that type.
        var resolution = evaluation.Resolution!;
        var result = evaluation.Source.Result;

        switch (resolution.Kind)
        {
            case ExpressionResultResolutionKind.NoValue:
                return [];

            case ExpressionResultResolutionKind.NotConvertible:
                // The value itself is source data, so it goes to the Run Profile Execution Item (AttributeFlowError.Value),
                // never to the log.
                Log.Warning("CreateAttributeValueChanges: Expression result cannot be stored in {Type} attribute {AttrName}; " +
                    "no Pending Export generated for this attribute.",
                    target.Type, target.Name);
                flowErrors?.Add(new AttributeFlowError
                {
                    Kind = AttributeFlowErrorKind.ExpressionResultNotConvertible,
                    TargetAttributeName = target.Name,
                    TargetAttributeType = target.Type,
                    Expression = source.Expression,
                    Value = resolution.UnconvertibleValue
                });
                return [];

            case ExpressionResultResolutionKind.SeveralValues:
                Log.Warning("CreateAttributeValueChanges: Expression returned {ValueCount} values for single-valued attribute {AttrName}; " +
                    "no Pending Export generated for this attribute.",
                    resolution.ValueCount, target.Name);
                flowErrors?.Add(new AttributeFlowError
                {
                    Kind = AttributeFlowErrorKind.ExpressionResultMultiValued,
                    TargetAttributeName = target.Name,
                    SourceAttributeName = resolution.SourceAttributeName,
                    Expression = source.Expression,
                    ValueCount = resolution.ValueCount
                });
                return [];
        }

        // A connector-defined attribute (an Exchange recipient's declared state, #2021) is never cleared: an empty value
        // means "let Exchange decide", so an expression yielding one stages nothing, here and in Drift Detection alike.
        if (target.IsConnectorDefined && resolution.Values.All(value => value is string { Length: 0 }))
            return [];

        // A single value keeps the Update an expression has always staged; how a single value meets a multi-valued
        // target is the target-plurality rule (#2182). A list is never routed here by its length: an Update is compared
        // only with the first value the Connected System Object holds, so a list reduced to one value would leave a
        // stale value behind, or not, depending on the order the held values were read in.
        if (target.AttributePlurality != AttributePlurality.MultiValued || !ExpressionResultValues.IsCollection(result))
            return [NewExpressionChange(mapping, exportRule, PendingExportAttributeChangeType.Update, resolution.Values[0])];

        // A list for a multi-valued target. Whether this becomes one whole-set change is the target-plurality rule
        // (#2182); until then each value is an Add, and each held value the result no longer has is a Remove, which
        // every Connector already applies to a multi-valued attribute.
        // Dates are taken to the target's resolution first (#2153, D2), so dates the target holds as one are sent once,
        // and that merging is reported rather than silent.
        var wantedValues = target.Type == AttributeDataType.DateTime
            ? DatesAtTargetResolution(resolution.Values, source, target, flowErrors)
            : resolution.Values;

        var changes = wantedValues
            .Select(value => NewExpressionChange(mapping, exportRule, PendingExportAttributeChangeType.Add, value))
            .ToList();

        if (heldValues != null)
        {
            var wantedKeys = wantedValues.Select(value => TargetValueKey(value, target)).ToHashSet();
            changes.AddRange(heldValues
                .Select(held => (Held: held, Value: HeldTypedValue(held, target.Type)))
                .Where(held => held.Value != null && !wantedKeys.Contains(TargetValueKey(held.Value, target)))
                .Select(held => NewExpressionChange(mapping, exportRule, PendingExportAttributeChangeType.Remove, held.Value!)));
        }

        return changes;
    }

    /// <summary>
    /// The key a value is compared by on the target: a date's at the target's resolution (#2153, D2), every other value's
    /// as <see cref="ExpressionResultValues.Key"/> compares it.
    /// </summary>
    private static object TargetValueKey(object value, ConnectedSystemObjectTypeAttribute target) =>
        value is DateTime date ? DateTimeAttributeValue.Key(date, target.DateTimeResolution) : ExpressionResultValues.Key(value);

    /// <summary>
    /// An expression's dates for a multi-valued target, taken to the target's resolution and made distinct there (#2153,
    /// D2). Where two or more are one date at the resolution, the target is sent it once, and that is reported.
    /// </summary>
    private static List<object> DatesAtTargetResolution(
        IReadOnlyList<object> values,
        SyncRuleMappingSource source,
        ConnectedSystemObjectTypeAttribute target,
        List<AttributeFlowError>? flowErrors)
    {
        var canonicalCount = values.Select(ExpressionResultValues.Key).Distinct().Count();
        var floored = values
            .Select(value => value is DateTime date ? DateTimeAttributeValue.ToResolution(date, target.DateTimeResolution) : value)
            .DistinctBy(value => TargetValueKey(value, target))
            .ToList();

        if (floored.Count < canonicalCount)
        {
            Log.Warning("CreateAttributeValueChanges: Expression returned {ValueCount} dates for attribute {AttrName}, which are {TargetCount} " +
                "at its {Resolution} resolution; the target is sent {TargetCount}.",
                canonicalCount, target.Name, floored.Count, target.DateTimeResolution, floored.Count);
            flowErrors?.Add(new AttributeFlowError
            {
                Kind = AttributeFlowErrorKind.DatesCollapseAtTargetResolution,
                TargetAttributeName = target.Name,
                Expression = source.Expression,
                ValueCount = canonicalCount,
                TargetValueCount = floored.Count,
                TargetDateTimeResolution = target.DateTimeResolution
            });
        }

        return floored;
    }

    /// <summary>
    /// A Connected System Object attribute value's value in the field of <paramref name="type"/>, or null when it holds
    /// none there. Reference values are not compared with expression results, which supply them as text.
    /// </summary>
    private static object? HeldTypedValue(ConnectedSystemObjectAttributeValue held, AttributeDataType type) => type switch
    {
        AttributeDataType.Text => held.StringValue,
        AttributeDataType.Number => held.IntValue,
        AttributeDataType.LongNumber => held.LongValue,
        AttributeDataType.Decimal => held.DecimalValue,
        AttributeDataType.DateTime => held.DateTimeValue,
        AttributeDataType.Boolean => held.BoolValue,
        AttributeDataType.Guid => held.GuidValue,
        AttributeDataType.Binary => held.ByteValue,
        _ => null
    };

    /// <summary>
    /// A Pending Export change carrying one converted expression value in its typed field.
    /// </summary>
    private static PendingExportAttributeValueChange NewExpressionChange(
        SyncRuleMapping mapping,
        SyncRule exportRule,
        PendingExportAttributeChangeType changeType,
        object value)
    {
        var change = new PendingExportAttributeValueChange
        {
            Id = TimeOrderedIds.New(),
            Attribute = mapping.TargetConnectedSystemAttribute!,
            AttributeId = mapping.TargetConnectedSystemAttribute!.Id,
            ChangeType = changeType,
            SyncRuleId = exportRule.Id,
            SyncRuleName = exportRule.Name
        };

        switch (value)
        {
            case string text: change.StringValue = text; break;
            case int number: change.IntValue = number; break;
            case long longNumber: change.LongValue = longNumber; break;
            case decimal decimalNumber: change.DecimalValue = decimalNumber; break;
            // As the target holds it (#2153, D2): canonical, floored to the target's resolution.
            case DateTime date: change.DateTimeValue = DateTimeAttributeValue.ToResolution(date, mapping.TargetConnectedSystemAttribute.DateTimeResolution); break;
            case bool flag: change.BoolValue = flag; break;
            case Guid guid: change.GuidValue = guid; break;
            case byte[] bytes: change.ByteValue = bytes; break;
            default:
                // ExpressionResultConverter only produces the types above; anything else is a JIM fault.
                throw new InvalidOperationException(
                    $"An expression value of type '{value.GetType().Name}' has no field on a Pending Export change.");
        }

        return change;
    }

    /// <summary>
    /// What an export expression mapping's Expression source stages for a Metaverse Object whose values are
    /// <paramref name="mvAttributeDictionary"/>: its result, or null when it stages nothing (no value, or a mapping-level
    /// fault export staging reports for itself). Generated Value Forms (#2023) checks an export expression built from a
    /// generated value with it before the value is issued, so what is checked is what export staging then sends. Throws
    /// exactly as export staging does for an expression that fails.
    /// </summary>
    internal static object? EvaluateExportExpressionValue(
        SyncRuleMapping mapping,
        SyncRuleMappingSource source,
        Dictionary<string, object?> mvAttributeDictionary,
        IExpressionEvaluator expressionEvaluator)
    {
        var evaluation = EvaluateExportExpressionSource(mapping, source, mvAttributeDictionary, expressionEvaluator, flowErrors: null);
        return evaluation?.Outcome == ExpressionSourceOutcome.Result ? evaluation.Result : null;
    }

    /// <summary>
    /// Runs the first half of the evaluation pipeline (<see cref="AttributeFlowPipeline.EvaluateSource"/>, #2055) for one
    /// export mapping's Expression source against the Metaverse Object, then applies what export staging does with a
    /// stopped source (<see cref="ContinueAfterExportSource"/>). Used by a generated mapping's base expression (Unique
    /// Value Generation, #242, Phase 2 work package H) and by Generated Value Forms.
    /// </summary>
    /// <returns>Null when Missing Input Behaviour is FailMapping (its <see cref="AttributeFlowError"/> is already
    /// recorded); otherwise a result or no value.</returns>
    private static ExpressionSourceEvaluation? EvaluateExportExpressionSource(
        SyncRuleMapping mapping,
        SyncRuleMappingSource source,
        Dictionary<string, object?> mvAttributeDictionary,
        IExpressionEvaluator expressionEvaluator,
        List<AttributeFlowError>? flowErrors)
    {
        var evaluated = AttributeFlowPipeline.EvaluateSource(expressionEvaluator, source.Expression!, source.MissingInputBehaviour,
            connectedSystemAttributes: null, mvAttributeDictionary);

        return ContinueAfterExportSource(evaluated, mapping, source, mvAttributeDictionary, flowErrors) ? evaluated : null;
    }

    /// <summary>
    /// What export staging does with the first half of the pipeline's outcome (#1361 Missing Input Behaviour): an
    /// Expression whose input is absent evaluates cleanly and produces a structurally broken value that the Connected
    /// System is then asked to accept, so the administrator chooses what an absent input means. Only Metaverse inputs
    /// are considered, because export evaluation runs against the Metaverse Object alone. <c>FailObject</c> throws
    /// <see cref="SyncExpressionMissingInputException"/> for the worker to record; <c>FailMapping</c> records an
    /// <see cref="AttributeFlowError"/> and stages nothing. A thrown export Expression is surfaced as an errored object,
    /// never swallowed and never conflated with a deliberate null result: it is rethrown as
    /// <see cref="SyncExpressionEvaluationException"/> for the worker to record as an ExpressionEvaluationError RPEI.
    /// </summary>
    /// <returns>True to continue with the result or no value; false when the mapping stops here.</returns>
    private static bool ContinueAfterExportSource(
        ExpressionSourceEvaluation evaluated,
        SyncRuleMapping mapping,
        SyncRuleMappingSource source,
        Dictionary<string, object?> mvAttributeDictionary,
        List<AttributeFlowError>? flowErrors)
    {
        switch (evaluated.Outcome)
        {
            case ExpressionSourceOutcome.MissingInputFailedObject:
                throw new SyncExpressionMissingInputException(source.Expression,
                    mapping.TargetConnectedSystemAttribute?.Name, evaluated.MissingInputs);

            case ExpressionSourceOutcome.MissingInputFailedMapping:
                flowErrors?.Add(new AttributeFlowError
                {
                    Kind = AttributeFlowErrorKind.ExpressionMissingInput,
                    TargetAttributeName = mapping.TargetConnectedSystemAttribute!.Name,
                    Expression = source.Expression,
                    MissingInputs = evaluated.MissingInputs
                });
                return false;

            case ExpressionSourceOutcome.EvaluationFailed:
                throw BuildExportExpressionEvaluationException(mapping, source, evaluated.EvaluationException!);

            case ExpressionSourceOutcome.NoValue when evaluated.MissingInputs.Count == 0:
                // Null is expected when the referenced attribute doesn't exist on this MVO.
                Log.Debug("EvaluateExportExpressionSource: Expression '{Expression}' returned null. Available attributes: [{Attributes}]",
                    source.Expression, string.Join(", ", mvAttributeDictionary.Keys));
                return true;

            default:
                return true;
        }
    }

    /// <summary>
    /// Stages a generated export mapping's (Unique Value Generation, #242, Phase 2 work package H) pending
    /// change: evaluates the base expression exactly as <see cref="EvaluateExportExpressionSource"/> evaluates
    /// an ordinary one, then produces an unresolved, marked <see cref="PendingExportAttributeValueChange"/>
    /// (Update, single value, every value field left null) carrying a <see cref="PendingGeneratedExportValue"/>
    /// for the worker to resolve before the Pending Export is persisted. Returns null only when nothing is
    /// staged at all: the base expression's Missing Input Behaviour is <c>FailMapping</c> (its
    /// <see cref="AttributeFlowError"/> was already recorded) - the only outcome with nothing to resolve later,
    /// since even a missing input otherwise becomes a marked change carrying <c>BaseUnavailable</c> so the
    /// worker can still reassert a live assignment (FR 10).
    /// </summary>
    private static PendingExportAttributeValueChange? StageGeneratedExportMapping(
        SyncRuleMapping mapping,
        SyncRule exportRule,
        Dictionary<string, object?> mvAttributeDictionary,
        IExpressionEvaluator expressionEvaluator,
        List<AttributeFlowError>? flowErrors)
    {
        var source = AttributeFlowPipeline.GeneratedBaseSource(mapping);

        string? baseValue;
        bool baseUnavailable;

        if (source == null)
        {
            // No base expression: valid for Sequence and Random tokens (SyncRuleMappingGenerationValidator).
            baseValue = null;
            baseUnavailable = false;
        }
        else
        {
            var evaluation = EvaluateExportExpressionSource(mapping, source, mvAttributeDictionary, expressionEvaluator, flowErrors);

            if (evaluation == null)
            {
                // FailMapping already recorded its AttributeFlowError; nothing is staged for this attribute at
                // all, exactly as an ordinary mapping in the same state stages nothing.
                return null;
            }

            // The checks a base must pass, shared with import and the tester (#2055). Export applies no value processing.
            var generated = AttributeFlowPipeline.ResolveGeneratedBase(evaluation, processText: null);
            switch (generated.Outcome)
            {
                case GeneratedBaseOutcome.Base:
                    baseValue = generated.BaseValue;
                    baseUnavailable = false;
                    break;

                // Missing inputs (ContributeNoValue, the default Missing Input Behaviour for a generated mapping,
                // FR 29) or a null result: wait. The worker resolves this as StickyOnly, which reasserts whatever the
                // Connected System Object already holds rather than clearing it (FR 10): a committed generated value
                // must never be recomputed or cleared by its inputs.
                case GeneratedBaseOutcome.Waits:
                    baseValue = null;
                    baseUnavailable = true;
                    break;

                // Several values, or a value with no text form: a misconfiguration, not data to select from. Nothing
                // is staged for this attribute this pass.
                case GeneratedBaseOutcome.Error:
                    flowErrors?.Add(GeneratedBaseError(generated, mapping.TargetConnectedSystemAttribute!.Name, source.Expression));
                    return null;

                default:
                    throw new InvalidOperationException($"Unexpected generated base outcome '{generated.Outcome}' for a mapping with a base expression.");
            }
        }

        return new PendingExportAttributeValueChange
        {
            Id = TimeOrderedIds.New(),
            Attribute = mapping.TargetConnectedSystemAttribute!,
            AttributeId = mapping.TargetConnectedSystemAttribute!.Id,
            ChangeType = PendingExportAttributeChangeType.Update,
            SyncRuleId = exportRule.Id,
            SyncRuleName = exportRule.Name,
            PendingGeneration = new PendingGeneratedExportValue
            {
                Mapping = mapping,
                BaseValue = baseValue,
                BaseUnavailable = baseUnavailable
            }
        };
    }

    /// <summary>
    /// Compares a Pending Export attribute value change against existing CSO attribute values
    /// to determine if they represent a no-net-change (CSO already has the target state).
    /// Supports multi-valued attributes where a single attribute can have multiple values.
    /// </summary>
    /// <param name="pendingChange">The pending change to export.</param>
    /// <param name="existingValues">The existing CSO attribute values for this attribute, may be empty.</param>
    /// <returns>True if the operation is a no-net-change (should be skipped), false otherwise.</returns>
    public static bool IsCsoAttributeAlreadyCurrent(
        PendingExportAttributeValueChange pendingChange,
        IEnumerable<ConnectedSystemObjectAttributeValue>? existingValues)
    {
        // Convert to list once to avoid multiple enumeration
        var valuesList = existingValues?.ToList() ?? [];

        switch (pendingChange.ChangeType)
        {
            case PendingExportAttributeChangeType.Add:
                // For Add: skip if the value already exists in CSO (no-net-change)
                // If the value doesn't exist, we need to add it (not a no-net-change)
                return valuesList.Any(ev => ValuesMatch(pendingChange, ev));

            case PendingExportAttributeChangeType.Remove:
                // For Remove: skip if the value doesn't exist in CSO (no-net-change)
                // If the value exists, we need to remove it (not a no-net-change)
                return !valuesList.Any(ev => ValuesMatch(pendingChange, ev));

            default:
                return IsCsoAttributeAlreadyCurrentAsAWhole(pendingChange, valuesList);
        }
    }

    /// <summary>
    /// The same answer as <see cref="IsCsoAttributeAlreadyCurrent(PendingExportAttributeValueChange, IEnumerable{ConnectedSystemObjectAttributeValue})"/>,
    /// against values gathered once for every change staged for the attribute (#2645): a per-value Add or Remove is
    /// answered by lookup instead of by comparing it with every value the Connected System Object holds, which for a
    /// large group cost the square of its membership.
    /// </summary>
    /// <param name="pendingChange">The pending change to export.</param>
    /// <param name="heldValues">The Connected System Object's values for the change's attribute.</param>
    /// <returns>True if the operation is a no-net-change (should be skipped), false otherwise.</returns>
    internal static bool IsCsoAttributeAlreadyCurrent(PendingExportAttributeValueChange pendingChange, HeldAttributeValues heldValues) =>
        pendingChange.ChangeType switch
        {
            PendingExportAttributeChangeType.Add => heldValues.HoldsMatchFor(pendingChange),
            PendingExportAttributeChangeType.Remove => !heldValues.HoldsMatchFor(pendingChange),
            _ => IsCsoAttributeAlreadyCurrentAsAWhole(pendingChange, heldValues.Values)
        };

    /// <summary>
    /// No-net-change detection for a change that sets, or clears, the attribute as a whole rather than adding or removing
    /// one of its values: a RemoveAll, or an Update.
    /// </summary>
    private static bool IsCsoAttributeAlreadyCurrentAsAWhole(
        PendingExportAttributeValueChange pendingChange,
        IReadOnlyList<ConnectedSystemObjectAttributeValue> valuesList)
    {
        switch (pendingChange.ChangeType)
        {
            case PendingExportAttributeChangeType.RemoveAll:
                // For RemoveAll: skip if CSO has no values for this attribute (no-net-change)
                // If CSO has values, we need to remove them (not a no-net-change)
                return valuesList.Count == 0;

            case PendingExportAttributeChangeType.Update when IsWholeSetUpdate(pendingChange):
                // An Update against a multi-valued attribute sets its whole value set (#2182), so it is a no-net-change
                // only when the target holds exactly that value, or nothing for a clear. Comparing with the first value
                // alone counted [a, stray] as current and [stray, a] as not, so whether a stray value was ever
                // corrected depended on the order the target returned its values in.
                if (IsPendingChangeEmpty(pendingChange))
                    return valuesList.Count == 0;

                return valuesList.Count == 1 && ValuesMatch(pendingChange, valuesList[0]);

            case PendingExportAttributeChangeType.Update:
            default:
                // For Update (single-valued): use existing single-value comparison logic
                var existingValue = valuesList.FirstOrDefault();
                return IsSingleValueMatch(pendingChange, existingValue);
        }
    }

    /// <summary>
    /// Checks if a pending change value matches an existing CSO attribute value.
    /// Used for multi-valued attribute comparison (Add/Remove operations).
    /// </summary>
    /// <remarks>
    /// A reference is compared by <see cref="ReferenceValueMatches"/>, the rule reconciliation confirms it by (#2803). A
    /// change is a reference when it carries an unresolved reference, names the object export resolution resolved it to,
    /// or carries text against a held value holding a reference's text: a reference recall stages the distinguished name
    /// it captured as text (#908), and the target keeps a reference's distinguished name in
    /// <c>UnresolvedReferenceValue</c>, resolved or not.
    /// <para>
    /// <see cref="HeldAttributeValues"/> answers the same question by lookup, keyed exactly as this method decides, so a
    /// change to this method needs the same change there; <c>HeldAttributeValuesDifferentialTests</c> fails until the two
    /// agree (#2645).
    /// </para>
    /// </remarks>
    internal static bool ValuesMatch(
        PendingExportAttributeValueChange pendingChange,
        ConnectedSystemObjectAttributeValue existingValue)
    {
        if (!string.IsNullOrEmpty(pendingChange.UnresolvedReferenceValue) || pendingChange.ResolvedReferenceCsoId.HasValue ||
            (pendingChange.StringValue != null && existingValue.UnresolvedReferenceValue != null))
        {
            return ReferenceValueMatches(pendingChange, existingValue);
        }

        // Compare based on which value type is set
        // String comparison: exact for ordinary attributes; an identifier ignores case unless declared case-exact,
        // because the directory reports a name in the case it stored (#2195, #2051)
        if (pendingChange.StringValue != null || existingValue.StringValue != null)
        {
            return AttributeValueComparison.AreSame(pendingChange.Attribute, pendingChange.StringValue, existingValue.StringValue);
        }

        // Integer comparison
        if (pendingChange.IntValue.HasValue || existingValue.IntValue.HasValue)
        {
            return pendingChange.IntValue == existingValue.IntValue;
        }

        // Long comparison
        if (pendingChange.LongValue.HasValue || existingValue.LongValue.HasValue)
        {
            return pendingChange.LongValue == existingValue.LongValue;
        }

        // Decimal comparison: nullable decimal == is numeric and scale-insensitive, so 5.0 matches 5.00
        if (pendingChange.DecimalValue.HasValue || existingValue.DecimalValue.HasValue)
        {
            return pendingChange.DecimalValue == existingValue.DecimalValue;
        }

        // DateTime comparison, canonically (#2153): a value read from the database is Kind Local and to the microsecond.
        // At the target's resolution (D2), so a difference the target cannot hold is no difference.
        if (pendingChange.DateTimeValue.HasValue || existingValue.DateTimeValue.HasValue)
        {
            return DateTimeAttributeValue.AreEqual(pendingChange.DateTimeValue, existingValue.DateTimeValue, pendingChange.Attribute?.DateTimeResolution);
        }

        // Boolean comparison
        if (pendingChange.BoolValue.HasValue || existingValue.BoolValue.HasValue)
        {
            return pendingChange.BoolValue == existingValue.BoolValue;
        }

        // Guid comparison
        if (pendingChange.GuidValue.HasValue || existingValue.GuidValue.HasValue)
        {
            return pendingChange.GuidValue == existingValue.GuidValue;
        }

        // Binary comparison
        if (pendingChange.ByteValue != null || existingValue.ByteValue != null)
        {
            if (pendingChange.ByteValue == null && existingValue.ByteValue == null)
                return true;
            if (pendingChange.ByteValue == null || existingValue.ByteValue == null)
                return false;
            return pendingChange.ByteValue.SequenceEqual(existingValue.ByteValue);
        }

        // Unresolved reference comparison (only if neither side used cross-field DN)
        if (pendingChange.UnresolvedReferenceValue != null || existingValue.UnresolvedReferenceValue != null)
        {
            return AttributeValueComparison.AreSame(pendingChange.Attribute, pendingChange.UnresolvedReferenceValue, existingValue.UnresolvedReferenceValue);
        }

        // Both null/empty - consider them matching
        return true;
    }

    /// <summary>
    /// Whether a held reference row holds the reference a change names, by the rule reconciliation confirms it by
    /// (<see cref="ReferenceRowMatches"/>, #2803): a resolved row is matched by the object it names alone, never by its
    /// distinguished name, an unresolved row by its distinguished name (ignoring case unless the attribute is case-exact),
    /// and a change naming no object matches any row by its distinguished name.
    /// </summary>
    /// <remarks>
    /// Export staging adds the one way of naming an object that reconciliation never sees: a change staged before export
    /// resolution names the referenced Metaverse Object by its id (<see cref="NamedMetaverseObjectId"/>). A resolved row
    /// whose object is joined to a Metaverse Object matches it by that id; a resolved row whose object is joined to none
    /// names some other object and does not match; an unresolved row is compared by text as the rule says.
    /// </remarks>
    internal static bool ReferenceValueMatches(PendingExportAttributeValueChange change, ConnectedSystemObjectAttributeValue row)
    {
        if (!change.ResolvedReferenceCsoId.HasValue && NamedMetaverseObjectId(change) is { } metaverseObjectId)
        {
            if (row.ReferenceValue?.MetaverseObjectId is { } rowMetaverseObjectId)
                return rowMetaverseObjectId == metaverseObjectId;

            if (row.ReferenceValueId.HasValue)
                return false;
        }

        return ReferenceRowMatches(row, change);
    }

    /// <summary>
    /// The Metaverse Object a change staged before export resolution names: its unresolved reference, when that is a
    /// Metaverse Object id. Null for a change naming its reference by text, or resolved at export.
    /// </summary>
    internal static Guid? NamedMetaverseObjectId(PendingExportAttributeValueChange change) =>
        !string.IsNullOrEmpty(change.UnresolvedReferenceValue) && Guid.TryParse(change.UnresolvedReferenceValue, out var metaverseObjectId)
            ? metaverseObjectId
            : null;

    /// <summary>
    /// Compares a Pending Export attribute value change against a single existing CSO attribute value
    /// to determine if they represent the same value (no-net-change).
    /// Used for single-valued Update operations.
    /// </summary>
    /// <param name="pendingChange">The pending change to export.</param>
    /// <param name="existingValue">The existing CSO attribute value, or null if no value exists.</param>
    /// <returns>True if the values are identical (no-net-change), false otherwise.</returns>
    private static bool IsSingleValueMatch(
        PendingExportAttributeValueChange pendingChange,
        ConnectedSystemObjectAttributeValue? existingValue)
    {
        // If no existing value, this is a new attribute - not a no-net-change
        if (existingValue == null)
        {
            // Check if the pending change is also null/empty
            var isEmpty = IsPendingChangeEmpty(pendingChange);
            Log.Debug("IsSingleValueMatch: existingValue is null, pendingChange empty={IsEmpty}, IntValue={IntValue}, StringValue={StringValue}",
                isEmpty, pendingChange.IntValue, LogSanitiser.Sanitise(pendingChange.StringValue));
            return isEmpty;
        }

        var result = ValuesMatch(pendingChange, existingValue);
        Log.Debug("IsSingleValueMatch: Comparing pendingChange (IntValue={PendingInt}, StringValue={PendingStr}) with existingValue (IntValue={ExistingInt}, StringValue={ExistingStr}). Result={Result}",
            pendingChange.IntValue, LogSanitiser.Sanitise(pendingChange.StringValue), existingValue.IntValue, LogSanitiser.Sanitise(existingValue.StringValue), result);
        return result;
    }

    /// <summary>
    /// Builds a dictionary of attribute values from a Metaverse Object for expression evaluation.
    /// The dictionary keys are attribute names, and values are the attribute values.
    /// </summary>
    internal static Dictionary<string, object?> BuildAttributeDictionary(MetaverseObject mvo)
        => BuildAttributeDictionary(mvo, mvo.AttributeValues);

    /// <summary>
    /// The single implementation of a Metaverse expression dictionary, over whichever set of the object's values the
    /// caller supplies: its persisted values for export evaluation (<see cref="BuildAttributeDictionary(MetaverseObject)"/>),
    /// or its effective values as of this pass for a Metaverse-Derived Attribute Flow
    /// (<see cref="BuildEffectiveAttributeDictionary"/>, #1750). Sharing it is what guarantees an export expression
    /// and a derived flow reading the same attribute see the same value: keys case-insensitive, values typed by the
    /// attribute's data type, asserted-null markers absent, and every value of a multi-valued attribute read as
    /// <see cref="ExpressionAttributeDictionary"/> reads them (#2053).
    /// </summary>
    private static Dictionary<string, object?> BuildAttributeDictionary(MetaverseObject mvo, IEnumerable<MetaverseObjectAttributeValue> values)
    {
        var attributes = new ExpressionAttributeDictionary();

        if (mvo.Type == null)
        {
            Log.Warning("BuildAttributeDictionary: MVO {MvoId} has null Type, cannot build attribute dictionary", mvo.Id);
            return attributes.Build();
        }

        // Exclude asserted-null markers (#91): they carry no value, so the expression context must treat the
        // attribute as absent (mv["x"] resolves to null) rather than seeing a phantom value.
        foreach (var attributeValue in values.Where(av => !av.NullValue))
        {
            if (attributeValue.Attribute == null)
            {
                // Log warning for diagnostic purposes - this indicates a missing Include or EF tracking issue
                Log.Warning("BuildAttributeDictionary: MVO {MvoId} has attribute value with AttributeId={AttrId} but Attribute navigation property is null. " +
                    "This will cause expression-based mappings to fail for this attribute.",
                    mvo.Id, attributeValue.AttributeId);
                continue;
            }

            attributes.Add(attributeValue.Attribute.Name, ToExpressionValue(attributeValue));
        }

        return attributes.Build();
    }

    /// <summary>
    /// The value an expression sees for one Metaverse Object attribute value, typed by the attribute's data type.
    /// </summary>
    internal static object? ToExpressionValue(MetaverseObjectAttributeValue attributeValue) => attributeValue.Attribute.Type switch
    {
        AttributeDataType.Text => attributeValue.StringValue,
        AttributeDataType.Number => attributeValue.IntValue,
        AttributeDataType.LongNumber => attributeValue.LongValue,
        AttributeDataType.Decimal => attributeValue.DecimalValue,
        AttributeDataType.DateTime => attributeValue.DateTimeValue,
        AttributeDataType.Boolean => attributeValue.BoolValue,
        AttributeDataType.Guid => attributeValue.GuidValue,
        AttributeDataType.Binary => attributeValue.ByteValue,
        // Fall back to the FK scalar when the navigation is not loaded: reconciler-flagged MVOs
        // (#892) arrive via a no-tracking query that deliberately omits the ReferenceValue Include.
        AttributeDataType.Reference => attributeValue.ReferenceValue?.Id.ToString() ?? attributeValue.ReferenceValueId?.ToString(),
        _ => null
    };

    /// <summary>
    /// Builds a <see cref="SyncExpressionEvaluationException"/> carrying the failing export expression and
    /// the target connected system attribute name, so the worker can record an ExpressionEvaluationError
    /// RPEI for the Metaverse Object being evaluated.
    /// </summary>
    private static SyncExpressionEvaluationException BuildExportExpressionEvaluationException(
        SyncRuleMapping mapping, SyncRuleMappingSource source, Exception innerException)
    {
        return new SyncExpressionEvaluationException(source.Expression, mapping.TargetConnectedSystemAttribute?.Name, innerException);
    }

    /// <summary>
    /// Generates a composite key for a PendingExportAttributeValueChange that identifies the specific
    /// attribute+value combination. For multi-valued attributes like group membership, each individual value
    /// gets a distinct key, allowing merge sources to contribute different values for the same attribute.
    /// </summary>
    internal static string GetAttributeChangeKey(PendingExportAttributeValueChange change)
    {
        // Build a value identifier from whichever value field is populated
        var valueId = change.UnresolvedReferenceValue
            ?? change.StringValue
            ?? change.GuidValue?.ToString()
            ?? change.IntValue?.ToString()
            ?? change.LongValue?.ToString()
            // Canonical form is mandatory for decimals: a raw ToString preserves trailing zeros, so 5.0
            // and 5.00 would produce different merge keys and defeat multi-valued dedupe/merge.
            ?? (change.DecimalValue.HasValue ? DecimalAttributeValue.ToCanonicalString(change.DecimalValue.Value) : null)
            // A date keys on its canonical ticks (#2153): a round-trip string depends on Kind, which gave a database-read
            // Local value and an in-memory Utc value of the same instant two keys.
            ?? (change.DateTimeValue.HasValue ? DateTimeAttributeValue.Key(change.DateTimeValue.Value).ToString(CultureInfo.InvariantCulture) : null)
            ?? change.BoolValue?.ToString()
            ?? (change.ByteValue != null ? Convert.ToBase64String(change.ByteValue) : null)
            ?? string.Empty;

        return $"{change.AttributeId}:{valueId}";
    }

    /// <summary>
    /// Returns a merge key for deduplicating attribute changes when combining Pending Exports. For
    /// single-valued attributes, the key is just the attribute id: the newest change always wins regardless
    /// of value (both surviving would export "SINGLE-VALUE attribute specified more than once"). For
    /// multi-valued attributes, the key includes the value so distinct values are preserved during merge.
    /// </summary>
    internal static string GetAttributeChangeMergeKey(PendingExportAttributeValueChange change)
    {
        if (change.Attribute?.AttributePlurality != AttributePlurality.MultiValued)
            return change.AttributeId.ToString();

        return GetAttributeChangeKey(change);
    }

    /// <summary>
    /// The changes, with every single-valued attribute named more than once among them folded into one Update (#2182).
    /// The last change that is not a removal decides it, carrying its value (or, for an all-null Update, the clear) and
    /// becoming the Update itself; a removal is implied by whatever replaces the value, so it never decides while
    /// anything else is present. An attribute with only removals among them is cleared: a new all-null Update stands for
    /// them. Order is kept, the fold taking the place of the attribute's first change.
    /// </summary>
    /// <remarks>
    /// Export staging gives a single-valued attribute exactly one change, so in the ordinary case there is nothing to
    /// fold and <paramref name="changes"/> itself is returned, allocation-free. The deciding change is converted in place
    /// rather than copied, so anything resolved against it by identity afterwards (a generated value's marker, Unique
    /// Value Generation) still finds it.
    /// </remarks>
    /// <param name="changes">The changes about to be merged into a Pending Export.</param>
    internal static List<PendingExportAttributeValueChange> WithOneChangePerSingleValuedAttribute(List<PendingExportAttributeValueChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var foldedAttributeIds = changes
            .Where(change => change.Attribute?.AttributePlurality == AttributePlurality.SingleValued)
            .GroupBy(change => change.AttributeId)
            .Where(group => group.Skip(1).Any())
            .Select(group => group.Key)
            .ToHashSet();

        if (foldedAttributeIds.Count == 0)
            return changes;

        var folded = new List<PendingExportAttributeValueChange>(changes.Count);
        var placed = new HashSet<int>();
        foreach (var change in changes)
        {
            if (!foldedAttributeIds.Contains(change.AttributeId))
                folded.Add(change);
            else if (placed.Add(change.AttributeId))
                folded.Add(FoldSingleValuedAttributeChanges([.. changes.Where(c => c.AttributeId == change.AttributeId)]));
        }

        return folded;
    }

    /// <summary>
    /// The one Update a single-valued attribute's several changes come to: see
    /// <see cref="WithOneChangePerSingleValuedAttribute"/>.
    /// </summary>
    private static PendingExportAttributeValueChange FoldSingleValuedAttributeChanges(List<PendingExportAttributeValueChange> attributeChanges)
    {
        var deciding = attributeChanges.LastOrDefault(change =>
            change.ChangeType is PendingExportAttributeChangeType.Add or PendingExportAttributeChangeType.Update);

        if (deciding != null)
        {
            deciding.ChangeType = PendingExportAttributeChangeType.Update;
            return deciding;
        }

        var last = attributeChanges[^1];
        return new PendingExportAttributeValueChange
        {
            Id = TimeOrderedIds.New(),
            Attribute = last.Attribute,
            AttributeId = last.AttributeId,
            ChangeType = PendingExportAttributeChangeType.Update,
            SyncRuleId = last.SyncRuleId,
            SyncRuleName = last.SyncRuleName
        };
    }

    /// <summary>
    /// A copy of a change surviving a merge (<see cref="SelectSurvivingDriftChanges"/>), for the Pending Export that
    /// replaces the one holding it. It takes a new id, because the original's row is deleted with its Pending Export,
    /// and keeps its place in the export lifecycle (#2039 Phase 0): one already sent stays awaiting confirmation with
    /// its attempt count, and a held change stays held, or the next import would retry a value the target refuses
    /// until the Initial Password is delivered, or report a change Exchange has yet to make (#2021).
    /// </summary>
    internal static PendingExportAttributeValueChange CarryOverSurvivingChange(PendingExportAttributeValueChange change) => new()
    {
        Id = TimeOrderedIds.New(),
        AttributeId = change.AttributeId,
        Attribute = change.Attribute,
        StringValue = change.StringValue,
        DateTimeValue = change.DateTimeValue,
        IntValue = change.IntValue,
        LongValue = change.LongValue,
        DecimalValue = change.DecimalValue,
        ByteValue = change.ByteValue,
        GuidValue = change.GuidValue,
        BoolValue = change.BoolValue,
        UnresolvedReferenceValue = change.UnresolvedReferenceValue,
        ResolvedReferenceCsoId = change.ResolvedReferenceCsoId,
        ChangeType = change.ChangeType,
        SyncRuleId = change.SyncRuleId,
        SyncRuleName = change.SyncRuleName,
        Status = change.Status,
        ExportAttemptCount = change.ExportAttemptCount,
        LastExportedAt = change.LastExportedAt,
        LastImportedValue = change.LastImportedValue,
        AwaitsInitialPassword = change.AwaitsInitialPassword,
        AwaitsExchange = change.AwaitsExchange
    };

    /// <summary>
    /// Selects the changes on an existing (stale, typically drift-staged) Pending Export that survive a merge
    /// with a newly evaluated set of export changes. Export evaluation always wins on a collision, because it
    /// derives from the latest Metaverse Object state.
    /// </summary>
    /// <param name="incomingChanges">The newly evaluated export changes, which take precedence.</param>
    /// <param name="existingChanges">The changes already staged on the Pending Export being merged into.</param>
    /// <param name="alreadyCurrentChanges">The changes the same evaluation skipped because the target already holds
    /// what they would set (no-net-change detection). They supersede a staged change exactly as an incoming change
    /// does, except one already sent and awaiting confirmation (but not one held until an Initial Password is
    /// delivered; see <see cref="IsKeptAgainstAlreadyCurrent"/>): the Metaverse and the target already agree, so a
    /// queued change for the same attribute (or value) is stale. See <see cref="WithdrawChangesAlreadyCurrent"/>.</param>
    /// <returns>The existing changes that are not superseded, in their original order.</returns>
    internal static List<PendingExportAttributeValueChange> SelectSurvivingDriftChanges(
        IReadOnlyCollection<PendingExportAttributeValueChange> incomingChanges,
        IEnumerable<PendingExportAttributeValueChange> existingChanges,
        IReadOnlyCollection<PendingExportAttributeValueChange>? alreadyCurrentChanges = null)
    {
        ArgumentNullException.ThrowIfNull(incomingChanges);
        ArgumentNullException.ThrowIfNull(existingChanges);

        var incomingKeys = incomingChanges.Select(GetAttributeChangeMergeKey).ToHashSet();
        var wholeAttributeReplacementIds = GetWholeAttributeReplacementAttributeIds(incomingChanges);

        var survivors = existingChanges
            .Where(existing => !incomingKeys.Contains(GetAttributeChangeMergeKey(existing)))
            .Where(existing => !wholeAttributeReplacementIds.Contains(existing.AttributeId));

        if (alreadyCurrentChanges is { Count: > 0 })
        {
            var currentKeys = alreadyCurrentChanges.Select(GetAttributeChangeMergeKey).ToHashSet();
            var wholeAttributeCurrentIds = GetWholeAttributeReplacementAttributeIds(alreadyCurrentChanges);
            var currentAssertions = alreadyCurrentChanges.Select(HeldChangeAssertion).ToHashSet();

            // One reference has two names: the Metaverse Object, which an evaluation stages, and the Connected System
            // Object, which a removal queued on that Metaverse Object's deletion carries (#908). When another Metaverse
            // Object has since taken the account over, only the account says the two are the same member (#3350).
            var currentReferences = alreadyCurrentChanges
                .Where(change => change.AlreadyHeldReferenceCsoId.HasValue)
                .Select(change => (change.AttributeId, change.AlreadyHeldReferenceCsoId!.Value))
                .ToHashSet();
            survivors = survivors.Where(existing =>
                IsKeptAgainstAlreadyCurrent(existing, currentAssertions) ||
                (!currentKeys.Contains(GetAttributeChangeMergeKey(existing)) &&
                 !wholeAttributeCurrentIds.Contains(existing.AttributeId) &&
                 !(existing.ResolvedReferenceCsoId is { } objectId && currentReferences.Contains((existing.AttributeId, objectId)))));
        }

        return survivors.ToList();
    }

    /// <summary>
    /// Whether a queued change stands even though the evaluation found its attribute (or value) already current on the
    /// target, for <see cref="SelectSurvivingDriftChanges"/>.
    /// <list type="bullet">
    /// <item>A change already sent and awaiting its confirming import stands: it is what the target has just been told
    /// to hold (and, applied optimistically, what JIM already records it as holding), so it is the confirmation of that
    /// change, not a stale instruction.</item>
    /// <item>Except one held until an Initial Password is delivered (<see cref="IsAwaitingInitialPassword"/>, #2039).
    /// The target was given an interim value instead of the one it asserts, so "already current" says nothing about
    /// whether it was confirmed; when the Metaverse now wants what the target already holds, the held change no longer
    /// reflects the Metaverse and is withdrawn like any queued change. The leaver during the hold is the case that
    /// matters: the held change asserts the enabled value, the person leaves, the rule now yields the disabled value
    /// the account was created with, and the held change, kept, would be released and enable the leaver's account.
    /// It stands only when the evaluation's already-current answer restates exactly what it asserts, the same
    /// restatement <see cref="WithoutChangesRestatingAHeldChange"/> drops from the incoming side: then it does reflect
    /// the Metaverse, and withdrawing it on a record of the target its confirming import has yet to judge could leave
    /// the account disabled with nothing to enable it.</item>
    /// <item>And, for the same reason, one awaiting Exchange (<see cref="IsAwaitingExchange"/>, #2021). The directory
    /// write carried none of it, so "already current" means the declaration has gone back to what Exchange last stamped
    /// before Exchange acted. Kept, the change would leave its queued Exchange change standing, and the delivery lane
    /// would make a recipient nobody declares any more; withdrawn, the lane finds the declared state has moved and
    /// withdraws the queued change. It stands when the evaluation restates exactly what it asserts: Exchange has acted
    /// and the import read the result back.</item>
    /// </list>
    /// </summary>
    private static bool IsKeptAgainstAlreadyCurrent(
        PendingExportAttributeValueChange existing,
        HashSet<(string MergeKey, string ValueKey, PendingExportAttributeChangeType ChangeType)> currentAssertions)
    {
        if (IsAwaitingInitialPassword(existing) || IsAwaitingExchange(existing))
            return currentAssertions.Contains(HeldChangeAssertion(existing));

        return existing.Status == PendingExportAttributeChangeStatus.ExportedPendingConfirmation;
    }

    /// <summary>
    /// The newly evaluated changes, less any that restates exactly what a held change on the existing Pending Export
    /// already asserts (#2039): a change written with an interim value until an Initial Password is delivered
    /// (<see cref="IsAwaitingInitialPassword"/>), or a connector-defined change awaiting Exchange
    /// (<see cref="IsAwaitingExchange"/>, #2021). "Exactly" means the same merge key, value and change type. Such a
    /// change is no change at all, but merged in it would supersede the held one and go out as a Pending write of the
    /// very value the target refuses until the password arrives, or re-stage on the Exchange queue the state it already
    /// holds. Expression mappings are re-evaluated on any Metaverse
    /// Object change, so this restatement is the ordinary case for every change to the person between the account's
    /// creation and its password's delivery. An incoming change with a different value is a genuine change and still
    /// supersedes the held one.
    /// <para>
    /// A change an eventually consistent Connected System has not caught up with is held the same way (#3210), for as
    /// long as it is inside the window the system's Connector declares (<see cref="IsInsideExportSettlingWindow"/>). The
    /// import that held it wrote the value from before the export back onto the object, so until the system shows the
    /// change every evaluation finds it outstanding; merged in, the restatement would send again, inside the window, the
    /// very write the hold exists to spare the system. Two things differ for such a change, because any attribute can
    /// carry one. It is compared by attribute, value and change type alone, since a Drift Correction names its attribute
    /// by id only and so cannot say whether the attribute is multi-valued. And a reference it carries was resolved when
    /// it was exported, so it names the referenced object, where an evaluation names the Metaverse Object: the caller
    /// says which Metaverse Object each of those objects is joined to
    /// (<paramref name="referencedMetaverseObjectIds"/>, for the objects <see cref="GetReferencedObjectsHeldForSettling"/>
    /// lists), and the two are then the same reference.
    /// </para>
    /// </summary>
    /// <typeparam name="TChanges">The collection the changes are held in; a filtered result is a new one of the same type.</typeparam>
    /// <param name="incomingChanges">The newly evaluated export changes.</param>
    /// <param name="existingChanges">The changes on the Pending Export they are about to be merged into.</param>
    /// <param name="exportSettlingCutoff">The instant settling is judged from for the Pending Export's Connected System
    /// (<see cref="GetExportSettlingCutoff"/>), or null when its Connector declares no window: an awaited change last
    /// exported after it is held.</param>
    /// <param name="referencedMetaverseObjectIds">For each object a reference held for settling names, the Metaverse
    /// Object it is joined to. Null, or without an entry, when unknown: that reference is then compared as it is written,
    /// which a restatement naming the Metaverse Object does not match.</param>
    /// <returns><paramref name="incomingChanges"/> itself when nothing is held (the ordinary case, allocation-free),
    /// otherwise a new list without the restatements, in their original order.</returns>
    internal static TChanges WithoutChangesRestatingAHeldChange<TChanges>(
        TChanges incomingChanges,
        IEnumerable<PendingExportAttributeValueChange> existingChanges,
        DateTime? exportSettlingCutoff = null,
        IReadOnlyDictionary<Guid, Guid>? referencedMetaverseObjectIds = null)
        where TChanges : ICollection<PendingExportAttributeValueChange>, new()
    {
        ArgumentNullException.ThrowIfNull(incomingChanges);
        ArgumentNullException.ThrowIfNull(existingChanges);

        HashSet<(string MergeKey, string ValueKey, PendingExportAttributeChangeType ChangeType)>? heldAssertions = null;
        HashSet<(string ValueKey, PendingExportAttributeChangeType ChangeType)>? settlingAssertions = null;
        foreach (var existing in existingChanges)
        {
            if (IsAwaitingInitialPassword(existing) || IsAwaitingExchange(existing))
                (heldAssertions ??= []).Add(HeldChangeAssertion(existing));

            if (!IsInsideExportSettlingWindow(existing, exportSettlingCutoff))
                continue;

            (settlingAssertions ??= []).Add((GetAttributeChangeKey(existing), existing.ChangeType));
            if (existing.ResolvedReferenceCsoId is { } referencedObjectId &&
                referencedMetaverseObjectIds != null &&
                referencedMetaverseObjectIds.TryGetValue(referencedObjectId, out var metaverseObjectId))
            {
                // As an evaluation states the same reference: by the Metaverse Object, before export resolution.
                settlingAssertions.Add(($"{existing.AttributeId}:{metaverseObjectId}", existing.ChangeType));
            }
        }

        if (heldAssertions == null && settlingAssertions == null)
            return incomingChanges;

        var kept = new TChanges();
        foreach (var change in incomingChanges)
        {
            var restatesAHeldChange =
                (heldAssertions != null && heldAssertions.Contains(HeldChangeAssertion(change))) ||
                (settlingAssertions != null && settlingAssertions.Contains((GetAttributeChangeKey(change), change.ChangeType)));
            if (!restatesAHeldChange)
                kept.Add(change);
        }

        return kept;
    }

    /// <summary>
    /// The objects named by the references a Pending Export holds for settling (#3210): each resolved reference change
    /// last exported inside the window its Connected System's Connector declares, by the object it names. The caller
    /// learns which Metaverse Object each is joined to and hands the answer to
    /// <see cref="WithoutChangesRestatingAHeldChange"/>, which can then recognise an evaluation's restatement of the
    /// reference. Empty when the Connector declares no window, and for a Pending Export holding no such reference, which
    /// is the ordinary case and costs the caller nothing.
    /// </summary>
    /// <param name="existingChanges">The changes on the Pending Export.</param>
    /// <param name="exportSettlingCutoff">The instant settling is judged from, or null when no window is declared.</param>
    /// <param name="incomingChanges">The newly evaluated changes, where the caller has them: only a held reference on an
    /// attribute for which one of them names a Metaverse Object can be restated, so only those are listed. Null lists
    /// every held reference.</param>
    public static HashSet<Guid> GetReferencedObjectsHeldForSettling(
        IEnumerable<PendingExportAttributeValueChange> existingChanges, DateTime? exportSettlingCutoff,
        IEnumerable<PendingExportAttributeValueChange>? incomingChanges = null)
    {
        ArgumentNullException.ThrowIfNull(existingChanges);

        var referencedObjectIds = new HashSet<Guid>();
        if (exportSettlingCutoff == null)
            return referencedObjectIds;

        HashSet<int>? restatableAttributeIds = null;
        if (incomingChanges != null)
        {
            restatableAttributeIds = incomingChanges
                .Where(change => NamedMetaverseObjectId(change) != null)
                .Select(change => change.AttributeId)
                .ToHashSet();
            if (restatableAttributeIds.Count == 0)
                return referencedObjectIds;
        }

        foreach (var change in existingChanges)
        {
            if (change.ResolvedReferenceCsoId is { } referencedObjectId &&
                (restatableAttributeIds == null || restatableAttributeIds.Contains(change.AttributeId)) &&
                IsInsideExportSettlingWindow(change, exportSettlingCutoff))
            {
                referencedObjectIds.Add(referencedObjectId);
            }
        }

        return referencedObjectIds;
    }

    /// <summary>
    /// What a change asserts, for <see cref="WithoutChangesRestatingAHeldChange"/>: its merge key (the attribute, plus
    /// the value for a multi-valued attribute), its value, and whether it adds, removes or replaces.
    /// </summary>
    private static (string MergeKey, string ValueKey, PendingExportAttributeChangeType ChangeType) HeldChangeAssertion(
        PendingExportAttributeValueChange change) =>
        (GetAttributeChangeMergeKey(change), GetAttributeChangeKey(change), change.ChangeType);

    /// <summary>
    /// The newly evaluated changes that say something the Pending Export they are merged into does not already say
    /// (#3213). A change with the same merge key, value and effect as one already queued restates it: an expression
    /// mapping is evaluated again on any change to the Metaverse Object, and a rule that starts covering an account sends
    /// every attribute it writes, so a merge routinely replaces a queued change with an identical one. That is no change to
    /// what will be exported, and is left out of what the run reports as newly queued.
    /// </summary>
    /// <param name="incomingChanges">The changes a merge added to the Pending Export.</param>
    /// <param name="queuedChanges">The changes the Pending Export held before the merge.</param>
    internal static List<PendingExportAttributeValueChange> ChangesNotAlreadyQueued(
        IEnumerable<PendingExportAttributeValueChange> incomingChanges,
        IEnumerable<PendingExportAttributeValueChange> queuedChanges)
    {
        ArgumentNullException.ThrowIfNull(incomingChanges);
        ArgumentNullException.ThrowIfNull(queuedChanges);

        var queued = queuedChanges.Select(QueuedChangeAssertion).ToHashSet();
        return [.. incomingChanges.Where(change => !queued.Contains(QueuedChangeAssertion(change)))];
    }

    /// <summary>
    /// What a change will do to the target, for <see cref="ChangesNotAlreadyQueued"/>: its merge key, its value, and its
    /// effect. A single-valued attribute holds one value, so adding a value and replacing with it are the same effect; for
    /// a multi-valued attribute they are not (a replace drops the other values), and the change type stands.
    /// </summary>
    private static (string MergeKey, string ValueKey, PendingExportAttributeChangeType Effect) QueuedChangeAssertion(
        PendingExportAttributeValueChange change)
    {
        var effect = change.ChangeType == PendingExportAttributeChangeType.Add &&
            change.Attribute?.AttributePlurality != AttributePlurality.MultiValued
                ? PendingExportAttributeChangeType.Update
                : change.ChangeType;
        return (GetAttributeChangeMergeKey(change), GetAttributeChangeKey(change), effect);
    }

    /// <summary>
    /// The attribute ids among a set of changes whose change type sets the attribute's ENTIRE value set
    /// rather than one value within it (#1199). Update and RemoveAll both export as a replace, so every other
    /// staged change for the same attribute is superseded, whatever its value or change type.
    /// </summary>
    /// <remarks>
    /// The merge key alone is not enough to catch this. It keys multi-valued attributes by value, which is
    /// right for genuine per-value adds and removals, but a single-valued Metaverse attribute flowing to a
    /// multi-valued Connected System attribute is staged as an Update (#2182), which replaces the whole set
    /// while its key still carries a value. A stale per-value Remove for the same attribute would then survive
    /// the merge, and the connector would emit the replace followed by a delete of a value the replace has
    /// already removed; LDAP rejects that modify atomically, so the export would never apply.
    /// </remarks>
    internal static HashSet<int> GetWholeAttributeReplacementAttributeIds(IEnumerable<PendingExportAttributeValueChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        return changes
            .Where(c => c.ChangeType is PendingExportAttributeChangeType.Update or PendingExportAttributeChangeType.RemoveAll)
            .Select(c => c.AttributeId)
            .ToHashSet();
    }
}
