// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Activities;
using JIM.Models.Activities.DTOs;
using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Exchange;
using JIM.Models.Localisation;
using JIM.Models.Transactional;
using JIM.Models.Transactional.DTOs;
using JIM.Models.Utility;

namespace JIM.Data.Repositories;

/// <summary>
/// Consolidated data access boundary for all worker sync operations.
/// <para>
/// This interface encapsulates every I/O operation that sync processors (import, sync, export)
/// need during a synchronisation run. In production, the implementation uses raw SQL/Npgsql
/// for hot-path operations. In tests, a purpose-built in-memory implementation provides
/// deterministic behaviour without EF Core quirks.
/// </para>
/// <para>
/// This replaces the current pattern where sync processors call through JimApplication's
/// 17 server properties (ConnectedSystems, Metaverse, Activities, etc.) and directly access
/// the repository layer, which caused three-way code path divergence between production,
/// workflow tests, and unit tests.
/// </para>
/// </summary>
/// <remarks>
/// Design decisions:
/// <list type="bullet">
/// <item>
/// This interface is PURE DATA ACCESS. Business logic (object matching, CSO caching, settings,
/// RPEI-linking, connector triad operations, activity failure) lives on <c>ISyncServer</c>.
/// </item>
/// <item>
/// Change tracker management (clear, auto-detect toggle) IS included because sync processors
/// need explicit control during batch page processing.
/// </item>
/// </list>
/// </remarks>
public interface ISyncRepository
{
    #region Connected System Object — Reads

    /// <summary>
    /// Gets the total number of CSOs for a Connected System.
    /// Used to calculate page count at sync start.
    /// </summary>
    Task<int> GetConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null);

    /// <summary>
    /// Gets the number of CSOs for a Connected System that are not already marked Obsolete: the objects the Connected
    /// System still holds as far as JIM knows. The base for the Run Profile Safeguards' deletion share limit
    /// (<c>MaxDetectedDeletionsPercent</c>), which an Obsolete object awaiting synchronisation must not inflate.
    /// </summary>
    Task<int> GetNonObsoleteConnectedSystemObjectCountAsync(int connectedSystemId, int? partitionId = null);

    /// <summary>
    /// Gets the count of CSOs created or modified since the specified date, or marked
    /// <c>DerivedInputChangePending</c> (#1750). Used by delta sync to calculate page count.
    /// </summary>
    Task<int> GetConnectedSystemObjectModifiedSinceCountAsync(int connectedSystemId, DateTime modifiedSince);

    /// <summary>
    /// <see cref="GetConnectedSystemObjectModifiedSinceCountAsync"/> plus every object of the given Object Types: the
    /// progress estimate of a Delta Synchronisation that processes some types in full because configuration changes are
    /// awaiting synchronisation for them (#2615). An object that is both modified and of one of the types counts once.
    /// An empty collection counts exactly as <see cref="GetConnectedSystemObjectModifiedSinceCountAsync"/> does.
    /// </summary>
    Task<int> GetConnectedSystemObjectModifiedSinceOrOfTypesCountAsync(int connectedSystemId, DateTime modifiedSince, IReadOnlyCollection<int> objectTypeIds);

    /// <summary>
    /// Loads a page of CSOs with full attribute values for sync processing.
    /// </summary>
    /// <param name="knownTotalCount">When provided, skips the per-page COUNT query and uses this value
    /// for paging metadata. Callers that already know the total (e.g. full sync) should pass it to
    /// eliminate redundant COUNT(*) queries at scale.</param>
    /// <param name="afterId">Keyset cursor: when provided, returns the page of CSOs whose ID sorts
    /// after this value (in the database engine's ordering) instead of using OFFSET, keeping every
    /// page O(pageSize) at scale. Sequential callers must pass the ID of the last row of the previous
    /// page exactly as returned. Null behaves as the offset-based page requested via
    /// <paramref name="page"/>.</param>
    /// <param name="objectTypeId">When provided, restricts the page to Connected System Objects of this Object Type,
    /// so a synchronisation can page through types in dependency order (#2492): referenced types first, so references
    /// between types resolve in the main page loop. The keyset cursor then runs within the type, served by
    /// <c>IX_ConnectedSystemObjects_ConnectedSystemId_TypeId_Id</c>.</param>
    /// <param name="createdOnOrAfter">When provided, restricts the page to objects created at or after this instant:
    /// the closing sweep of a type-ordered run, for objects created while it was in flight.</param>
    /// <param name="onlyIds">When provided, restricts the page further to these objects: the closing sweep loads only the
    /// objects of an id page (<see cref="GetConnectedSystemObjectIdsAsync"/>) that the type walks did not hand out
    /// (#2861). Every other filter, the ordering and the load are unchanged, so an object comes back exactly as the page
    /// would have loaded it.</param>
    Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsAsync(int connectedSystemId, int page, int pageSize, int? knownTotalCount = null, Guid? afterId = null, int? objectTypeId = null, DateTime? createdOnOrAfter = null, IReadOnlyCollection<Guid>? onlyIds = null);

    /// <summary>
    /// The closing sweep's id page (#2861): the ids of the objects <see cref="GetConnectedSystemObjectsAsync"/> selects for
    /// the sweep (this Connected System's, created at or after <paramref name="createdOnOrAfter"/>, sorting after
    /// <paramref name="afterId"/>), at most <paramref name="pageSize"/> of them, in the page load's order, without loading
    /// any. The sweep then loads in full, through <c>onlyIds</c>, only those the type walks did not hand out: after an
    /// initial load, none of them.
    /// </summary>
    Task<List<Guid>> GetConnectedSystemObjectIdsAsync(int connectedSystemId, int pageSize, Guid afterId, DateTime createdOnOrAfter);

    /// <summary>
    /// Loads a page of CSOs created or modified since the specified date, or marked <c>DerivedInputChangePending</c>
    /// (#1750: a Metaverse attribute a derived flow on this system reads changed elsewhere), with full attribute
    /// values. Used by delta sync to process only recently changed objects.
    /// </summary>
    /// <param name="knownTotalCount">When provided, skips the per-page COUNT query and uses this value
    /// for paging metadata.</param>
    /// <param name="afterId">Keyset cursor, as for <see cref="GetConnectedSystemObjectsAsync"/>: returns the page
    /// of modified CSOs whose ID sorts after this value instead of using OFFSET. Delta sync must pass it, because
    /// each page boundary deletes that page's obsolete CSOs; the modified set shrinks under an OFFSET, which then
    /// skips the rows that moved up into the gap (every other page, when a whole page is deleted). Null behaves
    /// as the offset-based page requested via <paramref name="page"/>.</param>
    /// <param name="objectTypeId">As for <see cref="GetConnectedSystemObjectsAsync"/>: restricts the page to one Object
    /// Type.</param>
    /// <param name="createdOnOrAfter">As for <see cref="GetConnectedSystemObjectsAsync"/>: restricts the page to
    /// objects created at or after this instant.</param>
    /// <param name="valueLoadPlan">#2818: the attributes the page may leave out of an object, where Drift Detection is
    /// their only reader on the page. An object it leaves one out of carries it in
    /// <see cref="ConnectedSystemObject.PartiallyLoadedAttributes"/> (<see cref="SynchronisationPartiallyLoadedAttribute"/>);
    /// every other object is loaded whole. Null loads every object whole.</param>
    /// <param name="onlyIds">As for <see cref="GetConnectedSystemObjectsAsync"/>: restricts the page to these objects, for
    /// the closing sweep (#2861).</param>
    Task<PagedResultSet<ConnectedSystemObject>> GetConnectedSystemObjectsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince, int page, int pageSize, int? knownTotalCount = null, Guid? afterId = null, int? objectTypeId = null, DateTime? createdOnOrAfter = null, SynchronisationValueLoadPlan? valueLoadPlan = null, IReadOnlyCollection<Guid>? onlyIds = null);

    /// <summary>
    /// The Delta Synchronisation's closing sweep id page (#2861): as <see cref="GetConnectedSystemObjectIdsAsync"/>, over
    /// the objects <see cref="GetConnectedSystemObjectsModifiedSinceAsync"/> selects (modified since
    /// <paramref name="modifiedSince"/> or marked, and created at or after <paramref name="createdOnOrAfter"/>).
    /// </summary>
    Task<List<Guid>> GetConnectedSystemObjectIdsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince, int pageSize, Guid afterId, DateTime createdOnOrAfter);

    /// <summary>
    /// Plans a Full Synchronisation page (#2934): the objects <see cref="GetConnectedSystemObjectsAsync"/> would load from the
    /// same keyset cursor and filters, ids only, each with how many attribute values it holds, without loading any. A page
    /// then takes as many of them as fit a budget of values, so several very large groups never share one.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System.</param>
    /// <param name="pageSize">The most objects to return, capped as the page load caps it.</param>
    /// <param name="afterId">The keyset cursor: objects whose id sorts after it.</param>
    /// <param name="objectTypeId">As for <see cref="GetConnectedSystemObjectsAsync"/>.</param>
    /// <param name="createdOnOrAfter">As for <see cref="GetConnectedSystemObjectsAsync"/>.</param>
    /// <param name="onlyIds">As for <see cref="GetConnectedSystemObjectsAsync"/>.</param>
    /// <param name="valueCountCap">The most values counted for one object: a count reaching it may stand for any count at
    /// or above it, so a group of 500,000 members costs no more to count than the cap.</param>
    /// <returns>The objects in the page load's order, each with its value count.</returns>
    Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsAsync(int connectedSystemId, int pageSize, Guid afterId, int? objectTypeId,
        DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap);

    /// <summary>
    /// Plans a Delta Synchronisation page (#2934): as <see cref="GetConnectedSystemObjectValueCountsAsync"/>, over the
    /// objects <see cref="GetConnectedSystemObjectsModifiedSinceAsync"/> selects, counting the values the page load with
    /// the same <paramref name="valueLoadPlan"/> would bring.
    /// </summary>
    /// <param name="valueLoadPlan">#2818: the attributes the page load may leave out of an object. An attribute is counted
    /// as left out wherever the load could leave it out whichever of the candidates share the page: the object is Normal,
    /// joined and the only candidate joined to its Metaverse Object, holds at least the plan's threshold of its values,
    /// and references none of the candidates. Otherwise it is counted, as the load would bring it. Null counts every
    /// value.</param>
    /// <param name="earlierCandidateIds">The objects counted before these and not yet handed out: the next page may hold
    /// them alongside these, so a reference to one of them keeps an attribute counted.</param>
    Task<List<(Guid Id, int ValueCount)>> GetConnectedSystemObjectValueCountsModifiedSinceAsync(int connectedSystemId, DateTime modifiedSince, int pageSize,
        Guid afterId, int? objectTypeId, DateTime? createdOnOrAfter, IReadOnlyCollection<Guid>? onlyIds, int valueCountCap,
        SynchronisationValueLoadPlan? valueLoadPlan = null, IReadOnlyCollection<Guid>? earlierCandidateIds = null);

    /// <summary>
    /// Checks a planned Delta Synchronisation page before it loads (#2934): for each of its objects whose planned attributes
    /// (#2818) the load would bring whole because of the company the object keeps on exactly this page (a value referencing
    /// another of its objects, or a Metaverse Object it shares with one), the values the load brings, counted to
    /// <paramref name="valueCountCap"/>. A count made before the page was planned saw other candidates, and can have counted
    /// such an attribute as left out. Objects not returned bring what was counted.
    /// </summary>
    /// <param name="pageObjectIds">The objects planned for the page.</param>
    /// <param name="valueLoadPlan">The plan the page load uses.</param>
    /// <param name="valueCountCap">The most values counted for one object.</param>
    Task<IReadOnlyDictionary<Guid, int>> GetConnectedSystemObjectValueCountsLoadedWholeOnPageAsync(IReadOnlyCollection<Guid> pageObjectIds,
        SynchronisationValueLoadPlan valueLoadPlan, int valueCountCap);

    /// <summary>
    /// The Object Types that hold at least one of the Connected System's objects (#2492). A type-ordered
    /// synchronisation pages only these: a schema can declare a hundred types while the objects use two. Answered from
    /// the (ConnectedSystemId, TypeId, Id) index one type at a time, so it costs a probe per type in use, not a scan.
    /// </summary>
    Task<IReadOnlySet<int>> GetConnectedSystemObjectTypeIdsInUseAsync(int connectedSystemId);

    /// <summary>
    /// For each of the given reference attributes, the Object Types its stored values point at (#2492). A Full
    /// Synchronisation asks this about mapped reference attributes whose schema declares no target type (LDAP's
    /// <c>member</c> and <c>manager</c>), so it can page referenced types first rather than assume each attribute
    /// reaches every type. Every attribute asked about is in the result; one holding no resolved reference values maps
    /// to an empty set. One aggregate over the attributes' values.
    /// </summary>
    Task<Dictionary<int, IReadOnlySet<int>>> GetReferencedObjectTypeIdsAsync(IReadOnlyCollection<int> attributeIds);

    /// <summary>
    /// Gets a single CSO by ID with full attribute values.
    /// Used for cross-page reference resolution and lazy attribute loading.
    /// </summary>
    Task<ConnectedSystemObject?> GetConnectedSystemObjectAsync(int connectedSystemId, Guid csoId);

    /// <summary>
    /// Gets a single CSO by ID with its type and full attribute values, without its Metaverse Object (#2598).
    /// For synchronisation-path hydration during a page: the page holds its Metaverse Objects untracked, and a load
    /// that brought a tracked copy of one would let relationship fix-up repoint the page's objects at it.
    /// </summary>
    Task<ConnectedSystemObject?> GetConnectedSystemObjectWithAttributeValuesAsync(int connectedSystemId, Guid csoId);

    /// <summary>
    /// For each value, in order, the Connected System Object that holds it in the attribute, as a summary, or null where no
    /// object holds it: the first object by id among the objects deletion detection compared (#2948), those of the Object
    /// Type, in the Partition when one is given, that are not Pending Provisioning. Text is compared as the attribute
    /// declares (#2051) and decimals numerically (#1283). One round trip for every value, where deletion detection used to
    /// load each candidate whole, one query at a time (#2521).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System.</param>
    /// <param name="objectTypeId">The Object Type whose External IDs were compared.</param>
    /// <param name="partitionId">The run's Partition, or null for a run of the whole Connected System.</param>
    /// <param name="attributeId">The Object Type's External ID attribute.</param>
    /// <param name="attributeValues">The values to resolve.</param>
    /// <typeparam name="T">The External ID's value type: <see cref="string"/>, <see cref="int"/>, <see cref="long"/>,
    /// <see cref="decimal"/> or <see cref="Guid"/>.</typeparam>
    /// <exception cref="ArgumentOutOfRangeException">Any other value type.</exception>
    Task<List<ConnectedSystemObjectExternalIdMatch?>> GetConnectedSystemObjectExternalIdMatchesAsync<T>(int connectedSystemId, int objectTypeId, int? partitionId,
        int attributeId, IReadOnlyList<T> attributeValues) where T : notnull;

    /// <summary>
    /// Loads Connected System Objects by id with the graph and tracking the single-value lookup by attribute loads one with
    /// (its Type with the Type's attributes, its values with their attributes, and each resolved reference
    /// with the referenced object's Type), for the objects deletion detection marks deleted (#2521). Ids not found are left
    /// out.
    /// </summary>
    Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForDeletionDetectionAsync(int connectedSystemId, IReadOnlyCollection<Guid> csoIds);

    /// <summary>
    /// Gets a CSO by its secondary external ID attribute value.
    /// Used during confirming imports to match exported objects.
    /// </summary>
    Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAsync(int connectedSystemId, int objectTypeId, string secondaryExternalIdValue);

    /// <summary>
    /// Batch equivalent of <see cref="GetConnectedSystemObjectBySecondaryExternalIdAsync"/>: for many
    /// secondary external ID values at once, in one query per object type per page instead of one
    /// query per unmatched import object. See <c>IConnectedSystemRepository</c> for full parameter
    /// and matching documentation.
    /// </summary>
    Task<IReadOnlyList<(string Value, Guid ConnectedSystemObjectId, ConnectedSystemObjectStatus Status)>> GetConnectedSystemObjectsBySecondaryExternalIdValuesAsync(
        int connectedSystemId, int objectTypeId, int secondaryExternalIdAttributeId, IReadOnlyCollection<string> secondaryExternalIdValues);

    /// <summary>
    /// Gets a CSO by secondary external ID searching across all object types.
    /// </summary>
    Task<ConnectedSystemObject?> GetConnectedSystemObjectBySecondaryExternalIdAnyTypeAsync(int connectedSystemId, string secondaryExternalIdValue);

    /// <summary>
    /// SPEC-1082 D8: bulk-loads all CSO import state for a Connected System into a lightweight
    /// dictionary, keyed by <c>CsoLookupKey</c> ("cso:{connectedSystemId}:{attributeId}:{value}", the value
    /// folded unless the anchor attribute is case-exact). This is the lookup phase of the import pipeline:
    /// it answers "does this CSO exist?" in O(1) without loading full entity graphs, and carries the stored
    /// content hash, schema fingerprint, status and partition so a Full Import can evaluate the SPEC-1082 skip
    /// predicate for every matched object without any additional database round trip.
    /// </summary>
    Task<Dictionary<string, CsoImportStateLookupEntry>> GetAllCsoImportStateLookupAsync(int connectedSystemId);

    /// <summary>
    /// #2705: the entries <see cref="GetAllCsoImportStateLookupAsync"/> would hold for just the given External IDs, keyed
    /// the same way, so a Delta Import can look up the handful of objects a page returns instead of loading every object
    /// JIM holds. A key absent from the result names no object, exactly as one absent from the whole lookup does. See
    /// <c>IConnectedSystemRepository</c> for how each value is matched.
    /// </summary>
    /// <remarks>
    /// A probe whose attribute ignores case must carry an ASCII key (<c>CsoLookupKey.CanBeLookedUpInDatabase</c>), and,
    /// where the key holds a letter a character outside ASCII folds to (<c>CsoLookupKey.DependsOnDatabaseFolding</c>), the
    /// caller must have confirmed <see cref="DoesDatabaseFoldCaseLikeIdentifierKeyAsync"/>: only then does the database's
    /// folding agree with JIM's for every stored value the key could name. Any other probe needs
    /// <see cref="GetAllCsoImportStateLookupAsync"/>.
    /// </remarks>
    /// <exception cref="ArgumentException">A probe ignoring case carries a key outside ASCII.</exception>
    Task<Dictionary<string, CsoImportStateLookupEntry>> GetCsoImportStateLookupByExternalIdsAsync(int connectedSystemId, IReadOnlyCollection<CsoExternalIdProbe> probes);

    /// <summary>
    /// SPEC-1082 D6: the ONLY code path permitted to write <see cref="ConnectedSystemObject.ImportStateHash"/>
    /// and <see cref="ConnectedSystemObject.ImportStateFingerprint"/>. Callers MUST invoke this
    /// strictly after the batch's attribute-value writes for the given CSOs have committed
    /// (stamp-ordering invariant): stamping before the values it describes have committed would let
    /// a crash between the two leave a hash that lies about the CSO's content. Does NOT touch
    /// <see cref="ConnectedSystemObject.LastUpdated"/> (the #891 Full Synchronisation watermark).
    /// A no-op for an empty list.
    /// </summary>
    Task StampImportStateAsync(IReadOnlyCollection<(Guid CsoId, Guid? Hash, Guid? Fingerprint)> stamps);

    /// <summary>
    /// Batch-loads full CSO entity graphs by their IDs.
    /// Returns CSOs with Type.Attributes and AttributeValues.Attribute populated (CSOs of the same
    /// type sharing one Type instance); ReferenceValue navigations are deliberately NOT loaded (#917).
    /// Used as the hydration phase of the import pipeline after the lookup phase identifies which CSOs exist.
    /// </summary>
    Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds);

    /// <summary>
    /// #2817: <see cref="GetConnectedSystemObjectsByIdsAsync(int, IEnumerable{Guid})"/>, leaving out the values of the
    /// named attributes except the named values: a Delta Import loads, of a large group's member attribute, only the values
    /// <see cref="GetHeldReferenceValueAnswersAsync"/> said it could still decide either way.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the objects belong to.</param>
    /// <param name="csoIds">The objects to load.</param>
    /// <param name="excludedAttributeIds">The attributes whose values are left out.</param>
    /// <param name="includedValueIds">Values of those attributes to load all the same.</param>
    Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int> excludedAttributeIds, IReadOnlyCollection<Guid> includedValueIds);

    /// <summary>
    /// #2817: answers, in one round trip, which values each named multi-valued reference attribute holds that none of the
    /// imported values match exactly, which imported values no held value matches exactly, and which held values name an
    /// object whose External ID equals an unmatched imported value through <c>lower()</c>. The database compares every
    /// member of a group; the Worker reads only what is left undecided (see <see cref="HeldReferenceValueAnswer"/>).
    /// </summary>
    /// <param name="questions">At most one per object and attribute.</param>
    /// <returns>One answer per question, in the questions' order.</returns>
    Task<List<HeldReferenceValueAnswer>> GetHeldReferenceValueAnswersAsync(IReadOnlyList<HeldReferenceValueQuestion> questions);

    /// <summary>
    /// #2818: answers Drift Detection's questions about attributes a Delta Synchronisation loaded without their values: for
    /// each, which Metaverse Objects the held values resolve to that are not expected, which expected ones none resolves
    /// to, and how the values are held (<see cref="DriftHeldReferenceAnswer"/>), comparing every value in the database and
    /// returning only those the two sides disagree on. One round trip, reading one snapshot.
    /// </summary>
    /// <param name="questions">The questions, from <c>DriftDetectionService.PlanHeldReferenceQuestions</c>.</param>
    /// <returns>One answer per question, in the questions' order.</returns>
    Task<List<DriftHeldReferenceAnswer>> GetDriftHeldReferenceAnswersAsync(IReadOnlyList<DriftHeldReferenceQuestion> questions);

    /// <summary>
    /// #2836: which of <paramref name="questions"/> name an attribute the object holds exactly as imported: every value
    /// it holds keeps, byte for byte, the string of a different one of the question's values, and every one of those
    /// values is kept. For such a question <see cref="GetHeldReferenceValueAnswersAsync"/> would leave nothing undecided
    /// (its answer would be empty), so it need not be asked; any other question is left to it. Cheaper than asking, since
    /// it sends no imported value to the database: a confirming Delta Import, after an export whose optimistic apply
    /// already wrote the change, finds every group current and would otherwise pay to compare every member.
    /// </summary>
    /// <param name="questions">At most one per object and attribute.</param>
    /// <returns>The object and attribute of each question held exactly as imported.</returns>
    Task<HashSet<(Guid ConnectedSystemObjectId, int AttributeId)>> GetReferenceAttributesHeldAsImportedAsync(IReadOnlyList<HeldReferenceValueQuestion> questions);

    /// <summary>
    /// Loads CSOs by ID, untracked, with their attribute values, each value's attribute definition and, for a
    /// reference value, the referenced Connected System Object. Pending Export reconciliation reads the lighter
    /// <see cref="GetConnectedSystemObjectsCoreByIdsNoTrackingAsync"/> instead.
    /// </summary>
    Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds);

    /// <summary>
    /// Core-weight load of CSOs by ID for Pending Export reconciliation (#2669): untracked, with their attribute values
    /// and each value's attribute definition, but not the Connected System Objects a reference value names (its
    /// <c>ReferenceValue</c> navigation is left null; <c>ReferenceValueId</c> and <c>UnresolvedReferenceValue</c> are
    /// loaded, and are all reconciliation compares).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the objects belong to.</param>
    /// <param name="csoIds">The objects to load.</param>
    /// <param name="excludedAttributeIds">Attributes whose values are left out (#2669): reconciliation probes them
    /// instead (<see cref="GetReconciliationProbeValuesAsync"/>). Null or empty loads every value.</param>
    Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(int connectedSystemId, IEnumerable<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null);

    /// <summary>
    /// Answers Pending Export reconciliation's questions about multi-valued reference attributes (#2669): for each
    /// question, the stored rows that could match one of its changes (a superset; the engine judges them) and, when
    /// asked, how many values the attribute holds, capped at two. Exactly one answer per question, in no particular
    /// order. Each way of matching is an index lookup on what is sought, so the cost follows the changes being confirmed,
    /// not the membership of the groups they belong to.
    /// </summary>
    Task<List<ProbedAttributeValues>> GetReconciliationProbeValuesAsync(IReadOnlyCollection<ReconciliationProbeQuestion> questions);

    /// <summary>
    /// Whether the database's <c>lower()</c> folds every character that JIM's own identifier folding turns into ASCII
    /// exactly as JIM does (<c>IdentifierKey.FoldingCheckSample</c>, #2669). Reconciliation asks the database to match a
    /// reference ignoring case only when it does; otherwise those references are loaded and compared in .NET.
    /// </summary>
    Task<bool> DoesDatabaseFoldCaseLikeIdentifierKeyAsync();

    /// <summary>
    /// Summary-tier lookup of the external ID and object type name for the given CSOs, keyed by CSO ID.
    /// Projects only the external-ID attribute value (correlated scalar subqueries keyed on the CSO's
    /// external-ID attribute) and the type name, never the full attribute-value collection, so it stays
    /// cheap even for large-membership group CSOs. Used to snapshot reference-recall RPEIs at end of run.
    /// </summary>
    Task<Dictionary<Guid, ConnectedSystemObjectDisplaySnapshot>> GetConnectedSystemObjectDisplaySnapshotsAsync(IReadOnlyCollection<Guid> csoIds);

    /// <summary>
    /// Gets multiple CSOs by their external ID attribute values (batch lookup).
    /// Returns a dictionary keyed by the string representation of the attribute value.
    /// Used during import to batch-match incoming objects.
    /// </summary>
    Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsByAttributeValuesAsync(int connectedSystemId, int attributeId, IEnumerable<string> attributeValues);

    /// <summary>
    /// Gets multiple CSOs by secondary external ID values (batch lookup, any object type).
    /// Returns a dictionary keyed by the secondary external ID value.
    /// </summary>
    Task<Dictionary<string, ConnectedSystemObject>> GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync(int connectedSystemId, IEnumerable<string> secondaryExternalIdValues);

    /// <summary>
    /// As <see cref="GetConnectedSystemObjectsByAttributeValuesAsync"/>, answering with each object's id alone: the same
    /// objects, matched the same way (each value read through the attribute's own data type, #1285, text compared as the
    /// attribute declares, #2051), keyed by the value asked for. Loads and tracks no object, so a Full Import that resolves
    /// each unit's references against what earlier units saved (#2521) holds nothing it did not read itself.
    /// </summary>
    Task<Dictionary<string, Guid>> GetConnectedSystemObjectIdsByAttributeValuesAsync(int connectedSystemId, int attributeId, IEnumerable<string> attributeValues);

    /// <summary>
    /// As <see cref="GetConnectedSystemObjectsBySecondaryExternalIdAnyTypeValuesAsync"/>, answering with each object's id
    /// alone, keyed by the value asked for. Loads and tracks no object (#2521).
    /// </summary>
    Task<Dictionary<string, Guid>> GetConnectedSystemObjectIdsBySecondaryExternalIdAnyTypeValuesAsync(int connectedSystemId, IEnumerable<string> secondaryExternalIdValues);

    /// <summary>
    /// The given objects' reference values still held by identifier alone: an unresolved reference value and no referenced
    /// object's id. What a Full Import's end-of-run reference sweep reads of the objects it saved with references to objects
    /// it had not saved yet (#2521).
    /// </summary>
    Task<List<OutstandingReferenceValue>> GetOutstandingReferenceValuesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Writes what a Full Import's end-of-run reference sweep resolved (#2521): each value is given its referenced object's
    /// id where it still has none, and so is the value of the change record the run wrote for it (the holding object's
    /// execution item's change record, under the same attribute, naming the same identifier and marked as an unresolved
    /// reference), which loses that mark. Tracked instances of either are brought into line. Returns how many values were
    /// resolved.
    /// </summary>
    Task<int> ApplyOutstandingReferenceResolutionsAsync(IReadOnlyList<OutstandingReferenceResolution> resolutions);

    /// <summary>
    /// Re-opens references a Full Import's unit resolved to objects an Object Type change then retired (#2521, #2049): each
    /// value of the given objects naming one of the retired objects, and still holding the identifier it was read by, loses
    /// the id, and so does the value the given execution items' change records added for it, which is marked as a reference
    /// still to resolve. The end-of-run sweep then resolves them as it resolves every reference saved by identifier, as the
    /// whole run's in-memory resolution did with the replacement in hand. Tracked instances of either are brought into line.
    /// Returns how many values were re-opened.
    /// </summary>
    Task<int> ReopenReferencesToRetiredObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<Guid> retiredConnectedSystemObjectIds,
        IReadOnlyCollection<Guid> executionItemIds);

    /// <summary>
    /// Gets all external ID attribute values of type int for a Connected System and object type.
    /// Used during import to build the full set of known external IDs for deletion detection.
    /// </summary>
    Task<List<int>> GetAllExternalIdAttributeValuesOfTypeIntAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);

    /// <summary>
    /// Gets all external ID attribute values of type string.
    /// </summary>
    Task<List<string>> GetAllExternalIdAttributeValuesOfTypeStringAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);

    /// <summary>
    /// Gets all external ID attribute values of type Guid.
    /// </summary>
    Task<List<Guid>> GetAllExternalIdAttributeValuesOfTypeGuidAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);

    /// <summary>
    /// Gets all external ID attribute values of type long.
    /// </summary>
    Task<List<long>> GetAllExternalIdAttributeValuesOfTypeLongAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);

    /// <summary>
    /// Gets all external ID attribute values of type decimal. Oracle's <c>NUMBER</c> is discovered as
    /// Decimal, so this covers the ordinary sequence-backed primary key on that provider (#1283).
    /// Equal decimals hash equally regardless of scale, so the caller may set-compare these directly.
    /// </summary>
    Task<List<decimal>> GetAllExternalIdAttributeValuesOfTypeDecimalAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);

    /// <summary>
    /// Returns every Pending Export for the given Connected System Object Type (and optionally
    /// partition) that is a Create, Status Exported or ExportNotConfirmed (an earlier complete read already found it unlisted, #3247), targeting a Connected System Object still Status
    /// PendingProvisioning: an exported Create whose confirming import has not yet reported the object
    /// back. Ordinary deletion detection excludes PendingProvisioning Connected System Objects outright
    /// (they have no External ID yet to compare), so this is a separate, deliberately narrow query used
    /// only by the "unseen exported Create" retry step of an import that read every object
    /// (<see cref="JIM.Application.Interfaces.ISyncEngine.IsExportedCreateUnseenByCompleteRead"/>): the
    /// caller compares each returned Pending Export's Connected System Object External Id against the
    /// run's own imported set to decide whether the Create was genuinely unseen.
    /// <para>
    /// Loads the full graph, so the retry step calls this only for candidates the lean
    /// <see cref="GetExportedCreatePendingExportRetryCandidateSummariesAsync"/> projection has already
    /// decided are genuinely unseen: <paramref name="pendingExportIds"/> narrows this same eligibility
    /// query to exactly those, rather than re-loading every candidate a second time.
    /// </para>
    /// </summary>
    /// <param name="pendingExportIds">When supplied, restricts the result to these Pending Export ids
    /// (still subject to every other filter above). Null loads every eligible candidate, as before.</param>
    Task<List<PendingExport>> GetExportedCreatePendingExportsForPendingProvisioningCsosAsync(int connectedSystemId, int objectTypeId, int? partitionId = null, IReadOnlyCollection<Guid>? pendingExportIds = null);

    /// <summary>
    /// Lean, Summary-tier equivalent of <see cref="GetExportedCreatePendingExportsForPendingProvisioningCsosAsync"/>:
    /// identical eligibility (Connected System, Create, Status Exported or ExportNotConfirmed, Connected System Object not null
    /// and Pending Provisioning, Object Type, optional partition), but returns only the Pending Export id,
    /// the Connected System Object id, and the Connected System Object's primary External Id value as
    /// typed nullable columns - never the full Pending Export / attribute-change / Connected System
    /// Object / attribute-value graph. A Full Import's unseen exported-Create retry step uses this to
    /// decide, for every candidate, whether the run saw the object, and only loads the full graph for the
    /// (usually far smaller, often empty) subset genuinely unseen.
    /// </summary>
    Task<List<PendingExportRetryCandidateSummary>> GetExportedCreatePendingExportRetryCandidateSummariesAsync(int connectedSystemId, int objectTypeId, int? partitionId = null);

    /// <summary>
    /// Loads CSOs by ID for cross-page reference resolution.
    /// Only loads CSOs and their attribute values — no navigation properties beyond that.
    /// </summary>
    Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsForReferenceResolutionAsync(IList<Guid> csoIds);

    /// <summary>
    /// Gets the string representations of reference attribute values for a CSO.
    /// Used during cross-page reference resolution to find unresolved references.
    /// </summary>
    Task<Dictionary<Guid, string>> GetReferenceExternalIdsAsync(Guid csoId);

    /// <summary>
    /// Batched form of <see cref="GetReferenceExternalIdsAsync"/>: gets the reference external ID
    /// lookups for a whole page of CSOs in one query, keyed by owning CSO ID. Every requested ID
    /// is present in the result (empty dictionary when the CSO has no resolved references).
    /// Import processing previously issued the single-CSO variant once per existing object
    /// (535K round trips at Scale500k25kGroups); callers with a hydrated page should use this instead.
    /// </summary>
    /// <param name="csoIds">The objects whose references are looked up.</param>
    /// <param name="excludedAttributeIds">Attributes whose references are left out (#2817): those a Delta Import loaded only
    /// in part, whose answer carries the External IDs it needs. Null or empty leaves nothing out.</param>
    Task<Dictionary<Guid, Dictionary<Guid, string>>> GetReferenceExternalIdsForCsosAsync(IReadOnlyCollection<Guid> csoIds,
        IReadOnlyCollection<int>? excludedAttributeIds = null);

    /// <summary>
    /// Gets the Connected System ID of each CSO joined to a specific MVO across all Connected Systems:
    /// one entry per CSO, duplicates preserved when a system holds multiple joined CSOs.
    /// Used by the MVO deletion rule evaluation to determine both how many connectors remain and which
    /// systems they belong to after a disconnection (#119). Replaces the previous count-only query.
    /// </summary>
    Task<List<int>> GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(Guid metaverseObjectId);

    /// <summary>
    /// Gets the count of CSOs joined to a specific MVO within a single Connected System.
    /// Used during join validation to check maximum join cardinality.
    /// </summary>
    Task<int> GetConnectedSystemObjectCountByMvoAsync(int connectedSystemId, Guid metaverseObjectId);

    /// <summary>
    /// The batch form of <see cref="GetConnectedSystemObjectCountByMvoAsync"/> for a page of import joins (#2020): how
    /// many Connected System Objects of the Connected System are joined to each of the Metaverse Objects, in one round
    /// trip. A Metaverse Object with none is absent.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, int>> GetConnectedSystemObjectCountsByMvoAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds);

    #endregion

    #region Connected System Object — Writes

    /// <summary>
    /// Bulk creates CSOs with their attribute values.
    /// Uses raw SQL bulk operations in production for performance.
    /// </summary>
    /// <param name="connectedSystemObjects">CSOs to create.</param>
    /// <param name="previouslyCommittedCsoIds">IDs of CSOs already committed in prior batches.
    /// When set, ReferenceValueId FKs pointing to these IDs are preserved (not nulled) during
    /// bulk insert, eliminating the need for post-hoc FixupCrossBatchReferenceIdsAsync.</param>
    Task CreateConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects, HashSet<Guid>? previouslyCommittedCsoIds = null);

    /// <summary>
    /// Readies Connected System Objects for a create without writing anything: gives each object and attribute value an
    /// id where it has none, and settles each reference value's id as the create will write it (a reference to an object
    /// of this batch or an earlier one keeps or takes its id; one to an object not yet written loses it). Run it before
    /// building the objects' change records, so they record the references the create writes (#2909). Idempotent; the
    /// create writers run it again themselves.
    /// </summary>
    /// <param name="connectedSystemObjects">The objects about to be created.</param>
    /// <param name="previouslyCommittedCsoIds">The ids of objects committed by earlier batches.</param>
    void PrepareConnectedSystemObjectsForCreate(List<ConnectedSystemObject> connectedSystemObjects, HashSet<Guid>? previouslyCommittedCsoIds = null);

    /// <summary>
    /// Writes an import's batch of new Connected System Objects together with its history (#2909): the objects and their
    /// attribute values, and the batch's Run Profile Execution Items with their outcomes, causal edges, match candidates,
    /// stat counters and the change records they carry (<see cref="ActivityRunProfileExecutionItem.ConnectedSystemObjectChange"/>).
    /// Writes exactly what <see cref="CreateConnectedSystemObjectsAsync"/>, then <see cref="BulkInsertRpeisAsync"/>, then
    /// <see cref="PersistRpeiCsoChangesAsync"/> write. A batch large enough for parallel writes is written as two
    /// concurrent parts on connections of their own (the objects and values; the items and change records, partitioned by
    /// row as the values are); a smaller one in one transaction. Either way a failure leaves nothing of the batch: no
    /// object without its history, and no history without its objects.
    /// </summary>
    /// <param name="connectedSystemObjects">The objects to create.</param>
    /// <param name="rpeis">The batch's execution items, each carrying its object's change record when change tracking
    /// records one.</param>
    /// <param name="previouslyCommittedCsoIds">The ids of objects committed by earlier batches; see
    /// <see cref="CreateConnectedSystemObjectsAsync"/>.</param>
    /// <returns>True if the items were written by raw SQL, outside the change tracker; false if they remain tracked (the
    /// in-memory test repository), as <see cref="BulkInsertRpeisAsync"/> reports.</returns>
    Task<bool> CreateConnectedSystemObjectsWithHistoryAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<ActivityRunProfileExecutionItem> rpeis,
        HashSet<Guid>? previouslyCommittedCsoIds = null);

    /// <summary>
    /// Bulk updates CSOs with their attribute values.
    /// Uses raw SQL bulk operations in production for performance.
    /// </summary>
    Task UpdateConnectedSystemObjectsAsync(
        List<ConnectedSystemObject> connectedSystemObjects,
        List<(Guid CsoId, ConnectedSystemObjectAttributeValue Value)>? pendingAdditions = null,
        List<Guid>? pendingRemovalIds = null);

    /// <summary>
    /// Updates only the join state fields (MetaverseObjectId, JoinType, Status) on CSOs
    /// without touching their attribute values. Used after join/projection operations.
    /// When <paramref name="synchronisationPendingSeenRowVersions"/> names an object, its synchronisation-pending mark
    /// (#2092) is cleared in the same statement, but only while the row's <c>xmin</c> still equals the version given:
    /// the join-state write moves the row's version, so a guarded clear issued after it could never apply.
    /// </summary>
    /// <returns>The number of objects whose synchronisation-pending mark was cleared.</returns>
    Task<int> UpdateConnectedSystemObjectJoinStatesAsync(List<ConnectedSystemObject> connectedSystemObjects,
        IReadOnlyDictionary<Guid, uint>? synchronisationPendingSeenRowVersions = null);

    /// <summary>
    /// Clears the <c>ScopeReviewPending</c> flag on CSOs the sync engine has re-evaluated (issue #892). Called at page
    /// flush. No-op when <paramref name="ids"/> is empty.
    /// </summary>
    Task ClearConnectedSystemObjectScopeReviewPendingAsync(IReadOnlyCollection<Guid> ids);

    /// <summary>
    /// Sets <c>DerivedInputChangePending</c> (#1750, "Position 2") on the Connected System Objects joined to each
    /// mark's Metaverse Object in the mark's Connected System: those systems' import Synchronisation Rules host a
    /// Metaverse-Derived Attribute Flow reading a Metaverse attribute that changed, so their next synchronisation,
    /// delta included, must re-evaluate the object. Every matched row is written, already-marked ones included, so its
    /// <c>xmin</c> moves: a hosting-system run that loaded the object before this mark then cannot clear it (see
    /// <see cref="ClearConnectedSystemObjectMarksAsync"/>). One bulk statement for the whole batch,
    /// called at page flush; duplicate marks are harmless and an unjoined system has nothing to mark. Tracked instances
    /// of the marked rows are brought into line so a later save cannot write the stale value back. No-op when
    /// <paramref name="marks"/> is empty.
    /// </summary>
    /// <returns>The number of objects newly marked (rows already marked are re-marked but not counted).</returns>
    Task<int> MarkConnectedSystemObjectsDerivedInputChangePendingAsync(IReadOnlyCollection<DerivedInputChangeMark> marks);

    /// <summary>
    /// Sets <c>SynchronisationPending</c> (#2092) on the Connected System Objects joined to each mark's Metaverse Object
    /// in the mark's Connected System, so that system's next synchronisation, delta included, processes them although
    /// their own data has not changed (#2309): a Unique Value Generation commit loser, whose value the next
    /// synchronisation must move to another candidate. Every matched row is written, already-marked ones included, so
    /// its <c>xmin</c> moves and a run that loaded the object earlier cannot clear the mark. Call after the change the
    /// mark announces is persisted, and after the page's join-state write, so an object joined this page is found. One
    /// bulk statement; tracked instances of the marked rows are brought into line. No-op when <paramref name="marks"/>
    /// is empty.
    /// </summary>
    /// <returns>The number of objects newly marked (rows already marked are re-marked but not counted).</returns>
    Task<int> MarkConnectedSystemObjectsSynchronisationPendingAsync(IReadOnlyCollection<SynchronisationPendingMark> marks);

    /// <summary>
    /// Sets <c>SynchronisationPending</c> (#2092) on the objects of a Connected System that share a match record
    /// (<c>SharedMatchMetaverseObjectId</c>, #3334) with another of its objects a Delta Synchronisation from
    /// <paramref name="modifiedSince"/> selects: marked, or created or updated since then. Called before that run counts
    /// and loads anything, so the objects an ambiguous match left unjoined beside a changed one are processed in the same
    /// run, and the run's guarded clear removes the mark once it has. Objects already selected are left as they are. One
    /// statement over the partial index; tracked instances of the marked rows are brought into line.
    /// </summary>
    /// <returns>The number of objects newly marked.</returns>
    Task<int> MarkSharedMatchPartnersSynchronisationPendingAsync(int connectedSystemId, DateTime modifiedSince);

    /// <summary>
    /// Writes the shared-match record (<c>SharedMatchMetaverseObjectId</c>, #3334) of each Connected System Object
    /// named: the Metaverse Object an ambiguous import match left it unjoined beside another object for, or null to clear
    /// it. Call at page flush after the guarded mark clears, which this write would otherwise defeat by moving the rows'
    /// version. One statement; tracked instances are brought into line. No-op when <paramref name="records"/> is empty.
    /// </summary>
    Task UpdateConnectedSystemObjectSharedMatchesAsync(IReadOnlyDictionary<Guid, Guid?> records);

    /// <summary>
    /// Writes when JIM disabled each Connected System Object named (<c>DisabledByJimAt</c>, #3356), or null once it has
    /// been enabled since. One statement; tracked instances are brought into line. No-op when <paramref name="records"/>
    /// is empty.
    /// </summary>
    Task UpdateConnectedSystemObjectDisabledByJimAsync(IReadOnlyDictionary<Guid, DateTime?> records);

    /// <summary>
    /// Clears the synchronisation-pending mark (#2092) and the derived-input mark (#1750), each where the request asks,
    /// on Connected System Objects a synchronisation has processed, each only while the row's <c>xmin</c> still equals
    /// the version the synchronisation read when it loaded the object. A row written since then (an import committing a
    /// further change, another run re-marking it) keeps its marks and is processed by the next run. One statement for
    /// the batch, called at page flush; tracked instances of the cleared rows are brought into line. No-op when
    /// <paramref name="clears"/> is empty.
    /// </summary>
    Task<ConnectedSystemObjectMarkClearResult> ClearConnectedSystemObjectMarksAsync(IReadOnlyCollection<ConnectedSystemObjectMarkClear> clears);

    /// <summary>
    /// Records attribute values a successful export gave Connected System Objects: the External ID a Create was assigned,
    /// and the Secondary External ID (the distinguished name, for LDAP) a Create or a rename left the object with. The
    /// new values are inserted; the rows they supersede (<paramref name="supersededValueIds"/>, the object's previous
    /// value of the same attribute) are deleted in the same transaction, so the object is never left holding both, or
    /// neither. Tracked instances of the superseded rows are detached.
    /// </summary>
    /// <param name="updates">Each object and the new attribute values to insert for it.</param>
    /// <param name="supersededValueIds">The ids of the stored attribute values the new ones replace; none by default.</param>
    Task UpdateConnectedSystemObjectsWithNewAttributeValuesAsync(List<(ConnectedSystemObject cso, List<ConnectedSystemObjectAttributeValue> newAttributeValues)> updates,
        IReadOnlyCollection<Guid>? supersededValueIds = null);

    /// <summary>
    /// Records the Partition each Connected System Object is in (#2723): an object a successful export created or
    /// renamed, placed by its Connector from the name it was written with. Writes <c>PartitionId</c> alone, in one
    /// statement, and only on rows where it differs. Nothing else about the object changes, so it is not marked for
    /// synchronisation (<c>SynchronisationPending</c>) and keeps its import state hash: where an object is changes
    /// nothing a synchronisation or an import reads. Tracked instances of the written rows are brought into line. No-op
    /// when <paramref name="placements"/> is empty.
    /// </summary>
    /// <param name="placements">Each object and the Partition to record for it.</param>
    /// <returns>The number of objects whose Partition changed.</returns>
    Task<int> UpdateConnectedSystemObjectPartitionsAsync(IReadOnlyCollection<(Guid ConnectedSystemObjectId, int PartitionId)> placements);

    /// <summary>
    /// Persists an optimistic export apply delta (issue #1079): bulk-inserts newly exported
    /// attribute value rows and bulk-deletes superseded ones. Touches NO parent CSO row (Status,
    /// LastUpdated and every other CSO field are left exactly as they were): keeping a no-op
    /// confirming import out of the next Delta Synchronisation depends on LastUpdated staying
    /// untouched here. Callers are responsible for keeping the in-memory
    /// Connected System Object graph in sync with the persisted delta afterwards.
    /// <para>
    /// SPEC-1082 D9: also nulls <see cref="ConnectedSystemObject.ImportStateHash"/> and
    /// <see cref="ConnectedSystemObject.ImportStateFingerprint"/> for every CSO in
    /// <paramref name="affectedCsoIds"/>, set-based, in the SAME persistence call. This mutates
    /// attribute values outside the Full Import stamp path (D6/D7), so any stored hash describing
    /// the CSO's prior content is no longer trustworthy.
    /// </para>
    /// <para>
    /// <paramref name="affectedCsoIds"/> is every object the batch exported to, including one with
    /// nothing to add or remove (#3247): its export awaits confirmation, and with its hash cleared the
    /// next Full Import compares it rather than skipping it as unchanged. With no values to write the
    /// call still clears those objects' import state.
    /// </para>
    /// </summary>
    Task ApplyExportedAttributeValuesAsync(List<ConnectedSystemObjectAttributeValue> additions, List<Guid> removalValueIds, IReadOnlyCollection<Guid> affectedCsoIds);

    /// <summary>
    /// Deletes Connected System Objects, their attribute values and the rows the database cascades with them, by id
    /// and in a fixed number of statements however many objects go (#2669). Writes no change records: callers build
    /// them beforehand (the quiet deletion persists its own; the execution-item path links them to its items).
    /// <para>
    /// Implementations must clear other rows' references to the objects that the database does not clear itself,
    /// and leave the change tracker matching the database: the objects, their values and the rows cascaded with them
    /// no longer tracked, and every tracked foreign key the database set to null set to null, so a later save writes
    /// nothing. The objects need not be tracked, and nothing they refer to may be attached.
    /// </para>
    /// <para>
    /// Another Connected System Object left holding a reference value whose link this clears is marked pending
    /// synchronisation (#3205), whether or not it was already marked, so its row version moves: what it flows has
    /// changed (a group has one member fewer) though no import wrote it, and the next synchronisation must process it.
    /// The value keeps the identifier it was imported as.
    /// </para>
    /// </summary>
    Task DeleteConnectedSystemObjectsAsync(List<ConnectedSystemObject> connectedSystemObjects);

    /// <summary>
    /// Resolves the given Connected System's outstanding CSO reference values: those holding a reference by identifier
    /// (<see cref="ConnectedSystemObjectAttributeValue.UnresolvedReferenceValue"/>) but no referenced object's id,
    /// because the import could not resolve them when it wrote them (the object arrives in a later run, or a later
    /// batch), or because the object they named was deleted, which clears the id and keeps the identifier (#3205).
    /// <para>
    /// Each is matched against the Secondary External ID values of CSOs in the same Connected System, ignoring case
    /// unless the target's attribute is case-exact. One that matches none is then matched against External ID values
    /// (#3205), where the import's own lookup would resolve it that way (#1285): against the External ID of the Object
    /// Type its Reference attribute declares as its target, or, where the attribute declares none and its own Object
    /// Type has no text Secondary External ID, against the External ID of every Object Type of the Connected System.
    /// The identifier is read as the External ID attribute's data type (text ignoring case unless that attribute is
    /// case-exact, #2051; a Guid, whole number or decimal by value), and one that cannot be read as that type matches
    /// nothing of it. An identifier that objects of more than one Object Type carry is ambiguous and is not resolved.
    /// A value that matches nothing stays outstanding for a later run, and a value already holding an id is never
    /// re-pointed.
    /// </para>
    /// <para>
    /// Every Connected System Object holding a value this resolves is marked pending synchronisation, in the same
    /// transaction as the id and whether or not it was already marked, so its row version moves (#3205): what it flows
    /// has changed (a group has a member it did not) though no import wrote it, so nothing else would have a Delta
    /// Synchronisation process it. This is what brings a member deleted in a source system and restored under the same
    /// identifier back to its group: the import creates a new object for the member and saves nothing of the group.
    /// </para>
    /// <para>
    /// When nothing is outstanding, which is the usual case, the objects references could name are not read at all.
    /// Resolutions are applied in bounded batches so each statement stays inside the bulk command timeout regardless
    /// of backlog size. Returns the count of resolved references.
    /// </para>
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose reference values to resolve.</param>
    /// <param name="batchSize">Rows updated per statement; null uses the implementation default.</param>
    Task<int> FixupCrossBatchReferenceIdsAsync(int connectedSystemId, int? batchSize = null);

    /// <summary>
    /// Resolves the reference values in CSO change records (ConnectedSystemObjectChangeAttributeValues) that were
    /// written without their referenced object's id, which the writer marks
    /// <see cref="ConnectedSystemObjectChangeAttributeValue.IsUnresolvedReference"/>: the referenced object's row did
    /// not exist yet (a later batch writes it), or the reference named no object when it was recorded. A value naming its
    /// object by display text holds no identifier to match, so it is never marked and never read here. The DN in
    /// StringValue is matched against the secondary external ID attribute values of CSOs in the same Connected System,
    /// ignoring case unless the target's attribute is case-exact; writing the id clears the mark, and a value that
    /// matches nothing stays marked for a later run. A value written with its id is never read, so one whose object
    /// is deleted later keeps the DN it was recorded with rather than being re-pointed at a later object reusing it.
    /// Resolutions are applied in bounded batches so each statement stays inside the bulk command timeout regardless
    /// of backlog size (a Scale500k25kGroups run accumulates millions of unresolved rows).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose change records to resolve.</param>
    /// <param name="batchSize">Rows updated per statement; null uses the implementation default.</param>
    Task<int> FixupCrossBatchChangeRecordReferenceIdsAsync(int connectedSystemId, int? batchSize = null);

    /// <summary>
    /// Tactical fixup: populates ReferenceValueId on MetaverseObjectAttributeValues where the FK is
    /// null but the referenced MVO exists. EF does not reliably infer the FK from the ReferenceValue
    /// navigation when entities are managed via explicit state (Entry().State = Added/Modified).
    /// This will be retired when MVO persistence is converted to direct SQL.
    /// </summary>
    Task<int> FixupMvoReferenceValueIdsAsync(IReadOnlyList<(Guid MvoId, int AttributeId, Guid TargetMvoId)> fixups);

    #endregion

    #region Object Matching — Data Access

    /// <summary>
    /// Finds the distinct Metaverse Objects of a type that hold any of <paramref name="values"/> for an attribute: the
    /// lookup behind an Object Matching Rule's import join (#2052). One query covers every value, so several values
    /// that all belong to one Metaverse Object are one match, and values belonging to different ones are several.
    /// </summary>
    /// <param name="valueType">The attribute's data type. The values are typed accordingly: <see cref="string"/>,
    /// <see cref="int"/>, <see cref="long"/>, <see cref="decimal"/> or <see cref="Guid"/>.</param>
    /// <param name="caseSensitive">For Text, whether a value must match case exactly.</param>
    /// <param name="take">The most ids to return, in id order. A caller deciding between one match and several asks
    /// for two.</param>
    Task<IReadOnlyList<Guid>> FindMetaverseObjectIdsByMatchValuesAsync(
        int metaverseObjectTypeId,
        int metaverseAttributeId,
        AttributeDataType valueType,
        IReadOnlyList<object> values,
        bool caseSensitive,
        int take);

    /// <summary>
    /// How many distinct Metaverse Objects <see cref="FindMetaverseObjectIdsByMatchValuesAsync"/> would find with no
    /// limit (#2052). Asked only when an ambiguous match finds more candidates than an Activity item lists.
    /// </summary>
    Task<int> CountMetaverseObjectsByMatchValuesAsync(
        int metaverseObjectTypeId,
        int metaverseAttributeId,
        AttributeDataType valueType,
        IReadOnlyList<object> values,
        bool caseSensitive);

    /// <summary>
    /// Loads a Metaverse Object found by <see cref="FindMetaverseObjectIdsByMatchValuesAsync"/>, with everything
    /// joining it needs.
    /// </summary>
    Task<MetaverseObject?> GetMetaverseObjectForJoinMatchAsync(Guid metaverseObjectId);

    /// <summary>
    /// The batch form of <see cref="FindMetaverseObjectIdsByMatchValuesAsync"/> for a page of import joins (#2020): for
    /// each of <paramref name="values"/> separately, the first <paramref name="takePerValue"/> distinct Metaverse Objects
    /// of the type holding it, in id order, compared exactly as the per-object lookup compares. Each row carries the
    /// caller's own value object, so the caller keys its answers by what it sought rather than by what the database
    /// holds.
    /// </summary>
    Task<IReadOnlyList<(object Value, Guid MetaverseObjectId)>> FindMetaverseObjectIdsByEachMatchValueAsync(
        int metaverseObjectTypeId,
        int metaverseAttributeId,
        AttributeDataType valueType,
        IReadOnlyList<object> values,
        bool caseSensitive,
        int takePerValue);

    /// <summary>
    /// The batch form of <see cref="GetMetaverseObjectForJoinMatchAsync"/> for a page of import joins (#2020): each
    /// Metaverse Object, loaded as that method loads it, keyed by id. An id with no row is absent.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, MetaverseObject>> GetMetaverseObjectsForJoinMatchAsync(IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// Export matching's lookup (MVO→CSO, #2052): for a single Object Matching Rule, finds every unjoined,
    /// Normal-status Connected System Object of the given type whose named attribute equals one of the
    /// given values, for one Metaverse Object or a whole page of them. See <c>IConnectedSystemRepository</c>
    /// for full parameter and eligibility documentation.
    /// </summary>
    Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId)>> GetExportMatchCandidateIdsAsync(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values);

    /// <summary>
    /// Streams every unjoined, Normal-status Connected System Object of the given type with its values for the given
    /// attributes, ordered by object: what an expression-sourced Object Matching Rule's export index is built from
    /// (#2052). See <c>IConnectedSystemRepository</c> for full documentation.
    /// </summary>
    IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamUnjoinedConnectedSystemObjectValues(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds);

    /// <summary>
    /// As <see cref="GetExportMatchCandidateIdsAsync"/>, for the Normal-status objects already joined to a Metaverse Object,
    /// each with that Metaverse Object's type (#3391): what export matching asks once it finds no unjoined object, so that
    /// an account held by an object of another type is reported rather than duplicated.
    /// </summary>
    Task<IReadOnlyList<(object Value, Guid ConnectedSystemObjectId, int MetaverseObjectTypeId)>> GetExportMatchJoinedObjectsAsync(
        int connectedSystemId,
        int connectedSystemObjectTypeId,
        string connectedSystemAttributeName,
        AttributeDataType dataType,
        bool caseSensitive,
        IReadOnlyCollection<object> values);

    /// <summary>
    /// As <see cref="StreamUnjoinedConnectedSystemObjectValues"/>, for the Normal-status objects joined to a Metaverse Object
    /// of any type but <paramref name="metaverseObjectTypeId"/> (#3391).
    /// </summary>
    IAsyncEnumerable<(Guid ConnectedSystemObjectId, IReadOnlyList<ConnectedSystemObjectAttributeValue> Values)> StreamConnectedSystemObjectValuesJoinedToOtherTypes(
        int connectedSystemId, int connectedSystemObjectTypeId, IReadOnlyCollection<int> attributeIds, int metaverseObjectTypeId);

    /// <summary>
    /// Hydrates a single export-matching candidate found by <see cref="GetExportMatchCandidateIdsAsync"/>.
    /// See <c>IConnectedSystemRepository</c> for full documentation.
    /// </summary>
    Task<ConnectedSystemObject?> GetConnectedSystemObjectForExportMatchAsync(Guid connectedSystemObjectId);

    #endregion

    #region Metaverse Object — Writes

    /// <summary>
    /// Returns up to <paramref name="maxResults"/> Metaverse Object ids flagged <c>ScopeReviewPending</c> by the
    /// Temporal Scope Reconciler (issue #892), for the sync engine to drain into export re-evaluation.
    /// </summary>
    Task<List<Guid>> GetMetaverseObjectIdsWithScopeReviewPendingAsync(int maxResults);

    /// <summary>
    /// Loads the given Metaverse Objects (no tracking) with their Type and attribute values, for export
    /// re-evaluation of Temporal Scope Reconciler-flagged objects (issue #892).
    /// </summary>
    Task<List<MetaverseObject>> GetMetaverseObjectsByIdsNoTrackingAsync(IEnumerable<Guid> ids);

    /// <summary>
    /// As <see cref="GetMetaverseObjectsByIdsNoTrackingAsync"/> but TRACKED, for callers that mutate and
    /// persist the loaded graph in the same context; see <c>IMetaverseRepository</c> for why the
    /// no-tracking variant cannot be persisted alongside tracked loads.
    /// </summary>
    Task<List<MetaverseObject>> GetMetaverseObjectsByIdsForUpdateAsync(IEnumerable<Guid> ids);

    /// <summary>
    /// The distinct ids of Metaverse Objects holding at least one attribute value contributed by the given
    /// Synchronisation Rule (selected by provenance, <c>ContributedBySyncRuleId</c>). Drives the rule
    /// deletion recall task (#1537), which must enumerate the affected objects before the rule's deletion
    /// severs the very provenance this selects on.
    /// </summary>
    Task<List<Guid>> GetMetaverseObjectIdsWithValuesContributedBySyncRuleAsync(int syncRuleId);

    /// <summary>
    /// The distinct ids of Metaverse Objects holding at least one attribute value contributed by the given
    /// Synchronisation Rule where the object holds no Connected System Object of the given Connected System:
    /// stranded by an earlier Connector Space clear (#1549). Drives the stranded-value sweep.
    /// </summary>
    /// <param name="syncRuleId">The Synchronisation Rule whose contributed values select the candidate objects.</param>
    /// <param name="connectedSystemId">The Connected System whose Connector Space was cleared.</param>
    Task<List<Guid>> GetMetaverseObjectIdsWithStrandedValuesContributedBySyncRuleAsync(int syncRuleId, int connectedSystemId);

    /// <summary>
    /// The cached display names of the given Metaverse Objects, keyed by id, for naming a referenced
    /// object in an export's unresolved-reference message without loading it (issue #1398). Objects
    /// that do not exist are absent from the result.
    /// </summary>
    Task<Dictionary<Guid, string?>> GetMetaverseObjectDisplayNamesAsync(IReadOnlyCollection<Guid> ids);

    /// <summary>
    /// Clears the <c>ScopeReviewPending</c> flag on Metaverse Objects the sync engine has re-evaluated for export
    /// scope (issues #892 and #1925), unless an export Synchronisation Rule has been created or updated since the run
    /// read its rules: the run evaluated these objects against rules that no longer stand, and the change that
    /// replaced them flagged the objects for review against the new configuration. Clearing then would lose that
    /// review, so nothing is cleared and the next run evaluates them again. The check and the clear are one
    /// statement, but it checks on the snapshot it took when it started, so a clear that cleared anything checks
    /// again once it has committed and, if a rule was saved under it, flags exactly the objects it just cleared
    /// again. A rule saved at any moment is therefore seen by the clear, seen by that second look, or runs its own
    /// flagging after the clear committed and finds the objects unflagged.
    /// <para>
    /// A flag is also kept on any object written since the run loaded it (#2615): a sign-in editing a person's
    /// profile, say, writes the row and flags it again, and the run's evaluation never saw that edit. Each object is
    /// cleared only while its row version (<c>xmin</c>) is still the one the run read, so the object is reviewed again
    /// by the next run instead of the edit going unreviewed.
    /// </para>
    /// </summary>
    /// <param name="seenRowVersions">The objects the run has re-evaluated, each with the row version
    /// (<c>MetaverseObject.xmin</c>) the run read when it loaded the object.</param>
    /// <param name="exportRulesReadWatermark">The newest Created or Last Updated stamp among the export
    /// Synchronisation Rules as the run read them (<c>ExportEvaluationCache.ExportRulesReadWatermark</c>); null when
    /// the run read none, in which case any export rule existing now counts as a change.</param>
    /// <returns>False when the flags were kept, or cleared and flagged again, because the export rules changed; true
    /// otherwise (including when <paramref name="seenRowVersions"/> is empty, and when individual flags were kept
    /// because their object was written since it was loaded).</returns>
    Task<bool> ClearMetaverseObjectScopeReviewPendingAsync(IReadOnlyDictionary<Guid, uint> seenRowVersions, DateTime? exportRulesReadWatermark);

    /// <summary>
    /// Clears, in one statement and without loading the objects, the <c>ScopeReviewPending</c> flag on every Metaverse
    /// Object whose type none of the given types covers (#2615). A review of such an object can neither provision nor
    /// deprovision anything, so keeping it flagged only costs the review. Guarded exactly as
    /// <see cref="ClearMetaverseObjectScopeReviewPendingAsync"/> is: nothing is cleared when an export Synchronisation
    /// Rule has been created or updated since the run read its rules, because that change flagged the objects for
    /// review against the rules as they now stand, and the rule may be the one that covers their type. It takes the same
    /// second look: once it has cleared anything it checks the rules again and, if one was saved under it, flags
    /// everything it cleared again.
    /// </summary>
    /// <param name="coveredMetaverseObjectTypeIds">The Metaverse Object Types an enabled export Synchronisation Rule
    /// covers, as the run read the rules. A disabled rule does not cover its type: it provisions and deprovisions
    /// nothing, and re-enabling it flags the whole type again (#1925).</param>
    /// <param name="exportRulesReadWatermark">As for <see cref="ClearMetaverseObjectScopeReviewPendingAsync"/>.</param>
    /// <returns>How many flags were left cleared: zero when the export rules changed, including when a rule saved while
    /// the statement ran led to everything it cleared being flagged again.</returns>
    Task<int> ClearMetaverseObjectScopeReviewPendingForUncoveredTypesAsync(IReadOnlyCollection<int> coveredMetaverseObjectTypeIds, DateTime? exportRulesReadWatermark);

    /// <summary>
    /// Flags every Metaverse Object of the given type <c>ScopeReviewPending</c>, so the next synchronisation of any
    /// Connected System re-evaluates each one's export scope (issue #1925). Set when an export Synchronisation Rule's
    /// configuration changes in a way that can move objects into or out of its scope (created, re-enabled,
    /// provisioning switched on, Scoping Criteria changed): export evaluation is otherwise driven only by an object's
    /// own values changing, so a stable population would never meet the new configuration.
    /// </summary>
    /// <param name="metaverseObjectTypeId">The Metaverse Object Type the changed rule covers.</param>
    /// <returns>How many objects were not already flagged.</returns>
    Task<int> FlagMetaverseObjectsOfTypeForScopeReviewAsync(int metaverseObjectTypeId);

    /// <summary>
    /// Flags the given Metaverse Objects <c>ScopeReviewPending</c>, so the export scope review at the end of the
    /// synchronisation re-evaluates each one against every export rule (issue #2318). Set when a synchronisation
    /// disconnects an object from a Connected System an export rule provisions to: the account was deleted in that
    /// system, nothing else about the person changed, and only the review can stage the provisioning Create that puts
    /// it back, once the departed object is gone. An object that is flagged already is written again, which moves its
    /// row version: a drain that loaded it flagged and is about to clear it holds the version it read, and must find
    /// the row changed, or it would clear a flag whose new reason its review never saw (#2615).
    /// </summary>
    /// <param name="ids">The Metaverse Objects to flag; ids that match no object are ignored.</param>
    /// <returns>How many objects were flagged: every given id that matches an object, flagged already or not.</returns>
    Task<int> FlagMetaverseObjectsForScopeReviewAsync(IReadOnlyCollection<Guid> ids);

    /// <summary>
    /// Returns the reference attribute values held by OTHER Metaverse Objects that point at any of the given
    /// Metaverse Objects. Called before deleting the given objects so reference recall can stage
    /// membership-removal Pending Exports for the referencing objects (issue #908); the deletion path nulls
    /// the reference FKs, after which the linkage is unrecoverable. References held by objects that are
    /// themselves in <paramref name="referencedMetaverseObjectIds"/> are excluded.
    /// </summary>
    Task<List<MvoReferenceRecallCandidate>> GetMetaverseObjectReferenceRecallCandidatesAsync(
        IReadOnlyCollection<Guid> referencedMetaverseObjectIds);

    /// <summary>
    /// Summary-tier load of referencing Metaverse Objects for reference recall staging (#1003):
    /// id, type id and display name, plus only the attribute values whose attribute ids are in
    /// <paramref name="scopingAttributeIds"/> (scalar columns and the asserted-null marker; no
    /// navigations). Never materialises the objects' full attribute graphs.
    /// </summary>
    Task<List<MetaverseObjectRecallSummary>> GetMetaverseObjectRecallSummariesAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> scopingAttributeIds);

    /// <summary>
    /// Summary-tier load of the Connected System Objects joined to the given Metaverse Objects in
    /// the given target systems, for reference recall staging (#1003). Scalars only; no attribute
    /// values, no entity materialisation into the change tracker.
    /// </summary>
    Task<List<ConnectedSystemObjectRecallTarget>> GetConnectedSystemObjectRecallTargetsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> targetConnectedSystemIds);

    /// <summary>
    /// The reference recall existence query (#1003): returns the Connected System Object attribute
    /// value rows among <paramref name="connectedSystemObjectIds"/> x <paramref name="connectedSystemAttributeIds"/>
    /// that reference a deleted object. A resolved reference (one with a <c>ReferenceValueId</c>) is matched by that id
    /// alone (<paramref name="deletedReferenceCsoIds"/>), whatever DN string it retains; an unresolved one by its raw
    /// string ignoring case (<paramref name="referenceValues"/>, as given: the database folds both sides, #2051). Each
    /// row is returned at most once (#2669). A caller holding a
    /// case-exact value decides the exact match itself from the rows returned. Call per target Connected System so
    /// values cannot cross-match between systems. Rows not returned are values the target does not
    /// hold; staging nothing for them replaces no-net-change detection.
    /// </summary>
    Task<List<CsoReferenceValueMatch>> GetCsoReferenceValueMatchesAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds,
        IReadOnlyCollection<int> connectedSystemAttributeIds,
        IReadOnlyCollection<Guid> deletedReferenceCsoIds,
        IReadOnlyCollection<string> referenceValues);

    /// <summary>
    /// Bulk creates MVOs with their attribute values.
    /// </summary>
    Task CreateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects);

    /// <summary>
    /// Bulk creates a synchronisation page's projected Metaverse Objects with their attribute values, recording each as
    /// unpublished in the same transaction as its own row (#2848). The page writes them before it opens the transaction
    /// that writes everything else it changed, so they can be written across parallel connections; the page's transaction
    /// publishes them (<see cref="PublishMetaverseObjectsAsync"/>) once their joins are written, and a page that never
    /// commits leaves them to <see cref="RemoveUnpublishedMetaverseObjectsAsync"/>.
    /// </summary>
    /// <param name="metaverseObjects">The objects to create.</param>
    /// <param name="activityId">The synchronisation Activity whose page projected them.</param>
    Task CreateUnpublishedMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects, Guid activityId);

    /// <summary>
    /// Marks Metaverse Objects a synchronisation page projected as published (#2848), deleting their unpublished records.
    /// Called in the page's transaction, which joins the objects to their sources, so the records go exactly when the
    /// joins are committed.
    /// </summary>
    Task PublishMetaverseObjectsAsync(IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// Removes Metaverse Objects a synchronisation page projected and never published (#2848): those still recorded as
    /// unpublished, among <paramref name="metaverseObjectIds"/> when given (a page that failed), or all of them when not
    /// (the Worker's start, after a Worker stopped mid-page). An object with nothing joined is deleted with its values.
    /// One a Connected System Object has joined since (another system's synchronisation, running at the same time) is
    /// kept, and its record removed. Runs in a transaction of its own, so it must not be called while one is open.
    /// </summary>
    Task<UnpublishedMetaverseObjectRemoval> RemoveUnpublishedMetaverseObjectsAsync(IReadOnlyCollection<Guid>? metaverseObjectIds = null);

    /// <summary>
    /// Bulk updates MVOs with their attribute values.
    /// </summary>
    Task UpdateMetaverseObjectsAsync(IEnumerable<MetaverseObject> metaverseObjects);

    /// <summary>
    /// Records when a Metaverse Object's last connector was disconnected, and writes nothing else. The per-object
    /// deletion fallback uses it so housekeeping retries a deletion that failed. A one-column write rather than an
    /// update of the whole object: the object is detached by then, and saving its graph would reach objects created
    /// on the same page, which the bulk create leaves untracked (#2598).
    /// </summary>
    Task SetMetaverseObjectLastConnectorDisconnectedDateAsync(Guid metaverseObjectId, DateTime lastConnectorDisconnectedDate);

    /// <summary>
    /// Deletes an MVO, cascading FK cleanup via raw SQL to prevent constraint violations. In the same transaction,
    /// before the object goes, retires every generated value it held whose flow never reuses values (Unique Value
    /// Generation, #242, Phase 6), and returns what was retired so a synchronisation can record it.
    /// </summary>
    Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectAsync(MetaverseObject metaverseObject);

    /// <summary>
    /// Deletes multiple MVOs in one set-based pass: each FK cleanup statement runs once for the
    /// whole batch (<c>= ANY</c>) instead of once per object, and the MVO rows are removed in a
    /// single SaveChanges. Semantically equivalent to calling
    /// <see cref="DeleteMetaverseObjectAsync"/> per object; exists because the per-object form
    /// costs six sequential round trips per MVO, which dominates 0-grace-period deprovisioning
    /// flushes at scale (issue #993). Retires the objects' generated values first, in the same transaction, exactly
    /// as <see cref="DeleteMetaverseObjectAsync"/> does, and returns what was retired.
    /// </summary>
    Task<IReadOnlyList<GeneratedValueRetirement>> DeleteMetaverseObjectsAsync(IReadOnlyCollection<MetaverseObject> metaverseObjects);

    /// <summary>
    /// Deletes MVO attribute values by their IDs using raw SQL.
    /// Used during cross-page reference resolution where the change tracker is cleared between
    /// batches — EF cannot infer collection removals after clearing, so deletions must be explicit.
    /// </summary>
    Task DeleteMetaverseObjectAttributeValuesByIdsAsync(IReadOnlyList<Guid> attributeValueIds);

    #endregion

    #region Pending Exports

    /// <summary>
    /// Gets all Pending Exports for a Connected System.
    /// Used at sync start to build the O(1) Pending Export lookup by CSO ID.
    /// </summary>
    Task<List<PendingExport>> GetPendingExportsAsync(int connectedSystemId);

    /// <summary>
    /// Retrieves the Pending Exports for a Connected System that are awaiting deferred
    /// reference resolution: Pending status with unresolved reference attribute values.
    /// The predicate is evaluated in SQL (backed by a partial index on
    /// HasUnresolvedReferences) so the common zero-deferred case costs a single
    /// index probe rather than hydrating every Pending Export for the system (#1102).
    /// </summary>
    Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesAsync(int connectedSystemId);

    /// <summary>
    /// Retrieves the Pending Exports for a Connected System that still owe a reference to any of the given Metaverse
    /// Objects, with their attribute value changes, untracked. A Disable reads them before letting its account go, so it
    /// can resolve them to that account while the join still names it (#2085).
    /// </summary>
    Task<List<PendingExport>> GetPendingExportsWithUnresolvedReferencesToAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// The Pending Exports of a Connected System holding an exported removal of a reference to any of the given Connected
    /// System Objects (a Remove awaiting confirmation whose <c>ResolvedReferenceCsoId</c> names one), with their attribute
    /// value changes and those changes' attributes, untracked. A Delta Import that learns the target deleted those objects
    /// confirms such removals: nothing can still refer to an object the target deleted (#3053).
    /// </summary>
    /// <remarks>
    /// Asked only when an import learned of deletions, once per run. <c>ResolvedReferenceCsoId</c> carries no index (it is a
    /// soft pointer, written at bulk-export scale), so the query reads the system's Pending Exports' changes through their
    /// Pending Export.
    /// </remarks>
    Task<List<PendingExport>> GetPendingExportsAwaitingRemovalOfReferencesToAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Gets the count of Pending Exports for a Connected System.
    /// Used by the export processor to determine paging.
    /// </summary>
    Task<int> GetPendingExportsCountAsync(int connectedSystemId);

    /// <summary>
    /// Bulk creates Pending Exports with their attribute value changes.
    /// Uses raw SQL bulk operations in production for performance.
    /// </summary>
    Task CreatePendingExportsAsync(IEnumerable<PendingExport> pendingExports);

    /// <summary>
    /// Names the Run Profile Execution Item that queued each Pending Export, after both exist (#1223).
    /// </summary>
    /// <remarks>
    /// The ordinary outbound path stamps <see cref="PendingExport.QueuedByRunProfileExecutionItemId"/> before
    /// the exports are persisted, but the deletion-cascade and reference-recall paths run the other way round:
    /// their Pending Exports are staged and persisted first, and the execution item that reports each one (the
    /// deletion item, the standalone cascade item, the recall item) is only built afterwards. This is the
    /// set-once fix-up for those paths; the caller must also set the property on its in-memory Pending Export
    /// instances so any tracked instance matches the row.
    /// </remarks>
    /// <param name="stamps">The Pending Export ids and the execution item id that queued each.</param>
    Task SetPendingExportQueueingItemsAsync(
        IReadOnlyCollection<(Guid PendingExportId, Guid QueuedByRunProfileExecutionItemId)> stamps);

    /// <summary>
    /// Gets the initial-password configuration of the given Synchronisation Rules, keyed by rule.
    /// <para>
    /// Read on its own rather than through a Synchronisation Rule, which materialises Attribute Flows, Object
    /// Matching Rules and both object types; none of that has anything to say about a password.
    /// </para>
    /// </summary>
    Task<Dictionary<int, SyncRuleInitialPassword>> GetInitialPasswordConfigurationsAsync(IReadOnlyCollection<int> syncRuleIds);

    /// <summary>
    /// Gets the password policy JIM last discovered on a Connected System, or null where none was discovered.
    /// </summary>
    Task<ConnectedSystemPasswordPolicy?> GetDiscoveredPasswordPolicyAsync(int connectedSystemId);

    #region Password Synchronisation queue (#1119)

    /// <summary>
    /// Queues password changes, coalescing each onto any change already owed to the same Connected System for
    /// the same identity (requirement 8).
    /// <para>
    /// Coalescing is the point: the queue holds the latest intended password per target, never a replayable
    /// sequence of historical ones. A person who changes their password twice must not have the older one
    /// delivered to a system that was briefly unavailable.
    /// </para>
    /// <para>
    /// Passwords replace each other; promises about the account carry forward (#2160). Where the existing row still
    /// owes an account its first password and the newer change brings none, the obligation stays on the row (see
    /// <see cref="PendingPasswordChange.Supersede"/>). One exception: a propagated change does not replace a first
    /// password still owed on a Connected System whose Password Synchronisation is switched off, because it would be
    /// the person's password reaching a paused system; the Initial Password wins, as at staging.
    /// </para>
    /// </summary>
    /// <returns>The changes not queued because of that exception, so the caller can say so; empty otherwise.</returns>
    Task<List<PendingPasswordChange>> QueuePasswordChangesAsync(IEnumerable<PendingPasswordChange> changes);

    /// <summary>
    /// Offers <see cref="PendingPasswordChangeOrigin.Provisioned"/> changes to the queue, one per newly
    /// provisioned account, coalescing on the same (Metaverse Object, Connected System) key as
    /// <see cref="QueuePasswordChangesAsync"/> but under a narrower conflict clause (#1697, #2160): a provisioned row's
    /// first password never overwrites a password change that can still reach the account.
    /// <para>
    /// Decided per account in one statement against the row already there, if any
    /// (<see cref="ProvisionedPasswordStagingDisposition"/>): the Initial Password replaces a row that can deliver
    /// nothing to this account (expired, cancelled, parked for a reason no attempt cures, held by a paused system, an
    /// administrator's set whose account is gone or disjoined, a propagated change for another Object Type, or an earlier
    /// Initial Password); and a live change that will reach the account (a propagated change for the targeted Object
    /// Type, or an administrator's set naming it) is given the obligation instead and released to be delivered at once.
    /// </para>
    /// </summary>
    Task<List<ProvisionedPasswordStagingOutcome>> StageProvisionedPasswordChangesAsync(IReadOnlyCollection<PendingPasswordChange> changes);

    /// <summary>
    /// Records that an export has written the enabled state of these accounts (#2064), on each row owing one of them its
    /// first password (its <see cref="PendingPasswordChangeOrigin.Provisioned"/> row, or a change carrying the first
    /// password in its place, #2160), whatever its status (a Cancelled row comes back on a Retry): sets <see cref="PendingPasswordChange.EnabledStateSetByAttributeFlow"/>, so delivering that first password
    /// leaves the enabled state to the Attribute Flow rather than applying the provisioning Synchronisation Rule's
    /// Enable Account. Asked after an Update, or a Delete performed as a disable, whose Connector reported writing
    /// the enabled state: a leaver disabled, or an account disabled on deprovisioning, while its first password is
    /// still owed is then never re-enabled by a late delivery. A narrow status mark on one column, so exempt from the
    /// bulk column list rule. Returns how many rows it marked.
    /// </summary>
    Task<int> MarkOwedInitialPasswordsAsSetByAttributeFlowAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Creates Activities in one batch, for callers recording several at once (#1697: one parent Activity per
    /// provisioned password change staged in a batch). No navigation properties are expected to be set, so this
    /// walks nothing beyond the Activities themselves.
    /// </summary>
    Task CreateActivitiesAsync(IReadOnlyCollection<Activity> activities);

    /// <summary>
    /// The password changes owed to a Connected System that are due for a delivery attempt now: pending, and
    /// either never attempted or past their scheduled retry. Oldest first, capped at <paramref name="maximum"/>.
    /// A read with no side effect; delivery itself goes through <see cref="ClaimDuePasswordChangesAsync"/>.
    /// </summary>
    Task<List<PendingPasswordChange>> GetDuePasswordChangesAsync(int connectedSystemId, DateTime asOf, int maximum);

    /// <summary>
    /// Takes the password changes due on a Connected System for delivery (#1635): in one statement, selects the
    /// due rows (pending and due, or claimed under a lease that has run out) with <c>FOR UPDATE SKIP LOCKED</c>,
    /// marks them <see cref="PendingPasswordChangeStatus.Delivering"/> stamped with <paramref name="claimedBy"/>
    /// and <paramref name="asOf"/>, and returns them. Oldest first, capped at <paramref name="maximum"/>.
    /// <para>
    /// Two deliverers claiming the same system at once split the rows between them with no overlap; that is what
    /// <c>SKIP LOCKED</c> is for, and why the select and the update are one statement rather than a read followed
    /// by a write. A claim older than <paramref name="lease"/> is treated as abandoned and claimed again.
    /// </para>
    /// </summary>
    /// <param name="excludePropagated">
    /// True to claim every change but <see cref="PendingPasswordChangeOrigin.Propagated"/> ones: what a lane asks
    /// over a system whose Password Synchronisation is unconfigured or switched off, where propagated changes are
    /// held and an administrator's explicit set or a provisioned account's first password is delivered anyway
    /// (#1635, decision D1; widened for provisioned passwords by #1697, decision D1). False claims every
    /// origin.
    /// </param>
    Task<List<PendingPasswordChange>> ClaimDuePasswordChangesAsync(int connectedSystemId, string claimedBy, DateTime asOf, TimeSpan lease, int maximum, bool excludePropagated);

    /// <summary>
    /// Gives claimed changes back unattempted, returning how many were released. For a lane that claimed and then
    /// could not deliver at all (no password capability, channel refused, cancelled before reaching them): the
    /// rows go back to Pending exactly as they were, with nothing counted against them. Only rows still
    /// <see cref="PendingPasswordChangeStatus.Delivering"/> are touched; one that was cancelled or superseded
    /// meanwhile keeps that outcome.
    /// </summary>
    Task<int> ReleasePasswordChangeClaimsAsync(IEnumerable<Guid> ids);

    /// <summary>
    /// Which Connected Systems have password changes due now, so the Password Delivery Service runs a lane only
    /// for the systems that have work rather than for every configured one. Includes systems holding a claim that
    /// has outlived <paramref name="claimLease"/>, since those rows are claimable again.
    /// <para>
    /// A propagated change on a system with Password Synchronisation unconfigured or switched off never makes
    /// that system due, however much has accumulated: a lane claims nothing propagated there, so reporting it
    /// would have the service run a pointless lane on every poll for as long as the system stayed off. Those
    /// changes are not due, they are held; enabling the system is what releases them, and the row update that
    /// does so wakes the service. Any other origin (<see cref="PendingPasswordChangeOrigin.Explicit"/> or
    /// <see cref="PendingPasswordChangeOrigin.Provisioned"/>) makes its system due whatever the configuration says
    /// (#1635, decision D1; widened by #1697), and a lane over such a system claims only those.
    /// </para>
    /// </summary>
    Task<List<int>> GetConnectedSystemIdsWithDuePasswordChangesAsync(DateTime asOf, TimeSpan claimLease);

    /// <summary>
    /// What the Password Delivery Service has ahead of it, in one query: how many changes a lane would attempt
    /// now, how many are waiting out a backoff, and the earliest scheduled attempt still ahead. Read once per
    /// loop iteration to decide how long to sleep, and written into the service's heartbeat. Counts what a lane
    /// would claim: every change on an enabled system, and everything but propagated changes elsewhere.
    /// </summary>
    Task<DeliveryQueueOutlook> GetPasswordQueueDeliveryOutlookAsync(DateTime asOf, TimeSpan claimLease);

    /// <summary>
    /// Every queue row a password change produced, by the Activity that recorded the change. Rows a newer change
    /// has since superseded are re-pointed at the newer Activity and so are not returned here: they carry a
    /// different password now.
    /// </summary>
    Task<List<PendingPasswordChange>> GetPasswordChangesByActivityAsync(Guid activityId);

    /// <summary>
    /// Records the outcome of a delivery attempt against each change: its status, failure classification, the
    /// target's message, the attempt count, when the next retry falls due, the account it resolved to, and the
    /// end of its claim.
    /// <para>
    /// Written only where the row is still <see cref="PendingPasswordChangeStatus.Delivering"/>. A row that left
    /// that state while the attempt was in flight (cancelled from the queue page, or superseded by a newer
    /// password) keeps what happened to it; the attempt's Activity still records what the target said.
    /// </para>
    /// </summary>
    Task RecordPasswordChangeAttemptsAsync(IEnumerable<PendingPasswordChange> changes);

    /// <summary>
    /// Removes delivered password changes. Success deletes the row: the queue is work outstanding, and the
    /// Activity is the history (requirement 11).
    /// <para>
    /// Only rows still <see cref="PendingPasswordChangeStatus.Delivering"/> or
    /// <see cref="PendingPasswordChangeStatus.Cancelled"/> are removed (#1697, decision D9), mirroring the
    /// guard on <see cref="RecordPasswordChangeAttemptsAsync"/>: a row that left Delivering because it was
    /// superseded or retried mid-flight is Pending again and carries newer work, so the older delivery's success
    /// must not delete it out from under the retry. A Cancelled row whose password nevertheless landed at the
    /// target is still removed; cancellation does not undo a delivery that already happened.
    /// </para>
    /// </summary>
    Task DeletePasswordChangesAsync(IEnumerable<Guid> ids);

    /// <summary>
    /// Marks every pending password change on a Connected System that has outlived its time to live as expired,
    /// returning how many were marked. An expiry is a recorded outcome, never a silent drop (requirement 9). A
    /// change a deliverer holds is left to that deliverer; expiry never touches a Delivering row.
    /// </summary>
    /// <param name="excludePropagated">
    /// True to expire every change but <see cref="PendingPasswordChangeOrigin.Propagated"/> ones: a lane over a
    /// system whose Password Synchronisation is unconfigured or switched off retires the explicit sets and
    /// provisioned first passwords it is there to deliver (#1697 widens this from explicit-only) and leaves
    /// the held propagated changes exactly as they were, to be expired or delivered by the first lane after the
    /// system is switched on, as they always have been (#1635).
    /// </param>
    Task<int> ExpirePasswordChangesAsync(int connectedSystemId, DateTime asOf, bool excludePropagated);

    /// <summary>
    /// Makes every parked password change on a Connected System due again, returning how many were released.
    /// Requirement 3's drain when a system is enabled, and the same mechanic when its settings change.
    /// </summary>
    Task<int> ReleasePasswordChangesForDeliveryAsync(int connectedSystemId);

    /// <summary>
    /// Makes every parked <see cref="PendingPasswordChangeOrigin.Provisioned"/> change against one Synchronisation
    /// Rule due again, returning how many were released (#1697). The Synchronisation Rule counterpart of
    /// <see cref="ReleasePasswordChangesForDeliveryAsync"/>: a rule's initial-password settings park accounts, so
    /// correcting them releases by rule rather than by Connected System.
    /// <para>
    /// The update fires the queue's own NOTIFY trigger, so the Password Delivery Service attempts the released
    /// rows within seconds; the caller does not schedule or wake anything itself, and the Parked filter lives in
    /// the SQL rather than in the caller.
    /// </para>
    /// </summary>
    /// <param name="syncRuleId">The Synchronisation Rule whose parked provisioned accounts to release.</param>
    Task<int> ReleaseParkedProvisionedPasswordChangesAsync(int syncRuleId);

    /// <summary>
    /// How much queued password work on each Connected System is waiting on a person. A system with nothing to
    /// report is absent from the dictionary rather than present with zeroes.
    /// </summary>
    Task<Dictionary<int, PasswordQueueAttention>> GetPasswordQueueAttentionAsync(IReadOnlyCollection<int> connectedSystemIds);

    /// <summary>
    /// Counts the accounts needing a person's attention over their initial password, by Synchronisation Rule, now
    /// that initial passwords are staged onto this queue as <see cref="PendingPasswordChangeOrigin.Provisioned"/>
    /// rows (#1697). The Synchronisation Rule surfaces' counterpart of <see cref="GetPasswordQueueAttentionAsync"/>.
    /// <para>
    /// A rule with nothing outstanding is absent from the result rather than present with zeroes: the rule
    /// surfaces' source of truth for this now that initial passwords are delivered off this queue (#1697).
    /// </para>
    /// </summary>
    Task<Dictionary<int, InitialPasswordAttention>> GetProvisionedPasswordAttentionBySyncRuleAsync(IReadOnlyCollection<int> syncRuleIds);

    /// <summary>
    /// Removes terminal password changes last touched before <paramref name="olderThan"/>, up to
    /// <paramref name="maxRecords"/>, oldest first. Live changes are never removed, however old.
    /// </summary>
    Task<int> DeleteTerminalPasswordChangesAsync(DateTime olderThan, int maxRecords);

    /// <summary>
    /// One window of the Password Synchronisation queue for a list view, with the identity and Connected System
    /// names resolved (requirement 21).
    /// </summary>
    /// <param name="filter">Which changes to list.</param>
    /// <param name="startIndex">The zero-based index of the first row wanted.</param>
    /// <param name="count">How many rows are wanted.</param>
    /// <param name="sortBy">The column to sort by. Unrecognised names fall back to the queued time.</param>
    /// <param name="sortDescending">Whether the sort is descending.</param>
    /// <param name="includeTotalCount">Whether to count the whole match set alongside the window. Counting is
    /// the expensive half of a window read, so a caller that already knows the total passes false and gets a
    /// null total back.</param>
    Task<RangeResultSet<PendingPasswordChangeHeader>> GetPendingPasswordChangeHeadersAsync(
        PendingPasswordChangeFilter filter,
        int startIndex,
        int count,
        string sortBy,
        bool sortDescending,
        bool includeTotalCount);

    /// <summary>
    /// What the whole queue holds, for the summary above a queue list. Counted in the database rather than from
    /// a materialised list, because the list is windowed and the summary is not.
    /// </summary>
    Task<PasswordQueueSummary> GetPasswordQueueSummaryAsync(DateTime asOf);

    /// <summary>
    /// Makes every change matching <paramref name="filter"/> due immediately, clearing the failure that stopped
    /// it, and returns how many were affected: the manual retry behind the queue page's row and bulk actions
    /// (requirement 22).
    /// <para>
    /// A delivered change cannot be retried because its row is already gone, and an expired one must not be:
    /// its password is no longer held. Both fall out of the filter naturally, the first by not existing and the
    /// second by the implementation excluding it.
    /// </para>
    /// </summary>
    Task<int> RetryPasswordChangesAsync(PendingPasswordChangeFilter filter);

    /// <summary>
    /// Records that an administrator stopped every change matching <paramref name="filter"/> being delivered,
    /// and returns how many were affected (requirement 22).
    /// <para>
    /// An outcome rather than a deletion, for the reason an expiry is one: the identity's password stays
    /// divergent on that system either way, and a row that disappears reports the opposite.
    /// </para>
    /// </summary>
    Task<int> CancelPasswordChangesAsync(
        PendingPasswordChangeFilter filter,
        Guid? cancelledById,
        string? cancelledByName,
        DateTime asOf);

    /// <summary>
    /// The distinct reasons a target gave for refusing the <see cref="PendingPasswordChangeOrigin.Provisioned"/>
    /// changes parked against a Synchronisation Rule, each with how many accounts it is holding up, most accounts
    /// first (#1697). The Synchronisation Rule surfaces' source of truth for this, now that initial passwords
    /// are delivered off this queue.
    /// </summary>
    Task<List<InitialPasswordRejection>> GetParkedProvisionedPasswordReasonsAsync(int syncRuleId);

    #endregion

    #region Exchange queue (#2021)

    /// <summary>
    /// Offers Exchange changes to the queue, one per exported account, coalescing on the Connected System Object: the
    /// queue holds at most one change per account, the latest declared state.
    /// <para>
    /// Decided per change in one statement against the row already there, if any
    /// (<see cref="ExchangeChangeStagingDisposition"/>): with no row, the change is inserted; a row that is the same
    /// change (the five declared values, null and empty alike, and refused or not alike:
    /// <see cref="PendingExchangeChange.IsSameChangeAs"/>) is left untouched whatever its status, so re-staging does not
    /// unpark a Parked change, report a refusal again, wipe a retrying change's backoff or disturb
    /// a delivery in flight, and its status is reported on the outcome; any other row, including one being delivered,
    /// is superseded in place, keeping its id, taking the change's declared state, domain controller, Metaverse Object,
    /// Synchronisation Rule, Activity, creation time, status and failure fields, and clearing every trace of earlier
    /// attempts and the claim, so a deliverable change is due at once.
    /// </para>
    /// <para>
    /// Each change must name its account (<see cref="PendingExchangeChange.ConnectedSystemObjectId"/>). A change whose
    /// row already existed is given that row's id, so the caller holds the id actually in the table.
    /// </para>
    /// </summary>
    /// <returns>One outcome per change, in the order offered.</returns>
    Task<List<ExchangeChangeStagingOutcome>> StageExchangeChangesAsync(IReadOnlyCollection<PendingExchangeChange> changes);

    /// <summary>
    /// Narrows a set of Connected System Object ids to those with a change on the Exchange queue of
    /// <paramref name="connectedSystemId"/> (#2021), in any status: Pending, Delivering, Parked or Refused.
    /// The confirming import holds a connector-defined change Exchange may still owe
    /// (<see cref="PendingExportAttributeValueChange.AwaitsExchange"/>) while its object is among them, and judges it as
    /// any other change once it is not. Asked once per reconciliation page, and only for a page holding such a change.
    /// </summary>
    Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithExchangeChangeAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// The Exchange queue rows carrying the changes recorded by <paramref name="activityIds"/> (#2021, Phase 6), in any
    /// status. A change delivered or withdrawn has no row; a change a newer declared state replaced has had its row
    /// re-pointed at the newer change's Activity, so is not returned for its own.
    /// </summary>
    Task<List<PendingExchangeChange>> GetExchangeChangesByActivityAsync(IReadOnlyCollection<Guid> activityIds);

    /// <summary>
    /// The Exchange queue row for one account, in any status, or null where nothing is queued for it (#2021, Phase 6).
    /// The queue holds at most one change per account.
    /// </summary>
    Task<PendingExchangeChange?> GetExchangeChangeForConnectedSystemObjectAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// The Connected System Objects on <paramref name="connectedSystemId"/> whose Pending Export holds a connector-defined
    /// change awaiting Exchange (<see cref="PendingExportAttributeValueChange.AwaitsExchange"/>, still
    /// <see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>, #2021) but which no longer have a
    /// change on the Exchange queue: the hold has nothing left to wait for.
    /// <para>
    /// Asked once per import, after reconciliation, so such a change is judged even when the import did not return its
    /// object (a queued change withdrawn or deleted without Exchange touching the object changes nothing a Delta Import
    /// would report). Answered from the partial index on the flag, so it costs nothing where no change awaits Exchange.
    /// </para>
    /// </summary>
    Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithReleasedExchangeHoldsAsync(int connectedSystemId);

    /// <summary>
    /// The Connected System Objects on <paramref name="connectedSystemId"/> whose Pending Export holds a connector-defined
    /// change awaiting Exchange (<see cref="PendingExportAttributeValueChange.AwaitsExchange"/>, still
    /// <see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>, #2021) and which still have a change on
    /// the Exchange queue, in any status: the holds standing now. The complement of
    /// <see cref="GetConnectedSystemObjectIdsWithReleasedExchangeHoldsAsync"/>.
    /// <para>
    /// Asked once per import, before the Connector reads anything: a change Exchange delivers while the import runs leaves
    /// the queue after the import read the object, so what the import shows predates it, and the import keeps holding it.
    /// Answered from the partial index on the flag, so it costs nothing where no change awaits Exchange.
    /// </para>
    /// </summary>
    Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithQueuedExchangeHoldsAsync(int connectedSystemId);

    /// <summary>
    /// Narrows a set of Connected System Object ids to those whose Pending Export holds a connector-defined change
    /// awaiting Exchange (<see cref="PendingExportAttributeValueChange.AwaitsExchange"/>, still
    /// <see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>, #2021). Drift Detection reads those
    /// objects' Pending Exports, so its correction neither restates the held change nor drops it when it replaces the
    /// Pending Export holding it, as for a change awaiting an Initial Password. Answered from a partial index, so it
    /// costs nothing where no change carries the flag.
    /// </summary>
    Task<HashSet<Guid>> GetConnectedSystemObjectIdsAwaitingExchangeAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// The Connected Systems with Exchange changes a delivery lane would attempt now: pending and due, or claimed under
    /// a lease that has run out. Parked and Refused changes are never due.
    /// </summary>
    Task<List<int>> GetConnectedSystemIdsWithDueExchangeChangesAsync(DateTime asOf, TimeSpan claimLease);

    /// <summary>
    /// What the Exchange Delivery Service has ahead of it, in one query: changes due now, changes waiting out a backoff,
    /// and the earliest scheduled attempt still ahead.
    /// </summary>
    Task<DeliveryQueueOutlook> GetExchangeQueueDeliveryOutlookAsync(DateTime asOf, TimeSpan claimLease);

    /// <summary>
    /// Claims up to <paramref name="maximum"/> due Exchange changes on <paramref name="connectedSystemId"/> for
    /// <paramref name="claimedBy"/>, oldest first, in one statement: each becomes
    /// <see cref="PendingExchangeChangeStatus.Delivering"/> under a lease from <paramref name="asOf"/>. Rows another
    /// claimant holds are stepped over rather than waited for, so two deliverers never claim the same change. A claim
    /// whose lease has run out is claimable again.
    /// </summary>
    /// <returns>The changes claimed, in the order they were claimed.</returns>
    Task<List<PendingExchangeChange>> ClaimDueExchangeChangesAsync(int connectedSystemId, string claimedBy, DateTime asOf, TimeSpan lease, int maximum);

    /// <summary>
    /// Gives claimed changes back unattempted: each still Delivering under <paramref name="claimedBy"/>'s claim goes
    /// back to Pending with its claim cleared. A change superseded or reclaimed by another deliverer since is left
    /// alone.
    /// </summary>
    /// <returns>How many were released.</returns>
    Task<int> ReleaseExchangeChangeClaimsAsync(IEnumerable<Guid> ids, string claimedBy);

    /// <summary>
    /// Records failed attempts: each change's status, failure, attempt count, failure clock, next attempt and cleared
    /// claim. Written only where the row is still Delivering under <paramref name="claimedBy"/>'s claim, so an outcome
    /// a supersession or another deliverer gave the row meanwhile survives.
    /// </summary>
    Task RecordExchangeChangeAttemptsAsync(IEnumerable<PendingExchangeChange> changes, string claimedBy);

    /// <summary>
    /// Removes changes that were delivered or withdrawn, where each is still Delivering under
    /// <paramref name="claimedBy"/>'s claim: a row superseded meanwhile carries newer work and is kept.
    /// </summary>
    /// <returns>How many were removed.</returns>
    Task<int> DeleteExchangeChangesAsync(IEnumerable<Guid> ids, string claimedBy);

    /// <summary>
    /// Removes Parked Exchange changes last touched before <paramref name="olderThan"/>, oldest first, at
    /// most <paramref name="maxRecords"/>, for history retention. A Delivering change is in a deliverer's hands and a
    /// Refused one is what stops a misfit being reported again, so neither is ever removed here.
    /// </summary>
    /// <returns>How many were removed.</returns>
    Task<int> DeleteTerminalExchangeChangesAsync(DateTime olderThan, int maxRecords);

    /// <summary>
    /// One window of the Exchange queue for a list (#2021, Phase 6b): the Operations Exchange tab, its REST and
    /// PowerShell counterparts. Each row names its Connected System and identity and reads as its follow-up does.
    /// </summary>
    /// <param name="filter">Which changes; the retry applies exactly the same narrowing, search text included.</param>
    /// <param name="startIndex">The first row of the window, from zero.</param>
    /// <param name="count">How many rows at most.</param>
    /// <param name="sortBy">identity, system, attempts, nextattempt, lastattempt or queued (the default and fallback).</param>
    /// <param name="sortDescending">Whether to reverse the order.</param>
    /// <param name="includeTotalCount">Whether to count every match; null is returned in its place when false.</param>
    Task<RangeResultSet<PendingExchangeChangeHeader>> GetPendingExchangeChangeHeadersAsync(
        PendingExchangeChangeFilter filter,
        int startIndex,
        int count,
        string sortBy,
        bool sortDescending,
        bool includeTotalCount);

    /// <summary>
    /// What the whole Exchange queue holds (#2021, Phase 6b): how many changes stand in each state, and how many a
    /// delivery pass would attempt at <paramref name="asOf"/>.
    /// </summary>
    Task<ExchangeQueueSummary> GetExchangeQueueSummaryAsync(DateTime asOf);

    /// <summary>
    /// How many of a Connected System's Exchange changes are waiting to be delivered (#2021): queued, retrying or being
    /// delivered. Parked and refused changes wait on a person, not on delivery, so they are not counted.
    /// </summary>
    Task<int> CountWaitingExchangeChangesAsync(int connectedSystemId);

    /// <summary>
    /// Which of <paramref name="connectedSystemIds"/> do not manage Exchange recipients now, so their waiting changes are
    /// held (#2021).
    /// </summary>
    Task<HashSet<int>> GetConnectedSystemIdsNotManagingExchangeRecipientsAsync(IReadOnlyCollection<int> connectedSystemIds);

    /// <summary>
    /// An administrator's retry (#2021, Phase 6b): makes every retryable change the filter matches (parked, or retrying
    /// after an attempt) due at once, clearing its attempts, failure, park clock and claim, in one statement that rechecks
    /// each row is still retryable, so a change claimed since the list was read is left to its deliverer. The update fires
    /// the queue's notification, which wakes the delivery lane. <see cref="PendingExchangeChange.Retry"/> is the same
    /// transition in memory.
    /// </summary>
    /// <returns>The changes retried, for the Activities that record the retry under each one.</returns>
    Task<List<RetriedExchangeChange>> RetryExchangeChangesAsync(PendingExchangeChangeFilter filter);

    /// <summary>
    /// What the delivery lane needs about each of <paramref name="connectedSystemObjectIds"/> before converging its
    /// queued change: its identifiers, and its declared state now (the imported Exchange values and the changes its
    /// Pending Export still holds for Exchange). An id with no object is absent from the result.
    /// </summary>
    Task<List<ExchangeDeliveryObject>> GetExchangeDeliveryObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    #endregion

    /// <summary>
    /// Bulk deletes Pending Exports.
    /// Uses raw SQL bulk operations in production for performance.
    /// </summary>
    Task DeletePendingExportsAsync(IEnumerable<PendingExport> pendingExports);

    /// <summary>
    /// Bulk updates Pending Exports.
    /// Uses raw SQL bulk operations in production for performance.
    /// </summary>
    Task UpdatePendingExportsAsync(IEnumerable<PendingExport> pendingExports);

    /// <summary>
    /// Records an export batch's results (#2851): every Pending Export in full, the sent mark on exactly the changes the
    /// batch sent (awaiting confirmation, one attempt more than stored, sent at <see cref="PendingExportResultWrite.SentAt"/>),
    /// and the value and holds of the changes revised besides; no other change is written. What it leaves is what
    /// <see cref="UpdatePendingExportsAsync"/> leaves for the same batch, without writing every column of every change back.
    /// The changes are written before the Pending Exports, as <see cref="UpdatePendingExportsAsync"/> orders them, in one
    /// transaction; a sent change whose row is gone fails the whole write.
    /// </summary>
    Task UpdatePendingExportResultsAsync(PendingExportResultWrite results);

    /// <summary>
    /// Writes what reference resolution changed, and nothing else: each Pending Export's
    /// HasUnresolvedReferences, and each resolved change's StringValue, UnresolvedReferenceValue and
    /// ResolvedReferenceCsoId. Lets the deferred export pass save a chunk's resolutions without
    /// rewriting every column of every change it carries.
    /// </summary>
    Task PersistResolvedReferencesAsync(IReadOnlyCollection<PendingExport> pendingExports,
        IReadOnlyCollection<PendingExportAttributeValueChange> resolvedChanges);

    /// <summary>
    /// Deletes Pending Exports by their associated CSO IDs.
    /// Returns the count of deleted Pending Exports.
    /// Used during obsolete CSO processing to clean up orphaned exports, and by the MVO deletion
    /// flush's collision policy to replace a non-Delete Pending Export with a Delete one.
    /// Implementations that delete via raw SQL must also detach any tracked instances of the
    /// deleted rows (and their attribute value changes) from the change tracker, otherwise EF
    /// Core's SetNull cascade fix-up on <c>PendingExport.SourceMetaverseObjectId</c> targets a
    /// deleted row when the source Metaverse Object is deleted on the same context and throws
    /// <c>DbUpdateConcurrencyException</c>.
    /// </summary>
    Task<int> DeletePendingExportsByConnectedSystemObjectIdsAsync(IEnumerable<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Deletes the Pending Exports of the given objects, as <see cref="DeletePendingExportsByConnectedSystemObjectIdsAsync"/>
    /// does, and returns each one as it stood. An import that finds objects deleted in the target uses it to clear their
    /// exports and to know which of those exports the deletion confirms (#3087), in the one statement that deletes them.
    /// </summary>
    Task<IReadOnlyList<DeletedPendingExportSummary>> DeletePendingExportsOfDeletedObjectsAsync(IEnumerable<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Deletes Connected System Objects by id, without requiring a tracked entity graph.
    /// <para>
    /// Used for a successful Delete export against a Connected System Object whose provisioning was never
    /// confirmed (Status stayed PendingProvisioning): export batches load Pending Exports
    /// <c>AsNoTracking()</c> with the Connected System Object graph included, so they hold ids rather than
    /// tracked objects.
    /// </para>
    /// <para>
    /// The same deletion as <see cref="DeleteConnectedSystemObjectsAsync"/>, with the same obligations: other
    /// rows' references cleared where the database does not clear them, and the change tracker left matching
    /// the database.
    /// </para>
    /// </summary>
    /// <returns>The number of Connected System Objects deleted.</returns>
    Task<int> DeleteConnectedSystemObjectsByIdsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Gets a single Pending Export by its associated CSO ID.
    /// Used during export evaluation to check for existing Pending Exports in the database.
    /// </summary>
    Task<PendingExport?> GetPendingExportByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// Lean fetch for the export evaluation merge-and-replace path: only AttributeValueChanges
    /// (with Attribute) are loaded, skipping ConnectedSystemObject, ConnectedSystem and
    /// SourceMetaverseObject and their attribute value graphs (issue #986). Use this instead of
    /// <see cref="GetPendingExportByConnectedSystemObjectIdAsync"/> on the merge hot path.
    /// </summary>
    Task<PendingExport?> GetPendingExportLightweightByConnectedSystemObjectIdAsync(Guid connectedSystemObjectId);

    /// <summary>
    /// Gets Pending Exports for multiple CSOs in a single lightweight query, keyed by CSO ID.
    /// Only AttributeValueChanges (with Attribute) are loaded; entities are untracked. A pure read:
    /// throws <see cref="JIM.Models.Exceptions.DuplicatePendingExportException"/> if more than one Pending Export
    /// exists for a CSO, and deletes nothing.
    /// </summary>
    Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(IEnumerable<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Which of the given Connected System Objects have a Pending Export persisted, as ids only: one indexed
    /// query per page, so export evaluation's no-net-change path can tell which objects might carry a queued
    /// change it has just made stale without a database round trip for every object that needs nothing.
    /// </summary>
    Task<HashSet<Guid>> GetConnectedSystemObjectIdsWithPendingExportsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Which of the given Connected System Object Types each of the given Metaverse Objects is joined to, read in one
    /// statement for a page of objects, as connection scoping criteria need it (#2021). An Obsolete Connected System Object
    /// is not a connection: its Connected System no longer holds it. The answer covers only the objects and types asked
    /// about; with either list empty nothing is read.
    /// </summary>
    Task<MetaverseObjectConnections> GetMetaverseObjectConnectionsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        IReadOnlyCollection<int> connectedSystemObjectTypeIds);

    /// <summary>
    /// The export rules recorded as covering each of the given Connected System Objects (#2826), read in one statement for a
    /// page. An object with no row is absent from the answer.
    /// </summary>
    Task<Dictionary<Guid, HashSet<int>>> GetExportRuleCoveragesAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// When <paramref name="syncRuleId"/> was first recorded as covering the Connected System Object (#3170), for a preview that
    /// says since when a rule has had a say over an account. Null when the rule is not recorded as covering it. One row by its
    /// key; read only for an account a rule is about to deprovision, never per object for a page.
    /// </summary>
    Task<DateTime?> GetExportRuleCoverageRecordedAsync(Guid connectedSystemObjectId, int syncRuleId);

    /// <summary>
    /// How many values of each of <paramref name="attributeIds"/> the accounts <paramref name="syncRuleId"/> is recorded as
    /// covering hold, and how many of those accounts hold any (#2826). Count queries only, for stating what deleting an
    /// export rule or one of its mappings with Recall would clear.
    /// </summary>
    Task<JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts> GetExportRuleCoveredValueCountsAsync(int syncRuleId, IReadOnlyCollection<int> attributeIds);

    /// <summary>
    /// How many live Connected System Objects the export rule manages: the accounts whose join the rule made, by provisioning
    /// the object or matching it on export, so that only the rule decides whether the account exists
    /// (<c>SyncEngine.ManagingExportRuleId</c>). A count query only, for stating what deleting the rule leaves behind: deleting
    /// it clears the join's rule, and no export rule manages the account any more.
    /// </summary>
    Task<int> GetExportRuleManagedObjectCountAsync(int syncRuleId);

    /// <summary>
    /// A page of the accounts an export rule is recorded as covering (#2826), in id order after <paramref name="afterId"/>,
    /// each with the Metaverse Object it is joined to. Read by the recall that deleting the rule or one of its mappings
    /// queues. An account no longer joined is left out.
    /// </summary>
    Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetExportRuleCoveredAccountPageAsync(int syncRuleId, Guid afterId, int take);

    /// <summary>
    /// A page of the Connected System Objects an export rule MANAGES (#3293), in id order after <paramref name="afterId"/>, each with
    /// the Metaverse Object it is joined to: the live objects whose join the rule made, by provisioning the object or matching
    /// it on export (the set <see cref="GetExportRuleManagedObjectCountAsync"/> counts, joined to a Metaverse Object). They are never
    /// in the rule's coverage record, which lists only the objects it covers without managing, so recall pages both.
    /// </summary>
    Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetExportRuleManagedAccountPageAsync(int syncRuleId, Guid afterId, int take);

    /// <summary>
    /// How many values of each of <paramref name="attributeIds"/> the Connected System Objects <paramref name="syncRuleId"/> manages
    /// hold, and how many of those objects hold any (#3293): <see cref="GetExportRuleCoveredValueCountsAsync"/> for the managed set.
    /// The two sets are disjoint, so the counts add.
    /// </summary>
    Task<JIM.Models.Logic.DTOs.ExportRuleCoveredValueCounts> GetExportRuleManagedValueCountsAsync(int syncRuleId, IReadOnlyCollection<int> attributeIds);

    /// <summary>
    /// How many Connected System Objects the departing export rule manages that deleting it hands to another export rule (#3293):
    /// live, joined by provisioning or export matching, and covered, in the coverage record, by one of the candidates.
    /// Distinct objects, however many candidates cover each.
    /// </summary>
    /// <param name="departingSyncRuleId">The export rule being deleted.</param>
    /// <param name="candidateSyncRuleIds">The rules that may take an object over (<c>ConnectedSystemServer.ExportRuleHandOverCandidates</c>).</param>
    Task<int> CountExportRuleHandOversAsync(int departingSyncRuleId, IReadOnlyCollection<int> candidateSyncRuleIds);

    /// <summary>
    /// A page of the hand-overs deleting an export rule would make (#3293), in object id order after <paramref name="afterId"/>: each
    /// object with the Metaverse Object it is joined to and the candidate that would manage it (the lowest rule id covering it).
    /// Read only, for the deletion preview; <see cref="HandOverExportRuleManagedObjectsAsync"/> makes the same selection.
    /// </summary>
    Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)>> GetExportRuleHandOverPageAsync(
        int departingSyncRuleId, IReadOnlyCollection<int> candidateSyncRuleIds, Guid afterId, int take);

    /// <summary>
    /// Hands the departing export rule's managed Connected System Objects to the candidate that covers each (#3293), as the rule is
    /// deleted: the object's join now records that rule as the one managing it, and that rule's coverage row for the object is
    /// removed, since it manages the object rather than covering it. Where several candidates cover an object the lowest rule id
    /// wins. Nothing else about the object changes, and nothing is deprovisioned. One statement, so one transaction. Tracked
    /// instances are brought into line with the new state.
    /// </summary>
    /// <param name="departingSyncRuleId">The export rule being deleted.</param>
    /// <param name="candidates">The rules that may take an object over, with their names.</param>
    /// <returns>Each object handed over, with the Metaverse Object it is joined to and the rule that now manages it.</returns>
    Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId, int SyncRuleId)>> HandOverExportRuleManagedObjectsAsync(
        int departingSyncRuleId, IReadOnlyList<SyncRule> candidates);

    /// <summary>
    /// Records export rule coverage (#2826). A row already held is left as it is.
    /// </summary>
    Task AddExportRuleCoveragesAsync(IReadOnlyCollection<ExportRuleCoverage> coverages);

    /// <summary>
    /// Removes the recorded coverage of the given (Connected System Object, export rule) pairs (#2826).
    /// </summary>
    Task DeleteExportRuleCoveragesAsync(IReadOnlyCollection<(Guid ConnectedSystemObjectId, int SyncRuleId)> coverages);

    /// <summary>
    /// A page of the joined Connected System Objects of one Object Type in one Connected System, in id order after
    /// <paramref name="afterId"/>, each with the Metaverse Object it is joined to. Read by the export rule coverage
    /// baseline (#2826).
    /// </summary>
    Task<List<(Guid ConnectedSystemObjectId, Guid MetaverseObjectId)>> GetJoinedConnectedSystemObjectPageAsync(
        int connectedSystemId, int connectedSystemObjectTypeId, Guid afterId, int take);

    /// <summary>
    /// Records that an export rule's existing coverage has been recorded (#2826), unless it already was. Not a
    /// configuration change: it records nothing in the rule's change history.
    /// </summary>
    Task MarkSyncRuleCoverageRecordedAsync(int syncRuleId, DateTime recordedAt);

    /// <summary>
    /// How many enabled export rules have not yet had their existing coverage recorded (#3170): one small count, with no
    /// rule loaded. Read before every scope exit or Metaverse Object deletion is evaluated, so it must stay cheap.
    /// </summary>
    Task<int> CountExportRulesAwaitingCoverageAsync();

    /// <summary>
    /// Gets CSO IDs that have Pending Exports for a Connected System.
    /// Used during import reconciliation to identify which CSOs have outstanding exports.
    /// </summary>
    Task<HashSet<Guid>> GetCsoIdsWithPendingExportsByConnectedSystemAsync(int connectedSystemId);

    /// <summary>
    /// Loads all Pending Exports for a Connected System, keyed by CSO ID. More efficient than
    /// per-page loading for large-scale reconciliation. Loads in bounded keyset-paginated chunks
    /// so each statement stays inside the database's statement timeout regardless of backlog size.
    /// A pure read: throws <see cref="JIM.Models.Exceptions.DuplicatePendingExportException"/> if more than one Pending
    /// Export exists for a CSO (even across chunks), and deletes nothing.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose Pending Exports to load.</param>
    /// <param name="chunkSize">Pending Exports loaded per statement; null uses the implementation default.</param>
    Task<Dictionary<Guid, PendingExport>> GetPendingExportsLightweightByConnectedSystemIdAsync(int connectedSystemId, int? chunkSize = null);

    /// <summary>
    /// Deletes Pending Exports that are not tracked by the EF change tracker.
    /// Used during import reconciliation to clean up confirmed exports.
    /// </summary>
    Task DeleteUntrackedPendingExportsAsync(IEnumerable<PendingExport> untrackedPendingExports);

    /// <summary>
    /// Deletes Pending Export attribute value changes that are not tracked by the EF change tracker.
    /// Used during import reconciliation to clean up partially confirmed exports.
    /// </summary>
    Task DeleteUntrackedPendingExportAttributeValueChangesAsync(IEnumerable<PendingExportAttributeValueChange> untrackedAttributeValueChanges);

    /// <summary>
    /// Updates Pending Exports that are not tracked by the EF change tracker.
    /// Used during import reconciliation to update export status after confirmation.
    /// </summary>
    Task UpdateUntrackedPendingExportsAsync(IEnumerable<PendingExport> untrackedPendingExports);

    #endregion

    #region Activity and RPEIs

    /// <summary>
    /// Updates an activity's fields (progress, message, status, etc.).
    /// </summary>
    Task UpdateActivityAsync(Activity activity);

    /// <summary>
    /// Updates an activity's message field.
    /// Convenience method that updates only the Message property.
    /// </summary>
    Task UpdateActivityMessageAsync(Activity activity, string message);

    /// <summary>
    /// Updates an activity's message field with a message the portal shows in the viewer's language (#3039); the English
    /// written beside it is the message's British English. For a run's outcome, which stays on the Activity: progress
    /// narration is written as English text only.
    /// </summary>
    Task UpdateActivityMessageAsync(Activity activity, JimMessage message);

    /// <summary>
    /// Updates activity progress fields using an independent database connection,
    /// bypassing any in-flight transaction on the main connection.
    /// Progress updates are immediately visible to other sessions (e.g., the UI).
    /// </summary>
    Task UpdateActivityProgressOutOfBandAsync(Activity activity);

    /// <summary>
    /// Records the given phases of a Run Profile execution (#454), inserting phases the Activity
    /// has not seen before and updating the state of ones it has. Called with the phases declared
    /// when the run starts, and thereafter with just the phases each transition changed.
    /// </summary>
    /// <remarks>
    /// Narrating a run must never fail it: callers treat a failure here as cosmetic. Writes are
    /// idempotent, so a retried call is harmless.
    /// </remarks>
    Task SaveActivityPhasesAsync(IReadOnlyList<ActivityPhase> phases);

    /// <summary>
    /// A writer for a Run Profile execution's progress that writes on a connection of its own, so it may be called from a
    /// timer while this repository is in use (#2521). Null when this repository has no other connection to write on; a
    /// caller then writes progress through <see cref="UpdateActivityMessageAsync"/> and <see cref="SaveActivityPhasesAsync"/>.
    /// </summary>
    IActivityProgressWriter? CreateActivityProgressWriter();

    /// <summary>
    /// Records how many entries an import read from the Connected System and discarded because an excluded
    /// Container carved them out (#1255), keyed by that Container's id.
    /// </summary>
    /// <remarks>
    /// Counts are added to whatever the Activity already holds, so a paged import can call this once per page or
    /// once at the end and reach the same total. Callers pass only Containers that discarded something; a zero is
    /// not worth a row, and every Activity would otherwise carry one per excluded Container.
    ///
    /// Reporting how a run was performed must never fail it, so callers treat a failure here as cosmetic, exactly
    /// as they do for <see cref="SaveActivityPhasesAsync"/>.
    /// </remarks>
    Task RecordExclusionDiscardCountsAsync(Guid activityId, IReadOnlyDictionary<int, long> entriesDiscardedByContainerId);

    /// <summary>
    /// Bulk inserts RPEIs via raw SQL, bypassing the EF change tracker: the items, their outcome trees, the change
    /// records those outcomes carry, their causal edges and match candidates, and the Activity's stat counters for them.
    /// Returns true if raw SQL was used (RPEIs are outside EF tracking),
    /// false if the EF fallback was used (RPEIs remain tracked).
    /// </summary>
    /// <param name="rpeis">The items to write.</param>
    /// <param name="rowsAlreadyWritten">The ids of items among <paramref name="rpeis"/> whose own rows were written
    /// already, by <see cref="InsertRpeiRowsAsync"/> in a deletion's transaction (#2807). Their rows are not inserted
    /// again; their mutable columns (the outcome summary, the error fields) are brought up to date instead, and everything
    /// else is written for them as for any other item, counters included. Their own change records were written with
    /// their rows, so callers leave them out of <see cref="PersistRpeiCsoChangesAsync"/>.</param>
    Task<bool> BulkInsertRpeisAsync(List<ActivityRunProfileExecutionItem> rpeis, IReadOnlySet<Guid>? rowsAlreadyWritten = null);

    /// <summary>
    /// Prepares a synchronisation flush's history for <see cref="WriteSynchronisationHistoryAsync"/> (#2874): the
    /// execution items with their outcome trees, change records, causal edges and match candidates, the Metaverse Object
    /// change records, and the stat counter deltas, every id assigned. Synchronous and CPU-only: it reads and readies the
    /// objects the run holds, and writes nothing to the database.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The batch it returns owns what it holds, and these rules keep a write of it from meeting the run that goes on
    /// working while it is written:
    /// </para>
    /// <list type="bullet">
    ///   <item>Every id the write needs, or anything later in the run needs, is assigned here: the items', the outcomes'
    ///     (which a later causal edge may name as its cause), the change records' and their rows', the edges' and the
    ///     candidates'. Ids on navigations are copied into the scalars the writers read.</item>
    ///   <item>The items' causal edge and match candidate buffers are emptied: the batch holds them now, so a later flush
    ///     of the same items cannot write them again.</item>
    ///   <item>After preparing, the caller does not touch the batch's objects until the write has been waited for, and
    ///     the write touches nothing outside the batch.</item>
    /// </list>
    /// <para>
    /// Every item must already carry its Activity's id and the fields only knowable once the page's objects are saved
    /// (the processor's own preparation); this does not read the Activity.
    /// </para>
    /// </remarks>
    /// <param name="items">The flush's execution items.</param>
    /// <param name="itemIdsWrittenWithDeletion">The ids of items whose rows (and change records) a Connected System
    /// Object deletion wrote in its own transaction (#2807); null when there are none.</param>
    /// <param name="includeItemChangeRecords">Whether the items' own change records are written: Connected System Object
    /// change tracking is on.</param>
    /// <param name="newMetaverseObjectChanges">New Metaverse Object change records. Copied: the caller may clear its
    /// list.</param>
    /// <param name="metaverseObjectChangeAppends">Rows appended to change records an earlier flush wrote, each carrying
    /// that record's id. Copied likewise.</param>
    /// <param name="page">The 1-based page the flush records, or 0 for one outside the page loop.</param>
    /// <param name="totalPages">The pages the run expects, or 0.</param>
    SynchronisationHistoryBatch PrepareSynchronisationHistory(
        IReadOnlyList<ActivityRunProfileExecutionItem> items,
        IReadOnlySet<Guid>? itemIdsWrittenWithDeletion,
        bool includeItemChangeRecords,
        IReadOnlyList<MetaverseObjectChange> newMetaverseObjectChanges,
        IReadOnlyList<MetaverseObjectChange> metaverseObjectChangeAppends,
        int page,
        int totalPages);

    /// <summary>
    /// Looks up which of the Connected System Objects a prepared batch's change values refer to exist, and records them on
    /// the batch (<see cref="SynchronisationHistoryBatch.RecordConnectedSystemObjectReferencesFound"/>), so that
    /// <see cref="WriteSynchronisationHistoryAsync"/> writes those references as they stood when the batch was handed off
    /// rather than as they stand when the write runs (#2924). A page's history is written while the next page saves its
    /// changes, which can create or delete the objects referred to. A read: it writes nothing. Without it, the write
    /// looks the references up itself, as it always did.
    /// </summary>
    /// <param name="batch">The batch, prepared and not yet handed off.</param>
    Task FindSynchronisationHistoryReferenceTargetsAsync(SynchronisationHistoryBatch batch);

    /// <summary>
    /// Writes a batch <see cref="PrepareSynchronisationHistory"/> prepared, in one transaction of this repository's own
    /// (#2874): the items (bringing up to date those a deletion wrote), the outcomes' change records, the outcomes, the
    /// causal edges, the match candidates and the stat counters, then the items' change records and the Metaverse Object
    /// change records. A failure rolls the whole batch back. Assigns no id, and throws <see cref="InvalidOperationException"/>
    /// for any it finds missing; throws likewise if the repository already holds a transaction.
    /// </summary>
    /// <returns>True when the items were written outside any change tracking, so the caller releases them; false when
    /// the store keeps them on the Activity (the in-memory store, for test assertions).</returns>
    Task<bool> WriteSynchronisationHistoryAsync(SynchronisationHistoryBatch batch);

    /// <summary>
    /// Whether <see cref="WriteSynchronisationHistoryAsync"/> may run on a repository of its own (<see cref="OpenIsolatedScope"/>)
    /// while this one carries on with the run (#2874): true for a database, false for the in-memory store, whose
    /// collections are not safe to use from two threads at once.
    /// </summary>
    bool SupportsConcurrentHistoryWrites { get; }

    /// <summary>
    /// Whether this repository holds a database transaction (#2874). A history write on another connection must never be
    /// waited for while one is open: it could wait for ever on rows this one has written and not committed.
    /// </summary>
    bool HasOpenTransaction { get; }

    /// <summary>
    /// Writes only the items' own rows (#2807): no outcomes, edges, match candidates, change records or stat counters.
    /// For items that must exist in the same transaction as something else, such as the execution items of a
    /// synchronisation's Connected System Object deletion, which its Deleted change records belong to. Joins the
    /// caller's transaction; the page's later <see cref="BulkInsertRpeisAsync"/> writes the rest of each item, given the
    /// items' ids as already written. Each item must carry its Activity's id; one without an id is given a
    /// time-ordered one.
    /// </summary>
    Task InsertRpeiRowsAsync(List<ActivityRunProfileExecutionItem> rpeis);

    /// <summary>
    /// Bulk inserts causal edges via chunked raw SQL, bypassing the EF change tracker (#1223).
    /// </summary>
    /// <remarks>
    /// Call this from inside the transaction that persists the effects the edges describe, never on its own.
    /// An edge that outlived a rolled-back flush would attribute a cause to an effect that never happened, and
    /// an effect persisted without its edges would read as uncaused; joining the existing flush means a failure
    /// here fails or retries with the RPEI batch exactly as a failure to persist the RPEIs themselves does, so
    /// provenance adds no new failure mode to synchronisation.
    /// </remarks>
    Task BulkInsertCausalEdgesAsync(List<CausalEdge> edges);

    /// <summary>
    /// Bulk updates OutcomeSummary and error fields on already-persisted RPEIs,
    /// and inserts any new SyncOutcomes added after initial persistence.
    /// Used by confirming imports to merge reconciliation outcomes onto existing RPEIs.
    /// </summary>
    Task BulkUpdateRpeiOutcomesAsync(List<ActivityRunProfileExecutionItem> rpeis, List<ActivityRunProfileExecutionItemSyncOutcome> newOutcomes);

    /// <summary>
    /// Records on already-written execution items what a Full Import's end-of-run reference sweep left unresolved (#2521):
    /// each item's unresolved reference count, and, where the report carries one, the error that now holds the item's error
    /// slot (its message written with it, and any stack trace cleared, as the three are always written together). Tracked
    /// instances are brought into line.
    /// </summary>
    Task UpdateUnresolvedReferenceReportsAsync(IReadOnlyList<UnresolvedReferenceReport> reports);

    /// <summary>
    /// Loads persisted RPEIs (with their SyncOutcomes) and the id of each RPEI's existing
    /// MetaverseObjectChange, in a single round-trip. Used by cross-page reference resolution to
    /// merge reference Attribute Flow into existing RPEIs and to route the new attribute rows
    /// under the already-persisted MvoChange parent (respecting the unique constraint
    /// <c>IX_MetaverseObjectChanges_ActivityRunProfileExecutionItemId</c>). Previous implementations
    /// relied on <c>_activity.RunProfileExecutionItems</c> as a lookup source, but per-page raw-SQL
    /// flushes clear that collection so the lookup has to come from the database.
    ///
    /// PostgreSQL implementation uses a single <c>NpgsqlBatch</c> (RPEIs joined LEFT to
    /// <c>MetaverseObjectChanges</c> + a second statement for <c>SyncOutcomes</c>) in one network
    /// round-trip. Replaces the previous two-call pattern (EF Include for RPEIs + a separate raw-SQL
    /// map lookup for MvoChange ids).
    /// </summary>
    Task<List<CrossPageMergeRpei>> GetRpeisWithMvoChangeIdsForCrossPageMergeAsync(
        Guid activityId, IReadOnlyCollection<Guid> csoIds);

    /// <summary>
    /// Detaches RPEIs from the EF change tracker so they are not persisted by subsequent
    /// SaveChangesAsync calls. Call after raw SQL bulk insert has persisted them.
    /// </summary>
    void DetachRpeisFromChangeTracker(List<ActivityRunProfileExecutionItem> rpeis);

    /// <summary>
    /// Queries the database for RPEI error counts without loading RPEIs into memory.
    /// Returns total RPEIs with errors, total RPEIs, total UnhandledError RPEIs and total refused Object Type changes.
    /// UnhandledError RPEIs indicate code/logic bugs and escalate activity status.
    /// </summary>
    Task<ActivityRpeiErrorCounts> GetActivityRpeiErrorCountsAsync(Guid activityId);

    /// <summary>
    /// Persists ConnectedSystemObjectChange records attached to RPEIs.
    /// Used by the export processor to persist change history after RPEI raw SQL bulk insert
    /// (which only inserts RPEI scalar columns, not related change records).
    /// </summary>
    /// <param name="rpeis">The items whose change records to write; their rows must be committed.</param>
    /// <param name="allowParallelWrite">Whether a call large enough may spread its attribute and value rows across the
    /// parallel connections (#2909). Only for a caller writing one batch at a time, as an import does: a caller writing
    /// several batches at once, as an export does, must leave it false, or each batch could take the write parallelism's
    /// share of the connection pool at the same moment.</param>
    Task PersistRpeiCsoChangesAsync(List<ActivityRunProfileExecutionItem> rpeis, bool allowParallelWrite = false);

    /// <summary>
    /// Persists ConnectedSystemObjectChange records that belong to no execution item: the deletion records of
    /// Connected System Objects deleted quietly, whose disconnection was recorded when it happened.
    /// </summary>
    /// <param name="changes">The change records to write.</param>
    /// <param name="allowParallelWrite">See <see cref="PersistRpeiCsoChangesAsync"/>.</param>
    Task PersistCsoChangesAsync(List<ConnectedSystemObjectChange> changes, bool allowParallelWrite = false);

    #endregion

    #region Import completeness (#2521)

    /// <summary>
    /// Marks the Connected System's import incomplete (<see cref="ConnectedSystem.ImportIncompleteSince"/>): a narrow
    /// single-column write an import makes before its first write, committed at once and touching no tracked state, so
    /// a run that stops part-way, however it stops, leaves it standing. Where the marker is already set it is kept as it
    /// is, so it says when the earliest import still unfinished began writing. While it is set, Full and Delta
    /// Synchronisation of the Connected System refuse to run.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the import is about to write to.</param>
    /// <param name="startedWritingAt">The UTC time the import is about to begin writing.</param>
    /// <returns>The marker as it now stands: <paramref name="startedWritingAt"/>, or the earlier time already held.</returns>
    Task<DateTime> MarkImportIncompleteAsync(int connectedSystemId, DateTime startedWritingAt);

    /// <summary>
    /// Clears <see cref="ConnectedSystem.ImportIncompleteSince"/>: a narrow single-column write made by an import once it
    /// has saved everything it read, touching no tracked state.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose import completed.</param>
    Task ClearImportIncompleteAsync(int connectedSystemId);

    /// <summary>
    /// Records when a synchronisation of the Connected System completed (<see cref="ConnectedSystem.LastSyncCompletedAt"/>), the
    /// watermark the next Delta Synchronisation reads from: a narrow single-column write touching no tracked state (#2950).
    /// The caller keeps its own instance in step.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the synchronisation ran against.</param>
    /// <param name="completedAt">The UTC time the synchronisation completed.</param>
    Task SetLastSyncCompletedAtAsync(int connectedSystemId, DateTime completedAt);

    #endregion

    #region Synchronisation Rules and Configuration

    /// <summary>
    /// Gets Synchronisation Rules for a Connected System.
    /// When <paramref name="includeDisabled"/> is false, only active rules are returned.
    /// </summary>
    Task<List<SyncRule>> GetSyncRulesAsync(int connectedSystemId, bool includeDisabled, bool withChangeTracking = false);

    /// <summary>
    /// Gets all Synchronisation Rules across all Connected Systems.
    /// Used to build the drift detection cache which needs rules from all systems.
    /// </summary>
    Task<List<SyncRule>> GetAllSyncRulesAsync(bool withChangeTracking = false);

    /// <summary>
    /// Gets just the <c>Name</c> of every requested Synchronisation Rule, keyed by id (#1519 follow-up). An id
    /// with no corresponding row (the rule has been deleted) is simply absent from the result. Backs a
    /// change-history attribution name lookup for ids not already known in memory.
    /// </summary>
    /// <param name="syncRuleIds">The Synchronisation Rule ids to resolve. Deduplicated internally.</param>
    Task<Dictionary<int, string>> GetSyncRuleNamesByIdsAsync(IReadOnlyCollection<int> syncRuleIds);

    /// <summary>
    /// A Connected System's <see cref="ConnectedSystem.ObjectMatchingRuleMode"/>, read on its own, or null when the system
    /// does not exist. Sync Preview (#2176) takes the join decision the run takes from it: in simple mode the Connected
    /// System Object Type's own Object Matching Rules apply, in advanced mode only each import Synchronisation Rule's.
    /// </summary>
    Task<ObjectMatchingRuleMode?> GetObjectMatchingRuleModeAsync(int connectedSystemId);

    /// <summary>
    /// Narrows a set of Synchronisation Rule IDs to those that ask for an initial password on the accounts
    /// they provision.
    /// <para>
    /// Asked at the moment a batch of Creates has succeeded, rather than stamped onto the export when it was
    /// staged, so that switching initial passwords on takes effect for work already queued. The alternative
    /// would silently skip every account provisioned between the export being staged and the administrator
    /// enabling the feature.
    /// </para>
    /// <para>
    /// Also what keeps the work list proportional to the deployments that use it: a system that provisions a
    /// hundred thousand accounts and asks for no passwords stages nothing at all.
    /// </para>
    /// </summary>
    Task<HashSet<int>> GetSyncRuleIdsWithInitialPasswordEnabledAsync(IReadOnlyCollection<int> syncRuleIds);

    /// <summary>
    /// Narrows a set of Metaverse Object ids to those still owed a password on a Connected System (#2039): a queued
    /// password change for the (Metaverse Object, Connected System) pair that is Pending, Delivering or Parked, of
    /// any origin. Keyed on the pair rather than on an account, so a live user-set or propagated change that won
    /// coalescing over a provisioned one counts too.
    /// <para>
    /// Asked by the confirming import, once per page and only when the page holds a change written with an interim
    /// value until an Initial Password is delivered, and once more per import for the held changes on objects it did
    /// not return (<see cref="GetInitialPasswordHoldSummariesAsync"/>): a change whose account is still owed one is
    /// held, one whose account is not is released. Expired and Cancelled changes are never delivered, so they owe
    /// nothing.
    /// </para>
    /// <para>
    /// Asked too by the export run, once per batch holding an Update to an account joined to a Metaverse Object, sent
    /// through a Connector that can set passwords (#2158): an Update to an account still owed one is flagged
    /// (<c>PendingExport.InitialPasswordFollows</c>), so an enable the target refuses for want of a password is held
    /// for the delivery to complete. The same test as the hold, so the flag and the hold never disagree.
    /// </para>
    /// </summary>
    Task<HashSet<Guid>> GetMetaverseObjectIdsOwedPasswordAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// Narrows a set of Connected System Object ids to those whose Pending Export holds a change written with an
    /// interim value until an Initial Password is delivered (<see cref="PendingExportAttributeValueChange.AwaitsInitialPassword"/>,
    /// still <see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>, #2039). Drift Detection
    /// reads those objects' Pending Exports, so its correction neither restates the held change nor drops it when it
    /// replaces the Pending Export holding it (#2501), and the synchronisation preview proposes the same corrections. Answered from a partial index, so it costs nothing where no change
    /// carries the flag.
    /// </summary>
    Task<HashSet<Guid>> GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Narrows a set of Connected System Object ids to those whose Pending Export holds a change last exported after
    /// <paramref name="exportedAfter"/> and still awaiting its confirming import
    /// (<see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>). Drift Detection asks it for a
    /// Connected System whose Connector declares an export settling window (#3210), with the instant settling is judged
    /// from: an import may have written the value from before the export onto such an object, and a correction restating
    /// the awaited change would send it a second time. Never asked for a Connected System whose Connector declares no
    /// window. Reads each asked object's one Pending Export through the unique index on its object, then that Pending
    /// Export's changes through their foreign key's index, so it is bounded by the page and needs no index of its own.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the objects belong to.</param>
    /// <param name="connectedSystemObjectIds">The objects asked about: a synchronisation page's worth.</param>
    /// <param name="exportedAfter">Only a change last exported after this instant (UTC) counts.</param>
    Task<HashSet<Guid>> GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(int connectedSystemId, IReadOnlyCollection<Guid> connectedSystemObjectIds,
        DateTime exportedAfter);

    /// <summary>
    /// Every Connected System Object of a Connected System with an exported change an import has still to judge, one row
    /// per object with its Object Type and its primary External ID: a change an import found not confirmed
    /// (<see cref="PendingExportAttributeChangeStatus.ExportedNotConfirmed"/>), which every import judges and reports
    /// again until one shows it or the next export sends it again (#3247), and, where
    /// <paramref name="includeChangesAwaitingFirstJudgement"/> is set, a change no import has judged since it was last
    /// sent (<see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>). A change held until an Initial
    /// Password is delivered (#2039) or while Exchange may still owe it (#2021) does not count: each has a judge of its
    /// own.
    /// <para>
    /// Asked once per import, before the Connector reads anything. The import judges every such change whether or not it
    /// returns the object: a Full Import does not pass these objects over as unchanged, and whichever of them the import
    /// does not return are judged from what JIM holds. The changes found not confirmed are read through a partial index
    /// that holds only them, so an import of a Connected System with none pays one probe of an all but empty index. The
    /// changes awaiting their first judgement are wanted only by an import of a Connected System whose Connector declares
    /// an export settling window (#3224), which also has the Connector read them again on a Delta Import; they are read
    /// through the Connected System's Pending Exports and each one's changes, so that arm is bounded by what the Connected
    /// System has queued.
    /// </para>
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the import reads.</param>
    /// <param name="includeChangesAwaitingFirstJudgement">Whether to include the objects whose only outstanding change
    /// has not been judged since it was last sent: true only for a Connector that declares an export settling window.</param>
    /// <param name="partitionId">The Partition the import is scoped to, or null when it reads the whole Connected
    /// System. Only objects in that Partition are returned: an import of one Partition says nothing of another's.</param>
    Task<List<ExportAwaitingConfirmationSummary>> GetExportAwaitingConfirmationSummariesAsync(int connectedSystemId,
        bool includeChangesAwaitingFirstJudgement, int? partitionId = null);

    /// <summary>
    /// The Metaverse Object each given Connected System Object is joined to, by Connected System Object id; an object
    /// joined to none, or that no longer exists, is left out. Asked only for the objects named by references a Pending
    /// Export holds for settling (#3210): a reference is resolved to the object it names when it is exported, where an
    /// evaluation names the Metaverse Object, and this is what shows the two to be one reference. A primary-key read,
    /// and none at all where no reference is held, which is the ordinary case.
    /// </summary>
    /// <param name="connectedSystemObjectIds">The objects asked about.</param>
    Task<Dictionary<Guid, Guid>> GetMetaverseObjectIdsByConnectedSystemObjectIdAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// What a password delivery's enabled-state decision needs to know at the attempt (#2064, #2173), in one round
    /// trip: whether the account holds an enable withheld until a password exists (as
    /// <see cref="GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync"/> answers it), whether the queued change is
    /// marked as having its account's enabled state written by an export, and whether an export to the account is in
    /// flight. Read afresh rather than taken from the claimed row, because an export can mark the row, or withdraw the
    /// hold, while the lane works through the accounts ahead of it.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the account belongs to.</param>
    /// <param name="pendingPasswordChangeId">The queued change being delivered.</param>
    /// <param name="connectedSystemObjectId">The account.</param>
    /// <param name="exportsInFlightSince">
    /// The earliest time an export still Executing counts as in flight. One marked Executing before it has been there
    /// longer than any batch takes, so it is reported as stranded rather than in flight.
    /// </param>
    Task<AccountEnablementFacts> GetAccountEnablementFactsAsync(int connectedSystemId, Guid pendingPasswordChangeId, Guid connectedSystemObjectId,
        DateTime exportsInFlightSince);

    /// <summary>
    /// Every change on a Connected System held until an Initial Password is delivered
    /// (<see cref="PendingExportAttributeValueChange.AwaitsInitialPassword"/>, still
    /// <see cref="PendingExportAttributeChangeStatus.ExportedPendingConfirmation"/>, #2039), one row per change with its
    /// Pending Export, Connected System Object and that object's Metaverse Object (null when it is joined to none).
    /// <para>
    /// Asked once per import, after reconciliation, so a held change is judged even when the import did not return its
    /// account: a Full Import skips an unchanged account by its content hash, and a Delta Import never returns one, so
    /// without this a password that expired or was cancelled would leave the change held for ever. Answered from the
    /// partial index on the flag, so it costs nothing where no change is held.
    /// </para>
    /// </summary>
    Task<List<InitialPasswordHoldSummary>> GetInitialPasswordHoldSummariesAsync(int connectedSystemId);

    /// <summary>
    /// Gets the object types (schema) for a Connected System.
    /// Used during sync to resolve attribute mappings.
    /// </summary>
    Task<List<ConnectedSystemObjectType>> GetObjectTypesAsync(int connectedSystemId);

    /// <summary>
    /// Gets the id-to-display-name map of every Connected System. Used to resolve source system names
    /// for decision-time deletion policy snapshots (#119): a tiny table fetched at most once per run
    /// profile execution and cached by the caller, never per Metaverse Object.
    /// </summary>
    Task<Dictionary<int, string>> GetConnectedSystemNamesAsync();

    /// <summary>
    /// The name of each given Connected System's Connector Definition, by Connected System id: what the Connector
    /// factory builds its Connector from. Read once when an export evaluation cache is built, for the export rules'
    /// target systems, to learn what their Connectors declare (#3210); a Connected System that no longer exists is left
    /// out. A configuration-sized read, never per object.
    /// </summary>
    /// <param name="connectedSystemIds">The Connected Systems asked about.</param>
    Task<Dictionary<int, string>> GetConnectorDefinitionNamesAsync(IReadOnlyCollection<int> connectedSystemIds);

    /// <summary>
    /// Every Metaverse Attribute id and its name, for snapshotting the relationship noun a causal edge reads
    /// back (#1223): "removed from Project Diamond's <b>Static Members</b>".
    /// </summary>
    /// <remarks>
    /// A tiny table read at most once per run profile execution and cached by the worker, in the manner of
    /// <see cref="GetConnectedSystemNamesAsync"/>. The name has to be snapshotted rather than resolved at read
    /// time because the attribute can be renamed or removed, and because the wording rule takes the
    /// relationship noun from the schema rather than from the object type.
    /// </remarks>
    Task<Dictionary<int, string>> GetMetaverseAttributeNamesAsync();

    #endregion

    #region Change Tracker Management

    /// <summary>
    /// Clears all tracked entities from the EF change tracker.
    /// Called at page boundaries to prevent memory accumulation during large sync runs.
    /// In the in-memory test implementation, this is a no-op.
    /// </summary>
    void ClearChangeTracker();

    /// <summary>
    /// Clears the change tracker, then tracks <paramref name="retained"/> again as unchanged, each on its own, without
    /// the graphs hanging off them (#2598). For a run that must drop what a pass loaded but keeps saving its own task
    /// and Activity: cleared with everything else, a later load that reached either would track a second instance of it,
    /// and saving the run's own instance would then collide. In the in-memory test implementation, this is a no-op.
    /// </summary>
    void ClearChangeTrackerRetaining(params object[] retained);

    /// <summary>
    /// Returns the number of entities currently tracked by the change tracker.
    /// Used for diagnostics to detect entity accumulation across pages.
    /// </summary>
    int GetChangeTrackerEntityCount();

    /// <summary>
    /// Selectively detaches schema/type entities from the change tracker without affecting
    /// CSOs or their AttributeValues. Prevents tracker bloat during import processing.
    /// </summary>
    void DetachSchemaEntitiesFromTracker();

    /// <summary>
    /// Controls whether SaveChangesAsync automatically calls DetectChanges.
    /// Disabled during batch page processing to prevent navigation property traversal
    /// from discovering conflicting entity instances after ClearChangeTracker.
    /// In the in-memory test implementation, this is a no-op.
    /// </summary>
    void SetAutoDetectChangesEnabled(bool enabled);

    #endregion

    #region MVO Change History

    /// <summary>
    /// Creates an MVO change record directly via raw SQL, bypassing EF tracking.
    /// Used for deletion change records where the MVO is about to be removed.
    /// </summary>
    Task CreateMetaverseObjectChangeDirectAsync(MetaverseObjectChange change);

    /// <summary>
    /// Persists pending MVO change records in a single outer transaction. Handles both sets
    /// in one round-trip so the pair is atomic and the per-flush BEGIN/COMMIT overhead is halved
    /// when the cross-page phase produces both:
    /// <list type="bullet">
    ///   <item><paramref name="newChanges"/> — new parent <c>MetaverseObjectChange</c> rows plus
    ///     their attribute and value children (written via raw SQL COPY).</item>
    ///   <item><paramref name="attributeAppendsToExistingChanges"/> — attribute and value children
    ///     appended to parents already persisted in an earlier page flush. Each change must have
    ///     its <c>Id</c> set to the existing parent's id; the parent row itself is not re-inserted
    ///     (respecting <c>IX_MetaverseObjectChanges_ActivityRunProfileExecutionItemId</c>).</item>
    /// </list>
    /// Used by sync processors to persist changes collected during page processing, bypassing the
    /// EF change tracker which is cleared at page boundaries.
    /// </summary>
    Task PersistPendingMvoChangesAsync(
        List<MetaverseObjectChange> newChanges,
        List<MetaverseObjectChange> attributeAppendsToExistingChanges);

    #endregion

    #region Connected System Object — Singular Convenience Methods

    /// <summary>
    /// Creates a single CSO. Convenience wrapper around <see cref="CreateConnectedSystemObjectsAsync(List{ConnectedSystemObject})"/>.
    /// </summary>
    Task CreateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject);

    /// <summary>
    /// Updates a single CSO. Convenience wrapper around <see cref="UpdateConnectedSystemObjectsAsync(List{ConnectedSystemObject})"/>.
    /// </summary>
    Task UpdateConnectedSystemObjectAsync(ConnectedSystemObject connectedSystemObject);

    /// <summary>
    /// Updates a single CSO with new attribute values (e.g., secondary external ID during export).
    /// Convenience wrapper around <see cref="UpdateConnectedSystemObjectsWithNewAttributeValuesAsync"/>.
    /// </summary>
    Task UpdateConnectedSystemObjectWithNewAttributeValuesAsync(
        ConnectedSystemObject connectedSystemObject,
        List<ConnectedSystemObjectAttributeValue> newAttributeValues);

    /// <summary>
    /// Atomically claims an unjoined Connected System Object for a Metaverse Object during export
    /// matching (join-before-provision); the claim succeeds only if the object is still unclaimed
    /// at write time, guarding against two Metaverse Objects racing to join the same object;
    /// returns true if the claim was written, false if another Metaverse Object claimed it first.
    /// On success the row's MetaverseObjectId, JoinType (Joined), DateJoined, Status (Normal) and join
    /// record (the export Synchronisation Rule whose matching found it, #348, and the Object Matching Rule and values
    /// it matched on, #2052) are set; the caller owns fixing up any tracked instance to match (raw SQL bypasses the
    /// change tracker).
    /// </summary>
    Task<bool> TryClaimConnectedSystemObjectForJoinAsync(Guid connectedSystemObjectId, Guid metaverseObjectId, DateTime dateJoined, int joinSyncRuleId, string joinSyncRuleName,
        int? joinObjectMatchingRuleId, string? joinMatchValue);

    #endregion

    #region Pending Export — Singular Convenience Methods

    /// <summary>
    /// Creates a single Pending Export. Convenience wrapper around <see cref="CreatePendingExportsAsync"/>.
    /// </summary>
    Task CreatePendingExportAsync(PendingExport pendingExport);

    /// <summary>
    /// Deletes a single Pending Export. Convenience wrapper around <see cref="DeletePendingExportsAsync"/>.
    /// </summary>
    Task DeletePendingExportAsync(PendingExport pendingExport);

    /// <summary>
    /// Opens a Pending Export batch (#2492): until <see cref="FlushPendingExportBatchAsync"/> or
    /// <see cref="AbandonPendingExportBatch"/>, <see cref="DeletePendingExportForMergeAsync"/> queues its delete rather
    /// than executing it, so the cross-page reference step deletes the Pending Exports its re-evaluation replaces in
    /// one statement per batch. The queue is invisible to every caller: a queued Pending Export reads as already
    /// deleted, anything inserted for the same Connected System Object first executes that object's queued delete,
    /// and a write naming a queued Pending Export throws. Only one batch may be open at a time.
    /// </summary>
    void BeginPendingExportBatch();

    /// <summary>
    /// Deletes the Pending Export a merge is replacing: queued while a Pending Export batch is open (see
    /// <see cref="BeginPendingExportBatch"/>), otherwise at once, exactly as <see cref="DeletePendingExportAsync"/>.
    /// </summary>
    Task DeletePendingExportForMergeAsync(PendingExport pendingExport);

    /// <summary>
    /// Loads, in one query, the Pending Exports of Connected System Objects the open Pending Export batch is about to
    /// evaluate, so <see cref="GetPendingExportLightweightByConnectedSystemObjectIdAsync"/> answers them without a round
    /// trip each (#2492). They are the same tracked instances that method's own query returns, and any write touching
    /// one of them drops it, so a later read goes back to the database. Requires an open batch.
    /// </summary>
    Task PrefetchPendingExportsForBatchAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Executes the open Pending Export batch's queued deletes in one statement and closes the batch. Call it before
    /// the replacements are inserted.
    /// </summary>
    Task FlushPendingExportBatchAsync();

    /// <summary>
    /// Closes the open Pending Export batch without executing its queued deletes, for a batch that failed before
    /// staging its replacements: executing them would lose the queued changes outright.
    /// </summary>
    void AbandonPendingExportBatch();

    /// <summary>
    /// Updates a single Pending Export. Convenience wrapper around <see cref="UpdatePendingExportsAsync"/>.
    /// </summary>
    Task UpdatePendingExportAsync(PendingExport pendingExport);

    /// <summary>
    /// Appends newly evaluated attribute changes onto an existing Pending Export without touching its
    /// <see cref="PendingExport.ChangeType"/> or <see cref="PendingExport.Status"/>. Used when a Metaverse
    /// Object change arrives for a PendingProvisioning Connected System Object whose Create has already
    /// been sent (or auto-confirmed away) and is awaiting confirmation by import: the Create must never be
    /// deleted and replaced (that would mean sending a second Create, which most connectors reject for an
    /// object that already exists), so the change queues Pending on the same row instead, and travels as an
    /// Update once <c>SyncEngine.ReconcileCsoAgainstPendingExport</c> confirms the Create and flips the
    /// row's ChangeType (SyncEngine.Reconciliation.cs).
    /// </summary>
    /// <param name="pendingExportId">The Pending Export to append to.</param>
    /// <param name="changesToAdd">The newly evaluated attribute changes to add, already carrying their own
    /// <see cref="PendingExportAttributeValueChange.Id"/>; implementations set
    /// <see cref="PendingExportAttributeValueChange.PendingExportId"/>.</param>
    /// <param name="changeIdsToRemove">The ids of existing attribute changes the new ones supersede (same
    /// value-level merge semantics as <c>SyncEngine.MergeAttributeChangesIntoPendingExport</c>; computed by
    /// the caller, which owns the merge policy), removed before the additions above.</param>
    Task AppendAttributeChangesToPendingExportAsync(
        Guid pendingExportId,
        IReadOnlyList<PendingExportAttributeValueChange> changesToAdd,
        IReadOnlyList<Guid> changeIdsToRemove);

    /// <summary>
    /// Retrieves the Update Pending Exports of a Connected System (not being executed) that carry at least one queued
    /// change (Pending or ExportedNotConfirmed) attributed to an export Synchronisation Rule which may no longer
    /// authorise it: the account is no longer joined, the rule is missing or disabled, or (for an attribute that is not
    /// a class membership attribute) the rule has no enabled Attribute Flow for the change's attribute. A candidate
    /// filter only; <c>ISyncEngine.SelectQueuedChangesWithoutAuthority</c> makes the decision. Loaded untracked with
    /// their attribute changes and their Connected System Object (without its attribute values).
    /// </summary>
    /// <param name="connectedSystemId">The Connected System whose exports are about to run.</param>
    /// <param name="classMembershipAttributeIds">The Connected System's class membership attribute ids, which have no
    /// Attribute Flow of their own and so are not candidates on that ground alone.</param>
    Task<List<PendingExport>> GetUpdatePendingExportsWithQueuedChangesPossiblyWithoutAuthorityAsync(int connectedSystemId, IReadOnlyCollection<int> classMembershipAttributeIds);

    /// <summary>
    /// Withdraws queued Pending Export attribute changes by id, then deletes every Update Pending Export (not being
    /// executed) they belonged to that is left with no attribute changes at all.
    /// </summary>
    /// <param name="attributeChangeIds">The attribute changes to withdraw.</param>
    /// <returns>How many attribute changes were withdrawn and how many emptied Pending Exports were deleted.</returns>
    Task<(int ChangesWithdrawn, int PendingExportsDeleted)> WithdrawPendingExportAttributeChangesAsync(IReadOnlyCollection<Guid> attributeChangeIds);

    #endregion

    #region Export Evaluation Support

    /// <summary>
    /// Gets all CSOs joined to a specific MVO across all Connected Systems.
    /// Used during MVO deletion to find all provisioned CSOs for delete exports.
    /// </summary>
    Task<List<ConnectedSystemObject>> GetConnectedSystemObjectsByMetaverseObjectIdAsync(Guid metaverseObjectId);

    /// <summary>
    /// The Connected System Objects of every Connected System but <paramref name="excludeConnectedSystemId"/> joined to
    /// each of <paramref name="metaverseObjectIds"/>, keyed by Metaverse Object id, with the same type and attribute values
    /// as <see cref="GetConnectedSystemObjectsByMetaverseObjectIdAsync"/>. Contributor re-election reads a synchronisation
    /// page's objects this way once it has several to re-elect (#3059); it never re-elects from the system being
    /// synchronised, so that system's objects, already loaded and possibly with only some of their values, are left alone.
    /// </summary>
    /// <param name="metaverseObjectIds">The Metaverse Objects to read for.</param>
    /// <param name="excludeConnectedSystemId">The Connected System whose objects are left out.</param>
    /// <param name="maxValuesPerMetaverseObject">A Metaverse Object whose joined objects hold more values than this in
    /// total is left out of the result, to be read singly, so a page of large groups cannot load every member value at
    /// once. Every other requested id has an entry, empty when nothing else is joined to it.</param>
    Task<Dictionary<Guid, List<ConnectedSystemObject>>> GetConnectedSystemObjectsByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int excludeConnectedSystemId, int maxValuesPerMetaverseObject);

    /// <summary>
    /// Gets all CSOs joined to any of the given MVOs across all Connected Systems, in one query,
    /// grouped by MVO ID. LEAN SHAPE: only the external ID and secondary external ID attribute
    /// values (with their Attribute) are loaded, because MVO deletion and reference recall need
    /// nothing else from the attribute graph; a full include would materialise every membership
    /// row of any deleted group (issue #993). Do not use where the full attribute graph is needed.
    /// </summary>
    Task<Dictionary<Guid, List<ConnectedSystemObject>>> GetConnectedSystemObjectsForMvoDeletionAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// Disconnects the given CSOs from their MVOs in one set-based statement: nulls
    /// <c>MetaverseObjectId</c> and <c>DateJoined</c> and resets <c>JoinType</c> to
    /// <c>NotJoined</c>. Any tracked instances are fixed up to match so a later SaveChanges
    /// does not write stale join state back. Used by MVO deletion to detach CSOs without a
    /// round trip per object (issue #993).
    /// </summary>
    Task DisconnectConnectedSystemObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Gets CSOs joined to MVOs that are targeted by the specified Connected Systems.
    /// Returns a dictionary keyed by (MvoId, ConnectedSystemId) for O(1) lookup during export evaluation.
    /// </summary>
    Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByTargetSystemsAsync(
        IEnumerable<int> targetConnectedSystemIds);

    /// <summary>
    /// Gets CSOs joined to specific MVOs within the specified target Connected Systems.
    /// Used for per-page export evaluation cache refresh — loads only CSOs relevant to the current page's MVOs.
    /// Returns a dictionary keyed by (MvoId, ConnectedSystemId) for O(1) lookup.
    /// </summary>
    Task<Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject>> GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync(
        IEnumerable<Guid> mvoIds, IEnumerable<int> targetConnectedSystemIds);

    /// <summary>
    /// Batch loads CSO attribute values for the specified CSO IDs.
    /// Used to pre-load target CSO attribute values for no-net-change detection during export evaluation.
    /// </summary>
    Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesByCsoIdsAsync(IEnumerable<Guid> csoIds);

    /// <summary>
    /// Reads the scalar values the given Connected System Objects hold for the given attributes only, never tracked and
    /// attached to nothing the context holds (#3170): what scoping compares, without the rest of an object's values (every
    /// member of a large group). A null <paramref name="attributeIds"/> reads every attribute, for a caller whose
    /// criteria cannot list the attributes they read; an empty one reads none. Values carry their scalar fields, attribute
    /// id and a shell of their object holding its id.
    /// </summary>
    Task<List<ConnectedSystemObjectAttributeValue>> GetConnectedSystemObjectAttributeValuesAsync(
        IReadOnlyCollection<Guid> connectedSystemObjectIds, IReadOnlyCollection<int>? attributeIds);

    /// <summary>
    /// The target Connected System Objects' attribute values for export evaluation's no-net-change detection, as
    /// <see cref="GetCsoAttributeValuesByCsoIdsAsync"/> loads them, except that each attribute a member question names is
    /// loaded in part (#2832): only the values that could name one of its Metaverse Objects, as a member joined to one, or
    /// unresolved with that object's id as its text. Every other value is loaded whole.
    /// </summary>
    /// <param name="csoIds">The target Connected System Objects.</param>
    /// <param name="memberQuestions">The attributes to load in part; at most one per object and attribute.</param>
    Task<List<ConnectedSystemObjectAttributeValue>> GetCsoAttributeValuesForExportEvaluationAsync(
        IReadOnlyCollection<Guid> csoIds, IReadOnlyCollection<ExportEvaluationMemberQuestion> memberQuestions);

    /// <summary>
    /// Gets a single CSO joined to a specific MVO within a Connected System.
    /// Used during export evaluation to find existing CSOs for provisioning decisions.
    /// </summary>
    Task<ConnectedSystemObject?> GetConnectedSystemObjectByMetaverseObjectIdAsync(Guid metaverseObjectId, int connectedSystemId);

    /// <summary>
    /// Per Metaverse Object joined to an object in the Connected System, the identifier a change record shows for a
    /// reference to that object: exactly what <c>ExportChangeHistoryBuilder.GetCsoDisplayIdentifier</c> gives for the
    /// object (its name, else its external id, else its secondary external id, else its id). Summary tier (#2598): a
    /// Pending Export's snapshot needs only this, and loading the whole object brought every member value of a
    /// referenced group. Untracked; Metaverse Objects with no object in the system are absent.
    /// </summary>
    Task<Dictionary<Guid, string>> GetReferenceDisplayIdentifiersByMetaverseObjectIdsAsync(IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId);

    /// <summary>
    /// What references to the given Metaverse Objects are written as in a Connected System: per
    /// Metaverse Object joined to an object there, that object's id and anchor. Summary-tier; used by
    /// export execution to resolve deferred references without materialising the referenced objects.
    /// </summary>
    Task<Dictionary<Guid, ReferenceAnchorSummary>> GetReferenceAnchorsByMetaverseObjectIdsAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds, int connectedSystemId);

    /// <summary>
    /// Gets a single Connected System Object Type attribute by ID.
    /// Used during export to determine attribute data types.
    /// </summary>
    Task<ConnectedSystemObjectTypeAttribute?> GetAttributeAsync(int id);

    /// <summary>
    /// Gets multiple Connected System Object Type attributes by their IDs.
    /// Returns a dictionary keyed by attribute ID for O(1) lookup.
    /// Used during batch export processing to pre-fetch attribute definitions.
    /// </summary>
    Task<Dictionary<int, ConnectedSystemObjectTypeAttribute>> GetAttributesByIdsAsync(IEnumerable<int> ids);

    #endregion

    #region Export Execution Support

    /// <summary>
    /// Gets the count of Pending Exports that are ready for execution.
    /// Applies database-level filtering for status, retry timing, and max retries.
    /// </summary>
    Task<int> GetExecutableExportCountAsync(int connectedSystemId);

    /// <summary>
    /// Run Profile Safeguards (#1618): the count of executable Pending Exports per change type,
    /// same filtering as <see cref="GetExecutableExportCountAsync"/>. Read once at the start of an
    /// Export run so the ledger can decide, per type, whether the whole type is withheld this run.
    /// A change type with nothing pending is absent from the dictionary.
    /// </summary>
    Task<Dictionary<PendingExportChangeType, int>> GetExecutableExportCountsByChangeTypeAsync(int connectedSystemId);

    /// <summary>
    /// Gets all Pending Exports that are ready for execution.
    /// Applies database-level filtering for status, retry timing, and max retries.
    /// </summary>
    Task<List<PendingExport>> GetExecutableExportsAsync(int connectedSystemId);

    /// <summary>
    /// Selects the next batch of executable exports, using keyset pagination ordered by (CreatedAt, Id).
    /// Pass the CreatedAt and Id of the last row of the previous batch to fetch the next one;
    /// pass null for both to start from the beginning. Keyset (rather than offset) paging keeps
    /// batch collection a single forward sweep even as executed rows drop out of the query and
    /// deferred rows remain in it (issue #985). Summary-tier (#2813): the selection decides from the
    /// summaries alone, and the chosen exports are loaded with <see cref="GetPendingExportsByIdsAsync"/>
    /// by whichever context executes them. Eligibility is the whole of the readiness check: an Update with
    /// no exportable attribute change, and a Create or Delete already exported, are never selected.
    /// </summary>
    /// <param name="excludedChangeTypes">Run Profile Safeguards (#1618): change types withheld for
    /// the whole run, excluded at the database level; null or empty excludes nothing.</param>
    Task<List<ExecutableExportSummary>> GetExecutableExportBatchSummaryAsync(int connectedSystemId, int take, DateTime? afterCreatedAt, Guid? afterId,
        IReadOnlyCollection<PendingExportChangeType>? excludedChangeTypes = null);

    /// <summary>
    /// Collects the ids of all remaining executable exports with unresolved references (deferred)
    /// strictly after the given keyset cursor, in a single call. Used by the export batch-collection
    /// loop to fast-path once a batch is discovered to be made up entirely of deferred exports,
    /// instead of continuing to page through the remainder 100 rows at a time purely to build the
    /// deferred list (issue #985). Ids only: the deferred pass loads them a chunk at a time with
    /// <see cref="GetPendingExportsByIdsAsync"/>. Same ordering and filtering semantics as
    /// <see cref="GetExecutableExportBatchSummaryAsync"/>, restricted to HasUnresolvedReferences exports.
    /// </summary>
    Task<List<Guid>> GetRemainingDeferredExportIdsAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId);

    /// <summary>
    /// What the deferred pass orders the given exports by (#2905): each export's attribute value change count, and each
    /// export holding an unresolved reference to the object of another export among them whose anchor that export
    /// supplies: the object holds no anchor yet, or the export, not being a Create, changes it; and the Metaverse Objects
    /// whose anchor an export among them supplies (#2605). Summary-tier, read after the first pass has written everything
    /// it will: no export or change is loaded.
    /// </summary>
    Task<DeferredExportOrderingSummary> GetDeferredExportOrderingSummaryAsync(int connectedSystemId, IReadOnlyCollection<Guid> pendingExportIds);

    /// <summary>
    /// Returns whether any executable exports WITHOUT unresolved references exist strictly after
    /// the given keyset cursor. Guards the deferred-collection fast path (issue #985): deferred
    /// and executable exports interleave in (CreatedAt, Id) order, so an all-deferred batch does
    /// not prove the rest of the queue is deferred too. Same filtering semantics as
    /// <see cref="GetExecutableExportBatchSummaryAsync"/>, restricted to non-deferred exports; a cheap
    /// existence check with no entity materialisation.
    /// </summary>
    Task<bool> AnyExecutableNonDeferredExportsAfterAsync(int connectedSystemId, DateTime? afterCreatedAt, Guid? afterId);

    /// <summary>
    /// Marks Pending Exports as Executing with the current UTC timestamp.
    /// Uses raw SQL in production for efficiency.
    /// </summary>
    /// <returns>The time written to each one's <see cref="PendingExport.LastAttemptedAt"/>, to the microsecond the
    /// database holds, so <see cref="ReleaseExecutingPendingExportsAsync"/> can tell this mark from a later one.</returns>
    Task<DateTime> MarkPendingExportsAsExecutingAsync(IList<PendingExport> pendingExports);

    /// <summary>
    /// Writes each retry state onto its Pending Export, but only while that row is still Executing under the mark made at
    /// <paramref name="markedAt"/>, and returns the ids it wrote (#2083, #2197). The inverse of <see cref="MarkPendingExportsAsExecutingAsync"/>, used when a batch is cancelled
    /// or fails: an export the run never got to goes back as it was before the batch was sent, and one that failed gets
    /// one failed attempt. A row whose result was already recorded has left Executing, so it is never overwritten, and a
    /// Create whose success was recorded is never put back to be sent again. Only the Pending Export's own retry columns
    /// are written; its attribute changes are left as they are. A row a later run has marked Executing again (possible once
    /// a cancelled run has let the next start before it has finished putting its batch back) carries that run's mark, and
    /// is left to it.
    /// </summary>
    /// <param name="states">The state to write onto each Pending Export.</param>
    /// <param name="markedAt">The time <see cref="MarkPendingExportsAsExecutingAsync"/> returned when the batch was marked.</param>
    /// <returns>The ids of the Pending Exports written.</returns>
    Task<IReadOnlySet<Guid>> ReleaseExecutingPendingExportsAsync(IReadOnlyCollection<PendingExportRetryState> states, DateTime markedAt);

    /// <summary>
    /// Recovers Pending Exports stranded in Status Executing by a worker crash or restart mid-export, in
    /// one set-based statement. Called once at Worker startup, alongside <c>RecoverStaleWorkerTasksAsync</c>:
    /// at startup nothing can genuinely be exporting, the same single-worker assumption that recovery already
    /// makes. Without this, an Executing row is picked up by neither <see cref="GetExecutableExportsAsync"/>
    /// (Pending, Exported, ExportNotConfirmed only) nor import reconciliation (which now deliberately excludes
    /// Executing, since it is meant to be under a connector's control), so it would otherwise be stranded forever.
    /// A Pending Export moves to Exported when any of its attribute changes already carries
    /// ExportedPendingConfirmation or ExportedNotConfirmed (something was already sent, so the next confirming
    /// import reconciles it rather than the export being re-sent), or to Pending when nothing has been sent yet
    /// (the next export run retries it). ErrorCount is left untouched either way.
    /// </summary>
    /// <returns>The number of Pending Exports recovered.</returns>
    Task<int> RecoverStrandedExecutingPendingExportsAsync();

    /// <summary>
    /// Removes every Pending Export a Worker left Incomplete (#2919), with its changes: a large staging call writes its
    /// Pending Exports and their changes across several connections and makes them live together at the end, so one that
    /// stopped part-way leaves rows no reader sees and nothing will finish. Called once at Worker startup, alongside
    /// <see cref="RecoverStrandedExecutingPendingExportsAsync"/>, under the same single-worker assumption.
    /// </summary>
    /// <returns>The number of Pending Exports removed.</returns>
    Task<int> RemoveIncompletePendingExportsAsync();

    /// <summary>
    /// Loads Pending Exports by id for execution (#2813): the one load of an export's graph that export execution
    /// uses, for a batch run sequentially, a batch re-loaded on a parallel worker's own context, and a chunk of the
    /// deferred pass alike, so no path can be handed a graph another path's Connector reads differently. Untracked, in
    /// (CreatedAt, Id) order, with each change's attribute, and the object with its type and its attribute values
    /// with their attributes. An id with no row is left out.
    /// <para>
    /// A large multi-valued reference attribute (a group's members) is loaded in part (#2816): with only the values the
    /// batch's changes could match, beside how many it holds (<c>ConnectedSystemObject.PartiallyLoadedAttributes</c>; read through
    /// <c>HeldValueCount</c>, <c>HoldsAnyValue</c> and <c>HeldValuesOf</c>). Such an object is never saved back. An
    /// attribute a change replaces or clears, or that its changes could empty, is loaded whole.
    /// </para>
    /// </summary>
    Task<List<PendingExport>> GetPendingExportsByIdsAsync(IReadOnlyCollection<Guid> pendingExportIds);

    #endregion

    #region Preview Backstops (#288)

    /// <summary>
    /// Begins a database transaction that is unconditionally rolled back when the returned scope is disposed,
    /// whatever happened inside it: the outermost defence-in-depth layer around the synchronisation preview's
    /// zero-side-effect guarantee (PRD requirement 8). Any write that slipped past the preview path's other
    /// guards is discarded rather than committed. Returns null when the underlying provider is not relational
    /// (the in-memory test repository), where there is no transaction to hold; the preview's other layers
    /// still apply there.
    /// </summary>
    Task<IAsyncDisposable?> BeginRollbackOnlyTransactionAsync();

    /// <summary>
    /// Opens a repository on its own database context over the same database, for a read-only walk that must leave
    /// this repository's change tracker and transaction untouched (#2598): a preview evaluating a whole system page by
    /// page while its caller saves progress on this repository. A synchronisation page holds its Metaverse Objects
    /// untracked under tracked Connected System Objects, which is safe only while nothing saves on that context with
    /// change detection on; a walk on its own context never meets its caller's saves. A synchronisation also writes its
    /// history on one (#2874), in transactions of its own that never meet the run's. Disposing the scope disposes
    /// the context. Repositories with no context of their own (in memory) return a scope over themselves.
    /// </summary>
    ISyncRepositoryScope OpenIsolatedScope();

    /// <summary>
    /// Begins a database transaction that the writes made through this repository join until it is committed or
    /// disposed, so a set of them lands together or not at all (#2197): an export's recorded result and the External ID
    /// it assigned, say. Returns null when a transaction is already open, whose writes these then join and whose owner
    /// commits them, or when the provider is not relational (the in-memory test repository).
    /// </summary>
    Task<ISyncRepositoryTransaction?> BeginTransactionAsync();

    /// <summary>
    /// Creates a savepoint in the transaction this repository's writes are joining (#2848), so a step can roll back a
    /// failed attempt and carry on in the same transaction. Returns null when no transaction is open, or when the
    /// provider is not relational (the in-memory test repository): each write then lands as it is made, and there is
    /// nothing to roll back to.
    /// </summary>
    Task<ISyncRepositorySavepoint?> CreateSavepointAsync();

    /// <summary>
    /// Removes the Pending Exports this repository staged across parallel connections for a transaction it held, that the
    /// transaction did not make live (#2848): all of them once it has rolled back, and any whose staging failed once it has
    /// committed. A synchronisation page calls it when its transaction has ended, whichever way. Returns the number removed;
    /// 0 where nothing was staged that way (the in-memory test repository never stages).
    /// </summary>
    Task<int> RemovePendingExportsStagedForTransactionAsync();

    #endregion

    #region Generated Values (#242)

    /// <summary>
    /// Which of the given normalised (lower-cased) values some Metaverse Object other than
    /// <paramref name="excludingMetaverseObjectId"/> already holds for <paramref name="metaverseAttributeId"/>:
    /// the Metaverse availability gate (Unique Value Generation, plan "The service"). Id-only: no
    /// <see cref="MetaverseObject"/> is hydrated. Case-insensitive over the <c>LOWER("StringValue")</c>
    /// expression index (plan decision 13); callers must pass values already lower-cased so the comparison
    /// matches the index expression exactly rather than relying on the database to lower-case again. Returns an
    /// empty set for an empty <paramref name="normalisedValues"/> without querying.
    /// </summary>
    Task<HashSet<string>> GetMetaverseAttributeValuesInUseAsync(int metaverseAttributeId, IReadOnlyCollection<string> normalisedValues, Guid? excludingMetaverseObjectId);

    /// <summary>
    /// The connector-space counterpart of <see cref="GetMetaverseAttributeValuesInUseAsync"/>, over
    /// <c>ConnectedSystemObjectAttributeValues</c>. A Connected System Object Type attribute id is unique across
    /// every Connected System, so no system id is needed to disambiguate which system's attribute this is.
    /// </summary>
    Task<HashSet<string>> GetConnectedSystemAttributeValuesInUseAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues, Guid? excludingConnectedSystemObjectId);

    /// <summary>
    /// Every Connected System Object holding one of the given normalised (lower-cased) text values for
    /// <paramref name="connectedSystemObjectTypeAttributeId"/>, with the Metaverse Object each is joined to
    /// (Unique Value Generation, #242: the import-mode connector-space gate). Returns holders rather than a
    /// taken set so one query per attribute serves a whole batch, and the gate can treat the requesting
    /// object's own accounts (joined in memory this pass, or already saved) as free while every other holder
    /// still blocks. Case-insensitive over the <c>LOWER("StringValue")</c> comparison; id-only, nothing hydrated.
    /// </summary>
    Task<IReadOnlyList<ConnectorSpaceValueHolder>> GetConnectedSystemAttributeValueHoldersAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues);

    /// <summary>
    /// Up to <paramref name="maximumCount"/> distinct, non-empty text values Connected System Objects in
    /// <see cref="ConnectedSystemObjectStatus.Normal"/> status hold for <paramref name="connectedSystemObjectTypeAttributeId"/>
    /// (Unique Value Generation, #242, release 3): the live probe's control values, values JIM knows the target holds,
    /// so a search that does not return one is exposed as unable to see what it is looking for. Obsolete objects (gone
    /// from the target) and objects pending provisioning (not in the target yet) are skipped. Which values come back
    /// is unspecified; empty when JIM holds none (typically a first load) or <paramref name="maximumCount"/> is zero.
    /// </summary>
    Task<IReadOnlyList<string>> GetConnectedSystemAttributeSampleValuesAsync(int connectedSystemObjectTypeAttributeId, int maximumCount);

    /// <summary>
    /// The numeric counterpart of <see cref="GetConnectedSystemAttributeValueHoldersAsync"/>, matching either
    /// <c>IntValue</c> or <c>LongValue</c>.
    /// </summary>
    Task<IReadOnlyList<ConnectorSpaceValueHolder>> GetConnectedSystemAttributeNumberHoldersAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<long> values);

    /// <summary>
    /// The numeric counterpart of <see cref="GetMetaverseAttributeValuesInUseAsync"/>, for Number and Long
    /// Number generation targets. A candidate is taken if it matches an existing value in either <c>IntValue</c>
    /// or <c>LongValue</c>: the two columns back the same attribute type distinction, not two independent value
    /// spaces, so a number already held as one still collides with the other.
    /// </summary>
    Task<HashSet<long>> GetMetaverseAttributeNumbersInUseAsync(int metaverseAttributeId, IReadOnlyCollection<long> values, Guid? excludingMetaverseObjectId);

    /// <summary>
    /// The connector-space counterpart of <see cref="GetMetaverseAttributeNumbersInUseAsync"/>.
    /// </summary>
    Task<HashSet<long>> GetConnectedSystemAttributeNumbersInUseAsync(int connectedSystemObjectTypeAttributeId, IReadOnlyCollection<long> values, Guid? excludingConnectedSystemObjectId);

    /// <summary>
    /// Which of the given normalised (lower-cased) values a live <see cref="GeneratedValueAssignment"/> already
    /// holds for the given attribute: the fifth gate ("other objects' live assignments for the attribute", plan
    /// "The service"), a targeted read over the filtered unique indexes
    /// (<c>IX_GeneratedValueAssignments_MvAttributeId_NormalisedValue_Unique</c> and its Connected System
    /// counterpart) rather than a scan of every assignment a generation has ever produced. Exactly one
    /// of <paramref name="metaverseAttributeId"/> and <paramref name="connectedSystemObjectTypeAttributeId"/>
    /// must be given (both set or neither set throws <see cref="ArgumentException"/>), matching the attribute
    /// the caller's mode targets, never the <c>SyncRuleMappingGeneration</c> that produced the request: two
    /// different generation rows targeting the same attribute (plan decision 3) must not be able to issue the
    /// same value to two different objects, which scoping this by generation instead of by attribute would miss.
    /// A row whose object (the <c>MetaverseObjectId</c> or <c>ConnectedSystemObjectId</c> for the mode) is
    /// <paramref name="excludingObjectId"/> is not counted as held, the same self-exclusion every other gate
    /// gives the requesting object. Callers must pass values already lower-cased, matching every other gate's
    /// convention. Returns an empty set for an empty <paramref name="normalisedValues"/> without querying.
    /// </summary>
    Task<HashSet<string>> GetGeneratedValueAssignmentValuesInUseAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues, Guid? excludingObjectId);

    /// <summary>
    /// Creates one or more <see cref="GeneratedValueAssignment"/> rows. A concurrent insert that collides on the
    /// cross-assignment unique index on (attribute, normalised value) (plan decision 13) surfaces as
    /// <see cref="JIM.Models.Exceptions.GeneratedValueConflictException"/>, so the losing side of the race can
    /// recognise it and draw the next candidate, rather than the write failing as an unclassified database error.
    /// </summary>
    Task CreateGeneratedValueAssignmentsAsync(IReadOnlyCollection<GeneratedValueAssignment> assignments);

    /// <summary>
    /// Saves changes to an existing, already-persisted assignment, stamping
    /// <see cref="GeneratedValueAssignment.LastUpdated"/>.
    /// </summary>
    Task UpdateGeneratedValueAssignmentAsync(GeneratedValueAssignment assignment);

    /// <summary>
    /// Deletes assignments by id: page-flush lifecycle reconciliation's removal when another contributor wins an
    /// attribute or a value is recalled (plan: Assignment lifecycle). Retirement, where it applies, is the
    /// caller's responsibility to write first; deleting the assignment here does not retire its value.
    /// </summary>
    Task DeleteGeneratedValueAssignmentsAsync(IReadOnlyCollection<Guid> assignmentIds);

    /// <summary>
    /// The live assignment for a Metaverse Object's generated attribute (import mode), if any.
    /// </summary>
    Task<GeneratedValueAssignment?> GetGeneratedValueAssignmentAsync(Guid metaverseObjectId, int metaverseAttributeId);

    /// <summary>
    /// The export-mode counterpart of <see cref="GetGeneratedValueAssignmentAsync"/>: the live assignment for a
    /// Connected System Object's generated attribute, if any.
    /// </summary>
    Task<GeneratedValueAssignment?> GetGeneratedValueAssignmentForConnectedSystemObjectAsync(Guid connectedSystemObjectId, int connectedSystemObjectTypeAttributeId);

    /// <summary>
    /// Every live assignment (import mode) for the given Metaverse Objects, across every generated attribute.
    /// The caller batches per page; this loads exactly the ids it is given. <c>AsNoTracking</c>.
    /// </summary>
    Task<List<GeneratedValueAssignment>> GetGeneratedValueAssignmentsForMetaverseObjectsAsync(IReadOnlyCollection<Guid> metaverseObjectIds);

    /// <summary>
    /// The export-mode counterpart of <see cref="GetGeneratedValueAssignmentsForMetaverseObjectsAsync"/>, keyed
    /// on Connected System Object.
    /// </summary>
    Task<List<GeneratedValueAssignment>> GetGeneratedValueAssignmentsForConnectedSystemObjectsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Every live assignment a generated mapping is currently responsible for, across every object it has
    /// produced a value for. Used when the mapping's settings change in a way that must revisit its assignments.
    /// </summary>
    Task<List<GeneratedValueAssignment>> GetGeneratedValueAssignmentsForGenerationAsync(int syncRuleMappingGenerationId);

    /// <summary>
    /// The sequence counter for a target attribute, if one has been created yet (the first block reservation
    /// creates it; see <see cref="ReserveGeneratedValueSequenceBlockAsync"/>). Exactly one of
    /// <paramref name="metaverseAttributeId"/> and <paramref name="connectedSystemObjectTypeAttributeId"/> must
    /// be given; both set or neither set throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<GeneratedValueSequence?> GetGeneratedValueSequenceAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId);

    /// <summary>
    /// The seed for a counter's first use (plan decision 3): the highest existing value already held for the
    /// attribute, read across numeric storage (<c>IntValue</c>, <c>LongValue</c>) and purely-numeric text values
    /// (<c>StringValue</c> matching <c>^[0-9]+$</c>, between 1 and 18 digits so it fits a <c>bigint</c>, cast to
    /// <c>bigint</c>). Null when the attribute holds no such value anywhere.
    /// <para>
    /// A prefixed or zero-padded text value (for example "EMP0042") is not purely numeric, so it is never
    /// considered here; a sequence flow that expects to pick up numbering from values shaped like that will not
    /// see them and starts from its own configured start value instead.
    /// </para>
    /// </summary>
    Task<long?> GetHighestNumericValueForAttributeAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId);

    /// <summary>
    /// The run of held numbers starting at <see cref="SequenceSkipQuery.From"/> (#2031): the lowest number at or
    /// above it, stepping by <see cref="SequenceSkipQuery.Increment"/>, that nothing JIM records holds for the query's
    /// attribute, and every holding of the numbers below that. Holdings are read from every store the uniqueness
    /// gates read: the attribute's own values (Metaverse in import mode, Connected System in export mode), in import
    /// mode the participating targets' values, live generated value assignments, and the retired values register.
    /// <para>
    /// Nothing is excluded here; the holders come back so the caller can apply the gates' own-value rules per object
    /// in memory, the same way <see cref="GetConnectedSystemAttributeValueHoldersAsync"/> serves the connector-space
    /// gate. One query however long the run is, so a Sequence whose counter sits below a population that already
    /// holds its numbers (typically after Start again) skips the whole run in one step.
    /// </para>
    /// <para>
    /// The answer is where to resume drawing, never a value to issue; the gates still check the number drawn next
    /// (see <see cref="SequenceSkipQuery"/>).
    /// </para>
    /// </summary>
    Task<SequenceHeldRun> GetSequenceHeldRunAsync(SequenceSkipQuery query);

    /// <summary>
    /// Atomically reserves a block of <paramref name="count"/> numbers from the attribute's counter and returns
    /// the block: its first number, the counter as it stood straight afterwards and a marker of the counter's last
    /// administrator move, the last two being what <see cref="ReturnUnusedGeneratedValueSequenceNumbersAsync"/> needs
    /// to hand back the numbers a run did not issue. The reserved block is
    /// <c>first, first + increment, ..., first + (count - 1) * increment</c>. Creates the counter row, seeded at
    /// <paramref name="floor"/>, the first time this attribute is reserved against; a concurrent creation that
    /// loses the race is a harmless no-op, since the advance that follows is what actually moves the counter.
    /// <para>
    /// The counter only ever moves forward: its stored value becomes
    /// <c>GREATEST(current, floor) + count * increment</c>, so a <paramref name="floor"/> below the counter's
    /// current position has no effect beyond this call's own advance, and two concurrent reservations against the
    /// same attribute serialise on the row and never overlap.
    /// </para>
    /// <para>
    /// Numbers drawn from the block and not issued (a gate rejected them, or the object's generation failed after
    /// drawing) are never used again. The block's undrawn tail is handed back at the end of the run
    /// (<see cref="ReturnUnusedGeneratedValueSequenceNumbersAsync"/>) when nothing else has moved the counter since,
    /// and is otherwise a gap; a gap is expected (plan decision 3), is never backfilled, and never causes a number
    /// to be re-issued.
    /// </para>
    /// </summary>
    Task<GeneratedValueSequenceBlock> ReserveGeneratedValueSequenceBlockAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long floor, int count, int increment);

    /// <summary>
    /// Hands back the undrawn tail of <paramref name="block"/>, from <paramref name="firstUnused"/> on, by moving the
    /// attribute's counter back to <paramref name="firstUnused"/> (#2044), so the next run carries on from the number
    /// after the last one this run drew rather than from the end of its block. A compare-and-swap: it only moves the
    /// counter when it still stands exactly where this reservation left it (<see cref="GeneratedValueSequenceBlock.CounterAfter"/>)
    /// and no administrator has moved it since (<see cref="GeneratedValueSequenceBlock.CounterMovedStamp"/>); otherwise
    /// another run has reserved after this one, or a raised start or Start again has moved it, and the tail stays a gap.
    /// Either way no number another run may issue is ever handed back. <see cref="GeneratedValueSequence.LastMovedAt"/>
    /// is left alone: this is not an administrator move.
    /// </summary>
    /// <returns>Whether the counter was moved back.</returns>
    Task<bool> ReturnUnusedGeneratedValueSequenceNumbersAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, GeneratedValueSequenceBlock block, long firstUnused);

    /// <summary>
    /// Advances a counter's display-only <see cref="GeneratedValueSequence.AssignedCount"/> by
    /// <paramref name="by"/>, once the caller has determined how many numbers from a reserved block were
    /// actually issued. Never gates anything; it exists purely to keep the counter's "issued so far" figure
    /// accurate for display.
    /// </summary>
    Task IncrementGeneratedValueSequenceAssignedCountAsync(int sequenceId, long by);

    /// <summary>
    /// Raises a counter's <see cref="GeneratedValueSequence.NextValue"/> to <paramref name="newStart"/> when
    /// that is higher than its current position, stamping <see cref="GeneratedValueSequence.LastMovedAt"/> and
    /// <see cref="GeneratedValueSequence.LastMovedBySyncRuleMappingId"/> (Unique Value Generation, #242, plan
    /// decision 3: a generated Sequence mapping's save reports the skip when its configured
    /// <see cref="Logic.SyncRuleMappingGeneration.SequenceStart"/> is raised above the counter). Never seeds a
    /// counter that does not exist yet: with nothing to move, there is nothing to report, and the correct seed
    /// for a first-ever use is decided at generation time (the higher of the flow's start and the attribute's
    /// highest existing value), which this method deliberately leaves alone.
    /// </summary>
    /// <returns>
    /// The counter's <see cref="GeneratedValueSequence.NextValue"/> before the raise, when a row existed and
    /// <paramref name="newStart"/> raised it; null when no counter row exists yet, or one exists but
    /// <paramref name="newStart"/> is at or below its current position (no effect either way).
    /// </returns>
    Task<long?> RaiseGeneratedValueSequenceIfHigherAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long newStart, int syncRuleMappingId);

    /// <summary>
    /// Unconditionally sets a counter's <see cref="GeneratedValueSequence.NextValue"/> to <paramref name="newValue"/>,
    /// in either direction, stamping <see cref="GeneratedValueSequence.LastMovedAt"/> and
    /// <see cref="GeneratedValueSequence.LastMovedBySyncRuleMappingId"/>: "Start again" (plan "The service",
    /// <c>StartAgainAsync</c>), which deliberately moves the counter backwards to the flow's configured start
    /// value. A no-op, reported as no change, when no counter row exists yet for the attribute; "Start again"
    /// has nothing to restart until the counter has been seeded by a real generation.
    /// </summary>
    /// <returns>The counter's <see cref="GeneratedValueSequence.NextValue"/> before the move, or null when no
    /// counter row exists yet.</returns>
    Task<long?> ResetGeneratedValueSequenceAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, long newValue, int syncRuleMappingId);

    /// <summary>
    /// How many Metaverse Objects of <paramref name="metaverseObjectTypeId"/>, joined to a Connected System
    /// Object of <paramref name="connectedSystemId"/>, currently hold no value for <paramref name="metaverseAttributeId"/>
    /// (Unique Value Generation, #242, Phase 3): the count behind a generated import mapping's "N existing
    /// objects would receive a value at the next synchronisation" preview line. Works against a mapping
    /// that has not yet been saved (the ids are supplied directly, not resolved from a persisted mapping), so
    /// the portal can show this while an administrator is still composing the mapping.
    /// </summary>
    Task<int> CountMetaverseObjectsAwaitingGeneratedValueAsync(int metaverseObjectTypeId, int connectedSystemId, int metaverseAttributeId);

    /// <summary>
    /// The committed generated values <paramref name="metaverseObjectId"/> currently holds, one row per live
    /// import-mode assignment, denormalised with the attribute, Synchronisation Rule and mapping names a display
    /// surface needs (Unique Value Generation, #242, Phase 3). An EF projection (a UI read, not a worker hot
    /// path); empty when the object holds no generated values.
    /// </summary>
    Task<List<GeneratedValueAssignmentHeader>> GetGeneratedValueAssignmentHeadersForMetaverseObjectAsync(Guid metaverseObjectId);

    #endregion

    #region Collision Remediation (#242, release 4)

    /// <summary>
    /// A live assignment by its id, if it still exists: the target of the Needs Decision exits (authorise a rename,
    /// retry). <c>AsNoTracking</c>.
    /// </summary>
    Task<GeneratedValueAssignment?> GetGeneratedValueAssignmentByIdAsync(Guid assignmentId);

    /// <summary>
    /// One window of the generated values held for an administrator's decision, or released from one where the query asks
    /// (Unique Value Generation, #242, release 4, Phase 9): the Generated Values tab, the Metaverse Object banner and the
    /// REST and PowerShell lists. Ordered by when each value began waiting, newest first, then by id. Every row is named in
    /// the one query (object, type, attribute, systems, Synchronisation Rule), so no row needs a second read. An EF
    /// projection (a UI read). A null total means "not counted".
    /// </summary>
    Task<RangeResultSet<GeneratedValueDecisionHeader>> GetGeneratedValueDecisionHeadersAsync(GeneratedValueDecisionQuery query, int offset, int count, bool includeTotalCount);

    /// <summary>
    /// The ids of every generated value <paramref name="query"/> matches, in the list's order: what a bulk "Try again"
    /// acts on. Held values are few by nature (each is a rejected export), so this is not windowed.
    /// </summary>
    Task<List<Guid>> GetGeneratedValueDecisionIdsAsync(GeneratedValueDecisionQuery query);

    /// <summary>
    /// Every held, allowed-rename and recently corrected generated value, counted in one grouped read by generated flow,
    /// rejecting system and anchoring system (Unique Value Generation, #242, release 4, Phase 9). The application layer
    /// folds the groups into the summary tiles and the per-Synchronisation Rule and per-Connected System indicators.
    /// Groups with nothing to count are absent.
    /// </summary>
    /// <param name="correctedSince">Values Collision Remediation corrected on or after this instant (UTC) count as corrected.</param>
    Task<List<GeneratedValueDecisionCount>> GetGeneratedValueDecisionCountsAsync(DateTime correctedSince);

    /// <summary>
    /// Writes one Collision Remediation revision atomically (plan decision 8, as revised): the assignment's new state
    /// and value, the previous value's retirement where <see cref="GeneratedValueRevision.RetirePreviousValue"/> asks
    /// for it, and, in import mode, the Metaverse value (compare-and-swap on <see cref="GeneratedValueRevision.PreviousValue"/>,
    /// the optimistic concurrency check, with the generated mapping's provenance), the Metaverse Object's change record
    /// and the revision-pending record; in export mode, the queued Pending Export attribute change carrying the value.
    /// One transaction: either every part is written or none is.
    /// </summary>
    /// <returns><see cref="GeneratedValueRevisionResult.Applied"/>, or why nothing was written.</returns>
    Task<GeneratedValueRevisionResult> ApplyGeneratedValueRevisionAsync(GeneratedValueRevision revision);

    /// <summary>
    /// Up to <paramref name="maxResults"/> revision-pending records, oldest first: what each synchronisation drains
    /// after its page loop. <c>AsNoTracking</c>.
    /// </summary>
    Task<List<GeneratedValueRevisionPending>> GetGeneratedValueRevisionsPendingAsync(int maxResults);

    /// <summary>
    /// Whether any revision-pending record exists: lets a delta synchronisation with no changed objects still run the
    /// drain instead of returning early.
    /// </summary>
    Task<bool> AnyGeneratedValueRevisionsPendingAsync();

    /// <summary>
    /// Whether a revision of <paramref name="metaverseAttributeId"/> on <paramref name="metaverseObjectId"/> is still
    /// waiting for a synchronisation: an export rejecting the old value meanwhile is rejecting a value JIM has already
    /// replaced, and must not be remediated a second time.
    /// </summary>
    Task<bool> HasGeneratedValueRevisionPendingAsync(Guid metaverseObjectId, int metaverseAttributeId);

    /// <summary>
    /// Deletes drained revision-pending records by id.
    /// </summary>
    Task DeleteGeneratedValueRevisionsPendingAsync(IReadOnlyCollection<Guid> ids);

    /// <summary>
    /// Returns every Parked Pending Export for the given Connected System Objects to Pending, ready to export at the
    /// next export run (Needs Decision released: Retry, or the generated mapping's configuration changing). The error
    /// count is left as it is: parking never consumed it. Returns how many were released.
    /// </summary>
    Task<int> ReleaseParkedPendingExportsAsync(IReadOnlyCollection<Guid> connectedSystemObjectIds);

    /// <summary>
    /// Clears every "Allow the rename" authorisation a successful export has made moot (Unique Value Generation, #242,
    /// release 4): an allowance answers one rejection by one Connected System, so once an export to that system succeeds
    /// for the object the value belongs to (its Metaverse Object's account there, or in export mode the Connected System
    /// Object itself), the clash it answered no longer exists. Left in place, it would let a later, unrelated rejection
    /// rename a live account without asking again. The assignment returns to Committed with the authorisation, who gave
    /// it and when, and the held-decision context cleared. One set-based statement per export batch over the
    /// <c>RenameAuthorised</c> partial index. Returns how many allowances were cleared.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the exports succeeded against.</param>
    /// <param name="metaverseObjectIds">The Metaverse Objects whose accounts in that system exported successfully.</param>
    /// <param name="connectedSystemObjectIds">The Connected System Objects that exported successfully.</param>
    Task<int> ClearRenameAuthorisationsAfterSuccessfulExportAsync(int connectedSystemId, IReadOnlyCollection<Guid> metaverseObjectIds, IReadOnlyCollection<Guid> connectedSystemObjectIds);

    #endregion

    #region Retired Values Register (#242, Phase 6)

    /// <summary>
    /// The retired gate's lookup (plan "The service", gate (b)): which of <paramref name="normalisedValues"/>
    /// (already lower-cased) the retired values register holds for the attribute. Exactly one of
    /// <paramref name="metaverseAttributeId"/> and <paramref name="connectedSystemObjectTypeAttributeId"/> must be
    /// given. Raw SQL over the register's <c>LOWER("NormalisedValue")</c> unique index; returns the matching
    /// normalised values. Never excludes the requesting object: a retired value belongs to nobody, so even the
    /// object that once held it does not get it back.
    /// </summary>
    Task<HashSet<string>> GetRetiredGeneratedValuesInUseAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, IReadOnlyCollection<string> normalisedValues);

    /// <summary>
    /// Deletes the given assignments and, in the same statement, retires each one's value when its generated
    /// mapping has "Never reuse a value" on or uses a Sequence token (plan decision 4): the page-flush lifecycle
    /// reconciliation's supersession path, where another Attribute Flow has taken the attribute over or the value
    /// was cleared. A value already retired for the attribute is left as it is.
    /// </summary>
    /// <param name="assignmentIds">The assignments to delete.</param>
    /// <param name="reason">Why the values are being retired.</param>
    /// <param name="activityId">The Activity doing it, recorded on each register entry; null if none.</param>
    /// <returns>The values actually retired by this call.</returns>
    Task<IReadOnlyList<GeneratedValueRetirement>> RetireAndDeleteGeneratedValueAssignmentsAsync(IReadOnlyCollection<Guid> assignmentIds, RetiredGeneratedValueReason reason, Guid? activityId);

    /// <summary>
    /// How many values the register holds per attribute, for every attribute in the two id lists that holds any:
    /// the one grouped query behind an Attribute Flow list's "N retired" chips. Attributes with none are absent.
    /// </summary>
    Task<List<RetiredGeneratedValueCount>> GetRetiredGeneratedValueCountsAsync(IReadOnlyCollection<int> metaverseAttributeIds, IReadOnlyCollection<int> connectedSystemObjectTypeAttributeIds);

    /// <summary>
    /// One window of an attribute's retired values, newest first, optionally narrowed by
    /// <paramref name="search"/> (matched case-insensitively against the value and the holder's name). Exactly one
    /// attribute id must be given. When <paramref name="includeTotalCount"/> is false the count query is skipped and
    /// the total is null ("not counted", never zero), per the virtualised list contract.
    /// </summary>
    Task<(List<RetiredGeneratedValueHeader> Items, int? TotalCount)> GetRetiredGeneratedValueHeadersRangeAsync(
        int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId, string? search, int offset, int count, bool includeTotalCount);

    /// <summary>
    /// Every value the register holds that was retired from <paramref name="fromObjectId"/>, newest first, with
    /// the Activity that retired it where known: the retirement events on an object's change history.
    /// </summary>
    Task<List<RetiredGeneratedValueHeader>> GetRetiredGeneratedValueHeadersForObjectAsync(Guid fromObjectId);

    /// <summary>
    /// Forgets every retired value for the attribute ("Start again", plan "The service": <c>StartAgainAsync</c>;
    /// FR 33). Exactly one attribute id must be given.
    /// </summary>
    /// <returns>How many values were forgotten.</returns>
    Task<int> DeleteRetiredGeneratedValuesForAttributeAsync(int? metaverseAttributeId, int? connectedSystemObjectTypeAttributeId);

    #endregion

    #region Configuration Changes Awaiting Synchronisation (#2615)

    /// <summary>
    /// The ids of every configuration change awaiting synchronisation for the Connected System, without claiming them.
    /// The worker reads these first of all when it takes a synchronisation task, before it loads the Connected System,
    /// and hands them to the run as the only rows it may claim
    /// (<see cref="ClaimConfigurationChangeSynchronisationsAsync"/>). Also a plain read for anything that needs to know
    /// what is waiting; it changes nothing.
    /// </summary>
    Task<IReadOnlyList<long>> GetConfigurationChangeSynchronisationIdsAwaitingAsync(int connectedSystemId);

    /// <summary>
    /// Claims, for a synchronisation run, the given configuration changes that are still awaiting synchronisation for the
    /// Connected System, in one statement, and returns what it claimed. A synchronisation calls this first, before it
    /// loads any Synchronisation Rule, and processes every object of the types returned.
    /// <para>
    /// The guarantee: every row claimed was committed before the worker read the ids it hands over here, and the worker reads
    /// them before it loads anything the run uses (the Connected System with its Object Types and their Simple Mode Object
    /// Matching Rules, then the Synchronisation Rules). A row is only written after the configuration change it records
    /// has been saved, so every claimed change is already in everything the run loaded. A change saved after the ids were
    /// read is not among them; it stays awaiting the next run, however soon after it commits.
    /// </para>
    /// <para>
    /// A change claimed by an earlier run that failed or was cancelled is claimed again (the earlier claim is
    /// overwritten), provided its id is among those handed over.
    /// </para>
    /// </summary>
    /// <param name="connectedSystemId">The Connected System being synchronised.</param>
    /// <param name="eligibleIds">The ids the run may claim, as read before it loaded anything
    /// (<see cref="GetConfigurationChangeSynchronisationIdsAwaitingAsync"/>). Rows not listed are never claimed.</param>
    /// <param name="runActivityId">The synchronisation run's Activity: what the claimed rows are stamped with, and what
    /// <see cref="ApplyClaimedConfigurationChangeSynchronisationsAsync"/> later applies by.</param>
    /// <returns>One entry per claimed row; empty when nothing eligible is still awaiting synchronisation.</returns>
    Task<IReadOnlyList<ClaimedConfigurationChangeSynchronisation>> ClaimConfigurationChangeSynchronisationsAsync(int connectedSystemId, IReadOnlyCollection<long> eligibleIds, Guid runActivityId);

    /// <summary>
    /// Marks applied the changes the run claimed (<see cref="ClaimConfigurationChangeSynchronisationsAsync"/>), as the
    /// run completes. A change another run has since claimed is not the caller's to apply and is left for that run, so
    /// the count can fall short of what the caller claimed; a run that applies nothing leaves its changes awaiting
    /// synchronisation, for the next run to claim.
    /// </summary>
    /// <param name="runActivityId">The synchronisation run's Activity.</param>
    /// <returns>How many changes were marked applied.</returns>
    Task<int> ApplyClaimedConfigurationChangeSynchronisationsAsync(Guid runActivityId);

    /// <summary>
    /// The Connected System Object Types the Connected System has configuration changes awaiting synchronisation for,
    /// without claiming them: a read for the synchronisation preview, which must not change what a run would do. Never
    /// call <see cref="ClaimConfigurationChangeSynchronisationsAsync"/> for this.
    /// </summary>
    Task<IReadOnlySet<int>> GetConnectedSystemObjectTypeIdsAwaitingSynchronisationAsync(int connectedSystemId);

    #endregion
}
