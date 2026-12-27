// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Expressions;
using JIM.Models.Localisation;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using Serilog;
namespace JIM.Application.Servers;

/// <summary>
/// Pure matching engine for object matching during import (CSO→MVO join) and export (MVO→CSO lookup).
/// Callers are responsible for resolving which matching rules apply (based on mode).
/// This server evaluates the provided rules and returns matches.
/// </summary>
public class ObjectMatchingServer
{
    #region accessors
    private JimApplication Application { get; }

    /// <summary>What each rule compares for an object; shared by every matching path (#2052).</summary>
    private readonly MatchValueResolver _matchValueResolver = new(new DynamicExpressoEvaluator());
    #endregion

    #region constructors
    internal ObjectMatchingServer(JimApplication application)
    {
        Application = application;
    }
    #endregion


    #region public methods

    /// <summary>
    /// Types <paramref name="inputs"/> from <paramref name="objectType"/>'s schema and resolves <paramref name="rule"/>'s
    /// match values from them, with no lookup: the part of a test that needs no database, shared by
    /// <see cref="TestAsync"/> and the saved test case runner (#2055 Phase 4).
    /// </summary>
    /// <param name="attributeValues">The typed inputs, as the values a Connected System Object would hold.</param>
    internal static ObjectMatchingTestResult TestMatchValues(
        MatchValueResolver matchValueResolver,
        ObjectMatchingRule rule,
        ConnectedSystemObjectType objectType,
        IReadOnlyList<AttributeSample> inputs,
        out List<ConnectedSystemObjectAttributeValue> attributeValues)
    {
        var errors = new List<string>();
        attributeValues = [];
        foreach (var input in inputs.Where(input => input.Values.Count > 0))
        {
            var attribute = objectType.Attributes.FirstOrDefault(a => string.Equals(a.Name, input.AttributeName, StringComparison.OrdinalIgnoreCase));
            if (attribute == null)
            {
                errors.Add($"cs[\"{input.AttributeName}\"] has a value, but '{objectType.Name}' has no attribute of that name, so the rule would never see one.");
                continue;
            }

            attributeValues.AddRange(TestSampleValues.Typed($"cs[\"{attribute.Name}\"]", input.Values, attribute.Type, attribute.AttributePlurality, errors)
                .Select(typed => TestSampleValues.ToConnectedSystemValue(attribute, typed)));
        }

        return errors.Count > 0
            ? new ObjectMatchingTestResult { InputErrors = errors }
            : new ObjectMatchingTestResult { Resolution = matchValueResolver.Resolve(rule, attributeValues, objectType) };
    }

    /// <summary>
    /// The attributes <paramref name="rule"/> reads from an object of <paramref name="objectType"/>, each once: its
    /// source attribute, or each attribute of the type its Expression reads. The inputs an Object Matching test takes
    /// (#2055).
    /// </summary>
    public IReadOnlyList<AttributeSampleDescriptor> DescribeTestInputs(ObjectMatchingRule rule, ConnectedSystemObjectType objectType)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(objectType);
        return ReadAttributes(rule, objectType)
            .Select(attribute => new AttributeSampleDescriptor(attribute.Name, attribute.Type, attribute.AttributePlurality))
            .ToList();
    }

    /// <summary>
    /// The values <paramref name="connectedSystemObject"/> holds for each attribute <paramref name="rule"/> reads,
    /// every value of a multi-valued attribute included, so a real object can be tested and then edited (#2055).
    /// </summary>
    public IReadOnlyList<AttributeSample> TestInputsFromConnectedSystemObject(
        ConnectedSystemObject connectedSystemObject,
        ObjectMatchingRule rule,
        ConnectedSystemObjectType objectType)
    {
        ArgumentNullException.ThrowIfNull(connectedSystemObject);
        return ReadAttributes(rule, objectType)
            .Select(attribute => new AttributeSample(attribute.Name, connectedSystemObject.AttributeValues
                .Where(value => value.AttributeId == attribute.Id)
                .Select(value => TestSampleValues.FromConnectedSystemValue(value, attribute.Type))
                .Where(value => value != null)
                .Select(value => value!)
                .ToList()))
            .ToList();
    }

    /// <summary>
    /// The Object Matching tester (#2055): what <paramref name="rule"/> would compare for an object of
    /// <paramref name="objectType"/> holding the sample <paramref name="inputs"/>, worked out by the resolver
    /// synchronisation uses, and, with <paramref name="lookUp"/>, what those values find in the Metaverse, by the
    /// lookup an import join runs through a repository that cannot write.
    /// </summary>
    /// <param name="rule">The rule as composed, saved or not, with its Target Metaverse Attribute and source set. For a
    /// lookup it carries the Metaverse Object Type it matches against (in Synchronisation Rule mode, the rule's).</param>
    /// <param name="objectType">The Object Type the rule reads, with its attributes and Connected System.</param>
    /// <param name="inputs">The samples, by attribute name; an attribute not given holds no value.</param>
    /// <param name="lookUp">Whether to look the values up in the Metaverse.</param>
    /// <param name="testedObject">The real object the samples were loaded from, if any, so a lookup that finds the
    /// Metaverse Object it is already joined to says so.</param>
    public async Task<ObjectMatchingTestResult> TestAsync(
        ObjectMatchingRule rule,
        ConnectedSystemObjectType objectType,
        IReadOnlyList<AttributeSample> inputs,
        bool lookUp,
        ConnectedSystemObject? testedObject = null)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(objectType);
        ArgumentNullException.ThrowIfNull(inputs);

        var matchValues = TestMatchValues(_matchValueResolver, rule, objectType, inputs, out var attributeValues);
        if (!lookUp || matchValues.Resolution is not { Kind: MatchValueResolutionKind.Values } resolution)
            return matchValues;

        if (rule.MetaverseObjectType == null)
            throw new ArgumentException("A lookup needs the rule's Metaverse Object Type.", nameof(rule));

        var connectedSystemObject = new ConnectedSystemObject
        {
            Id = testedObject?.Id ?? Guid.Empty,
            TypeId = objectType.Id,
            Type = objectType,
            ConnectedSystemId = objectType.ConnectedSystemId
        };
        connectedSystemObject.AttributeValues.AddRange(attributeValues);

        return new ObjectMatchingTestResult
        {
            Resolution = resolution,
            Lookup = await LookUpAsync(connectedSystemObject, rule, objectType, testedObject)
        };
    }

    /// <summary>
    /// What an import join would find for <paramref name="connectedSystemObject"/> with <paramref name="rule"/> alone,
    /// including the join's own refusal of a Metaverse Object already joined from this Connected System. Read only.
    /// </summary>
    private async Task<ObjectMatchingLookup> LookUpAsync(ConnectedSystemObject connectedSystemObject, ObjectMatchingRule rule,
        ConnectedSystemObjectType objectType, ConnectedSystemObject? testedObject)
    {
        var connectedSystemId = objectType.ConnectedSystemId;
        var repository = new ReadOnlySyncRepositoryGuard(Application.SyncRepo);
        ImportMatch? match;
        try
        {
            match = await FindMatchingMetaverseObjectAsync(repository, connectedSystemObject, [rule]);
        }
        catch (MultipleMatchesException ambiguity)
        {
            return new ObjectMatchingLookup
            {
                Outcome = ObjectMatchingLookupOutcome.Ambiguous,
                Candidates = ambiguity.Candidates,
                DescriptionDetail = DescribeAmbiguityMessage(ambiguity, previewing: true)
            };
        }

        if (match == null)
        {
            return new ObjectMatchingLookup
            {
                Outcome = ObjectMatchingLookupOutcome.NoMatch,
                DescriptionDetail = ServerMessage.Create(nameof(ServerMessages.LookupNoMatch))
            };
        }

        var identity = match.MetaverseObject;
        var name = identity.Name ?? identity.Id.ToString();
        var replacesPendingProvisioning = false;
        var outcome = ObjectMatchingLookupOutcome.WouldJoin;
        if (testedObject?.MetaverseObjectId == identity.Id)
            outcome = ObjectMatchingLookupOutcome.AlreadyJoined;
        else
        {
            // The join's one-to-one check, decided as the synchronisation decides it (#3325): refused where another object
            // from this system is joined, unless the join takes the place of one still waiting to be provisioned (#3318).
            var existingJoin = await DecideExistingJoinAsync(repository, connectedSystemId, identity.Id, connectedSystemObject.TypeId);
            replacesPendingProvisioning = existingJoin.ReplacedPendingProvisioning != null;
            if (existingJoin.Refused)
                outcome = ObjectMatchingLookupOutcome.JoinedToAnother;
        }

        // Another unjoined object the rule also finds this Metaverse Object for: the synchronisation joins neither (#3327).
        if (outcome == ObjectMatchingLookupOutcome.WouldJoin &&
            await FindTestedSharedMatchAsync(repository, connectedSystemObject, match, rule, objectType) is { } shared)
        {
            return new ObjectMatchingLookup
            {
                Outcome = ObjectMatchingLookupOutcome.Ambiguous,
                Candidates = shared.Candidates,
                DescriptionDetail = DescribeSharedImportMatchMessage(shared, shared.Candidates[0].ConnectedSystemNameSnapshot ?? string.Empty, previewing: true)
            };
        }

        return new ObjectMatchingLookup
        {
            Outcome = outcome,
            MetaverseObjectId = identity.Id,
            MetaverseObjectName = identity.Name,
            MetaverseObjectTypeName = identity.Type?.Name,
            DescriptionDetail = outcome switch
            {
                ObjectMatchingLookupOutcome.AlreadyJoined =>
                    ServerMessage.Create(nameof(ServerMessages.LookupAlreadyJoined), name, match.MatchedValue),
                ObjectMatchingLookupOutcome.JoinedToAnother =>
                    ServerMessage.Create(nameof(ServerMessages.LookupJoinedToAnother), name, match.MatchedValue),
                _ when replacesPendingProvisioning =>
                    ServerMessage.Create(nameof(ServerMessages.LookupWouldJoinReplacingPendingProvisioning), name, match.MatchedValue),
                _ => ServerMessage.Create(nameof(ServerMessages.LookupWouldJoin), name, match.MatchedValue)
            }
        };
    }

    /// <summary>
    /// <see cref="FindSharedImportMatchAsync"/> for the tester: the rule tried alone, as the tester tries it, with the
    /// scope the synchronisation would give the other objects: the rule's own Synchronisation Rule's, or in Connected
    /// System mode every import rule's for the type.
    /// </summary>
    private async Task<SharedImportMatch?> FindTestedSharedMatchAsync(ISyncRepository repository, ConnectedSystemObject testedObject,
        ImportMatch match, ObjectMatchingRule rule, ConnectedSystemObjectType objectType)
    {
        var connectedSystem = objectType.ConnectedSystem ?? new ConnectedSystem { Id = objectType.ConnectedSystemId, Name = string.Empty };
        var importSyncRules = ((await repository.GetSyncRulesAsync(objectType.ConnectedSystemId, includeDisabled: false)) ?? [])
            .Where(syncRule => syncRule.Direction == SyncRuleDirection.Import && syncRule.ConnectedSystemObjectTypeId == objectType.Id)
            .ToList();
        var matchingSyncRule = rule.SyncRuleId is { } syncRuleId ? importSyncRules.FirstOrDefault(syncRule => syncRule.Id == syncRuleId) : null;
        var shared = await FindSharedImportMatchAsync(repository, testedObject, match, connectedSystem, objectType, importSyncRules, matchingSyncRule);

        // The Object Type the tester is handed may not carry its Connected System; its name is read only when it is needed.
        if (shared != null && string.IsNullOrEmpty(connectedSystem.Name))
        {
            var name = (await Application.Repository.ConnectedSystems.GetConnectedSystemCoreAsync(objectType.ConnectedSystemId))?.Name;
            foreach (var candidate in shared.Candidates)
                candidate.ConnectedSystemNameSnapshot = name;
        }

        return shared;
    }

    /// <summary>
    /// The import join's one-to-one check (#3325): whether a join of an object of <paramref name="joiningObjectTypeId"/> in
    /// <paramref name="connectedSystemId"/> to <paramref name="metaverseObjectId"/> is refused because the Metaverse Object
    /// already has an object from that system, and, where it is not refused only because that object is still waiting to be
    /// provisioned, the object the join takes the place of (#3318). Shared by the synchronisation, the Sync Preview, the
    /// configuration-change preview and the Object Matching tester, so none can predict a join another refuses. Read only.
    /// </summary>
    /// <param name="repository">The repository to read through.</param>
    /// <param name="connectedSystemId">The Connected System of the object being joined.</param>
    /// <param name="metaverseObjectId">The Metaverse Object the Object Matching Rules found.</param>
    /// <param name="joiningObjectTypeId">The Object Type of the object being joined.</param>
    /// <param name="existingJoinCount">How many objects from the system are joined to the Metaverse Object, where the caller
    /// already knows: the synchronisation's page batch, less the obsolete objects the page has already torn down. Read when
    /// null, as the previews and the tester ask, leaving out obsolete objects: the synchronisation they predict tears an
    /// obsolete object down before it joins the objects of its page, so an account deleted and created again in the system
    /// joins its person again.</param>
    public static async Task<ExistingJoinDecision> DecideExistingJoinAsync(ISyncRepository repository, int connectedSystemId,
        Guid metaverseObjectId, int joiningObjectTypeId, int? existingJoinCount = null)
    {
        var count = existingJoinCount ?? await repository.GetConnectedSystemObjectCountByMvoAsync(connectedSystemId, metaverseObjectId);
        if (existingJoinCount == null && count > 0)
        {
            var joined = await repository.GetConnectedSystemObjectsForMvoDeletionAsync([metaverseObjectId]);
            if (joined.TryGetValue(metaverseObjectId, out var objects))
                count = objects.Count(cso => cso.ConnectedSystemId == connectedSystemId && cso.Status != ConnectedSystemObjectStatus.Obsolete);
        }
        if (count <= 0)
            return ExistingJoinDecision.None;

        var replaced = await FindReplaceablePendingProvisioningAsync(repository, connectedSystemId, metaverseObjectId, joiningObjectTypeId);
        return replaced == null ? ExistingJoinDecision.RefusedByExistingJoin : new ExistingJoinDecision(false, replaced);
    }

    /// <summary>
    /// What the preview reports for a join <see cref="DecideExistingJoinAsync"/> refuses: the Object Matching tester's
    /// words, so the two say the same of one object.
    /// </summary>
    public static JimMessage DescribeExistingJoinMessage(MetaverseObject metaverseObject, string? matchedValue) =>
        ServerMessage.Create(nameof(ServerMessages.LookupJoinedToAnother), metaverseObject.Name ?? metaverseObject.Id.ToString(), matchedValue ?? string.Empty);

    /// <summary>
    /// The object waiting to be provisioned that an import join to <paramref name="metaverseObjectId"/> would take the place
    /// of (#3318): the Metaverse Object's object in <paramref name="connectedSystemId"/>, when it is of the joining object's
    /// type and its Create was never accepted (<see cref="ISyncEngine.CanJoinReplacePendingProvisioning"/>). Null when the
    /// Metaverse Object has no object there, or has one that blocks the join. Shared by the synchronisation, the Sync Preview
    /// and the Object Matching tester, so the three cannot disagree. Read only.
    /// </summary>
    /// <param name="repository">The repository to read through.</param>
    /// <param name="connectedSystemId">The Connected System of the object being joined.</param>
    /// <param name="metaverseObjectId">The Metaverse Object the Object Matching Rules found.</param>
    /// <param name="joiningObjectTypeId">The Object Type of the object being joined.</param>
    public static async Task<ConnectedSystemObject?> FindReplaceablePendingProvisioningAsync(ISyncRepository repository,
        int connectedSystemId, Guid metaverseObjectId, int joiningObjectTypeId)
    {
        var joined = await repository.GetConnectedSystemObjectsByMvoIdsAndTargetSystemsAsync([metaverseObjectId], [connectedSystemId]);
        if (!joined.TryGetValue((metaverseObjectId, connectedSystemId), out var waiting) ||
            waiting.Status != ConnectedSystemObjectStatus.PendingProvisioning ||
            waiting.TypeId != joiningObjectTypeId)
            return null;

        var create = await repository.GetPendingExportLightweightByConnectedSystemObjectIdAsync(waiting.Id);
        return SyncEngine.JoinCanReplacePendingProvisioning(waiting, create, joiningObjectTypeId) ? waiting : null;
    }

    /// <summary>The attributes of <paramref name="objectType"/> <paramref name="rule"/> reads, each once.</summary>
    private static List<ConnectedSystemObjectTypeAttribute> ReadAttributes(ObjectMatchingRule rule, ConnectedSystemObjectType objectType)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(objectType);

        var source = rule.Sources.Count == 1 ? rule.Sources[0] : null;
        if (source == null)
            return [];

        if (string.IsNullOrWhiteSpace(source.Expression))
        {
            var attribute = source.ConnectedSystemAttribute
                ?? objectType.Attributes.FirstOrDefault(a => a.Id == source.ConnectedSystemAttributeId);
            return attribute == null ? [] : [objectType.Attributes.FirstOrDefault(a => a.Id == attribute.Id) ?? attribute];
        }

        return ExpressionInputResolver.Resolve(source.Expression)
            .Where(input => input.Source == ExpressionInputSource.ConnectedSystem)
            .Select(input => objectType.Attributes.FirstOrDefault(a => string.Equals(a.Name, input.AttributeName, StringComparison.OrdinalIgnoreCase)))
            .Where(attribute => attribute != null)
            .Select(attribute => attribute!)
            .DistinctBy(attribute => attribute.Id)
            .ToList();
    }

    /// <summary>
    /// Attempts to find a Metaverse Object that matches a Connected System Object using the provided matching rules.
    /// This is used during import to join CSOs to existing MVOs.
    /// The caller is responsible for resolving which rules apply based on the matching mode.
    /// </summary>
    /// <param name="connectedSystemObject">The CSO to find a matching MVO for.</param>
    /// <param name="matchingRules">The matching rules to evaluate. Each rule must carry its own
    /// <see cref="ObjectMatchingRule.MetaverseObjectType"/> (simple mode) or the caller must set it
    /// from the Synchronisation Rule before passing (advanced mode).</param>
    /// <returns>The match, or null if no rule found one.</returns>
    /// <param name="prefetched">The page's batch (<see cref="PrefetchJoinMatchesForPageAsync"/>), consulted before the
    /// database; what it did not cover is looked up as before. Null to look everything up.</param>
    /// <exception cref="MultipleMatchesException">A rule's values find more than one Metaverse Object.</exception>
    /// <exception cref="ObjectMatchingRuleFailedException">A rule could not be worked out for this object.</exception>
    public Task<ImportMatch?> FindMatchingMetaverseObjectAsync(
        ConnectedSystemObject connectedSystemObject,
        List<ObjectMatchingRule> matchingRules,
        JoinMatchCandidates? prefetched = null)
        => FindMatchingMetaverseObjectAsync(Application.SyncRepo, connectedSystemObject, matchingRules, prefetched);

    /// <summary>
    /// The most Metaverse Objects an import join's lookup asks for: one more than an ambiguous match lists, so it can tell
    /// when there are more to count.
    /// </summary>
    private const int JoinLookupTake = ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded + 1;

    /// <summary>
    /// Looks up, for a page of unjoined Connected System Objects at once, everything their import joins will ask the
    /// database (#2020): the Metaverse Objects their Object Matching Rules' values find, each Metaverse Object a join will
    /// settle on, and how many objects of the Connected System are joined to it already. One query per distinct lookup
    /// key per round, one load and one count, instead of up to three round trips per object: at Scale500k25kGroups the
    /// per-object lookup alone cost about 90 s of a first Full Synchronisation, of which the database spent 4.0 s.
    /// <para>
    /// Each object's rules are walked exactly as <see cref="FindMatchingMetaverseObjectAsync(ConnectedSystemObject, List{ObjectMatchingRule}, JoinMatchCandidates?)"/>
    /// walks them, in <see cref="ObjectMatchingRule.Order"/>: a rule with no Metaverse Object Type or no value passes to
    /// the next, one that cannot be worked out or finds more than one Metaverse Object stops, one that finds none passes
    /// to the next, and one that finds exactly one settles. Each round looks up the rule every unsettled object has
    /// reached, so the rounds number at most the rules of the longest list, whatever the page holds, and no rule an
    /// object would not reach is resolved.
    /// </para>
    /// <para>
    /// The batch reads the database as the page's per-object lookups would: nothing on the synchronisation path writes
    /// Metaverse Objects, their values or the join columns until the page flush. What the page changes in memory
    /// (pending disconnections, joins queued earlier in the page) the caller applies on top, as before. Deliberately
    /// uncaught: a failed batch fails the page rather than leaving every object to a slower path silently.
    /// </para>
    /// </summary>
    /// <param name="joins">Each unjoined object with the Object Matching Rules one of its joins will try, each rule
    /// carrying the Metaverse Object Type it searches. An object may appear once per list it will try (one per import
    /// Synchronisation Rule in Synchronisation Rule mode). Covering more than the joins try is harmless.</param>
    /// <param name="connectedSystemId">The Connected System being synchronised, whose joins are counted.</param>
    public async Task<JoinMatchCandidates> PrefetchJoinMatchesForPageAsync(
        IReadOnlyList<(ConnectedSystemObject ConnectedSystemObject, IReadOnlyList<ObjectMatchingRule> MatchingRules)> joins,
        int connectedSystemId)
    {
        var repository = Application.SyncRepo;
        var candidates = new JoinMatchCandidates();
        using var span = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("Join.Prefetch");
        span.SetTag("joinCount", joins.Count);

        var rules = joins.Select(join => join.MatchingRules.OrderBy(rule => rule.Order).ToList()).ToList();
        var positions = new int[joins.Count];
        var pending = Enumerable.Range(0, joins.Count).Where(i => rules[i].Count > 0).ToList();
        var settled = new HashSet<Guid>();
        var settledJoins = new List<(int Join, ObjectMatchingRule Rule, Guid MetaverseObjectId)>();
        var rounds = 0;
        var lookupQueries = 0;
        var valuesSought = 0;

        while (pending.Count > 0)
        {
            // Resolve the rule each unsettled object has reached, passing over those an object's per-object walk passes over.
            // An object whose walk ends without a lookup (no rule left, or one that cannot be worked out) drops out, as does
            // one the batch leaves to its own join (see ResolveNextLookupForBatch).
            var awaiting = new List<(int Join, JoinMatchLookupKey Key, IReadOnlyList<object> Values)>();
            foreach (var i in pending)
            {
                var lookup = ResolveNextLookupForBatch(joins[i].ConnectedSystemObject, rules[i], ref positions[i]);
                if (lookup is { } reached)
                    awaiting.Add((i, reached.Key, reached.Values));
            }

            var sought = new Dictionary<JoinMatchLookupKey, HashSet<object>>();
            foreach (var (_, key, values) in awaiting)
            {
                if (!sought.TryGetValue(key, out var keyValues))
                {
                    keyValues = [];
                    sought[key] = keyValues;
                }

                keyValues.UnionWith(values.Where(value => !candidates.HasLookedUp(key, value)));
            }

            if (awaiting.Count == 0)
                break;
            rounds++;

            foreach (var (key, keyValues) in sought.Where(entry => entry.Value.Count > 0))
            {
                // A database failure here is left to fail the page: unlike a fault in one object's rule, it is an
                // infrastructure fault (the database unreachable or refusing the statement) that every object's own lookup
                // would meet as well. Nothing an object holds can cause it, since a value the database cannot take never
                // reaches the batch (ResolveNextLookupForBatch).
                IReadOnlyList<(object Value, Guid MetaverseObjectId)> found;
                using (var lookupSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("Join.MatchLookup"))
                {
                    found = await repository.FindMetaverseObjectIdsByEachMatchValueAsync(
                        key.MetaverseObjectTypeId, key.MetaverseAttributeId, key.ValueType, [.. keyValues], key.CaseSensitive, JoinLookupTake);
                    lookupSpan.SetTag("batched", true);
                    lookupSpan.SetTag("valueCount", keyValues.Count);
                    lookupSpan.SetTag("matchCount", found.Count);
                }

                lookupQueries++;
                valuesSought += keyValues.Count;
                var idsByValue = found.ToLookup(row => row.Value, row => row.MetaverseObjectId);
                foreach (var value in keyValues)
                    candidates.AddLookedUp(key, value, idsByValue[value].ToList());
            }

            // A rule finding nothing passes to the next; finding one settles; finding more stops, as ambiguous.
            var next = new List<int>();
            foreach (var (i, key, values) in awaiting)
            {
                var ids = candidates.GetMetaverseObjectIds(key, values, JoinLookupTake)!;
                if (ids.Count == 0)
                {
                    positions[i]++;
                    next.Add(i);
                }
                else if (ids.Count == 1)
                {
                    settled.Add(ids[0]);
                    settledJoins.Add((i, rules[i][positions[i]], ids[0]));
                }
            }

            pending = next;
        }

        if (settled.Count > 0)
        {
            IReadOnlyDictionary<Guid, MetaverseObject> loaded;
            using (var loadSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("Join.LoadMatches"))
            {
                loaded = await repository.GetMetaverseObjectsForJoinMatchAsync(settled);
                loadSpan.SetTag("mvoCount", loaded.Count);
            }

            foreach (var id in settled)
                candidates.AddLoaded(id, loaded.GetValueOrDefault(id));

            if (loaded.Count > 0)
            {
                IReadOnlyDictionary<Guid, int> counts;
                using (JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("Join.ExistingJoinCounts"))
                    counts = await repository.GetConnectedSystemObjectCountsByMvoAsync(connectedSystemId, [.. loaded.Keys]);
                foreach (var id in loaded.Keys)
                    candidates.AddJoinCount(id, counts.GetValueOrDefault(id));

                await PrefetchSharedMatchesAsync(repository, candidates, joins, settledJoins, loaded, connectedSystemId);
            }
        }

        span.SetTag("rounds", rounds);
        span.SetTag("lookupQueries", lookupQueries);
        span.SetTag("valuesSought", valuesSought);
        span.SetTag("settledCount", settled.Count);
        span.SetSuccess();
        Log.Debug("PrefetchJoinMatchesForPageAsync: {JoinCount} join(s), {Rounds} round(s), {LookupQueries} lookup quer(ies) for {ValuesSought} value(s), {SettledCount} Metaverse Object(s) settled on",
            joins.Count, rounds, lookupQueries, valuesSought, settled.Count);
        return candidates;
    }

    /// <summary>
    /// Looks up, for every join the page's batch settled on a Metaverse Object not yet joined from this Connected System,
    /// the other unjoined objects holding the Metaverse Object's values (#3327), so each join's check for a shared match
    /// (<see cref="FindSharedImportMatchAsync"/>) reads the batch instead of making a round trip of its own: one query per
    /// attribute the page's joins compare. A Metaverse Object already joined here is looked up too, since the page may be
    /// disconnecting the object joined to it; an expression-sourced rule is answered by the run's index instead.
    /// </summary>
    private static async Task PrefetchSharedMatchesAsync(
        ISyncRepository repository,
        JoinMatchCandidates candidates,
        IReadOnlyList<(ConnectedSystemObject ConnectedSystemObject, IReadOnlyList<ObjectMatchingRule> MatchingRules)> joins,
        IReadOnlyList<(int Join, ObjectMatchingRule Rule, Guid MetaverseObjectId)> settledJoins,
        IReadOnlyDictionary<Guid, MetaverseObject> loaded,
        int connectedSystemId)
    {
        var sought = new Dictionary<SharedMatchLookupKey, HashSet<object>>();
        foreach (var (join, rule, metaverseObjectId) in settledJoins)
        {
            if (!loaded.TryGetValue(metaverseObjectId, out var mvo))
                continue;

            var resolved = ExportMatchingValue.Resolve(mvo, rule);
            if (resolved.Outcome != ExportMatchingOutcome.Resolved || resolved.Expression != null)
                continue;

            var key = new SharedMatchLookupKey(joins[join].ConnectedSystemObject.TypeId, resolved.ConnectedSystemAttributeName!,
                resolved.DataType, resolved.CaseSensitive);
            if (!sought.TryGetValue(key, out var values))
            {
                values = [];
                sought[key] = values;
            }

            values.UnionWith(resolved.Values);
        }

        foreach (var (key, values) in sought)
        {
            IReadOnlyList<(object Value, Guid ConnectedSystemObjectId)> found;
            using (var lookupSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("Join.SharedMatchLookup"))
            {
                found = await repository.GetExportMatchCandidateIdsAsync(
                    connectedSystemId, key.ConnectedSystemObjectTypeId, key.ConnectedSystemAttributeName, key.ValueType, key.CaseSensitive, [.. values]);
                lookupSpan.SetTag("batched", true);
                lookupSpan.SetTag("valueCount", values.Count);
                lookupSpan.SetTag("matchCount", found.Count);
            }

            var idsByValue = found.ToLookup(row => row.Value, row => row.ConnectedSystemObjectId);
            foreach (var value in values)
                candidates.AddSharedMatchLookedUp(key, value, idsByValue[value].ToList());
        }
    }

    /// <summary>
    /// <see cref="ResolveNextLookup"/> for the page's batch, which must not let one object stop the page. Before the batch,
    /// a rule that threw for one object made one UnhandledError item, and only when the object was in scope for its
    /// Synchronisation Rule; the batch resolves before scope is known, outside the per-object catch. So anything that
    /// goes wrong for an object here leaves it to its own join, which fails, or does not, exactly as it always did:
    /// null, logged at Debug only, since that join reports it if the object reaches the rule. A Text value holding a NUL
    /// character is left to the object's own join too: PostgreSQL refuses it in any statement, so it would fail the
    /// batch for every object on the page rather than the one lookup that carries it.
    /// </summary>
    private (JoinMatchLookupKey Key, IReadOnlyList<object> Values)? ResolveNextLookupForBatch(
        ConnectedSystemObject connectedSystemObject, List<ObjectMatchingRule> rules, ref int position)
    {
        try
        {
            var lookup = ResolveNextLookup(connectedSystemObject, rules, ref position);
            if (lookup is { } reached && reached.Values.Any(value => value is string text && text.Contains('\0')))
            {
                Log.Debug("PrefetchJoinMatchesForPageAsync: CSO {CsoId}'s Object Matching Rule {RuleId} computes a value holding a NUL character; its join looks it up itself",
                    connectedSystemObject.Id, rules[position].Id);
                return null;
            }

            return lookup;
        }
        // A fallback to the object's own join, not a recovery: the join meets the same fault and reports it.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "PrefetchJoinMatchesForPageAsync: Object Matching Rule {RuleId} could not be resolved for CSO {CsoId}; its join resolves it itself",
                rules.ElementAtOrDefault(position)?.Id, connectedSystemObject.Id);
            return null;
        }
    }

    /// <summary>
    /// The lookup the next rule an object's join reaches will make, from <paramref name="position"/> on, advancing past
    /// each rule its per-object walk passes over (no Metaverse Object Type, or no value). Null when the walk ends there:
    /// no rule is left, or one cannot be worked out, which stops the object.
    /// </summary>
    private (JoinMatchLookupKey Key, IReadOnlyList<object> Values)? ResolveNextLookup(
        ConnectedSystemObject connectedSystemObject, List<ObjectMatchingRule> rules, ref int position)
    {
        for (; position < rules.Count; position++)
        {
            var rule = rules[position];
            if (rule.MetaverseObjectType == null)
                continue;

            var resolution = _matchValueResolver.Resolve(rule, connectedSystemObject.AttributeValues, connectedSystemObject.Type);
            if (resolution.Kind == MatchValueResolutionKind.Failed)
                return null;
            if (resolution.Kind == MatchValueResolutionKind.NoValue)
                continue;

            return (LookupKey(rule.MetaverseObjectType.Id, rule, resolution), resolution.Values);
        }

        return null;
    }

    private static JoinMatchLookupKey LookupKey(int metaverseObjectTypeId, ObjectMatchingRule rule, MatchValueResolution resolution) =>
        new(metaverseObjectTypeId, rule.TargetMetaverseAttribute!.Id, resolution.ValueType, rule.CaseSensitive);

    /// <summary>
    /// As <see cref="FindMatchingMetaverseObjectAsync(ConnectedSystemObject, List{ObjectMatchingRule}, JoinMatchCandidates?)"/>, against the
    /// given repository: Sync Preview passes its read-only guard, so a preview evaluates rules exactly as a
    /// synchronisation would without being able to write.
    /// </summary>
    internal async Task<ImportMatch?> FindMatchingMetaverseObjectAsync(
        ISyncRepository repository,
        ConnectedSystemObject connectedSystemObject,
        List<ObjectMatchingRule> matchingRules,
        JoinMatchCandidates? prefetched = null)
    {
        if (matchingRules.Count == 0)
        {
            Log.Debug("FindMatchingMetaverseObjectAsync: No matching rules provided for CSO {CsoId}", connectedSystemObject.Id);
            return null;
        }

        // Rules are tried in order. Only a rule with nothing to look up, or one that finds nothing, lets the next rule
        // be tried: a rule that cannot be worked out, or whose values find more than one Metaverse Object, stops the
        // object (#2052). Trying the next rule instead would let the object join on a weaker rule, or project a
        // duplicate, because of a fault the administrator never sees.
        foreach (var matchingRule in matchingRules.OrderBy(r => r.Order))
        {
            // Rule must have a MetaverseObjectType to know where to search. This is a configuration state the portal
            // already flags, and skipping it is deterministic.
            var metaverseObjectType = matchingRule.MetaverseObjectType;
            if (metaverseObjectType == null)
            {
                Log.Warning("FindMatchingMetaverseObjectAsync: Skipping matching rule {RuleId} — no MetaverseObjectType set", matchingRule.Id);
                continue;
            }

            var resolution = _matchValueResolver.Resolve(matchingRule, connectedSystemObject.AttributeValues, connectedSystemObject.Type);
            if (resolution.Kind == MatchValueResolutionKind.Failed)
                throw new ObjectMatchingRuleFailedException(matchingRule, resolution);
            if (resolution.Kind == MatchValueResolutionKind.NoValue)
                continue;

            // Resolve succeeded, so the rule has a Target Metaverse Attribute. The page's batch answers when it covered every
            // value (#2020); otherwise the database is asked.
            var ids = prefetched?.GetMetaverseObjectIds(LookupKey(metaverseObjectType.Id, matchingRule, resolution), resolution.Values, JoinLookupTake);
            if (ids == null)
            {
                using (JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("Join.MatchLookup"))
                {
                    ids = await repository.FindMetaverseObjectIdsByMatchValuesAsync(
                        metaverseObjectType.Id,
                        matchingRule.TargetMetaverseAttribute!.Id,
                        resolution.ValueType,
                        resolution.Values,
                        matchingRule.CaseSensitive,
                        take: JoinLookupTake);
                }
            }

            if (ids.Count == 0)
                continue;

            if (ids.Count > 1)
            {
                var candidates = await DescribeCandidatesAsync(repository, metaverseObjectType.Id, matchingRule, resolution, ids);
                throw new MultipleMatchesException("Multiple Metaverse Objects were found to match the source attribute.", [.. ids])
                {
                    Rule = matchingRule,
                    MatchValues = resolution.Values,
                    Candidates = candidates
                };
            }

            MetaverseObject? mvo = null;
            if (prefetched == null || !prefetched.TryGetLoaded(ids[0], out mvo))
            {
                using var loadSpan = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("Join.LoadMatch");
                mvo = await repository.GetMetaverseObjectForJoinMatchAsync(ids[0]);
                loadSpan.SetTag("attributeValueCount", mvo?.AttributeValues.Count ?? 0);
            }
            if (mvo == null)
            {
                // Found by the lookup and gone by the load: deleted in between. Nothing to join to.
                Log.Warning("FindMatchingMetaverseObjectAsync: MVO {MvoId} matched by rule {RuleId} no longer exists", ids[0], matchingRule.Id);
                continue;
            }

            Log.Debug("FindMatchingMetaverseObjectAsync: Found MVO {MvoId} using rule {RuleId}", mvo.Id, matchingRule.Id);
            return new ImportMatch(mvo, matchingRule, resolution, DescribeMatchedValues(mvo, matchingRule, resolution));
        }

        return null;
    }

    /// <summary>
    /// The other objects an import join's Metaverse Object is also matched by (#3327). Export matching looks from the
    /// Metaverse Object's side and stops when it finds two objects; an import join looks from one object's side, where
    /// each of two objects sharing a value finds one Metaverse Object, so without this the first object the
    /// synchronisation reached would take the identity. This looks from the Metaverse Object's side as export matching
    /// does: the Connected System Objects of <paramref name="joiningObject"/>'s Object Type, unjoined and Normal, holding a
    /// value the Metaverse Object holds for <paramref name="match"/>'s rule, and which an import join would try: in scope
    /// of <paramref name="matchingSyncRule"/>, or in Connected System mode of an import rule for the match's type. Null when
    /// there are none, and the join may go ahead.
    /// <para>
    /// The lookup reads the database, as export matching's does, so it decides alike whether the other object is on this
    /// page, a later page or arrives in a later run. An object already joined is not in it: that is the join's own
    /// one-object-per-system refusal, checked first. Read only.
    /// </para>
    /// </summary>
    /// <param name="repository">The repository to read through: the synchronisation's, or a preview's read-only guard.</param>
    /// <param name="joiningObject">The object being joined. Never counted as another object.</param>
    /// <param name="match">What its Object Matching Rules found.</param>
    /// <param name="connectedSystem">The Connected System being synchronised.</param>
    /// <param name="objectType">The joining object's Object Type, with its attributes.</param>
    /// <param name="importSyncRules">The import Synchronisation Rules for the Object Type, whatever their scope, to decide
    /// whether another object would reach the join.</param>
    /// <param name="matchingSyncRule">In Synchronisation Rule mode, the import rule whose Object Matching Rule found the
    /// match; null in Connected System mode.</param>
    /// <param name="isPassedOver">Other objects to leave out: those joined earlier in the page, which the database does not
    /// show as joined until the page flush.</param>
    /// <param name="prefetched">The page's batch (<see cref="PrefetchJoinMatchesForPageAsync"/>), consulted before the
    /// database.</param>
    /// <param name="expressionIndexes">The run's indexes of what expression-sourced rules compute, kept between joins; null
    /// to build one for this lookup alone.</param>
    internal async Task<SharedImportMatch?> FindSharedImportMatchAsync(
        ISyncRepository repository,
        ConnectedSystemObject joiningObject,
        ImportMatch match,
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectType objectType,
        IReadOnlyList<SyncRule> importSyncRules,
        SyncRule? matchingSyncRule,
        Func<Guid, bool>? isPassedOver = null,
        JoinMatchCandidates? prefetched = null,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExpressionMatchValueIndex>? expressionIndexes = null)
    {
        var rule = match.Rule;
        var resolved = ExportMatchingValue.Resolve(match.MetaverseObject, rule);
        if (resolved.Outcome != ExportMatchingOutcome.Resolved)
        {
            // Export matching reports such a rule itself; an import join it found a value for cannot be second-guessed here.
            Log.Debug("FindSharedImportMatchAsync: rule {RuleId} cannot be looked up from MVO {MvoId}'s side ({Outcome}); the join is not checked for a shared match",
                rule.Id, match.MetaverseObject.Id, resolved.Outcome);
            return null;
        }

        using var span = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("Join.SharedMatchLookup");
        var valuesById = new Dictionary<Guid, HashSet<object>>();
        var ids = new List<Guid>();
        void Found(object value, Guid id)
        {
            if (id == joiningObject.Id || (isPassedOver?.Invoke(id) ?? false))
                return;
            if (!valuesById.TryGetValue(id, out var values))
            {
                values = [];
                valuesById[id] = values;
                ids.Add(id);
            }

            values.Add(value);
        }

        if (resolved.Expression != null)
        {
            // The run's index of what the rule computes for every unjoined object answers every join, so it counts as batched.
            var index = await GetExpressionMatchIndexAsync(repository, rule, connectedSystem, objectType, expressionIndexes);
            span.SetTag("batched", expressionIndexes != null);
            foreach (var value in resolved.Values)
            {
                foreach (var id in index.GetCandidates(value))
                    Found(value, id);
            }
        }
        else
        {
            var key = new SharedMatchLookupKey(objectType.Id, resolved.ConnectedSystemAttributeName!, resolved.DataType, resolved.CaseSensitive);
            var batched = prefetched?.GetSharedMatchCandidates(key, resolved.Values);
            span.SetTag("batched", batched != null);
            var found = batched
                ?? await repository.GetExportMatchCandidateIdsAsync(connectedSystem.Id, objectType.Id, resolved.ConnectedSystemAttributeName!,
                    resolved.DataType, resolved.CaseSensitive, resolved.Values);
            foreach (var (value, id) in found)
                Found(value, id);
        }

        span.SetTag("candidateCount", ids.Count);
        if (ids.Count == 0)
        {
            span.SetSuccess();
            return null;
        }

        // Load the others while they are still unjoined, and keep those an import join would try. Loading stops once there
        // are more than can be listed; those not loaded count towards the total.
        var others = new List<ConnectedSystemObject>();
        var loaded = 0;
        foreach (var id in ids)
        {
            if (others.Count > ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded)
                break;

            loaded++;
            var other = await repository.GetConnectedSystemObjectForExportMatchAsync(id);
            if (other != null && WouldTryToJoin(other, importSyncRules, matchingSyncRule, match.MetaverseObject.Type.Id))
                others.Add(other);
        }

        span.SetSuccess();
        if (others.Count == 0)
            return null;

        var total = others.Count + ids.Count - loaded;
        string MatchedOn(Guid id) => FormatValues(resolved.Values.Where(valuesById[id].Contains));
        Log.Information("FindSharedImportMatchAsync: CSO {CsoId} and {OtherCount} other unjoined CSO(s) of type {TypeId} match MVO {MvoId} on rule {RuleId}; none is joined (#3327)",
            joiningObject.Id, total, objectType.Id, match.MetaverseObject.Id, rule.Id);
        return new SharedImportMatch(match, DescribeCandidates(others, connectedSystem, objectType, rule, MatchedOn, total), total);
    }

    /// <summary>
    /// Whether an import join would try to join <paramref name="other"/> (#3327): in Synchronisation Rule mode, when it is
    /// in scope of the rule whose Object Matching Rule found the match; in Connected System mode, when it is in scope of an
    /// import rule for the matched Metaverse Object's type (#3391), or the Object Type has no import rules. An object
    /// whose scope cannot be decided is counted: the synchronisation would not join it either, so it is not left to the
    /// joining object to claim the identity it may own.
    /// </summary>
    private bool WouldTryToJoin(ConnectedSystemObject other, IReadOnlyList<SyncRule> importSyncRules, SyncRule? matchingSyncRule, int metaverseObjectTypeId)
    {
        bool InScope(SyncRule syncRule) =>
            syncRule.ObjectScopingCriteriaGroups.Count == 0 || Application.ScopingEvaluation.IsCsoInScopeForImportRule(other, syncRule);

        try
        {
            if (matchingSyncRule != null)
                return InScope(matchingSyncRule);

            return importSyncRules.Count == 0 ||
                importSyncRules.Any(syncRule => syncRule.ResolveMetaverseObjectTypeId() == metaverseObjectTypeId && InScope(syncRule));
        }
        catch (ScopingCriterionFailedException ex)
        {
            Log.Debug(ex, "WouldTryToJoin: the scope of CSO {CsoId} could not be decided; it is counted as another match", other.Id);
            return true;
        }
    }

    /// <summary>
    /// The error a join another object also claims records (#3327): the Metaverse Object, the rule and value this object
    /// matched on, and the other objects by name. The candidates travel separately.
    /// </summary>
    /// <param name="shared">The shared match.</param>
    /// <param name="connectedSystemName">The Connected System the objects are in.</param>
    /// <param name="previewing">Whether a preview is describing what a synchronisation would do.</param>
    public static JimMessage DescribeSharedImportMatchMessage(SharedImportMatch shared, string connectedSystemName, bool previewing = false)
    {
        const int maxNamesShown = 10;
        var names = shared.Candidates
            .Take(maxNamesShown)
            .Select(candidate => $"'{candidate.DisplayNameSnapshot ?? candidate.CandidateId.ToString()}'")
            .ToList();
        var mvo = shared.Match.MetaverseObject;
        return ActivityMessage.ImportSharedMatch(mvo.Name ?? mvo.Id.ToString(), shared.Match.Rule.DescribeComparisonMessage(),
            shared.Match.MatchedValue, shared.Total, connectedSystemName, names, previewing);
    }

    /// <summary>
    /// The candidates an ambiguous match lists on its Activity item (#2052), so the administrator can open each one
    /// rather than read a count. At most <see cref="ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded"/> are
    /// listed, ordered by display name; the full total is counted only when the lookup found more than that.
    /// </summary>
    private static async Task<IReadOnlyList<ActivityRunProfileExecutionItemMatchCandidate>> DescribeCandidatesAsync(
        ISyncRepository repository,
        int metaverseObjectTypeId,
        ObjectMatchingRule rule,
        MatchValueResolution resolution,
        IReadOnlyList<Guid> ids)
    {
        var total = ids.Count > ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded
            ? await repository.CountMetaverseObjectsByMatchValuesAsync(
                metaverseObjectTypeId, rule.TargetMetaverseAttribute!.Id, resolution.ValueType, resolution.Values, rule.CaseSensitive)
            : ids.Count;

        var listed = await repository.GetMetaverseObjectsByIdsNoTrackingAsync(ids.Take(ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded));
        var description = rule.DescribeComparison();
        return listed
            .OrderBy(mvo => mvo.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(mvo => mvo.Id)
            .Select((mvo, ordinal) => new ActivityRunProfileExecutionItemMatchCandidate
            {
                CandidateKind = MatchCandidateKind.MetaverseObject,
                CandidateId = mvo.Id,
                DisplayNameSnapshot = mvo.Name,
                TypeNameSnapshot = mvo.Type?.Name,
                MatchedValue = DescribeMatchedValues(mvo, rule, resolution),
                ObjectMatchingRuleId = rule.Id == 0 ? null : rule.Id,
                ObjectMatchingRuleDescriptionSnapshot = description,
                Ordinal = ordinal,
                CandidateTotal = total
            })
            .ToList();
    }

    /// <summary>
    /// The error an ambiguous match records (#2052): how many identities the object matched, on what, and why that
    /// stops it. The candidates themselves travel separately, so the message does not list ids. This is its British
    /// English; <see cref="DescribeAmbiguityMessage"/> is the message behind it.
    /// </summary>
    /// <param name="ambiguity">The ambiguous match.</param>
    /// <param name="previewing">Whether a preview is describing what a synchronisation would do.</param>
    public static string DescribeAmbiguity(MultipleMatchesException ambiguity, bool previewing = false) =>
        DescribeAmbiguityMessage(ambiguity, previewing).ToEnglish();

    /// <summary><see cref="DescribeAmbiguity"/> as a message, so the portal reads it in the viewer's language (#3094).</summary>
    /// <param name="ambiguity">The ambiguous match.</param>
    /// <param name="previewing">Whether a preview is describing what a synchronisation would do.</param>
    public static JimMessage DescribeAmbiguityMessage(MultipleMatchesException ambiguity, bool previewing = false)
    {
        var (values, more) = QuotedMatchValues(ambiguity);
        return ActivityMessage.ImportAmbiguity(CountOf(ambiguity), ComparisonOf(ambiguity.Rule), values, more, previewing);
    }

    /// <summary>
    /// Whether the in-scope import Synchronisation Rules that matched a Connected System Object found different Metaverse
    /// Objects (#2823), and if so the message and candidates to report. Null when they all found the same one.
    /// </summary>
    /// <param name="matches">What each rule found, in name order.</param>
    /// <param name="previewing">Whether a preview is describing what a synchronisation would do.</param>
    public static ImportRuleDisagreement? DescribeImportRuleDisagreement(IReadOnlyList<ImportRuleMatch> matches, bool previewing = false)
    {
        var distinct = matches.DistinctBy(m => m.Match.MetaverseObject.Id).ToList();
        if (distinct.Count < 2)
            return null;

        var messageDetail = ActivityMessage.ImportRuleDisagreement(distinct.Count,
            matches.Select(m => (m.SyncRule.Name, m.Match.MetaverseObject.NameOrId, m.Match.Rule.DescribeComparisonMessage(), m.Match.MatchedValue)),
            previewing);

        var candidates = distinct
            .OrderBy(m => m.Match.MetaverseObject.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Match.MetaverseObject.Id)
            .Take(ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded)
            .Select((m, ordinal) => new ActivityRunProfileExecutionItemMatchCandidate
            {
                CandidateKind = MatchCandidateKind.MetaverseObject,
                CandidateId = m.Match.MetaverseObject.Id,
                DisplayNameSnapshot = m.Match.MetaverseObject.Name,
                TypeNameSnapshot = m.Match.MetaverseObject.Type?.Name,
                MatchedValue = m.Match.MatchedValue,
                ObjectMatchingRuleId = m.Match.Rule.Id == 0 ? null : m.Match.Rule.Id,
                ObjectMatchingRuleDescriptionSnapshot = m.Match.Rule.DescribeComparison(),
                Ordinal = ordinal,
                CandidateTotal = distinct.Count
            })
            .ToList();

        return new ImportRuleDisagreement(messageDetail.ToEnglish(), candidates) { MessageDetail = messageDetail };
    }

    /// <summary>
    /// The error an ambiguous match before provisioning records (#2052): how many existing Connected System Objects the
    /// Metaverse Object matched in the target, on what, and why that stops it. The candidates travel separately.
    /// </summary>
    /// <param name="ambiguity">The ambiguous match.</param>
    /// <param name="connectedSystemName">The target Connected System's name.</param>
    /// <param name="previewing">Whether a preview is describing what a synchronisation would do.</param>
    public static JimMessage DescribeProvisioningAmbiguity(MultipleMatchesException ambiguity, string connectedSystemName, bool previewing = false)
    {
        var (values, more) = QuotedMatchValues(ambiguity);
        return ActivityMessage.ProvisioningAmbiguity(CountOf(ambiguity), connectedSystemName, ComparisonOf(ambiguity.Rule), values, more, previewing);
    }

    /// <summary>What the ambiguous match's rule compares, as a message argument, or null where the rule is not known.</summary>
    private static MessageArgument? ComparisonOf(ObjectMatchingRule? rule) =>
        rule != null ? (MessageArgument)rule.DescribeComparisonMessage() : null;

    private static int CountOf(MultipleMatchesException ambiguity) =>
        ambiguity.Candidates.Count > 0 ? ambiguity.Candidates[0].CandidateTotal : ambiguity.Matches.Count;

    /// <summary>
    /// The values an ambiguous match was made on, each in quotes, and how many more there were beyond the first ten shown.
    /// </summary>
    private static (IReadOnlyList<string> Values, int More) QuotedMatchValues(MultipleMatchesException ambiguity) =>
        QuotedMatchValues(ambiguity.MatchValues);

    private static (IReadOnlyList<string> Values, int More) QuotedMatchValues(IReadOnlyList<object> matchValues)
    {
        const int maxValuesShown = 10;
        var values = matchValues
            .Take(maxValuesShown)
            .Select(value => $"\"{Convert.ToString(value, CultureInfo.InvariantCulture)}\"")
            .ToList();
        return (values, Math.Max(0, matchValues.Count - maxValuesShown));
    }

    /// <summary>
    /// The looked-up values <paramref name="mvo"/> holds for the rule's Metaverse attribute, as text: what the join
    /// matched on, recorded on the joined object (#2052). Every value is listed when, unexpectedly, none can be
    /// confirmed, so the record never claims less than was looked up.
    /// </summary>
    private static string DescribeMatchedValues(MetaverseObject mvo, ObjectMatchingRule rule, MatchValueResolution resolution)
    {
        var attributeId = rule.TargetMetaverseAttribute!.Id;
        var held = mvo.AttributeValues
            .Where(av => av.AttributeId == attributeId)
            .Select(av => resolution.ValueType switch
            {
                AttributeDataType.Text => (object?)av.StringValue,
                AttributeDataType.Number => av.IntValue,
                AttributeDataType.LongNumber => av.LongValue,
                AttributeDataType.Decimal => av.DecimalValue,
                AttributeDataType.Guid => av.GuidValue,
                _ => null
            })
            .Where(value => value != null)
            .ToList();

        var comparer = rule.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        bool Holds(object value) => value is string text
            ? held.OfType<string>().Any(heldText => comparer.Equals(heldText, text))
            : held.Contains(value);

        var matched = resolution.Values.Where(Holds).ToList();
        return string.Join(", ", (matched.Count > 0 ? matched : resolution.Values)
            .Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// Attempts to find an existing Connected System Object in a target system that matches a Metaverse Object about
    /// to be provisioned there, so that it is joined rather than duplicated. The caller is responsible for resolving
    /// which rules apply based on the matching mode.
    /// </summary>
    /// <param name="metaverseObject">The Metaverse Object to find a matching Connected System Object for.</param>
    /// <param name="connectedSystem">The target Connected System.</param>
    /// <param name="connectedSystemObjectType">The Connected System Object Type to search within.</param>
    /// <param name="matchingRules">The matching rules to evaluate, tried in <see cref="ObjectMatchingRule.Order"/>.</param>
    /// <param name="prefetched">The page's prefetched candidates
    /// (<see cref="ExportEvaluationServer.PrefetchExportMatchCandidatesForPageAsync"/>), when the prefetch covered this
    /// (Metaverse Object, export Synchronisation Rule) pair (<see cref="ExportMatchCandidates.IsCovered"/>). An
    /// uncovered pair carries no information, so the caller passes null and the candidates are looked up instead.</param>
    /// <returns>The match, or null if no rule found one.</returns>
    /// <exception cref="MultipleMatchesException">A rule's values find more than one Connected System Object.</exception>
    /// <exception cref="ObjectMatchingRuleFailedException">A rule cannot be worked out for this Metaverse Object.</exception>
    /// <exception cref="MatchHeldByAnotherTypeException">No rule finds an unjoined object, and one finds an object joined to
    /// a Metaverse Object of another type (#3391).</exception>
    public Task<ExportMatch?> FindMatchingConnectedSystemObjectAsync(
        MetaverseObject metaverseObject,
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectType connectedSystemObjectType,
        List<ObjectMatchingRule> matchingRules,
        ExportMatchCandidates? prefetched = null,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExpressionMatchValueIndex>? expressionIndexes = null,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExportMatchHeldObjects>? heldObjects = null,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId, int MetaverseObjectTypeId), ExpressionMatchValueIndex>? joinedExpressionIndexes = null)
        => FindMatchingConnectedSystemObjectAsync(
            Application.SyncRepo, metaverseObject, connectedSystem, connectedSystemObjectType, matchingRules, prefetched, expressionIndexes, heldObjects, joinedExpressionIndexes);

    /// <summary>
    /// As <see cref="FindMatchingConnectedSystemObjectAsync(MetaverseObject, ConnectedSystem, ConnectedSystemObjectType, List{ObjectMatchingRule}, ExportMatchCandidates?)"/>,
    /// against the given repository: Sync Preview passes its read-only guard, so a preview evaluates rules exactly as a
    /// synchronisation would without being able to write.
    /// </summary>
    internal async Task<ExportMatch?> FindMatchingConnectedSystemObjectAsync(
        ISyncRepository repository,
        MetaverseObject metaverseObject,
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectType connectedSystemObjectType,
        List<ObjectMatchingRule> matchingRules,
        ExportMatchCandidates? prefetched = null,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExpressionMatchValueIndex>? expressionIndexes = null,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExportMatchHeldObjects>? heldObjects = null,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId, int MetaverseObjectTypeId), ExpressionMatchValueIndex>? joinedExpressionIndexes = null)
    {
        if (matchingRules.Count == 0)
        {
            Log.Debug("FindMatchingConnectedSystemObjectAsync: No matching rules provided for export to CS {CsId}", connectedSystem.Id);
            return null;
        }

        // As on import (#2052): only a rule with nothing to look up, or one that finds nothing, lets the next rule be
        // tried. A rule that cannot be worked out, or whose values find more than one Connected System Object, stops
        // the Metaverse Object, because provisioning it anyway would create the duplicate matching exists to prevent,
        // and joining whichever object came first would hand the identity an account by accident.
        (ObjectMatchingRule Rule, Guid ConnectedSystemObjectId, IReadOnlyList<object> Values)? held = null;
        foreach (var matchingRule in matchingRules.OrderBy(r => r.Order))
        {
            var resolved = ExportMatchingValue.Resolve(metaverseObject, matchingRule);
            if (resolved.Outcome == ExportMatchingOutcome.NoMetaverseValue)
                continue;
            if (resolved.Outcome != ExportMatchingOutcome.Resolved)
                throw new ObjectMatchingRuleFailedException(matchingRule, DescribeExportFailure(matchingRule, resolved, connectedSystemObjectType), provisioning: true);

            // Which of the looked-up values found each object: every value is looked up, so two values finding two
            // objects is as ambiguous as one value finding both.
            var valuesById = new Dictionary<Guid, HashSet<object>>();
            var ids = new List<Guid>();
            void Found(object value, Guid id)
            {
                if (!valuesById.TryGetValue(id, out var values))
                {
                    values = [];
                    valuesById[id] = values;
                    ids.Add(id);
                }

                values.Add(value);
            }

            // The values that found an object, in the order the Metaverse Object holds them.
            string MatchedOn(Guid id) => FormatValues(resolved.Values.Where(valuesById[id].Contains));

            // A rule computing its value with an expression is answered by an index of what the expression computes for
            // each unjoined object; an attribute rule by the page's prefetch where it covers this pair, else a query.
            ExpressionMatchValueIndex? index = null;
            if (resolved.Expression != null)
            {
                index = await GetExpressionMatchIndexAsync(repository, matchingRule, connectedSystem, connectedSystemObjectType, expressionIndexes);
                foreach (var value in resolved.Values)
                {
                    foreach (var id in index.GetCandidates(value))
                        Found(value, id);
                }
            }
            else if (prefetched != null)
            {
                foreach (var value in resolved.Values)
                {
                    foreach (var id in prefetched.GetCandidates(matchingRule.Id, value))
                        Found(value, id);
                }
            }
            else
            {
                var found = await repository.GetExportMatchCandidateIdsAsync(
                    connectedSystem.Id, connectedSystemObjectType.Id, resolved.ConnectedSystemAttributeName!, resolved.DataType,
                    resolved.CaseSensitive, resolved.Values);
                foreach (var (value, id) in found)
                    Found(value, id);
            }

            // Load the candidates while they are still unjoined. One that has since been claimed (by another Metaverse
            // Object on this page) or is no longer Normal is passed over, and taken out of the prefetch so no later
            // lookup on the page is offered it again. Loading stops once there are more than can be listed.
            var eligible = new List<ConnectedSystemObject>();
            var loaded = 0;
            foreach (var id in ids)
            {
                if (eligible.Count > ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded)
                    break;

                loaded++;
                var cso = await repository.GetConnectedSystemObjectForExportMatchAsync(id);
                if (cso != null)
                {
                    eligible.Add(cso);
                }
                else
                {
                    prefetched?.Remove(id);
                    index?.Remove(id);
                }
            }

            if (eligible.Count == 0)
            {
                // An index that could not check every object cannot say that nothing matched: one it could not check may
                // be this Metaverse Object's own account, and provisioning would duplicate it.
                if (index is { IsComplete: false, FirstUncheckable: var (uncheckableId, reason) })
                    throw CannotRuleOut(matchingRule, "The expression", index.UncheckableCount, connectedSystem, uncheckableId, reason, resolved);

                // Nor can an attribute rule's lookup, while an object holds the attribute only under another data type
                // (#2323): the lookup compares only the current type's column, so it cannot see that object, which may be
                // this Metaverse Object's own account. Looked for only once a lookup finds nothing, so a run whose
                // lookups find their accounts never reads the target for it.
                if (resolved.Expression == null)
                {
                    var otherwiseTyped = await GetHeldObjectsAsync(repository, matchingRule, connectedSystem, connectedSystemObjectType, heldObjects);
                    if (otherwiseTyped.First is var (heldId, heldReason))
                        throw CannotRuleOut(matchingRule, "The rule", otherwiseTyped.Count, connectedSystem, heldId, heldReason, resolved);
                }

                // An object of another type may hold the account the rule describes (#3391). A later rule may still find an
                // unjoined one, so this stops the Metaverse Object only once every rule has been tried.
                if (held == null && metaverseObject.Type != null &&
                    await FindJoinedToAnotherTypeAsync(repository, matchingRule, resolved, metaverseObject.Type.Id, connectedSystem, connectedSystemObjectType,
                        prefetched, joinedExpressionIndexes) is { } joined)
                    held = (matchingRule, joined.ConnectedSystemObjectId, joined.Values);

                continue;
            }

            if (eligible.Count > 1)
            {
                // Those not loaded were eligible when looked up, so they count towards the total.
                var total = eligible.Count + ids.Count - loaded;
                throw new MultipleMatchesException(
                    "Multiple Connected System Objects were found to match the Metaverse Object.", [.. eligible.Select(cso => cso.Id)])
                {
                    Rule = matchingRule,
                    MatchValues = resolved.Values,
                    Candidates = DescribeCandidates(eligible, connectedSystem, connectedSystemObjectType, matchingRule, MatchedOn, total)
                };
            }

            var match = eligible[0];
            Log.Debug("FindMatchingConnectedSystemObjectAsync: Found CSO {CsoId} using rule {RuleId}", match.Id, matchingRule.Id);
            return new ExportMatch(match, matchingRule, MatchedOn(match.Id));
        }

        if (held is var (heldRule, heldObjectId, heldValues))
            await ThrowIfHeldByAnotherTypeAsync(repository, metaverseObject, connectedSystem, connectedSystemObjectType, heldRule, heldObjectId, heldValues);

        return null;
    }

    /// <summary>
    /// The first object the rule's values find that is joined to a Metaverse Object of another type (#3391), with the
    /// values that found it; null when there is none. Read from the page's prefetch where it covers the Metaverse Object,
    /// from an index for a rule that computes its value with an expression, else by a query.
    /// </summary>
    private async Task<(Guid ConnectedSystemObjectId, IReadOnlyList<object> Values)?> FindJoinedToAnotherTypeAsync(
        ISyncRepository repository, ObjectMatchingRule rule, ExportMatchingValue resolved, int metaverseObjectTypeId,
        ConnectedSystem connectedSystem, ConnectedSystemObjectType objectType, ExportMatchCandidates? prefetched,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId, int MetaverseObjectTypeId), ExpressionMatchValueIndex>? runIndexes)
    {
        List<(object Value, Guid Id)> found;
        if (resolved.Expression != null)
        {
            var key = (rule.Id, objectType.Id, metaverseObjectTypeId);
            if (runIndexes == null || !runIndexes.TryGetValue(key, out var index))
            {
                index = await BuildExpressionMatchIndexAsync(repository, rule, connectedSystem, objectType, joinedToOtherThanTypeId: metaverseObjectTypeId);
                if (runIndexes != null)
                    runIndexes[key] = index;
            }

            found = [.. resolved.Values.SelectMany(value => index.GetCandidates(value).Select(id => (value, id)))];
        }
        else if (prefetched != null)
        {
            found = [.. resolved.Values.SelectMany(value => prefetched.GetJoinedToOtherTypes(rule.Id, value, metaverseObjectTypeId).Select(id => (value, id)))];
        }
        else
        {
            found = (await repository.GetExportMatchJoinedObjectsAsync(connectedSystem.Id, objectType.Id, resolved.ConnectedSystemAttributeName!,
                    resolved.DataType, resolved.CaseSensitive, resolved.Values))
                .Where(match => match.MetaverseObjectTypeId != metaverseObjectTypeId)
                .Select(match => (match.Value, match.ConnectedSystemObjectId))
                .ToList();
        }

        if (found.Count == 0)
            return null;

        var firstId = found[0].Id;
        return (firstId, found.Where(match => match.Id == firstId).Select(match => match.Value).Distinct().ToList());
    }

    /// <summary>
    /// Loads the object and the Metaverse Object holding it, and stops the Metaverse Object being matched (#3391), unless
    /// the object has left that Metaverse Object since it was looked up.
    /// </summary>
    private static async Task ThrowIfHeldByAnotherTypeAsync(ISyncRepository repository, MetaverseObject metaverseObject, ConnectedSystem connectedSystem,
        ConnectedSystemObjectType objectType, ObjectMatchingRule rule, Guid connectedSystemObjectId, IReadOnlyList<object> values)
    {
        var found = (await repository.GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(connectedSystem.Id, [connectedSystemObjectId])).FirstOrDefault();
        var holder = found?.MetaverseObjectId is { } holderId
            ? (await repository.GetMetaverseObjectsByIdsNoTrackingAsync([holderId])).FirstOrDefault()
            : null;
        if (found == null || holder?.Type == null || holder.Type.Id == metaverseObject.Type.Id)
        {
            Log.Warning("ThrowIfHeldByAnotherTypeAsync: CSO {CsoId} matched MVO {MvoId} while joined to an object of another type, and no longer is; it is not held against provisioning",
                connectedSystemObjectId, metaverseObject.Id);
            return;
        }

        throw new MatchHeldByAnotherTypeException(rule, found, holder, values,
            DescribeCandidates([found], connectedSystem, objectType, rule, _ => FormatValues(values), 1)[0]);
    }

    /// <summary>What a match held by a Metaverse Object of another type records (#3391).</summary>
    /// <param name="held">The match.</param>
    /// <param name="connectedSystemName">The Connected System the object is in.</param>
    /// <param name="previewing">Whether a preview is describing what a synchronisation would do.</param>
    public static JimMessage DescribeHeldMatch(MatchHeldByAnotherTypeException held, string connectedSystemName, bool previewing = false) =>
        ActivityMessage.ProvisioningMatchHeld(held.Candidate.DisplayNameSnapshot ?? held.ConnectedSystemObject.Id.ToString(), connectedSystemName,
            held.Rule.DescribeComparisonMessage(), QuotedMatchValues(held.MatchValues).Values, held.Holder.NameOrId, held.Holder.Type.Name, previewing);

    /// <summary>
    /// Why a lookup that found nothing cannot be trusted (#2052, #2323): the rule could not be worked out for
    /// <paramref name="count"/> existing objects, any one of which may be the Metaverse Object's own account.
    /// </summary>
    private static ObjectMatchingRuleFailedException CannotRuleOut(
        ObjectMatchingRule rule, string subject, int count, ConnectedSystem connectedSystem, Guid exampleId, string reason, ExportMatchingValue resolved)
    {
        var described = count == 1 ? "1 existing Connected System Object" : $"{count} existing Connected System Objects";
        return new ObjectMatchingRuleFailedException(rule, MatchValueResolution.Failed(
            $"{subject} could not be worked out for {described} in '{connectedSystem.Name}', so it cannot be ruled out " +
            $"that one of them is this object's. For example, Connected System Object {exampleId}: {reason}",
            resolved.DataType, resolved.Expression), provisioning: true);
    }

    /// <summary>
    /// The unjoined objects of the type holding an attribute-sourced rule's attribute only under another data type
    /// (#2323): the run's, looked up on first use and kept in <paramref name="runHeldObjects"/>, or, with no run to keep
    /// them for (Sync Preview), looked up for this lookup alone.
    /// </summary>
    private async Task<ExportMatchHeldObjects> GetHeldObjectsAsync(
        ISyncRepository repository,
        ObjectMatchingRule rule,
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectType objectType,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExportMatchHeldObjects>? runHeldObjects)
    {
        var key = (rule.Id, objectType.Id);
        if (runHeldObjects != null && runHeldObjects.TryGetValue(key, out var existing))
            return existing;

        var held = await FindHeldObjectsAsync(repository, rule, connectedSystem, objectType);
        if (runHeldObjects != null)
            runHeldObjects[key] = held;
        return held;
    }

    /// <summary>
    /// Reads the rule's attribute for every unjoined, Normal object of the type in one query, and records each object
    /// holding it only under another data type, by the rule every reader of an attribute applies
    /// (<see cref="SyncEngine.HeldOnlyUnderAnotherDataType"/>), with the reason the import join gives for the same value.
    /// The old value is never compared across types: the type changed because the old reading was wrong.
    /// </summary>
    private async Task<ExportMatchHeldObjects> FindHeldObjectsAsync(
        ISyncRepository repository,
        ObjectMatchingRule rule,
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectType objectType)
    {
        using var span = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("FindExportMatchHeldObjects");
        var source = rule.Sources[0];
        var attribute = source.ConnectedSystemAttribute!;
        var attributeId = source.ConnectedSystemAttributeId ?? attribute.Id;

        var held = new ExportMatchHeldObjects();
        var objectCount = 0;
        await foreach (var (id, values) in repository.StreamUnjoinedConnectedSystemObjectValues(connectedSystem.Id, objectType.Id, [attributeId]))
        {
            objectCount++;
            if (SyncEngine.HeldOnlyUnderAnotherDataType(values, attributeId, attribute.Type) == null)
                continue;

            var resolution = _matchValueResolver.Resolve(rule, values, objectType);
            held.Add(id, resolution.FailureMessage ?? $"The Connected System attribute '{attribute.Name}' is held under another data type.");
        }

        span.SetTag("objectCount", objectCount);
        span.SetTag("heldCount", held.Count);
        span.SetSuccess();
        if (held.First is var (firstId, _))
        {
            Log.Warning("FindHeldObjectsAsync: {HeldCount} of {ObjectCount} unjoined object(s) of type {TypeId} in Connected System {ConnectedSystemId} hold attribute {AttributeId} only under another data type (for example CSO {CsoId}); Object Matching Rule {RuleId} cannot rule them out, so it neither joins nor provisions until an import reads the attribute as its new type",
                held.Count, objectCount, objectType.Id, connectedSystem.Id, attributeId, firstId, rule.Id);
        }
        else
        {
            Log.Debug("FindHeldObjectsAsync: none of {ObjectCount} unjoined object(s) of type {TypeId} in Connected System {ConnectedSystemId} hold attribute {AttributeId} only under another data type",
                objectCount, objectType.Id, connectedSystem.Id, attributeId);
        }

        return held;
    }

    /// <summary>
    /// The index of what an expression-sourced rule computes for each unjoined object of the type (#2052): the run's,
    /// built on first use and kept in <paramref name="runIndexes"/>, or, with no run to keep it for (Sync Preview), one
    /// built for this lookup alone.
    /// </summary>
    private async Task<ExpressionMatchValueIndex> GetExpressionMatchIndexAsync(
        ISyncRepository repository,
        ObjectMatchingRule rule,
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectType objectType,
        IDictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExpressionMatchValueIndex>? runIndexes)
    {
        var key = (rule.Id, objectType.Id);
        if (runIndexes != null && runIndexes.TryGetValue(key, out var existing))
            return existing;

        var index = await BuildExpressionMatchIndexAsync(repository, rule, connectedSystem, objectType);
        if (runIndexes != null)
            runIndexes[key] = index;
        return index;
    }

    /// <summary>
    /// Works the rule's expression out for every unjoined, Normal object of the type, reading only the attributes it
    /// reads, through the same resolver the import join uses, so the two directions agree on what a rule computes.
    /// </summary>
    /// <param name="repository">The repository to read through.</param>
    /// <param name="rule">The expression-sourced rule.</param>
    /// <param name="connectedSystem">The Connected System searched.</param>
    /// <param name="objectType">The Object Type searched.</param>
    /// <param name="joinedToOtherThanTypeId">When given, the objects joined to a Metaverse Object of any other type are
    /// indexed instead of the unjoined ones (#3391).</param>
    private async Task<ExpressionMatchValueIndex> BuildExpressionMatchIndexAsync(
        ISyncRepository repository,
        ObjectMatchingRule rule,
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectType objectType,
        int? joinedToOtherThanTypeId = null)
    {
        using var span = JIM.Application.Diagnostics.Diagnostics.Sync.StartSpan("BuildExpressionMatchIndex");
        var expression = rule.Sources[0].Expression;
        var attributeIds = ExpressionInputResolver.ResolveCached(expression)
            .Where(input => input.Source == ExpressionInputSource.ConnectedSystem)
            .Select(input => objectType.Attributes.FirstOrDefault(a => string.Equals(a.Name, input.AttributeName, StringComparison.OrdinalIgnoreCase)))
            .Where(attribute => attribute != null)
            .Select(attribute => attribute!.Id)
            .Distinct()
            .ToList();

        var index = new ExpressionMatchValueIndex(rule.CaseSensitive);
        var objectCount = 0;
        var population = joinedToOtherThanTypeId is { } typeId
            ? repository.StreamConnectedSystemObjectValuesJoinedToOtherTypes(connectedSystem.Id, objectType.Id, attributeIds, typeId)
            : repository.StreamUnjoinedConnectedSystemObjectValues(connectedSystem.Id, objectType.Id, attributeIds);
        await foreach (var (id, values) in population)
        {
            objectCount++;
            MatchValueResolution resolution;
            try
            {
                resolution = _matchValueResolver.Resolve(rule, values, objectType);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One object's fault must not stop every other object's lookup (#3327): that object's own join reports it, if
                // it reaches the rule, as it did before the index; here it is one that could not be worked out.
                Log.Debug(ex, "BuildExpressionMatchIndexAsync: Object Matching Rule {RuleId} threw for CSO {CsoId}", rule.Id, id);
                resolution = MatchValueResolution.Failed(ex.Message, rule.TargetMetaverseAttribute?.Type ?? AttributeDataType.NotSet, expression);
            }

            switch (resolution.Kind)
            {
                case MatchValueResolutionKind.Values:
                    foreach (var value in resolution.Values)
                        index.Add(value, id);
                    break;
                case MatchValueResolutionKind.Failed:
                    if (index.UncheckableCount < ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded)
                        Log.Warning("BuildExpressionMatchIndexAsync: Object Matching Rule {RuleId} could not be worked out for CSO {CsoId}: {Reason}",
                            rule.Id, id, resolution.FailureMessage);
                    index.MarkUncheckable(id, resolution.FailureMessage ?? "The expression could not be worked out.");
                    break;
            }
        }

        span.SetTag("objectCount", objectCount);
        span.SetTag("uncheckableCount", index.UncheckableCount);
        span.SetSuccess();
        Log.Information("BuildExpressionMatchIndexAsync: Object Matching Rule {RuleId} worked out for {ObjectCount} {Population} object(s) of type {TypeId} in Connected System {ConnectedSystemId}; {UncheckableCount} could not be worked out",
            rule.Id, objectCount, joinedToOtherThanTypeId == null ? "unjoined" : "joined", objectType.Id, connectedSystem.Id, index.UncheckableCount);
        return index;
    }

    /// <summary>
    /// Why an export matching rule cannot be worked out for any Metaverse Object, in the words the import side uses
    /// for the same fault, since the rule is the same rule.
    /// </summary>
    private MatchValueResolution DescribeExportFailure(ObjectMatchingRule rule, ExportMatchingValue resolved, ConnectedSystemObjectType objectType)
    {
        var targetType = rule.TargetMetaverseAttribute?.Type ?? AttributeDataType.NotSet;

        // The rule's shape is wrong whatever the object holds, so resolving it against no values reports the fault.
        var described = _matchValueResolver.Resolve(rule, [], objectType);
        if (described.Kind == MatchValueResolutionKind.Failed)
            return described;

        return MatchValueResolution.Failed(resolved.Outcome switch
        {
            ExportMatchingOutcome.NoConnectedSystemAttribute => "The rule's Connected System attribute is not set.",
            _ => $"The rule cannot be compared ({resolved.Outcome})."
        }, targetType, null);
    }

    /// <summary>
    /// The candidates an ambiguous export match lists on its Activity item (#2052), so the administrator can open each
    /// one rather than read a count: up to <see cref="ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded"/>,
    /// ordered by display name, each with the values it was found by.
    /// </summary>
    private static List<ActivityRunProfileExecutionItemMatchCandidate> DescribeCandidates(
        IEnumerable<ConnectedSystemObject> eligible,
        ConnectedSystem connectedSystem,
        ConnectedSystemObjectType objectType,
        ObjectMatchingRule rule,
        Func<Guid, string> matchedOn,
        int total)
    {
        var description = rule.DescribeComparison();
        return eligible
            .Take(ActivityRunProfileExecutionItemMatchCandidate.MaxRecorded)
            .Select(cso => (Cso: cso, Name: cso.NameOrId ?? cso.Id.ToString()))
            .OrderBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Cso.Id)
            .Select((candidate, ordinal) => new ActivityRunProfileExecutionItemMatchCandidate
            {
                CandidateKind = MatchCandidateKind.ConnectedSystemObject,
                CandidateId = candidate.Cso.Id,
                DisplayNameSnapshot = candidate.Name,
                TypeNameSnapshot = candidate.Cso.Type?.Name ?? objectType.Name,
                ConnectedSystemId = connectedSystem.Id,
                ConnectedSystemNameSnapshot = connectedSystem.Name,
                MatchedValue = matchedOn(candidate.Cso.Id),
                ObjectMatchingRuleId = rule.Id == 0 ? null : rule.Id,
                ObjectMatchingRuleDescriptionSnapshot = description,
                Ordinal = ordinal,
                CandidateTotal = total
            })
            .ToList();
    }

    private static string FormatValues(IEnumerable<object> values) =>
        string.Join(", ", values.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture)));

    #endregion
}
