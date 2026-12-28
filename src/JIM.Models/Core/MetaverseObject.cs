// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Security;
using System.ComponentModel.DataAnnotations.Schema;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Utility;

namespace JIM.Models.Core;

public class MetaverseObject
{
    #region accessors
    public Guid Id { get; set; }

    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When one of the object's values was last added, removed or replaced (UTC); null when JIM knows of no change since it
    /// was created (#3403). Bookkeeping does not move it: a deletion mark, a scope review flag, or a value passing to
    /// another contributor unchanged.
    /// </summary>
    /// <remarks>
    /// Set by whichever code changes the values: the sync engine as it applies what was staged, a write outside
    /// synchronisation as it stages the edit, and the raw SQL that removes references to a deleted object or revises a
    /// generated value.
    /// </remarks>
    public DateTime? LastUpdated { get; set; }

    public MetaverseObjectType Type { get; set; } = null!;

    // Not a List: a group's values can number hundreds of thousands, and EF Core loads a List in time that grows with
    // the square of its size. See ReferenceIndexedList.
    public ReferenceIndexedList<MetaverseObjectAttributeValue> AttributeValues { get; set; } = new();

    public List<Role> Roles { get; set; } = null!;

    public MetaverseObjectStatus Status { get; set; } = MetaverseObjectStatus.Normal;

    /// <summary>
    /// When the last connector was disconnected from this MVO.
    /// Used with MetaverseObjectType.DeletionGracePeriod to calculate deletion eligibility.
    /// Null = MVO has active connectors or was never connected.
    /// </summary>
    public DateTime? LastConnectorDisconnectedDate { get; set; }

    // -----------------------------------------------------------------------------------------------------------------
    // Deletion initiator tracking - captures who triggered the deletion when MVO is marked for deferred deletion.
    // This is set when LastConnectorDisconnectedDate is populated, so housekeeping can preserve the audit trail.
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The type of security principal that initiated the deletion (when marked for deferred deletion).
    /// Populated when LastConnectorDisconnectedDate is set, used by housekeeping to preserve audit trail.
    /// </summary>
    public ActivityInitiatorType DeletionInitiatedByType { get; set; } = ActivityInitiatorType.NotSet;

    /// <summary>
    /// The unique identifier of the security principal that initiated the deletion.
    /// Populated when LastConnectorDisconnectedDate is set, used by housekeeping to preserve audit trail.
    /// </summary>
    public Guid? DeletionInitiatedById { get; set; }

    /// <summary>
    /// The display name of the security principal that initiated the deletion.
    /// Populated when LastConnectorDisconnectedDate is set, used by housekeeping to preserve audit trail.
    /// </summary>
    public string? DeletionInitiatedByName { get; set; }

    /// <summary>
    /// The Connected System whose disconnection triggered the scheduled deletion (#119).
    /// Set when a deletion is scheduled; cleared with the other deletion markers. Makes grace period
    /// cancellation precise (only undoing the triggering disconnection cancels in Specific mode) and lets
    /// the Pending Deletions page show what triggered each scheduled deletion.
    /// </summary>
    public int? DeletionTriggeredBySystemId { get; set; }

    /// <summary>
    /// The display name of the triggering Connected System at the time the deletion was scheduled.
    /// The name snapshot survives deletion of the system itself (#119).
    /// </summary>
    public string? DeletionTriggeredBySystemName { get; set; }

    /// <summary>
    /// The decision-time deletion policy snapshot (a serialised <c>MvoDeletionPolicySnapshot</c>), captured
    /// when the deletion is scheduled so housekeeping can carry it onto the final deletion record after the
    /// grace period; the record then reflects the policy that scheduled the deletion, not the policy at
    /// execution time (#119).
    /// </summary>
    public string? DeletionPolicySnapshotJson { get; set; }

    /// <summary>
    /// The Run Profile Execution Item that scheduled this object's deletion: the item carrying its
    /// MvoDeletionScheduled outcome. Set when a deletion is scheduled; cleared with the other deletion markers.
    /// </summary>
    /// <remarks>
    /// Housekeeping deletes the object in a later Activity, so without this nothing connects the deletion, or the
    /// deprovisioning it causes, to the run that decided on it (#1811). Housekeeping records the link as a
    /// <c>MetaverseObjectDeletionScheduleCausedDeletion</c> causal edge. An unconstrained snapshot scalar like
    /// <c>PendingExport.QueuedByRunProfileExecutionItemId</c>, not a foreign key: the scheduling Activity can age
    /// out of history long before a long grace period ends, and the deletion must still go ahead.
    /// </remarks>
    public Guid? DeletionScheduledByRunProfileExecutionItemId { get; set; }

    /// <summary>
    /// The Run Profile execution item deleting this object now, recorded between the decision and the deletion flush
    /// so the Deleted change record can name it (#2460). In memory only: the object is gone once it is used.
    /// </summary>
    [NotMapped]
    public Guid? DeletingRunProfileExecutionItemId { get; set; }

    /// <summary>
    /// How this MVO was created - determines deletion rule applicability.
    /// Projected MVOs are subject to automatic deletion rules.
    /// Internal MVOs (admin, service accounts) are protected from automatic deletion.
    /// </summary>
    public MetaverseObjectOrigin Origin { get; set; } = MetaverseObjectOrigin.Projected;

    /// <summary>
    /// Set by the Temporal Scope Reconciler when this object's relative-date (outbound / export) scope
    /// membership has flipped purely because the clock advanced, with no Metaverse data change. The flag
    /// lets export evaluation, which otherwise only considers changed Metaverse Objects, pass this object
    /// through for re-evaluation, then is cleared once it has been processed. Part of the flag-and-delegate
    /// model (issue #892): the reconciler only flags; the existing engine applies the correct outcome
    /// (provision, deprovision, Attribute Flow, etc.).
    /// </summary>
    public bool ScopeReviewPending { get; set; }

    /// <summary>
    /// UTC watermark of when the Temporal Scope Reconciler last evaluated this object's relative-date export
    /// scope. Bounds each reconciliation sweep to the objects whose temporal boundary could have crossed since
    /// they were last evaluated. Null until first reconciled.
    /// </summary>
    public DateTime? LastScopeEvaluatedAt { get; set; }

    /// <summary>
    /// What a write outside synchronisation (a sign-in, or an edit through the portal, REST API or PowerShell) changed
    /// on this object, awaiting delivery to the Connected Systems that hold it. Null when nothing is awaiting delivery.
    /// </summary>
    /// <remarks>
    /// A document (<see cref="MetaverseObjectUnsynchronisedChanges"/>) stored in a <c>jsonb</c> column, set beside
    /// <see cref="ScopeReviewPending"/> by the writers that change attribute values outside any synchronisation (#2615)
    /// and cleared with it by the synchronisation's guarded clear. Null when the flag was raised for another reason (an
    /// export Synchronisation Rule's configuration change, the Temporal Scope Reconciler), in which case the review
    /// only decides scope, as it always has.
    /// <para>
    /// Why the changes are recorded instead of derived at review time by comparing what each target object holds with
    /// what the Metaverse Object says (the way drift detection works): for a multi-valued attribute the comparison would
    /// also remove values the target holds that JIM never managed (a member added directly in the directory under a rule
    /// with Enforce State off), and for any attribute it would bypass Enforce State. Recording the removals keeps exact
    /// parity with a synchronisation-driven change, which only ever removes what JIM itself removed.
    /// </para>
    /// <para>
    /// Written only by targeted statements, never by a synchronisation page's bulk update (the same reasoning as
    /// <see cref="ScopeReviewPending"/>): a page holds the object as it loaded it, and writing the column back from
    /// that copy would erase a change recorded since.
    /// </para>
    /// </remarks>
    public string? UnsynchronisedChangesJson { get; set; }

    /// <summary>
    /// Concurrency token using PostgreSQL's xmin system column.
    /// </summary>
    public uint xmin { get; set; }

    /// <summary>
    /// Change records made to this object by the portal, carried here until they are saved: never loaded, and not a
    /// relationship. A change record names its object by <see cref="MetaverseObjectChange.MetaverseObjectId"/> alone,
    /// which whoever adds one here sets; the object's history is read by that id.
    /// </summary>
    /// <remarks>
    /// Unmapped since #2669, as an execution item's causal edge buffer is: change records are history, and keep the id of
    /// an object after it is deleted, so they have no foreign key or navigation to it.
    /// </remarks>
    [NotMapped]
    public List<MetaverseObjectChange> Changes { get; set; } = new();

    /// <summary>
    /// Used by JIM.Application to determine what attribute values need adding and change-tracking.
    /// </summary>
    [NotMapped]
    public List<MetaverseObjectAttributeValue> PendingAttributeValueAdditions { get; set; } = new();

    /// <summary>
    /// Used by JIM.Application to determine what attribute values need removing and change-tracking.
    /// </summary>
    // Not a List: Attribute Flow and contributor re-election ask of every value an object holds whether it is pending
    // removal, and a group whose membership is replaced wholesale has a removal pending for each member, so scanning a
    // List for each answer cost the membership times the removals (#2664). See ReferenceIndexedList.
    [NotMapped]
    public ReferenceIndexedList<MetaverseObjectAttributeValue> PendingAttributeValueRemovals { get; set; } = new();

    /// <summary>
    /// Generated mappings (Unique Value Generation, #242) that won attribute priority for their target attribute
    /// this pass, recorded by inbound Attribute Flow in place of a value (<see cref="PendingGeneratedValue"/>). The
    /// worker MUST resolve and clear every entry before the page is persisted; an entry still here when the page
    /// is written is a defect, not a valid state.
    /// </summary>
    [NotMapped]
    public List<PendingGeneratedValue> PendingGeneratedValues { get; set; } = new();

    /// <summary>
    /// Set by inbound Attribute Flow when a contribution supplies a value the object already holds and takes over that
    /// value's provenance in place (#1292): the change stages no addition or removal, so this is what tells the
    /// synchronisation page flush that the object still needs writing (#2831). Cleared once the object is written.
    /// </summary>
    [NotMapped]
    public bool HasPendingProvenanceChanges { get; set; }

    /// <summary>
    /// Values a contributor supplies to a Merge attribute (#3059) that another contributor already holds, recorded by
    /// inbound Attribute Flow this pass and never persisted. Should the holder withdraw the value in the same pass, it
    /// passes to one of these suppliers rather than leaving the object, whichever order the contributors flowed in.
    /// Consumed by the sync engine's collapse of Merge re-tags, and cleared with the other pending changes.
    /// </summary>
    [NotMapped]
    public List<MetaverseObjectAttributeValue> PendingMergeSupplies { get; set; } = new();

    /// <summary>
    /// Navigation link to any joined Connected System Objects.
    /// </summary>
    public List<ConnectedSystemObject> ConnectedSystemObjects { get; set; } = new ();

    /// <summary>
    /// Performance cache of the Display Name attribute value, used for efficient sorting at scale.
    /// Updated automatically by MetaverseServer (Create/Update) and the sync engine (ApplyPendingAttributeChanges).
    /// The canonical Display Name value lives in <see cref="AttributeValues"/>.
    /// </summary>
    public string? CachedDisplayName { get; set; }

    /// <summary>
    /// The object's name: the first present value from <see cref="ObjectNaming.MetaverseNameAttributes"/>,
    /// falling back to <see cref="CachedDisplayName"/> when attribute values are not loaded (the
    /// Metaverse list projects the cache without materialising them). Null when nothing resolves.
    /// <para>
    /// Use this when persisting a name alongside a separately persisted identifier, or feeding a
    /// nullable API field. For anything a person reads on screen use <see cref="NameOrId"/>.
    /// </para>
    /// </summary>
    [NotMapped]
    public string? Name
    {
        get
        {
            if (AttributeValues.Count == 0)
                return CachedDisplayName;

            return ObjectNaming.MetaverseNameFrom(AttributeValues) ?? CachedDisplayName;
        }
    }

    /// <summary>
    /// The best human-readable label for this object: its <see cref="Name"/>, else its id. Prefer this
    /// for display; prefer <see cref="Name"/> when the identifier is already surfaced separately.
    /// </summary>
    [NotMapped]
    public string NameOrId => ObjectNaming.FirstPresent(Name) ?? Id.ToString();

    /// <summary>
    /// A copy to evaluate rules against without touching this object: the same identity and type, holding a copy of each
    /// value it holds and nothing pending.
    /// </summary>
    public MetaverseObject CopyForEvaluation()
    {
        var copy = new MetaverseObject { Id = Id, Type = Type, Origin = Origin, CachedDisplayName = CachedDisplayName };
        copy.AttributeValues.AddRange(AttributeValues.Select(attributeValue => attributeValue.CopyFor(copy)));
        return copy;
    }

    /// <summary>
    /// Indicates if this MVO is pending deletion (has disconnection date and awaiting grace period expiry).
    /// Applies to both WhenLastConnectorDisconnected and WhenAuthoritativeSourceDisconnected deletion rules.
    /// </summary>
    [NotMapped]
    public bool IsPendingDeletion => LastConnectorDisconnectedDate.HasValue &&
        Origin == MetaverseObjectOrigin.Projected &&
        (Type?.DeletionRule == MetaverseObjectDeletionRule.WhenLastConnectorDisconnected ||
         Type?.DeletionRule == MetaverseObjectDeletionRule.WhenAuthoritativeSourceDisconnected);

    /// <summary>
    /// The date when this MVO becomes eligible for deletion (after grace period expires).
    /// Null if not pending deletion or no grace period configured.
    /// </summary>
    [NotMapped]
    public DateTime? DeletionEligibleDate => IsPendingDeletion && Type?.DeletionGracePeriod.HasValue == true && Type.DeletionGracePeriod.Value > TimeSpan.Zero
        ? LastConnectorDisconnectedDate!.Value.Add(Type.DeletionGracePeriod.Value)
        : null;
    #endregion

    #region public methods
    public MetaverseObjectAttributeValue? GetAttributeValue(string name)
    {
        return AttributeValues.SingleOrDefault(q => q.Attribute?.Name == name);
    }

    public bool HasAttributeValue(string name)
    {
        return AttributeValues.Any(q => q.Attribute?.Name == name);
    }

    public override string ToString()
    {
        return $"{Name} ({Id})";
    }
    #endregion
}