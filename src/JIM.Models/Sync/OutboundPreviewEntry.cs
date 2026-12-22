// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Staging;
using JIM.Models.Transactional;

namespace JIM.Models.Sync;

/// <summary>
/// One outbound decision record from a synchronisation preview (#288 plan Phase 2): what one export
/// Synchronisation Rule would do for one Metaverse Object, decided by the pure engine and persisted nowhere.
/// A Staging entry carries the engine's staging verdict and the attribute changes a real evaluation would
/// stage; a Deprovisioning entry carries the out-of-scope verdict for a joined target object.
/// </summary>
/// <remarks>
/// The attribute changes are unpersisted <see cref="PendingExportAttributeValueChange"/> instances, true to
/// the decision records the real pipeline stages; the serialisable outcome tree the PRD's preview surface
/// needs is composed from these in the plan's Phase 3, not here.
/// </remarks>
public class OutboundPreviewEntry
{
    /// <summary>
    /// Whether this entry records a staging or a deprovisioning decision.
    /// </summary>
    public OutboundPreviewEntryKind Kind { get; init; }

    /// <summary>
    /// The Metaverse Object the decision is about.
    /// </summary>
    public Guid MetaverseObjectId { get; init; }

    /// <summary>
    /// The export Synchronisation Rule that produced the decision.
    /// </summary>
    public int SyncRuleId { get; init; }

    /// <summary>
    /// The rule's name, carried so a preview reads without a rule lookup.
    /// </summary>
    public string SyncRuleName { get; init; } = string.Empty;

    /// <summary>
    /// The rule's target Connected System.
    /// </summary>
    public int ConnectedSystemId { get; init; }

    /// <summary>
    /// The engine's staging verdict, for a Staging entry.
    /// </summary>
    public OutboundStagingOutcome? StagingOutcome { get; init; }

    /// <summary>
    /// The change type the preview concludes would be staged: Create for provisioning (or Update when
    /// read-only export matching found an existing object to join), Update for an existing presence; null
    /// when nothing would be staged.
    /// </summary>
    public PendingExportChangeType? EffectiveChangeType { get; init; }

    /// <summary>
    /// The Metaverse Object's existing CSO in the rule's target system, when one exists.
    /// </summary>
    public Guid? ExistingTargetCsoId { get; init; }

    /// <summary>
    /// The CSO read-only export matching found for a provisioning verdict, when one matched. A real run
    /// would claim it and stage an Update instead of provisioning; the preview never claims.
    /// </summary>
    public Guid? WouldJoinCsoId { get; init; }

    /// <summary>
    /// Why a provisioning verdict would neither join nor provision (#2052): export matching found more than one
    /// existing object, or a rule could not be worked out. Nothing would be staged; null otherwise.
    /// </summary>
    public ProvisioningMatchError? ProvisioningMatchError { get; init; }

    /// <summary>
    /// The attribute changes a real evaluation would stage, unpersisted.
    /// </summary>
    public List<PendingExportAttributeValueChange> AttributeChanges { get; init; } = [];

    /// <summary>Whether the Update would also re-enable an account JIM disabled when its person left (#3356).</summary>
    public bool ReEnablesAccount { get; init; }

    /// <summary>
    /// How many attribute changes were skipped because the target already holds the value (no net change).
    /// </summary>
    public int NoNetChangeSkippedCount { get; init; }

    /// <summary>
    /// The changes counted by <see cref="NoNetChangeSkippedCount"/>, unpersisted (#1443).
    /// </summary>
    /// <remarks>
    /// The value a change was skipped for is the target's CURRENT state for that attribute, which is what lets a
    /// configuration change preview state an old-to-new pair. A preview diffs what two configurations would stage,
    /// and a value the target already holds is staged by neither, so reading <see cref="AttributeChanges"/> alone
    /// would report "would now write X" with nothing to compare X against.
    /// </remarks>
    public List<PendingExportAttributeValueChange> NoNetChangeSkippedChanges { get; init; } = [];

    /// <summary>
    /// The evaluated changes that merely restate a change the target object's queued Pending Export holds until an
    /// Initial Password is delivered (#2039), unpersisted. A real evaluation drops these rather than stages them, so they
    /// are in neither <see cref="AttributeChanges"/> nor <see cref="NoNetChangeSkippedChanges"/>, and play no part in what
    /// the preview proposes or withdraws.
    /// </summary>
    /// <remarks>
    /// The value a restatement asserts is still what this configuration wants the target to hold, even though the
    /// target holds only an interim value until the password arrives. A configuration change preview needs it for the
    /// same reason it needs <see cref="NoNetChangeSkippedChanges"/>: without it, a proposal changing the held attribute's
    /// value would have nothing on the stored configuration's side to compare against.
    /// </remarks>
    public List<PendingExportAttributeValueChange> HeldChangeRestatements { get; init; } = [];

    /// <summary>
    /// The changes queued on the target object's Pending Export that a real evaluation would withdraw, because the
    /// target already holds the values the Metaverse now wants (#2001), unpersisted and read-only: the preview withdraws
    /// nothing. A queued change replaced by one in <see cref="AttributeChanges"/> is not listed. Empty when nothing is
    /// queued and for a provisioning. A recall withdraws under the same rules as a synchronisation, and its executors
    /// record the withdrawal as a synchronisation does (#2011), so it is listed for a recall too.
    /// </summary>
    public List<PendingExportAttributeValueChange> WithdrawnChanges { get; init; } = [];

    /// <summary>
    /// The target object's current values for every attribute <see cref="AttributeChanges"/> writes or
    /// <see cref="WithdrawnChanges"/> withdraws, read from the same cache the no-net-change check reads (#1530, #2001),
    /// so a preview can state an update as an old-to-new pair, and a withdrawal as what was queued against what the
    /// target keeps. Empty for a provisioning, whose object does not exist yet.
    /// </summary>
    public List<ConnectedSystemObjectAttributeValue> CurrentTargetValues { get; init; } = [];

    /// <summary>
    /// The out-of-scope deprovisioning verdict, for a Deprovisioning entry.
    /// </summary>
    public OutOfScopeDeprovisioningDecision? DeprovisioningDecision { get; init; }

    /// <summary>
    /// The kept join, for a JoinKept entry: what the run records as an Export Join Kept outcome (#3170).
    /// </summary>
    public ExportJoinKept? JoinKept { get; init; }

    /// <summary>
    /// Why the rule has a say over the account it would deprovision, for a Deprovisioning entry: Manages when the rule made
    /// the join, Covers when JIM recorded the rule as covering the account (#3170). Null otherwise.
    /// </summary>
    public ExportRuleRelationship? RuleRelationship { get; init; }

    /// <summary>
    /// When <see cref="RuleRelationship"/> began (UTC): the account's join date for Manages, when the rule was first recorded
    /// as covering the account for Covers. Null when unknown. Carried apart from anything the fidelity comparison reads.
    /// </summary>
    public DateTime? RuleRelationshipSince { get; init; }
}
