// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Core;
using JIM.Models.Logic;
using JIM.Models.Staging;

namespace JIM.Models.Transactional;

/// <summary>
/// Cache class for pre-loaded export evaluation data.
/// Pass this to the optimised evaluation methods to avoid O(N×M) database queries.
///
/// The cache has two tiers:
/// - Stable (rules + target system IDs): built once at sync start, reused across all pages
/// - Per-page (CsoLookup + CsoAttributeValues): rebuilt each page for only the MVOs being evaluated
/// </summary>
public class ExportEvaluationCache
{
    /// <summary>
    /// Pre-loaded export rules, keyed by MVO type ID. Stable across pages.
    /// </summary>
    public Dictionary<int, List<SyncRule>> ExportRulesByMvoTypeId { get; }

    /// <summary>
    /// Target Connected System IDs (excluding source system). Stable across pages.
    /// Used to scope per-page CSO queries to only the relevant target systems.
    /// </summary>
    public IReadOnlyList<int> TargetSystemIds { get; }

    /// <summary>
    /// The Connected System Object Types the export rules' connection criteria name (#2021). Stable across pages; empty
    /// when no rule has one, in which case no connections are read.
    /// </summary>
    public IReadOnlySet<int> ConnectionCriteriaObjectTypeIds { get; init; } = new HashSet<int>();

    /// <summary>
    /// The Connected System Object Types the cached enabled export rules write to (#3170). A join to an object of one of
    /// these types puts its Metaverse Object through export evaluation although no attribute changed, so the rule can
    /// record that it covers the account and make the full send. Stable across pages.
    /// </summary>
    public IReadOnlySet<int> ExportTargetObjectTypeIds { get; init; } = new HashSet<int>();

    /// <summary>
    /// The attribute each target Connected System disables an account through (#3356), for those an export rule that
    /// re-enables returning people targets. An Attribute Flow writing it decides the enabled state instead of the rule.
    /// A system whose Connector cannot say is absent. Stable across pages.
    /// </summary>
    public IReadOnlyDictionary<int, string> DisableAttributeNames { get; init; } = new Dictionary<int, string>();

    /// <summary>
    /// Per-page: which of <see cref="ConnectionCriteriaObjectTypeIds"/> each of the page's Metaverse Objects is joined to,
    /// read in one statement. Null when no rule needs it. Rebuilt each page via RefreshForPageAsync.
    /// </summary>
    public MetaverseObjectConnections? Connections { get; set; }

    /// <summary>
    /// Per-page CSO lookup, keyed by (MvoId, ConnectedSystemId).
    /// Rebuilt each page via RefreshForPageAsync for only the MVOs being evaluated.
    /// </summary>
    public Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject> CsoLookup { get; set; }

    /// <summary>
    /// Per-page target CSO attribute values for no-net-change detection during export evaluation.
    /// Uses ILookup to support multi-valued attributes where a single (CsoId, AttributeId) can have multiple values.
    /// Rebuilt each page via RefreshForPageAsync.
    /// </summary>
    public ILookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue> CsoAttributeValues { get; set; }

    /// <summary>
    /// Per-page: the multi-valued reference attributes <see cref="CsoAttributeValues"/> holds only in part (#2832), each
    /// with the Metaverse Objects whose membership its values were loaded to answer. A member change naming any other
    /// object, or a change needing the whole set, cannot be answered from them, and export evaluation fails rather than
    /// judge one. Empty when every value was loaded. Rebuilt each page.
    /// </summary>
    public Dictionary<(Guid CsoId, int AttributeId), IReadOnlySet<Guid>> PartiallyLoadedCsoAttributeValues { get; set; } = [];

    /// <summary>
    /// Per-page: which of the page's target Connected System Objects have a Pending Export persisted by an earlier
    /// run or page. No-net-change detection reads it to decide whether an object whose evaluation needs nothing
    /// might still carry a queued change that evaluation has just made stale, so only those objects cost a database
    /// lookup. Null means it has not been loaded for this page, in which case the lookup is always made (correct,
    /// only slower). Rebuilt each page via RefreshForPageAsync.
    /// </summary>
    public HashSet<Guid>? CsoIdsWithPersistedPendingExports { get; set; }

    /// <summary>
    /// Per-page: the export rules recorded as covering each of the page's target Connected System Objects besides the one
    /// managing it (#2826). Export evaluation compares it with the rules covering each account now, so a rule starting to
    /// cover one sends every attribute it writes. Null means it has not been loaded, in which case no coverage is compared
    /// or recorded. Rebuilt each page via RefreshForPageAsync.
    /// </summary>
    public Dictionary<Guid, HashSet<int>>? Coverage { get; set; }

    /// <summary>
    /// Page-scoped export-matching candidates: populated by a per-page batch prefetch (one query per
    /// Object Matching Rule per page) so export evaluation can look up an unjoined Connected System
    /// Object without a per-object database round trip. Null means no prefetch has been performed for
    /// the current page, so every export-matching lookup must look its Metaverse Object's candidates up itself.
    /// The caller clears this (sets it back to null, or replaces it with a fresh instance) once the
    /// page's evaluation finishes; it must never be reused across pages.
    /// </summary>
    public ExportMatchCandidates? ExportMatchCandidates { get; set; }

    /// <summary>
    /// Run-scoped indexes of what expression-sourced Object Matching Rules compute for each unjoined object of a target
    /// type (#2052), keyed by (Object Matching Rule, Connected System Object Type). Each is built on the first
    /// provisioning decision that needs it and kept for the run, since building one evaluates the expression over
    /// every unjoined object of the type; claims remove their objects as the run goes.
    /// </summary>
    public Dictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExpressionMatchValueIndex> ExpressionMatchIndexes { get; } = [];

    /// <summary>
    /// As <see cref="ExpressionMatchIndexes"/>, for the objects joined to a Metaverse Object of another type than the one
    /// being provisioned (#3391), so each is keyed by that type too. Built on the first lookup that finds no unjoined object.
    /// </summary>
    public Dictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId, int MetaverseObjectTypeId), ExpressionMatchValueIndex> JoinedExpressionMatchIndexes { get; } = [];

    /// <summary>
    /// Takes an object a Metaverse Object of the given type has just joined out of what later export matching may join, and
    /// records it as joined, so an object of another type that matches it is reported rather than provisioned a second
    /// account (#3391).
    /// </summary>
    public void MarkExportMatchJoined(Guid connectedSystemObjectId, int metaverseObjectTypeId)
    {
        ExportMatchCandidates?.MarkJoined(connectedSystemObjectId, metaverseObjectTypeId);
        foreach (var (key, index) in ExpressionMatchIndexes)
        {
            foreach (var joinedIndex in JoinedExpressionMatchIndexes
                         .Where(entry => entry.Key.ObjectMatchingRuleId == key.ObjectMatchingRuleId &&
                                         entry.Key.ConnectedSystemObjectTypeId == key.ConnectedSystemObjectTypeId &&
                                         entry.Key.MetaverseObjectTypeId != metaverseObjectTypeId)
                         .Select(entry => entry.Value))
            {
                foreach (var value in index.GetValues(connectedSystemObjectId))
                    joinedIndex.Add(value, connectedSystemObjectId);
            }

            index.Remove(connectedSystemObjectId);
        }
    }

    /// <summary>Takes an object another Metaverse Object joined first out of what later export matching may join.</summary>
    public void RemoveExportMatch(Guid connectedSystemObjectId)
    {
        ExportMatchCandidates?.Remove(connectedSystemObjectId);
        foreach (var index in ExpressionMatchIndexes.Values)
            index.Remove(connectedSystemObjectId);
    }

    /// <summary>
    /// Run-scoped: for each attribute-sourced Object Matching Rule and target type, the unjoined objects holding the
    /// rule's attribute only under another data type (#2323), keyed by (Object Matching Rule, Connected System Object
    /// Type). Each is looked up on the first lookup that finds nothing and kept for the run, so the usual run, whose
    /// lookups find their accounts or whose target holds no such value, reads the target once per rule at most.
    /// </summary>
    public Dictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExportMatchHeldObjects> ExportMatchHeldObjects { get; } = [];

    /// <summary>
    /// The newest Created or Last Updated stamp among the export Synchronisation Rules as this run read them, enabled
    /// or not; null when there were none. The run evaluates against the rules as they stood then, so the scope review
    /// drain hands this to its clear, which keeps the flags when an export rule has been created or updated since
    /// (#1925): that change flagged the objects for review against the configuration as it now stands.
    /// </summary>
    public DateTime? ExportRulesReadWatermark { get; init; }

    /// <summary>
    /// For each target Connected System whose Connector declares an export settling window
    /// (<see cref="Interfaces.IConnectorExportSettling"/>, #3210), the instant settling is judged from for the whole run:
    /// when the cache was built, less the window. A change exported to that system after it, and still awaiting
    /// confirmation, is held: an evaluation, or a Drift Correction, that restates it is not staged, so the value is not
    /// sent a second time while the system catches up. Empty when no target's Connector declares a window, which is
    /// every Connected System that is not eventually consistent. Stable across pages.
    /// </summary>
    public IReadOnlyDictionary<int, DateTime> ExportSettlingCutoffs { get; init; } = new Dictionary<int, DateTime>();

    /// <summary>
    /// The instant settling is judged from for a Connected System (see <see cref="ExportSettlingCutoffs"/>), or null
    /// when its Connector declares no window, so nothing exported to it is held.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the changes are exported to.</param>
    public DateTime? GetExportSettlingCutoff(int connectedSystemId) =>
        ExportSettlingCutoffs.TryGetValue(connectedSystemId, out var cutoff) ? cutoff : null;

    /// <summary>
    /// Creates a new export evaluation cache.
    /// </summary>
    /// <param name="exportRulesByMvoTypeId">Export rules grouped by MVO type ID.</param>
    /// <param name="csoLookup">CSO lookup dictionary (empty for deferred per-page loading).</param>
    /// <param name="csoAttributeValues">CSO attribute values lookup (empty for deferred per-page loading).</param>
    /// <param name="targetSystemIds">Target Connected System IDs for per-page CSO queries.</param>
    public ExportEvaluationCache(
        Dictionary<int, List<SyncRule>> exportRulesByMvoTypeId,
        Dictionary<(Guid MvoId, int ConnectedSystemId), ConnectedSystemObject> csoLookup,
        ILookup<(Guid CsoId, int AttributeId), ConnectedSystemObjectAttributeValue> csoAttributeValues,
        IReadOnlyList<int> targetSystemIds)
    {
        ExportRulesByMvoTypeId = exportRulesByMvoTypeId;
        CsoLookup = csoLookup;
        CsoAttributeValues = csoAttributeValues;
        TargetSystemIds = targetSystemIds;
    }
}
