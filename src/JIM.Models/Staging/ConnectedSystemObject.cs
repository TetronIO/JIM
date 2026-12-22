// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Transactional;
using JIM.Models.Utility;
namespace JIM.Models.Staging;

public class ConnectedSystemObject
{
    #region accessors
    public Guid Id { get; set; }

    public DateTime Created { get; set; } = DateTime.UtcNow;

    public DateTime? LastUpdated { get; set; }

    public ConnectedSystemObjectType Type { get; set; } = null!;
    public int TypeId { get; set; }

    public ConnectedSystem ConnectedSystem { get; set; } = null!;
    public int ConnectedSystemId { get; set; }

    /// <summary>
    /// The partition this CSO was imported from. Nullable for CSOs created before
    /// partition tracking was added, or for Connected Systems without partitions.
    /// Used to scope deletion detection during partition-scoped full imports,
    /// and as a prerequisite for future partition-scoped sync (#437) and export (#438).
    /// </summary>
    public ConnectedSystemPartition? Partition { get; set; }
    public int? PartitionId { get; set; }

    /// <summary>
    /// The attribute that uniquely identifies this object in the Connected System.
    /// It should be immutable (not change for the lifetime of the object).
    /// The Connected System may author it and be made available to JIM after import, or you may specify it at
    /// provisioning time, depending on the needs of the Connected System.
    /// This is a convenience accessor. It's defined as a property on one of the Connected System Object Type
    /// attributes. i.e. ConnectedSystemObjectTypeAttribute.IsExternalId
    /// </summary>
    public int ExternalIdAttributeId { get; set; }

    /// <summary>
    /// The attribute that may also identify the object in a Connected System.
    /// Whether this exists depends on if the Connected System supports secondary external ids or not.
    /// For instance, an LDAP system will use the DN for references to other objects, even though this is not a good
    /// identifier as it's not immutable.
    /// </summary>
    public int? SecondaryExternalIdAttributeId { get; set; }

    // Not a List: a group's values can number hundreds of thousands, and EF Core loads a List in time that grows with
    // the square of its size. See ReferenceIndexedList.
    public ReferenceIndexedList<ConnectedSystemObjectAttributeValue> AttributeValues { get; set; } = new();

    /// <summary>
    /// SPEC-1082: a content hash (not an identifier) of the import object that last brought this
    /// CSO's attribute values up to date, truncated SHA-256 stored as a <see cref="Guid"/> for
    /// storage efficiency. It is an admission ticket to SKIP hydration and diffing on a subsequent
    /// Full Import when the incoming payload hashes identically, never an input to correctness: a
    /// mismatch (including null, for CSOs never stamped) always falls through to the honest diff.
    /// <para>
    /// <b>Stamp-ordering invariant:</b> written by EXACTLY ONE code path,
    /// <c>ISyncRepository.StampImportStateAsync</c>, and ONLY after the batch's attribute-value
    /// writes for this CSO have committed. Any other writer of
    /// <see cref="ConnectedSystemObjectAttributeValue"/> rows for this CSO MUST null this column in
    /// the same operation (see SPEC-1082 D9); a stale non-null hash surviving a value mutation
    /// would be a permanently believable lie about the object's content.
    /// </para>
    /// </summary>
    public Guid? ImportStateHash { get; set; }

    /// <summary>
    /// SPEC-1082: a hash of this CSO's object type schema shape (attribute names, types,
    /// plurality, selection) at the time <see cref="ImportStateHash"/> was stamped, plus the
    /// content-hash algorithm version. Compared against the CURRENT type fingerprint at skip time;
    /// a mismatch disqualifies the skip lazily (schema redefinition or algorithm bump) without any
    /// mass-invalidation write. Follows the same stamp-ordering invariant as
    /// <see cref="ImportStateHash"/>.
    /// </summary>
    public Guid? ImportStateFingerprint { get; set; }

    /// <summary>
    /// Transient (SPEC-1082 D7): the import processor sets this when it wants
    /// <see cref="ImportStateHash"/> stamped after this CSO's batch write commits. Never persisted
    /// directly; consumed by the save phase to build the batch's <c>StampImportStateAsync</c> call.
    /// </summary>
    [NotMapped]
    public Guid? PendingImportStateHash { get; set; }

    /// <summary>
    /// Transient (SPEC-1082 D7): the fingerprint to stamp alongside <see cref="PendingImportStateHash"/>.
    /// </summary>
    [NotMapped]
    public Guid? PendingImportStateFingerprint { get; set; }

    /// <summary>
    /// Transient (SPEC-1082 D7): true when the import processor wants a stamp written for this CSO,
    /// even when both pending values above are null (Delta Import conservative nulling). Distinct
    /// from "both pending values are null" so that "no stamp requested" and "stamp requested with
    /// null values" are unambiguous.
    /// </summary>
    [NotMapped]
    public bool PendingImportStateStampRequested { get; set; }

    public ConnectedSystemObjectStatus Status { get; set; } = ConnectedSystemObjectStatus.Normal;

    /// <summary>
    /// If there's a link to a MetaverseObject here, then this is a connected object,
    /// </summary>
    public MetaverseObject? MetaverseObject { get; set; }

    /// <summary>
    /// Foreign key for the MetaverseObject navigation property
    /// </summary>
    public Guid? MetaverseObjectId { get; set; }

    /// <summary>
    /// How was this CSO joined to an MVO, if at all?
    /// </summary>
    public ConnectedSystemObjectJoinType JoinType { get; set; } = ConnectedSystemObjectJoinType.NotJoined;

    /// <summary>
    /// When this Connected System Object was joined to the Metaverse.
    /// </summary>
    public DateTime? DateJoined { get; set; }

    /// <summary>
    /// How this object was joined (#348); null when it is not joined or the join predates recording.
    /// </summary>
    public ConnectedSystemObjectJoinMethod? JoinMethod { get; set; }

    /// <summary>
    /// The Synchronisation Rule that projected, provisioned or joined this object (#348). Null when the object is not
    /// joined, when the join predates recording, when no rule made the join (see
    /// <see cref="ConnectedSystemObjectJoinMethod.InboundMatching"/>), or when the rule has since been deleted, in which
    /// case <see cref="JoinSyncRuleName"/> still names it.
    /// </summary>
    public int? JoinSyncRuleId { get; set; }

    /// <summary>
    /// The joining Synchronisation Rule's name when the join was made (#348), kept when the rule is deleted.
    /// </summary>
    public string? JoinSyncRuleName { get; set; }

    /// <summary>
    /// The Object Matching Rule that found this object's Metaverse Object (#2052). Null unless the object was joined by
    /// matching, when the join predates recording, or when the rule has since been deleted (in which case
    /// <see cref="JoinMatchValue"/> still says what it matched on).
    /// </summary>
    public int? JoinObjectMatchingRuleId { get; set; }

    /// <summary>
    /// The value the joining Object Matching Rule matched on (#2052): what its attribute or expression computed and the
    /// Metaverse Object holds. Several values are listed, separated by commas.
    /// </summary>
    public string? JoinMatchValue { get; set; }

    /// <summary>
    /// Records how this object was joined and the Synchronisation Rule responsible, if any (#348). Every join site calls
    /// this, and <see cref="JoinType"/> follows from the method, so the record cannot describe a different join from
    /// the one made.
    /// </summary>
    /// <param name="method">How the object was joined.</param>
    /// <param name="syncRule">The Synchronisation Rule responsible for the join, if any.</param>
    /// <param name="dateJoined">When the join was made.</param>
    /// <param name="matchingRule">For a join made by matching, the Object Matching Rule that found the match (#2052).</param>
    /// <param name="matchValue">For a join made by matching, the value it matched on (#2052).</param>
    public void RecordJoin(ConnectedSystemObjectJoinMethod method, SyncRule? syncRule, DateTime dateJoined,
        ObjectMatchingRule? matchingRule = null, string? matchValue = null)
    {
        JoinType = method switch
        {
            ConnectedSystemObjectJoinMethod.Projection => ConnectedSystemObjectJoinType.Projected,
            ConnectedSystemObjectJoinMethod.Provisioning => ConnectedSystemObjectJoinType.Provisioned,
            ConnectedSystemObjectJoinMethod.InboundMatching or ConnectedSystemObjectJoinMethod.ExportMatching => ConnectedSystemObjectJoinType.Joined,
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unknown join method.")
        };
        JoinMethod = method;
        DateJoined = dateJoined;
        JoinSyncRuleId = syncRule is { Id: > 0 } ? syncRule.Id : null;
        JoinSyncRuleName = syncRule?.Name;
        JoinObjectMatchingRuleId = matchingRule is { Id: > 0 } ? matchingRule.Id : null;
        JoinMatchValue = matchValue;
    }

    /// <summary>
    /// Records that another export Synchronisation Rule has taken this object over (#2822): its Metaverse Object left the
    /// scope of the rule that managed it while <paramref name="syncRule"/> still covers it. Only the responsible rule
    /// changes; how and when the object was joined stay as they were.
    /// </summary>
    /// <param name="syncRule">The export Synchronisation Rule that now manages the object.</param>
    public void RecordJoinAdoption(SyncRule syncRule)
    {
        JoinSyncRuleId = syncRule.Id > 0 ? syncRule.Id : null;
        JoinSyncRuleName = syncRule.Name;
    }

    /// <summary>
    /// Clears the join record when the object stops being joined (#348).
    /// </summary>
    public void ClearJoinRecord()
    {
        JoinType = ConnectedSystemObjectJoinType.NotJoined;
        DateJoined = null;
        JoinMethod = null;
        JoinSyncRuleId = null;
        JoinSyncRuleName = null;
        JoinObjectMatchingRuleId = null;
        JoinMatchValue = null;
    }

    /// <summary>
    /// Set by the Temporal Scope Reconciler when this object's relative-date (inbound) scope membership
    /// has flipped purely because the clock advanced, with no source-data change. The flag lets the
    /// synchronisation engine's unchanged-since-last-sync skip pass this object through for re-evaluation,
    /// then is cleared once it has been processed. Part of the flag-and-delegate model (issue #892): the
    /// reconciler only flags; the existing engine applies the correct outcome (project, join, Attribute
    /// Flow, disconnect, delete, etc.).
    /// </summary>
    public bool ScopeReviewPending { get; set; }

    /// <summary>
    /// Set when a synchronisation of another Connected System (or, from #1750 Phase 4, a write outside
    /// synchronisation) changed a Metaverse attribute that a Metaverse-Derived Attribute Flow on this object's
    /// Connected System reads (#1750, "Position 2"). A derived flow runs only in its hosting system's own
    /// synchronisation, and neither a delta nor a full synchronisation would otherwise revisit an object whose own
    /// Connected System data did not change, so the derived value would stay stale indefinitely. The flag makes the
    /// hosting system's next synchronisation (delta included) select and re-evaluate the object; it is cleared once
    /// that processing completes without error. Deliberately separate from <see cref="ScopeReviewPending"/>, which
    /// the Temporal Scope Reconciler rewrites for every object it evaluates.
    /// </summary>
    public bool DerivedInputChangePending { get; set; }

    /// <summary>
    /// Set by every write that changes what synchronisation must see about this object (an import creating, updating
    /// or deleting it, a Schema Refresh Removal obsoleting it, export evaluation provisioning it), in the same
    /// statement or transaction as the change; cleared only by the synchronisation that processed it, and only while
    /// the row is unchanged since that synchronisation loaded it (#2092). It is what makes Delta Synchronisation
    /// commit-order safe: a change committed while a run is in flight keeps its mark however the run's watermark
    /// moves, so the next run selects it. Never written by a whole-entity save (ignored on update in EF, and absent
    /// from the bulk update column list), so a stale in-memory value cannot overwrite a concurrent mark.
    /// Deliberately separate from <see cref="DerivedInputChangePending"/>, which records a different reason.
    /// </summary>
    public bool SynchronisationPending { get; set; }

    /// <summary>
    /// The Metaverse Object this object and at least one other unjoined object of its Connected System were last found
    /// to share a match for (#3327), so neither joined; null otherwise. Set on every object the ambiguous match named,
    /// and cleared when the object is next processed without that refusal. A Delta Synchronisation reads it to process
    /// the objects that shared a match with an object it selects (#3334): when the administrator removes the shared
    /// value from one, the other joins in the same run, though its own data has not changed. Written only by its
    /// dedicated statement, after the page's guarded mark clears; no foreign key, since a stale id only causes one
    /// extra revisit. Not part of the API.
    /// </summary>
    [JsonIgnore]
    public Guid? SharedMatchMetaverseObjectId { get; set; }

    /// <summary>
    /// When JIM disabled this account through an export rule's Disable Deprovisioning Action (#3356); null when it did
    /// not, or when the account has been enabled since. It outlives the join, so a returning person's account can be told
    /// from one an administrator disabled by hand, which JIM never re-enables. Written only by its dedicated statement:
    /// an instance loaded before the account was disabled must not write a stale value back.
    /// </summary>
    public DateTime? DisabledByJimAt { get; set; }

    /// <summary>
    /// PostgreSQL's <c>xmin</c> system column: the row version, as read by the statement that loaded this instance.
    /// Store-generated and never written by JIM, and deliberately NOT a concurrency token (Connected System Objects
    /// are written in bulk by raw SQL, not through xmin-guarded EF updates). It exists so the derived-input mark
    /// (#1750) can be cleared only when nobody re-marked the row after this synchronisation read it: the clear
    /// compares it with the row's current xmin. Not part of the API.
    /// </summary>
    [JsonIgnore]
    public uint xmin { get; set; }

    /// <summary>
    /// UTC watermark of when the Temporal Scope Reconciler last evaluated this object's relative-date scope.
    /// Bounds each reconciliation sweep to the objects whose temporal boundary could have crossed since they
    /// were last evaluated. Null until first reconciled.
    /// </summary>
    public DateTime? LastScopeEvaluatedAt { get; set; }


    /// <summary>
    /// Only for use by JIM.Service to determine what attribute values need adding and change-tracking.
    /// </summary>
    [NotMapped]
    public List<ConnectedSystemObjectAttributeValue> PendingAttributeValueAdditions { get; set; } = new();

    /// <summary>
    /// Only for use by JIM.Service to determine what attribute values need removing and change-tracking.
    /// </summary>
    [NotMapped]
    public List<ConnectedSystemObjectAttributeValue> PendingAttributeValueRemovals { get; set; } = new();

    /// <summary>
    /// The attributes this instance was loaded without all the values of, by attribute id, each saying what the object is
    /// known to hold of it; null (or empty) for an instance loaded whole. Two paths load an object in part: export
    /// execution, a large group's members with only those its changes name (#2816, <see cref="ExportPartiallyLoadedAttribute"/>),
    /// and a Delta Import, with only the members the database's comparison left undecided (#2817,
    /// <see cref="ImportPartiallyLoadedAttribute"/>).
    /// <para>
    /// Such an attribute is read through <see cref="HeldValueCount"/>, <see cref="HoldsAnyValue"/> and
    /// <see cref="HeldValuesOf"/>, never from <see cref="AttributeValues"/> as though it were whole. Such an object is saved
    /// only by the repository methods that write its row and the values and removals they are handed by id; every method that
    /// writes its value set from <see cref="AttributeValues"/>, or hands it to a change tracker, refuses it
    /// (<see cref="EnsureWhollyLoaded"/>).
    /// </para>
    /// </summary>
    [NotMapped]
    [JsonIgnore]
    public IReadOnlyDictionary<int, PartiallyLoadedAttribute>? PartiallyLoadedAttributes { get; set; }

    /// <summary>
    /// Diagnostics (#2816): the attributes large enough for export execution to load in part that it loaded whole instead,
    /// by attribute id, with the reason. Their values are all loaded. Null when there were none.
    /// </summary>
    [NotMapped]
    [JsonIgnore]
    public IReadOnlyDictionary<int, ExportValueLoadFallbackReason>? LoadedWholeAttributes { get; set; }

    /// <summary>
    /// Whether any attribute of this object was loaded in part (see <see cref="PartiallyLoadedAttributes"/>).
    /// </summary>
    [NotMapped]
    [JsonIgnore]
    public bool IsPartiallyLoaded => PartiallyLoadedAttributes is { Count: > 0 };

    /// <summary>
    /// Whether every value this object holds of the attribute is in <see cref="AttributeValues"/>.
    /// </summary>
    public bool IsAttributeWhollyLoaded(int attributeId) => PartiallyLoadedAttributes?.ContainsKey(attributeId) != true;

    /// <summary>
    /// How many values this object holds of the attributes so named (ignoring case, as a Connector names them). Counted
    /// from the loaded values for an attribute loaded whole, as it always was. For one export execution loaded in part, the
    /// count held, which is at least the load's cap and so above anything the export that loaded it could remove. An
    /// attribute a Delta Import loaded in part has no known count: asking throws
    /// <see cref="Exceptions.PartiallyLoadedObjectException"/>.
    /// </summary>
    public int HeldValueCount(string attributeName)
    {
        var partial = PartiallyLoadedAttributesNamed(attributeName);
        var uncounted = partial.FirstOrDefault(attribute => attribute.AtLeastValueCount == null);
        if (uncounted != null)
        {
            throw new Exceptions.PartiallyLoadedObjectException(
                $"Connected System Object {Id}'s '{attributeName}' values were loaded in part, and how many it holds is not known " +
                $"({uncounted.Describe()}).");
        }

        var partialIds = partial.Select(attribute => attribute.AttributeId).ToHashSet();
        return partial.Sum(attribute => attribute.AtLeastValueCount!.Value)
               + AttributeValues.Count(value => IsNamed(value, attributeName) && !partialIds.Contains(value.AttributeId));
    }

    /// <summary>
    /// Whether this object holds any value of the attributes so named (ignoring case). A missing value never reads as not
    /// held where it was simply not loaded: an attribute loaded in part answers from what it is known to hold.
    /// </summary>
    public bool HoldsAnyValue(string attributeName)
    {
        var partial = PartiallyLoadedAttributesNamed(attributeName);
        var partialIds = partial.Select(attribute => attribute.AttributeId).ToHashSet();
        return partial.Any(attribute => attribute.HoldsAnyValue)
               || AttributeValues.Any(value => IsNamed(value, attributeName) && !partialIds.Contains(value.AttributeId));
    }

    /// <summary>
    /// Every value this object holds of the attributes so named (ignoring case). Throws
    /// <see cref="Exceptions.PartiallyLoadedObjectException"/> for an attribute loaded in part, whose loaded values are not
    /// all it holds.
    /// </summary>
    public IReadOnlyList<ConnectedSystemObjectAttributeValue> HeldValuesOf(string attributeName)
    {
        var partial = PartiallyLoadedAttributesNamed(attributeName);
        if (partial.Count > 0)
        {
            throw new Exceptions.PartiallyLoadedObjectException(
                $"Connected System Object {Id}'s '{attributeName}' values were loaded in part ({partial[0].Describe()}), " +
                "so they cannot be read as its whole value set.");
        }

        return AttributeValues.Where(value => IsNamed(value, attributeName)).ToList();
    }

    /// <summary>
    /// Throws <see cref="Exceptions.PartiallyLoadedObjectException"/> when any of <paramref name="connectedSystemObjects"/>
    /// was loaded in part. Called by every repository method that writes an object's value set from its
    /// <see cref="AttributeValues"/>, or hands the object to a change tracker that might: it would drop, or write again,
    /// values the object did not load. Methods that write only the object's row and the values and removals they are handed
    /// by id do not call it; they are how an object loaded in part is saved.
    /// </summary>
    /// <param name="connectedSystemObjects">The objects about to be persisted.</param>
    /// <param name="operation">The method persisting them, named in the message.</param>
    public static void EnsureWhollyLoaded(IEnumerable<ConnectedSystemObject> connectedSystemObjects, string operation)
    {
        var partial = connectedSystemObjects.FirstOrDefault(cso => cso.IsPartiallyLoaded);
        if (partial == null)
            return;

        var attributes = string.Join(", ", partial.PartiallyLoadedAttributes!.Values.Select(a => $"'{a.AttributeName}' ({a.Describe()})"));
        throw new Exceptions.PartiallyLoadedObjectException(
            $"{operation} was handed Connected System Object {partial.Id}, whose {attributes} values were loaded in part. " +
            "It writes the object's value set as loaded, which would drop the values it did not load; an object loaded in part is " +
            "saved only by its row and the values and removals handed over by id.");
    }

    private List<PartiallyLoadedAttribute> PartiallyLoadedAttributesNamed(string attributeName) =>
        PartiallyLoadedAttributes?.Values
            .Where(attribute => string.Equals(attribute.AttributeName, attributeName, StringComparison.OrdinalIgnoreCase))
            .ToList() ?? [];

    private static bool IsNamed(ConnectedSystemObjectAttributeValue value, string attributeName) =>
        value.Attribute?.Name.Equals(attributeName, StringComparison.OrdinalIgnoreCase) == true;

    [NotMapped]
    public ConnectedSystemObjectAttributeValue? ExternalIdAttributeValue
    {
        get
        {
            if (AttributeValues.Count == 0)
                return null;

            return AttributeValues.SingleOrDefault(q => (q.AttributeId != 0 ? q.AttributeId : q.Attribute?.Id) == ExternalIdAttributeId);
        }
    }

    [NotMapped]
    public ConnectedSystemObjectAttributeValue? SecondaryExternalIdAttributeValue
    {
        get
        {
            if (AttributeValues.Count == 0)
                return null;

            return AttributeValues.SingleOrDefault(q => (q.AttributeId != 0 ? q.AttributeId : q.Attribute?.Id) == SecondaryExternalIdAttributeId);
        }
    }

    /// <summary>
    /// The object's name as the Connected System knows it: the first present value from
    /// <see cref="ObjectNaming.ConnectedSystemNameAttributes"/>, or null when it carries none of them.
    /// <para>
    /// Use this when persisting a name alongside a separately persisted identifier (a snapshot's
    /// display-name column, a nullable API field). For anything a person reads on screen use
    /// <see cref="NameOrId"/>, which falls through to an identifier rather than returning null.
    /// </para>
    /// </summary>
    [NotMapped]
    public string? Name
    {
        get
        {
            if (AttributeValues.Count == 0)
                return null;

            return ObjectNaming.BestRanked(
                AttributeValues.Select(av => (av.Attribute?.Name, av.StringValue)),
                ObjectNaming.ConnectedSystemNameRank);
        }
    }

    /// <summary>
    /// The best human-readable label for this object: its <see cref="Name"/>, else the external id,
    /// else the secondary external id (the DN, for LDAP systems). Prefer this for display; prefer
    /// <see cref="Name"/> when the identifier is already being surfaced separately.
    /// </summary>
    [NotMapped]
    public string? NameOrId => ObjectNaming.FirstPresent(
        Name,
        ExternalIdAttributeValue?.ToStringNoName(),
        SecondaryExternalIdAttributeValue?.ToStringNoName());
    #endregion

    #region public methods
    public void UpdateSingleValuedAttribute<T>(ConnectedSystemObjectTypeAttribute connectedSystemAttribute, T newAttributeValue)
    {
        if (connectedSystemAttribute.AttributePlurality != AttributePlurality.SingleValued)
            throw new ArgumentException($"Attribute '{connectedSystemAttribute.Name}' is not a Single-Valued Attribute. Cannot update value. Use the Add/Remove Multi-Valued attribute methods instead.", nameof(connectedSystemAttribute));

        // the attribute might have pending changes already, so clear any previous pending changes as we can only
        // accept the last change to an SVA
        PendingAttributeValueAdditions.RemoveAll(q => q.Attribute.Id == connectedSystemAttribute.Id);
        PendingAttributeValueRemovals.RemoveAll(q => q.Attribute.Id == connectedSystemAttribute.Id);

        // create a new attribute value object for the addition
        var connectedSystemObjectAttributeValue = new ConnectedSystemObjectAttributeValue
        {
            Attribute = connectedSystemAttribute
        };

        // we need to cast the generic value back to object before we can cast to the specific attribute type next
        // and assign the correct attribute value.
        var newAttributeValueObject = newAttributeValue as object;
        if (typeof(T) == typeof(string))
            connectedSystemObjectAttributeValue.StringValue = newAttributeValueObject as string;
        else if (typeof(T) == typeof(int))
            connectedSystemObjectAttributeValue.IntValue = newAttributeValueObject as int?;
        else if (typeof(T) == typeof(DateTime))
            connectedSystemObjectAttributeValue.DateTimeValue = newAttributeValueObject as DateTime?;
        else if (typeof(T) == typeof(Guid))
            connectedSystemObjectAttributeValue.GuidValue = newAttributeValueObject as Guid?;
        else if (typeof(T) == typeof(bool))
            connectedSystemObjectAttributeValue.BoolValue = newAttributeValueObject as bool?;
        else if (typeof(T) == typeof(byte[]))
            connectedSystemObjectAttributeValue.ByteValue = newAttributeValueObject as byte[];
        else if (typeof(T) == typeof(ConnectedSystemObject))
            connectedSystemObjectAttributeValue.ReferenceValue = newAttributeValueObject as ConnectedSystemObject;
        else
            throw new ArgumentNullException(nameof(newAttributeValue), "New attribute value was not an accepted attribute value type!");

        // if all is good by this point, add the change attribute to the list of pending attribute changes
        PendingAttributeValueAdditions.Add(connectedSystemObjectAttributeValue);

        // add removal for the existing value
        var existingAttributeValue = AttributeValues.SingleOrDefault(av => av.Attribute.Id == connectedSystemAttribute.Id);
        if (existingAttributeValue != null)
            PendingAttributeValueRemovals.Add(existingAttributeValue);
    }

    public void RemoveSingleValuedAttributeValue<T>(ConnectedSystemObjectTypeAttribute connectedSystemAttribute)
    {
        if (connectedSystemAttribute.AttributePlurality != AttributePlurality.SingleValued)
            throw new ArgumentException($"Attribute '{connectedSystemAttribute.Name}' is not a Single-Valued attribute (SVA). Cannot update value. Use the Add/Remove Multi-Valued attribute methods instead.", nameof(connectedSystemAttribute));

        var existingAttributeValue = AttributeValues.SingleOrDefault(av => av.Attribute.Id == connectedSystemAttribute.Id);
        if (existingAttributeValue != null)
            PendingAttributeValueRemovals.Add(existingAttributeValue);
    }

    public void AddMultiValuedAttributeValue<T>(ConnectedSystemObjectTypeAttribute connectedSystemAttribute, T attributeValueToAdd)
    {
        if (connectedSystemAttribute.AttributePlurality != AttributePlurality.MultiValued)
            throw new ArgumentException($"Attribute '{connectedSystemAttribute.Name}' is not a Multi-Valued attribute (MVA). Cannot add a value. Use the UpdateSingleValuedAttribute method instead.", nameof(connectedSystemAttribute));

        // create a new attribute value object for the addition
        var connectedSystemObjectAttributeValue = new ConnectedSystemObjectAttributeValue
        {
            Attribute = connectedSystemAttribute
        };

        // we need to cast the generic value back to object before we can cast to the specific attribute type next
        // and assign the correct attribute value.
        var newAttributeValueObject = attributeValueToAdd as object;
        if (typeof(T) == typeof(string))
            connectedSystemObjectAttributeValue.StringValue = newAttributeValueObject as string;
        else if (typeof(T) == typeof(int))
            connectedSystemObjectAttributeValue.IntValue = newAttributeValueObject as int?;
        else if (typeof(T) == typeof(DateTime))
            connectedSystemObjectAttributeValue.DateTimeValue = newAttributeValueObject as DateTime?;
        else if (typeof(T) == typeof(Guid))
            connectedSystemObjectAttributeValue.GuidValue = newAttributeValueObject as Guid?;
        else if (typeof(T) == typeof(bool))
            connectedSystemObjectAttributeValue.BoolValue = newAttributeValueObject as bool?;
        else if (typeof(T) == typeof(byte[]))
            connectedSystemObjectAttributeValue.ByteValue = newAttributeValueObject as byte[];
        else if (typeof(T) == typeof(ConnectedSystemObject))
            connectedSystemObjectAttributeValue.ReferenceValue = newAttributeValueObject as ConnectedSystemObject;
        else
            throw new ArgumentNullException(nameof(attributeValueToAdd), "New attribute value was not an accepted attribute value type!");

        // if all is good by this point, add the change attribute to the list of pending attribute additions
        PendingAttributeValueAdditions.Add(connectedSystemObjectAttributeValue);
    }

    public void RemoveMultiValuedAttributeValue(ConnectedSystemObjectAttributeValue attributeValueToRemove)
    {
        if (attributeValueToRemove.Attribute.AttributePlurality != AttributePlurality.MultiValued)
            throw new ArgumentException($"Attribute '{attributeValueToRemove.Attribute.Name}' is not a Multi-Valued attribute (MVA). Cannot remove a value. Use the RemoveSingleValuedAttributeValue method instead.", nameof(attributeValueToRemove));

        // add  removal for the existing value
        var existingAttributeValue = AttributeValues.SingleOrDefault(av => av.Id == attributeValueToRemove.Id);
        if (existingAttributeValue != null)
            PendingAttributeValueRemovals.Add(existingAttributeValue);
    }

    public void RemoveAllMultiValuedAttributeValues(ConnectedSystemObjectTypeAttribute connectedSystemAttribute)
    {
        foreach (var attributeValue in AttributeValues.Where(av => av.Attribute.Id == connectedSystemAttribute.Id))
            RemoveMultiValuedAttributeValue(attributeValue);
    }

    public ConnectedSystemObjectAttributeValue? GetAttributeValue(string attributeName)
    {
        return AttributeValues.SingleOrDefault(q => q.Attribute?.Name.Equals(attributeName, StringComparison.OrdinalIgnoreCase) == true);
    }

    public List<ConnectedSystemObjectAttributeValue> GetAttributeValues(string attributeName)
    {
        return AttributeValues.Where(q => q.Attribute?.Name.Equals(attributeName, StringComparison.OrdinalIgnoreCase) == true).ToList();
    }

    public override string ToString()
    {
        return $"{NameOrId} ({Id})";
    }
    #endregion
}
