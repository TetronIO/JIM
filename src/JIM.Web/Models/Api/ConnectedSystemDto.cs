// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities.DTOs;
using JIM.Models.Core;
using JIM.Models.Logic.DTOs;
using JIM.Models.Staging;
using JIM.Models.Staging.DTOs;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Utilities;

namespace JIM.Web.Models.Api;

/// <summary>
/// Detailed API representation of a ConnectedSystem.
/// </summary>
public class ConnectedSystemDetailDto
{
    /// <summary>
    /// The ID of the Connected System.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// The name of the Connected System.
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// What the Connected System is for, for administrators; null when none is given.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// When the Connected System was created (UTC).
    /// </summary>
    public DateTime Created { get; set; }

    /// <summary>
    /// When the Connected System was last changed (UTC); null if it never has been.
    /// </summary>
    public DateTime? LastUpdated { get; set; }

    /// <summary>
    /// Whether the Connected System takes part in synchronisation: Active, Disabled, or Deleting while a deletion
    /// is under way.
    /// </summary>
    public ConnectedSystemStatus Status { get; set; }

    /// <summary>
    /// Whether the Connector has validated the Connected System's current settings. False on a new Connected
    /// System, and again after any setting changes, until they are validated.
    /// </summary>
    public bool SettingValuesValid { get; set; }

    /// <summary>
    /// The Connector the Connected System uses.
    /// </summary>
    public ConnectorReferenceDto Connector { get; set; } = null!;

    /// <summary>
    /// The Connected System's Object Types, from its imported schema.
    /// </summary>
    public List<ConnectedSystemObjectTypeDto> ObjectTypes { get; set; } = new();

    /// <summary>
    /// How many Connected System Objects the Connected System holds.
    /// </summary>
    public int ObjectCount { get; set; }

    /// <summary>
    /// How many Pending Exports are waiting to be exported to the Connected System.
    /// </summary>
    public int PendingExportCount { get; set; }

    /// <summary>
    /// How many export batches run at once, where the Connector supports exporting in parallel; null or 1 exports
    /// one batch at a time.
    /// </summary>
    public int? MaxExportParallelism { get; set; }

    /// <summary>
    /// How long an account provisioned into this Connected System stays owed an initial password before JIM
    /// records an expiry and stops trying. Null means JIM's default of seven days, and is reported as null rather
    /// than as the default so a caller can tell a system configured to seven days from one never configured.
    /// </summary>
    public TimeSpan? InitialPasswordTimeToLive { get; set; }

    /// <summary>
    /// Whether JIM refuses to send a password to this Connected System over a connection it cannot confirm is
    /// encrypted. Governs every password JIM sends here: the initial password on an account it provisions, one an
    /// administrator sets by hand, and a synchronised password change.
    /// </summary>
    public bool RequireSecureTransport { get; set; }

    /// <summary>
    /// How an imported reference value that cannot be resolved to a Connected System Object is treated. The
    /// default, Error, fails the object; Warn records an Activity warning instead; Ignore records neither, while
    /// still logging the occurrence.
    /// </summary>
    public UnresolvedReferenceHandling UnresolvedReferenceHandling { get; set; }

    /// <summary>
    /// Whether the configuration has changed in a way that needs a Full Synchronisation to take effect. Null on the
    /// create and update responses, which describe the write that just happened rather than the system's readiness.
    /// </summary>
    public ConfigurationDriftDto? ConfigurationDrift { get; set; }

    /// <summary>
    /// When a stranded-value sweep was armed by a Connector Space clear, or null when no sweep is armed.
    /// The sweep runs at the first Full Synchronisation of this Connected System after
    /// LastSuccessfulFullImportCompletedAt is later than this timestamp; until then it stays
    /// armed and a Full Synchronisation does nothing beyond ordinary synchronisation.
    /// </summary>
    public DateTime? StrandedValueSweepArmedAt { get; set; }

    /// <summary>
    /// When the most recent Full Import of this Connected System completed successfully, or null if none
    /// ever has. An import that completed with object-level errors does not count.
    /// </summary>
    public DateTime? LastSuccessfulFullImportCompletedAt { get; set; }

    /// <summary>
    /// When an import that stopped part-way began saving what it read, or null. While set, Full and Delta
    /// Synchronisation of this Connected System are refused until a Full Import of it completes.
    /// </summary>
    /// <remarks>
    /// #2521. Set by every import before its first write and cleared when it completes; one an earlier stopped import left
    /// is cleared only by a completed import that read every object with no Partition scope, or by clearing the Connector
    /// Space. Deliberately read-only on every surface.
    /// </remarks>
    public DateTime? ImportIncompleteSince { get; set; }

    /// <summary>
    /// On the response to an import-schema call that disabled or removed its dependents only: the
    /// Metaverse-Derived Attribute Flows, on any Connected System, that disabling or removing those Synchronisation
    /// Rules and mappings left with a missing input (an attribute they read lost its last enabled contributor). The
    /// refresh went ahead regardless; each flow's Missing Input Behaviour now decides what it contributes. Always
    /// present; empty on every other response.
    /// </summary>
    public List<DependentDerivedFlow> DependentDerivedFlows { get; set; } = new();

    /// <summary>
    /// The Connector settings and the values they hold, in the order the Connected System's settings show them. An
    /// encrypted setting reports only whether a value is held.
    /// </summary>
    public List<ConnectedSystemSettingValueDto> SettingValues { get; set; } = new();

    /// <summary>
    /// Creates a detailed DTO from a ConnectedSystem entity.
    /// </summary>
    /// <param name="entity">The Connected System entity.</param>
    /// <param name="pendingExportCount">
    /// Pre-computed Pending Export count. Required because GetConnectedSystemAsync
    /// does not load the PendingExports navigation property (too expensive).
    /// </param>
    /// <param name="objectCount">
    /// Pre-computed Connected System Object count. Required because GetConnectedSystemAsync
    /// does not load the Objects navigation property (it can be very large).
    /// </param>
    /// <param name="configurationDrift">
    /// Pre-computed configuration drift status, or null to omit it (create and update responses do not carry it).
    /// </param>
    public static ConnectedSystemDetailDto FromEntity(ConnectedSystem entity, int pendingExportCount = 0, int objectCount = 0,
        ConfigurationDriftStatus? configurationDrift = null)
    {
        return new ConnectedSystemDetailDto
        {
            ConfigurationDrift = configurationDrift == null ? null : ConfigurationDriftDto.FromStatus(configurationDrift),
            StrandedValueSweepArmedAt = entity.StrandedValueSweepArmedAt,
            LastSuccessfulFullImportCompletedAt = entity.LastSuccessfulFullImportCompletedAt,
            ImportIncompleteSince = entity.ImportIncompleteSince,
            Id = entity.Id,
            Name = entity.Name,
            Description = entity.Description,
            Created = entity.Created,
            LastUpdated = entity.LastUpdated,
            Status = entity.Status,
            SettingValuesValid = entity.SettingValuesValid,
            MaxExportParallelism = entity.MaxExportParallelism,
            InitialPasswordTimeToLive = entity.InitialPasswordTimeToLive,
            RequireSecureTransport = entity.RequireSecureTransport,
            UnresolvedReferenceHandling = entity.UnresolvedReferenceHandling,
            Connector = new ConnectorReferenceDto
            {
                Id = entity.ConnectorDefinition?.Id ?? 0,
                Name = entity.ConnectorDefinition?.Name ?? string.Empty
            },
            ObjectTypes = MapObjectTypes(entity.ObjectTypes),
            ObjectCount = objectCount,
            PendingExportCount = pendingExportCount,
            SettingValues = (entity.SettingValues ?? [])
                .Where(v => v.Setting != null)
                .OrderBy(v => v.Setting.DisplayOrder).ThenBy(v => v.Setting.Id)
                .Select(ConnectedSystemSettingValueDto.FromEntity)
                .OfType<ConnectedSystemSettingValueDto>()
                .ToList()
        };
    }

    /// <summary>
    /// Maps the Object Types with their sibling names in hand, so a Reference attribute's declared target
    /// (#1285) resolves to a name without the entity graph carrying a ReferencedObjectType navigation.
    /// </summary>
    private static List<ConnectedSystemObjectTypeDto> MapObjectTypes(List<ConnectedSystemObjectType>? objectTypes)
    {
        if (objectTypes == null)
            return new();

        var objectTypeNamesById = objectTypes.ToDictionary(ot => ot.Id, ot => ot.Name);
        return objectTypes.Select(ot => ConnectedSystemObjectTypeDto.FromEntity(ot, objectTypeNamesById)).ToList();
    }
}

/// <summary>
/// Lightweight reference to a ConnectorDefinition.
/// </summary>
public class ConnectorReferenceDto
{
    public int Id { get; set; }
    public string Name { get; set; } = null!;
}

/// <summary>
/// API representation of a ConnectedSystemObjectType.
/// </summary>
public class ConnectedSystemObjectTypeDto
{
    /// <summary>
    /// The ID of the Object Type.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// The name of the Object Type, as the Connected System calls it.
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// When JIM first imported the Object Type (UTC).
    /// </summary>
    public DateTime Created { get; set; }

    /// <summary>
    /// Whether JIM manages objects of this type; objects of an unselected type are not imported.
    /// </summary>
    public bool Selected { get; set; }

    /// <summary>
    /// Whether the Metaverse attribute values a Connected System Object of this type contributed are recalled when
    /// the object is deleted from the Connected System. True by default.
    /// </summary>
    public bool RemoveContributedAttributesOnObsoletion { get; set; }

    /// <summary>
    /// How many attributes the Object Type has.
    /// </summary>
    public int AttributeCount { get; set; }

    /// <summary>
    /// How the Connected System classified this object type, as open key/value tags. A directory connector reports
    /// the class kind (structural, auxiliary, abstract) and, for classes the directory keeps for its own
    /// configuration or operation, a visibility of "internal". An object type carrying no tags is unclassified,
    /// which means "show it".
    /// </summary>
    public List<ConnectedSystemObjectTypeTagDto> Tags { get; set; } = [];

    /// <summary>
    /// Whether the Connected System reported this object type as one it uses internally. Derived from
    /// Tags, and offered here so callers can filter on it without matching tag strings themselves.
    /// The portal hides these object types by default.
    /// </summary>
    public bool IsInternal { get; set; }

    /// <summary>
    /// Whether the Connected System classified this object type as an auxiliary class: one that augments another
    /// rather than standing alone. Derived from Tags, and offered here so callers need not match tag
    /// strings themselves.
    /// </summary>
    public bool IsAuxiliary { get; set; }

    /// <summary>
    /// Whether the Connected System hands this object type's class membership to JIM to compose, which is what
    /// makes merging an auxiliary class into it mean anything. False for Active Directory, which resolves its own
    /// auxiliary classes into each structural class.
    /// </summary>
    public bool ManagesClassMembership { get; set; }

    /// <summary>
    /// The auxiliary classes an administrator has merged into this Object Type, as their own Object Type IDs.
    /// </summary>
    public List<int> MergedAuxiliaryClassObjectTypeIds { get; set; } = [];

    /// <summary>
    /// For an auxiliary object type, the structural object type JIM writes alongside it when creating an object,
    /// or null when none has been named and JIM therefore cannot create one.
    /// </summary>
    public int? StructuralCarrierObjectTypeId { get; set; }

    /// <summary>
    /// The Object Type's attributes; null when the response does not include them.
    /// </summary>
    public List<ConnectedSystemAttributeDto>? Attributes { get; set; }

    public static ConnectedSystemObjectTypeDto FromEntity(ConnectedSystemObjectType entity, IReadOnlyDictionary<int, string>? objectTypeNamesById = null)
    {
        return new ConnectedSystemObjectTypeDto
        {
            Id = entity.Id,
            Name = entity.Name,
            Created = entity.Created,
            Selected = entity.Selected,
            RemoveContributedAttributesOnObsoletion = entity.RemoveContributedAttributesOnObsoletion,
            AttributeCount = entity.Attributes?.Count ?? 0,
            Tags = entity.Tags
                .Select(tag => new ConnectedSystemObjectTypeTagDto { Key = tag.Key, Value = tag.Value })
                .ToList(),
            IsInternal = entity.IsInternal(),
            IsAuxiliary = entity.IsAuxiliary(),
            ManagesClassMembership = entity.ManagesClassMembership(),
            MergedAuxiliaryClassObjectTypeIds = entity.Extensions
                .Select(extension => extension.ExtensionObjectTypeId)
                .Order()
                .ToList(),
            StructuralCarrierObjectTypeId = entity.StructuralCarrierObjectTypeId,
            Attributes = entity.Attributes?
                .Select(attribute => ConnectedSystemAttributeDto.FromEntity(attribute, objectTypeNamesById))
                .ToList()
        };
    }
}

/// <summary>
/// API representation of an auxiliary class offered against a structural Connected System Object Type.
/// </summary>
public class AuxiliaryClassOfferDto
{
    /// <summary>
    /// The auxiliary class's own Connected System Object Type id, which is what merging is set by.
    /// </summary>
    public int ObjectTypeId { get; set; }

    /// <summary>
    /// The name of the auxiliary class.
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// Whether this class is currently merged into the object type the offers were requested for.
    /// </summary>
    public bool Merged { get; set; }

    /// <summary>
    /// How many attributes merging this class would contribute.
    /// </summary>
    public int ContributedAttributeCount { get; set; }

    /// <summary>
    /// The attributes merging this class would contribute, ordered by name and excluding any the Object Type
    /// already carries.
    /// </summary>
    /// <remarks>
    /// A count alone cannot inform the choice: an administrator merges a class for particular attributes, and needs
    /// to see them before deciding.
    /// </remarks>
    public List<AuxiliaryClassAttributeDto> ContributedAttributes { get; set; } = [];

    /// <summary>
    /// Whether the Connected System itself says this class may attach, i.e. an RFC 4512 DIT Content Rule names it.
    /// Most directories publish no such statement, so its absence says nothing.
    /// </summary>
    public bool PermittedByTheConnectedSystem { get; set; }

    /// <summary>
    /// How many of the entries the last discovery run read were carrying this class, or null when no run has
    /// observed it. Read against that run's scope: a quick sample counts within the sample, not the population.
    /// </summary>
    public int? EntriesObservedOn { get; set; }

    /// <summary>
    /// Whether anything suggests this class, as opposed to it merely being defined in the schema.
    /// </summary>
    public bool IsSuggested { get; set; }

    public static AuxiliaryClassOfferDto FromEntity(AuxiliaryClassOffer offer)
    {
        return new AuxiliaryClassOfferDto
        {
            ObjectTypeId = offer.ObjectType.Id,
            Name = offer.ObjectType.Name,
            Merged = offer.Merged,
            ContributedAttributeCount = offer.ContributedAttributeCount,
            ContributedAttributes = offer.ContributedAttributes.Select(AuxiliaryClassAttributeDto.FromEntity).ToList(),
            PermittedByTheConnectedSystem = offer.PermittedByTheConnectedSystem,
            EntriesObservedOn = offer.EntriesObservedOn,
            IsSuggested = offer.IsSuggested
        };
    }
}

/// <summary>
/// One attribute an auxiliary class would contribute if merged: enough to decide whether the class is wanted,
/// without the selection and identity fields that only mean something once it is.
/// </summary>
public class AuxiliaryClassAttributeDto
{
    public string Name { get; set; } = null!;

    /// <summary>
    /// The JIM data type, as the enum name.
    /// </summary>
    public string Type { get; set; } = null!;

    /// <summary>
    /// <c>SingleValued</c> or <c>MultiValued</c>.
    /// </summary>
    public string AttributePlurality { get; set; } = null!;

    /// <summary>
    /// Whether the class's schema demands it (an RFC 4512 MUST). JIM refuses an export that would add a class
    /// whose required attributes have no value, so this is what to check when deciding which of them to flow.
    /// </summary>
    public bool Required { get; set; }

    /// <summary>
    /// Whether JIM treats the attribute as credential-bearing. A credential attribute can never be selected,
    /// however the class is merged; passwords travel by the password channel instead.
    /// </summary>
    public bool IsCredential { get; set; }

    public static AuxiliaryClassAttributeDto FromEntity(ConnectedSystemObjectTypeAttribute attribute)
    {
        return new AuxiliaryClassAttributeDto
        {
            Name = attribute.Name,
            Type = attribute.Type.ToString(),
            AttributePlurality = attribute.AttributePlurality.ToString(),
            Required = attribute.Required,
            IsCredential = CredentialAttributes.IsCredentialAttribute(attribute.Name)
        };
    }
}

/// <summary>
/// API representation of an auxiliary class discovery run: JIM reading a Connected System's entries to find which
/// auxiliary classes they actually carry.
/// </summary>
public class AuxiliaryClassDiscoveryRunDto
{
    /// <summary>
    /// The ID of the discovery run.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// How much the run reads: QuickSample reads up to SampleSizePerObjectType entries per Object Type, which finds
    /// the classes a population uses consistently but cannot prove one unused; FullScan reads every entry in scope.
    /// </summary>
    public AuxiliaryClassDiscoveryScope Scope { get; set; }

    /// <summary>
    /// How many entries per Object Type a quick sample read. Null for a full scan, which has no per-type limit.
    /// </summary>
    public int? SampleSizePerObjectType { get; set; }

    /// <summary>
    /// Where the run has got to: InProgress, Complete, Cancelled or Failed. The results of a run that is not
    /// Complete are partial.
    /// </summary>
    public AuxiliaryClassDiscoveryStatus Status { get; set; }

    /// <summary>
    /// When the run started (UTC).
    /// </summary>
    public DateTime Started { get; set; }

    /// <summary>
    /// When the run stopped, however it stopped. Null while it is still going.
    /// </summary>
    public DateTime? Completed { get; set; }

    /// <summary>
    /// How many entries were read. Meaningful on a cancelled or failed run too, as it says how much of the
    /// population the partial results cover.
    /// </summary>
    public int EntriesRead { get; set; }

    /// <summary>
    /// The Activity carrying the run's progress, cancellation and errors.
    /// </summary>
    public Guid? ActivityId { get; set; }

    /// <summary>
    /// The name of whoever started the run.
    /// </summary>
    public string? InitiatedByName { get; set; }

    /// <summary>
    /// Why the run failed, when its status is Failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Each auxiliary class the run found, by Object Type, with how many entries carry it.
    /// </summary>
    public List<AuxiliaryClassDiscoveryResultDto> Results { get; set; } = [];

    public static AuxiliaryClassDiscoveryRunDto FromEntity(AuxiliaryClassDiscoveryRun entity)
    {
        return new AuxiliaryClassDiscoveryRunDto
        {
            Id = entity.Id,
            Scope = entity.Scope,
            SampleSizePerObjectType = entity.SampleSizePerObjectType,
            Status = entity.Status,
            Started = entity.Started,
            Completed = entity.Completed,
            EntriesRead = entity.EntriesRead,
            ActivityId = entity.ActivityId,
            InitiatedByName = entity.InitiatedByName,
            ErrorMessage = entity.ErrorMessage,
            Results = entity.Results
                .Select(AuxiliaryClassDiscoveryResultDto.FromEntity)
                .ToList()
        };
    }
}

/// <summary>
/// API representation of one auxiliary class a discovery run observed on one Object Type's entries.
/// </summary>
public class AuxiliaryClassDiscoveryResultDto
{
    public int StructuralObjectTypeId { get; set; }
    public string AuxiliaryClassName { get; set; } = null!;
    public int EntryCount { get; set; }

    public static AuxiliaryClassDiscoveryResultDto FromEntity(AuxiliaryClassDiscoveryResult entity)
    {
        return new AuxiliaryClassDiscoveryResultDto
        {
            StructuralObjectTypeId = entity.StructuralObjectTypeId,
            AuxiliaryClassName = entity.AuxiliaryClassName,
            EntryCount = entity.EntryCount
        };
    }
}

/// <summary>
/// API representation of a classification tag on a ConnectedSystemObjectType.
/// </summary>
public class ConnectedSystemObjectTypeTagDto
{
    public string Key { get; set; } = null!;
    public string Value { get; set; } = null!;
}

/// <summary>
/// API representation of a ConnectedSystemObjectTypeAttribute.
/// </summary>
public class ConnectedSystemAttributeDto
{
    /// <summary>
    /// The ID of the attribute.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// The name of the attribute, as the Connected System calls it.
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// The Connected System's description of the attribute; null when it gives none.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// On a Connected System whose classes inherit, such as an LDAP directory, the class the attribute comes from;
    /// null elsewhere.
    /// </summary>
    public string? ClassName { get; set; }

    /// <summary>
    /// When JIM first imported the attribute (UTC).
    /// </summary>
    public DateTime Created { get; set; }

    /// <summary>
    /// The type of value the attribute holds, such as Text, Number or Reference.
    /// </summary>
    public string Type { get; set; } = null!;

    /// <summary>
    /// Whether Type was chosen by an administrator rather than inferred by schema discovery.
    /// A chosen type is left alone by a schema refresh; an inferred one is restated from the Connector.
    /// </summary>
    public bool TypeSetByAdministrator { get; set; }

    /// <summary>
    /// Whether the attribute holds one value (SingleValued) or several (MultiValued).
    /// </summary>
    public string AttributePlurality { get; set; } = null!;

    /// <summary>
    /// Whether AttributePlurality was set by an administrator rather than discovered. A schema refresh keeps a
    /// plurality an administrator set, and restates a discovered one.
    /// </summary>
    public bool PluralitySetByAdministrator { get; set; }

    /// <summary>
    /// Whether the attribute's values are case-exact: when JIM asks whether two values identify the same thing,
    /// <c>JBloggs</c> and <c>jbloggs</c> are different values. False means they are the same value. Only Text
    /// attributes carry the declaration.
    /// </summary>
    public bool CaseExact { get; set; }

    /// <summary>
    /// Whether an administrator set the case-exact declaration, rather than it being discovered from the Connected
    /// System's schema. A schema refresh keeps an administrator's declaration and restates a discovered one.
    /// </summary>
    public bool CaseExactSetByAdministrator { get; set; }

    /// <summary>
    /// For a DateTime attribute, the finest step of time the Connected System holds its values to: Microsecond,
    /// TenMicroseconds, HundredMicroseconds, Millisecond, TenMilliseconds, HundredMilliseconds, Second, Minute or Day. JIM
    /// sends each date floored to it, and compares at it. Null for any other type, and for a date attribute discovered
    /// before resolutions were recorded, which JIM treats as Microsecond until the schema is refreshed.
    /// </summary>
    public string? DateTimeResolution { get; set; }

    /// <summary>
    /// Whether an administrator set the resolution, rather than it being discovered from the Connected System's schema.
    /// A schema refresh keeps an administrator's resolution and restates a discovered one.
    /// </summary>
    public bool DateTimeResolutionSetByAdministrator { get; set; }

    /// <summary>
    /// Whether JIM imports and exports the attribute.
    /// </summary>
    public bool Selected { get; set; }

    /// <summary>
    /// Whether the attribute uniquely and permanently identifies an object of this type in the Connected System.
    /// </summary>
    public bool IsExternalId { get; set; }

    /// <summary>
    /// Whether the Connected System also identifies an object of this type by the attribute, as an LDAP directory
    /// does by distinguished name.
    /// </summary>
    public bool IsSecondaryExternalId { get; set; }

    /// <summary>
    /// Whether the Connected System's schema requires this attribute for its class (an RFC 4512 MUST).
    /// JIM refuses an export that would add a class whose required attributes have no value (#492).
    /// </summary>
    /// <remarks>Read-only: discovered from the Connected System's schema, never set through this API.</remarks>
    public bool Required { get; set; }

    /// <summary>
    /// Indicates if this attribute's selection state is locked and cannot be changed.
    /// This is true for External ID and Secondary External ID attributes.
    /// </summary>
    public bool SelectionLocked { get; set; }

    /// <summary>
    /// Indicates whether this attribute can be written to in the Connected System. One of
    /// <c>Writable</c>, <c>ReadOnly</c> or <c>WritableOnCreate</c>.
    /// <c>ReadOnly</c> attributes can be imported but cannot be targeted by export Attribute Flows.
    /// <c>WritableOnCreate</c> attributes can be targeted, but only ever flow on a Create Pending Export.
    /// </summary>
    /// <remarks>
    /// Read-only: discovered from the Connected System's schema, never set through this API. The value is
    /// the enum name so that a client can switch on it; the portal renders its own wording.
    /// </remarks>
    public string Writability { get; set; } = null!;

    /// <summary>
    /// Whether the attribute is one the Connected System maintains for its own operation, such as an LDAP
    /// directory's <c>createTimestamp</c> or <c>pwdFailureTime</c>. Always read-only, and never selected until an
    /// administrator chooses it.
    /// </summary>
    /// <remarks>Read-only: discovered from the Connected System's schema, never set through this API.</remarks>
    public bool IsOperational { get; set; }

    /// <summary>
    /// Whether the Connector made this attribute up rather than reading it from the Connected System's own schema, such
    /// as the LDAP Connector's Exchange Alias: a Connector-defined Attribute.
    /// </summary>
    /// <remarks>Read-only: discovered from the Connected System's schema, never set through this API.</remarks>
    public bool IsConnectorDefined { get; set; }

    /// <summary>
    /// For a Connector-defined attribute, the Connected System attribute it is written through, such as <c>mailNickname</c>
    /// for Exchange Alias. Null when there is none.
    /// </summary>
    /// <remarks>Read-only: discovered from the Connected System's schema, never set through this API (#2756).</remarks>
    public string? SourceAttributeName { get; set; }

    /// <summary>
    /// For a Reference attribute, the id of the Object Type this reference points at, when the Connected
    /// System's schema declares one (the SQL Connector's <c>referencesObjectType</c>). Import reference
    /// resolution resolves the reference within that Object Type alone; null means the schema does not say
    /// and resolution requires the value to be unambiguous across Object Types.
    /// </summary>
    /// <remarks>Read-only: discovered from the Connected System's schema, never set through this API.</remarks>
    public int? ReferencedObjectTypeId { get; set; }

    /// <summary>
    /// The name of the Object Type identified by ReferencedObjectTypeId, when declared.
    /// </summary>
    /// <remarks>Read-only: discovered from the Connected System's schema, never set through this API.</remarks>
    public string? ReferencedObjectTypeName { get; set; }

    public static ConnectedSystemAttributeDto FromEntity(ConnectedSystemObjectTypeAttribute entity, IReadOnlyDictionary<int, string>? objectTypeNamesById = null)
    {
        return new ConnectedSystemAttributeDto
        {
            Id = entity.Id,
            Name = entity.Name,
            Description = entity.Description,
            ClassName = entity.ClassName,
            Created = entity.Created,
            Type = entity.Type.ToString(),
            TypeSetByAdministrator = entity.TypeSetByAdministrator,
            AttributePlurality = entity.AttributePlurality.ToString(),
            PluralitySetByAdministrator = entity.PluralitySetByAdministrator,
            CaseExact = entity.CaseExact,
            CaseExactSetByAdministrator = entity.CaseExactSetByAdministrator,
            DateTimeResolution = entity.DateTimeResolution?.ToString(),
            DateTimeResolutionSetByAdministrator = entity.DateTimeResolutionSetByAdministrator,
            Selected = entity.Selected,
            IsExternalId = entity.IsExternalId,
            IsSecondaryExternalId = entity.IsSecondaryExternalId,
            Required = entity.Required,
            SelectionLocked = entity.SelectionLocked,
            Writability = entity.Writability.ToString(),
            IsOperational = entity.IsOperational,
            IsConnectorDefined = entity.IsConnectorDefined,
            SourceAttributeName = entity.SourceAttributeName,
            ReferencedObjectTypeId = entity.ReferencedObjectTypeId,
            ReferencedObjectTypeName = ResolveReferencedObjectTypeName(entity, objectTypeNamesById)
        };
    }

    /// <summary>
    /// Resolves the declared target's name from the sibling name dictionary when the caller has one, else
    /// from the navigation if it happens to be loaded. The navigation is deliberately not eager-loaded by
    /// the object type retrievals (#1285): under no-tracking queries a self-referencing Object Type would
    /// materialise twice and an update's graph attach then fails on the duplicate key.
    /// </summary>
    private static string? ResolveReferencedObjectTypeName(ConnectedSystemObjectTypeAttribute entity, IReadOnlyDictionary<int, string>? objectTypeNamesById)
    {
        if (entity.ReferencedObjectTypeId is not { } referencedObjectTypeId)
            return null;

        if (objectTypeNamesById != null && objectTypeNamesById.TryGetValue(referencedObjectTypeId, out var name))
            return name;

        return entity.ReferencedObjectType?.Name;
    }
}

/// <summary>
/// Detailed API representation of a ConnectedSystemObject.
/// </summary>
public class ConnectedSystemObjectDetailDto
{
    /// <summary>
    /// The ID of the Connected System Object.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// When the object first arrived in the Connector Space (UTC).
    /// </summary>
    public DateTime Created { get; set; }

    /// <summary>
    /// When the object was last changed (UTC); null if it never has been.
    /// </summary>
    public DateTime? LastUpdated { get; set; }

    /// <summary>
    /// Normal for an object taking part in synchronisation; Obsolete for one the last Full Import did not return;
    /// PendingProvisioning for one JIM has decided to create and not yet confirmed.
    /// </summary>
    public ConnectedSystemObjectStatus Status { get; set; }

    /// <summary>
    /// How the object came to be joined to a Metaverse Object: Projected, Provisioned, Joined, or NotJoined.
    /// </summary>
    public ConnectedSystemObjectJoinType JoinType { get; set; }

    /// <summary>
    /// When the object was joined to its Metaverse Object (UTC); null when it is not joined.
    /// </summary>
    public DateTime? DateJoined { get; set; }

    /// <summary>
    /// The object's display name, or its external identifier when it has none.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// The ID of the Connected System the object belongs to.
    /// </summary>
    public int ConnectedSystemId { get; set; }

    /// <summary>
    /// The name of that Connected System.
    /// </summary>
    public string ConnectedSystemName { get; set; } = null!;

    /// <summary>
    /// The ID of the object's Object Type.
    /// </summary>
    public int TypeId { get; set; }

    /// <summary>
    /// The name of the object's Object Type.
    /// </summary>
    public string TypeName { get; set; } = null!;

    /// <summary>
    /// The ID of the Metaverse Object the object is joined to; null when it is not joined.
    /// </summary>
    public Guid? MetaverseObjectId { get; set; }

    /// <summary>
    /// That Metaverse Object's display name; null when it is not joined or has none.
    /// </summary>
    public string? MetaverseObjectDisplayName { get; set; }

    /// <summary>
    /// The object's attribute values, one entry per value. A multi-valued attribute with many values may be cut
    /// short; AttributeValueSummaries says so.
    /// </summary>
    public List<ConnectedSystemObjectAttributeValueDto> AttributeValues { get; set; } = new();

    /// <summary>
    /// For each attribute whose values were cut short, how many it holds and how many came back; null when nothing
    /// was cut short. Get-JIMConnectedSystemObjectAttributeValue reads the rest.
    /// </summary>
    public List<AttributeValueSummaryDto>? AttributeValueSummaries { get; set; }

    /// <summary>
    /// The account's Exchange recipient: what is declared, what the last import read back, and any change still owed
    /// to Exchange. Null where Exchange has no part in the account, and always null while Exchange recipient
    /// management is not available.
    /// </summary>
    public ExchangeRecipientStateDto? ExchangeRecipient { get; set; }

    /// <summary>
    /// How each export Synchronisation Rule that targets the object's Connected System and Object Type relates to the object:
    /// the rule that manages it first, then the rules that cover it, then the rules that have never covered it. Empty when
    /// the object is not joined to a Metaverse Object or no enabled export rule targets it.
    /// </summary>
    public List<ConnectedSystemObjectExportRuleRelationshipDto> ExportRuleRelationships { get; set; } = new();

    public static ConnectedSystemObjectDetailDto FromEntity(ConnectedSystemObject entity)
    {
        return new ConnectedSystemObjectDetailDto
        {
            Id = entity.Id,
            Created = entity.Created,
            LastUpdated = entity.LastUpdated,
            Status = entity.Status,
            JoinType = entity.JoinType,
            DateJoined = entity.DateJoined,
            DisplayName = entity.NameOrId,
            ConnectedSystemId = entity.ConnectedSystemId,
            ConnectedSystemName = entity.ConnectedSystem?.Name ?? string.Empty,
            TypeId = entity.TypeId,
            TypeName = entity.Type?.Name ?? string.Empty,
            MetaverseObjectId = entity.MetaverseObjectId,
            MetaverseObjectDisplayName = entity.MetaverseObject?.Name,
            AttributeValues = entity.AttributeValues
                .Select(ConnectedSystemObjectAttributeValueDto.FromEntity)
                .ToList()
        };
    }

    public static ConnectedSystemObjectDetailDto FromDetailResult(CsoDetailResult result)
    {
        var dto = FromEntity(result.ConnectedSystemObject);

        if (result.AttributeValueTotalCounts.Count > 0)
        {
            var returnedCounts = result.ConnectedSystemObject.AttributeValues
                .GroupBy(av => av.Attribute?.Name ?? string.Empty)
                .ToDictionary(g => g.Key, g => g.Count());

            dto.AttributeValueSummaries = result.AttributeValueTotalCounts
                .Select(kvp => new AttributeValueSummaryDto
                {
                    AttributeName = kvp.Key,
                    TotalCount = kvp.Value,
                    ReturnedCount = returnedCounts.GetValueOrDefault(kvp.Key, 0),
                    HasMore = kvp.Value > returnedCounts.GetValueOrDefault(kvp.Key, 0)
                })
                .OrderBy(s => s.AttributeName)
                .ToList();
        }

        return dto;
    }
}

/// <summary>
/// How one export Synchronisation Rule relates to a Connected System Object.
/// </summary>
public class ConnectedSystemObjectExportRuleRelationshipDto
{
    /// <summary>
    /// The ID of the export Synchronisation Rule.
    /// </summary>
    public int SyncRuleId { get; set; }

    /// <summary>
    /// The name of the export Synchronisation Rule.
    /// </summary>
    public string SyncRuleName { get; set; } = null!;

    /// <summary>
    /// Manages when the rule provisioned the Connected System Object or matched it on export, and so decides whether it exists; Covers
    /// when the object's Metaverse Object is in the rule's scope and the rule writes attributes to it without managing it;
    /// NeverCovered when the rule targets the object's Connected System and Object Type but has neither managed nor covered it.
    /// </summary>
    public ExportRuleRelationship Relationship { get; set; }

    /// <summary>
    /// When the relationship began (UTC): when the rule was first recorded as covering the object (Covers), or when the
    /// object was joined (Manages). Null for NeverCovered, and when no date is recorded.
    /// </summary>
    public DateTime? Since { get; set; }

    /// <summary>
    /// What the rule does to the object when its Metaverse Object leaves the rule's scope: Disconnect, Delete or Disable.
    /// </summary>
    public OutboundDeprovisionAction DeprovisioningAction { get; set; }

    /// <summary>
    /// The deprovisioning change (Delete or Disable) waiting to be exported for the object, when the rule manages or covers
    /// it; null when none is queued, and always null for NeverCovered.
    /// </summary>
    public PendingExportChangeType? QueuedDeprovisioning { get; set; }

    public static ConnectedSystemObjectExportRuleRelationshipDto FromModel(ConnectedSystemObjectExportRuleRelationship model) => new()
    {
        SyncRuleId = model.SyncRuleId,
        SyncRuleName = model.SyncRuleName,
        Relationship = model.Relationship,
        Since = model.Since,
        DeprovisioningAction = model.DeprovisioningAction,
        QueuedDeprovisioning = model.QueuedDeprovisioning
    };
}

/// <summary>
/// Per-attribute metadata showing total vs. returned value counts.
/// </summary>
public class AttributeValueSummaryDto
{
    /// <summary>
    /// The name of the attribute.
    /// </summary>
    public string AttributeName { get; set; } = null!;

    /// <summary>
    /// How many values the attribute holds.
    /// </summary>
    public int TotalCount { get; set; }

    /// <summary>
    /// How many of them came back.
    /// </summary>
    public int ReturnedCount { get; set; }

    /// <summary>
    /// Whether there are values that did not come back.
    /// </summary>
    public bool HasMore { get; set; }
}

/// <summary>
/// API representation of a ConnectedSystemObjectAttributeValue.
/// </summary>
public class ConnectedSystemObjectAttributeValueDto
{
    /// <summary>
    /// The ID of the value.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// The ID of the attribute the value belongs to.
    /// </summary>
    public int AttributeId { get; set; }

    /// <summary>
    /// The name of that attribute.
    /// </summary>
    public string AttributeName { get; set; } = null!;

    /// <summary>
    /// The value of a Text attribute; null otherwise.
    /// </summary>
    public string? StringValue { get; set; }

    /// <summary>
    /// The value of a DateTime attribute (UTC); null otherwise.
    /// </summary>
    public DateTime? DateTimeValue { get; set; }

    /// <summary>
    /// The value of a Number attribute; null otherwise.
    /// </summary>
    public int? IntValue { get; set; }

    /// <summary>
    /// The value of a LongNumber attribute; null otherwise.
    /// </summary>
    public long? LongValue { get; set; }

    /// <summary>
    /// The value of a Decimal attribute; null otherwise.
    /// </summary>
    public decimal? DecimalValue { get; set; }

    /// <summary>
    /// The value for Binary attributes. Serialised to JSON as a base64-encoded string
    /// (System.Text.Json's representation for byte arrays).
    /// </summary>
    public byte[]? ByteValue { get; set; }

    /// <summary>
    /// The value of a Guid attribute; null otherwise.
    /// </summary>
    public Guid? GuidValue { get; set; }

    /// <summary>
    /// The value of a Boolean attribute; null otherwise.
    /// </summary>
    public bool? BoolValue { get; set; }

    /// <summary>
    /// For a Reference attribute, the ID of the Connected System Object it refers to; null otherwise, or when the
    /// reference is unresolved.
    /// </summary>
    public Guid? ReferenceValueId { get; set; }

    public static ConnectedSystemObjectAttributeValueDto FromEntity(ConnectedSystemObjectAttributeValue entity)
    {
        return new ConnectedSystemObjectAttributeValueDto
        {
            Id = entity.Id,
            AttributeId = entity.Attribute?.Id ?? 0,
            AttributeName = entity.Attribute?.Name ?? string.Empty,
            StringValue = entity.StringValue,
            DateTimeValue = entity.DateTimeValue.HasValue ? DateTimeAttributeValue.ToCanonical(entity.DateTimeValue.Value) : null,
            IntValue = entity.IntValue,
            LongValue = entity.LongValue,
            DecimalValue = entity.DecimalValue,
            ByteValue = entity.ByteValue,
            GuidValue = entity.GuidValue,
            BoolValue = entity.BoolValue,
            ReferenceValueId = entity.ReferenceValue?.Id
        };
    }
}

/// <summary>
/// API representation of a ConnectedSystemPartition.
/// </summary>
public class ConnectedSystemPartitionDto
{
    /// <summary>
    /// The ID of the partition.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// The name of the partition.
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// The partition's identifier in the Connected System; on an LDAP directory, its distinguished name.
    /// </summary>
    public string ExternalId { get; set; } = null!;

    /// <summary>
    /// Whether JIM imports from the partition.
    /// </summary>
    public bool Selected { get; set; }

    /// <summary>
    /// The ID of the Connected System the partition belongs to.
    /// </summary>
    public int ConnectedSystemId { get; set; }

    /// <summary>
    /// The partition's top-level containers, each with its child containers.
    /// </summary>
    public List<ConnectedSystemContainerDto> Containers { get; set; } = new();

    /// <summary>
    /// Where the partition's next Delta Import reads changes after, for a Connector that keeps a Delta Import watermark
    /// for each partition (the LDAP Connector does). Empty when none is held for the partition, so its next Delta
    /// Import reads every object in it, as a Full Import does, and records one; a partition that is not selected holds
    /// none. Always empty for a Connector that keeps no watermark per partition.
    /// </summary>
    public PartitionDeltaImportWatermarkDto? DeltaImportWatermark { get; set; }

    public static ConnectedSystemPartitionDto FromEntity(ConnectedSystemPartition entity, DescribedPartitionWatermark? deltaImportWatermark = null)
    {
        return new ConnectedSystemPartitionDto
        {
            Id = entity.Id,
            Name = entity.Name,
            ExternalId = entity.ExternalId,
            Selected = entity.Selected,
            ConnectedSystemId = entity.ConnectedSystem?.Id ?? 0,
            Containers = entity.Containers?
                .Select(ConnectedSystemContainerDto.FromEntity)
                .ToList() ?? new(),
            DeltaImportWatermark = deltaImportWatermark == null ? null : PartitionDeltaImportWatermarkDto.FromEntity(deltaImportWatermark)
        };
    }
}

/// <summary>
/// Where a partition's next Delta Import reads changes after: the watermark JIM holds for it, and when an import last
/// recorded it.
/// </summary>
public class PartitionDeltaImportWatermarkDto
{
    /// <summary>
    /// The watermark, exactly as the Connector keeps it.
    /// </summary>
    public string Value { get; set; } = null!;

    /// <summary>
    /// When an import that read the partition last recorded the watermark (UTC), whether or not the value changed: in
    /// effect, when the partition's changes were last read.
    /// </summary>
    public DateTime RecordedAt { get; set; }

    /// <summary>
    /// The watermark as the Connector reads it: a <c>Kind</c> (what it counts in, such as <c>access log</c> or
    /// <c>Update Sequence Number</c>) and its <c>Points</c>, each with a <c>Number</c>, a UTC <c>Time</c> or a
    /// <c>Text</c> value. Empty when the Connector cannot read the value.
    /// </summary>
    public ImportWatermarkDescription? Description { get; set; }

    /// <summary>
    /// Creates the DTO from a Partition's described watermark.
    /// </summary>
    public static PartitionDeltaImportWatermarkDto FromEntity(DescribedPartitionWatermark watermark) => new()
    {
        Value = watermark.Value,
        RecordedAt = watermark.RecordedAt,
        Description = watermark.Description
    };
}

/// <summary>
/// API representation of a ConnectedSystemContainer.
/// </summary>
public class ConnectedSystemContainerDto
{
    /// <summary>
    /// The ID of the container.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// The name of the container.
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// The container's identifier in the Connected System; on an LDAP directory, its distinguished name.
    /// </summary>
    public string ExternalId { get; set; } = null!;

    /// <summary>
    /// The Connected System's description of the container; null when it gives none.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Whether the Connected System hides the container by default, so its objects are not exposed by accident.
    /// </summary>
    public bool Hidden { get; set; }

    /// <summary>
    /// Whether JIM imports objects from the container.
    /// </summary>
    public bool Selected { get; set; }

    /// <summary>
    /// Whether this Container is carved out of a selection an ancestor made, leaving the objects within it
    /// deliberately unimported.
    /// </summary>
    public bool Excluded { get; set; }

    /// <summary>
    /// How far beneath this Container objects are imported from, when it is selected.
    /// </summary>
    public ConnectedSystemContainerScope Scope { get; set; }

    /// <summary>
    /// How many objects sit directly in the container in the Connected System, as at the last hierarchy import.
    /// Null where the Connector cannot count them, or the container has not been counted.
    /// </summary>
    /// <remarks>
    /// Zero and null mean different things: zero is a Container the Connector searched and found nothing in, null
    /// is one nobody has counted. Counts what a Full Import would return for the selected Object Types, and is
    /// deliberately blind to Container selections and exclusions.
    /// </remarks>
    public int? ObjectCount { get; set; }

    /// <summary>
    /// ObjectCount plus that of every container beneath it: what a Subtree scope over the container reaches. Null
    /// where the container has not been counted.
    /// </summary>
    public int? SubtreeObjectCount { get; set; }

    /// <summary>
    /// The ID of the partition the container is in; null on a Connected System without partitions.
    /// </summary>
    public int? PartitionId { get; set; }

    /// <summary>
    /// The ID of the Connected System the container belongs to.
    /// </summary>
    public int? ConnectedSystemId { get; set; }

    /// <summary>
    /// The containers directly beneath this one, each with its own child containers.
    /// </summary>
    public List<ConnectedSystemContainerDto> ChildContainers { get; set; } = new();

    public static ConnectedSystemContainerDto FromEntity(ConnectedSystemContainer entity)
    {
        return new ConnectedSystemContainerDto
        {
            Id = entity.Id,
            Name = entity.Name,
            ExternalId = entity.ExternalId,
            Description = entity.Description,
            Hidden = entity.Hidden,
            Selected = entity.Selected,
            Excluded = entity.Excluded,
            Scope = entity.Scope,
            ObjectCount = entity.ObjectCount,
            SubtreeObjectCount = entity.SubtreeObjectCount,
            PartitionId = entity.Partition?.Id,
            ConnectedSystemId = entity.ConnectedSystem?.Id,
            ChildContainers = entity.ChildContainers
                .Select(FromEntity)
                .ToList()
        };
    }
}

/// <summary>
/// A fact the Connector detected about the Connected System, such as an LDAP directory's type, vendor or paging
/// support.
/// </summary>
public class ConnectorCapabilityDto
{
    /// <summary>
    /// What the fact is about, such as the directory type, its vendor, or whether it supports paging.
    /// </summary>
    public string Name { get; set; } = null!;

    /// <summary>
    /// What the Connector found, as text.
    /// </summary>
    public string Value { get; set; } = null!;

    public static ConnectorCapabilityDto FromEntity(ConnectorCapability entity)
    {
        return new ConnectorCapabilityDto
        {
            Name = entity.Name,
            Value = entity.Value
        };
    }
}
