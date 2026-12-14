// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Staging;

/// <summary>
/// Indicates the current lifecycle status of a Connected System Object.
/// </summary>
public enum ConnectedSystemObjectStatus
{
    /// <summary>
    /// The object is active and participating in synchronisation normally.
    /// </summary>
    Normal = 0,
    /// <summary>
    /// The object was not returned during a full import, indicating it no longer exists in the Connected System.
    /// </summary>
    Obsolete = 1,
    /// <summary>
    /// The CSO was created as part of provisioning evaluation but the export has not yet been confirmed.
    /// Once the export succeeds or import confirms the object exists, status transitions to Normal.
    /// </summary>
    PendingProvisioning = 2
}

/// <summary>
/// The state of a Connected System Object's connection to its Metaverse Object, derived from the
/// object's <see cref="ConnectedSystemObjectStatus"/> combined with its Pending Export (if any):
/// <see cref="JIM.Models.Transactional.PendingExportChangeType"/> and
/// <see cref="JIM.Models.Transactional.PendingExportStatus"/>. Surfaced on the Metaverse Object's Connections
/// tab and the Connector Space list (D-S7: one derivation, reused by both).
/// </summary>
public enum ConnectedSystemObjectConnectionState
{
    /// <summary>
    /// The object is Normal and carries no Pending Export: nothing is queued to change it.
    /// </summary>
    InSync = 0,

    /// <summary>
    /// An Update Pending Export is queued for this object.
    /// </summary>
    UpdatePending = 1,

    /// <summary>
    /// The object is PendingProvisioning and its Create Pending Export has not yet been exported.
    /// </summary>
    ProvisioningExportPending = 2,

    /// <summary>
    /// The object is PendingProvisioning and its Create Pending Export has been exported, but the
    /// confirming import has not yet run (which is what flips the object to Normal).
    /// </summary>
    ProvisioningAwaitingConfirmation = 3,

    /// <summary>
    /// A confirming import ran but did not confirm one or more attribute values on the Pending
    /// Export; it will be retried on the next export run.
    /// </summary>
    ExportNotConfirmed = 4,

    /// <summary>
    /// The Pending Export's last attempt failed. It is attempted again at every export run until it succeeds (#2119),
    /// so this is the state to investigate: the cause is usually configuration in the Connected System.
    /// </summary>
    ExportFailed = 5,

    /// <summary>
    /// A Delete Pending Export is queued or executing for this object.
    /// </summary>
    DeletePending = 6,

    /// <summary>
    /// The object was not returned by the last Full Import: it no longer exists in the Connected
    /// System.
    /// </summary>
    Obsolete = 7,

    /// <summary>
    /// A Disable Pending Export is queued or executing for this object: an export Synchronisation Rule is
    /// deprovisioning it by disabling it (#2085), after which it is disconnected.
    /// </summary>
    DisablePending = 8
}

/// <summary>
/// Determines where Object Matching Rules are configured for a Connected System.
/// </summary>
public enum ObjectMatchingRuleMode
{
    /// <summary>
    /// Default: Object Matching Rules are defined at the Connected System Object Type level.
    /// These rules are shared across all Synchronisation Rules for that object type.
    /// </summary>
    ConnectedSystem = 0,
    /// <summary>
    /// Advanced: Object Matching Rules are defined per Synchronisation Rule.
    /// Allows different matching logic for different Synchronisation Rules.
    /// </summary>
    SyncRule = 1
}

/// <summary>
/// Controls how an import-time reference attribute value that cannot be resolved to a Connected System Object is
/// treated, per Connected System. Governs import-side reference resolution, and since #1398 the export references
/// that cannot be written because the referenced object has no Connected System Object in the target system. On
/// import, under every mode, the affected object's Run Profile Execution Item records how many references it was
/// left with (<c>UnresolvedReferenceCount</c>, #959); the mode decides only whether that is also reported as an error
/// or an Activity warning.
/// </summary>
public enum UnresolvedReferenceHandling
{
    /// <summary>
    /// Default: the affected object's Run Profile Execution Item is marked with an unresolved reference error, unless
    /// another error already holds the item's error slot, and the Activity completes with a warning or failed status
    /// accordingly.
    /// </summary>
    Error = 0,
    /// <summary>
    /// The Run Profile Execution Item is not marked as errored. The Activity still completes with a warning status,
    /// carrying a summary of how many reference values could not be resolved.
    /// </summary>
    Warn = 1,
    /// <summary>
    /// The Run Profile Execution Item is not marked as errored and no Activity warning is raised. The item's count
    /// and the logs are the only record on the run.
    /// </summary>
    Ignore = 2
}

/// <summary>
/// Why an imported reference value most likely could not be resolved to a Connected System Object (#959). Worked out
/// when someone looks, from the Connected System's current Container Scope, and never stored: widening the scope
/// changes the answer straight away. Not persisted, so the order carries no meaning beyond readability.
/// </summary>
public enum UnresolvedReferenceCause
{
    /// <summary>
    /// Nothing with this value has been imported, and the Connected System has no Container Scope to say why: a
    /// Connector without partitions and containers, or one that cannot say what its containers hold.
    /// </summary>
    NotFound = 0,

    /// <summary>
    /// The value falls within Container Scope, yet nothing with it has been imported: the object may not exist any
    /// more, its Object Type may not be imported, or it arrived after the last Full Import.
    /// </summary>
    NotFoundInScope = 1,

    /// <summary>
    /// The value falls within a Container that no selection covers.
    /// </summary>
    ContainerNotInScope = 2,

    /// <summary>
    /// The value falls within a Container that Container Scope excludes (#1255).
    /// </summary>
    ContainerExcluded = 3,

    /// <summary>
    /// The value falls within a partition of the Connected System that is not selected.
    /// </summary>
    PartitionNotSelected = 4,

    /// <summary>
    /// The value falls within none of the Connected System's partitions: it names an object in a directory JIM is
    /// not connected to through this Connected System.
    /// </summary>
    OutsideConnectedSystem = 5,

    /// <summary>
    /// The value matches objects of more than one Object Type, and the attribute does not declare which it references
    /// (#1285).
    /// </summary>
    AmbiguousObjectType = 6
}

/// <summary>
/// Where the fix for an unresolved reference lies (#959): in JIM's own configuration, or in the Connected System.
/// </summary>
public enum UnresolvedReferenceFixLocation
{
    /// <summary>A JIM configuration change resolves it: Container Scope, a partition, or the schema.</summary>
    Jim = 0,

    /// <summary>The Connected System's own data is the place to look: JIM is configured to see the object, or cannot be.</summary>
    SourceSystem = 1
}

public enum ConnectedSystemObjectJoinType
{
    /// <summary>
    /// Default state, the Connected System Object is not joined to a Metaverse Object.
    /// </summary>
    NotJoined = 0,
    /// <summary>
    /// The Connected System Object was projected to the Metaverse, resulting in a Metaverse Object being created.
    /// </summary>
    Projected = 1,
    /// <summary>
    /// A Synchronisation Rule required a Metaverse Object to be provisioned to the Connected System, resulting in a Connected System Object being created.
    /// </summary>
    Provisioned = 2,
    /// <summary>
    /// The CSO and MVO both existed and were joined (not as the result of projection or provisioning).
    /// This is common when a Connected System is cleared down, objects re-imported and synchronised, and joins re-established. In this scenario, the original project/provision metadata is lost.
    /// </summary>
    Joined = 3
}

public enum ConnectedSystemSettingCategory
{
    Connectivity,
    General,
    Capabilities,
    Schema,
    Import,
    Export
}

/// <summary>
/// Controls how many settings in a RequiredGroup may have a value supplied by the administrator.
/// </summary>
public enum ConnectorSettingRequiredGroupCardinality
{
    /// <summary>
    /// At least one setting in the group must have a value; supplying more than one is permitted.
    /// </summary>
    AtLeastOne,

    /// <summary>
    /// Exactly one setting in the group must have a value; supplying more than one is rejected.
    /// Use for mutually exclusive settings.
    /// </summary>
    ExactlyOne
}

/// <summary>
/// How much a finding from validating a Connected System's settings matters.
/// </summary>
public enum ConnectorSettingValidationSeverity
{
    /// <summary>
    /// The settings cannot be saved as they are.
    /// </summary>
    Error,

    /// <summary>
    /// The settings can be saved, and the administrator is told what will not work as they stand.
    /// </summary>
    Warning
}

public enum ConnectedSystemSettingType
{
    String,
    StringEncrypted,
    Integer,
    Heading,
    Label,
    Text,
    DropDown,
    CheckBox,
    Divider,
    File
}

/// <summary>
/// Controls how much attribute data is loaded when fetching a Connected System Object.
/// Used to optimise queries for different consumers (worker vs. web/API).
/// </summary>
public enum CsoAttributeLoadStrategy
{
    /// <summary>
    /// Loads all attribute values with shallow references.
    /// Used by the worker for sync processing.
    /// </summary>
    All = 0,
    /// <summary>
    /// Loads all SVA values normally. For MVA attributes, loads first N values (capped)
    /// and returns total count per attribute. Used by the web detail page and API.
    /// </summary>
    CappedMva = 1
}

public enum ConnectedSystemImportObjectError
{
    NotSet,
    /// <summary>
    /// We were unable to determine what type of object was returned from the Connected System.
    /// </summary>
    CouldNotDetermineObjectType,
    /// <summary>
    /// The attribute(s) used to uniquely identify the object could not be found on the object we got from the Connected System.
    /// </summary>
    ExternalIdAttributes,
    /// <summary>
    /// There's been an issue with the configuration of JIM and import cannot complete.
    /// </summary>
    ConfigurationError,
    /// <summary>
    /// An attribute value could not be parsed to the expected type (e.g., invalid number, date, or GUID format).
    /// </summary>
    AttributeValueError
}

/// <summary>
/// Who found that a value an import read could not be imported (#2153).
/// </summary>
public enum ImportAttributeValueErrorSource
{
    /// <summary>
    /// The Connector could not read the value as its attribute's type.
    /// </summary>
    Connector = 0,
    /// <summary>
    /// JIM could not hold the value as the Connector read it, such as two dates less than a microsecond apart, or both
    /// true and false for a true or false attribute.
    /// </summary>
    Jim = 1
}

/// <summary>
/// Defines the type of Run Profile operation to execute against a Connected System.
/// </summary>
public enum ConnectedSystemRunType
{
    /// <summary>
    /// Default value indicating no run type has been assigned.
    /// </summary>
    NotSet = 0,
    /// <summary>
    /// Imports all objects from the Connected System, replacing the existing connector space data.
    /// </summary>
    FullImport = 1,
    /// <summary>
    /// Imports only objects that have changed in the Connected System since the last import.
    /// </summary>
    DeltaImport = 2,
    /// <summary>
    /// Synchronises all Connected System Objects with the Metaverse, evaluating join/projection rules,
    /// Attribute Flow, and provisioning for every object in the connector space.
    /// </summary>
    FullSynchronisation = 3,
    /// <summary>
    /// Synchronises only Connected System Objects that have pending changes since the last synchronisation,
    /// evaluating join/projection rules, Attribute Flow, and provisioning for those objects only.
    /// </summary>
    DeltaSynchronisation = 4,
    /// <summary>
    /// Exports pending changes from the Metaverse to the Connected System, applying attribute updates,
    /// object creation, and object deletion as determined by prior synchronisation.
    /// </summary>
    Export = 5
}

/// <summary>
/// Why a Run Profile is disabled.
/// </summary>
public enum ConnectedSystemRunProfileDisabledReason
{
    /// <summary>
    /// An administrator disabled it, in the portal, through the REST API or with PowerShell.
    /// </summary>
    Manual = 1,
    /// <summary>
    /// A hierarchy refresh removed the Partition it targeted, because the Connected System no longer has it. Enabling it
    /// again needs a Partition, or an explicit choice of all selected Partitions, so that it never starts reading more
    /// than it did without the administrator choosing that.
    /// </summary>
    PartitionRemoved = 2
}

/// <summary>
/// What a hierarchy refresh does when it would remove a Partition that Run Profiles target.
/// </summary>
public enum RemovedPartitionRunProfileAction
{
    /// <summary>
    /// Apply the refresh, and disable each Run Profile that targets a removed Partition, recording the Partition's name.
    /// </summary>
    Disable = 0,
    /// <summary>
    /// Apply nothing from the refresh when any Run Profile targets a Partition it would remove.
    /// </summary>
    Cancel = 1
}

/// <summary>
/// Classifies the type of export error for structured error reporting.
/// </summary>
public enum ConnectedSystemExportErrorType
{
    /// <summary>General or unclassified export error.</summary>
    General,

    /// <summary>
    /// The generated external identifier (e.g., LDAP Distinguished Name) is structurally invalid.
    /// This typically occurs when expression-based ID attributes evaluate with null or empty
    /// input values, producing malformed identifiers.
    /// </summary>
    InvalidGeneratedExternalId,

    /// <summary>
    /// The export would have written the object outside the scope the administrator has selected for the Connected
    /// System, so it was refused.
    /// </summary>
    /// <remarks>
    /// Writing there succeeds at the directory and then breaks synchronisation: JIM cannot import the object back,
    /// so the export is never confirmed, the next Full Import treats the object as deleted, and the following
    /// synchronisation disconnects it. Refusing the write leaves the object where JIM can still see it and puts the
    /// configuration error in front of an administrator instead.
    /// </remarks>
    OutsideManagedScope,

    /// <summary>
    /// A constraint violation occurred when managing a placeholder member on a group.
    /// This typically means the directory has referential integrity enabled and the placeholder DN
    /// does not reference an existing entry. The administrator should update the 'Group Placeholder
    /// Member DN' connector setting to point to a valid entry in the directory.
    /// </summary>
    PlaceholderMemberConstraintViolation,

    /// <summary>
    /// The Connected System rejected the change because something it references does not exist there
    /// yet. The referenced object needs exporting first; this is an ordering problem, not bad data, so
    /// the change is worth retrying once its dependency has landed.
    /// </summary>
    MissingDependency,

    /// <summary>
    /// The Connected System refused the change because the object had been altered there since JIM
    /// last read it. Applying it anyway would silently overwrite whoever got there first, so the change
    /// is reported and left for the next import to reconcile.
    /// </summary>
    ConcurrencyConflict,

    /// <summary>
    /// JIM refused the export before sending it, because a class it would add to the object has required
    /// attributes that neither this export writes nor the object already holds (#492). Sending it anyway
    /// would have the Connected System reject the change in its own terms; refusing it names the attributes
    /// an administrator has to flow, or the auxiliary class selection to withdraw.
    /// </summary>
    ClassMembershipRequirementsNotMet,

    /// <summary>
    /// The Connected System rejected a generated value because another object there already holds it
    /// (Unique Value Generation, release 3/4). Connectors that can distinguish this from other rejections
    /// classify it from their own server-specific result codes; where a connector cannot classify, the
    /// rejection is reported as <see cref="General"/> instead.
    /// </summary>
    UniqueValueAlreadyInUse,

    /// <summary>
    /// Active Directory refused to create or enable a user account because the account has no password
    /// (<c>0000052D</c>, ERROR_PASSWORD_RESTRICTIONS, #2039). Enabling an account needs a password to exist first,
    /// so this is configuration to act on: give the provisioning Synchronisation Rule an Initial Password, or create
    /// the account disabled.
    /// </summary>
    PasswordRequiredToEnableAccount,

    /// <summary>
    /// The Connected System refused the change because the account JIM connects as is not permitted to make it, or
    /// because it did not accept JIM's credentials at all (#2118): an LDAP insufficientAccessRights result, an HTTP 401
    /// or 403. Configuration to act on in the Connected System, by granting the account the rights the change needs or
    /// correcting the credentials, not a JIM defect.
    /// </summary>
    AccessDenied,

    /// <summary>
    /// The Connected System answered the change and refused it, for a reason none of the more specific
    /// classifications covers (#2118): a schema or constraint violation, a missing mandatory attribute, an object that
    /// is not there, a request it will not perform. The message carries the Connected System's own words. Connectors
    /// use this only where the Connected System itself answered; a connection that failed, or a Connected System that
    /// was busy or unavailable, is not a refusal and stays <see cref="General"/>.
    /// </summary>
    RejectedByConnectedSystem
}

/// <summary>
/// How far beneath a selected Connected System Container objects are imported from.
/// </summary>
public enum ConnectedSystemContainerScope
{
    /// <summary>
    /// Objects in this Container and in every Container beneath it. The default, and the behaviour
    /// of every Container selected before this option existed.
    /// </summary>
    Subtree = 0,

    /// <summary>
    /// Objects directly within this Container only. Containers beneath it are not imported from unless
    /// they are selected in their own right.
    /// </summary>
    OneLevel = 1
}

/// <summary>
/// What a line of Advanced Mode Container Scope text says about the Container it names.
/// </summary>
public enum ContainerScopeStatementKind
{
    /// <summary>
    /// Bring the Container into scope, as <see cref="ConnectedSystemContainer.Selected"/> does.
    /// </summary>
    Include = 0,

    /// <summary>
    /// Carve the Container out of the branch around it, as <see cref="ConnectedSystemContainer.Excluded"/> does.
    /// </summary>
    Exclude = 1
}

/// <summary>
/// Why a Metaverse Object has no Connected System Object in a Connected System an enabled export Synchronisation
/// Rule targets (#348). One reason per rule; provisioning already under way and Object Type conflicts always involve
/// a joined object, so they are reported on the joined connection instead.
/// </summary>
public enum NotConnectedReason
{
    /// <summary>The object fails the rule's scoping criteria.</summary>
    NotInScope = 0,

    /// <summary>The object is in scope, but the rule does not provision new objects and none exists to join.</summary>
    ProvisioningDisabled = 1,

    /// <summary>The rule's scoping cannot be evaluated: synchronisation would reach an invalid criterion.</summary>
    RuleMisconfigured = 2,

    /// <summary>
    /// The object is in scope and the rule provisions, but nothing has been staged yet: either the object is marked for
    /// an export scope review, which the next synchronisation performs, or it waits for its attribute values or the
    /// rule's scope to change (#1925).
    /// </summary>
    NotYetProvisioned = 3
}

/// <summary>
/// How a Connected System Object came to be joined to its Metaverse Object (#348), recorded when the join is made.
/// </summary>
public enum ConnectedSystemObjectJoinMethod
{
    /// <summary>The object was projected: a new Metaverse Object was created from it.</summary>
    Projection = 1,

    /// <summary>The object was created by provisioning from the Metaverse Object.</summary>
    Provisioning = 2,

    /// <summary>
    /// During inbound synchronisation, Object Matching Rules found the existing Metaverse Object: an import
    /// Synchronisation Rule's, or, where the Connected System has no import rule for the object type, the Connected
    /// System's own (then no rule is recorded).
    /// </summary>
    InboundMatching = 3,

    /// <summary>
    /// An export Synchronisation Rule about to provision found the object already present and joined it instead.
    /// </summary>
    ExportMatching = 4
}

/// <summary>
/// Where the Synchronisation Rule named on a Connected System Object's join record came from (#348).
/// </summary>
public enum JoinRecordSource
{
    /// <summary>Recorded on the Connected System Object when it was joined; the rule may be none, when no rule made the join.</summary>
    Recorded = 0,

    /// <summary>Recovered from Activity history, for an object joined before joins were recorded.</summary>
    Derived = 1,

    /// <summary>Neither recorded nor recoverable: the join predates recording and its history has gone.</summary>
    NotRecorded = 2
}

/// <summary>
/// The finest step of time a Connected System holds a date and time attribute to (#2153, decision D2): an Active
/// Directory GeneralizedTime holds whole seconds, a SQL <c>datetime2(3)</c> column milliseconds, a <c>date</c> column
/// whole days. JIM holds a date to the microsecond, so a finer value exported to a coarser target would come back
/// changed; export staging therefore floors what it sends to the target's resolution, and compares and diffs at it.
/// </summary>
/// <remarks>
/// Persisted by value on Connected System attributes; values are explicit so a new member never re-labels a stored
/// one. Ordered finest to coarsest.
/// </remarks>
public enum DateTimeResolution
{
    /// <summary>One microsecond, the finest time JIM holds.</summary>
    Microsecond = 1,

    /// <summary>Ten microseconds, for example SQL <c>datetime2(5)</c>.</summary>
    TenMicroseconds = 2,

    /// <summary>A hundred microseconds, for example SQL <c>datetime2(4)</c>.</summary>
    HundredMicroseconds = 3,

    /// <summary>One millisecond, for example SQL <c>datetime2(3)</c>.</summary>
    Millisecond = 4,

    /// <summary>Ten milliseconds, for example SQL Server's legacy <c>datetime</c> (which holds steps of a three-hundredth of a second).</summary>
    TenMilliseconds = 5,

    /// <summary>A hundred milliseconds, for example SQL <c>datetime2(1)</c>.</summary>
    HundredMilliseconds = 6,

    /// <summary>One second, for example Active Directory and Oracle <c>DATE</c>.</summary>
    Second = 7,

    /// <summary>One minute, for example SQL Server <c>smalldatetime</c>.</summary>
    Minute = 8,

    /// <summary>One day, for example a SQL <c>date</c> column.</summary>
    Day = 9
}

/// <summary>
/// What kind of object a Connector's catalogue describes.
/// </summary>
public enum ConnectorCatalogueObjectKind
{
    /// <summary>A table.</summary>
    Table,

    /// <summary>A view.</summary>
    View,

    /// <summary>A query, described by the columns it would return.</summary>
    Statement
}

/// <summary>
/// Why a Delta Synchronisation loads a multi-valued reference attribute whole rather than without its values (#2818),
/// where Drift Detection compares it. The configuration reasons are logged once per run; the per-object reasons are
/// counted on the page load's span.
/// </summary>
public enum SynchronisationValueLoadFallbackReason
{
    /// <summary>An import Attribute Flow mapping reads the attribute directly.</summary>
    ReadByImportAttributeFlow = 0,

    /// <summary>An import mapping's Expression reads the attribute, or reaches attributes by a computed name.</summary>
    ReadByImportExpression = 1,

    /// <summary>A Scoping Criterion of an import Synchronisation Rule reads the attribute.</summary>
    ReadByScopingCriterion = 2,

    /// <summary>An Object Matching Rule reads the attribute.</summary>
    ReadByObjectMatchingRule = 3,

    /// <summary>An Enforce State export mapping works the attribute out with an Expression, which reads the values held.</summary>
    ReadByDriftExpression = 4,

    /// <summary>An Enforce State export mapping generates the attribute's value (Unique Value Generation).</summary>
    ReadByGeneratedValueDrift = 5,

    /// <summary>An Enforce State export mapping exports a Metaverse attribute that does not hold references to it.</summary>
    ExpectedValuesNotReferences = 6,

    /// <summary>The object holds fewer values of the attribute than the plan's threshold.</summary>
    BelowThreshold = 7,

    /// <summary>The object is not joined to a Metaverse Object, so Drift Detection does not compare it.</summary>
    NotJoined = 8,

    /// <summary>The object is not in the Normal state (Obsolete, or awaiting provisioning).</summary>
    NotNormal = 9,

    /// <summary>Another object on the page is joined to the same Metaverse Object.</summary>
    SharesMetaverseObject = 10,

    /// <summary>A value of the attribute references an object on the same page, whose join the page can change before Drift
    /// Detection compares it.</summary>
    ReferencesObjectOnPage = 11
}

/// <summary>
/// How an export Synchronisation Rule relates to one Connected System Object.
/// </summary>
public enum ExportRuleRelationship
{
    /// <summary>
    /// The rule manages the object: it provisioned the account, or matched it on export. Only the managing rule decides
    /// whether the account exists.
    /// </summary>
    Manages = 0,

    /// <summary>
    /// The rule covers the object: the object's Metaverse Object is in the rule's scope and the rule writes attributes to
    /// it, but it does not manage the account.
    /// </summary>
    Covers = 1,

    /// <summary>
    /// The rule targets the object's Connected System and Object Type, but has neither managed nor covered the object.
    /// </summary>
    NeverCovered = 2
}
