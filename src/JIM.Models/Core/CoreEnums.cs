// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Core;

public enum AttributeDataType
{
    NotSet = 0,
    Text = 1,
    Number = 2,
    DateTime = 3,
    Binary = 4,
    Reference = 5,
    Guid = 6,
    Boolean = 7,
    LongNumber = 8,

    /// <summary>
    /// A high-precision decimal number. Maps to .NET <c>decimal</c> and PostgreSQL <c>numeric</c>.
    /// </summary>
    Decimal = 9
}

public enum AttributePlurality
{
    SingleValued = 0,
    MultiValued = 1
}

/// <summary>
/// Identifies the vocabulary a Standard Mapping's counterpart attribute name belongs to.
/// Used by the advisory Standard Mapping metadata on Metaverse Attributes; never consulted
/// by the synchronisation engine.
/// </summary>
public enum AttributeStandard
{
    NotSet = 0,

    /// <summary>
    /// SCIM 2.0 (RFC 7643) core and enterprise extension attribute names, e.g. "name.givenName".
    /// </summary>
    Scim = 1,

    /// <summary>
    /// LDAP and Active Directory attribute names, e.g. "givenName".
    /// </summary>
    Ldap = 2,

    /// <summary>
    /// JIM's own canonical vocabulary, i.e. built-in Metaverse Attribute names.
    /// </summary>
    Jim = 3
}

/// <summary>
/// Indicates whether an attribute can be written to in the Connected System.
/// Attributes may be read-only due to being system-managed, constructed (computed),
/// or back-link attributes that can only be modified from the forward-link side.
/// </summary>
public enum AttributeWritability
{
    /// <summary>
    /// The attribute can be read and written by clients.
    /// </summary>
    Writable = 0,

    /// <summary>
    /// The attribute is read-only and cannot be written to.
    /// It may still be useful for import (e.g. whenCreated, objectSid).
    /// </summary>
    ReadOnly = 1,

    /// <summary>
    /// The attribute may be written only as part of creating the object, and must never be written by a
    /// subsequent update. An export Attribute Flow may target it: the value is included in a Create
    /// Pending Export, and is excluded from every Update Pending Export even when the source value has
    /// since changed.
    /// <para>
    /// This state exists for attributes that identify the object to the Connected System, where rewriting
    /// the value would sever the link between the Connected System Object and the thing it represents. A
    /// relational table's primary key is the canonical case: JIM must supply it when it inserts the row,
    /// and must never update it afterwards. A directory's relative distinguished name is the same shape,
    /// being changed by a rename operation rather than by an ordinary attribute write.
    /// </para>
    /// </summary>
    WritableOnCreate = 2
}

public enum MetaverseObjectStatus
{
    Normal = 0,
    Obsolete = 1
}


/// <summary>
/// What kind of source set a Metaverse Object attribute value (#2472). Recorded on the value itself, and copied to
/// its change history, so the value's origin can be shown whether or not a Synchronisation Rule contributed it.
/// Null on a value means no source was recorded (it pre-dates this, or a writer does not record one).
/// </summary>
public enum ValueContributorKind
{
    /// <summary>A Connected System contributed the value through an import Synchronisation Rule.</summary>
    SynchronisationRule = 1,

    /// <summary>A claim in a sign-in token supplied the value; the claim's type is recorded beside it.</summary>
    SignInClaim = 2,

    /// <summary>JIM set the value itself, as a fixed value rather than one read from anywhere.</summary>
    System = 3,

    /// <summary>A person set the value directly (internal Metaverse Object management, #614). Not produced until #614 lands.</summary>
    Person = 4
}

public enum MetaverseObjectChangeInitiatorType
{
    NotSet = 0,
    User = 1,
    WorkflowInstance = 2,
    GroupMembershipRuleEvaluation = 3,
    SynchronisationRule = 4,
    ExampleData = 5,
    System = 6
}

/// <summary>
/// Determines when a Metaverse Object should be deleted.
/// </summary>
public enum MetaverseObjectDeletionRule
{
    /// <summary>
    /// The MVO will never be automatically deleted. Manual deletion is required.
    /// </summary>
    Manual = 0,

    /// <summary>
    /// The MVO will be deleted when the last Connected System Object is disconnected.
    /// If a grace period is configured on the MetaverseObjectType, deletion will be scheduled for after that period.
    /// </summary>
    WhenLastConnectorDisconnected = 1,

    /// <summary>
    /// The MVO will be deleted when ANY of the specified authoritative sources (DeletionTriggerConnectedSystemIds) disconnect.
    /// Requires at least one Connected System to be specified in the MetaverseObjectType.DeletionTriggerConnectedSystemIds list.
    /// If a grace period is configured on the MetaverseObjectType, deletion will be scheduled for after that period.
    /// </summary>
    WhenAuthoritativeSourceDisconnected = 2
}

/// <summary>
/// For the WhenAuthoritativeSourceDisconnected deletion rule: determines whether any one selected
/// authoritative source disconnecting triggers Metaverse Object deletion, or whether every selected
/// source must disconnect first (#119).
/// </summary>
public enum AuthoritativeSourceTriggerMode
{
    /// <summary>
    /// Delete when any one of the selected sources disconnects, even if others remain connected.
    /// Value 0 matches pre-existing rows, which read the added column's default and so keep the
    /// behaviour they were configured with before trigger modes existed (#115).
    /// </summary>
    SpecificSourcesDisconnect = 0,

    /// <summary>
    /// Delete only once no selected source retains a joined Connected System Object.
    /// Non-source connectors (targets) do not block deletion. The default for newly configured
    /// object types (via the MetaverseObjectType property initialiser).
    /// </summary>
    AllSourcesDisconnect = 1
}

/// <summary>
/// Tracks how a Metaverse Object was created - determines deletion rule applicability.
/// </summary>
public enum MetaverseObjectOrigin
{
    /// <summary>
    /// MVO was projected from a Connected System Object.
    /// Subject to automatic deletion rules when configured.
    /// </summary>
    Projected = 0,

    /// <summary>
    /// MVO was created directly in JIM (e.g., admin accounts, service accounts).
    /// NOT subject to automatic deletion when connectors disconnect.
    /// </summary>
    Internal = 1
}

/// <summary>
/// Action to take when an MVO falls out of an export Synchronisation Rule's scope.
/// </summary>
public enum OutboundDeprovisionAction
{
    /// <summary>
    /// Break the join, mark CSO as disconnected/unmanaged.
    /// CSO remains in the Connected System but JIM no longer manages it.
    /// </summary>
    Disconnect = 0,

    /// <summary>
    /// Break the join AND delete the CSO from the Connected System.
    /// </summary>
    Delete = 1,

    /// <summary>
    /// Disable the account in the Connected System, then break the join. The account stays, unable to sign in, for
    /// audit or a rehire, whom an Object Matching Rule rejoins and the Account Enabled flow re-enables. Only offered
    /// where the Connector can disable (<see cref="Interfaces.IConnectorCapabilities.SupportsDisable"/>).
    /// </summary>
    Disable = 2
}

/// <summary>
/// Action to take when a CSO falls out of an import Synchronisation Rule's scope.
/// </summary>
public enum InboundOutOfScopeAction
{
    /// <summary>
    /// Keep the join intact even though CSO no longer matches scope.
    /// Useful for "once managed, always managed" scenarios.
    /// </summary>
    RemainJoined = 0,

    /// <summary>
    /// Break the join (disconnect CSO from MVO).
    /// CSO marked Obsolete, MVO deletion rules may then trigger.
    /// </summary>
    Disconnect = 1
}

/// <summary>
/// What an export Synchronisation Rule does with the values it wrote to an account when a Metaverse Object leaves its scope
/// and the account stays, because another export rule manages it or takes it over, or it was joined on import.
/// </summary>
/// <remarks>#2826. Deprovisioning the account itself is the managing rule's Deprovisioning Action, not this.</remarks>
public enum OutboundOutOfScopeAction
{
    /// <summary>
    /// Clear the attributes the rule wrote, except one another rule covering the account still writes, or one that names
    /// or anchors the account, is written only on create, or is Initial Export Only. The default.
    /// </summary>
    RecallValues = 0,

    /// <summary>
    /// Leave the values the rule wrote as they are; JIM no longer manages them.
    /// </summary>
    LeaveValues = 1
}

/// <summary>
/// Specifies how a trusted certificate was added to the certificate store.
/// </summary>
public enum CertificateSourceType
{
    /// <summary>
    /// Certificate was uploaded and stored in the database.
    /// </summary>
    Uploaded = 0,

    /// <summary>
    /// Certificate is referenced by file path in the connector-files mount.
    /// </summary>
    FilePath = 1
}

/// <summary>
/// What a certificate in the JIM certificate store vouches for. A certificate can be trusted for either purpose or
/// both, and the two never stand in for each other.
/// </summary>
[Flags]
public enum CertificateTrustPurpose
{
    /// <summary>
    /// Trusted for nothing. Not a valid stored value; a certificate must be trusted for at least one purpose.
    /// </summary>
    None = 0,

    /// <summary>
    /// Connectors trust servers whose certificate chains to this one (LDAPS, HTTPS, SQL Server TLS).
    /// </summary>
    Connectors = 1,

    /// <summary>
    /// JIM trusts the identity provider it signs people in through when its certificate chains to this one.
    /// </summary>
    SignIn = 2
}

/// <summary>
/// How a server's TLS certificate was judged against the operating system's trust and the JIM certificate store.
/// </summary>
public enum CertificateStoreTrustOutcome
{
    /// <summary>
    /// The operating system trusts the chain; the JIM certificate store was not needed.
    /// </summary>
    TrustedByOperatingSystem = 0,

    /// <summary>
    /// The operating system does not trust the chain, but a certificate in the JIM certificate store vouches for it.
    /// </summary>
    TrustedByJimCertificateStore = 1,

    /// <summary>
    /// Nothing vouches for the chain, or it is invalid (expired, badly signed).
    /// </summary>
    Untrusted = 2,

    /// <summary>
    /// The certificate does not name the server JIM connected to. Never waived, whatever the store holds.
    /// </summary>
    NameMismatch = 3,

    /// <summary>
    /// The server presented no certificate.
    /// </summary>
    NoCertificate = 4
}

/// <summary>
/// Which kind of fingerprint a value identifying a certificate is, recognised by its length once separators are
/// removed.
/// </summary>
public enum CertificateFingerprintKind
{
    /// <summary>
    /// Not a fingerprint JIM recognises: neither 40 nor 64 hexadecimal characters.
    /// </summary>
    Unrecognised = 0,

    /// <summary>
    /// A SHA-1 thumbprint: 40 hexadecimal characters.
    /// </summary>
    Sha1 = 1,

    /// <summary>
    /// A SHA-256 fingerprint: 64 hexadecimal characters.
    /// </summary>
    Sha256 = 2
}

/// <summary>
/// Categories for service settings in the admin UI.
/// </summary>
public enum ServiceSettingCategory
{
    /// <summary>
    /// Single Sign-On related settings.
    /// </summary>
    SSO = 0,

    /// <summary>
    /// Synchronisation and connector settings.
    /// </summary>
    Synchronisation = 1,

    /// <summary>
    /// Maintenance and operational settings.
    /// </summary>
    Maintenance = 2,

    /// <summary>
    /// History and audit retention settings.
    /// </summary>
    History = 3,

    /// <summary>
    /// Security and encryption settings.
    /// </summary>
    Security = 4,

    /// <summary>
    /// User interface settings.
    /// </summary>
    UI = 5,

    /// <summary>
    /// Instance identity settings (Service Name, Service ID).
    /// Used by administrators to tell JIM instances apart.
    /// </summary>
    Instance = 6,

    /// <summary>
    /// Feature flags (#1781). Each flag is a <see cref="ServiceSetting"/> row in this category, one per entry in
    /// <see cref="FeatureFlagCatalogue"/>. Never surfaced through the generic Service Settings list, REST or
    /// PowerShell cmdlets; flags change only through the feature-flag surfaces (<c>FeatureFlagServer</c>,
    /// <c>api/v1/features</c>, <c>Get-JIMFeature</c>/<c>Enable-JIMFeature</c>/<c>Disable-JIMFeature</c>), which
    /// enforce the Preview/InDevelopment tier rules.
    /// </summary>
    FeatureFlags = 7
}

/// <summary>
/// Data types for service settings.
/// </summary>
public enum ServiceSettingValueType
{
    /// <summary>
    /// Plain text string value.
    /// </summary>
    String = 0,

    /// <summary>
    /// Boolean true/false value.
    /// </summary>
    Boolean = 1,

    /// <summary>
    /// Integer numeric value.
    /// </summary>
    Integer = 2,

    /// <summary>
    /// Time span duration value.
    /// </summary>
    TimeSpan = 3,

    /// <summary>
    /// Enumeration value - requires EnumTypeName to be set.
    /// </summary>
    Enum = 4,

    /// <summary>
    /// Encrypted string value for secrets (passwords, API keys, etc.).
    /// Values are encrypted at rest using ASP.NET Core Data Protection.
    /// </summary>
    StringEncrypted = 5,

    /// <summary>
    /// GUID value. Stored as a string in standard GUID format.
    /// Typically used for read-only, auto-generated identifiers.
    /// </summary>
    Guid = 6
}

/// <summary>
/// Determines how JIM handles Run Profile execution when no partitions/containers are selected.
/// </summary>
public enum PartitionValidationMode
{
    /// <summary>
    /// Execution is blocked with an error. The Run Profile will not execute.
    /// This is the default and recommended setting.
    /// </summary>
    Error = 0,

    /// <summary>
    /// A warning is returned but execution proceeds (may return 0 objects).
    /// </summary>
    Warning = 1
}

/// <summary>
/// Controls how much attribute data is loaded when fetching a Metaverse Object.
/// Used to optimise queries for different consumers (worker vs. web/API).
/// </summary>
public enum MvoAttributeLoadStrategy
{
    /// <summary>
    /// Loads all SVA values normally. For MVA attributes, loads first N values (capped)
    /// and returns total count per attribute. Used by the web detail page and API.
    /// </summary>
    CappedMva = 1
}

/// <summary>
/// Provides a hint to the UI on how to render a metaverse attribute's values.
/// This is a schema-level hint stored on <see cref="MetaverseAttribute"/>, not on individual values.
/// The hint drives the display shape (table, chips, list); the CRUD mode (read-only vs editable)
/// is determined separately at runtime by the user's permissions.
/// </summary>
public enum AttributeRenderingHint
{
    /// <summary>
    /// Default rendering. Single-valued attributes use a labelled field display.
    /// Multi-valued attributes auto-decide based on value count: 10 or fewer renders as
    /// a chip set, more than 10 renders as a table.
    /// </summary>
    Default = 0,

    /// <summary>
    /// Always render as a searchable, paginated table.
    /// Suitable for large reference-type multi-valued attributes like Static Members and Owners.
    /// </summary>
    Table = 1,

    /// <summary>
    /// Always render as a horizontal chip set.
    /// Suitable for short-value multi-valued attributes like phone numbers.
    /// </summary>
    ChipSet = 2,

    /// <summary>
    /// Always render as a vertical list.
    /// Suitable for long or variable-length multi-valued attributes like Proxy Addresses and URLs.
    /// </summary>
    List = 3
}

/// <summary>
/// How a multi-valued Metaverse attribute combines the values of the import Synchronisation Rules that contribute to it
/// (#3059). Stored on <see cref="MetaverseAttribute"/>; the same mode applies on every Metaverse Object Type that uses
/// the attribute.
/// </summary>
public enum AttributeContributionMode
{
    /// <summary>
    /// The highest-priority applicable contributor supplies the whole value set; the others are ignored. The only mode
    /// for single-valued attributes, and the default.
    /// </summary>
    Priority = 0,

    /// <summary>
    /// Every value a contributor supplies is added and kept. Synchronisation never removes a value, whatever happens to
    /// the contributor; only an administrator can. Not available for Reference attributes, because a reference cannot
    /// outlive the Metaverse Object it points to.
    /// </summary>
    Accumulate = 1,

    /// <summary>
    /// Every applicable contributor adds its values, and a value is removed only when no contributor still supplies it.
    /// Not available for Reference attributes.
    /// </summary>
    Merge = 2
}

/// <summary>
/// What became of a request to remove values from an Accumulate attribute by hand (#3059).
/// </summary>
public enum AttributeValueRemovalOutcome
{
    /// <summary>The values were removed, and the removal recorded.</summary>
    Removed = 0,

    /// <summary>The attribute is not in Accumulate mode, or is not one of the object's; nothing was removed.</summary>
    NotAccumulate = 1,

    /// <summary>A named value is not held by the object, or no value was named; nothing was removed.</summary>
    ValueNotHeld = 2,

    /// <summary>A Synchronisation Rule still supplies a named value, so the next synchronisation would add it back;
    /// nothing was removed.</summary>
    SuppliedByContributor = 3,

    /// <summary>Whether a Synchronisation Rule still supplies a named value cannot be decided (its scope or an expression
    /// could not be evaluated); nothing was removed.</summary>
    SupplyUndecidable = 4
}
