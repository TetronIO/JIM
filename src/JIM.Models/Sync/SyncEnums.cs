// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Sync;

/// <summary>
/// Describes the fate of a Metaverse Object after its deletion rule was evaluated
/// during CSO disconnection. Used to build the appropriate causality tree outcome.
/// </summary>
public enum MvoDeletionFate
{
    /// <summary>MVO was not marked for deletion (Manual rule, remaining connectors, non-authoritative source, etc.).</summary>
    NotDeleted,
    /// <summary>MVO was queued for immediate synchronous deletion (0 grace period).</summary>
    DeletedImmediately,
    /// <summary>MVO was marked for deferred deletion by housekeeping (grace period configured).</summary>
    DeletionScheduled
}

/// <summary>
/// Why an MVO-deletion export decision came out the way it did (#288 outbound extraction; the #655 semantics).
/// The disconnect itself is unconditional and is not part of this verdict: every joined CSO is disconnected when
/// its Metaverse Object is deleted, and this reason explains only whether a Delete export was staged besides.
/// </summary>
public enum MvoDeletionExportReason
{
    /// <summary>The Metaverse Object carries no Type, so no export Synchronisation Rule can be matched. The remedy is the object, not the rules.</summary>
    NoMetaverseObjectType,
    /// <summary>No enabled export Synchronisation Rule matches the CSO's (Connected System, Connected System Object Type) pair; or the
    /// export rule that manages the CSO is disabled, so no rule decides (#2826).</summary>
    NoMatchingExportRule,
    /// <summary>Rules match, and every one that decides says Disconnect rather than Delete: the managing rule alone, for a CSO an
    /// export rule manages (#2826), otherwise every matching rule.</summary>
    MatchingRulesDeclineDeletion,
    /// <summary>A matching rule with OutboundDeprovisionAction.Delete won; Delete beats Disable and Disconnect when rules conflict (#655).</summary>
    DeleteRuleWon,
    /// <summary>A matching rule with OutboundDeprovisionAction.Disable won, no matching rule saying Delete; Disable beats Disconnect (#2085).</summary>
    DisableRuleWon,
    /// <summary>No export rule manages the CSO and none of the matching export rules has covered it, so no rule has a say over
    /// it: the Metaverse Object's deletion only disconnects the account, whatever the rules' Deprovisioning Actions say.</summary>
    NoCoveringExportRule
}

/// <summary>
/// What an export Synchronisation Rule leaving a Metaverse Object's scope does to the account it finds in the rule's
/// Connected System (#2822, #2826). The rule that manages the account, by having provisioned it or matched it on export,
/// decides whether it exists; an account no export rule manages is kept by any export rule still covering it.
/// </summary>
public enum ExportScopeExitOutcome
{
    /// <summary>Nothing keeps the account: the departing rule's Deprovisioning Action applies.</summary>
    Deprovision,
    /// <summary>Another export rule on the same Connected System and Object Type still covers the account and keeps it. For
    /// an account an export rule manages, only a rule that provisions can, by taking the account over.</summary>
    KeptByCoveringRule,
    /// <summary>Another export rule manages the account. A rule that only adds attributes to it never deprovisions it; the
    /// managing rule's own scope decides.</summary>
    ManagedByAnotherRule,
    /// <summary>No export rule manages the account and the departing rule never covered it, so the rule has no say over it:
    /// nothing is deprovisioned, whatever its Deprovisioning Action says, and whether or not a sibling rule covers the account.</summary>
    NeverCovered
}

/// <summary>
/// What becomes of an account whose managing export Synchronisation Rule has left a Metaverse Object's scope while another
/// rule that provisions still covers the object (#2822, #3197).
/// </summary>
public enum ExportRuleHandOverVerdict
{
    /// <summary>The covering rule takes the account over: its join is re-pointed to that rule and the account stays.</summary>
    HandOver,
    /// <summary>The account was never created and its Create was never sent, so there is nothing to hand over: the unsent
    /// Create and the placeholder Connected System Object are cancelled, and the covering rule provisions the account afresh
    /// with its own values and identifier.</summary>
    ProvisionAfresh
}

/// <summary>
/// Whether an export Synchronisation Rule's deprovisioning may break a join an import rule made (#3170). The join is the
/// import rule's: while an import rule still has the account in scope, an export rule leaving scope cannot end it.
/// </summary>
public enum ExportJoinBreakOutcome
{
    /// <summary>No import rule holds the account (or an export rule made the join): the join is broken.</summary>
    BreakJoin,
    /// <summary>An enabled import rule for the account's Connected System and Object Type still has it in scope: the join is kept.</summary>
    KeptByImportRule,
    /// <summary>No import rule is known to hold the account, but the scope of at least one could not be decided: the join is
    /// kept and the decision retried, since a broken join cannot be undone on a guess.</summary>
    KeptScopeUndecided
}

/// <summary>
/// What an export Synchronisation Rule's OutboundDeprovisionAction means for a CSO that has fallen out of the
/// rule's scope (#288 outbound extraction). Unlike an MVO deletion, where disconnection is unconditional, here
/// the action decides everything: an unrecognised action does nothing at all rather than guessing.
/// </summary>
public enum OutOfScopeDeprovisioningAction
{
    /// <summary>Break the join between the CSO and the MVO; the object stays in the Connected System.</summary>
    Disconnect,
    /// <summary>Stage a Delete or Disable export for the CSO, per the rule's action (<see cref="OutOfScopeDeprovisioningDecision.ExportChangeType"/>).</summary>
    StageDeprovisioningExport,
    /// <summary>The rule carries an OutboundDeprovisionAction this engine does not recognise; do nothing, visibly.</summary>
    UnknownAction,
    /// <summary>The rule says Disconnect, but a Delete or Disable queued for the CSO under an earlier action has already
    /// been sent (or is being sent): its own completion finishes the deprovisioning, so nothing is done here (#1970).</summary>
    DeprovisioningAlreadySent
}

/// <summary>
/// What kind of export, if any, a Metaverse Object change stages against one export Synchronisation Rule's
/// target (#288 outbound extraction; the verdict behind the <c>CreateOrUpdatePendingExport*</c> entry points).
/// </summary>
public enum OutboundStagingOutcome
{
    /// <summary>The Metaverse Object's one CSO in this Connected System is of a different Connected System
    /// Object Type than the rule targets (#1331); the conflict is reported and nothing is staged.</summary>
    ObjectTypeConflict,
    /// <summary>Reference recall found no exportable presence in the target (#1003); nothing is staged and
    /// nothing is provisioned.</summary>
    RecallSkippedNoTargetPresence,
    /// <summary>The target holds no presence for the object (or only a pending provisioning) and the rule
    /// does not provision; nothing is staged.</summary>
    ProvisioningDeclined,
    /// <summary>The rule wants a presence created: a Create export. The orchestrator interposes export
    /// matching first, and a matched CSO turns this into an update instead.</summary>
    ProvisionNewCso,
    /// <summary>A pending provisioning CSO already exists and the changes are relevant to this rule; its
    /// Create export is restaged from the latest Metaverse Object state.</summary>
    ReusePendingProvisioningCso,
    /// <summary>A pending provisioning CSO exists but none of the changed attributes map to this rule;
    /// restaging would misattribute the existing Create export in the causality tree, so nothing is staged.</summary>
    PendingProvisioningChangesIrrelevant,
    /// <summary>The object exists in the target: an Update export carrying only the changed attributes.</summary>
    UpdateExistingCso,
    /// <summary>A pending provisioning CSO's Create has already been sent (exported, auto-confirmed away,
    /// or attempted) and is awaiting confirmation by import: an Update, carrying only the changed
    /// attributes, that the orchestrator must never send before the Create is confirmed. Never a second
    /// Create - most connectors reject a Create for an object that already exists.</summary>
    UpdateExportedProvisioningCso
}

/// <summary>
/// How reference recall changes combined with a Pending Export already attached to the target CSO (#288
/// outbound extraction; the #908/#1003 semantics).
/// </summary>
public enum RecallPendingExportMergeOutcome
{
    /// <summary>Stage the recall changes (merged with any existing Update export's surviving changes).</summary>
    Proceed,
    /// <summary>An existing Delete export wins: the object is being deprovisioned, so a membership removal is
    /// moot, and replacing the Delete would leave the object alive in the target forever (#1003).</summary>
    SkippedDeleteSupersedes,
    /// <summary>An existing Create export is protected: recall never provisions, and replacing a provisioning
    /// export with a recall Update would silently lose it. Defensive; the pending-provisioning filter makes
    /// this unreachable in practice.</summary>
    SkippedCreateProtected
}

/// <summary>
/// What kind of outbound decision an <c>OutboundPreviewEntry</c> records (#288 plan Phase 2).
/// </summary>
public enum OutboundPreviewEntryKind
{
    /// <summary>An in-scope staging decision: what export, if any, would be staged against the rule's target.</summary>
    Staging,
    /// <summary>An out-of-scope deprovisioning decision for a joined target object.</summary>
    Deprovisioning,
    /// <summary>
    /// The target object's provisioning was never exported (still PendingProvisioning, unsent Create), so the
    /// real run would cancel it outright rather than deprovisioning it: nothing would be staged and nothing
    /// exists in the target system to remove.
    /// </summary>
    ProvisioningCancelled,
    /// <summary>
    /// An export rule set to Disconnect left the object's scope, but the account's join was made by an import rule that is
    /// enabled and still has the account in scope (or whose scope could not be decided), so the run keeps the join and stages
    /// nothing (#3170). Carries the same <c>ExportJoinKept</c> record the run's outcome is described from.
    /// </summary>
    JoinKept
}

/// <summary>
/// Why a preview says an export rule leaving a Metaverse Object's scope does nothing to a joined account (#3170). Neither is
/// an outcome the run records: for a scoped write-back rule it is the normal state of most objects.
/// </summary>
public enum ExportRuleScopeExitNoteKind
{
    /// <summary>The rule has never covered the account and does not manage it, so its Deprovisioning Action does not apply.</summary>
    NeverCovered,
    /// <summary>JIM has not finished recording which accounts the rule covers, so the run records that first and the preview
    /// may leave out a deprovisioning.</summary>
    CoverageNotRecorded
}

/// <summary>
/// Where a held sequence number was found (#2031), which decides whether it counts against the object asking: the
/// uniqueness gates let an object have a value that only it holds (its own value, its own assignment, its own
/// account), and a skip over a run of held numbers must stop at such a number rather than jump past it.
/// </summary>
public enum SequenceNumberHolderKind
{
    /// <summary>The target attribute's own value: a Metaverse Object's in import mode, a Connected System Object's in
    /// export mode.</summary>
    AttributeValue,
    /// <summary>Import mode: a participating target's Connected System Object holds it.</summary>
    ConnectorSpace,
    /// <summary>A live generated value assignment holds it.</summary>
    Assignment,
    /// <summary>The retired values register holds it; it is taken for every object, its former holder included.</summary>
    Retired
}
