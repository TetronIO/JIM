// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Interfaces;
namespace JIM.Models.Staging;

public class ConnectorDefinition : IAuditable, IConnectorCapabilities, IConnectorExportSettling
{
    public int Id { get; set; }

    public string Name { get; set; } = null!;

    /// <summary>
    /// The Connector's stable identifier, such as <c>jim.ldap</c>, which names its message catalogue
    /// (<c>connector:jim.ldap/Messages</c>). Null for a definition no installed Connector has declared one for.
    /// </summary>
    public string? Identifier { get; set; }

    public string? Description { get; set; }

    public string? Url { get; set; }

    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The type of security principal that created this entity.
    /// </summary>
    public ActivityInitiatorType CreatedByType { get; set; }

    /// <summary>
    /// The unique identifier of the principal that created this entity.
    /// Null for system-created (seeded) entities.
    /// </summary>
    public Guid? CreatedById { get; set; }

    /// <summary>
    /// The display name of the principal at the time of creation.
    /// Retained even if the principal is later deleted.
    /// </summary>
    public string? CreatedByName { get; set; }

    public DateTime? LastUpdated { get; set; }

    /// <summary>
    /// The type of security principal that last modified this entity.
    /// </summary>
    public ActivityInitiatorType LastUpdatedByType { get; set; }

    /// <summary>
    /// The unique identifier of the principal that last modified this entity.
    /// </summary>
    public Guid? LastUpdatedById { get; set; }

    /// <summary>
    /// The display name of the principal at the time of the last modification.
    /// </summary>
    public string? LastUpdatedByName { get; set; }

    /// <summary>
    /// Is this a Connector built-in to JIM itself, or third-party supplied?
    /// </summary>
    public bool BuiltIn { get; set; }

    public List<ConnectorDefinitionFile> Files { get; } = new();

    public List<ConnectorDefinitionSetting> Settings { get; set; } = new();

    /// <summary>
    /// Backwards navigation link for Entity Framework.
    /// </summary>
    public List<ConnectedSystem>? ConnectedSystems { get; set; }

    #region Capabilities
    /// <summary>
    /// Does the Connector support receiving full imports? i.e. receiving the total representation of all objects in the Connected System.
    /// Most should, to enable reconciliation after exports, though some might just be drop-exports, i.e. for when connectivity to Connected Systems is not bi-directional.
    /// </summary>
    public bool SupportsFullImport { get; set; }

    /// <summary>
    /// Does the Connector support receiving delta imports? i.e. receiving just specific attribute/object changes for objects in the Connected System.
    /// It's recommended that a Connector does support this approach where possible as this is the quickest way of receiving changes from Connected Systems.
    /// </summary>
    public bool SupportsDeltaImport { get; set; }

    /// <summary>
    /// Does the Connector support exporting changes/objects to the Connected System? Some systems might be import-only, i.e. source-of-truth/HCM systems.
    /// It's recommended that a Connector does support exports though, to ensure that the system can be updated with attribute values it's not authoritative for, i.e. email-address, phone-numbers, etc in the case of HCM systems.
    /// </summary>
    public bool SupportsExport { get; set; }

    /// <summary>
    /// Does the Connector support the concept of partitions? Commonly, systems such as LDAP directories will. If a Connector does support Partitions, it may also support Containers, though it doesn't have to.
    /// </summary>
    public bool SupportsPartitions { get; set; }

    /// <summary>
    /// Does the Connector support the concept of containers? Containers are part of partitions.
    /// If Partition Containers are supported, then Partitions must also be supported.
    /// </summary>
    public bool SupportsPartitionContainers { get; set; }

    /// <summary>
    /// Some Connected Systems, such as LDAP-based directories, make use of a secondary identifier when referencing other objects, i.e. a DN, 
    /// even though this is not an immutable identifier, but still has to be used to do things like resolve references. If the Connected System needs to use a secondary ID, set this to true.
    /// </summary>
    public bool SupportsSecondaryExternalId { get; set; }

    /// <summary>
    /// Some connectors require the user to specify the attribute to use as the external id as the system is unknown.
    /// </summary>
    public bool SupportsUserSelectedExternalId { get; set; }

    /// <summary>
    /// Some connectors require the user to be able to specify the data type for the attribute, where the system is unknown, or where auto-detection is performed but cannot guarantee accuracy.
    /// </summary>
    public bool SupportsUserSelectedAttributeTypes { get; set; }

    /// <summary>
    /// Some connectors require the user to say whether an attribute holds several values, where the schema cannot state it, i.e. a delimited file.
    /// </summary>
    public bool SupportsUserSelectedAttributePlurality { get; set; }

    /// <summary>
    /// Does the Connector support auto-confirming exports? When true, the connector can provide an "Auto-Confirm Exports"
    /// setting that, when enabled, causes PendingExports to be deleted (confirmed) immediately after a successful export
    /// rather than waiting for reconciliation via the next import cycle.
    /// </summary>
    public bool SupportsAutoConfirmExport { get; set; }

    /// <summary>
    /// Does the Connector support parallel export batch processing? When true, JIM can process
    /// multiple export batches concurrently using separate DbContext and connector instances.
    /// Connectors that hold exclusive file locks or write to shared resources should return false.
    /// </summary>
    public bool SupportsParallelExport { get; set; }

    /// <summary>
    /// Does the Connector support paged imports/exports? When true, the Page Size setting
    /// is shown on Run Profiles so the user can control how many items the connector retrieves
    /// per request.
    /// </summary>
    public bool SupportsPaging { get; set; }

    /// <summary>
    /// Does the Connector use file paths for import and/or export operations? When true,
    /// the File Path setting is shown on import and export Run Profiles.
    /// </summary>
    public bool SupportsFilePaths { get; set; }

    /// <summary>
    /// Does the Connector support setting a password on an object in the Connected System? When true, the
    /// Connector also implements IConnectorPasswordManagement. Independent of SupportsExport, because passwords
    /// travel on their own write-only channel rather than through Attribute Flow.
    /// </summary>
    public bool SupportsPasswordSet { get; set; }

    /// <summary>
    /// Can the Connector read the password policy the Connected System enforces? When true, the Connector also
    /// implements IConnectorPasswordPolicyDiscovery and JIM reads the policy during schema import.
    /// </summary>
    public bool SupportsPasswordPolicyDiscovery { get; set; }

    /// <summary>
    /// Can the Connector search its Connected System for values already in use? When true, the Connector also
    /// implements IConnectorUniquenessProbe, and a synchronisation run that generates a unique value probes this
    /// Connected System for each candidate.
    /// </summary>
    public bool SupportsUniquenessProbe { get; set; }

    /// <summary>
    /// Does the Connector tell a rejection because a value is already in use apart from every other export failure?
    /// When true, Unique Value Generation's Collision Remediation can act on such a rejection from this Connected
    /// System.
    /// </summary>
    public bool SupportsUniquenessRejectionClassification { get; set; }

    /// <summary>
    /// Can the Connector disable an account rather than delete it? When true, an export Synchronisation Rule for a
    /// Connected System using this Connector may deprovision with Disable.
    /// </summary>
    public bool SupportsDisable { get; set; }

    /// <summary>
    /// How long the Connector holds an export that its Connected System does not show yet, where that system is
    /// eventually consistent (<see cref="IConnectorExportSettling"/>, #3210), or null when the Connector declares no
    /// window. Mirrored from the Connector with its capability flags and reconciled on every startup, so that the
    /// Connector's page, the API and a configuration snapshot can show it (#3217). It is there to be read by people:
    /// the synchronisation asks the Connector itself, never this copy.
    /// </summary>
    public TimeSpan? ExportSettlingWindow { get; set; }

    /// <summary>
    /// Does an External ID identify one object across every Object Type of a Connected System using this Connector?
    /// When true, an import refuses to treat an object that has changed Object Type as a deletion plus a new object,
    /// unless the Full Import Run Profile allows Object Type changes (#2049).
    /// </summary>
    public bool ExternalIdsUniqueAcrossObjectTypes { get; set; }

    /// <summary>
    /// Which wire standard's vocabulary Connected Systems using this Connector follow, as declared by the
    /// Connector itself and reconciled on every startup. Advisory metadata: the portal uses it to decide
    /// which Standard Mapping hints to show in the Attribute Flow editor. Never read by the synchronisation
    /// engine, and not administrator-editable.
    /// </summary>
    public AttributeStandard SchemaStandard { get; set; }
    #endregion
}