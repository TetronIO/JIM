// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations.Schema;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Localisation;
using JIM.Models.Staging;

namespace JIM.Models.Activities;

/// <summary>
/// Tracks changes made to CSOs and MVOs as a result of a Sync Run Profile being executed.
/// </summary>
public class ActivityRunProfileExecutionItem
{
    /// <summary>
    /// Unique identifier for this Run Profile execution item.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// The parent activity for this Run Profile execution item. For EF navigation purposes.
    /// </summary>
    public Activity Activity { get; set; } = null!;

    /// <summary>
    /// Foreign key for the parent <see cref="Activity"/> navigation property.
    /// </summary>
    public Guid ActivityId { get; set; }

    /// <summary>
    /// What happened with the ConnectedSystemObject? Was it created/updated/deleted?
    /// </summary>
    public ObjectChangeType ObjectChangeType { get; set; }

    /// <summary>
    /// If ObjectChangeType is NoChange, indicates why the no-net-change was detected.
    /// </summary>
    public NoChangeReason? NoChangeReason { get; set; }

    /// <summary>
    /// The Connected System Object this item is about, while a run is working on it: a working reference for the
    /// synchronisation engine, never loaded or saved. <see cref="ConnectedSystemObjectId"/> is what is persisted, and
    /// every writer of items writes <c>ConnectedSystemObjectId ?? ConnectedSystemObject?.Id</c>.
    /// </summary>
    /// <remarks>
    /// Unmapped since #2669, as <see cref="CausalEdges"/> is: an item is history, and names its object by id without a
    /// foreign key, so deleting the object never rewrites the item. A mapped navigation would make EF Core walk the
    /// object's graph on <c>DbSet.Add</c> and keep a relationship the database no longer has.
    /// </remarks>
    [NotMapped]
    public ConnectedSystemObject? ConnectedSystemObject { get; set; }

    /// <summary>
    /// The id of the Connected System Object this item is about. Kept as history once the object is deleted, so it may
    /// name an object that no longer exists: readers resolve it (live object, then the object's deletion record, then this
    /// item's own snapshots) and never treat it as proof the object is live.
    /// </summary>
    public Guid? ConnectedSystemObjectId { get; set; }

    /// <summary>
    /// The Metaverse Object this item is about, where it records a Metaverse Object rather than a Connected System
    /// Object (an Export Review, #1971). Deliberately not a foreign key: the Metaverse Object can be deleted
    /// later, and the item keeps the id as history, as it keeps its other snapshots.
    /// </summary>
    public Guid? MetaverseObjectId { get; set; }

    /// <summary>
    /// The Pending Export associated with this execution item, when ObjectChangeType is PendingExport.
    /// Enables the detail page to load the Pending Export for Create-type exports that have no CSO yet.
    /// </summary>
    public Guid? PendingExportId { get; set; }

    /// <summary>
    /// Snapshot of the external ID value at the time the RPEI was created.
    /// This preserves the external ID even if the CSO is later deleted (e.g., due to obsolescence),
    /// which would otherwise null out the ConnectedSystemObjectId via FK cascade.
    /// </summary>
    public string? ExternalIdSnapshot { get; set; }

    /// <summary>
    /// Snapshot of the CSO display name at the time the RPEI was created.
    /// Provides a fallback for display purposes when the CSO has been deleted.
    /// </summary>
    public string? DisplayNameSnapshot { get; set; }

    /// <summary>
    /// Snapshot of the CSO object type name at the time the RPEI was created.
    /// Provides a fallback for display purposes when the CSO has been deleted.
    /// </summary>
    public string? ObjectTypeSnapshot { get; set; }

    /// <summary>
    /// If this is for an import operation, what changes, if any were made to the Connected System Object in question?
    /// This needs populating for update and delete scenarios.
    /// </summary>
    public ConnectedSystemObjectChange? ConnectedSystemObjectChange { get; set; }

    /// <summary>
    /// If this is for a full, or delta sync Run Profile execution, what changes, if any were made to a joined Metaverse Object?
    /// This needs populating for project, join, update and delete scenarios.
    /// </summary>
    public MetaverseObjectChange? MetaverseObjectChange { get; set; }

    // errors:
    // two-tiers of error logging, depending on system settings:
    // - individual error items with detailed error info
    // - an item rejected on import before a Connected System Object existed also carries a snapshot of the imported
    //   object (ImportedObjectSnapshotJson, #874)

    public ActivityRunProfileExecutionItemErrorType? ErrorType { get; set; } = ActivityRunProfileExecutionItemErrorType.NotSet;

    /// <summary>
    /// Human-readable error message describing what went wrong during processing.
    /// Null when no error occurred.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// The error as a <see cref="JimMessage"/>, stored as JSON so the portal can show it in the reader's language
    /// (#3039). Null for an error recorded as English only (one written before messages existed, or by a writer not yet
    /// converted), which the portal shows from <see cref="ErrorMessage"/>. Set it through <see cref="ErrorMessageDetail"/>.
    /// </summary>
    public string? ErrorMessageDetailJson { get; set; }

    /// <summary>
    /// The error as a message. Setting it also sets <see cref="ErrorMessage"/> to its British English, which the REST
    /// API, logs and older readers keep reading, so the two can never disagree.
    /// </summary>
    [NotMapped]
    public JimMessage? ErrorMessageDetail
    {
        get => MessageJson.Deserialise(ErrorMessageDetailJson);
        set
        {
            ErrorMessageDetailJson = MessageJson.Serialise(value);
            ErrorMessage = value?.ToEnglish();
        }
    }

    /// <summary>
    /// Stack trace captured from the exception, for diagnostic purposes.
    /// Null when no error occurred or when the error type does not originate from an exception.
    /// </summary>
    public string? ErrorStackTrace { get; set; }

    /// <summary>
    /// Something the run wants an administrator to know about this object that is not an error and not a warning (#3210):
    /// it does not set <see cref="ErrorType"/>, is not counted as an error, and does not make the Activity complete with a
    /// warning. Recorded whatever the sync outcome tracking level, so it is never lost when outcomes are not tracked. Its
    /// first use is a confirming import saying that an export to an eventually consistent Connected System is not shown
    /// yet and has been held. Null for every item with nothing to say.
    /// </summary>
    public string? InformationMessage { get; set; }

    /// <summary>
    /// <see cref="InformationMessage"/> as a <see cref="JimMessage"/>, stored as JSON so the portal can show it in the
    /// reader's language. Set it through <see cref="InformationMessageDetail"/>.
    /// </summary>
    public string? InformationMessageDetailJson { get; set; }

    /// <summary>
    /// The information as a message. Setting it also sets <see cref="InformationMessage"/> to its British English, which
    /// the REST API keeps returning, so the two can never disagree.
    /// </summary>
    [NotMapped]
    public JimMessage? InformationMessageDetail
    {
        get => MessageJson.Deserialise(InformationMessageDetailJson);
        set
        {
            InformationMessageDetailJson = MessageJson.Serialise(value);
            InformationMessage = value?.ToEnglish();
        }
    }

    /// <summary>
    /// When the primary ObjectChangeType is Joined, Projected, Disconnected, or DisconnectedOutOfScope,
    /// this field records how many MVO attributes were added or removed as part of the same operation.
    /// This prevents Attribute Flow from being "absorbed" into the primary change type, enabling accurate
    /// Attribute Flow counting alongside joins, projections, and disconnections.
    /// Null when no attribute changes occurred or when the primary type is already AttributeFlow.
    /// </summary>
    public int? AttributeFlowCount { get; set; }

    /// <summary>
    /// How many of the object's reference values this import could not resolve to a Connected System Object
    /// (#959), counting values that match nothing and values that match objects of more than one Object Type
    /// alike. Recorded under every Unresolved Reference Handling mode and whatever else the item records, so a
    /// reference is never lost from the Activity because another error already holds <see cref="ErrorType"/>.
    /// The values themselves stay on the Connected System Object. Null when the run left none unresolved.
    /// </summary>
    public int? UnresolvedReferenceCount { get; set; }

    /// <summary>
    /// Every value the import found on the object but could not read as its attribute's type (#2066), as an
    /// <see cref="ImportedAttributeValueErrors"/> JSON document: each value as received, its attribute and type, and why
    /// it was refused. Null when there were none.
    /// </summary>
    [Column(TypeName = "jsonb")]
    public string? AttributeValueErrorsJson { get; set; }

    /// <summary>
    /// Where in the Connected System the Connector read the object from, in words an administrator can follow to find
    /// it, such as a file and row (#2066). Recorded where the Connector gives one; null otherwise.
    /// </summary>
    public string? SourceLocation { get; set; }

    /// <summary>
    /// What the Connector returned for an imported object that was rejected before a Connected System Object existed for
    /// it (#874), as an <see cref="ImportedObjectSnapshot"/> JSON document: its attributes and values, with credential
    /// values withheld and within size limits. Null for every other item.
    /// </summary>
    [Column(TypeName = "jsonb")]
    public string? ImportedObjectSnapshotJson { get; set; }

    /// <summary>
    /// Denormalised summary of sync outcome types for fast list-view rendering.
    /// Comma-separated outcome types with counts, e.g., "Projected:1,AttributeFlow:12,PendingExportCreated:2".
    /// Populated during outcome tree construction — no separate maintenance path.
    /// Null when no outcome tracking is configured or for legacy RPEIs.
    /// </summary>
    public string? OutcomeSummary { get; set; }

    /// <summary>
    /// The decision-time deletion policy snapshot (a serialised <c>MvoDeletionPolicySnapshot</c>), written
    /// whenever a deletion rule evaluation records an outcome: scheduled, deleted, or evaluated-but-not-triggered.
    /// Captured at decision time so the record stays accurate after the object type's deletion configuration
    /// changes; null for RPEIs with no deletion evaluation (#119).
    /// </summary>
    public string? DeletionPolicySnapshotJson { get; set; }

    /// <summary>
    /// The structured causal graph of sync outcomes for this RPEI.
    /// Each root outcome can have nested children forming a tree that tells the complete
    /// story of what happened when this CSO was processed.
    /// </summary>
    public List<ActivityRunProfileExecutionItemSyncOutcome> SyncOutcomes { get; set; } = [];

    /// <summary>
    /// Causal edges recorded against this item, naming what caused the changes it describes (#1223).
    /// </summary>
    /// <remarks>
    /// This is a hand-off buffer to the flush, not a loaded collection. A cascade seam adds an edge here at the
    /// moment it creates the effect, and the flush writes the edges in the same transaction as the item, then
    /// empties the list. Two consequences follow, both deliberate. The seams stay declarative: they never need
    /// to know which flush path a batch will take or where the transaction boundary is. And an RPEI object that
    /// outlives its flush (confirming imports revisit them) carries no already-written edges, so a later flush
    /// cannot duplicate them.
    ///
    /// Deliberately unmapped, rather than the inverse of the edge's own foreign key. EF must never load, track
    /// or cascade through this list: it is a write-side queue whose contents are gone the moment they are
    /// persisted, and a mapped collection navigation would additionally be walked by <c>DbSet.Add</c>, giving
    /// the edges a second, untransacted insert path. Read paths query the edge table directly, since the whole
    /// point of an edge is to reach records a single item cannot.
    /// </remarks>
    [NotMapped]
    public List<CausalEdge> CausalEdges { get; set; } = [];

    /// <summary>
    /// The candidates an ambiguous match found (#2052), for an AmbiguousMatch error. A hand-off buffer to the flush,
    /// unmapped for exactly the reasons <see cref="CausalEdges"/> is: the flush writes them with the item and empties
    /// the list, and read paths query the candidate table directly.
    /// </summary>
    [NotMapped]
    public List<ActivityRunProfileExecutionItemMatchCandidate> MatchCandidates { get; set; } = [];

    /// <summary>
    /// Which Connected System this item's record belongs to, surviving the record's own deletion
    /// where that can be answered honestly.
    /// </summary>
    /// <remarks>
    /// The record itself is the authority while it exists, asked of the object table rather than of the item's id, which
    /// outlives the object. Once it is deleted, the item-level change
    /// snapshot is the only other row carrying a system id, and it is only the record's own on
    /// record-side items (imports, export executions, drift corrections and Pending Export
    /// surfacing). A synchronisation-side item's change row describes a record the run created
    /// elsewhere: the provisioned stub in a target system. Trusting it there labelled a projection
    /// item's source record with its provisioning target's system, and every consumer links by this
    /// id, so the honest degraded answer is no system rather than the wrong one (#1495).
    /// </remarks>
    /// <param name="record">The item's Connected System Object, resolved from the id the item holds (#2669); null
    /// when the item names none.</param>
    public int? GetConnectedSystemId(History.ResolvedObjectReference? record)
    {
        if (record is { IsLive: true, ConnectedSystemId: { } liveSystemId })
            return liveSystemId;

        return ObjectChangeType switch
        {
            Enums.ObjectChangeType.Added
                or Enums.ObjectChangeType.Updated
                or Enums.ObjectChangeType.Deleted
                or Enums.ObjectChangeType.Exported
                or Enums.ObjectChangeType.Deprovisioned
                or Enums.ObjectChangeType.DriftCorrection
                or Enums.ObjectChangeType.NoChange
                or Enums.ObjectChangeType.PendingExport
                or Enums.ObjectChangeType.PendingExportConfirmed
                => ConnectedSystemObjectChange?.ConnectedSystemId,
            _ => null
        };
    }

    /// <summary>
    /// Populates the ExternalIdSnapshot, DisplayNameSnapshot, and ObjectTypeSnapshot fields
    /// from the given CSO. Call this when creating or linking an RPEI to a CSO so the display
    /// data is preserved even if the CSO is later deleted.
    /// </summary>
    public void SnapshotCsoDisplayFields(ConnectedSystemObject cso)
    {
        ExternalIdSnapshot ??= cso.ExternalIdAttributeValue?.ToStringNoName();
        // Name, not NameOrId: the external id has its own snapshot field directly above, and a name
        // field echoing it would render as "<id> (<id>)" wherever the two are shown together.
        DisplayNameSnapshot ??= cso.Name;
        ObjectTypeSnapshot ??= cso.Type?.Name;
    }
}
