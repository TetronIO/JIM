// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Preview;

/// <summary>
/// A configuration surface a preview can be generated for: one adapter per value. Persisted by ordinal, so append
/// only; adding a value also needs an entry in <see cref="ConfigurationChangePreviewSurfaces"/>, which the model
/// tests enforce.
///
/// Deliberately narrower than <see cref="Activities.ActivityTargetType"/>: that enum covers everything JIM records
/// an Activity for, including operational work no adapter could preview, and a registry keyed on it would accept
/// keys that can never resolve.
/// </summary>
/// <remarks>
/// A surface is a KIND OF CHANGE, not an entity: one entity's settings can be several surfaces, because each is
/// evaluated by a different adapter and exactly one adapter may serve a surface. A Synchronisation Rule alone has
/// three (its Scoping Criteria, its Attribute Flow, and its deprovisioning actions), and they answer different
/// questions from different data. Several surfaces therefore map to one <see cref="JIM.Models.Activities.ActivityTargetType"/>, which is
/// correct: the target type says which object a preview was about, and the surface says what about it.
/// </remarks>
public enum ConfigurationChangePreviewSurface
{
    /// <summary>Uninitialised. Never valid on a persisted preview.</summary>
    NotSet = 0,

    /// <summary>
    /// A Synchronisation Rule's Deprovisioning and Out-of-Scope Actions: what happens to objects the rule stops
    /// covering (#827 gap G3).
    /// </summary>
    /// <remarks>
    /// Named for the entity rather than the change because it was the first of the rule's surfaces to get an
    /// adapter, and the name is on the REST wire (enums serialise by name, integers refused), so it is left alone
    /// rather than renamed for tidiness. See the note on the enum itself about surfaces being change kinds.
    /// </remarks>
    SynchronisationRule = 1,

    /// <summary>
    /// A Connected System's import scope: the partitions and containers it reads from (#827 gap G4). Its schema
    /// selection is a different question answered from different data, and is
    /// <see cref="ConnectedSystemSchema"/>.
    /// </summary>
    ConnectedSystem = 2,

    /// <summary>
    /// A Metaverse Object Type's deletion settings: the rule, its grace period, and its trigger systems (#827 gap
    /// G5). The pilot surface, and the one whose changes take effect without a synchronisation run in between.
    /// </summary>
    MetaverseObjectType = 3,

    /// <summary>
    /// A Metaverse Attribute: its data type, plurality, and which Metaverse Object Types it is bound to.
    /// </summary>
    MetaverseAttribute = 4,

    /// <summary>
    /// A Synchronisation Rule's Scoping Criteria: which objects the rule manages at all (#827 gap G1).
    /// </summary>
    SynchronisationRuleScope = 5,

    /// <summary>
    /// A Synchronisation Rule's Attribute Flow mappings: what the objects it manages would have written to them
    /// (#827 gap G2).
    /// </summary>
    SynchronisationRuleAttributeFlow = 6,

    /// <summary>
    /// A Connected System's Object Matching configuration: the rules that decide which Metaverse Object each of its
    /// unjoined objects joins to, in both Simple and Advanced modes, and the switch between them (#827 gap G1).
    /// </summary>
    /// <remarks>
    /// One surface across both modes, because they answer the same question from the same data and an administrator
    /// switching between them is making a matching change like any other. Splitting them by owning entity would
    /// have made the mode switch previewable by neither adapter.
    /// </remarks>
    ObjectMatching = 7,

    /// <summary>
    /// A Synchronisation Rule's behaviour toggles: whether it runs at all, which way it runs, and whether it may
    /// project, provision or correct drift (#827 gap G3, the half #1115 did not cover).
    /// </summary>
    SynchronisationRuleBehaviour = 8,

    /// <summary>
    /// A Connected System's schema selection and obsoletion settings: which Object Types JIM manages, which of
    /// their attributes it imports, and whether obsoleting an object withdraws the Metaverse values it contributed
    /// (#827 gap G6).
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="ConnectedSystem"/>, which is the same entity's import scope, because the two are
    /// different questions answered from different data: scope asks which objects are read, schema asks which kinds
    /// of object and which of their attributes. One adapter may serve one surface, so they could not share.
    /// </remarks>
    ConnectedSystemSchema = 9,

    /// <summary>
    /// Deleting a Connected System with its Synchronised Deprovisioning (#134): what withdrawing everything the system
    /// contributes would do to the Metaverse and to every other Connected System, before the administrator confirms.
    /// </summary>
    /// <remarks>
    /// A surface of its own rather than a change to <see cref="ConnectedSystem"/>'s, because a deletion is not a change
    /// to the system's settings: it is the system's whole contribution leaving, evaluated by running the deprovisioning
    /// itself read-only, which no settings adapter does.
    /// </remarks>
    ConnectedSystemDeletion = 10,

    /// <summary>
    /// Running a Full Synchronisation of a Connected System (#1530): what the run would do with the configuration
    /// already saved, before it is started. The one surface that previews no configuration change at all; it exists
    /// because a Full Synchronisation is how saved configuration reaches existing objects, and the moment
    /// configuration becomes consequence is the moment an administrator most needs to read it first.
    /// </summary>
    ConnectedSystemFullSynchronisation = 11,

    /// <summary>
    /// Deleting a Synchronisation Rule: what recalling the values it contributed (or, for an export rule, wrote), or
    /// keeping them, would do to Metaverse Objects and Connected System Objects, before the administrator confirms.
    /// </summary>
    /// <remarks>
    /// A surface of its own rather than a change to <see cref="SynchronisationRule"/>'s, because a deletion is not an edit of
    /// the rule's settings, and its two options (Recall or Keep) do different things to different objects. The option is part
    /// of what was previewed, so it travels in the proposal.
    /// </remarks>
    SynchronisationRuleDeletion = 12
}

/// <summary>
/// The four stages of a preview, in the order they run. Each completes independently and its results are shown as
/// soon as they land, so an administrator is never left watching a spinner with nothing to read.
/// </summary>
public enum ConfigurationChangePreviewStage
{
    /// <summary>
    /// Structural findings: what about the proposed configuration is invalid, contradictory, or blocked. Runs
    /// synchronously in the request path and is near-instant.
    /// </summary>
    Validation = 0,

    /// <summary>Per-transition-type counts of the affected population, from set-based SQL only.</summary>
    ImpactCounts = 1,

    /// <summary>Exact summary groups computed from the evaluated delta stream.</summary>
    Summary = 2,

    /// <summary>Per-object deltas, persisted in full or capped per group.</summary>
    Deltas = 3
}

/// <summary>
/// How far one stage of a preview has got. A stage that failed never presents its partial results as complete: the
/// whole preview is failed, because a summary computed from a truncated evaluation is a wrong answer stated
/// confidently, which is worse than no answer.
/// </summary>
public enum ConfigurationChangePreviewStageStatus
{
    NotStarted = 0,
    InProgress = 1,
    Complete = 2,
    Failed = 3,

    /// <summary>
    /// The adapter does not implement this stage. A count-only adapter skips the delta stages, and skipping is a
    /// legitimate end state, not a failure or an omission.
    /// </summary>
    NotApplicable = 4,

    /// <summary>
    /// The administrator cancelled the preview while this stage was running. Distinct from
    /// <see cref="Failed"/> on purpose: nothing went wrong, and a cancelled stage shown as failed would send
    /// somebody looking for an error that was never raised.
    /// </summary>
    Cancelled = 5
}

/// <summary>
/// How much of the evaluated delta stream was persisted. Evaluation always processes the full population and group
/// counts are always exact; this records only what was kept for drill-down.
/// </summary>
public enum ConfigurationChangePreviewDeltaPersistence
{
    /// <summary>Every delta persisted; every drill-down list is complete.</summary>
    Full = 0,

    /// <summary>
    /// Capped per summary group, at the administrator's choice or because the estimate crossed the recommendation
    /// threshold. Groups whose rows were truncated are flagged and their drill-downs labelled sampled.
    /// </summary>
    Capped = 1
}

/// <summary>
/// How much a validation finding matters. Only <see cref="Blocking"/> stops the change being applied; the rest are
/// there to be read.
/// </summary>
public enum PreviewValidationSeverity
{
    Information = 0,
    Warning = 1,

    /// <summary>
    /// The proposed configuration cannot be applied at all. The apply path re-checks these rather than trusting the
    /// preview, so a stale preview can never wave through a change that has since become invalid.
    /// </summary>
    Blocking = 2
}

/// <summary>
/// What one piece of a <see cref="PreviewOvertakingActivity"/>'s description is (#2022): plain text, or a thing it
/// names, which a surface can show as that thing (the portal renders each named kind as its object chip).
/// </summary>
public enum PreviewOvertakingPartKind
{
    /// <summary>Plain text joining the named things.</summary>
    Text = 0,

    /// <summary>A Run Profile; <see cref="PreviewOvertakingPart.ActivityId"/> is the Activity that ran or changed it.</summary>
    RunProfile = 1,

    /// <summary>A Connected System; <see cref="PreviewOvertakingPart.EntityId"/> is its id, where it still has one.</summary>
    ConnectedSystem = 2,

    /// <summary>A Synchronisation Rule; <see cref="PreviewOvertakingPart.EntityId"/> is its id.</summary>
    SynchronisationRule = 3,

    /// <summary>Anything else with a name, such as a Metaverse Object Type.</summary>
    Other = 4
}
