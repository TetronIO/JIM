// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Transactional;

/// <summary>
/// A page-scoped cache of export-matching candidates: the unjoined Connected System Object ids a batch
/// prefetch query found for each (Object Matching Rule, value) pair on the current page, plus which
/// (Metaverse Object, export Synchronisation Rule) pairs the prefetch covered.
/// <para>
/// Populated by a per-page batch prefetch (one query per Object Matching Rule per page) and cleared by
/// the caller once the page's export evaluation finishes; see <see cref="ExportEvaluationCache.ExportMatchCandidates"/>.
/// </para>
/// <para>
/// Value keys (the <c>object value</c> parameters below) use default <see cref="object.Equals(object?)"/>
/// and <see cref="object.GetHashCode"/> semantics: boxed <see cref="string"/> values compare ordinally,
/// and boxed <see cref="int"/>, <see cref="long"/>, <see cref="decimal"/> and <see cref="Guid"/> values
/// compare by their own value-type equality (for example, a boxed <c>5.0m</c> and a boxed <c>5.00m</c>
/// compare equal, matching PostgreSQL's scale-insensitive numeric equality). Callers must key with the
/// same type <c>ExportMatchingValue</c> resolved, never with a differently-typed equivalent value.
/// </para>
/// </summary>
public sealed class ExportMatchCandidates
{
    private readonly HashSet<(Guid MetaverseObjectId, int SyncRuleId)> _coveredPairs = [];
    private readonly Dictionary<(int ObjectMatchingRuleId, object Value), List<Guid>> _candidates = [];
    private readonly Dictionary<(int ObjectMatchingRuleId, object Value), List<(Guid ConnectedSystemObjectId, int MetaverseObjectTypeId)>> _joined = [];

    /// <summary>
    /// Marks that the page's batch prefetch covered the given (Metaverse Object, export Synchronisation
    /// Rule) pair, whether or not it found any candidates. Call <see cref="GetCandidates"/> for the
    /// pair's Object Matching Rule to read what (if anything) was found.
    /// </summary>
    public void MarkCovered(Guid metaverseObjectId, int syncRuleId)
        => _coveredPairs.Add((metaverseObjectId, syncRuleId));

    /// <summary>
    /// Whether the page's batch prefetch covered the given (Metaverse Object, export Synchronisation
    /// Rule) pair. <c>false</c> means "not prefetched; the caller must fall back to the per-object
    /// query", never "no match": an uncovered pair carries no information about whether a match exists.
    /// </summary>
    public bool IsCovered(Guid metaverseObjectId, int syncRuleId)
        => _coveredPairs.Contains((metaverseObjectId, syncRuleId));

    /// <summary>
    /// Records that the given Connected System Object is a candidate match for the given Object
    /// Matching Rule and value. Callers must supply candidates for a given (rule, value) pair already
    /// ordered by Connected System Object Id ascending; this method appends in call order.
    /// Duplicate calls for the same (rule, value, Connected System Object Id) are ignored.
    /// </summary>
    public void AddCandidate(int objectMatchingRuleId, object value, Guid connectedSystemObjectId)
    {
        var key = (objectMatchingRuleId, value);
        if (!_candidates.TryGetValue(key, out var candidateIds))
        {
            candidateIds = [];
            _candidates[key] = candidateIds;
        }

        if (!candidateIds.Contains(connectedSystemObjectId))
            candidateIds.Add(connectedSystemObjectId);
    }

    /// <summary>
    /// The remaining candidate Connected System Object ids for the given Object Matching Rule and
    /// value, in the order they were added (Connected System Object Id ascending). Empty when none
    /// were found, or when the (rule, value) pair was never populated.
    /// </summary>
    public IReadOnlyList<Guid> GetCandidates(int objectMatchingRuleId, object value)
        => _candidates.TryGetValue((objectMatchingRuleId, value), out var candidateIds) ? candidateIds : [];

    /// <summary>
    /// Records an object holding the value that is joined already, and the type of the Metaverse Object it is joined to
    /// (#3391): what a lookup finding no candidate consults before provisioning.
    /// </summary>
    public void AddJoined(int objectMatchingRuleId, object value, Guid connectedSystemObjectId, int metaverseObjectTypeId)
    {
        var key = (objectMatchingRuleId, value);
        if (!_joined.TryGetValue(key, out var joined))
        {
            joined = [];
            _joined[key] = joined;
        }

        if (!joined.Contains((connectedSystemObjectId, metaverseObjectTypeId)))
            joined.Add((connectedSystemObjectId, metaverseObjectTypeId));
    }

    /// <summary>The objects holding the value that are joined to a Metaverse Object of any type but the one given.</summary>
    public IEnumerable<Guid> GetJoinedToOtherTypes(int objectMatchingRuleId, object value, int metaverseObjectTypeId)
        => _joined.TryGetValue((objectMatchingRuleId, value), out var joined)
            ? joined.Where(held => held.MetaverseObjectTypeId != metaverseObjectTypeId).Select(held => held.ConnectedSystemObjectId)
            : [];

    /// <summary>
    /// <see cref="Remove"/>, for an object a Metaverse Object on this page has just joined: it is no longer a candidate,
    /// but is recorded as joined under each value it was a candidate for (#3391).
    /// </summary>
    public void MarkJoined(Guid connectedSystemObjectId, int metaverseObjectTypeId)
    {
        foreach (var (ruleId, value) in _candidates.Where(entry => entry.Value.Contains(connectedSystemObjectId)).Select(entry => entry.Key))
            AddJoined(ruleId, value, connectedSystemObjectId, metaverseObjectTypeId);
        Remove(connectedSystemObjectId);
    }

    /// <summary>
    /// Removes the given Connected System Object from every candidate list it appears in, across every
    /// Object Matching Rule and value. Call this once a candidate has been claimed by, or lost to,
    /// another Metaverse Object on the same page, so it is never offered to a later lookup as though
    /// still unclaimed.
    /// </summary>
    public void Remove(Guid connectedSystemObjectId)
    {
        foreach (var candidateIds in _candidates.Values)
            candidateIds.Remove(connectedSystemObjectId);
    }
}
