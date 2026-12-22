// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Activities;

/// <summary>
/// High-level outcome stat types used for filtering activities by their outcome columns.
/// Maps to the granular summary stat fields on Activity (TotalAdded, TotalUpdated, etc.).
/// </summary>
public enum ActivityOutcomeType
{
    Added,
    Updated,
    Deleted,
    Projected,
    Joined,
    AttributeFlows,
    Disconnected,
    DriftCorrections,
    Provisioned,
    Exported,
    Deprovisioned,
    Created,
    PendingExports,
    Errors
}

/// <summary>
/// The type of outcome recorded in an RPEI sync outcome node.
/// Covers all three Run Profile types: import, sync, and export.
/// </summary>
public enum ActivityRunProfileExecutionItemSyncOutcomeType
{
    // Import outcomes
    CsoAdded,
    CsoUpdated,
    CsoDeleted,
    DeletionDetected,

    // Import outcomes — confirming import (export confirmation)
    ExportConfirmed,
    ExportFailed,

    // Sync outcomes — inbound
    Projected,
    Joined,
    AttributeFlow,
    Disconnected,
    DisconnectedOutOfScope,
    MvoDeleted,
    DriftCorrection,

    // Sync outcomes — outbound (Pending Export creation during sync)
    Provisioned,
    PendingExportCreated,

    // Export execution outcomes
    Exported,
    Deprovisioned,

    // Added after initial release — appended to preserve existing database ordinals
    MvoDeletionScheduled,

    /// <summary>
    /// Attribute priority (#91): a connected, in-scope contributor with "Null is a value" set positively asserted
    /// "no value" for an attribute, persisting an asserted-null marker that clears the attribute downstream. Emitted
    /// during inbound attribute flow so an admin can see a blank was deliberately asserted, not merely uncontributed.
    /// </summary>
    AssertedNull,

    /// <summary>
    /// Attribute priority (#91): an attribute value was cleared because no contributor supplied a replacement; the
    /// last contributing rule stopped providing a value (withdrew it, or its Connected System Object was obsoleted
    /// with no surviving contributor to re-elect) and nothing asserted the blank. Emitted during inbound attribute
    /// flow and attribute recall; an attribute that was already blank reports nothing.
    /// </summary>
    NoContributor,

    // Configuration change preview (#827). A preview describes what a proposed configuration *would* do, and its
    // per-object deltas need a vocabulary for transitions that no synchronisation run ever performs. They live here
    // rather than in a parallel enum so that a preview delta and the sync outcome it anticipates are the same value,
    // and a reader of either does not have to learn two vocabularies. Nothing writes these during a run.

    /// <summary>
    /// Preview only: the object is out of scope today and the proposed configuration would bring it into scope.
    /// </summary>
    WouldFallInScope,

    /// <summary>
    /// Preview only: the object is in scope today and the proposed configuration would take it out of scope. What
    /// then happens to it is governed by the rule's Inbound Out-of-Scope Action.
    /// </summary>
    WouldFallOutOfScope,

    /// <summary>
    /// Preview only: the Metaverse Object does not satisfy its type's deletion rule today, and would under the
    /// proposed configuration. Deletion eligibility takes effect on save, so this is the transition a Metaverse
    /// Object Type deletion-settings preview exists to surface.
    /// </summary>
    WouldBecomeDeletionEligible,

    /// <summary>
    /// Preview only: the inverse. The Metaverse Object is eligible for deletion today and would cease to be, which
    /// is what a proposal that relaxes a deletion rule needs to state as plainly as one that tightens it.
    /// </summary>
    WouldCeaseToBeDeletionEligible,

    /// <summary>
    /// Preview only: the Metaverse Object is on its way to deletion both before and after the proposal, but the
    /// date it would be deleted on moves. Separate from the two above because it is a different question: those
    /// answer "would this delete objects that are safe today", this answers "would this bring forward, push back,
    /// or cancel a deletion already scheduled". A grace period edited from 30 days to 7 deletes nobody today and
    /// changes the fate of everyone already waiting.
    /// </summary>
    WouldChangeDeletionEligibleDate,

    /// <summary>
    /// A Pending Export whose change type is Delete was staged during synchronisation: the object is queued to be
    /// removed from the target Connected System on its next export run. The delete-flavoured sibling of
    /// <see cref="PendingExportCreated"/>, which covers every other change type.
    ///
    /// The distinction exists because a delete Pending Export carries the Connected System Object's secondary
    /// external ID (the DN, for LDAP) as an attribute value change, so the connector can still resolve the target
    /// after the object is disconnected from its Metaverse Object and possibly housekept away. Reported as a plain
    /// Pending Export, that payload read as "one attribute set" and a deprovisioning cascade was indistinguishable
    /// from an attribute update.
    ///
    /// Counts towards an Activity's Pending Export totals exactly as <see cref="PendingExportCreated"/> does; it
    /// is one, and only its intent differs.
    /// </summary>
    DeprovisionQueued,

    /// <summary>
    /// Preview only: the Connected System Object would leave import scope and is joined to a Metaverse Object, so
    /// the obsoletion that follows disconnects the two and recalls whatever the object contributed.
    ///
    /// Separate from <see cref="WouldFallOutOfScope"/>, which covers the unjoined objects leaving scope, because
    /// the two have entirely different consequences and an administrator consents to them differently. An unjoined
    /// object leaving scope loses JIM nothing; a joined one takes its contributed attribute values out of the
    /// Metaverse with it and may leave its Metaverse Object with no connectors at all.
    /// </summary>
    WouldDisconnectFromMetaverseObject,

    /// <summary>
    /// Preview only (#1115): the next synchronisation would stage a Pending Export of type Delete for this object,
    /// removing it from its target Connected System. The preview sibling of <see cref="DeprovisionQueued"/>, used
    /// where a proposed Outbound Deprovision Action of Delete would turn an out-of-scope disconnection into a
    /// deletion in the target system; the destructive count an administrator consents to.
    /// </summary>
    WouldStageDeleteExport,

    /// <summary>
    /// Preview only (#1115): a joined object that the current configuration would disconnect on its next
    /// synchronisation would instead keep its Metaverse Object join under the proposal ("once managed, always
    /// managed"). The relaxing direction of the Inbound Out-of-Scope Action toggle; nothing is destroyed, and the
    /// preview states it so the administrator knows the disconnections they may have been expecting stop.
    /// </summary>
    WouldRemainJoined,

    /// <summary>
    /// Preview only (#1115): the object is joined and in scope today, so nothing happens to it on save, but the
    /// fate a future scope exit would hand it changes with the proposed Outbound Deprovision Action (disconnect
    /// versus delete in the target system). The exposure tier of the destructive-toggle preview: it counts every
    /// object the changed action now stands over, which is the number that makes "3,400 objects in this system
    /// move from Disconnect to Delete" readable at a glance. The direction of the change is carried in the
    /// delta's old and new values.
    /// </summary>
    WouldChangeDeprovisionAction,

    /// <summary>
    /// Preview only (#1437): the proposed Attribute Flow would not evaluate for this object, so the attribute it
    /// targets is not written at all. The Expression threw, a required input has no value under a Missing Input
    /// Behaviour that fails, or a multi-valued source flows to a single-valued target.
    ///
    /// Its own transition rather than an absent delta, because an Expression that fails on one object in a thousand
    /// is exactly what an Attribute Flow preview exists to find: reported as no change, the failing objects would
    /// be indistinguishable from the ones the edit does not touch. Only failures the proposal introduces are
    /// counted; one the stored configuration already has is not this change's doing.
    /// </summary>
    WouldFailAttributeFlow,

    /// <summary>
    /// Preview only (#1457): the Connected System Object joins to one Metaverse Object under the stored Object
    /// Matching Rules and would join to a different one under the proposal. The most dangerous transition a
    /// matching change can produce, because nothing about it fails: the account simply becomes part of the wrong
    /// identity, and every attribute it contributes goes with it. The old and new values name the two Metaverse
    /// Objects.
    /// </summary>
    WouldJoinDifferentMetaverseObject,

    /// <summary>
    /// Preview only (#1457): the Connected System Object matches nothing today, so its next synchronisation would
    /// project a new Metaverse Object for it, and under the proposal it would join an existing one instead. The
    /// benign direction of a matching change, and the one an administrator widening a rule is usually aiming for.
    /// </summary>
    WouldJoinInsteadOfProject,

    /// <summary>
    /// Preview only (#1457): the inverse, and a duplicate-identity risk. The Connected System Object matches a
    /// Metaverse Object today and would match nothing under the proposal, so its next synchronisation would project
    /// a second Metaverse Object beside the one it should have joined.
    /// </summary>
    WouldProjectInsteadOfJoin,

    /// <summary>
    /// Preview only (#1457): the proposed Object Matching Rules match more than one Metaverse Object for this
    /// object, so its next synchronisation fails it with an ambiguous match rather than joining it to anything. Its
    /// own transition rather than a validation finding, because ambiguity is a property of the data and not of the
    /// rule: a rule that is unique across every object but two is invisible until those two are counted.
    /// </summary>
    WouldMatchAmbiguously,

    /// <summary>
    /// Preview only (#1462): the object would have had a new Metaverse Object projected for it on the next
    /// synchronisation, and under the proposal it would not. It stays in the connector space unmanaged, which is
    /// what turning Project To Metaverse off, or disabling the rule that does the projecting, actually means.
    ///
    /// Its own transition rather than an absent delta because the objects concerned are the ones an administrator
    /// was expecting identities for; reported as no change they would be indistinguishable from the objects the
    /// edit does not touch.
    /// </summary>
    WouldStopProjecting,

    /// <summary>
    /// Preview only (#1462): the target-system inverse. The Metaverse Object would have had an object provisioned
    /// for it in the target Connected System and under the proposal would not, so the account an administrator was
    /// expecting is never created. Nothing existing is destroyed, which is exactly why it goes unnoticed.
    /// </summary>
    WouldStopProvisioning,

    /// <summary>
    /// Preview only (#1462): the object's divergence from what JIM holds would no longer be corrected, because the
    /// export rule that stands over it would stop enforcing state. The count of objects free to drift from the
    /// moment the change is saved.
    /// </summary>
    WouldStopCorrectingDrift,

    /// <summary>
    /// Preview only (#1475): the attribute the delta names would stop being imported, and nothing else would happen
    /// to the object. The Connector stops fetching that attribute and the values already held for it stay exactly as
    /// they are: still on the object, still flowing, no longer refreshed.
    ///
    /// Its own transition rather than a disconnection or an obsoletion, because it is neither. A value that keeps
    /// flowing while nothing refreshes it is the failure this preview exists to make visible, and borrowing either of
    /// those words would describe a cascade that does not happen.
    ///
    /// Deselecting a whole Object Type is not this transition: that takes the type out of management, so its objects
    /// are obsoleted by the next Full Import and reported as <see cref="WouldDisconnectFromMetaverseObject"/> or
    /// <see cref="WouldFallOutOfScope"/> (#1474). Previews recorded before that change carry this transition with no
    /// attribute named, for a whole Object Type.
    /// </summary>
    WouldStopBeingImported,

    /// <summary>
    /// Preview only (#1475): the object, or the attribute the delta names, would start being imported again, so its
    /// values resume tracking the Connected System from the next Import Run Profile.
    /// </summary>
    WouldResumeBeingImported,

    /// <summary>
    /// Preview only (#1475): the Metaverse Object would have the values this Connected System contributed withdrawn
    /// when its obsolete object is next synchronised, where today they would be left in place. What turning Remove
    /// Contributed Attributes On Obsoletion on means for the objects already waiting: a surviving contributor is
    /// re-elected where there is one, and the value is cleared where there is not.
    /// </summary>
    WouldWithdrawContributedValues,

    /// <summary>
    /// Preview only (#1475): the inverse. The values this Connected System contributed would be left on the
    /// Metaverse Object when its obsolete object is next synchronised, rather than withdrawn. They stop tracking
    /// anything at that point, which is the part a proposal that reads as "keep the data" does not say.
    /// </summary>
    WouldRetainContributedValues,

    /// <summary>
    /// A disconnection left the Metaverse Object with no remaining Connected System carrying an enabled import
    /// Synchronisation Rule for its type, so the departed system's sole-contributed values were preserved as last
    /// known state rather than recalled (#1570): recalling them would blank live target accounts and feed
    /// expression-based mappings (such as a Distinguished Name) with nothing. Emitted during obsoletion and
    /// out-of-scope disconnection so an administrator can see why the values remain; the sibling of
    /// <see cref="NoContributor"/>, which reports the values that were genuinely cleared.
    /// </summary>
    ValuesPreserved,

    /// <summary>
    /// A scheduled grace-period Metaverse Object deletion was cancelled because a Connected System Object
    /// rejoined the Metaverse Object from a source whose rejoin the deletion rule's trigger mode recognises
    /// as undoing the disconnection that triggered it (#119). Emitted on the rejoining item as a child of
    /// its <see cref="Joined"/> outcome, so the Lineage records why the object survived its scheduled
    /// deletion rather than leaving the reader to notice the deletion was scheduled and never happened
    /// (#1620).
    /// </summary>
    MvoDeletionCancelled,

    /// <summary>
    /// Preview only: the Metaverse Object is in scope of an export Synchronisation Rule today, the proposal would
    /// take it out of scope, and the rule has nothing in the target Connected System to remove for it, so the exit
    /// costs nothing beyond the rule no longer standing over the object. The export-side sibling of
    /// <see cref="WouldFallOutOfScope"/>, which describes a Connected System Object leaving import scope. Its own
    /// value because the two are different statements about different objects: a Metaverse Object leaving an
    /// export rule's scope, reported through the import-side value, was labelled as leaving import scope, which
    /// names a direction the rule does not have.
    ///
    /// Where the rule provisions, an in-scope identity with no target object would have had a Connected System Object
    /// created and leaving scope means it no longer will; that is reported as <see cref="WouldStopProvisioning"/>,
    /// because the consequence is the object that never arrives rather than the scope exit itself.
    /// </summary>
    WouldLeaveExportScope,

    /// <summary>
    /// Preview only: the Metaverse Object is out of an export Synchronisation Rule's scope today and the proposal
    /// would bring it in without creating anything: either the rule does not provision, or the target object
    /// already exists and the rule simply begins flowing attributes to it. The export-side sibling of
    /// <see cref="WouldFallInScope"/>. Where the rule provisions and no target object exists, the entry is reported
    /// as <see cref="Provisioned"/> instead, because the account it creates is the consequence.
    /// </summary>
    WouldEnterExportScope,

    /// <summary>
    /// Provisioning was withdrawn before it was ever exported: a Metaverse Object was deleted, or fell out of an
    /// export Synchronisation Rule's scope, while its target Connected System Object was still
    /// <c>PendingProvisioning</c> with an unsent Create Pending Export. Nothing exists in the target system for
    /// the object, so JIM cancels the provisioning outright, removing the unsent Create Pending Export and the
    /// Connected System Object, rather than staging a Delete or leaving the Connected System Object behind
    /// disconnected. See the sync engine's "provably never exported" test for the exact rule.
    ///
    /// Applies whatever the export Synchronisation Rule's Outbound Deprovision Action is: a Delete would ask a
    /// Connector to remove an object it never created, carrying no identifier to remove it by, and the Connected
    /// System Object, holding no external ID, would be invisible to import deletion detection, so nothing would
    /// ever confirm it away. A Disconnect would leave the never-provisioned Connected System Object stranded in
    /// the connector space.
    ///
    /// Also recorded beneath a Joined outcome when an import join takes the place of the Metaverse Object's object
    /// waiting to be provisioned in the same Connected System (#3318): its Create was never accepted (unsent, or sent and
    /// refused, as when the account was restored in the target after JIM staged its recreation), and the object the import
    /// brought in is what the target holds, so the waiting object and its Create are removed and the join is made.
    ///
    /// This is deliberately NOT a Pending Export and does not count towards an Activity's Pending Export totals:
    /// nothing was ever exported and nothing is queued to be. It contrasts with <see cref="DeprovisionQueued"/>,
    /// which reports a Delete that genuinely is staged for an object that exists (or may exist) in the target
    /// system.
    /// </summary>
    ProvisioningCancelled,

    /// <summary>
    /// Unique Value Generation (#242): JIM generated a value for the attribute, because the generated Attribute
    /// Flow was the winning contributor and held no assignment for the object yet.
    /// </summary>
    GeneratedValueAssigned,

    /// <summary>
    /// Retired, never recorded (#242, product-owner decision 2026-10-01): Unique Value Generation no longer
    /// adopts an existing value as a generated assignment, so nothing writes this outcome. The member is kept
    /// only because this enum is persisted by ordinal and every member after it has shipped; removing it would
    /// renumber them. Do not reuse it.
    /// </summary>
    GeneratedValueAdopted,

    /// <summary>
    /// Unique Value Generation (#242): a generated value assignment was deleted (the object or its
    /// generation mapping was removed, or another contributor won the attribute) and, with "Never reuse a
    /// value" on, the value was written to the attribute's retired values register (FR 28).
    /// </summary>
    GeneratedValueRetired,

    /// <summary>
    /// Unique Value Generation (#242): Collision Remediation revised a generated value after the target
    /// rejected it as already in use. Recorded on the export item that saw the rejection; the revised value
    /// itself is written to the Metaverse Object (import mode) or the Connected System Object (export mode).
    /// </summary>
    GeneratedValueRemediated,

    /// <summary>
    /// A joined Connected System Object fell out of scope of its import Synchronisation Rule, whose Inbound
    /// Out-of-Scope Action is RemainJoined, so it kept its Metaverse Object join (#1649). Nothing flows from it
    /// while it stays out of scope, and nothing is recalled: the values it contributed stay where they are. The
    /// retaining sibling of <see cref="DisconnectedOutOfScope"/>, and attributed to the same scoping rule.
    ///
    /// Its own value rather than an absent tree because the scope exit is an audit event in its own right; before
    /// it existed the engine recorded an <see cref="AttributeFlow"/> root for it, reporting a flow that never
    /// happened and inflating the Activity's Attribute Flow count.
    /// </summary>
    OutOfScopeRetainJoin,

    /// <summary>
    /// Preview only (#134): a value this Connected System contributes would be withdrawn and another Connected System
    /// would take the attribute over with a different value. The delta's Connected System is the new contributor;
    /// its old value is the withdrawn one and its new value the one taking over. The change-of-value sibling of
    /// <see cref="NoContributor"/>, which reports an attribute with no contributor left at all.
    /// </summary>
    WouldTakeOverContributedValue,

    /// <summary>
    /// Preview only (#134): as <see cref="WouldTakeOverContributedValue"/>, but the new contributor already holds the
    /// same value, so nothing about the attribute changes except where it comes from, and nothing is exported. Its
    /// own value so a migration's thousands of identical hand-overs never sit among, or swell, the changes that matter.
    /// </summary>
    WouldTakeOverSameValue,

    /// <summary>
    /// Preview only (#134): an attribute of an object in a target Connected System would be updated, because the value
    /// it is exported from changes or is cleared. One delta per exported attribute, so the summary can say which
    /// attributes change downstream and for how many objects.
    /// </summary>
    WouldStageUpdateExport,

    /// <summary>
    /// A Metaverse Object left an export Synchronisation Rule's scope (#1966), or was deleted (#1811), under a Disconnect
    /// Deprovisioning Action, so the join to its object in the target Connected System was broken and that object left
    /// in place; the outcome names the rule whose action decided it. On a deletion it nests under MvoDeleted. The
    /// Disconnect sibling of <see cref="DeprovisionQueued"/>, recorded on the same item in the same place, and like
    /// <see cref="ProvisioningCancelled"/> it queues nothing, so it is not counted as a Pending Export.
    /// Its target is the disconnected object in the target system, never the item's own object, which is why it is not
    /// <see cref="Disconnected"/>: that describes the item's own Connected System Object leaving its Metaverse Object.
    /// </summary>
    TargetDisconnected,

    /// <summary>
    /// Preview only (#1530): synchronising the object would change nothing, because the run would skip it as unchanged
    /// since the last synchronisation or would find it already as its Synchronisation Rules describe. One per object,
    /// so a Full Synchronisation preview can say exactly how many objects it leaves alone; the verdict and the summary
    /// of changes leave it out, because the count is the reassurance and the rows are not changes.
    /// </summary>
    WouldNotChange,

    /// <summary>
    /// Preview only (#1530): synchronising the object would fail it with an error for a reason no more specific
    /// transition names (an Attribute Flow that would not evaluate is <see cref="WouldFailAttributeFlow"/>, an
    /// ambiguous match <see cref="WouldMatchAmbiguously"/>). The run records the error and applies nothing to the
    /// object; the delta carries the error's detail as its new value.
    /// </summary>
    WouldFail,

    /// <summary>
    /// Changes queued on an object's Pending Export in a target Connected System were withdrawn, because export
    /// evaluation found the target already holds the values the Metaverse now wants (#2001): a queued "set ANALYST"
    /// when the Metaverse has returned to the "Analyst" the target holds. Recorded on the item of the object whose
    /// Attribute Flow made them unnecessary, where its Pending Export outcomes go, with the withdrawn changes as its
    /// attribute rows; the Sync Preview and the Full Synchronisation preview report the same. A recall (Synchronisation
    /// Rule deletion, Synchronised Deprovisioning, the stranded-value sweep) withdraws and records it the same way, at
    /// root level on the recalled object's item, and the Connected System deletion preview reports it too (#2011). Like
    /// <see cref="ProvisioningCancelled"/> it queues nothing, so it is not counted as a Pending Export.
    /// </summary>
    PendingExportChangesWithdrawn,

    /// <summary>
    /// Generated Value Forms (#2023): JIM held a generated value back because a value built from it needs another input
    /// the object has no value for yet, so a candidate's values could not be worked out and checked. The detail message
    /// is "{generated attribute}: {input} (needed by {value built from it})", one input after another; the value is
    /// generated by a later synchronisation once the input arrives. Not a failure: nothing was changed or issued.
    /// </summary>
    GeneratedValueWaiting,

    /// <summary>
    /// Generated Value Forms (#2023): a candidate for a generated value was passed over because a value built from it
    /// was already held. One per candidate passed over; the detail message is "{generated attribute}: {candidate}:
    /// {value built from it} is already held by {where}". Recorded beside the value finally generated, or the failure
    /// to find one.
    /// </summary>
    GeneratedValueCandidatesSkipped,

    /// <summary>
    /// The Metaverse Object left an export Synchronisation Rule's scope while another enabled export rule on the same
    /// Connected System and Object Type still covers it (#2822): that rule took the account over instead of it being
    /// deprovisioned. Its join is now recorded against the covering rule, whose Attribute Flows apply from here on. The
    /// detail message names both rules. Recorded on the object's item beside any Update the covering rule stages; it queues
    /// nothing itself.
    /// </summary>
    HandedToAnotherExportRule,

    /// <summary>
    /// Preview only (#2085): the next synchronisation would stage a Pending Export of type Disable for this object,
    /// disabling it in its target Connected System and then disconnecting it. The Disable sibling of
    /// <see cref="WouldStageDeleteExport"/>, for an Outbound Deprovision Action of Disable.
    /// </summary>
    WouldStageDisableExport,

    /// <summary>
    /// The Metaverse Object left the scope of an export Synchronisation Rule set to Recall its values while another export
    /// rule still covers it, or took it over, so the account stayed (#2826): the attributes the departing rule wrote were
    /// cleared, except any another covering rule still writes and any the target cannot have cleared. The detail message
    /// names the rule and the attributes; the clearing changes travel on the object's Pending Export. Recorded beside it,
    /// and in a preview for what the next synchronisation would recall.
    /// </summary>
    ExportRuleValuesRecalled,

    /// <summary>
    /// The Metaverse Object left an export Synchronisation Rule's scope (or the rule's Disable was carried out) but the
    /// account's join was kept (#3170): an import rule made the join and still has the account in scope, so an export rule
    /// cannot end it. The detail message names the export rule and the import rule holding the join; when JIM could not
    /// decide whether an import rule still has the object in scope it says so, and the join is kept to be decided again.
    /// Nothing is queued and no attribute value is touched.
    /// </summary>
    ExportJoinKept,

    /// <summary>
    /// A confirming import did not show one or more exported attribute changes, and they were held (#3210): the
    /// Connected System's Connector declares it eventually consistent, and the changes were last exported inside its
    /// settling window, so the import not showing them says nothing yet. The detail count is how many changes were held;
    /// the item's information message names their attributes. Not a failure and not a warning: the changes stay awaiting
    /// confirmation, nothing is sent again, and the next import judges them again. Once the window has passed, a change
    /// an import still does not show is reported as <see cref="ExportFailed"/>.
    /// </summary>
    ExportAwaitingConfirmation,

    /// <summary>
    /// The Pending Export queued for a returning person also re-enables their account (#3356), which JIM disabled when they
    /// left. Recorded beneath the Pending Export's own outcome, whose count of attribute changes may be none, and in a preview
    /// for what the next synchronisation would queue.
    /// </summary>
    AccountReEnableQueued
}

/// <summary>
/// Controls how much detail is recorded for sync outcome graphs on each RPEI.
/// Higher levels provide richer audit trails but increase storage usage.
/// </summary>
public enum ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel
{
    /// <summary>
    /// No outcome tree — RPEI ObjectChangeType only (legacy behaviour).
    /// Maximum performance, minimal storage.
    /// </summary>
    None,

    /// <summary>
    /// Root-level outcomes only (Projected, Joined, Exported, etc.) — no nested children.
    /// Enables stat chips on list view with basic causal visibility.
    /// </summary>
    Standard,

    /// <summary>
    /// Full tree with nested children (Projected -> AttributeFlow -> PendingExportCreated per system).
    /// Default. Full audit trail, debugging, compliance.
    /// </summary>
    Detailed
}

/// <summary>
/// How a phase of a Run Profile execution turned out (#454). A phase is recorded as Pending when
/// the run starts and moves on from there as the run progresses.
/// </summary>
public enum ActivityPhaseStatus
{
    /// <summary>Declared for this run, not reached yet.</summary>
    Pending = 0,

    /// <summary>Currently running.</summary>
    Active = 1,

    /// <summary>Ran and finished.</summary>
    Completed = 2,

    /// <summary>
    /// Never ran, because the run did not need it. A Delta Import performs no deletion detection;
    /// a file-based import opens no connection. Recorded when a later phase is entered.
    /// </summary>
    Skipped = 3,

    /// <summary>The run failed or was cancelled while this phase was running.</summary>
    Failed = 4
}

/// <summary>
/// The dimension a persisted Activity stat counter row counts along. Each Run Profile Activity's
/// execution stats are maintained as incremental (ActivityId, Dimension, Key) counter rows so the
/// stats read is O(counter rows) instead of aggregating every Run Profile Execution Item; see
/// <see cref="ActivityStatCounter"/>.
/// </summary>
public enum ActivityStatDimension
{
    /// <summary>Counts per RPEI <see cref="JIM.Models.Enums.ObjectChangeType"/> (key: the enum's integer value).</summary>
    ObjectChangeType = 0,

    /// <summary>Counts per resolved object type name (key: the type name).</summary>
    ObjectTypeName = 1,

    /// <summary>Counts per RPEI <see cref="ActivityRunProfileExecutionItemErrorType"/>, excluding NotSet (key: the enum's integer value).</summary>
    ErrorType = 2,

    /// <summary>Counts per <see cref="JIM.Models.Enums.NoChangeReason"/> on NoChange RPEIs (key: the enum's integer value).</summary>
    NoChangeReason = 3,

    /// <summary>Counts per <see cref="ActivityRunProfileExecutionItemSyncOutcomeType"/> across the Activity's sync outcome rows (key: the enum's integer value).</summary>
    OutcomeType = 4,

    /// <summary>
    /// Entries an import read from the Connected System and discarded because an excluded Container carved them
    /// out (#1255), keyed by that Container's id.
    /// </summary>
    /// <remarks>
    /// The one dimension that is <b>not</b> derived from Run Profile Execution Items, and the only reason it is
    /// here rather than in a table of its own: a discarded entry produced no item, by definition. It has the same
    /// shape as every other counter, is written by the same incremental upsert (which matters, because an import
    /// reports these per page), and is read by the same query. What it costs is that finalisation can no longer
    /// recompute the whole counter set from the item tables, so
    /// <see cref="RunProfileExecutionStatsDimensions.RecomputedFromExecutionItems"/> names the dimensions it owns
    /// and leaves this one alone.
    /// </remarks>
    ExcludedContainer = 5
}

/// <summary>
/// What kind of object an ambiguous match's candidate is (#2052). Persisted by ordinal on
/// <see cref="ActivityRunProfileExecutionItemMatchCandidate"/>, so append-only.
/// </summary>
public enum MatchCandidateKind
{
    /// <summary>A Metaverse Object an import could have joined.</summary>
    MetaverseObject = 0,

    /// <summary>A Connected System Object provisioning could have claimed.</summary>
    ConnectedSystemObject = 1
}

/// <summary>
/// What an Activity's progress counters (objects processed, objects to process) count during a step (#2492).
/// </summary>
public enum RunPhaseCountUnit
{
    /// <summary>
    /// Objects: the unit of almost every step.
    /// </summary>
    Objects = 0,

    /// <summary>
    /// Reference values: a Synchronisation's cross-page reference step, whose work is every reference value of each
    /// object it resolves, so a large group weighs what it costs.
    /// </summary>
    ReferenceValues = 1
}
