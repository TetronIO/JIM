// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Interfaces;
using JIM.Application.Servers;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Staging;
using JIM.Models.Utility;
using Serilog;

namespace JIM.Application.Services;

/// <summary>
/// The next-contributor recall fallback core (#91, extracted for #1537): when a contribution to a Metaverse
/// Object attribute is withdrawn (a Connected System Object obsoletes, a still-joined winner withdraws its
/// value, or the contributing Synchronisation Rule is deleted), re-elect any surviving contributor for the
/// affected attributes so each attribute is handed to the next source rather than blanked. Surviving Connected
/// System Objects are re-flowed through the normal inbound attribute-flow gate; with the recalled values
/// already marked for removal, the gate elects the highest-priority survivor (lower-priority survivors lose
/// and write nothing). A no-op when a recalled attribute has no other contributor: it is then genuinely
/// cleared by the caller.
/// <para>
/// The recall's SCOPE (whose contribution is going, and who may take over) is an input
/// (<see cref="ContributorRecallScope"/>), so the same core serves the run-time obsoletion path in the worker
/// and the queued rule-deletion recall task, and future scopes (#809, #1549) plug in without forking it.
/// </para>
/// </summary>
public static class ContributorReElectionService
{
    /// <summary>
    /// Re-elects surviving contributors for the recalled attribute values of one Metaverse Object.
    /// Behaviour-preserving extraction of the worker's obsoletion re-election pass; see the class summary.
    /// </summary>
    /// <param name="mvo">The Metaverse Object whose attributes are being recalled (Type must be loaded).</param>
    /// <param name="recalledValues">The withdrawn attribute values, already marked for removal on the object.</param>
    /// <param name="scope">Whose contribution is being withdrawn, and who may take over.</param>
    /// <param name="priorityContext">The attribute priority contributor cache (#91), built from all Synchronisation Rules.</param>
    /// <param name="syncEngine">The synchronisation decision engine, for the inbound attribute re-flow.</param>
    /// <param name="syncRepository">The synchronisation repository, for survivor discovery and hydration.</param>
    /// <param name="isCsoInScopeForImportRule">The import-rule scoping gate; a survivor out of the rule's scope is never re-elected.</param>
    /// <param name="objectTypes">The caller's Connected System Object Type cache; each survivor's own type is
    /// appended per re-flow when absent. May be null only when no survivors need re-flowing.</param>
    /// <param name="expressionEvaluator">The evaluator for expression-based mappings.</param>
    /// <param name="resolvePendingGeneratedValues">Unique Value Generation (#242, Phase 2 work package H fix):
    /// called with <paramref name="mvo"/>, after every survivor has flowed, when a re-elected survivor's own
    /// mapping is a generated one and left a marker on <see cref="MetaverseObject.PendingGeneratedValues"/>
    /// rather than a resolved value (plan decision 6). A caller running inside a synchronisation (the worker's
    /// re-election paths, and Sync Preview's own dry-run resolver, work package J) supplies a resolver that
    /// generates the value inline through its own run-scoped Unique Value Generation context, with outcomes
    /// and errors, returning one (outcome type, attribute name, value) tuple per <c>Generated</c>
    /// result for this method to hand back to ITS OWN caller (see the return value below); the default (null,
    /// every other caller: Synchronisation Rule deletion recall, Synchronised Deprovisioning) clears the
    /// marker and logs instead, because none of those callers hold a run-scoped reservation set to resolve
    /// it through, and the generating Connected System's own next synchronisation will see its mapping as the
    /// winning contributor and generate the value then.</param>
    /// <param name="leaveSurvivorsAsFound">Sync Preview (#1899): true to put back, once the re-flow is done, what it
    /// changed on each survivor (its link to <paramref name="mvo"/>, and the values and type a hydration loaded). A
    /// preview's <paramref name="mvo"/> is its own working copy while the survivors are the repository's instances,
    /// change-tracked on the worker's context where configuration change previews run, so a survivor left bound to
    /// the copy lets the next save on that context discover the copy through it. The run passes false: binding the
    /// survivor to the page's one instance of the object is what it wants.</param>
    /// <param name="readJoinedObjects">Reads the Connected System Objects joined to a Metaverse Object; the single
    /// repository read when not given. A synchronisation run gives its page-batched <see cref="ReElectionSurvivorLookup"/>
    /// (#3059).</param>
    /// <returns>
    /// One (outcome type, attribute name, value) tuple per <c>Generated</c> result
    /// <paramref name="resolvePendingGeneratedValues"/> returned (work package J), for the caller to record as
    /// a <c>GeneratedValueAssigned</c> child outcome once it has built its own
    /// root outcome; empty whenever nothing was re-elected, no generated mapping was involved, or no resolver
    /// was supplied.
    /// </returns>
    public static async Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>> ReElectSurvivingContributorsAsync(
        MetaverseObject mvo,
        List<MetaverseObjectAttributeValue> recalledValues,
        ContributorRecallScope scope,
        AttributePriorityContext priorityContext,
        ISyncEngine syncEngine,
        ISyncRepository syncRepository,
        Func<ConnectedSystemObject, SyncRule, bool> isCsoInScopeForImportRule,
        IReadOnlyList<ConnectedSystemObjectType>? objectTypes,
        IExpressionEvaluator expressionEvaluator,
        Func<MetaverseObject, Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>>>? resolvePendingGeneratedValues = null,
        bool leaveSurvivorsAsFound = false,
        Func<Guid, Task<List<ConnectedSystemObject>>>? readJoinedObjects = null)
    {
        var outcomes = await ReElectCoreAsync(mvo, recalledValues, scope, priorityContext, syncEngine, syncRepository,
            isCsoInScopeForImportRule, objectTypes, expressionEvaluator, resolvePendingGeneratedValues, leaveSurvivorsAsFound,
            readJoinedObjects ?? syncRepository.GetConnectedSystemObjectsByMetaverseObjectIdAsync);

        // A Merge value (#3059) withdrawn by the leaver and re-added by a survivor never left the object: re-tag it in place,
        // so no value change reaches change history or export.
        SyncEngine.CollapseMergeRetags(mvo);
        return outcomes;
    }

    private static async Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>> ReElectCoreAsync(
        MetaverseObject mvo,
        List<MetaverseObjectAttributeValue> recalledValues,
        ContributorRecallScope scope,
        AttributePriorityContext priorityContext,
        ISyncEngine syncEngine,
        ISyncRepository syncRepository,
        Func<ConnectedSystemObject, SyncRule, bool> isCsoInScopeForImportRule,
        IReadOnlyList<ConnectedSystemObjectType>? objectTypes,
        IExpressionEvaluator expressionEvaluator,
        Func<MetaverseObject, Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>>>? resolvePendingGeneratedValues,
        bool leaveSurvivorsAsFound,
        Func<Guid, Task<List<ConnectedSystemObject>>> readJoinedObjects)
    {
        if (mvo.Type == null)
            return [];

        var reElectableAttributeIds = GetReElectableAttributeIds(mvo.Type.Id, recalledValues, scope, priorityContext);
        if (reElectableAttributeIds.Count == 0)
            return [];

        // Survivor discovery must query the repository, not the mvo.ConnectedSystemObjects navigation: the sync
        // page loads hydrate the Metaverse Object with Type and AttributeValues only, so on PostgreSQL that
        // navigation holds just the sibling CSOs EF happens to be tracking in this run (typically only the leaving
        // system's own page), and survivors joined via other Connected Systems are invisible, silently disabling
        // re-election. The in-memory test database auto-fixes the navigation up and masks this; only a
        // real-database run can catch a regression here.
        var joinedCsos = await readJoinedObjects(mvo.Id);
        var survivorsToReflow = SelectSurvivorsToReflow(mvo.Type.Id, reElectableAttributeIds, joinedCsos, scope, priorityContext);

        if (objectTypes == null)
            throw new MissingMemberException("objectTypes is null!");

        // Each survivor as it was found before its first re-flow (one contributing through two rules is met twice), for
        // a caller that must leave the survivors as it found them.
        var survivorsAsFound = leaveSurvivorsAsFound
            ? new Dictionary<Guid, (ConnectedSystemObject Survivor, MetaverseObject? MetaverseObject, ReferenceIndexedList<ConnectedSystemObjectAttributeValue> AttributeValues, ConnectedSystemObjectType Type)>()
            : null;
        try
        {
            foreach (var (survivor, rule) in survivorsToReflow)
            {
                survivorsAsFound?.TryAdd(survivor.Id, (survivor, survivor.MetaverseObject, survivor.AttributeValues, survivor.Type));

                // The discovery load does not eagerly fetch the survivor's object type or reference-value navigations;
                // load the full Connected System Object so the re-flow evaluates real values, can resolve the
                // survivor's type, and can resolve its reference attributes on PostgreSQL (the in-memory test database
                // auto-tracks navigations and would mask a missing load). A tracked survivor resolves to the same
                // instance, now fully hydrated.
                if (NeedsHydration(survivor))
                {
                    var loaded = await syncRepository.GetConnectedSystemObjectWithAttributeValuesAsync(survivor.ConnectedSystemId, survivor.Id);
                    if (loaded != null)
                    {
                        survivor.AttributeValues = loaded.AttributeValues;
                        survivor.Type ??= loaded.Type;
                    }
                }

                // The gate writes to the survivor's joined Metaverse Object; ensure the back-reference is the MVO
                // in hand. This overwrite is also what keeps the survivor's (possibly freshly reloaded) Type
                // navigation from carrying a stale or distinct Metaverse Object instance forward: pinning the
                // navigation back to `mvo` here is exactly the kind of same-page identity resolution
                // MetaverseObjectPageIdentityMap (#1612) centralises for the sync processors' own loads.
                survivor.MetaverseObject = mvo;

                // A survivor out of the rule's scope is not a legitimate contributor, so it must not be re-elected.
                if (!isCsoInScopeForImportRule(survivor, rule))
                    continue;

                // The survivor may belong to a different Connected System than the caller's cache covers, so its
                // Connected System Object Type may not be in objectTypes; include it so the engine can resolve the
                // survivor's type. Reference attributes are re-flowed too: unlike import-time flow (where a referenced
                // object may not exist yet, needing deferred passes), every object a surviving CSO references already
                // exists and is joined at recall time, so its references resolve in this single pass. This is the final
                // opportunity to resolve them in this operation, hence isFinalReferencePass (an unresolvable reference warns).
                var objectTypesForSurvivor = new List<ConnectedSystemObjectType>(objectTypes);
                if (objectTypesForSurvivor.All(t => t.Id != survivor.TypeId))
                    objectTypesForSurvivor.Add(ResolveSurvivorObjectType(survivor, rule));

                syncEngine.FlowInboundAttributes(survivor, rule, objectTypesForSurvivor, expressionEvaluator,
                    skipReferenceAttributes: false, onlyReferenceAttributes: false, isFinalReferencePass: true, priorityContext);
            }
        }
        finally
        {
            // The re-flow has staged everything it will on the Metaverse Object in hand; nothing below reads the survivors.
            foreach (var (survivor, metaverseObject, attributeValues, type) in survivorsAsFound?.Values.AsEnumerable() ?? [])
            {
                survivor.MetaverseObject = metaverseObject;
                survivor.AttributeValues = attributeValues;
                survivor.Type = type;
            }
        }

        // Unique Value Generation (#242, Phase 2 work package H fix): see resolvePendingGeneratedValues'
        // doc comment for why a leftover marker here is expected, not a defect, and why the default when no
        // resolver is supplied is to clear and log rather than throw.
        if (mvo.PendingGeneratedValues.Count > 0)
        {
            if (resolvePendingGeneratedValues != null)
                return await resolvePendingGeneratedValues(mvo);

            foreach (var pending in mvo.PendingGeneratedValues)
            {
                Log.Information(
                    "ReElectSurvivingContributorsAsync: a re-elected generated mapping for attribute {AttributeId} on " +
                    "Metaverse Object {MetaverseObjectId} was left unresolved (no run-scoped Unique Value Generation " +
                    "context here); Connected System {ContributedBySystemId}'s next synchronisation will generate the value.",
                    pending.AttributeId, mvo.Id, pending.ContributedBySystemId);
            }

            mvo.PendingGeneratedValues.Clear();
        }

        return [];
    }

    /// <summary>
    /// The survivor-scope pre-flight (#2336): whether re-electing surviving contributors for
    /// <paramref name="recalledValues"/> would meet a survivor whose scope for the contributing rule cannot be decided,
    /// and if so why. A caller runs it BEFORE it changes anything on the Metaverse Object (a Deletion Rule, a recall, a
    /// broken join), so an object it names can be left exactly as it was and errored as <c>ScopingCriterionFailed</c>,
    /// rather than half-changed and then failed by <see cref="ReElectSurvivingContributorsAsync"/> part way through
    /// (#2250: nothing acts on a guess).
    /// <para>
    /// It evaluates exactly the (survivor, rule) pairs re-election would, but only for rules whose scope can fail to
    /// evaluate (<see cref="ScopingEvaluationServer.CanFailToEvaluate"/>), so it costs nothing, not even a query, when no
    /// such rule contributes a recalled attribute: the usual case. It reads only. Every answer it reaches is recorded in
    /// <paramref name="survivorScopeAnswers"/>; give re-election <see cref="AnsweringFrom"/> over them, so it reuses these
    /// answers rather than evaluating the same criteria again (and cannot then meet an undecidable one).
    /// </para>
    /// </summary>
    /// <param name="mvo">The Metaverse Object whose attributes are about to be recalled (Type must be loaded).</param>
    /// <param name="recalledValues">The values about to be withdrawn.</param>
    /// <param name="scope">Whose contribution is being withdrawn, and who may take over.</param>
    /// <param name="priorityContext">The attribute priority contributor cache (#91).</param>
    /// <param name="syncRepository">The synchronisation repository, for survivor discovery and hydration.</param>
    /// <param name="isCsoInScopeForImportRule">The import-rule scoping gate re-election will use.</param>
    /// <param name="survivorScopeAnswers">Receives each decided answer, keyed by survivor and rule.</param>
    /// <returns>The first undecidable criterion met, or null when every relevant survivor's scope is decided.</returns>
    public static async Task<ScopingCriterionFailedException?> FindUndecidableSurvivorScopeAsync(
        MetaverseObject mvo,
        IReadOnlyCollection<MetaverseObjectAttributeValue> recalledValues,
        ContributorRecallScope scope,
        AttributePriorityContext priorityContext,
        ISyncRepository syncRepository,
        Func<ConnectedSystemObject, SyncRule, bool> isCsoInScopeForImportRule,
        IDictionary<(Guid CsoId, int SyncRuleId), bool> survivorScopeAnswers)
    {
        if (mvo.Type == null || recalledValues.Count == 0)
            return null;

        var objectTypeId = mvo.Type.Id;
        var reElectableAttributeIds = GetReElectableAttributeIds(objectTypeId, recalledValues, scope, priorityContext);
        var anyFallibleRule = reElectableAttributeIds
            .SelectMany(attributeId => priorityContext.GetContributors(objectTypeId, attributeId))
            .Any(c => c.SyncRule != null && scope.IsEligibleContributorRule(c.SyncRule) && ScopingEvaluationServer.CanFailToEvaluate(c.SyncRule));
        if (!anyFallibleRule)
            return null;

        var joinedCsos = await syncRepository.GetConnectedSystemObjectsByMetaverseObjectIdAsync(mvo.Id);
        var pairs = SelectSurvivorsToReflow(objectTypeId, reElectableAttributeIds, joinedCsos, scope, priorityContext)
            .Where(pair => ScopingEvaluationServer.CanFailToEvaluate(pair.Rule) && !survivorScopeAnswers.ContainsKey((pair.Cso.Id, pair.Rule.Id)))
            .ToList();

        // Each survivor as re-election will see it: the discovery load carries no values, so a survivor without them is
        // evaluated on its full load, which is only read here, never written back.
        var evaluatedSurvivors = new Dictionary<Guid, ConnectedSystemObject>();
        foreach (var (survivor, rule) in pairs)
        {
            if (!evaluatedSurvivors.TryGetValue(survivor.Id, out var evaluated))
            {
                evaluated = NeedsHydration(survivor)
                    ? await syncRepository.GetConnectedSystemObjectWithAttributeValuesAsync(survivor.ConnectedSystemId, survivor.Id) ?? survivor
                    : survivor;
                evaluatedSurvivors[survivor.Id] = evaluated;
            }

            try
            {
                survivorScopeAnswers[(survivor.Id, rule.Id)] = isCsoInScopeForImportRule(evaluated, rule);
            }
            catch (ScopingCriterionFailedException scopingEx)
            {
                return scopingEx;
            }
        }

        return null;
    }

    /// <summary>
    /// A scoping gate that answers from <paramref name="survivorScopeAnswers"/> where the pre-flight
    /// (<see cref="FindUndecidableSurvivorScopeAsync"/>) decided the pair, and asks
    /// <paramref name="isCsoInScopeForImportRule"/> otherwise.
    /// </summary>
    public static Func<ConnectedSystemObject, SyncRule, bool> AnsweringFrom(
        IReadOnlyDictionary<(Guid CsoId, int SyncRuleId), bool> survivorScopeAnswers,
        Func<ConnectedSystemObject, SyncRule, bool> isCsoInScopeForImportRule) =>
        (survivor, rule) => survivorScopeAnswers.TryGetValue((survivor.Id, rule.Id), out var decided)
            ? decided
            : isCsoInScopeForImportRule(survivor, rule);

    /// <summary>
    /// The recalled attributes a surviving contributor could take over: those the contributor cache holds a mapping for
    /// from an ELIGIBLE Synchronisation Rule under the recall scope. Counting contributors (&gt; 1) is not equivalent: when
    /// the withdrawn contribution's own mapping has been deleted or disabled (#1533) it is absent from the cache, so a
    /// sole surviving contributor counts as 1 yet must still be re-elected.
    /// </summary>
    private static List<int> GetReElectableAttributeIds(int objectTypeId, IEnumerable<MetaverseObjectAttributeValue> recalledValues,
        ContributorRecallScope scope, AttributePriorityContext priorityContext) =>
        recalledValues.Select(av => av.AttributeId).Distinct()
            .Where(id => priorityContext.GetContributors(objectTypeId, id)
                .Any(c => c.SyncRule != null && scope.IsEligibleContributorRule(c.SyncRule)))
            .ToList();

    /// <summary>
    /// The distinct (surviving Connected System Object, contributing rule) pairs to re-flow, highest priority first so the
    /// strongest surviving contributor is written first and the gate skips the rest. DistinctBy keeps each pair's first
    /// (highest-priority) occurrence, so the ordering guarantee survives the dedup. Shared by re-election and its
    /// pre-flight, so the pre-flight checks exactly the pairs re-election evaluates. A rule pairs only with objects of its
    /// own Object Type, as synchronisation applies it (#3080): another type holds none of the attributes its mappings read.
    /// </summary>
    private static List<(ConnectedSystemObject Cso, SyncRule Rule)> SelectSurvivorsToReflow(int objectTypeId,
        IEnumerable<int> reElectableAttributeIds, IReadOnlyCollection<ConnectedSystemObject> joinedCsos,
        ContributorRecallScope scope, AttributePriorityContext priorityContext) =>
        reElectableAttributeIds
            .SelectMany(attributeId => priorityContext.GetContributors(objectTypeId, attributeId)
                .Select(c => c.SyncRule)
                .Where(r => r != null && scope.IsEligibleContributorRule(r))
                .Select(r => r!)
                .SelectMany(rule => joinedCsos
                    .Where(c => c.ConnectedSystemId == rule.ConnectedSystemId &&
                                c.TypeId == rule.ConnectedSystemObjectTypeId &&
                                scope.IsEligibleSurvivor(c) &&
                                c.Status != ConnectedSystemObjectStatus.Obsolete)
                    .Select(survivor => (Cso: survivor, Rule: rule))))
            .DistinctBy(pair => (pair.Cso.Id, pair.Rule.Id))
            .ToList();

    /// <summary>
    /// The survivor's Connected System Object Type, carrying the attributes the re-flow looks each mapping's source up in:
    /// the contributing rule's own type, which the rules are loaded with, else the survivor's own
    /// <see cref="ConnectedSystemObject.Type"/>.
    /// </summary>
    /// <remarks>
    /// The survivor reads include the type but not its attributes, so a survivor's own type carries them only where a
    /// tracking context's identity fix-up joined it to the rules' instance. JIM.Web's context does not track, and the
    /// Connected System deletion preview runs there: every survivor's type came back empty, the re-flow found no source
    /// attribute and flowed nothing, and the preview reported as cleared every value the deletion then handed to a
    /// surviving contributor (#3080). A type with no attributes is refused rather than used, because re-electing from it
    /// silently clears what the survivor holds.
    /// </remarks>
    private static ConnectedSystemObjectType ResolveSurvivorObjectType(ConnectedSystemObject survivor, SyncRule rule)
    {
        var ruleType = rule.ConnectedSystemObjectType?.Id == survivor.TypeId ? rule.ConnectedSystemObjectType : null;
        return new[] { ruleType, survivor.Type }.FirstOrDefault(type => type is { Attributes.Count: > 0 })
            ?? throw new InvalidDataException(
                $"Connected System Object {survivor.Id} cannot be re-elected through Synchronisation Rule {rule.Id}: its Object Type " +
                $"{survivor.TypeId} was loaded without its attributes, so its values would not flow and the attributes it holds would be cleared.");
    }

    /// <summary>
    /// Whether a survivor from the discovery load lacks what re-flowing or scoping it reads: its object type, its values,
    /// or the navigations of its reference values.
    /// </summary>
    private static bool NeedsHydration(ConnectedSystemObject survivor) =>
        survivor.Type == null || survivor.AttributeValues.Count == 0 ||
        survivor.AttributeValues.Any(av => av.ReferenceValueId.HasValue && av.ReferenceValue == null);

    /// <summary>
    /// Identifies the attributes genuinely cleared by a set of pending Metaverse Object changes: a value was
    /// removed, no replacement value (nor asserted-null marker) was added, and no other value remains for the
    /// attribute (a multi-valued attribute shrinking is not a clear). An attribute that was already blank is not
    /// included. Callable before or after the pending changes are applied.
    /// </summary>
    /// <remarks>
    /// Whether a held value is among the removals is asked of every value of each attribute that lost one, so it is
    /// answered from a set of the removals keyed by reference, as the removals' own membership check is (the values do
    /// not override equality). Several callers hand over a list copied from the pending removals, and a list answers by
    /// scanning itself, so emptying a 50,000-member group cost its membership squared over two (#2666).
    /// </remarks>
    /// <param name="mvo">The Metaverse Object the changes apply to.</param>
    /// <param name="additions">The attribute values added this run.</param>
    /// <param name="removals">The attribute values removed this run.</param>
    public static HashSet<int> GetClearedAttributeIds(
        MetaverseObject mvo,
        IReadOnlyCollection<MetaverseObjectAttributeValue> additions,
        IReadOnlyCollection<MetaverseObjectAttributeValue> removals)
    {
        if (removals.Count == 0)
            return new HashSet<int>();

        var reAddedAttributeIds = additions.Select(av => av.AttributeId).ToHashSet();
        var clearedAttributeIds = removals
            .Select(av => av.AttributeId)
            .Where(attributeId => !reAddedAttributeIds.Contains(attributeId))
            .ToHashSet();
        if (clearedAttributeIds.Count == 0)
            return clearedAttributeIds;

        var removed = new HashSet<MetaverseObjectAttributeValue>(removals, ReferenceEqualityComparer.Instance);
        clearedAttributeIds.RemoveWhere(attributeId => mvo.AttributeValues.Any(av => av.AttributeId == attributeId && !removed.Contains(av)));
        return clearedAttributeIds;
    }
}
