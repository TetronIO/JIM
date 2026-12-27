// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Localisation;
using JIM.Application.Exceptions;
using JIM.Application.Expressions;
using JIM.Application.Interfaces;
using JIM.Application.Servers.Preview;
using JIM.Application.Services;
using JIM.Application.UniqueValues;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Exceptions;
using JIM.Models.Interfaces;
using JIM.Models.Logic;
using JIM.Models.Preview;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Transactional;
using Serilog;
using System.Runtime.CompilerServices;

namespace JIM.Application.Servers;

/// <summary>
/// Answers "what would happen if this object synchronised now?" without synchronising it (#288 plan
/// Phase 3): the per-object preview surface composing the inbound chain (scope, join or projection,
/// Attribute Flow) with the evaluation-only outbound path into a <see cref="SyncPreviewResult"/>,
/// persisting nothing and claiming nothing. Zero side effects is delivered as defence in depth (PRD
/// requirements 7 and 8): the engine verdicts are structurally pure; every read goes through a
/// <see cref="ReadOnlySyncRepositoryGuard"/> that throws on any write attempt; and the evaluation runs
/// inside a transaction that is unconditionally rolled back. Expected blocks (a missing object, an
/// ambiguous match, an attribute flow violation) return in <see cref="SyncPreviewResult.Errors"/> rather
/// than throwing (PRD requirement 5).
/// </summary>
public class SyncPreviewServer
{
    #region accessors
    private JimApplication Application { get; }
    private ISyncRepository SyncRepo { get; }
    private IExpressionEvaluator ExpressionEvaluator { get; }
    #endregion

    /// <summary>
    /// The pure decision engine, stateless and zero-dependency by design, so constructed inline as the
    /// other sync servers do.
    /// </summary>
    private readonly ISyncEngine _syncEngine = new SyncEngine();

    #region constructors
    internal SyncPreviewServer(JimApplication application, ISyncRepository syncRepository)
    {
        Application = application;
        SyncRepo = syncRepository;
        ExpressionEvaluator = new DynamicExpressoEvaluator();
    }
    #endregion

    #region public methods

    /// <summary>
    /// Previews what a synchronisation of one Metaverse Object would do now: the outbound decisions per
    /// export Synchronisation Rule, composed into the preview result with a speculative outcome tree.
    /// An MVO has no inbound chain, so <see cref="SyncPreviewResult.Inbound"/> is null.
    /// </summary>
    /// <param name="metaverseObjectId">The Metaverse Object to preview.</param>
    /// <param name="repositoryFactory">Optional factory for a preview-owned repository scope (its own
    /// DbContext), so the rolled-back transaction can never entangle a live run's context. When omitted,
    /// the ambient repository is used behind the guard.</param>
    public async Task<SyncPreviewResult> PreviewSyncForMvoAsync(
        Guid metaverseObjectId,
        Func<ISyncRepositoryScope>? repositoryFactory = null)
    {
        var result = new SyncPreviewResult();

        using var scope = repositoryFactory?.Invoke();
        var guardedRepository = new ReadOnlySyncRepositoryGuard(scope?.Repository ?? SyncRepo);
        var previewServer = new ExportEvaluationServer(Application, guardedRepository);
        await using var rollbackScope = await guardedRepository.BeginRollbackOnlyTransactionAsync();

        var mvo = (await guardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync([metaverseObjectId]))
            .SingleOrDefault();
        if (mvo == null)
        {
            result.Errors.Add(new SyncPreviewMessage
            {
                Code = SyncPreviewMessageCode.ObjectNotFound,
                LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewMetaverseObjectGone), metaverseObjectId.ToString())
            });
            return result;
        }

        var cache = await previewServer.BuildExportEvaluationCacheAsync();
        await previewServer.RefreshExportEvaluationCacheForPageAsync(cache, [metaverseObjectId]);

        OutboundPreviewResult outbound;
        try
        {
            outbound = await previewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([mvo], cache);
        }
        catch (ScopingCriterionFailedException ex)
        {
            // The run stops this object's exports with a ScopingCriterionFailed error rather than deciding its scope
            // (#2054): nothing is provisioned, updated or deprovisioned for it.
            result.Errors.Add(ScopingCriterionFailedMessage(ex, null));
            return result;
        }

        ComposeOutbound(result, outbound);
        BuildOutboundOutcomeNodes(result.OutcomeTree, outbound, BuildConnectedSystemNameLookup(cache));

        Log.Debug("PreviewSyncForMvoAsync: Previewed MVO {MvoId}: {EntryCount} outbound decision(s), {ErrorCount} error(s), {WarningCount} warning(s).",
            metaverseObjectId, outbound.Entries.Count, result.Errors.Count, result.Warnings.Count);
        return result;
    }

    /// <summary>
    /// Previews a set of Metaverse Objects in one pass, optionally against a proposed export Synchronisation Rule,
    /// building the shared export evaluation cache once for the whole set (#1437).
    /// </summary>
    /// <remarks>
    /// The outbound sibling of <see cref="PreviewSyncForCsosAsync"/>, and it exists for the same reason: a
    /// configuration change preview asks the same question of many objects, and the cache of export rules, target
    /// systems and system names is identical for every one of them.
    /// </remarks>
    /// <param name="metaverseObjectIds">The Metaverse Objects to preview.</param>
    /// <param name="proposedSyncRule">
    /// An unsaved export rule to evaluate in place of the stored rule of the same id. Substituted into the rule set
    /// the export evaluation cache is built from, so the whole outbound chain answers for the proposal; substituted
    /// by id and never added, exactly as the inbound path does.
    /// </param>
    /// <param name="cancellationToken">Honoured between objects; a cancelled preview stops rather than completing.</param>
    /// <param name="repositoryFactory">Optional factory for a preview-owned repository scope; see
    /// <see cref="PreviewSyncForMvoAsync"/>.</param>
    /// <param name="proposedRuleSet">
    /// A proposal about the rule SET rather than about one rule's contents: a rule that would start being
    /// evaluated, or stop. Takes precedence over <paramref name="proposedSyncRule"/>, which is the substitution
    /// case of the same idea. Needed because substitution alone cannot express the Enabled toggle (#1462): a
    /// disabled rule is not in the loaded set for a substitution to find, and a disabled stand-in substituted into
    /// it stays in the list, since nothing downstream of the load re-checks Enabled.
    /// </param>
    public async Task<Dictionary<Guid, SyncPreviewResult>> PreviewSyncForMvosAsync(
        IReadOnlyCollection<Guid> metaverseObjectIds,
        SyncRule? proposedSyncRule = null,
        CancellationToken cancellationToken = default,
        Func<ISyncRepositoryScope>? repositoryFactory = null,
        ProposedSyncRuleSet? proposedRuleSet = null)
    {
        var proposal = Proposal(proposedSyncRule, proposedRuleSet);
        ArgumentNullException.ThrowIfNull(metaverseObjectIds);

        var results = new Dictionary<Guid, SyncPreviewResult>();
        if (metaverseObjectIds.Count == 0)
            return results;

        using var scope = repositoryFactory?.Invoke();
        var guardedRepository = new ReadOnlySyncRepositoryGuard(scope?.Repository ?? SyncRepo);
        var previewServer = new ExportEvaluationServer(Application, guardedRepository);
        await using var rollbackScope = await guardedRepository.BeginRollbackOnlyTransactionAsync();

        var cache = await previewServer.BuildExportEvaluationCacheAsync(
            await LoadRulesForCacheAsync(guardedRepository, proposal));
        var systemNames = BuildConnectedSystemNameLookup(cache);

        var mvos = await guardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync([.. metaverseObjectIds]);
        if (mvos.Count == 0)
            return results;

        await previewServer.RefreshExportEvaluationCacheForPageAsync(cache, [.. mvos.Select(mvo => mvo.Id)]);

        foreach (var mvo in mvos)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = new SyncPreviewResult();
            var outbound = await previewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([mvo], cache);
            ComposeOutbound(result, outbound);
            BuildOutboundOutcomeNodes(result.OutcomeTree, outbound, systemNames);
            results[mvo.Id] = result;
        }

        Log.Debug("PreviewSyncForMvosAsync: Previewed {Count} Metaverse Object(s){Proposed}.",
            results.Count, proposal == null ? string.Empty : " against a proposed Synchronisation Rule");
        return results;
    }

    /// <summary>
    /// The Synchronisation Rules the export evaluation cache is built from, with a proposal substituted for the
    /// stored rule it edits. Null when there is no proposal, so the cache loads the rules itself as it always has.
    /// </summary>
    private static async Task<List<SyncRule>?> LoadRulesForCacheAsync(
        ISyncRepository guardedRepository,
        ProposedSyncRuleSet? proposal)
    {
        if (proposal == null)
            return null;

        var allSyncRules = await guardedRepository.GetAllSyncRulesAsync();
        Substitute(allSyncRules, proposal);
        return allSyncRules;
    }

    /// <summary>
    /// The object of the Connected System being synchronised that a Full Synchronisation preview row is about (#1530):
    /// what the run would do to that object is the whole chain the row is one consequence of, and its own preview shows
    /// it. A row about the synchronised object is that object; a row about an object in a target system is the
    /// synchronised object joined to the same Metaverse Object. Null where the row leads to no object of this system.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System the preview synchronises.</param>
    /// <param name="objectConnectedSystemId">The Connected System the row's object is in.</param>
    /// <param name="connectedSystemObjectId">The row's Connected System Object, if it names one.</param>
    /// <param name="metaverseObjectId">The row's Metaverse Object, if it names one.</param>
    public async Task<ConnectedSystemObject?> GetFullSynchronisationRowSubjectAsync(int connectedSystemId, int? objectConnectedSystemId,
        Guid? connectedSystemObjectId, Guid? metaverseObjectId)
    {
        if (objectConnectedSystemId == connectedSystemId && connectedSystemObjectId is { } ownObjectId)
            return await SyncRepo.GetConnectedSystemObjectAsync(connectedSystemId, ownObjectId);

        return metaverseObjectId is { } identityId
            ? await SyncRepo.GetConnectedSystemObjectByMetaverseObjectIdAsync(identityId, connectedSystemId)
            : null;
    }

    /// <summary>
    /// Previews what a synchronisation of one Connected System Object would do now: the inbound chain
    /// (scope, join or projection, Attribute Flow) followed by the outbound decisions the prospective
    /// Metaverse Object state would produce, composed into the preview result with a speculative outcome
    /// tree. The join is probed read-only and never claimed; a projection's Metaverse Object exists only
    /// in memory.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System holding the object.</param>
    /// <param name="connectedSystemObjectId">The Connected System Object to preview.</param>
    /// <param name="repositoryFactory">Optional factory for a preview-owned repository scope; see
    /// <see cref="PreviewSyncForMvoAsync"/>.</param>
    /// <param name="proposedSyncRule">
    /// An unsaved Synchronisation Rule to evaluate in place of the stored rule of the same id, so a configuration
    /// change preview can ask what a synchronisation would do AFTER a proposed edit rather than only what it would
    /// do now (#1436). The substitute is used exactly where the stored rule would have been, scope gate included,
    /// so the whole chain answers for the proposal rather than the adapter reimplementing any part of it.
    ///
    /// Substituted by id into the loaded set, never added to it: a rule that is disabled (and so absent) stays
    /// absent, because previewing a disabled rule's proposed scope as though the rule also became enabled would
    /// answer a question nobody asked.
    /// </param>
    /// <param name="proposedRuleSet">
    /// A proposal about the rule SET rather than about one rule's contents: a rule that would start being
    /// evaluated, or stop. Takes precedence over <paramref name="proposedSyncRule"/>, which is the substitution
    /// case of the same idea. Needed because substitution alone cannot express the Enabled toggle (#1462): a
    /// disabled rule is not in the loaded set for a substitution to find, and a disabled stand-in substituted into
    /// it stays in the list, since nothing downstream of the load re-checks Enabled.
    /// </param>
    public async Task<SyncPreviewResult> PreviewSyncForCsoAsync(
        int connectedSystemId,
        Guid connectedSystemObjectId,
        Func<ISyncRepositoryScope>? repositoryFactory = null,
        SyncRule? proposedSyncRule = null,
        ProposedSyncRuleSet? proposedRuleSet = null)
    {
        using var scope = repositoryFactory?.Invoke();
        var guardedRepository = new ReadOnlySyncRepositoryGuard(scope?.Repository ?? SyncRepo);
        var previewServer = new ExportEvaluationServer(Application, guardedRepository);
        await using var rollbackScope = await guardedRepository.BeginRollbackOnlyTransactionAsync();

        var cso = await guardedRepository.GetConnectedSystemObjectAsync(connectedSystemId, connectedSystemObjectId);
        if (cso == null)
        {
            var notFound = new SyncPreviewResult();
            notFound.Errors.Add(new SyncPreviewMessage
            {
                Code = SyncPreviewMessageCode.ObjectNotFound,
                LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewConnectedSystemObjectGone), connectedSystemObjectId.ToString(), connectedSystemId.ToString()),
                ConnectedSystemId = connectedSystemId
            });
            return notFound;
        }

        var context = await BuildCsoPreviewContextAsync(connectedSystemId, guardedRepository, previewServer,
            Proposal(proposedSyncRule, proposedRuleSet));
        var result = await PreviewCsoCoreAsync(cso, context, refreshCacheForWorkingMvo: true, asTheRunWould: true);
        await AddImportIncompleteRefusalAsync(result, connectedSystemId);
        return result;
    }

    /// <summary>
    /// Reports the real synchronisation's refusal when the Connected System is marked import incomplete (#2521, #2951),
    /// after the object has been evaluated, so the preview stays useful for diagnosis while nobody reads its outcome as
    /// what the run will do. A blocking error, because the run would not go ahead.
    /// </summary>
    private async Task AddImportIncompleteRefusalAsync(SyncPreviewResult result, int connectedSystemId)
    {
        var connectedSystem = await Application.ConnectedSystems.GetConnectedSystemCoreAsync(connectedSystemId);
        if (connectedSystem?.ImportIncompleteSince is null)
            return;

        connectedSystem.Partitions = [.. await Application.ConnectedSystems.GetConnectedSystemPartitionsAsync(connectedSystem)];
        result.Errors.Insert(0, new SyncPreviewMessage
        {
            Code = SyncPreviewMessageCode.ImportIncomplete,
            Detail = ImportCompleteness.DescribePreviewCaveat(connectedSystem),
            ConnectedSystemId = connectedSystemId
        });
    }

    /// <summary>
    /// Previews a set of Connected System Objects in one pass, optionally against a proposed Synchronisation Rule,
    /// building the shared evaluation context once for the whole set (#1436).
    /// </summary>
    /// <remarks>
    /// Exists because a configuration change preview asks the same question of many objects at once. Calling
    /// <see cref="PreviewSyncForCsoAsync"/> per object would rebuild the rules, the object types and the whole
    /// export evaluation cache each time, which is the expensive half of a single-object preview and is identical
    /// for every object in the set.
    /// </remarks>
    /// <param name="connectedSystemId">The Connected System holding the objects.</param>
    /// <param name="connectedSystemObjectIds">The objects to preview, in the order results are wanted.</param>
    /// <param name="proposedSyncRule">
    /// An unsaved rule to evaluate in place of the stored rule of the same id; see
    /// <see cref="PreviewSyncForCsoAsync"/>.
    /// </param>
    /// <param name="cancellationToken">Honoured between objects; a cancelled preview stops rather than completing.</param>
    /// <param name="repositoryFactory">Optional factory for a preview-owned repository scope; see
    /// <see cref="PreviewSyncForMvoAsync"/>.</param>
    /// <param name="proposedRuleSet">
    /// A proposal about the rule SET rather than about one rule's contents: a rule that would start being
    /// evaluated, or stop. Takes precedence over <paramref name="proposedSyncRule"/>, which is the substitution
    /// case of the same idea. Needed because substitution alone cannot express the Enabled toggle (#1462): a
    /// disabled rule is not in the loaded set for a substitution to find, and a disabled stand-in substituted into
    /// it stays in the list, since nothing downstream of the load re-checks Enabled.
    /// </param>
    public async Task<Dictionary<Guid, SyncPreviewResult>> PreviewSyncForCsosAsync(
        int connectedSystemId,
        IReadOnlyCollection<Guid> connectedSystemObjectIds,
        SyncRule? proposedSyncRule = null,
        CancellationToken cancellationToken = default,
        Func<ISyncRepositoryScope>? repositoryFactory = null,
        ProposedSyncRuleSet? proposedRuleSet = null)
    {
        ArgumentNullException.ThrowIfNull(connectedSystemObjectIds);

        var results = new Dictionary<Guid, SyncPreviewResult>();
        if (connectedSystemObjectIds.Count == 0)
            return results;

        using var scope = repositoryFactory?.Invoke();
        var guardedRepository = new ReadOnlySyncRepositoryGuard(scope?.Repository ?? SyncRepo);
        var previewServer = new ExportEvaluationServer(Application, guardedRepository);
        await using var rollbackScope = await guardedRepository.BeginRollbackOnlyTransactionAsync();

        var context = await BuildCsoPreviewContextAsync(connectedSystemId, guardedRepository, previewServer,
            Proposal(proposedSyncRule, proposedRuleSet));

        foreach (var connectedSystemObjectId in connectedSystemObjectIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var cso = await guardedRepository.GetConnectedSystemObjectAsync(connectedSystemId, connectedSystemObjectId);
            if (cso == null)
                continue;

            results[connectedSystemObjectId] = await PreviewCsoCoreAsync(cso, context, refreshCacheForWorkingMvo: true, asTheRunWould: false);
        }

        return results;
    }

    /// <summary>
    /// Previews what a full synchronisation of one Connected System would do now (#288 plan Phase 4, PRD
    /// decision D2): every object is classified into the whole-population count tier, a bounded number of
    /// full outcome trees is retained per category, and an explicit work budget (object cap and/or time)
    /// stops the walk with the truncation flagged, so a 100K+ system cannot run unbounded and cannot hold
    /// 100K trees in memory. Runs under the same defence-in-depth backstops as the single-object previews.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to preview.</param>
    /// <param name="options">The work budget and sampling bounds; defaults applied when omitted.</param>
    /// <param name="repositoryFactory">Optional factory for a preview-owned repository scope; see
    /// <see cref="PreviewSyncForMvoAsync"/>.</param>
    public async Task<FullSyncPreviewResult> PreviewFullSyncAsync(
        int connectedSystemId,
        FullSyncPreviewOptions? options = null,
        Func<ISyncRepositoryScope>? repositoryFactory = null)
    {
        options ??= new FullSyncPreviewOptions();
        var result = new FullSyncPreviewResult { ConnectedSystemId = connectedSystemId };
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var sampleCountsByCategory = new Dictionary<FullSyncPreviewCategory, int>();
        var bounds = new FullSyncPreviewStreamOptions
        {
            MaxObjects = options.MaxObjects,
            TimeBudget = options.TimeBudget,
            PageSize = options.PageSize
        };

        // One consumer of the stream (#1530): the count tier counts every item, and the sample tier keeps a bounded
        // number of full trees per category, so memory stays flat however large the population.
        await foreach (var item in StreamFullSyncPreviewAsync(connectedSystemId, bounds, repositoryFactory))
        {
            switch (item.Kind)
            {
                case FullSyncPreviewItemKind.Population:
                    result.TotalObjectCount = item.TotalObjectCount ?? 0;
                    break;

                case FullSyncPreviewItemKind.Refused:
                    result.Errors.AddRange(item.Preview!.Errors);
                    return result;

                case FullSyncPreviewItemKind.Obsolete:
                    result.ObsoleteObjectCount++;
                    AddOutboundToCounts(result.Counts, item.Preview!);
                    break;

                case FullSyncPreviewItemKind.Evaluated:
                    result.EvaluatedObjectCount++;
                    var category = item.Category!.Value;
                    AddToCounts(result.Counts, category, item.Preview!);
                    var retained = sampleCountsByCategory.GetValueOrDefault(category);
                    if (retained < options.SampleTreesPerCategory)
                    {
                        sampleCountsByCategory[category] = retained + 1;
                        result.Samples.Add(new FullSyncPreviewSample
                        {
                            Category = category,
                            ConnectedSystemObjectId = item.ConnectedSystemObjectId!.Value,
                            Preview = item.Preview!
                        });
                    }
                    break;

                case FullSyncPreviewItemKind.ExportScopeReview:
                    result.Counts.ExportScopeReviewed++;
                    AddOutboundToCounts(result.Counts, item.Preview!);
                    break;

                case FullSyncPreviewItemKind.Truncated:
                    result.Truncated = true;
                    result.TruncationReason = item.TruncationReason!.Value;
                    break;
            }
        }

        Log.Information("PreviewFullSyncAsync: Previewed Connected System {SystemId}: {Evaluated}/{Total} object(s) evaluated ({Obsolete} obsolete), " +
            "{Project} would project, {Join} would join, {Flow} attribute flow, {OutOfScope} out of scope, {NotConnected} not connected, {Blocked} blocked; " +
            "{Reviewed} Metaverse Object(s) export scope reviewed; " +
            "{Creates} creates, {Updates} updates, {Deletes} deletes proposed; truncated: {Truncated} ({Reason}); {Elapsed:0.0}s.",
            connectedSystemId, result.EvaluatedObjectCount, result.TotalObjectCount, result.ObsoleteObjectCount,
            result.Counts.WouldProject, result.Counts.WouldJoin, result.Counts.AttributeFlow, result.Counts.OutOfScope,
            result.Counts.NotConnected, result.Counts.BlockedByErrors, result.Counts.ExportScopeReviewed,
            result.Counts.ObjectsToCreate, result.Counts.ObjectsToUpdate, result.Counts.ObjectsToDelete,
            result.Truncated, result.TruncationReason, stopwatch.Elapsed.TotalSeconds);
        return result;
    }

    /// <summary>
    /// How many Connected System Objects a Full Synchronisation preview of the system would walk (#1530), read where the
    /// walk reads them.
    /// </summary>
    internal Task<int> GetFullSyncPopulationAsync(int connectedSystemId) => SyncRepo.GetConnectedSystemObjectCountAsync(connectedSystemId);

    /// <summary>
    /// Streams what a Full Synchronisation of one Connected System would do (#1530), one object at a time and in the
    /// order the synchronisation would meet them, so a caller can evaluate the whole population without holding it:
    /// the population first, then every Connected System Object (evaluated, or skipped as the run would skip it), then
    /// the export scope review the run drains after its own objects. Read-only throughout, under the same backstops as
    /// every other preview: a guarded repository and a rollback-only transaction that live as long as the enumeration.
    /// </summary>
    /// <param name="connectedSystemId">The Connected System to preview.</param>
    /// <param name="options">Optional bounds; by default none, and the whole population is evaluated.</param>
    /// <param name="repositoryFactory">Optional factory for a preview-owned repository scope; see
    /// <see cref="PreviewSyncForMvoAsync"/>. When omitted, the walk opens an isolated scope over the ambient repository
    /// rather than using it directly.</param>
    /// <param name="cancellationToken">Stops the walk between objects.</param>
    public async IAsyncEnumerable<FullSyncPreviewItem> StreamFullSyncPreviewAsync(
        int connectedSystemId,
        FullSyncPreviewStreamOptions? options = null,
        Func<ISyncRepositoryScope>? repositoryFactory = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        options ??= new FullSyncPreviewStreamOptions();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // On its own context unless the caller supplies one (#2598): the walk's pages hold their Metaverse Objects untracked
        // under tracked Connected System Objects, and a caller saving progress on the shared context between the items
        // it is handed would have EF attach them and write them back.
        using var scope = repositoryFactory?.Invoke() ?? SyncRepo.OpenIsolatedScope();
        var guardedRepository = new ReadOnlySyncRepositoryGuard(scope.Repository);
        var previewServer = new ExportEvaluationServer(Application, guardedRepository);
        await using var rollbackScope = await guardedRepository.BeginRollbackOnlyTransactionAsync();

        // A system with no objects is still previewed: its synchronisation walks nothing, but it drains the export
        // scope review all the same (below).
        var totalObjectCount = await guardedRepository.GetConnectedSystemObjectCountAsync(connectedSystemId);
        yield return new FullSyncPreviewItem { Kind = FullSyncPreviewItemKind.Population, TotalObjectCount = totalObjectCount };

        var context = await BuildCsoPreviewContextAsync(connectedSystemId, guardedRepository, previewServer);

        // The real run would refuse to start on a derived flow dependency cycle (#1750, decision 11) and process no
        // object, so the walk is not started either: one error naming the cycle, rather than every object blocked.
        var refusal = new SyncPreviewResult();
        if (AddDerivedFlowCycleError(refusal.Errors, context))
        {
            Log.Warning("StreamFullSyncPreviewAsync: Connected System {SystemId} was not previewed: the enabled derived Attribute Flows contain a dependency cycle.",
                connectedSystemId);
            yield return new FullSyncPreviewItem { Kind = FullSyncPreviewItemKind.Refused, Preview = refusal };
            yield break;
        }

        // Keyset pagination from the zero GUID, matching the sync processors' population walk.
        var afterId = Guid.Empty;
        var evaluated = 0;
        while (totalObjectCount > 0)
        {
            var page = await guardedRepository.GetConnectedSystemObjectsAsync(
                connectedSystemId, page: 1, pageSize: options.PageSize,
                knownTotalCount: totalObjectCount, afterId: afterId);
            if (page.Results.Count == 0)
                break;
            afterId = page.Results[^1].Id;

            // One outbound-cache refresh per page for the joined objects' Metaverse Objects, instead of
            // one per object inside the core. The same page-batched Connected System Object set also feeds
            // the out-of-scope destructive cascade's deletion-rule and downstream-deprovisioning reads
            // (#288 Phase 1 of the Sync Preview Surface plan): whichever of this page's joined objects turns
            // out to be out of scope finds its Metaverse Object's other joined objects already in memory,
            // rather than issuing its own read.
            var joinedMvoIds = page.Results
                .Where(c => c.MetaverseObjectId.HasValue)
                .Select(c => c.MetaverseObjectId!.Value)
                .ToList();
            context.MetaverseObjectsInCache.Clear();
            context.MetaverseObjectsInCache.UnionWith(joinedMvoIds);
            if (joinedMvoIds.Count > 0)
            {
                await previewServer.RefreshExportEvaluationCacheForPageAsync(context.Cache, joinedMvoIds);
                context.JoinedCsosByMvoIdForDeletion = await guardedRepository.GetConnectedSystemObjectsForMvoDeletionAsync(joinedMvoIds);
            }
            else
            {
                context.JoinedCsosByMvoIdForDeletion = null;
            }

            // The run tears a page's obsolete objects down before processing the rest of it (pass 1, then pass 2), so
            // they are met first; the sort is stable, so each group keeps the page's order.
            foreach (var cso in page.Results.OrderBy(c => c.Status == ConnectedSystemObjectStatus.Obsolete ? 0 : 1))
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Each bound is tested before the next object is evaluated, so none is evaluated past it, and a walk
                // that reached its bound on the last object is not reported as truncated.
                if (options.TimeBudget.HasValue && stopwatch.Elapsed >= options.TimeBudget.Value)
                {
                    yield return Truncation(FullSyncPreviewTruncationReason.TimeBudgetExhausted);
                    yield break;
                }
                if (options.MaxObjects.HasValue && evaluated >= options.MaxObjects.Value)
                {
                    yield return Truncation(FullSyncPreviewTruncationReason.ObjectCapReached);
                    yield break;
                }

                if (cso.Status == ConnectedSystemObjectStatus.Obsolete)
                {
                    var teardown = await PreviewObsoleteCsoAsync(cso, context, refreshCacheForWorkingMvo: false);
                    evaluated++;
                    yield return new FullSyncPreviewItem
                    {
                        Kind = FullSyncPreviewItemKind.Obsolete,
                        ConnectedSystemObjectId = cso.Id,
                        DisplayName = cso.NameOrId,
                        ObjectTypeName = cso.Type?.Name,
                        Preview = teardown
                    };
                    continue;
                }
                var preview = await PreviewCsoCoreAsync(cso, context, refreshCacheForWorkingMvo: false, asTheRunWould: true);
                evaluated++;
                yield return new FullSyncPreviewItem
                {
                    Kind = FullSyncPreviewItemKind.Evaluated,
                    ConnectedSystemObjectId = cso.Id,
                    DisplayName = cso.NameOrId,
                    ObjectTypeName = cso.Type?.Name,
                    Category = Categorise(preview),
                    Preview = preview
                };
            }

            if (page.Results.Count < options.PageSize)
                break;
        }

        // The run drains the export scope review once its own objects are processed, so the preview does too.
        await foreach (var reviewed in StreamExportScopeReviewAsync(context, previewServer, guardedRepository, options, stopwatch, cancellationToken))
            yield return reviewed;
    }

    /// <summary>
    /// Puts the target accounts of a Metaverse Object an unjoined object would join in this walk into the page's outbound
    /// cache, as the run has them once the join is made. The page's cache is built from the objects already joined, so
    /// without this an account the identity already holds elsewhere (a badge another rule manages, the one a recall
    /// would clear) is invisible to the evaluation, which then proposes creating it afresh and recalls nothing. Merged
    /// in rather than reloaded, so the rest of the page's cache is kept.
    /// </summary>
    private static async Task EnsureMetaverseObjectInCacheAsync(ExportEvaluationServer previewServer, CsoPreviewContext context, Guid metaverseObjectId)
    {
        if (metaverseObjectId == Guid.Empty || !context.MetaverseObjectsInCache.Add(metaverseObjectId))
            return;

        await previewServer.MergeMetaverseObjectIntoExportEvaluationCacheAsync(context.Cache, metaverseObjectId);
    }

    private static FullSyncPreviewItem Truncation(FullSyncPreviewTruncationReason reason) =>
        new() { Kind = FullSyncPreviewItemKind.Truncated, TruncationReason = reason };

    #endregion

    #region private methods

    /// <summary>
    /// The export scope review (#892, #1925), previewed as the run drains it (<c>SyncTaskProcessorBase.
    /// ProcessScopeReviewPendingMetaverseObjectsAsync</c>): every Metaverse Object flagged <c>ScopeReviewPending</c>,
    /// whatever its type and wherever it is joined, evaluated for export scope against every target, with the attribute
    /// values a write outside synchronisation changed when it records any (#2615). An object the
    /// walk already reviewed is skipped, so its exports are proposed once; the run's second evaluation of it finds the
    /// first one's exports already staged and adds nothing.
    /// </summary>
    private async IAsyncEnumerable<FullSyncPreviewItem> StreamExportScopeReviewAsync(
        CsoPreviewContext context,
        ExportEvaluationServer previewServer,
        ISyncRepository guardedRepository,
        FullSyncPreviewStreamOptions options,
        System.Diagnostics.Stopwatch stopwatch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Read whole rather than in the run's batches: the run clears each batch's flags as it goes, which is how it
        // pages, and the preview clears nothing. The flagged set is what the review evaluates in full either way.
        var flaggedIds = (await guardedRepository.GetMetaverseObjectIdsWithScopeReviewPendingAsync(int.MaxValue))
            .Where(id => !context.ScopeReviewedMetaverseObjectIds.Contains(id))
            .ToList();

        // The attributes that exist, to read what each object records as changed outside synchronisation (#2615) as the run does.
        var existingAttributeIds = (await guardedRepository.GetMetaverseAttributeNamesAsync()).Keys;

        foreach (var batch in flaggedIds.Chunk(options.PageSize))
        {
            await previewServer.RefreshExportEvaluationCacheForPageAsync(context.Cache, batch.ToList());
            foreach (var mvo in await guardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync(batch))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (options.TimeBudget.HasValue && stopwatch.Elapsed >= options.TimeBudget.Value)
                {
                    yield return Truncation(FullSyncPreviewTruncationReason.TimeBudgetExhausted);
                    yield break;
                }

                var reviewed = new SyncPreviewResult();
                var unsynchronisedChanges = UnsynchronisedChangeEvaluation.Read(mvo, existingAttributeIds);
                ComposeOutbound(reviewed, await previewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([mvo], context.Cache,
                    synchronisationChanges: (unsynchronisedChanges.ChangedAttributes, unsynchronisedChanges.RemovedAttributes)));
                yield return new FullSyncPreviewItem
                {
                    Kind = FullSyncPreviewItemKind.ExportScopeReview,
                    MetaverseObjectId = mvo.Id,
                    MetaverseObjectTypeId = mvo.Type?.Id,
                    DisplayName = mvo.NameOrId,
                    ObjectTypeName = mvo.Type?.Name,
                    Preview = reviewed
                };
            }
        }
    }

    /// <summary>
    /// Builds the shared, read-only inputs one Connected System's CSO previews evaluate against: the
    /// enabled Synchronisation Rules, the object types, the outbound evaluation cache and the target
    /// system name lookup. Built once per single-object preview, and once for a whole full-system walk.
    /// </summary>
    private async Task<CsoPreviewContext> BuildCsoPreviewContextAsync(
        int connectedSystemId,
        ISyncRepository guardedRepository,
        ExportEvaluationServer previewServer,
        ProposedSyncRuleSet? proposal = null)
    {
        var syncRules = await guardedRepository.GetSyncRulesAsync(connectedSystemId, includeDisabled: false);
        Substitute(syncRules, proposal);

        // The Attribute Priority contributors, from EVERY rule across EVERY Connected System, exactly as the real
        // synchronisation builds them (#1441). Attribute ownership is a property of the whole configuration, not of
        // the system being previewed: the rule that owns an attribute is routinely one on another system, and a
        // context built from this system's rules alone would report that rule as no contributor at all.
        var allSyncRules = await guardedRepository.GetAllSyncRulesAsync();
        Substitute(allSyncRules, proposal);

        // Metaverse-Derived Attribute Flows (#1750, plan Phase 5): the run's dependency graph, built by the same factory
        // from the same all-systems rule set the worker builds it from (with any proposal substituted, so a
        // Configuration Change Preview evaluates the derived flows the proposal would leave), and attached to the
        // priority context exactly as the worker attaches it. A cycle refuses the whole run in the worker (decision 11), so here it is recorded on the context
        // and every preview built from it reports it as a blocking error instead of evaluating on a guessed order.
        DerivedFlowGraph? derivedFlowGraph = null;
        string? derivedFlowCycleMessage = null;
        try
        {
            derivedFlowGraph = DerivedFlowGraphFactory.Create(allSyncRules, []);
        }
        catch (DerivedFlowCycleException cycle)
        {
            derivedFlowCycleMessage = cycle.Message;
        }
        var priorityContext = new AttributePriorityContext(allSyncRules, honourNullAssertions: true, derivedFlowGraph);

        var objectTypes = await guardedRepository.GetObjectTypesAsync(connectedSystemId);
        var cache = await previewServer.BuildExportEvaluationCacheAsync();

        // Unique Value Generation (#242): one service and one dry-run options instance per preview, over the
        // SAME read-only guarded repository every other preview read uses, so an orchestration bug that
        // reaches for a write (there is exactly one: CommitAssignmentsAsync, which this preview never calls)
        // fails loudly rather than persisting. DryRun means ResolveAsync also never reserves a sequence block;
        // SequenceAllocator simulates it locally instead. A fresh UniqueValueReservationSet and a random owner
        // id keep this preview's candidates from ever being seen as claimed by a real run's reservations, and
        // ResolveAsync releases whatever it claims under that id before it returns, so nothing outlives the call.
        var uniqueValueGenerationServer = new UniqueValueGenerationServer(guardedRepository);
        var uniqueValueResolveOptions = new UniqueValueResolveOptions
        {
            DryRun = true,
            Reservations = new UniqueValueReservationSet(),
            // random-id: an in-memory reservation owner for a dry run; never a row's id
            ReservationOwnerId = Guid.NewGuid()
        };

        // Drift correction's inputs, exactly as the run builds them (SyncTaskProcessorBase.BuildDriftDetectionCache):
        // the export rules that enforce state on THIS Connected System, and the import mappings of every system, so a
        // value this system legitimately contributes is not read as drift (#1530).
        var driftExportRules = syncRules
            .Where(sr => sr.Enabled && sr.Direction == SyncRuleDirection.Export && sr.EnforceState && sr.ConnectedSystemId == connectedSystemId)
            .ToList();
        var importMappingCache = DriftDetectionService.BuildImportMappingCache(allSyncRules);

        // Generated Value Forms (#2023): the values built from each generated value, from the same rules and graph the
        // run builds them from (SyncTaskProcessorBase.BuildDriftDetectionCache), so the preview checks a candidate's
        // values with it exactly as the run does. The re-election path reads them through another system's rules.
        var generatedValueBuiltValues = GeneratedValueBuiltValues.Create(allSyncRules, derivedFlowGraph);
        var allImportRules = allSyncRules.Where(rule => rule.Direction == SyncRuleDirection.Import && rule.Enabled).ToList();

        // Which Object Matching Rules the run consults (#2176): the object type's own in simple mode, each import
        // Synchronisation Rule's in advanced mode. A system that cannot be read takes the default, simple mode.
        var matchingMode = await guardedRepository.GetObjectMatchingRuleModeAsync(connectedSystemId) ?? ObjectMatchingRuleMode.ConnectedSystem;

        return new CsoPreviewContext(connectedSystemId, previewServer, syncRules, objectTypes, cache,
            BuildConnectedSystemNameLookup(cache), guardedRepository, priorityContext,
            uniqueValueGenerationServer, uniqueValueResolveOptions, derivedFlowCycleMessage,
            driftExportRules, importMappingCache, generatedValueBuiltValues, allImportRules, matchingMode);
    }

    /// <summary>
    /// Swaps a proposed Synchronisation Rule in for the stored rule of the same id, in place.
    /// </summary>
    /// <remarks>
    /// Positional, so the rule keeps its place in the order the engine applies rules in, and never added: a rule
    /// that is disabled (and so absent) stays absent. Applied to the priority contributors as well as to the rules
    /// that flow, because a proposal that changes a mapping's Priority has to be resolved against the proposal's
    /// own priorities; resolving it against the stored ones would answer for a configuration that never existed.
    /// </remarks>
    /// <summary>
    /// The proposal to apply to a loaded rule set, from whichever of the two parameters the caller supplied.
    /// </summary>
    /// <remarks>
    /// A caller passing <c>proposedSyncRule</c> is asking for the substitution case of
    /// <see cref="ProposedSyncRuleSet"/>, so it is expressed as one rather than handled separately: the engine
    /// keeps a single notion of what a proposal is, and the two entry shapes cannot drift apart.
    /// </remarks>
    private static ProposedSyncRuleSet? Proposal(SyncRule? proposedSyncRule, ProposedSyncRuleSet? proposedRuleSet) =>
        proposedRuleSet ?? (proposedSyncRule == null ? null : ProposedSyncRuleSet.Substituting(proposedSyncRule));

    private static void Substitute(List<SyncRule> syncRules, ProposedSyncRuleSet? proposal) =>
        proposal?.Apply(syncRules);

    /// <summary>
    /// The per-object CSO preview core shared by <see cref="PreviewSyncForCsoAsync"/> and
    /// <see cref="PreviewFullSyncAsync"/>: the inbound chain evaluated read-only against the context's
    /// shared inputs, then the outbound chain over the prospective Metaverse Object state.
    /// </summary>
    /// <param name="cso">The Connected System Object to preview.</param>
    /// <param name="context">The shared read-only inputs for the object's Connected System.</param>
    /// <param name="refreshCacheForWorkingMvo">Whether to refresh the outbound cache for the working
    /// Metaverse Object before evaluating outbound. Single-object previews pass true; the full-system walk
    /// passes false, having refreshed the whole page's joined Metaverse Objects in one call.</param>
    /// <param name="asTheRunWould">
    /// True to answer what a synchronisation of this object would do (#1530): exports are evaluated only over what
    /// the object's own inbound evaluation changed (or, for an object flagged for export scope review, for scope
    /// alone), and drift is corrected only in this Connected System, where an export rule enforces state. False asks
    /// the state-assertion question instead (every difference between the Metaverse Object and every target), which
    /// the configuration change adapters ask of a baseline and a proposal so the difference between the two cancels
    /// whatever neither changes.
    /// </param>
    private async Task<SyncPreviewResult> PreviewCsoCoreAsync(
        ConnectedSystemObject cso,
        CsoPreviewContext context,
        bool refreshCacheForWorkingMvo,
        bool asTheRunWould)
    {
        try
        {
            return await PreviewCsoCoreUnguardedAsync(cso, context, refreshCacheForWorkingMvo, asTheRunWould);
        }
        catch (ScopingCriterionFailedException ex)
        {
            // A scope deeper in the chain could not be decided (a survivor's import scope, or an export rule's): the
            // run records a ScopingCriterionFailed error for the object rather than acting on a guess (#2054), so the
            // preview reports that error in place of an outcome.
            var failed = new SyncPreviewResult();
            failed.Errors.Add(ScopingCriterionFailedMessage(ex, context.ConnectedSystemId));
            return failed;
        }
    }

    private static SyncPreviewMessage ScopingCriterionFailedMessage(ScopingCriterionFailedException ex, int? connectedSystemId) => new()
    {
        Code = SyncPreviewMessageCode.ScopingCriterionFailed,
        Detail = ex.Message,
        ConnectedSystemId = connectedSystemId
    };

    private async Task<SyncPreviewResult> PreviewCsoCoreUnguardedAsync(
        ConnectedSystemObject cso,
        CsoPreviewContext context,
        bool refreshCacheForWorkingMvo,
        bool asTheRunWould)
    {
        var result = new SyncPreviewResult();
        var connectedSystemId = context.ConnectedSystemId;
        var guardedRepository = context.GuardedRepository;
        var previewServer = context.PreviewServer;
        var objectTypes = context.ObjectTypes;

        // A dependency cycle among the enabled derived flows (#1750) refuses the whole synchronisation before any
        // object is processed (decision 11), so nothing about this object can be previewed either.
        if (AddDerivedFlowCycleError(result.Errors, context))
            return result;

        var inbound = new SyncPreviewInboundSummary();
        result.Inbound = inbound;

        // The applicable import Synchronisation Rules, per the real processor's filter.
        var importRules = context.SyncRules
            .Where(sr => sr.Direction == SyncRuleDirection.Import && sr.ConnectedSystemObjectTypeId == cso.TypeId)
            .ToList();
        if (importRules.Count == 0)
        {
            // In simple mode the run joins an unjoined object through its type's own Object Matching Rules even when no
            // import rule applies (SyncTaskProcessorBase.AttemptJoinAsync's fallback; #2176): a target directory's
            // existing accounts join this way. Nothing flows in, and no export evaluation is queued unless the join moves a
            // connection criterion's scope (#2021), but the run checks the newly joined object for drift, as for any
            // object it leaves joined.
            if (!cso.MetaverseObjectId.HasValue && context.MatchingMode == ObjectMatchingRuleMode.ConnectedSystem)
            {
                var typeJoin = await ProbeForJoinAsync(cso, [], context, result);
                if (result.HasBlockingErrors)
                    return result;

                if (typeJoin?.MetaverseObject is { } typeMatchedMvo)
                {
                    RecordWouldJoin(inbound, typeJoin);
                    DescribeMetaverseObject(inbound, typeMatchedMvo);
                    var joinedRoot = new SyncOutcomeNode
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.Joined,
                        TargetEntityId = typeMatchedMvo.Id,
                        TargetEntityDescription = ObjectNaming.FirstPresent(typeMatchedMvo.Name)
                    };
                    CopyWouldJoinMatch(joinedRoot, inbound);
                    result.OutcomeTree.Add(joinedRoot);

                    // The join takes the place of an object waiting to be provisioned, as the run's does (#3318).
                    var typeJoinReplacedPendingProvisioning = await FindReplacedPendingProvisioningAsync(cso, typeMatchedMvo.Id, context);
                    AddReplacedPendingProvisioningNode(typeJoinReplacedPendingProvisioning, joinedRoot, context);

                    // Nothing flows in, but a join to an Object Type a connection criterion names can move an export
                    // rule's scope (#2021), and the run evaluates the object's exports for it, recording them under the
                    // Joined outcome. The join is made only in memory here, so it is recorded in the cache's connections.
                    if (asTheRunWould)
                    {
                        if (refreshCacheForWorkingMvo)
                            await previewServer.RefreshExportEvaluationCacheForPageAsync(context.Cache, [typeMatchedMvo.Id]);
                        else
                            await EnsureMetaverseObjectInCacheAsync(previewServer, context, typeMatchedMvo.Id);
                        ForgetReplacedPendingProvisioning(typeJoinReplacedPendingProvisioning, typeMatchedMvo.Id, context);
                        var movesConnectionScope = await previewServer.RecordJoinChangeInCacheAsync(context.Cache, typeMatchedMvo.Id, cso.TypeId, joined: true);
                        var coversAccount = await previewServer.RecordPreviewedAccountJoinAsync(context.Cache, cso, typeMatchedMvo.Id, ConnectedSystemObjectJoinMethod.InboundMatching);
                        var outboundForJoin = movesConnectionScope || coversAccount
                            ? await previewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync(
                                [CloneForPreview(typeMatchedMvo)], context.Cache, synchronisationChanges: ([], null))
                            : null;
                        if (outboundForJoin != null)
                            ComposeOutbound(result, outboundForJoin);

                        // The correction is worked out before the outbound nodes, as the run stages it before it evaluates
                        // exports: an Update for this object merges into the correction and is recorded by it alone.
                        var (driftedOnJoinCount, driftChangesOnJoin) = await ProposeDriftCorrectionsAsync(result, cso, CloneForPreview(typeMatchedMvo), context);
                        if (outboundForJoin != null)
                            BuildOutboundOutcomeNodes(joinedRoot.Children, outboundForJoin, context.SystemNames,
                                driftCorrection: driftedOnJoinCount > 0 ? (cso.Id, driftChangesOnJoin) : null);
                        AddDriftCorrectionRoot(result, driftedOnJoinCount);
                    }
                    return result;
                }
            }

            result.Warnings.Add(new SyncPreviewMessage
            {
                Code = SyncPreviewMessageCode.NoApplicableSyncRule,
                LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewNoImportRule)),
                ConnectedSystemId = connectedSystemId
            });

            // A target's joined object still gets its drift corrected (#1530): with no import rule nothing flows in
            // and no export evaluation is queued, but the run checks the object against what its enforcing export
            // rules say it should hold, which is a Full Synchronisation of a target's whole point.
            if (asTheRunWould && cso.MetaverseObjectId.HasValue && context.DriftExportRules.Count > 0)
            {
                var joinedMvo = (await guardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync([cso.MetaverseObjectId.Value]))
                    .SingleOrDefault();
                if (joinedMvo != null)
                {
                    inbound.AlreadyJoinedMetaverseObjectId = cso.MetaverseObjectId;
                    DescribeMetaverseObject(inbound, joinedMvo);
                    AddDriftCorrectionRoot(result, (await ProposeDriftCorrectionsAsync(result, cso, CloneForPreview(joinedMvo), context)).DriftedCount);
                }
            }
            return result;
        }

        // Scope is per rule (#1199): an unscoped rule is in scope; a CSO out of scope of every scoped rule
        // stops the chain exactly as the real processor's out-of-scope handling would.
        List<SyncRule> inScopeRules;
        try
        {
            inScopeRules = importRules
                .Where(sr => sr.ObjectScopingCriteriaGroups.Count == 0
                    || Application.ScopingEvaluation.IsCsoInScopeForImportRule(cso, sr))
                .ToList();
        }
        catch (ScopingCriterionFailedException ex)
        {
            // The run records a ScopingCriterionFailed error and leaves the object untouched (#2054), so nothing
            // after scoping happens either.
            result.Errors.Add(ScopingCriterionFailedMessage(ex, connectedSystemId));
            return result;
        }
        if (inScopeRules.Count == 0 && importRules.Any(sr => sr.ObjectScopingCriteriaGroups.Count > 0))
        {
            // The rules that lost the object decide, and Remain Joined wins (#2823), exactly as the run decides: from what
            // the joined Metaverse Object holds from this system and the rule that made the join.
            var lastScopeExit = await DecideLastScopeExitAsync(cso, importRules, guardedRepository);
            var outOfScopeAction = lastScopeExit.Action;
            // A join an export rule made stays (#2021): the action decides only what happens to the import rules' values.
            var joinKeptForExportRule = cso.MetaverseObjectId.HasValue && outOfScopeAction == InboundOutOfScopeAction.Disconnect
                && SyncEngine.IsJoinMadeByExportRule(cso);
            result.Warnings.Add(new SyncPreviewMessage
            {
                Code = SyncPreviewMessageCode.OutOfScope,
                LocalisedDetail = joinKeptForExportRule
                    ? JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewOutOfScopeJoinKept))
                    : JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewOutOfScopeAction), OutOfScopeActionName(outOfScopeAction)),
                ConnectedSystemId = connectedSystemId
            });

            // The destructive cascade (#288 Phase 1 of the Sync Preview Surface plan): a real synchronisation
            // does not stop at the warning above for a JOINED object whose out-of-scope action is Disconnect.
            // It disconnects the object, puts the Metaverse Object to its type's Deletion Rule, and when the
            // object dies, deprovisions every downstream joined Connected System Object. Mirror that so the
            // preview's tree matches what the run would record (SyncTaskProcessorBase.HandleCsoOutOfScopeAsync
            // is the reference). An object that is not joined has nothing to cascade; RemainJoined keeps the
            // join intact, so nothing downstream changes, and the tree states only the retained join (#1649).
            if (cso.MetaverseObjectId.HasValue && outOfScopeAction == InboundOutOfScopeAction.Disconnect)
                await BuildOutOfScopeCascadeAsync(result, cso, lastScopeExit.DecidingRule, context, refreshCacheForWorkingMvo, keepJoin: joinKeptForExportRule);
            else if (cso.MetaverseObjectId.HasValue && outOfScopeAction == InboundOutOfScopeAction.RemainJoined)
                await BuildRetainedJoinRootAsync(result, cso, lastScopeExit.DecidingRule, context);

            return result;
        }

        // Resolve the working Metaverse Object: the joined one, a read-only probed match (never claimed),
        // or a prospective in-memory projection. The working object is always the preview's own copy, so
        // Attribute Flow can mutate it without touching shared state.
        SyncRule? projectionSyncRule = null;
        MetaverseObject? workingMvo;
        var flaggedForScopeReview = false;
        // The object waiting to be provisioned a predicted join takes the place of (#3318), if any.
        ConnectedSystemObject? replacedPendingProvisioning = null;
        if (cso.MetaverseObjectId.HasValue)
        {
            inbound.AlreadyJoinedMetaverseObjectId = cso.MetaverseObjectId;
            var joinedMvo = (await guardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync([cso.MetaverseObjectId.Value]))
                .SingleOrDefault();
            if (joinedMvo == null)
            {
                result.Errors.Add(new SyncPreviewMessage
                {
                    Code = SyncPreviewMessageCode.ObjectNotFound,
                    LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewJoinedObjectNotLoaded), cso.MetaverseObjectId?.ToString() ?? string.Empty),
                    ConnectedSystemId = connectedSystemId
                });
                return result;
            }
            workingMvo = CloneForPreview(joinedMvo);
            flaggedForScopeReview = joinedMvo.ScopeReviewPending;
            DescribeMetaverseObject(inbound, joinedMvo);
            if (AddMetaverseObjectTypeConflict(result, inScopeRules, importRules, joinedMvo, connectedSystemId, joined: true))
                return result;
        }
        else
        {
            // The match a would-be join is made on (#2052), named on the inbound summary and on the Joined node.
            var joinMatch = await ProbeForJoinAsync(cso, inScopeRules, context, result);
            if (result.HasBlockingErrors)
                return result;

            if (joinMatch?.MetaverseObject is { } matchedMvo)
            {
                RecordWouldJoin(inbound, joinMatch);
                replacedPendingProvisioning = await FindReplacedPendingProvisioningAsync(cso, matchedMvo.Id, context);
                workingMvo = CloneForPreview(matchedMvo);
                flaggedForScopeReview = matchedMvo.ScopeReviewPending;
                DescribeMetaverseObject(inbound, matchedMvo);
            }
            else
            {
                var projectionDecision = _syncEngine.EvaluateProjection(cso, inScopeRules);
                if (projectionDecision.IsConflict)
                {
                    // The run reports a Projection Type Conflict and projects nothing (#2823).
                    result.Errors.Add(new SyncPreviewMessage
                    {
                        Code = SyncPreviewMessageCode.ProjectionTypeConflict,
                        Detail = SyncEngine.DescribeProjectionTypeConflict(projectionDecision.ConflictingRules, previewing: true),
                        ConnectedSystemId = connectedSystemId
                    });
                    return result;
                }

                if (!projectionDecision.ShouldProject)
                {
                    result.Warnings.Add(new SyncPreviewMessage
                    {
                        Code = SyncPreviewMessageCode.NoApplicableSyncRule,
                        LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewNoMatchNoProjection)),
                        ConnectedSystemId = connectedSystemId
                    });
                    return result;
                }

                projectionSyncRule = projectionDecision.ProjectionSyncRule;
                inbound.WouldProject = true;
                inbound.ProjectedMetaverseObjectTypeId = projectionDecision.MetaverseObjectType!.Id;
                inbound.ProjectedMetaverseObjectTypeName = projectionDecision.MetaverseObjectType.Name;
                workingMvo = new MetaverseObject { Type = projectionDecision.MetaverseObjectType };
            }
        }

        // Inbound Attribute Flow onto the working copy, in one pass (references included: for a single
        // object preview, every other object's join state already exists, so no deferred pass is needed).
        var flowErrors = new List<(int? SyncRuleId, string? SyncRuleName, AttributeFlowError Error)>();
        List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)> generatedValueOutcomes = [];
        var originalMetaverseObject = cso.MetaverseObject;
        var objectFailed = false;
        List<DepartedImportRule> departedRules = [];
        try
        {
            cso.MetaverseObject = workingMvo;

            // Rules the object has left while another still covers it (#2821), exactly as the run finds them: only for
            // an object already joined, and never where another object from this system shares the Metaverse Object.
            if (cso.MetaverseObjectId.HasValue)
            {
                departedRules = SyncEngine.GetDepartedImportRules(cso, importRules, inScopeRules);
                if (departedRules.Count > 0 &&
                    (await guardedRepository.GetJoinedConnectedSystemIdsByMetaverseObjectIdAsync(cso.MetaverseObjectId.Value))
                        .Count(id => id == cso.ConnectedSystemId) > 1)
                    departedRules = [];
            }

            if (departedRules.Count > 0)
                context.PriorityContext.BeginDisregardingIncumbents(departedRules.Select(rule => rule.SyncRuleId));
            foreach (var rule in inScopeRules)
            {
                try
                {
                    // isFinalReferencePass: nothing joins another object during a preview, so a reference to an unjoined
                    // object is final here, exactly as the run treats one it cannot resolve; it must not hold back removals.
                    foreach (var flowError in _syncEngine.FlowInboundAttributes(cso, rule, objectTypes, ExpressionEvaluator,
                        isFinalReferencePass: true, priorityContext: context.PriorityContext))
                        flowErrors.Add((rule.Id, rule.Name, flowError));
                }
                catch (SyncExpressionEvaluationException expressionEx)
                {
                    result.Errors.Add(new SyncPreviewMessage
                    {
                        Code = SyncPreviewMessageCode.ExpressionEvaluationError,
                        LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewExpressionFailed), expressionEx.Message),
                        SyncRuleId = rule.Id,
                        SyncRuleName = rule.Name,
                        ConnectedSystemId = connectedSystemId
                    });
                    objectFailed = true;
                    break;
                }
                catch (SyncExpressionMissingInputException missingInputEx)
                {
                    // Missing Input Behaviour "Fail the object": the real run records an ExpressionMissingInput error
                    // for the object and applies nothing, so the preview reports it as blocking, in the same words,
                    // rather than letting the exception escape the preview.
                    result.Errors.Add(new SyncPreviewMessage
                    {
                        Code = SyncPreviewMessageCode.ExpressionEvaluationError,
                        Detail = missingInputEx.DescribeForAdministrator(),
                        SyncRuleId = rule.Id,
                        SyncRuleName = rule.Name,
                        ConnectedSystemId = connectedSystemId,
                        AttributeName = missingInputEx.TargetAttributeName
                    });
                    objectFailed = true;
                    break;
                }
            }

            if (departedRules.Count > 0)
            {
                context.PriorityContext.EndDisregardingIncumbents();
                if (!objectFailed)
                    _syncEngine.WithdrawDepartedRuleContributions(cso, departedRules.Select(rule => rule.SyncRuleId).ToList());
            }

            // The orphaned-contribution recall and the withdrawal re-election (#1899), between the ordinary pass and the
            // derived levels exactly as the run takes them, because both change values a derived flow reads. A survivor
            // whose own Expression fails fails the object in the run (its object-level catch), so it does here too.
            // Inside the try because the recall reads the working copy through the object's link.
            List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)> reElectionOutcomes = [];
            if (!objectFailed)
            {
                try
                {
                    reElectionOutcomes = await RecallAndReElectForPreviewAsync(result, cso, workingMvo, context, asTheRunWould);
                }
                catch (SyncExpressionEvaluationException expressionEx)
                {
                    result.Errors.Add(new SyncPreviewMessage
                    {
                        Code = SyncPreviewMessageCode.ExpressionEvaluationError,
                        LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewExpressionFailedHandingOver), expressionEx.Message),
                        SyncRuleName = expressionEx.SyncRuleName,
                        ConnectedSystemId = connectedSystemId,
                        AttributeName = expressionEx.TargetAttributeName
                    });
                    objectFailed = true;
                }
                catch (SyncExpressionMissingInputException missingInputEx)
                {
                    result.Errors.Add(new SyncPreviewMessage
                    {
                        Code = SyncPreviewMessageCode.ExpressionEvaluationError,
                        Detail = missingInputEx.DescribeForAdministrator(),
                        SyncRuleName = missingInputEx.SyncRuleName,
                        ConnectedSystemId = connectedSystemId,
                        AttributeName = missingInputEx.TargetAttributeName
                    });
                    objectFailed = true;
                }
            }

            // Unique Value Generation (#242) and Metaverse-Derived Attribute Flows (#1750, plan Phase 5): the worker's
            // per-object level loop, read-only. Level 0 resolves the generations the ordinary pass recorded (dry run);
            // each derived level is then evaluated once and its generations resolved before the next level reads
            // them. Must run before the flows are captured immediately below, since the derived pass and
            // ApplyGeneratedValue stage their results the same way an ordinary Attribute Flow writer does (mirrors
            // the worker's own "before Count actual attribute changes" ordering). Inside the try because the derived
            // pass, like the ordinary one, reads the working copy through the object's link. A value the re-election
            // generated comes first, as the worker merges it.
            if (!objectFailed)
            {
                generatedValueOutcomes = [.. reElectionOutcomes, .. await ResolveGenerationsAndDerivedLevelsForPreviewAsync(
                    result, cso, workingMvo, inScopeRules, context, flowErrors)];
            }
        }
        finally
        {
            // The CSO instance may be shared (an in-memory repository hands out its stored instance);
            // the working object is the preview's alone, so the only mutation to undo is this link (and the priority
            // gate's disregard of departed rules, should anything escape between its beginning and its end).
            cso.MetaverseObject = originalMetaverseObject;
            context.PriorityContext.EndDisregardingIncumbents();
        }

        // The run fails an object whose inbound Expression throws, or whose input is missing under Fail the object, and
        // discards everything its synchronisation would have done (SyncTaskProcessorBase's object-level catch): nothing
        // projects, joins, flows or exports, and no further rule is evaluated. So the preview proposes the error alone.
        if (objectFailed)
        {
            result.Inbound = new SyncPreviewInboundSummary { AlreadyJoinedMetaverseObjectId = cso.MetaverseObjectId };
            return result;
        }

        foreach (var (syncRuleId, syncRuleName, flowError) in flowErrors)
        {
            var (code, detail) = DescribeFlowError(flowError);

            // Only the derived pass stamps the error with its hosting rule (#1750); named as the worker names it.
            if (flowError.SyncRuleName != null)
                detail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewDerivedFlowHost), detail, flowError.SyncRuleName);

            result.Errors.Add(new SyncPreviewMessage
            {
                Code = code,
                LocalisedDetail = detail,
                SyncRuleId = syncRuleId,
                SyncRuleName = syncRuleName,
                ConnectedSystemId = connectedSystemId,
                AttributeName = flowError.TargetAttributeName
            });
        }

        // Capture the flows before applying them, exactly as the real processor snapshots its change lists.
        foreach (var addition in workingMvo.PendingAttributeValueAdditions)
            inbound.AttributeFlowChanges.Add(BuildAttributeFlowChange(addition, isAddition: true));
        foreach (var removal in workingMvo.PendingAttributeValueRemovals)
            inbound.AttributeFlowChanges.Add(BuildAttributeFlowChange(removal, isAddition: false));
        var flowCount = inbound.AttributeFlowChanges.Count;

        // The change set the run's export evaluation is given (SyncTaskProcessorBase snapshots the same two lists
        // before applying them): additions then removals, and the removals on their own.
        var changedAttributes = workingMvo.PendingAttributeValueAdditions
            .Concat(workingMvo.PendingAttributeValueRemovals)
            .ToList();
        var removedAttributes = workingMvo.PendingAttributeValueRemovals.Count > 0
            ? workingMvo.PendingAttributeValueRemovals.ToHashSet()
            : null;

        // What the run's Detailed tracking counts from the same lists (#91): asserted nulls, which are the "Null is a value"
        // markers written into the additions, and attributes cleared with no contributor to take them over.
        var assertedNullCount = workingMvo.PendingAttributeValueAdditions.Count(av => av.NullValue);
        var clearedAttributeCount = ContributorReElectionService.GetClearedAttributeIds(
            workingMvo, workingMvo.PendingAttributeValueAdditions, workingMvo.PendingAttributeValueRemovals).Count;

        _syncEngine.ApplyPendingAttributeChanges(workingMvo);

        // A projection is named as Attribute Flow names it; there is nothing for it to be called before.
        if (inbound.WouldProject)
            DescribeMetaverseObject(inbound, workingMvo);

        // The outbound chain over the prospective Metaverse Object state, against the context's shared cache. As the
        // run would: exports are evaluated only when Attribute Flow changed the object (the run queues no export
        // evaluation otherwise), or for scope alone when the object is flagged for export scope review, which the run
        // drains in the same synchronisation.
        if (refreshCacheForWorkingMvo && workingMvo.Id != Guid.Empty)
            await previewServer.RefreshExportEvaluationCacheForPageAsync(context.Cache, [workingMvo.Id]);
        else if (inbound.WouldJoinMetaverseObjectId.HasValue)
            await EnsureMetaverseObjectInCacheAsync(previewServer, context, workingMvo.Id);
        if (asTheRunWould)
            ForgetReplacedPendingProvisioning(replacedPendingProvisioning, workingMvo.Id, context);

        // A join or projection to an Object Type a connection criterion names (#2021) can move an export rule's scope
        // with nothing flowing, and the run evaluates the object's exports for it. The join is made only in memory here,
        // so it is recorded in the cache's connections.
        var joinMovesConnectionScope = (inbound.WouldProject || inbound.WouldJoinMetaverseObjectId.HasValue) &&
            await previewServer.RecordJoinChangeInCacheAsync(context.Cache, workingMvo.Id, cso.TypeId, joined: true);

        // The same join to an Object Type an export rule writes to is evaluated too (#3170), so the rule covers the account
        // and sends it everything it writes. The account is joined only in memory, so it is put in front of the evaluation.
        var joinCoversAccount = asTheRunWould && (inbound.WouldProject || inbound.WouldJoinMetaverseObjectId.HasValue) &&
            await previewServer.RecordPreviewedAccountJoinAsync(context.Cache, cso, workingMvo.Id,
                inbound.WouldProject ? ConnectedSystemObjectJoinMethod.Projection : ConnectedSystemObjectJoinMethod.InboundMatching);

        OutboundPreviewResult outbound;
        if (!asTheRunWould)
            outbound = await previewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([workingMvo], context.Cache);
        else if (changedAttributes.Count > 0)
            outbound = await previewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([workingMvo], context.Cache,
                synchronisationChanges: (changedAttributes, removedAttributes));
        else if (flaggedForScopeReview || joinMovesConnectionScope || joinCoversAccount)
            outbound = await previewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([workingMvo], context.Cache,
                synchronisationChanges: ([], null));
        else
            outbound = new OutboundPreviewResult();
        if (asTheRunWould && flaggedForScopeReview)
            context.ScopeReviewedMetaverseObjectIds.Add(workingMvo.Id);
        ComposeOutbound(result, outbound);

        // Drift correction, as the run would: this object's own values, where an export rule to this Connected System
        // enforces state, against what the Metaverse Object says they should be.
        var (driftedAttributeCount, driftCorrectionChanges) = asTheRunWould
            ? await ProposeDriftCorrectionsAsync(result, cso, workingMvo, context)
            : (0, []);

        foreach (var rule in inScopeRules.Where(rule => result.AffectedSyncRules.All(r => r.Id != rule.Id)))
            result.AffectedSyncRules.Add(new SyncPreviewSyncRuleReference { Id = rule.Id, Name = rule.Name });

        // The speculative outcome tree, in the real tree's shape: a Projected/Joined/AttributeFlow root
        // when attributes would flow, an Attribute Flow child under Projected/Joined, and the outbound
        // outcomes beneath (mirroring the real processor's exportParent selection). A projection or join is a
        // change in its own right, so the run records its root even when nothing flows (the processor's lone
        // Projected or Joined outcome for an object with no attribute changes), and so must the preview.
        if (flowCount > 0 || inbound.WouldProject || inbound.WouldJoinMetaverseObjectId.HasValue)
        {
            var rootType = inbound.WouldProject ? ActivityRunProfileExecutionItemSyncOutcomeType.Projected
                : inbound.WouldJoinMetaverseObjectId.HasValue ? ActivityRunProfileExecutionItemSyncOutcomeType.Joined
                : ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow;
            var root = new SyncOutcomeNode
            {
                OutcomeType = rootType,
                TargetEntityId = workingMvo.Id != Guid.Empty ? workingMvo.Id : null,
                TargetEntityDescription = ObjectNaming.FirstPresent(workingMvo.Name),
                SyncRuleId = rootType == ActivityRunProfileExecutionItemSyncOutcomeType.Projected ? projectionSyncRule?.Id : null,
                SyncRuleName = rootType == ActivityRunProfileExecutionItemSyncOutcomeType.Projected ? projectionSyncRule?.Name : null
            };
            if (rootType == ActivityRunProfileExecutionItemSyncOutcomeType.Joined)
                CopyWouldJoinMatch(root, inbound);
            result.OutcomeTree.Add(root);

            // A rule the object left while another still covers it (#2821), first beneath the root, where the worker's
            // root builder records it: naming the rule, with the count of values it had contributed.
            foreach (var departed in departedRules)
            {
                root.Children.Add(new SyncOutcomeNode
                {
                    OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin,
                    TargetEntityId = root.TargetEntityId,
                    TargetEntityDescription = root.TargetEntityDescription,
                    DetailCount = departed.ContributedValueCount,
                    SyncRuleId = departed.SyncRuleId,
                    SyncRuleName = departed.SyncRuleName,
                    Ordinal = root.Children.Count
                });
            }

            // Unique Value Generation (#242): a GeneratedValueAssigned child per
            // resolved attribute, mirroring exactly where the worker records them: a child of the root
            // (alongside, not nested inside, the Attribute Flow child), never gated to a tracking level,
            // since a generated value is as much an audit signal in a preview as it is in a real run. Added
            // BEFORE the Attribute Flow child, because that is the order the worker records them in (its root
            // builder in SyncTaskProcessorBase adds the generated children first), and the fidelity pairing
            // compares sibling order.
            foreach (var (outcomeType, attributeName, value) in generatedValueOutcomes)
            {
                root.Children.Add(new SyncOutcomeNode
                {
                    OutcomeType = outcomeType,
                    TargetEntityId = root.TargetEntityId,
                    TargetEntityDescription = root.TargetEntityDescription,
                    DetailMessage = $"{attributeName}: {value}",
                    Ordinal = root.Children.Count
                });
            }

            // The object waiting to be provisioned the join takes the place of (#3318), after the generated values and before
            // the Attribute Flow child, as the worker's root builder records it.
            if (rootType == ActivityRunProfileExecutionItemSyncOutcomeType.Joined)
                AddReplacedPendingProvisioningNode(replacedPendingProvisioning, root, context);

            SyncOutcomeNode? attributeFlowChild = null;
            if (flowCount > 0
                && rootType is (ActivityRunProfileExecutionItemSyncOutcomeType.Projected
                    or ActivityRunProfileExecutionItemSyncOutcomeType.Joined))
            {
                attributeFlowChild = new SyncOutcomeNode
                {
                    OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow,
                    TargetEntityDescription = root.TargetEntityDescription,
                    DetailCount = flowCount,
                    Ordinal = root.Children.Count
                };
                root.Children.Add(attributeFlowChild);
            }

            // Detailed tracking's asserted nulls and no-contributor clears (#91), beneath the root after the Attribute
            // Flow child, in the order the worker's root builder adds them; the run's export outcomes come later.
            if (assertedNullCount > 0)
            {
                root.Children.Add(new SyncOutcomeNode
                {
                    OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.AssertedNull,
                    TargetEntityDescription = root.TargetEntityDescription,
                    DetailCount = assertedNullCount,
                    Ordinal = root.Children.Count
                });
            }

            if (clearedAttributeCount > 0)
            {
                root.Children.Add(new SyncOutcomeNode
                {
                    OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor,
                    TargetEntityDescription = root.TargetEntityDescription,
                    DetailCount = clearedAttributeCount,
                    Ordinal = root.Children.Count
                });
            }

            // The outbound outcomes nest under the Attribute Flow child where there is one, because what
            // is exported is caused by what flowed in. Fidelity (PRD requirement 9, the paired test)
            // mirrors what a real run RECORDS rather than what its comments intend, so this line follows
            // the real builder in SyncTaskProcessorBase; keep the two moving together (#1428).
            BuildOutboundOutcomeNodes(attributeFlowChild?.Children ?? root.Children, outbound, context.SystemNames, rootSiblings: result.OutcomeTree,
                driftCorrection: driftedAttributeCount > 0 ? (cso.Id, driftCorrectionChanges) : null);
        }
        else
        {
            // A scope exit that moved only provenance (#2821): the covering rules wrote the very values the departed
            // rule held, so nothing flowed, but the run still records the exit as an item of its own, a retained-join
            // root naming the first rule the object left with any further one beneath it.
            if (departedRules.Count > 0)
            {
                var scopeExitRoot = new SyncOutcomeNode
                {
                    OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin,
                    TargetEntityId = workingMvo.Id != Guid.Empty ? workingMvo.Id : null,
                    TargetEntityDescription = ObjectNaming.FirstPresent(workingMvo.Name),
                    DetailCount = departedRules[0].ContributedValueCount,
                    SyncRuleId = departedRules[0].SyncRuleId,
                    SyncRuleName = departedRules[0].SyncRuleName,
                    Ordinal = result.OutcomeTree.Count
                };
                foreach (var departed in departedRules.Skip(1))
                {
                    scopeExitRoot.Children.Add(new SyncOutcomeNode
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin,
                        TargetEntityId = scopeExitRoot.TargetEntityId,
                        TargetEntityDescription = scopeExitRoot.TargetEntityDescription,
                        DetailCount = departed.ContributedValueCount,
                        SyncRuleId = departed.SyncRuleId,
                        SyncRuleName = departed.SyncRuleName,
                        Ordinal = scopeExitRoot.Children.Count
                    });
                }
                result.OutcomeTree.Add(scopeExitRoot);
            }

            BuildOutboundOutcomeNodes(result.OutcomeTree, outbound, context.SystemNames,
                driftCorrection: driftedAttributeCount > 0 ? (cso.Id, driftCorrectionChanges) : null);
        }

        AddDriftCorrectionRoot(result, driftedAttributeCount);

        Log.Debug("PreviewCsoCoreAsync: Previewed CSO {CsoId} in system {SystemId}: {FlowCount} inbound flow(s), {EntryCount} outbound decision(s), {DriftCount} drifted attribute(s), {ErrorCount} error(s), {WarningCount} warning(s).",
            cso.Id, connectedSystemId, flowCount, outbound.Entries.Count, driftedAttributeCount, result.Errors.Count, result.Warnings.Count);
        return result;
    }

    /// <summary>
    /// The run records a drift correction on an execution item of its own, as a root outcome counting the drifted
    /// attributes, so the preview proposes it as a root of its own.
    /// </summary>
    private static void AddDriftCorrectionRoot(SyncPreviewResult result, int driftedAttributeCount)
    {
        if (driftedAttributeCount == 0)
            return;

        // Shaped as the run shapes it (SyncTaskProcessorBase.EvaluateDriftAndEnforceState): the count alone.
        result.OutcomeTree.Add(new SyncOutcomeNode
        {
            OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection,
            DetailCount = driftedAttributeCount,
            Ordinal = result.OutcomeTree.Count
        });
    }

    /// <summary>An Inbound Out-of-Scope Action named inside a sentence, as the product has always named it there.</summary>
    private static MessageArgument OutOfScopeActionName(InboundOutOfScopeAction action) => action switch
    {
        InboundOutOfScopeAction.Disconnect => JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.OutOfScopeActionDisconnect)),
        InboundOutOfScopeAction.RemainJoined => JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.OutOfScopeActionRemainJoined)),
        _ => action.ToString()
    };

    /// <summary>
    /// How the preview words an Attribute Flow error, matching the worker's own wording (DescribeAttributeFlowError). A
    /// ternary here once collapsed ExpressionMissingInput and GeneratedBaseNotSingleValue (Unique Value Generation, #242)
    /// into the same "a required input has no value" message; the latter is a different failure (the base Expression
    /// evaluated fine but returned more than one value), so it has its own accurate message.
    /// </summary>
    private static (SyncPreviewMessageCode Code, JimMessage Detail) DescribeFlowError(AttributeFlowError flowError) =>
        flowError.Kind switch
        {
            AttributeFlowErrorKind.MultiValuedToSingleValued => (
                SyncPreviewMessageCode.MultiValuedToSingleValuedFlow,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewFlowMultiValuedToSingle), flowError.SourceAttributeName ?? string.Empty, flowError.ValueCount.ToString(), flowError.TargetAttributeName)),
            AttributeFlowErrorKind.GeneratedBaseNotSingleValue => (
                SyncPreviewMessageCode.ExpressionEvaluationError,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewFlowBaseNotSingleValue), flowError.TargetAttributeName, flowError.Expression ?? string.Empty)),
            AttributeFlowErrorKind.ExpressionResultNotConvertible => (
                SyncPreviewMessageCode.ExpressionEvaluationError,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewFlowNotConvertible), flowError.TargetAttributeName, flowError.Value ?? string.Empty, flowError.TargetAttributeType?.ToString() ?? string.Empty, flowError.Expression ?? string.Empty)),
            AttributeFlowErrorKind.ExpressionResultMultiValued when flowError.SourceAttributeName != null => (
                SyncPreviewMessageCode.MultiValuedToSingleValuedFlow,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewFlowResultMultiValuedFromSource), flowError.SourceAttributeName ?? string.Empty, flowError.ValueCount.ToString(), flowError.TargetAttributeName, flowError.Expression ?? string.Empty, "Where, Join, Count, Min", "Max")),
            AttributeFlowErrorKind.DatesCollapseAtTargetResolution => (
                SyncPreviewMessageCode.DatesCollapseAtTargetResolution,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewFlowDatesCollapse), flowError.ValueCount.ToString(), flowError.TargetAttributeName, flowError.TargetValueCount.ToString(), flowError.TargetDateTimeResolution?.ToString() ?? string.Empty)),
            AttributeFlowErrorKind.CredentialAttributeTarget => (
                SyncPreviewMessageCode.CredentialAttributeNotExported,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewFlowCredentialTarget), flowError.TargetAttributeName)),
            AttributeFlowErrorKind.ExpressionResultMultiValued => (
                SyncPreviewMessageCode.MultiValuedToSingleValuedFlow,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewFlowResultMultiValued), flowError.TargetAttributeName, flowError.ValueCount.ToString(), flowError.Expression ?? string.Empty)),
            _ => (
                SyncPreviewMessageCode.ExpressionEvaluationError,
                JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewFlowNotEvaluated), flowError.TargetAttributeName))
        };

    /// <summary>
    /// Proposes the corrections the run's drift detection would stage for <paramref name="cso"/> (#1530), through the
    /// run's own detection (<see cref="DriftDetectionService.EvaluateDrift"/>, which stages nothing itself). A
    /// correction for an object the export evaluation already proposes an update for is folded into that update, as
    /// the run merges the two Pending Exports for one object. For an object holding a change until its Initial Password
    /// is delivered, no correction restating the held change is proposed, as the run stages none (#2039, #2501;
    /// <see cref="DriftDetectionService.DropCorrectionsRestatingHeldChanges"/>); nor for one holding a change an
    /// eventually consistent Connected System has not caught up with, inside the window its Connector declares (#3210).
    /// </summary>
    /// <returns>How many attributes the run would correct (zero when nothing enforces state in this Connected System), and the
    /// changes the correction carries.</returns>
    private async Task<(int DriftedCount, IReadOnlyList<PendingExportAttributeValueChange> Changes)> ProposeDriftCorrectionsAsync(SyncPreviewResult result, ConnectedSystemObject cso, MetaverseObject workingMvo,
        CsoPreviewContext context)
    {
        // Not only for an object already joined: the run evaluates drift for every object it leaves joined, the one
        // this synchronisation joins or projects included, against the Metaverse Object as Attribute Flow left it.
        if (context.DriftExportRules.Count == 0)
            return (0, []);

        DriftDetectionResult drift;
        try
        {
            // Every export rule writing to the account, enforcing or not, so an attribute two of them write is left as the
            // run leaves it (#2826).
            drift = Application.DriftDetection.EvaluateDrift(cso, workingMvo, context.DriftExportRules,
                context.ImportMappingCache, context.PriorityContext, context.UniqueValueResolveOptions, connections: context.Cache.Connections,
                coveringExportRules: [.. context.Cache.ExportRulesByMvoTypeId.Values.SelectMany(rules => rules)]);
        }
        catch (ScopingCriterionFailedException scopingEx)
        {
            // Several enforcing rules apply and one's scope could not be decided (#2820): the run corrects nothing and
            // records the failure, so the preview says the same.
            result.Errors.Add(new SyncPreviewMessage
            {
                Code = SyncPreviewMessageCode.ScopingCriterionFailed,
                LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewDriftNotChecked), scopingEx.Message),
                ConnectedSystemId = context.ConnectedSystemId
            });
            return (0, []);
        }
        catch (SyncExpressionEvaluationException expressionEx)
        {
            // The run records this against the object and stages no correction for it (#2180), so the preview reports it
            // the same way rather than letting the exception escape the preview.
            result.Errors.Add(new SyncPreviewMessage
            {
                Code = SyncPreviewMessageCode.ExpressionEvaluationError,
                LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewDriftNotChecked), JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewExpressionFailed), expressionEx.Message)),
                ConnectedSystemId = context.ConnectedSystemId,
                AttributeName = expressionEx.TargetAttributeName
            });
            return (0, []);
        }
        catch (SyncExpressionMissingInputException missingInputEx)
        {
            result.Errors.Add(new SyncPreviewMessage
            {
                Code = SyncPreviewMessageCode.ExpressionEvaluationError,
                LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewDriftNotChecked), missingInputEx.DescribeForAdministrator()),
                ConnectedSystemId = context.ConnectedSystemId,
                AttributeName = missingInputEx.TargetAttributeName
            });
            return (0, []);
        }

        // A mapping-level error leaves its attribute uncorrected, and the run records it against the object (#2180).
        result.Errors.AddRange(drift.AttributeFlowErrors.Select(flowError =>
        {
            var (code, detail) = DescribeFlowError(flowError);
            return new SyncPreviewMessage
            {
                Code = code,
                LocalisedDetail = detail,
                ConnectedSystemId = context.ConnectedSystemId,
                AttributeName = flowError.TargetAttributeName
            };
        }));

        // An attribute several rules covering the object write (#2826): the run leaves it uncorrected, corrects the rest,
        // and records the overlap once, however many of its paths find it.
        if (drift.RuleOverlap != null)
            AddExportRuleOverlapError(result, drift.RuleOverlap);

        if (!drift.HasDrift)
            return (0, []);

        // For an object holding a change until its Initial Password is delivered, the run stages no correction restating
        // the held change, and corrects everything else (#2501). Asked only once drift is found, so an object with nothing
        // to correct costs no lookup; the run's own per-page lookup reads the same partial index.
        // A connector-defined change awaiting Exchange is held the same way (#2021), and so is a change an eventually
        // consistent Connected System has not caught up with, inside the window its Connector declares (#3210); that
        // last is asked only when the Connector declares a window.
        var exportSettlingCutoff = context.Cache.GetExportSettlingCutoff(context.ConnectedSystemId);
        if (cso.Id != Guid.Empty &&
            ((await context.GuardedRepository.GetConnectedSystemObjectIdsAwaitingInitialPasswordAsync(context.ConnectedSystemId, [cso.Id])).Count > 0 ||
             (await context.GuardedRepository.GetConnectedSystemObjectIdsAwaitingExchangeAsync(context.ConnectedSystemId, [cso.Id])).Count > 0 ||
             (exportSettlingCutoff is { } cutoff &&
              (await context.GuardedRepository.GetConnectedSystemObjectIdsAwaitingConfirmationSinceAsync(context.ConnectedSystemId, [cso.Id], cutoff)).Count > 0)) &&
            await context.GuardedRepository.GetPendingExportLightweightByConnectedSystemObjectIdAsync(cso.Id) is { } heldPendingExport)
        {
            DriftDetectionService.DropCorrectionsRestatingHeldChanges(drift, heldPendingExport, exportSettlingCutoff,
                await ExportEvaluationServer.ReadMetaverseObjectsOfReferencesHeldForSettlingAsync(context.GuardedRepository,
                    heldPendingExport.AttributeValueChanges, exportSettlingCutoff,
                    drift.CorrectiveExports.SelectMany(correction => correction.AttributeValueChanges)));
            if (!drift.HasDrift)
                return (0, []);
        }

        // Detection stages each change by attribute id alone, which is all the run persists; the preview names the
        // attribute so it can be shown. The changes are fresh to this preview, so nothing shared is touched.
        var attributesById = context.ObjectTypes.SelectMany(t => t.Attributes).ToDictionary(a => a.Id);
        foreach (var change in drift.CorrectiveExports.SelectMany(pe => pe.AttributeValueChanges))
        {
            if (change.Attribute == null && attributesById.TryGetValue(change.AttributeId, out var attribute))
                change.Attribute = attribute;
        }

        // Which of the object's attributes are corrections, and from what, so a preview can state each one (#1530): the
        // value the object holds now, and what the correction writes.
        var correctiveChanges = drift.CorrectiveExports.SelectMany(pe => pe.AttributeValueChanges).ToList();
        result.DriftCorrections.AddRange(drift.DriftedAttributes.Select(drifted => new SyncPreviewDriftCorrection
        {
            AttributeId = drifted.Attribute.Id,
            AttributeName = drifted.Attribute.Name,
            CurrentValue = PreviewValueRenderer.Join(cso.AttributeValues
                .Where(value => value.AttributeId == drifted.Attribute.Id)
                .Select(value => value.ToStringNoName())),
            CorrectedValue = PreviewValueRenderer.Join(correctiveChanges
                .Where(change => change.AttributeId == drifted.Attribute.Id)
                .Select(PreviewValueRenderer.Render)),
            SyncRuleId = drifted.ExportRule.Id,
            SyncRuleName = drifted.ExportRule.Name
        }));

        foreach (var correction in drift.CorrectiveExports)
        {
            var proposed = result.Outbound.ProposedExports.Find(pe =>
                pe.ChangeType == PendingExportChangeType.Update && pe.ConnectedSystemObjectId == correction.ConnectedSystemObjectId);
            if (proposed == null)
            {
                result.Outbound.ProposedExports.Add(correction);
                continue;
            }

            proposed.AttributeValueChanges.AddRange(correction.AttributeValueChanges
                .Where(change => proposed.AttributeValueChanges.All(existing => existing.AttributeId != change.AttributeId)));
        }

        return (drift.DriftedAttributes.Count, correctiveChanges);
    }

    /// <summary>
    /// Records the context's derived flow dependency cycle (#1750), if it has one, as a blocking
    /// <see cref="SyncPreviewMessageCode.DerivedFlowCycle"/> error.
    /// </summary>
    /// <returns>True when there is a cycle, so the caller previews nothing further.</returns>
    private static bool AddDerivedFlowCycleError(List<SyncPreviewMessage> errors, CsoPreviewContext context)
    {
        if (context.DerivedFlowCycleMessage == null)
            return false;

        errors.Add(new SyncPreviewMessage
        {
            Code = SyncPreviewMessageCode.DerivedFlowCycle,
            LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewDerivedFlowCycle), context.DerivedFlowCycleMessage),
            ConnectedSystemId = context.ConnectedSystemId
        });
        return true;
    }

    /// <summary>
    /// The worker's per-object level loop (<c>SyncTaskProcessorBase.ResolveGenerationsAndDerivedLevelsAsync</c>;
    /// Metaverse-Derived Attribute Flows, #1750, plan Phase 5, FR 10 and FR 11), read-only: level 0 resolves the
    /// generation requests the ordinary pass recorded (dry run), then for each level 1 to the deepest level of the
    /// in-scope rules' Metaverse Object Types the engine evaluates that level's derived flows hosted on
    /// <paramref name="inScopeRules"/> (this Connected System's rules only, as in the real run), and any generation
    /// requests they recorded are resolved before the next level reads them. Each level is evaluated exactly once. With
    /// no derived flow graph (a cycle, reported on the context instead) only level 0 runs.
    /// </summary>
    /// <remarks>
    /// Mapping-level errors are appended to <paramref name="flowErrors"/> and reported with the ordinary pass's. A thrown
    /// derived expression error fails the object in the real run, so it is reported as a blocking error and no further
    /// level is evaluated. Nothing here writes: derived-input marks are collected and flushed only by the worker.
    /// </remarks>
    private async Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>> ResolveGenerationsAndDerivedLevelsForPreviewAsync(
        SyncPreviewResult result,
        ConnectedSystemObject cso,
        MetaverseObject workingMvo,
        List<SyncRule> inScopeRules,
        CsoPreviewContext context,
        List<(int? SyncRuleId, string? SyncRuleName, AttributeFlowError Error)> flowErrors)
    {
        var outcomes = new List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>();

        var graph = context.PriorityContext.DerivedFlowGraph;
        var maxLevel = graph == null || inScopeRules.Count == 0
            ? 0
            : inScopeRules
                .Select(rule => rule.MetaverseObjectTypeId)
                .Distinct()
                .Select(graph.MaxLevel)
                .Max();

        // Level 0 is the generations the ordinary pass recorded; each level after evaluates its derived flows first. A
        // generation checks the values built from each candidate (Generated Value Forms, #2023), so resolving one can
        // throw as a derived flow can, and fails the object the same way.
        for (var level = 0; level <= maxLevel; level++)
        {
            try
            {
                if (level > 0)
                {
                    foreach (var error in _syncEngine.EvaluateDerivedLevel(cso, level, inScopeRules, context.ObjectTypes, ExpressionEvaluator, context.PriorityContext))
                        flowErrors.Add((FindHostingRule(inScopeRules, error.SyncRuleName)?.Id, error.SyncRuleName, error));
                }

                outcomes.AddRange(await ResolvePendingGeneratedValuesForPreviewAsync(result, workingMvo, context, cso, inScopeRules, ownCsoId: cso.Id));
            }
            catch (SyncExpressionEvaluationException expressionEx)
            {
                result.Errors.Add(new SyncPreviewMessage
                {
                    Code = SyncPreviewMessageCode.ExpressionEvaluationError,
                    LocalisedDetail = DescribeDerivedHost(JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewExpressionFailed), expressionEx.Message), expressionEx.SyncRuleName),
                    SyncRuleId = FindHostingRule(inScopeRules, expressionEx.SyncRuleName)?.Id,
                    SyncRuleName = expressionEx.SyncRuleName,
                    ConnectedSystemId = context.ConnectedSystemId,
                    AttributeName = expressionEx.TargetAttributeName
                });
                workingMvo.PendingGeneratedValues.Clear();
                break;
            }
            catch (SyncExpressionMissingInputException missingInputEx)
            {
                result.Errors.Add(new SyncPreviewMessage
                {
                    Code = SyncPreviewMessageCode.ExpressionEvaluationError,
                    Detail = missingInputEx.DescribeForAdministrator(),
                    SyncRuleId = FindHostingRule(inScopeRules, missingInputEx.SyncRuleName)?.Id,
                    SyncRuleName = missingInputEx.SyncRuleName,
                    ConnectedSystemId = context.ConnectedSystemId,
                    AttributeName = missingInputEx.TargetAttributeName
                });
                workingMvo.PendingGeneratedValues.Clear();
                break;
            }
        }

        return outcomes;

        static JimMessage DescribeDerivedHost(JimMessage message, string? syncRuleName) =>
            syncRuleName == null ? message : JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewDerivedFlowHost), message, syncRuleName);
    }

    /// <summary>
    /// The two steps the run takes on a joined object between the ordinary pass and the derived levels
    /// (<c>SyncTaskProcessorBase.ProcessMetaverseObjectChangesAsync</c>, #1899), in its order, on the preview's working
    /// copy: the orphaned-contribution recall stages the removal of a value this system contributed through an
    /// Attribute Flow mapping that no longer exists (#1533), then the withdrawal re-election hands every attribute the
    /// ordinary pass or the recall cleared to the next surviving contributor (#91), or leaves it cleared.
    /// </summary>
    /// <remarks>
    /// The recall is made only as the run would. The configuration change previews ask the other question of a baseline
    /// and a proposal, and a proposal removing a mapping would recall its values on one side only, which those previews
    /// deliberately leave to the synchronisation that recalls them rather than count against the save; nor can a proposal carry
    /// the keep-the-values choice that severs the provenance the recall reads (<c>SyncRuleAttributeFlowPreviewAdapter</c>).
    /// The re-election follows whatever the ordinary pass withdrew on either path, because it is the same
    /// synchronisation's answer to the same change. Survivors are re-flowed against the working copy and left as they
    /// were found, so nothing shared is touched.
    /// </remarks>
    /// <param name="result">The preview result, for a generation a re-elected survivor's mapping would fail.</param>
    /// <param name="cso">The previewed object, linked to <paramref name="workingMvo"/> for the call.</param>
    /// <param name="workingMvo">The preview's working copy, carrying the ordinary pass's staged changes.</param>
    /// <param name="context">The shared read-only inputs for the object's Connected System.</param>
    /// <param name="asTheRunWould">See <see cref="PreviewCsoCoreAsync"/>.</param>
    /// <returns>A Generated outcome per value a re-elected survivor's generated mapping resolved; usually empty.</returns>
    private async Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>> RecallAndReElectForPreviewAsync(
        SyncPreviewResult result,
        ConnectedSystemObject cso,
        MetaverseObject workingMvo,
        CsoPreviewContext context,
        bool asTheRunWould)
    {
        if (asTheRunWould)
            _syncEngine.RecallOrphanedContributions(cso, context.PriorityContext);

        if (workingMvo.PendingAttributeValueRemovals.Count == 0)
            return [];

        // Only a genuine clear is withdrawn: an attribute the pass replaced, or that keeps another value, has nothing to
        // hand over. An asserted null writes a marker into the additions, so it is never treated as cleared here.
        var clearedAttributeIds = ContributorReElectionService.GetClearedAttributeIds(
            workingMvo, workingMvo.PendingAttributeValueAdditions, workingMvo.PendingAttributeValueRemovals);
        var withdrawnValues = workingMvo.PendingAttributeValueRemovals
            .Where(av => clearedAttributeIds.Contains(av.AttributeId))
            .ToList();
        if (withdrawnValues.Count == 0)
            return [];

        // The run's scope for a withdrawal (SyncTaskProcessorBase.ReElectSurvivingContributorsAsync): the withdrawing
        // system is excluded, since its other enabled rules have already flowed in this pass, and a generation the
        // survivor's mapping needs is resolved for the object leaving the attribute, never the person's own account.
        return await ContributorReElectionService.ReElectSurvivingContributorsAsync(
            workingMvo,
            withdrawnValues,
            ContributorRecallScope.ForObsoletingConnectedSystemObject(cso),
            context.PriorityContext,
            _syncEngine,
            context.GuardedRepository,
            (survivor, rule) => Application.ScopingEvaluation.IsCsoInScopeForImportRule(survivor, rule),
            context.ObjectTypes,
            ExpressionEvaluator,
            resolvePendingGeneratedValues: resolvedMvo => ResolvePendingGeneratedValuesForPreviewAsync(result, resolvedMvo, context, disconnectingCsoId: cso.Id),
            leaveSurvivorsAsFound: true);
    }

    /// <summary>
    /// The in-scope rule a derived flow error names, or null when the name is absent or not unique among them (the
    /// message still carries the name).
    /// </summary>
    private static SyncRule? FindHostingRule(List<SyncRule> inScopeRules, string? syncRuleName)
    {
        if (syncRuleName == null)
            return null;

        var matches = inScopeRules.Where(rule => string.Equals(rule.Name, syncRuleName, StringComparison.Ordinal)).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>
    /// Unique Value Generation (#242): resolves <paramref name="workingMvo"/>'s pending generated values
    /// (recorded by <see cref="ISyncEngine.FlowInboundAttributes"/>'s inbound pass, just like a real run) into
    /// candidate values, applies each one through <see cref="ISyncEngine.ApplyGeneratedValue"/> so it appears
    /// in the preview's Attribute Flow changes exactly as a real value would, and always clears
    /// <see cref="MetaverseObject.PendingGeneratedValues"/>, mirroring the worker's own
    /// <c>SyncTaskProcessorBase.ResolvePendingGeneratedValuesAsync</c>.
    /// <para>
    /// Participating targets come from <paramref name="context"/>'s own outbound evaluation cache and feed
    /// only the generation-time collision gate, exactly as in the worker (<see cref="GeneratedValueParticipation"/>).
    /// </para>
    /// </summary>
    /// <param name="result">The preview result to add a <see cref="SyncPreviewMessageCode.GeneratedValueWouldFail"/>
    /// warning to for any request that would fail in the real run (Exhausted, NoBaseValue, WidthExceeded):
    /// unlike the other failure surfaces this method used to stay silent on, showing nothing
    /// where the real run would record an error understates what synchronising would do.</param>
    /// <param name="workingMvo">The preview's own working copy of the Metaverse Object.</param>
    /// <param name="context">The shared read-only inputs for the object's Connected System.</param>
    /// <param name="cso">The previewed object, linked to <paramref name="workingMvo"/>, whose rules recorded the requests;
    /// null on the re-election paths, where each request names the surviving account that recorded it.</param>
    /// <param name="inScopeRules">The rules whose derived flows build values from the generated value for
    /// <paramref name="cso"/>; null on the re-election paths, where they are the enabled import rules of the surviving
    /// account's own system.</param>
    /// <param name="ownCsoId">The previewed Connected System Object when it is joined to (or projects)
    /// <paramref name="workingMvo"/>: the person's own account for the connector-space gate, as in the worker.</param>
    /// <param name="disconnectingCsoId">The previewed Connected System Object when it is LEAVING
    /// <paramref name="workingMvo"/> (re-election after obsoletion): never the person's own account.</param>
    /// <returns>
    /// One (outcome type, attribute name, value) tuple per <c>Generated</c> result, for the
    /// caller to record as a <c>GeneratedValueAssigned</c> node in the speculative
    /// outcome tree; empty when nothing was generated.
    /// </returns>
    private async Task<List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>> ResolvePendingGeneratedValuesForPreviewAsync(
        SyncPreviewResult result, MetaverseObject workingMvo, CsoPreviewContext context, ConnectedSystemObject? cso = null,
        IReadOnlyList<SyncRule>? inScopeRules = null, Guid? ownCsoId = null, Guid? disconnectingCsoId = null)
    {
        var pending = workingMvo.PendingGeneratedValues.ToList();
        if (pending.Count == 0)
            return [];

        var forOutcomeTree = new List<(ActivityRunProfileExecutionItemSyncOutcomeType, string, string)>();
        var relinked = new List<(ConnectedSystemObject Source, MetaverseObject? MetaverseObject)>();
        try
        {
            var exportRules = context.Cache.ExportRulesByMvoTypeId.Values.SelectMany(rules => rules);
            var requests = new List<GenerationRequest>(pending.Count);
            var formSources = new List<IGeneratedValueFormSource?>(pending.Count);
            foreach (var p in pending)
            {
                var formSource = BuildGeneratedValueFormSourceForPreview(p, workingMvo, context, cso, inScopeRules, exportRules, relinked);
                formSources.Add(formSource);

                var participatingTargets = GeneratedValueParticipation.ComputeParticipatingTargets(p.Mapping, exportRules);
                var connectorSpaceAttributeIds = participatingTargets.Select(t => t.AttributeId).Distinct().ToList();

                requests.Add(new GenerationRequest
                {
                    Mode = GeneratedValueMode.Import,
                    MetaverseObjectId = workingMvo.Id == Guid.Empty ? null : workingMvo.Id,
                    MetaverseAttributeId = p.AttributeId,
                    Generation = p.Mapping.Generation!,
                    TargetType = p.Mapping.TargetMetaverseAttribute!.Type,
                    AttributeName = p.Mapping.TargetMetaverseAttribute!.Name,
                    BaseValue = p.BaseValue,
                    ConnectorSpaceAttributeIds = connectorSpaceAttributeIds,
                    OwnConnectedSystemObjectIds = ownCsoId.HasValue ? [ownCsoId.Value] : [],
                    DisconnectingConnectedSystemObjectId = disconnectingCsoId,
                    StickyOnly = p.BaseUnavailable,
                    FormSource = formSource
                });
            }

            var outcomes = await context.UniqueValueGenerationServer.ResolveAsync(requests, context.UniqueValueResolveOptions);

            for (var i = 0; i < outcomes.Count; i++)
            {
                var outcome = outcomes[i];
                var request = pending[i];
                var attributeName = request.Mapping.TargetMetaverseAttribute!.Name;

                // Generated Value Forms (#2023): candidates passed over because a value built from them was already held,
                // recorded where and as the run records them.
                forOutcomeTree.AddRange(GeneratedValueFormReporting.DescribeSkippedCandidates(outcome.SkippedCandidates)
                    .Select(skipped => (ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueCandidatesSkipped, attributeName, skipped)));

                switch (outcome.Kind)
                {
                    case GenerationOutcomeKind.Generated:
                        _syncEngine.ApplyGeneratedValue(workingMvo, request, outcome.Value, outcome.NumericValue);
                        forOutcomeTree.Add((ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueAssigned, attributeName, outcome.Value!));
                        await RecordGeneratedValueProbesAsync(result, request.Mapping, outcome.Value!, context, exportRules);
                        RecordGeneratedValueFormProbes(result, attributeName, formSources[i], outcome, context);
                        break;

                    case GenerationOutcomeKind.Sticky:
                        // Re-apply unconditionally, exactly as the worker does (generate once): a no-op when the
                        // object already holds the value; otherwise the winning generated mapping overwrites
                        // whatever another rule left behind, or a value cleared this pass.
                        _syncEngine.ApplyGeneratedValue(workingMvo, request, outcome.Value, outcome.NumericValue);
                        break;

                    case GenerationOutcomeKind.Waiting:
                        // Nothing to apply: any existing value stays. A value held back because a value built from it
                        // cannot be worked out yet is said, in the run's words, on the tree and as a warning, since the
                        // object may have nothing else to show (Generated Value Forms, #2023).
                        if (outcome.FormWaits.Count > 0)
                        {
                            var waitingFor = GeneratedValueFormReporting.DescribeWaits(outcome.FormWaits);
                            forOutcomeTree.Add((ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueWaiting, attributeName, waitingFor));
                            result.Warnings.Add(new SyncPreviewMessage
                            {
                                Code = SyncPreviewMessageCode.GeneratedValueWaiting,
                                LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewGeneratedValueWaiting), attributeName, waitingFor),
                                ConnectedSystemId = context.ConnectedSystemId,
                                AttributeName = attributeName
                            });
                        }
                        break;

                    case GenerationOutcomeKind.Exhausted:
                    case GenerationOutcomeKind.NoBaseValue:
                    case GenerationOutcomeKind.WidthExceeded:
                        // A generation that would fail in the real run must not simply show nothing (#242,
                        // Phase 2 work package J): the reservation and other-live-assignment gates are
                        // time-sensitive, so a preview cannot promise a real run would hit the exact same
                        // collision, but the failure kind and the attribute it concerns are worth surfacing
                        // as a warning rather than left silent.
                        result.Warnings.Add(new SyncPreviewMessage
                        {
                            Code = SyncPreviewMessageCode.GeneratedValueWouldFail,
                            LocalisedDetail = outcome.FailureMessage != null
                                ? JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.EnglishFromElsewhere), outcome.FailureMessage)
                                : JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.SyncPreviewGeneratedValueUnresolved)),
                            ConnectedSystemId = context.ConnectedSystemId,
                            AttributeName = request.Mapping.TargetMetaverseAttribute!.Name
                        });
                        break;
                }
            }
        }
        finally
        {
            // Always clear, on every exit path, exactly like the worker's own resolution method: a leftover
            // request here would carry into whatever else touches this working copy next.
            workingMvo.PendingGeneratedValues.Clear();

            foreach (var (source, metaverseObject) in relinked)
                source.MetaverseObject = metaverseObject;
        }

        return forOutcomeTree;
    }

    /// <summary>
    /// The form source for a generated value the preview is about to generate (Generated Value Forms, #2023), as the run
    /// builds it (<c>SyncTaskProcessorBase.BuildGeneratedValueFormSourceAsync</c>): the values built from it on its own
    /// Synchronisation Rule, worked out for each candidate by replaying the derived pass, and checked against JIM's own
    /// records. Each form keeps its probe targets, for the preview to say what the run would probe; a dry run never
    /// probes. Null when there are none to check, or when the request came from another object's rule.
    /// </summary>
    /// <param name="relinked">A surviving account the re-election path left as it found it is linked to
    /// <paramref name="workingMvo"/> for the call, as the run's is, and recorded here to be put back.</param>
    private IGeneratedValueFormSource? BuildGeneratedValueFormSourceForPreview(
        PendingGeneratedValue pending,
        MetaverseObject workingMvo,
        CsoPreviewContext context,
        ConnectedSystemObject? cso,
        IReadOnlyList<SyncRule>? inScopeRules,
        IEnumerable<SyncRule> exportRules,
        List<(ConnectedSystemObject Source, MetaverseObject? MetaverseObject)> relinked)
    {
        if (pending.BaseUnavailable)
            return null;

        var source = inScopeRules != null ? cso : pending.SourceConnectedSystemObject;
        if (source == null || pending.SourceConnectedSystemObjectId != source.Id)
            return null;

        var generationId = pending.Mapping.Generation!.Id;
        if (!context.FormsByGenerationId.TryGetValue(generationId, out var forms))
        {
            forms = GeneratedValueParticipation.DescribeForms(pending.Mapping, context.GeneratedValueBuiltValues, exportRules);
            context.FormsByGenerationId[generationId] = forms;
        }

        if (forms.Count == 0)
            return null;

        inScopeRules ??= context.AllImportRules
            .Where(rule => rule.ConnectedSystemId == source.ConnectedSystemId && rule.MetaverseObjectTypeId == workingMvo.Type?.Id)
            .ToList();

        if (!ReferenceEquals(source.MetaverseObject, workingMvo))
        {
            relinked.Add((source, source.MetaverseObject));
            source.MetaverseObject = workingMvo;
        }

        // Another system's account is of a type this preview does not otherwise load; it carries its own.
        IReadOnlyList<ConnectedSystemObjectType> objectTypes = source.Type != null && context.ObjectTypes.All(t => t.Id != source.TypeId)
            ? [.. context.ObjectTypes, source.Type]
            : context.ObjectTypes;

        return GeneratedValueFormSource.Create(_syncEngine, source, pending, forms, inScopeRules, objectTypes, ExpressionEvaluator, context.PriorityContext);
    }

    /// <summary>
    /// Records that the real synchronisation would probe for each value built from <paramref name="outcome"/>'s value
    /// (Generated Value Forms, #2023), naming the Connected Systems it would probe, as
    /// <see cref="RecordGeneratedValueProbesAsync"/> does for the generated value itself. The form source answers the
    /// candidate it already evaluated from its cache.
    /// </summary>
    private static void RecordGeneratedValueFormProbes(SyncPreviewResult result, string generatedAttributeName, IGeneratedValueFormSource? formSource, GenerationOutcome outcome, CsoPreviewContext context)
    {
        if (formSource == null)
            return;

        foreach (var check in formSource.Evaluate(outcome.Value!, outcome.NumericValue).Checks.Where(check => check.ProbeTargets.Count > 0))
        {
            var names = check.ProbeTargets
                .Select(target => context.SystemNames.GetValueOrDefault(target.ConnectedSystemId))
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (names.Count > 0)
            {
                result.GeneratedValueProbes.Add(new SyncPreviewGeneratedValueProbe
                {
                    AttributeName = check.Name,
                    Value = check.Value,
                    BuiltFromAttributeName = generatedAttributeName,
                    ConnectedSystemNames = names
                });
            }
        }
    }

    /// <summary>
    /// Records that the real synchronisation would probe for <paramref name="value"/> (#242, release 3), naming the
    /// Connected Systems it would probe, so the preview can say that it checked JIM's own records only. The preview
    /// itself never probes: it is a dry run. Computed from this preview's own export rules, through the same read
    /// model as the generated mapping's "Checked for availability in" panel.
    /// </summary>
    private async Task RecordGeneratedValueProbesAsync(SyncPreviewResult result, SyncRuleMapping mapping, string value, CsoPreviewContext context, IEnumerable<SyncRule> exportRules)
    {
        var generationId = mapping.Generation!.Id;
        if (!context.ProbedSystemNamesByGenerationId.TryGetValue(generationId, out var names))
        {
            var participants = await Application.ConnectedSystems.GetGeneratedValueParticipantsAsync(mapping, context.ConnectedSystemId, exportRules);
            names = participants
                .Where(p => p.Check == GeneratedValueParticipantCheck.JimRecordsAndProbe)
                .Select(p => p.ConnectedSystemName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
            context.ProbedSystemNamesByGenerationId[generationId] = names;
        }

        if (names.Count == 0)
            return;

        result.GeneratedValueProbes.Add(new SyncPreviewGeneratedValueProbe
        {
            AttributeName = mapping.TargetMetaverseAttribute!.Name,
            Value = value,
            ConnectedSystemNames = [.. names]
        });
    }

    /// <summary>
    /// The Connected System Objects joined to a Metaverse Object, for the out-of-scope cascade's
    /// deletion-rule and downstream-deprovisioning reads. Prefers the full-system walk's per-page
    /// prefetch (<see cref="CsoPreviewContext.JoinedCsosByMvoIdForDeletion"/>) when one was populated, so a
    /// page's out-of-scope objects cost one batched query rather than one each; falls back to a live
    /// per-object read for the single/few-object preview entry points, which have no page to batch across.
    /// </summary>
    private static async Task<List<ConnectedSystemObject>> GetJoinedCsosForDeletionAsync(CsoPreviewContext context, Guid mvoId)
    {
        if (context.JoinedCsosByMvoIdForDeletion != null)
            return context.JoinedCsosByMvoIdForDeletion.GetValueOrDefault(mvoId) ?? [];

        var joinedCsosByMvo = await context.GuardedRepository.GetConnectedSystemObjectsForMvoDeletionAsync([mvoId]);
        return joinedCsosByMvo.GetValueOrDefault(mvoId) ?? [];
    }

    /// <summary>
    /// The decision the run makes when a joined object leaves the last import rule covering it (#2823), worked out from
    /// the joined Metaverse Object as stored: what it holds from this system decides which rules lost the object. Read
    /// without changing anything: the object's own navigation is restored afterwards.
    /// </summary>
    private async Task<LastScopeExitDecision> DecideLastScopeExitAsync(
        ConnectedSystemObject cso,
        List<SyncRule> lostImportRules,
        ISyncRepository guardedRepository)
    {
        var originalMetaverseObject = cso.MetaverseObject;
        try
        {
            if (cso.MetaverseObject == null && cso.MetaverseObjectId.HasValue)
                cso.MetaverseObject = (await guardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync([cso.MetaverseObjectId.Value]))
                    .SingleOrDefault();
            return _syncEngine.DecideLastScopeExit(cso, lostImportRules);
        }
        finally
        {
            cso.MetaverseObject = originalMetaverseObject;
        }
    }

    /// <summary>
    /// The retained join (#1649): a JOINED object whose out-of-scope action is RemainJoined keeps its Metaverse
    /// Object join, so the real run records a single OutOfScopeRetainJoin root attributed to the scoping rule and
    /// nothing beneath it (nothing flows, nothing is recalled, nothing downstream changes). Mirrored here so the
    /// preview's tree has the same shape as the one the run records.
    /// </summary>
    /// <param name="result">The preview result to add the root to. The object's
    /// <see cref="SyncPreviewMessageCode.OutOfScope"/> warning has already been added by the caller.</param>
    /// <param name="cso">The Connected System Object falling out of scope. Must be joined
    /// (<see cref="ConnectedSystemObject.MetaverseObjectId"/> set); the caller checks this before calling.</param>
    /// <param name="scopingSyncRule">The rule whose Out-of-Scope Action decided (#2823), which the real run attributes the
    /// retained join to.</param>
    /// <param name="context">The shared read-only inputs for the object's Connected System.</param>
    private static async Task BuildRetainedJoinRootAsync(
        SyncPreviewResult result,
        ConnectedSystemObject cso,
        SyncRule? scopingSyncRule,
        CsoPreviewContext context)
    {
        var mvoId = cso.MetaverseObjectId!.Value;
        var joinedMvo = (await context.GuardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync([mvoId])).SingleOrDefault();

        result.OutcomeTree.Add(new SyncOutcomeNode
        {
            OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin,
            TargetEntityId = mvoId,
            TargetEntityDescription = ObjectNaming.FirstPresent(joinedMvo?.Name),
            SyncRuleId = scopingSyncRule?.Id,
            SyncRuleName = scopingSyncRule?.Name
        });
    }

    /// <summary>
    /// The out-of-scope destructive cascade (#288 Phase 1 of the Sync Preview Surface plan): a JOINED object
    /// whose out-of-scope action is Disconnect does not just leave scope in a real synchronisation, it
    /// disconnects, puts the Metaverse Object to its type's Deletion Rule, and (when the object dies)
    /// deprovisions every other joined Connected System Object. Every decision here is put to the same pure
    /// engine method the real run calls (<see cref="ISyncEngine.EvaluateMvoDeletionRule"/> and
    /// <see cref="ISyncEngine.DecideMvoDeletionExport"/>); nothing about the decisions is reimplemented, only
    /// the node construction that <c>SyncTaskProcessorBase</c> and <c>ExportEvaluationServer</c> would
    /// otherwise perform against real entities. Every read goes through the caller's guarded repository, and
    /// the Metaverse Object worked on is a preview-owned clone (<see cref="CloneForPreview"/>), so nothing
    /// shared is mutated and nothing is persisted.
    /// </summary>
    /// <param name="result">The preview result to add the cascade's tree nodes, warnings and proposed
    /// deletions to. The disconnecting object's <see cref="SyncPreviewMessageCode.OutOfScope"/> warning has
    /// already been added by the caller.</param>
    /// <param name="cso">The Connected System Object falling out of scope. Must be joined
    /// (<see cref="ConnectedSystemObject.MetaverseObjectId"/> set); the caller checks this before calling.</param>
    /// <param name="scopingSyncRule">The rule whose Out-of-Scope Action decided (#2823), which the real run attributes the
    /// disconnect to (#1085).</param>
    /// <param name="context">The shared read-only inputs for the object's Connected System.</param>
    /// <param name="refreshCacheForWorkingMvo">Whether to refresh the outbound cache for the Metaverse Object before
    /// evaluating the recall's exports; see <see cref="PreviewCsoCoreAsync"/>.</param>
    /// <param name="keepJoin">Whether an export rule made the join (#2021), so the run keeps it: it withdraws only the
    /// values this system contributed, puts nothing to the Deletion Rule, and records an OutOfScopeRetainJoin root, or
    /// nothing at all when there is nothing to withdraw. Mirrors <c>WithdrawImportContributionsKeepingJoinAsync</c>.</param>
    private async Task BuildOutOfScopeCascadeAsync(
        SyncPreviewResult result,
        ConnectedSystemObject cso,
        SyncRule? scopingSyncRule,
        CsoPreviewContext context,
        bool refreshCacheForWorkingMvo,
        bool keepJoin = false)
    {
        var guardedRepository = context.GuardedRepository;
        var mvoId = cso.MetaverseObjectId!.Value;

        var joinedMvo = (await guardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync([mvoId])).SingleOrDefault();
        if (joinedMvo == null)
            return; // defensive: nothing to cascade if the joined object has vanished since the CSO was loaded

        // A preview-owned clone, exactly as the ordinary inbound chain works on: attribute recall mutates
        // pending-change lists, and none of that may touch the shared instance.
        var workingMvo = CloneForPreview(joinedMvo);
        var mvoDisplayName = ObjectNaming.FirstPresent(joinedMvo.Name);
        if (result.Inbound != null)
            DescribeMetaverseObject(result.Inbound, joinedMvo);

        // Every Connected System Object still joined to the Metaverse Object (the disconnecting CSO
        // included: this preview never actually disconnects it). One dataset answers both questions the
        // cascade asks: the Connected System of each entry is the remaining-connectors input to the
        // deletion rule below, and the entries themselves are the downstream deprovisioning candidates
        // further down. Read once, from the page-batched prefetch when the full-system walk populated one
        // (context.JoinedCsosByMvoIdForDeletion), or as a live per-object read otherwise.
        var joinedCsos = await GetJoinedCsosForDeletionAsync(context, mvoId);
        if (joinedCsos.All(c => c.Id != cso.Id))
            joinedCsos = [.. joinedCsos, cso]; // defensive: keep the arithmetic correct if the lean read ever omits it

        // Remaining connectors after this one CSO's disconnect: the joined Connected System ids, minus one
        // occurrence of the disconnecting system's id (RemainingConnectorsCalculator mirrors
        // HandleCsoOutOfScopeAsync's List.Remove semantics exactly for the single-CSO case; see its remarks).
        var joinedSystemIds = joinedCsos.Select(c => c.ConnectedSystemId).ToList();
        var remainingConnectedSystemIds = RemainingConnectorsCalculator.RemainingConnectorsAfterDisconnection(
            joinedSystemIds, context.ConnectedSystemId);

        // The disconnecting system's name, so the decision's reason reads as the real run's does (which has
        // the system to hand as _connectedSystem.Name); the shared name lookup is what this preview has.
        var csoTypeForKeptJoin = context.ObjectTypes.FirstOrDefault(ot => ot.Id == cso.TypeId);
        if (keepJoin && (csoTypeForKeptJoin is not { RemoveContributedAttributesOnObsoletion: true }
            || workingMvo.AttributeValues.All(av => av.ContributedBySystemId != context.ConnectedSystemId)
            || joinedSystemIds.Count(id => id == context.ConnectedSystemId) > 1))
        {
            // The run keeps the join and has nothing it can withdraw (nothing contributed, recall off, or values that
            // cannot be told apart from another object's from this system), so it records nothing.
            return;
        }

        context.SystemNames.TryGetValue(context.ConnectedSystemId, out var disconnectingSystemName);
        // A kept join puts nothing to the Deletion Rule: no connector leaves.
        var deletionDecision = keepJoin
            ? MvoDeletionDecision.NotDeleted()
            : _syncEngine.EvaluateMvoDeletionRule(workingMvo, context.ConnectedSystemId, remainingConnectedSystemIds, disconnectingSystemName);

        // Attribute recall, mirrored from HandleCsoOutOfScopeAsync (#91, #1570): skipped entirely when the
        // Metaverse Object would be deleted immediately, since the work would be discarded moments later
        // (#390 optimisation) - the real run applies the identical short-circuit.
        var attributeChangeCount = 0;
        var clearedAttributeCount = 0;
        var preservedNoSourceAttributeCount = 0;
        // Pending covers both a deletion this disconnect would schedule and one already scheduled from an
        // earlier disconnect (DeletionEligibleDate set), exactly as HandleCsoOutOfScopeAsync tests it.
        var mvoDeletionPending = deletionDecision.Fate == MvoDeletionFate.DeletionScheduled
            || joinedMvo.DeletionEligibleDate != null;
        var skipRecallForImmediateDeletion = deletionDecision.Fate == MvoDeletionFate.DeletedImmediately;
        var csoType = context.ObjectTypes.FirstOrDefault(ot => ot.Id == cso.TypeId);
        var generatedValueOutcomes = new List<(ActivityRunProfileExecutionItemSyncOutcomeType OutcomeType, string AttributeName, string Value)>();

        if (csoType is { RemoveContributedAttributesOnObsoletion: true } && !skipRecallForImmediateDeletion && workingMvo.Type != null)
        {
            // As the real disconnect: an Accumulate attribute's values stay (#3059).
            var contributedAttributes = workingMvo.AttributeValues
                .Where(av => av.ContributedBySystemId == context.ConnectedSystemId && ContributedValueRecall.IsRecallable(av))
                .ToList();
            foreach (var attributeValue in contributedAttributes)
                workingMvo.PendingAttributeValueRemovals.Add(attributeValue);

            // Next-contributor recall fallback (#91): re-elect any still-joined lower-priority contributor
            // before the attribute is treated as genuinely cleared, exactly as the real disconnect does.
            // Unique Value Generation (#242, Phase 2 work package J): pass the preview's own dry-run resolver
            // so a re-elected survivor's generated mapping is resolved through this preview's context (same as
            // the ordinary inbound chain's ResolvePendingGeneratedValuesForPreviewAsync call), rather than
            // silently dropped, which is what happened before this fix (no resolver was passed at all).
            generatedValueOutcomes = await ContributorReElectionService.ReElectSurvivingContributorsAsync(
                workingMvo,
                contributedAttributes,
                ContributorRecallScope.ForObsoletingConnectedSystemObject(cso),
                context.PriorityContext,
                _syncEngine,
                guardedRepository,
                (survivor, rule) => Application.ScopingEvaluation.IsCsoInScopeForImportRule(survivor, rule),
                context.ObjectTypes,
                ExpressionEvaluator,
                resolvePendingGeneratedValues: resolvedMvo => ResolvePendingGeneratedValuesForPreviewAsync(result, resolvedMvo, context, disconnectingCsoId: cso.Id),
                leaveSurvivorsAsFound: true);

            var remainingImportSourceEvaluator = new RemainingImportSourceEvaluator(guardedRepository);
            var noImportSourceRemains = !await remainingImportSourceEvaluator.AnyImportSourceRemainsAsync(
                remainingConnectedSystemIds, workingMvo.Type.Id);

            if (mvoDeletionPending || noImportSourceRemains)
            {
                // Freeze: an attribute with no surviving contributor is preserved (a pending deletion's
                // grace window, or as last-known state when no import source remains), not cleared.
                // Re-elected attributes still replace the leaver's value; only the non-re-elected ones
                // are unmarked.
                var reElectedDuringFreeze = workingMvo.PendingAttributeValueAdditions.Select(a => a.AttributeId).ToHashSet();
                var frozenValues = contributedAttributes.Where(av => !reElectedDuringFreeze.Contains(av.AttributeId)).ToList();
                workingMvo.PendingAttributeValueRemovals.RemoveEach(frozenValues);

                // A pending deletion explains itself via the deletion outcome; only the no-source
                // preservation gets its own ValuesPreserved outcome (#1570).
                if (!mvoDeletionPending)
                    preservedNoSourceAttributeCount = frozenValues.Count;
            }

            attributeChangeCount = workingMvo.PendingAttributeValueRemovals.Count + workingMvo.PendingAttributeValueAdditions.Count;
            if (attributeChangeCount > 0)
            {
                clearedAttributeCount = ContributorReElectionService.GetClearedAttributeIds(
                    workingMvo, workingMvo.PendingAttributeValueAdditions, workingMvo.PendingAttributeValueRemovals).Count;

                // The run queues the recall for export evaluation (HandleCsoOutOfScopeAsync), so every target holding a
                // recalled value is sent the change (#1530). Evaluated over the same change set, additions first and
                // every removal in the removed set, so a genuine clear null-clears the target and a re-elected value
                // exports as a change of value. The run records no outcome node for these exports on the departing
                // object's item, so they are proposed without one.
                var changedAttributes = workingMvo.PendingAttributeValueAdditions.Concat(workingMvo.PendingAttributeValueRemovals).ToList();
                var removedAttributes = workingMvo.PendingAttributeValueRemovals.ToHashSet();
                RecordMetaverseChanges(result, workingMvo.PendingAttributeValueAdditions, workingMvo.PendingAttributeValueRemovals);
                _syncEngine.ApplyPendingAttributeChanges(workingMvo);
                if (refreshCacheForWorkingMvo)
                    await context.PreviewServer.RefreshExportEvaluationCacheForPageAsync(context.Cache, [workingMvo.Id]);
                if (!keepJoin)
                    await context.PreviewServer.RecordJoinChangeInCacheAsync(context.Cache, workingMvo.Id, cso.TypeId, joined: false);
                ComposeOutbound(result, await context.PreviewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([workingMvo], context.Cache,
                    synchronisationChanges: (changedAttributes, removedAttributes)));
            }
        }

        // Nothing recalled, but the broken join can take the Metaverse Object out of a connection criterion's scope
        // (#2021), and the run evaluates its exports for it. The join is broken only in memory here, so it is recorded in
        // the cache's connections; a Metaverse Object deleted now is deprovisioned below instead.
        if (!keepJoin && !skipRecallForImmediateDeletion && attributeChangeCount == 0 && context.Cache.ConnectionCriteriaObjectTypeIds.Contains(cso.TypeId))
        {
            if (refreshCacheForWorkingMvo)
                await context.PreviewServer.RefreshExportEvaluationCacheForPageAsync(context.Cache, [workingMvo.Id]);
            if (await context.PreviewServer.RecordJoinChangeInCacheAsync(context.Cache, workingMvo.Id, cso.TypeId, joined: false))
                ComposeOutbound(result, await context.PreviewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([workingMvo], context.Cache,
                    synchronisationChanges: ([], null)));
        }

        // The DisconnectedOutOfScope root: same shape as the real run's (#1085 attribution, #1086 identity
        // snapshot), DetailCount carrying the attribute change count only when there is one to show.
        // A kept join with nothing withdrawn changes nothing, and the run records nothing.
        if (keepJoin && attributeChangeCount == 0 && preservedNoSourceAttributeCount == 0)
            return;

        var root = new SyncOutcomeNode
        {
            OutcomeType = keepJoin
                ? ActivityRunProfileExecutionItemSyncOutcomeType.OutOfScopeRetainJoin
                : ActivityRunProfileExecutionItemSyncOutcomeType.DisconnectedOutOfScope,
            TargetEntityId = mvoId,
            TargetEntityDescription = mvoDisplayName,
            SyncRuleId = scopingSyncRule?.Id,
            SyncRuleName = scopingSyncRule?.Name,
            DetailCount = attributeChangeCount > 0 ? attributeChangeCount : null
        };
        result.OutcomeTree.Add(root);

        // Unique Value Generation (#242, Phase 2 work package J): one GeneratedValueAssigned child
        // per resolved attribute, mirroring exactly where the ordinary inbound
        // chain records them (a child of the root, alongside the AttributeFlow child below, not gated to a
        // tracking level since a generated value is as much an audit signal in a preview as in a real run).
        foreach (var (generatedOutcomeType, attributeName, value) in generatedValueOutcomes)
        {
            root.Children.Add(new SyncOutcomeNode
            {
                OutcomeType = generatedOutcomeType,
                TargetEntityId = mvoId,
                TargetEntityDescription = mvoDisplayName,
                DetailMessage = $"{attributeName}: {value}",
                Ordinal = root.Children.Count
            });
        }

        if (attributeChangeCount > 0)
        {
            root.Children.Add(new SyncOutcomeNode
            {
                OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow,
                TargetEntityDescription = mvoDisplayName,
                DetailCount = attributeChangeCount,
                Ordinal = root.Children.Count
            });
        }

        if (clearedAttributeCount > 0)
        {
            root.Children.Add(new SyncOutcomeNode
            {
                OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.NoContributor,
                TargetEntityDescription = mvoDisplayName,
                DetailCount = clearedAttributeCount,
                Ordinal = root.Children.Count
            });
        }

        if (preservedNoSourceAttributeCount > 0)
        {
            root.Children.Add(new SyncOutcomeNode
            {
                OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.ValuesPreserved,
                TargetEntityDescription = mvoDisplayName,
                DetailCount = preservedNoSourceAttributeCount,
                Ordinal = root.Children.Count
            });
        }

        if (deletionDecision.Fate == MvoDeletionFate.NotDeleted)
            return;

        var deletionOutcomeType = deletionDecision.Fate == MvoDeletionFate.DeletedImmediately
            ? ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted
            : ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeletionScheduled;
        // A speculative eligible-deletion date, computed for display only (never persisted): the real run
        // stamps LastConnectorDisconnectedDate at the moment it marks the object and adds the grace period;
        // "now" is this preview's best estimate of that moment.
        var speculativeEligibleDate = deletionDecision.Fate == MvoDeletionFate.DeletionScheduled
            ? DateTime.UtcNow.Add(deletionDecision.GracePeriod ?? TimeSpan.Zero)
            : (DateTime?)null;
        var deletionNode = new SyncOutcomeNode
        {
            OutcomeType = deletionOutcomeType,
            TargetEntityId = mvoId,
            TargetEntityDescription = mvoDisplayName,
            DetailMessage = ConnectedSystemObjectObsoletionService.BuildMvoDeletionDetailMessage(
                deletionDecision.Fate, deletionDecision.Reason, deletionDecision.GracePeriod, speculativeEligibleDate),
            Ordinal = root.Children.Count
        };
        root.Children.Add(deletionNode);

        // A scheduled deletion stages nothing: the object still exists, so there is nothing yet to
        // deprovision downstream. Only an immediate deletion cascades further (mirrors
        // SyncTaskProcessorBase.FindMvoDeletedOutcomeNodes, which nests deprovisioning only under MvoDeleted).
        if (deletionDecision.Fate != MvoDeletionFate.DeletedImmediately)
            return;

        await AddDownstreamDeprovisioningAsync(result, deletionNode, mvoId, workingMvo.Type?.Id, joinedCsos, cso.Id, context);
    }

    /// <summary>
    /// The teardown of an obsolete Connected System Object (#1530), which a synchronisation performs before processing
    /// anything else (<c>SyncTaskProcessorBase.ProcessObsoleteConnectedSystemObjectAsync</c>): the object is disconnected
    /// from its Metaverse Object, which is put to its type's Deletion Rule; what the object contributed is recalled (or
    /// kept, where a deletion is pending or no import source remains); and the object is deleted. Previewed through the
    /// run's own obsoletion core (<see cref="ConnectedSystemObjectObsoletionService"/>), driven read-only on preview-owned
    /// clones as the Connected System deletion preview drives it, so the tree it records is the tree the run records.
    /// What follows at the run's flush is previewed after it: the exports the recall causes, and the downstream
    /// deprovisioning of an immediately deleted Metaverse Object.
    /// </summary>
    /// <param name="cso">The obsolete Connected System Object.</param>
    /// <param name="context">The shared read-only inputs for the object's Connected System.</param>
    /// <param name="refreshCacheForWorkingMvo">Whether to refresh the outbound cache for the Metaverse Object before
    /// evaluating the recall's exports; see <see cref="PreviewCsoCoreAsync"/>.</param>
    private async Task<SyncPreviewResult> PreviewObsoleteCsoAsync(ConnectedSystemObject cso, CsoPreviewContext context, bool refreshCacheForWorkingMvo)
    {
        var result = new SyncPreviewResult { Inbound = new SyncPreviewInboundSummary { AlreadyJoinedMetaverseObjectId = cso.MetaverseObjectId } };
        var guardedRepository = context.GuardedRepository;

        MetaverseObject? joinedMvo = null;
        if (cso.MetaverseObjectId is { } joinedMvoId)
            joinedMvo = (await guardedRepository.GetMetaverseObjectsByIdsNoTrackingAsync([joinedMvoId])).SingleOrDefault();
        if (joinedMvo != null)
            DescribeMetaverseObject(result.Inbound, joinedMvo);
        var workingCso = ObsoletionPreviewClone.Of(cso, joinedMvo, []);
        // Held before the teardown, which breaks the working object's join.
        var workingMvo = workingCso.MetaverseObject;

        var teardown = await ConnectedSystemObjectObsoletionService.ProcessObsoleteConnectedSystemObjectAsync(
            workingCso,
            context.SyncRules,
            ContributorRecallScope.ForObsoletingConnectedSystemObject(workingCso),
            context.PriorityContext,
            new RemainingImportSourceEvaluator(guardedRepository),
            _syncEngine,
            guardedRepository,
            (survivor, rule) => Application.ScopingEvaluation.IsCsoInScopeForImportRule(survivor, rule),
            context.ObjectTypes,
            ExpressionEvaluator,
            () => new ActivityRunProfileExecutionItem(),
            ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.Detailed,
            (mvo, disconnectingSystemId, remainingConnectedSystemIds) =>
                Task.FromResult(DecideDeletionForPreview(mvo, disconnectingSystemId, remainingConnectedSystemIds, context)),
            recordPreRecallAttributeSnapshot: _ => { },
            resolvePendingGeneratedValues: resolvedMvo => ResolvePendingGeneratedValuesForPreviewAsync(result, resolvedMvo, context, disconnectingCsoId: cso.Id),
            leaveSurvivorsAsFound: true);

        // A surviving contributor whose scope cannot be decided holds the object back (#2336): the run records the
        // ScopingCriterionFailed error and changes nothing, so the preview reports that error and proposes nothing.
        if (teardown.UndecidableSurvivorScope is { } undecidable)
        {
            result.Errors.Add(ScopingCriterionFailedMessage(undecidable, context.ConnectedSystemId));
            return result;
        }

        if (teardown.MvoAttributeChange is { } recall)
            RecordMetaverseChanges(result, recall.Additions, recall.Removals);

        result.OutcomeTree.AddRange(teardown.ExecutionItems
            .SelectMany(item => item.SyncOutcomes)
            .Where(outcome => outcome.ParentSyncOutcome == null && !outcome.ParentSyncOutcomeId.HasValue)
            .OrderBy(outcome => outcome.Ordinal)
            .Select(SyncOutcomeNode.FromSyncOutcome));

        // The recall's exports, queued by the core as the run queues them, with the outcomes the run records for them on the
        // obsolete object's own item (what it staged, and each export rule's values recalled, queued changes withdrawn or
        // account handed over as the object leaves its scope).
        if (teardown.ExportEvaluation is { } exportEvaluation)
        {
            if (refreshCacheForWorkingMvo)
                await context.PreviewServer.RefreshExportEvaluationCacheForPageAsync(context.Cache, [exportEvaluation.Mvo.Id]);
            var recallOutbound = await context.PreviewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([exportEvaluation.Mvo], context.Cache,
                synchronisationChanges: (exportEvaluation.ChangedAttributes, exportEvaluation.RemovedAttributes));
            ComposeOutbound(result, recallOutbound);
            BuildObsoleteOutboundOutcomeNodes(result, recallOutbound, context);
        }
        else if (workingMvo != null && teardown.ExecutionItems.Count > 0 &&
                 context.Cache.ConnectionCriteriaObjectTypeIds.Contains(cso.TypeId) &&
                 teardown.MvoDeletionDecision?.Fate != MvoDeletionFate.DeletedImmediately)
        {
            // Nothing recalled, but the departing object's connection going (#2021) can take the Metaverse Object out of
            // an export rule's scope, and the run evaluates its exports for it; a Metaverse Object deleted now is
            // deprovisioned below instead. An Obsolete object is not a connection, so the read already leaves it out.
            if (refreshCacheForWorkingMvo)
                await context.PreviewServer.RefreshExportEvaluationCacheForPageAsync(context.Cache, [workingMvo.Id]);
            var connectionOutbound = await context.PreviewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([workingMvo], context.Cache,
                synchronisationChanges: ([], null));
            ComposeOutbound(result, connectionOutbound);
            BuildObsoleteOutboundOutcomeNodes(result, connectionOutbound, context);
        }

        // The re-provisioning the run's export scope review makes (#2318), where a provisioning export rule targets the
        // system this object is leaving: the review runs after the page has deleted the departed object, so it is
        // evaluated here as the review sees it, without that object, and with nothing changed beyond the teardown.
        if (teardown.ScopeReviewMetaverseObjectId is { } reviewMvoId && workingMvo != null)
        {
            if (refreshCacheForWorkingMvo)
                await context.PreviewServer.RefreshExportEvaluationCacheForPageAsync(context.Cache, [reviewMvoId]);
            context.Cache.CsoLookup.Remove((reviewMvoId, cso.ConnectedSystemId));
            ComposeOutbound(result, await context.PreviewServer.EvaluateOutboundPreviewForMaterialisedMvosAsync([workingMvo], context.Cache,
                synchronisationChanges: ([], null)));
            context.ScopeReviewedMetaverseObjectIds.Add(reviewMvoId);
        }

        // An immediate deletion deprovisions downstream, nested under its deletion node as the run nests it.
        if (joinedMvo != null && teardown.MvoDeletionDecision?.Fate == MvoDeletionFate.DeletedImmediately
            && FindNode(result.OutcomeTree, ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted) is { } deletionNode)
        {
            await AddDownstreamDeprovisioningAsync(result, deletionNode, joinedMvo.Id, joinedMvo.Type?.Id,
                await GetJoinedCsosForDeletionAsync(context, joinedMvo.Id), cso.Id, context);
        }

        Log.Debug("PreviewObsoleteCsoAsync: Previewed the teardown of obsolete CSO {CsoId} in system {SystemId}: deletion fate {Fate}, {ExportCount} export(s) proposed.",
            cso.Id, context.ConnectedSystemId, teardown.MvoDeletionDecision?.Fate, result.Outbound.ProposedExports.Count);
        return result;
    }

    /// <summary>
    /// Adds the outcomes an obsolete object's export evaluation records on its item, nested where the run nests them: under
    /// the Attribute Flow child where the object's item has one, else under its root outcome
    /// (<c>SyncTaskProcessorBase.FindExportOutcomeParent</c>), with a cancelled provisioning beside them at root level.
    /// </summary>
    private static void BuildObsoleteOutboundOutcomeNodes(SyncPreviewResult result, OutboundPreviewResult outbound, CsoPreviewContext context)
    {
        var root = result.OutcomeTree.FirstOrDefault();
        var parent = root?.Children.FirstOrDefault(n => n.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow) ?? root;
        BuildOutboundOutcomeNodes(parent?.Children ?? result.OutcomeTree, outbound, context.SystemNames, rootSiblings: result.OutcomeTree);
    }

    /// <summary>
    /// The Deletion Rule's decision for a Metaverse Object whose connector is leaving, evaluated by the engine the run
    /// asks and applied to nothing but the preview's own clone: a scheduled deletion is stamped on the clone as the run
    /// stamps it, so the due date the outcome states is the one the run would record.
    /// </summary>
    private (MvoDeletionDecision Decision, string? PolicySnapshotJson) DecideDeletionForPreview(MetaverseObject mvo, int disconnectingSystemId,
        IReadOnlyCollection<int> remainingConnectedSystemIds, CsoPreviewContext context)
    {
        context.SystemNames.TryGetValue(disconnectingSystemId, out var disconnectingSystemName);
        var decision = _syncEngine.EvaluateMvoDeletionRule(mvo, disconnectingSystemId, remainingConnectedSystemIds, disconnectingSystemName);
        if (decision.Fate == MvoDeletionFate.DeletionScheduled && mvo.LastConnectorDisconnectedDate == null)
        {
            mvo.LastConnectorDisconnectedDate = DateTime.UtcNow;
            mvo.DeletionTriggeredBySystemId = disconnectingSystemId;
        }

        return (decision, null);
    }

    /// <summary>
    /// The first node of <paramref name="outcomeType"/> in a tree, depth first.
    /// </summary>
    private static SyncOutcomeNode? FindNode(IEnumerable<SyncOutcomeNode> nodes, ActivityRunProfileExecutionItemSyncOutcomeType outcomeType) =>
        nodes.Select(node => node.OutcomeType == outcomeType ? node : FindNode(node.Children, outcomeType))
            .FirstOrDefault(found => found != null);

    /// <summary>
    /// What an immediate deletion of a Metaverse Object does downstream, nested under its deletion node as the run nests it
    /// (<c>SyncTaskProcessorBase.FindMvoDeletedOutcomeNodes</c>): every other Connected System Object still joined to it has
    /// its never-exported provisioning cancelled, or is deprovisioned, or (where no export rule stages a delete) is
    /// disconnected and left in place. Shared by a scope exit's cascade and an obsolete object's teardown (#1530).
    /// </summary>
    /// <param name="result">The preview result to add the proposed deletions and warnings to.</param>
    /// <param name="deletionNode">The <see cref="ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted"/> node.</param>
    /// <param name="mvoId">The Metaverse Object being deleted.</param>
    /// <param name="mvoTypeId">Its type, which selects the export rules that decide each object's fate.</param>
    /// <param name="joinedCsos">Every Connected System Object joined to it, the disconnecting one included.</param>
    /// <param name="disconnectingCsoId">The object whose departure deletes it, which is not deprovisioned.</param>
    /// <param name="context">The shared read-only inputs for the previewed Connected System.</param>
    private async Task AddDownstreamDeprovisioningAsync(SyncPreviewResult result, SyncOutcomeNode deletionNode, Guid mvoId, int? mvoTypeId,
        List<ConnectedSystemObject> joinedCsos, Guid disconnectingCsoId, CsoPreviewContext context)
    {
        // Every OTHER Connected System Object still joined to the Metaverse Object, from the joined set the caller
        // read (the disconnecting CSO is excluded explicitly: this preview never actually disconnects it, so it is
        // still present in that set).
        var exportRulesByMvoTypeId = context.Cache.ExportRulesByMvoTypeId;

        // Provisioning that was never exported is cancelled outright by the real run, ahead of and regardless
        // of the rules (ExportEvaluationServer.EvaluateMvoDeletionsAsync), so it must be here too. The Pending
        // Export read is paid only when a downstream object is Pending Provisioning, as in the real run.
        var pendingProvisioningCsoIds = joinedCsos
            .Where(c => c.Id != disconnectingCsoId && c.Status == ConnectedSystemObjectStatus.PendingProvisioning)
            .Select(c => c.Id)
            .ToList();
        var existingPesByCsoId = pendingProvisioningCsoIds.Count > 0
            ? await context.GuardedRepository.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(pendingProvisioningCsoIds)
            : [];

        // The export rules recorded as covering each downstream object (#3170), in one read for the Metaverse Object's objects:
        // where no export rule manages an object, only a rule that has covered it decides its fate.
        var coverageByCsoId = await context.GuardedRepository.GetExportRuleCoveragesAsync(
            [.. joinedCsos.Where(c => c.Id != disconnectingCsoId).Select(c => c.Id)]);

        foreach (var downstreamCso in joinedCsos.Where(c => c.Id != disconnectingCsoId))
        {
            if (_syncEngine.IsProvisioningNeverExported(downstreamCso, existingPesByCsoId.GetValueOrDefault(downstreamCso.Id)))
            {
                context.SystemNames.TryGetValue(downstreamCso.ConnectedSystemId, out var cancelledSystemName);
                deletionNode.Children.Add(new SyncOutcomeNode
                {
                    OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
                    TargetEntityDescription = cancelledSystemName,
                    DetailMessage = downstreamCso.ConnectedSystemId.ToString(),
                    Ordinal = deletionNode.Children.Count
                });
                continue;
            }

            var exportDecision = _syncEngine.DecideMvoDeletionExport(
                downstreamCso, mvoTypeId, exportRulesByMvoTypeId, existingPendingExport: null,
                coverageByCsoId.TryGetValue(downstreamCso.Id, out var coveringRuleIds) ? coveringRuleIds : []);
            context.SystemNames.TryGetValue(downstreamCso.ConnectedSystemId, out var targetSystemName);

            if (!exportDecision.ShouldStageDeprovisioningExport)
            {
                // Where a matching rule's Disconnect action decided it, the real run records the account left in
                // place as a Target Disconnected outcome under the deletion, naming that rule (#1811), so the preview
                // proposes the same node. With no matching rule there is no node in the real tree either.
                if (exportDecision.Reason == MvoDeletionExportReason.MatchingRulesDeclineDeletion)
                {
                    deletionNode.Children.Add(new SyncOutcomeNode
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected,
                        TargetEntityId = downstreamCso.Id,
                        TargetEntityDescription = targetSystemName,
                        SyncRuleId = exportDecision.WinningRule?.Id,
                        SyncRuleName = exportDecision.WinningRule?.Name,
                        DetailMessage = downstreamCso.ConnectedSystemId.ToString(),
                        Ordinal = deletionNode.Children.Count
                    });
                }

                // Either way the object is disconnected without being deprovisioned, which the surfaces (and the
                // Full Synchronisation preview's counts) read from this warning.
                result.Warnings.Add(new SyncPreviewMessage
                {
                    Code = SyncPreviewMessageCode.DownstreamDisconnectOnly,
                    // A rule that matches but never covered the account has no say over it (#3170), which is not the same as no rule matching.
                    LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview,
                        exportDecision.Reason == MvoDeletionExportReason.NoCoveringExportRule
                            ? nameof(PreviewMessages.SyncPreviewDownstreamDisconnectOnlyNoCoverage)
                            : nameof(PreviewMessages.SyncPreviewDownstreamDisconnectOnly),
                        targetSystemName ?? downstreamCso.ConnectedSystemId.ToString()),
                    ConnectedSystemId = downstreamCso.ConnectedSystemId
                });
                continue;
            }

            // The secondary external ID (e.g. DN for LDAP), captured the same way
            // ExportEvaluationServer.EvaluateMvoDeletionsAsync builds the delete export, so the DetailCount
            // below matches what the real run would record.
            var attributeChanges = new List<PendingExportAttributeValueChange>();
            if (exportDecision.SecondaryExternalIdAttribute != null && exportDecision.SecondaryExternalIdValue != null)
            {
                attributeChanges.Add(new PendingExportAttributeValueChange
                {
                    // random-id: a preview's change, never written
                    Id = Guid.NewGuid(),
                    Attribute = exportDecision.SecondaryExternalIdAttribute,
                    AttributeId = exportDecision.SecondaryExternalIdAttribute.Id,
                    StringValue = exportDecision.SecondaryExternalIdValue,
                    ChangeType = PendingExportAttributeChangeType.Update,
                    SyncRuleId = exportDecision.WinningRule?.Id,
                    SyncRuleName = exportDecision.WinningRule?.Name
                });
            }

            result.Outbound.ProposedExports.Add(new PendingExport
            {
                ChangeType = exportDecision.ExportChangeType,
                ConnectedSystemId = downstreamCso.ConnectedSystemId,
                ConnectedSystemObjectId = downstreamCso.Id,
                SourceMetaverseObjectId = mvoId,
                AttributeValueChanges = new(attributeChanges)
            });

            deletionNode.Children.Add(new SyncOutcomeNode
            {
                OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.DeprovisionQueued,
                TargetEntityDescription = targetSystemName,
                SyncRuleId = exportDecision.WinningRule?.Id,
                SyncRuleName = exportDecision.WinningRule?.Name,
                DetailCount = attributeChanges.Count,
                DetailMessage = downstreamCso.ConnectedSystemId.ToString(),
                StagedChangeType = exportDecision.ExportChangeType,
                Ordinal = deletionNode.Children.Count
            });
        }
    }

    /// <summary>
    /// The shared, read-only inputs one Connected System's CSO previews evaluate against.
    /// </summary>
    private sealed record CsoPreviewContext(
        int ConnectedSystemId,
        ExportEvaluationServer PreviewServer,
        List<SyncRule> SyncRules,
        List<ConnectedSystemObjectType> ObjectTypes,
        ExportEvaluationCache Cache,
        Dictionary<int, string> SystemNames,
        ISyncRepository GuardedRepository,
        AttributePriorityContext PriorityContext,
        UniqueValueGenerationServer UniqueValueGenerationServer,
        UniqueValueResolveOptions UniqueValueResolveOptions,
        string? DerivedFlowCycleMessage,
        List<SyncRule> DriftExportRules,
        Dictionary<(int ConnectedSystemId, int MvoAttributeId), List<SyncRuleMapping>> ImportMappingCache,
        GeneratedValueBuiltValues GeneratedValueBuiltValues,
        List<SyncRule> AllImportRules,
        ObjectMatchingRuleMode MatchingMode)
    {
        /// <summary>
        /// Per-page prefetch of every Connected System Object joined to this page's joined Metaverse
        /// Objects (#288 Phase 1 of the Sync Preview Surface plan), keyed by Metaverse Object id: the
        /// out-of-scope destructive cascade's deletion-rule and downstream-deprovisioning reads consult
        /// this first. Set once per page by <see cref="PreviewFullSyncAsync"/>; null for the single/few-object
        /// preview entry points (<see cref="PreviewSyncForCsoAsync"/>, <see cref="PreviewSyncForCsosAsync"/>),
        /// which have no page to batch across and fall back to a live per-object read in
        /// <see cref="BuildOutOfScopeCascadeAsync"/>.
        /// </summary>
        public Dictionary<Guid, List<ConnectedSystemObject>>? JoinedCsosByMvoIdForDeletion { get; set; }

        /// <summary>
        /// Per generated mapping (keyed on <c>SyncRuleMappingGeneration.Id</c>), the names of the Connected Systems the
        /// real synchronisation would probe for its value (#242, release 3), computed once from this context's own export
        /// rules on first need, so a full-system preview asks each Connector once rather than once per object.
        /// </summary>
        public Dictionary<int, List<string>> ProbedSystemNamesByGenerationId { get; } = [];

        /// <summary>
        /// What each expression-sourced Object Matching Rule computes for the unjoined objects of a type, built the first
        /// time a predicted join's check for a shared match needs it (#3327), so a full-system preview builds it once.
        /// </summary>
        public Dictionary<(int ObjectMatchingRuleId, int ConnectedSystemObjectTypeId), ExpressionMatchValueIndex> SharedMatchExpressionIndexes { get; } = [];

        /// <summary>
        /// Per generated mapping (keyed on <c>SyncRuleMappingGeneration.Id</c>), the values built from it that are checked
        /// before it is issued (Generated Value Forms, #2023), described once from this context's own export rules on
        /// first need, as the run describes them.
        /// </summary>
        public Dictionary<int, List<GeneratedValueForm>> FormsByGenerationId { get; } = [];

        /// <summary>
        /// The Metaverse Objects flagged for export scope review that a walked object's preview already evaluated
        /// outbound (#1530), so the review after a full-system walk does not propose their exports a second time.
        /// </summary>
        public HashSet<Guid> ScopeReviewedMetaverseObjectIds { get; } = [];

        /// <summary>
        /// The Metaverse Objects whose target accounts the outbound cache holds for the walk's current page: those the
        /// page's objects are already joined to, and those an unjoined object would join in this walk (added as it joins).
        /// </summary>
        public HashSet<Guid> MetaverseObjectsInCache { get; } = [];
    }

    /// <summary>
    /// Classifies one per-object preview into its full-system category. Blocking errors take precedence:
    /// an object that both projects and errors is a problem to fix before it is a projection.
    /// </summary>
    private static FullSyncPreviewCategory Categorise(SyncPreviewResult preview)
    {
        if (preview.HasBlockingErrors)
            return FullSyncPreviewCategory.BlockedByErrors;
        if (preview.Warnings.Any(w => w.Code == SyncPreviewMessageCode.OutOfScope))
            return FullSyncPreviewCategory.OutOfScope;

        var inbound = preview.Inbound;
        if (inbound == null)
            return FullSyncPreviewCategory.NotConnected;
        if (inbound.WouldProject)
            return FullSyncPreviewCategory.WouldProject;
        if (inbound.WouldJoinMetaverseObjectId.HasValue)
            return FullSyncPreviewCategory.WouldJoin;
        if (inbound.AlreadyJoinedMetaverseObjectId.HasValue)
            return FullSyncPreviewCategory.AttributeFlow;
        return FullSyncPreviewCategory.NotConnected;
    }

    /// <summary>
    /// Folds one per-object preview into the whole-population count tier.
    /// </summary>
    private static void AddToCounts(FullSyncPreviewCounts counts, FullSyncPreviewCategory category, SyncPreviewResult preview)
    {
        switch (category)
        {
            case FullSyncPreviewCategory.WouldProject: counts.WouldProject++; break;
            case FullSyncPreviewCategory.WouldJoin: counts.WouldJoin++; break;
            case FullSyncPreviewCategory.AttributeFlow: counts.AttributeFlow++; break;
            case FullSyncPreviewCategory.OutOfScope: counts.OutOfScope++; break;
            case FullSyncPreviewCategory.NotConnected: counts.NotConnected++; break;
            case FullSyncPreviewCategory.BlockedByErrors: counts.BlockedByErrors++; break;
        }

        AddOutboundToCounts(counts, preview);
    }

    /// <summary>
    /// Folds one preview's proposed exports into the whole-population outbound counters.
    /// </summary>
    private static void AddOutboundToCounts(FullSyncPreviewCounts counts, SyncPreviewResult preview)
    {
        counts.ObjectsToCreate += preview.Outbound.ObjectsToCreate;
        counts.ObjectsToUpdate += preview.Outbound.ObjectsToUpdate;
        counts.ObjectsToDelete += preview.Outbound.ObjectsToDelete;
        counts.TotalAttributeChanges += preview.Outbound.TotalAttributeChanges;
    }

    /// <summary>
    /// Probes the Object Matching Rules for an existing Metaverse Object the Connected System Object would
    /// join, without claiming anything. Advanced mode reads each import rule's own matching rules; simple
    /// mode's rules live on the object type. An ambiguous match is an expected block: it lands in the
    /// result's Errors, exactly as the real synchronisation would fail the object with an AmbiguousMatch.
    /// Returns the whole match, so the preview names the rule and value the join would be made on (#2052).
    /// </summary>
    private async Task<ImportMatch?> ProbeForJoinAsync(
        ConnectedSystemObject cso,
        List<SyncRule> inScopeRules,
        CsoPreviewContext context,
        SyncPreviewResult result)
    {
        var objectTypes = context.ObjectTypes;
        var matchingMode = context.MatchingMode;
        var guardedRepository = context.GuardedRepository;
        // The rules the run consults, and only those (SyncTaskProcessorBase.AttemptJoinAsync; #2176): in simple mode the
        // object type's own, each carrying its own Metaverse Object Type, whether or not an import rule applies; in
        // advanced mode each in-scope import rule's own, never the type's, which a switch to advanced mode keeps for a
        // later switch back. Every in-scope rule is consulted, in name order (#2823), as the run does.
        var candidateRuleSets = new List<(SyncRule? SyncRule, List<ObjectMatchingRule> MatchingRules)>();
        if (matchingMode == ObjectMatchingRuleMode.ConnectedSystem)
        {
            var typeRules = SyncEngine.SelectConnectedSystemModeMatchingRules(
                objectTypes.FirstOrDefault(ot => ot.Id == cso.TypeId)?.ObjectMatchingRules ?? [], inScopeRules);
            if (typeRules.Count > 0)
                candidateRuleSets.Add((null, typeRules));
        }
        else
        {
            foreach (var importRule in SyncEngine.InNameOrder(inScopeRules.Where(sr => sr.ObjectMatchingRules.Count > 0)))
            {
                var matchingRules = importRule.ObjectMatchingRules.ToList();
                foreach (var matchingRule in matchingRules.Where(mr => mr.MetaverseObjectType == null))
                    matchingRule.MetaverseObjectType = importRule.MetaverseObjectType;
                candidateRuleSets.Add((importRule, matchingRules));
            }
        }

        // The same matching engine the synchronisation uses (#2052), against the preview's read-only repository, so
        // the preview cannot disagree with the run about what a rule computes or what it finds.
        var matches = new List<ImportRuleMatch>();
        ImportMatch? typeMatch = null;
        foreach (var (syncRule, matchingRules) in candidateRuleSets)
        {
            try
            {
                var match = await Application.ObjectMatching.FindMatchingMetaverseObjectAsync(guardedRepository, cso, matchingRules);
                if (match == null)
                    continue;
                if (syncRule == null)
                    typeMatch = match;
                else
                    matches.Add(new ImportRuleMatch(syncRule, match));
            }
            catch (MultipleMatchesException ex)
            {
                result.Errors.Add(new SyncPreviewMessage
                {
                    Code = SyncPreviewMessageCode.AmbiguousMatch,
                    LocalisedDetail = ObjectMatchingServer.DescribeAmbiguityMessage(ex, previewing: true),
                    ConnectedSystemId = cso.ConnectedSystemId,
                    MatchCandidates = [.. ex.Candidates]
                });
                return null;
            }
            catch (ObjectMatchingRuleFailedException ex)
            {
                result.Errors.Add(new SyncPreviewMessage
                {
                    Code = SyncPreviewMessageCode.ObjectMatchingRuleFailed,
                    Detail = ex.Message,
                    ConnectedSystemId = cso.ConnectedSystemId
                });
                return null;
            }
        }

        var importRules = context.SyncRules
            .Where(rule => rule.Direction == SyncRuleDirection.Import && rule.ConnectedSystemObjectTypeId == cso.TypeId)
            .ToList();
        if (typeMatch != null)
            return AddMetaverseObjectTypeConflict(result, inScopeRules, importRules, typeMatch.MetaverseObject, cso.ConnectedSystemId, joined: false)
                || await IsRefusedByExistingJoinAsync(cso, typeMatch, context, result)
                || await IsSharedMatchAsync(cso, [(null, typeMatch)], context, result) ? null : typeMatch;

        // Rules that find different Metaverse Objects block the object, as the run reports them (#2823).
        var disagreement = ObjectMatchingServer.DescribeImportRuleDisagreement(matches, previewing: true);
        if (disagreement != null)
        {
            result.Errors.Add(new SyncPreviewMessage
            {
                Code = SyncPreviewMessageCode.AmbiguousMatch,
                LocalisedDetail = disagreement.MessageDetail,
                ConnectedSystemId = cso.ConnectedSystemId,
                MatchCandidates = [.. disagreement.Candidates]
            });
            return null;
        }

        if (matches.Count == 0)
            return null;
        return AddMetaverseObjectTypeConflict(result, inScopeRules, importRules, matches[0].Match.MetaverseObject, cso.ConnectedSystemId, joined: false)
            || await IsRefusedByExistingJoinAsync(cso, matches[0].Match, context, result)
            || await IsSharedMatchAsync(cso, [.. matches.Select(m => ((SyncRule?)m.SyncRule, m.Match))], context, result) ? null : matches[0].Match;
    }

    /// <summary>
    /// Whether an in-scope import rule for another Metaverse Object Type stops the object (#3391), decided as the run decides
    /// it; when one does, the MetaverseObjectTypeConflict the run would record is added to the result's Errors.
    /// </summary>
    private static bool AddMetaverseObjectTypeConflict(SyncPreviewResult result, List<SyncRule> inScopeRules, List<SyncRule> importRules,
        MetaverseObject metaverseObject, int connectedSystemId, bool joined)
    {
        var conflicts = SyncEngine.GetMetaverseObjectTypeConflicts(inScopeRules, importRules, metaverseObject.Type);
        if (conflicts.Count == 0)
            return false;

        result.Errors.Add(new SyncPreviewMessage
        {
            Code = SyncPreviewMessageCode.MetaverseObjectTypeConflict,
            LocalisedDetail = SyncEngine.DescribeMetaverseObjectTypeConflict(conflicts, metaverseObject, joined, previewing: true),
            ConnectedSystemId = connectedSystemId
        });
        return true;
    }

    /// <summary>
    /// Whether the join's one-to-one check refuses the join (#3325): the matched Metaverse Object already has an object from
    /// this Connected System, decided as the run decides it (<see cref="ObjectMatchingServer.DecideExistingJoinAsync"/>), so an
    /// object waiting to be provisioned whose Create was never accepted does not refuse it (#3318). Checked before the shared
    /// match, in the run's order. When refused, the CouldNotJoinDueToExistingJoin error the run would record is added to the
    /// result's Errors, and the object is neither joined nor projected. A single-object preview does not see the run's
    /// in-page guards (another object of the same page joining the Metaverse Object first, or an obsolete object of the page
    /// leaving it).
    /// </summary>
    private static async Task<bool> IsRefusedByExistingJoinAsync(ConnectedSystemObject cso, ImportMatch match, CsoPreviewContext context,
        SyncPreviewResult result)
    {
        var decision = await ObjectMatchingServer.DecideExistingJoinAsync(context.GuardedRepository, cso.ConnectedSystemId,
            match.MetaverseObject.Id, cso.TypeId);
        if (!decision.Refused)
            return false;

        result.Errors.Add(new SyncPreviewMessage
        {
            Code = SyncPreviewMessageCode.CouldNotJoinDueToExistingJoin,
            LocalisedDetail = ObjectMatchingServer.DescribeExistingJoinMessage(match.MetaverseObject, match.MatchedValue),
            ConnectedSystemId = cso.ConnectedSystemId
        });
        return true;
    }

    /// <summary>
    /// Whether another unjoined object of the Connected System shares the join (#3327), as the run checks it
    /// (<c>SyncTaskProcessorBase.ThrowIfSharedMatchAsync</c>); when one does, the AmbiguousMatch the run would record is
    /// added to the result's Errors.
    /// </summary>
    private async Task<bool> IsSharedMatchAsync(ConnectedSystemObject cso, IReadOnlyList<(SyncRule? SyncRule, ImportMatch Match)> matchesToCheck,
        CsoPreviewContext context, SyncPreviewResult result)
    {
        var objectType = context.ObjectTypes.FirstOrDefault(type => type.Id == cso.TypeId) ?? cso.Type;
        if (objectType == null)
            return false;

        // The names the preview holds are those export rules target; a system nothing exports to is named from the database.
        if (!context.SystemNames.ContainsKey(context.ConnectedSystemId) &&
            (await context.GuardedRepository.GetConnectedSystemNamesAsync()).TryGetValue(context.ConnectedSystemId, out var systemName))
            context.SystemNames[context.ConnectedSystemId] = systemName;
        var connectedSystem = new ConnectedSystem { Id = context.ConnectedSystemId, Name = context.SystemNames.GetValueOrDefault(context.ConnectedSystemId) ?? string.Empty };
        var importSyncRules = context.SyncRules
            .Where(syncRule => syncRule.Direction == SyncRuleDirection.Import && syncRule.ConnectedSystemObjectTypeId == cso.TypeId)
            .ToList();
        foreach (var (syncRule, match) in matchesToCheck)
        {
            var shared = await Application.ObjectMatching.FindSharedImportMatchAsync(context.GuardedRepository, cso, match, connectedSystem, objectType,
                importSyncRules, syncRule, expressionIndexes: context.SharedMatchExpressionIndexes);
            if (shared == null)
                continue;

            result.Errors.Add(new SyncPreviewMessage
            {
                Code = SyncPreviewMessageCode.AmbiguousMatch,
                LocalisedDetail = ObjectMatchingServer.DescribeSharedImportMatchMessage(shared, connectedSystem.Name, previewing: true),
                ConnectedSystemId = cso.ConnectedSystemId,
                MatchCandidates = [.. shared.Candidates]
            });
            return true;
        }

        return false;
    }

    /// <summary>
    /// A preview-owned copy of a Metaverse Object, so Attribute Flow and the pending-change application
    /// mutate the preview's state and never a shared instance (an in-memory repository hands out its
    /// stored objects; a database read is already detached). Value instances are copied too: Attribute Flow
    /// stamps provenance on a value it leaves in place (a rule taking over a value another rule held, #2821),
    /// and a shared instance would carry that stamp back into the stored object.
    /// </summary>
    private static MetaverseObject CloneForPreview(MetaverseObject mvo) => mvo.CopyForEvaluation();

    /// <summary>
    /// Composes the outbound decision records into the preview result (PRD requirement 2: the proposed
    /// exports and the create/update/delete counters have one definition,
    /// <see cref="ExportEvaluationPreviewResult"/>), and reports the participating rules.
    /// </summary>
    /// <summary>
    /// Adds an <see cref="SyncPreviewMessageCode.ExportRuleOverlap"/> error, once per Connected System: export evaluation
    /// and drift detection can both find one overlap, and the run records one item for it (#2820).
    /// </summary>
    private static void AddExportRuleOverlapError(SyncPreviewResult result, ExportRuleOverlap overlap)
    {
        if (result.Errors.Exists(e => e.Code == SyncPreviewMessageCode.ExportRuleOverlap && e.ConnectedSystemId == overlap.ConnectedSystemId))
            return;

        result.Errors.Add(new SyncPreviewMessage
        {
            Code = SyncPreviewMessageCode.ExportRuleOverlap,
            Detail = overlap.DescribeForAdministrator(),
            ConnectedSystemId = overlap.ConnectedSystemId
        });
    }

    /// <summary>
    /// Explains what the preview leaves alone, and since when a rule has had a say over an account it deprovisions (#3170).
    /// None of these is an outcome (the run records nothing for them), and none changes how the preview is categorised or
    /// counted: a rule that never covered an account is a notice, an unfinished coverage record is a warning because the
    /// preview may then be missing a deprovisioning.
    /// </summary>
    private static void AddScopeExitNotices(SyncPreviewResult result, OutboundPreviewResult outbound)
    {
        foreach (var note in outbound.ScopeExitNotes)
        {
            var neverCovered = note.Kind == ExportRuleScopeExitNoteKind.NeverCovered;
            var message = new SyncPreviewMessage
            {
                Code = neverCovered ? SyncPreviewMessageCode.ExportRuleNeverCovered : SyncPreviewMessageCode.ExportRuleCoverageNotRecorded,
                SyncRuleId = note.SyncRuleId,
                SyncRuleName = note.SyncRuleName,
                ConnectedSystemId = note.ConnectedSystemId,
                LocalisedDetail = neverCovered
                    ? JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ExportRuleNeverCovered),
                        note.SyncRuleName, DescribeDeprovisionAction(note.DeprovisionAction))
                    : JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ExportRuleCoverageNotRecorded),
                        note.SyncRuleName)
            };
            var list = neverCovered ? result.Notices : result.Warnings;
            if (!list.Exists(m => m.Code == message.Code && m.SyncRuleId == message.SyncRuleId && m.ConnectedSystemId == message.ConnectedSystemId))
                list.Add(message);
        }

        // When the rule came to have its say over each account it deprovisions: managed (it created or matched the account)
        // or covered (it has had the account in scope since the coverage was recorded). Said only beside an outcome: where
        // a Delete or Disable sent under an earlier action already finishes the deprovisioning, nothing more is done and
        // the preview shows nothing, so a note saying the action applies would stand alone.
        foreach (var entry in outbound.Entries.Where(e => e is { Kind: OutboundPreviewEntryKind.Deprovisioning, RuleRelationshipSince: not null }
                     && e.DeprovisioningDecision?.Action is OutOfScopeDeprovisioningAction.Disconnect or OutOfScopeDeprovisioningAction.StageDeprovisioningExport))
        {
            var managed = entry.RuleRelationship == ExportRuleRelationship.Manages;
            var since = entry.RuleRelationshipSince!.Value;
            var notice = new SyncPreviewMessage
            {
                Code = managed ? SyncPreviewMessageCode.ExportRuleManagedSince : SyncPreviewMessageCode.ExportRuleCoveredSince,
                SyncRuleId = entry.SyncRuleId,
                SyncRuleName = entry.SyncRuleName,
                ConnectedSystemId = entry.ConnectedSystemId,
                LocalisedDetail = JimMessage.Create(ApplicationMessageCatalogues.Preview,
                    managed ? nameof(PreviewMessages.ExportRuleManagedSince) : nameof(PreviewMessages.ExportRuleCoveredSince),
                    entry.SyncRuleName, since)
            };
            result.Notices.Add(notice);
        }
    }

    private static JimMessage DescribeDeprovisionAction(OutboundDeprovisionAction action) => action switch
    {
        OutboundDeprovisionAction.Delete => JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ExportDeprovisionActionDelete)),
        OutboundDeprovisionAction.Disable => JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ExportDeprovisionActionDisable)),
        _ => JimMessage.Create(ApplicationMessageCatalogues.Preview, nameof(PreviewMessages.ExportDeprovisionActionDisconnect))
    };

    private static void ComposeOutbound(SyncPreviewResult result, OutboundPreviewResult outbound)
    {
        result.OutboundDecisions = outbound;

        // Two or more export rules covering the object write the same attribute (#2826): the run stages it for neither and
        // records the clash, so the preview reports it; everything else they write is proposed below.
        foreach (var overlap in outbound.RuleOverlaps)
            AddExportRuleOverlapError(result, overlap);

        AddScopeExitNotices(result, outbound);

        foreach (var entry in outbound.Entries)
        {
            if (result.AffectedSyncRules.All(r => r.Id != entry.SyncRuleId))
                result.AffectedSyncRules.Add(new SyncPreviewSyncRuleReference { Id = entry.SyncRuleId, Name = entry.SyncRuleName });

            // Export matching would stop the Metaverse Object for this rule (#2052): the run records the error and
            // stages nothing, so the preview reports the error and proposes no export.
            if (entry.ProvisioningMatchError is { } matchError)
            {
                result.Errors.Add(new SyncPreviewMessage
                {
                    Code = matchError.ErrorType switch
                    {
                        ActivityRunProfileExecutionItemErrorType.AmbiguousProvisioningMatch => SyncPreviewMessageCode.AmbiguousProvisioningMatch,
                        ActivityRunProfileExecutionItemErrorType.CouldNotJoinDueToExistingJoin => SyncPreviewMessageCode.CouldNotJoinDueToExistingJoin,
                        _ => SyncPreviewMessageCode.ObjectMatchingRuleFailed
                    },
                    Detail = matchError.Message,
                    SyncRuleId = matchError.SyncRuleId,
                    SyncRuleName = matchError.SyncRuleName,
                    ConnectedSystemId = matchError.ConnectedSystemId,
                    MatchCandidates = [.. matchError.Candidates]
                });
                continue;
            }

            switch (entry.Kind)
            {
                // A real evaluation stages a Pending Export for a Create always (provisioning carries the
                // initial values) and for an Update only when there are changes to write.
                case OutboundPreviewEntryKind.Staging when entry.EffectiveChangeType == PendingExportChangeType.Create
                    || (entry.EffectiveChangeType.HasValue && (entry.AttributeChanges.Count > 0 || entry.ReEnablesAccount)):
                    // Several rules covering one account stage into its one Pending Export (#2826): a later rule's changes
                    // join the proposal its group's lead made, as the run merges them.
                    if (result.Outbound.ProposedExports.Find(pe => pe.ConnectedSystemId == entry.ConnectedSystemId &&
                            pe.SourceMetaverseObjectId == entry.MetaverseObjectId &&
                            pe.ChangeType is PendingExportChangeType.Create or PendingExportChangeType.Update) is { } groupProposal)
                    {
                        groupProposal.AttributeValueChanges.AddRange(entry.AttributeChanges);
                        groupProposal.ReEnablesAccount |= entry.ReEnablesAccount;
                        break;
                    }

                    result.Outbound.ProposedExports.Add(new PendingExport
                    {
                        ChangeType = entry.EffectiveChangeType!.Value,
                        ConnectedSystemId = entry.ConnectedSystemId,
                        ConnectedSystemObjectId = entry.WouldJoinCsoId ?? entry.ExistingTargetCsoId,
                        SourceMetaverseObjectId = entry.MetaverseObjectId,
                        AttributeValueChanges = new(entry.AttributeChanges),
                        ReEnablesAccount = entry.ReEnablesAccount
                    });
                    break;

                case OutboundPreviewEntryKind.Deprovisioning
                    when entry.DeprovisioningDecision?.Action == OutOfScopeDeprovisioningAction.StageDeprovisioningExport:
                    result.Outbound.ProposedExports.Add(new PendingExport
                    {
                        ChangeType = entry.DeprovisioningDecision.Value.ExportChangeType,
                        ConnectedSystemId = entry.ConnectedSystemId,
                        ConnectedSystemObjectId = entry.ExistingTargetCsoId,
                        SourceMetaverseObjectId = entry.MetaverseObjectId
                    });
                    break;

                // A cancelled provisioning proposes no export: nothing exists in the target system, so there
                // is nothing to stage. It is still surfaced in the outcome tree, by BuildOutboundOutcomeNodes.
                case OutboundPreviewEntryKind.ProvisioningCancelled:
                    break;
            }
        }
    }

    /// <summary>
    /// Builds the outbound outcome nodes in the real tree's shape: a Provisioned node (with the staged
    /// Pending Export nested beneath) where the preview would create a target object, a Pending Export
    /// node where it would update one, a Deprovision Queued node where an out-of-scope object would
    /// have a Delete staged, and a Target Disconnected node where it would be disconnected instead.
    /// </summary>
    /// <param name="rootSiblings">Where the run records a cancelled provisioning when the other nodes nest under an Attribute
    /// Flow child: at root level, beside it, as the run records it on the object's own item. Null puts it with the others.</param>
    /// <param name="driftCorrection">The synchronised object and the changes of the drift correction the run would stage for it,
    /// when it would. The run stages the correction before it evaluates exports, and an Update for the same object merges into the
    /// correction's Pending Export, so the Drift Correction outcome records the correction and a Pending Export queued node counts
    /// only what the merge adds that the Pending Export did not already carry (#3214, #3227); none where it adds nothing.</param>
    private static void BuildOutboundOutcomeNodes(
        List<SyncOutcomeNode> siblings,
        OutboundPreviewResult outbound,
        IReadOnlyDictionary<int, string> connectedSystemNames,
        List<SyncOutcomeNode>? rootSiblings = null,
        (Guid ConnectedSystemObjectId, IReadOnlyList<PendingExportAttributeValueChange> Changes)? driftCorrection = null)
    {
        // The run records one Pending Export queued outcome per Pending Export, and an account has one: several rules staging an
        // Update for it in one evaluation (a rule starting to cover it, and the clears of one that stopped) are one node here
        // too, in the position of the first, counting all their changes and naming a rule only while one rule contributed (#3214).
        var updateNodesByAccount = new Dictionary<Guid, SyncOutcomeNode>();

        // What the correction's Pending Export carries, which each rule's Update for that object adds to as it merges in, so a
        // later rule restating an earlier one's change adds nothing, as in the run.
        var correctedObjectId = driftCorrection?.ConnectedSystemObjectId;
        var queuedForCorrectedObject = driftCorrection is { } correction ? new List<PendingExportAttributeValueChange>(correction.Changes) : null;

        // The one place an Update's node is built, or extended with a later rule's changes to the same account, counting
        // <paramref name="changeCount"/> of the entry's changes.
        void AddOrExtendUpdateNode(OutboundPreviewEntry entry, string? systemName, int changeCount)
        {
            if (entry.ExistingTargetCsoId is { } accountId && entry.EffectiveChangeType == PendingExportChangeType.Update &&
                updateNodesByAccount.TryGetValue(accountId, out var accountUpdateNode))
            {
                accountUpdateNode.DetailCount = (accountUpdateNode.DetailCount ?? 0) + changeCount;
                accountUpdateNode.SyncRuleId = null;
                accountUpdateNode.SyncRuleName = null;
                return;
            }

            var updateNode = new SyncOutcomeNode
            {
                OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated,
                TargetEntityDescription = systemName,
                SyncRuleId = entry.SyncRuleId,
                SyncRuleName = entry.SyncRuleName,
                DetailCount = changeCount,
                DetailMessage = entry.ConnectedSystemId.ToString(),
                StagedChangeType = entry.EffectiveChangeType,
                Ordinal = siblings.Count
            };
            if (entry.ReEnablesAccount)
            {
                updateNode.Children.Add(new SyncOutcomeNode
                {
                    OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.AccountReEnableQueued,
                    TargetEntityDescription = systemName,
                    DetailMessage = entry.ConnectedSystemId.ToString(),
                    Ordinal = 0
                });
            }
            siblings.Add(updateNode);
            if (entry.EffectiveChangeType == PendingExportChangeType.Update && entry.ExistingTargetCsoId is { } firstStagedAccountId)
                updateNodesByAccount[firstStagedAccountId] = updateNode;
        }

        foreach (var entry in outbound.Entries)
        {
            connectedSystemNames.TryGetValue(entry.ConnectedSystemId, out var systemName);

            switch (entry.Kind)
            {
                case OutboundPreviewEntryKind.Staging when entry.EffectiveChangeType == PendingExportChangeType.Create:
                    var provisioned = new SyncOutcomeNode
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned,
                        TargetEntityDescription = systemName,
                        SyncRuleId = entry.SyncRuleId,
                        SyncRuleName = entry.SyncRuleName,
                        Ordinal = siblings.Count
                    };
                    provisioned.Children.Add(new SyncOutcomeNode
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportCreated,
                        TargetEntityDescription = systemName,
                        DetailCount = entry.AttributeChanges.Count,
                        DetailMessage = entry.ConnectedSystemId.ToString(),
                        StagedChangeType = entry.EffectiveChangeType,
                        Ordinal = 0
                    });
                    siblings.Add(provisioned);
                    break;

                // An Update for the object a drift correction is staged for merges into the correction's Pending Export, so only what the
                // merge adds to it is counted, and nothing is built where it adds nothing (#3227).
                case OutboundPreviewEntryKind.Staging when entry.EffectiveChangeType == PendingExportChangeType.Update &&
                                                          queuedForCorrectedObject != null && entry.ExistingTargetCsoId == correctedObjectId:
                    var addedToCorrection = SyncEngine.ChangesNotAlreadyQueued(entry.AttributeChanges, queuedForCorrectedObject);
                    queuedForCorrectedObject.AddRange(addedToCorrection);
                    if (addedToCorrection.Count > 0 || entry.ReEnablesAccount)
                        AddOrExtendUpdateNode(entry, systemName, addedToCorrection.Count);
                    break;

                case OutboundPreviewEntryKind.Staging when entry.EffectiveChangeType == PendingExportChangeType.Update && entry.AttributeChanges.Count > 0 &&
                                                          entry.ExistingTargetCsoId is { } stagedAccountId && updateNodesByAccount.ContainsKey(stagedAccountId):
                    AddOrExtendUpdateNode(entry, systemName, entry.AttributeChanges.Count);
                    break;

                case OutboundPreviewEntryKind.Staging when entry.EffectiveChangeType.HasValue && (entry.AttributeChanges.Count > 0 || entry.ReEnablesAccount):
                    AddOrExtendUpdateNode(entry, systemName, entry.AttributeChanges.Count);
                    break;

                // A Disconnect stages nothing, but the real run still records the disconnection on the object's item
                // (#1966), so the preview proposes the same node and no export.
                case OutboundPreviewEntryKind.Deprovisioning
                    when entry.DeprovisioningDecision?.Action == OutOfScopeDeprovisioningAction.Disconnect:
                    siblings.Add(new SyncOutcomeNode
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected,
                        TargetEntityId = entry.ExistingTargetCsoId,
                        TargetEntityDescription = systemName,
                        SyncRuleId = entry.SyncRuleId,
                        SyncRuleName = entry.SyncRuleName,
                        DetailMessage = entry.ConnectedSystemId.ToString(),
                        Ordinal = siblings.Count
                    });
                    break;

                case OutboundPreviewEntryKind.Deprovisioning
                    when entry.DeprovisioningDecision?.Action == OutOfScopeDeprovisioningAction.StageDeprovisioningExport:
                    siblings.Add(new SyncOutcomeNode
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.DeprovisionQueued,
                        TargetEntityDescription = systemName,
                        SyncRuleId = entry.SyncRuleId,
                        SyncRuleName = entry.SyncRuleName,
                        // A scope exit's Delete carries no attribute changes (unlike a deletion cascade's, which
                        // carries the target's secondary external id), and the real run records that count (#1964).
                        DetailCount = 0,
                        DetailMessage = entry.ConnectedSystemId.ToString(),
                        StagedChangeType = entry.DeprovisioningDecision.Value.ExportChangeType,
                        Ordinal = siblings.Count
                    });
                    break;

                // The run leaves a join an import rule holds in place and records why, on the same item (#3170); the preview
                // proposes the same node, attributed to the same rule, and no export.
                case OutboundPreviewEntryKind.JoinKept when entry.JoinKept is { } joinKept:
                    siblings.Add(new SyncOutcomeNode
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept,
                        TargetEntityId = joinKept.ConnectedSystemObjectId,
                        TargetEntityDescription = systemName,
                        SyncRuleId = joinKept.ExportSyncRuleId ?? joinKept.HoldingImportSyncRuleId,
                        SyncRuleName = joinKept.ExportSyncRuleName ?? joinKept.HoldingImportSyncRuleName,
                        DetailMessage = joinKept.DescribeForAdministrator(),
                        Ordinal = siblings.Count
                    });
                    break;

                case OutboundPreviewEntryKind.ProvisioningCancelled:
                    var cancelledSiblings = rootSiblings ?? siblings;
                    cancelledSiblings.Add(new SyncOutcomeNode
                    {
                        OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
                        TargetEntityDescription = systemName,
                        SyncRuleId = entry.SyncRuleId,
                        SyncRuleName = entry.SyncRuleName,
                        DetailMessage = entry.ConnectedSystemId.ToString(),
                        Ordinal = cancelledSiblings.Count
                    });
                    break;
            }

            // Changes queued on the target's Pending Export that the run would withdraw, because the target already
            // holds the values (#2001). The run records them after what it stages for the object, whether or not it
            // stages anything new, so the node follows the entry's own export node.
            if (entry is { Kind: OutboundPreviewEntryKind.Staging or OutboundPreviewEntryKind.JoinKept, WithdrawnChanges.Count: > 0 })
            {
                siblings.Add(new SyncOutcomeNode
                {
                    OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.PendingExportChangesWithdrawn,
                    TargetEntityId = entry.ExistingTargetCsoId,
                    TargetEntityDescription = systemName,
                    SyncRuleId = entry.SyncRuleId,
                    SyncRuleName = entry.SyncRuleName,
                    DetailCount = entry.WithdrawnChanges.Count,
                    DetailMessage = entry.ConnectedSystemId.ToString(),
                    Ordinal = siblings.Count
                });
            }
        }

        // Accounts another export rule would take over as the object leaves the rule that manages them (#2822). The run
        // records each after what it stages for the object, so they follow the entries.
        foreach (var handOver in outbound.HandOvers)
        {
            connectedSystemNames.TryGetValue(handOver.ConnectedSystemId, out var systemName);
            siblings.Add(new SyncOutcomeNode
            {
                OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.HandedToAnotherExportRule,
                TargetEntityId = handOver.ConnectedSystemObjectId,
                TargetEntityDescription = systemName,
                SyncRuleId = handOver.CoveringSyncRuleId,
                SyncRuleName = handOver.CoveringSyncRuleName,
                DetailMessage = handOver.DescribeForAdministrator(),
                Ordinal = siblings.Count
            });
        }

        // Values a rule set to Recall its values would clear from an account it would stop covering (#2826), recorded after
        // the Update that carries the clears, as the run records them.
        foreach (var recall in outbound.Recalls)
        {
            connectedSystemNames.TryGetValue(recall.ConnectedSystemId, out var systemName);
            siblings.Add(new SyncOutcomeNode
            {
                OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.ExportRuleValuesRecalled,
                TargetEntityId = recall.ConnectedSystemObjectId,
                TargetEntityDescription = systemName,
                SyncRuleId = recall.SyncRuleId,
                SyncRuleName = recall.SyncRuleName,
                DetailMessage = recall.DescribeForAdministrator(),
                Ordinal = siblings.Count
            });
        }
    }

    /// <summary>
    /// A Connected System id to name lookup from the export evaluation cache's rules, matching how the
    /// real outcome builder resolves target names (the entries deliberately carry ids, not entity graphs).
    /// </summary>
    private static Dictionary<int, string> BuildConnectedSystemNameLookup(ExportEvaluationCache cache)
    {
        return cache.ExportRulesByMvoTypeId.Values
            .SelectMany(rules => rules)
            .Where(sr => sr.ConnectedSystem != null)
            .GroupBy(sr => sr.ConnectedSystemId)
            .ToDictionary(g => g.Key, g => g.First().ConnectedSystem.Name);
    }

    /// <summary>
    /// Maps one pending Metaverse attribute value change into the inbound summary's display shape.
    /// </summary>
    /// <summary>
    /// Names the Metaverse Object a preview's inbound summary is about (#1530): its type, and its name as it stands.
    /// </summary>
    /// <summary>
    /// Records on the inbound summary the join a match would make, and what it would be made on (#2052).
    /// </summary>
    private static void RecordWouldJoin(SyncPreviewInboundSummary inbound, ImportMatch match)
    {
        inbound.WouldJoinMetaverseObjectId = match.MetaverseObject.Id;
        inbound.WouldJoinObjectMatchingRuleId = match.Rule.Id > 0 ? match.Rule.Id : null;
        inbound.WouldJoinObjectMatchingRuleDescription = match.Rule.DescribeComparison();
        inbound.WouldJoinMatchedValue = match.MatchedValue;
    }

    /// <summary>
    /// Puts the rule and value a predicted join would be made on (#2052) on its Joined node, as the run records them on its
    /// Joined outcome.
    /// </summary>
    private static void CopyWouldJoinMatch(SyncOutcomeNode joinedNode, SyncPreviewInboundSummary inbound)
    {
        joinedNode.ObjectMatchingRuleId = inbound.WouldJoinObjectMatchingRuleId;
        joinedNode.ObjectMatchingRuleDescriptionSnapshot = inbound.WouldJoinObjectMatchingRuleDescription;
        joinedNode.MatchedValue = inbound.WouldJoinMatchedValue;
    }

    /// <summary>
    /// The object waiting to be provisioned a predicted join would take the place of (#3318), as the run finds it
    /// (<see cref="ObjectMatchingServer.FindReplaceablePendingProvisioningAsync"/>); null when there is none. The preview's
    /// names are those of systems with export rules, so the system's own name is looked up when it is not among them: the
    /// run names it on the outcome that records the replacement.
    /// </summary>
    private static async Task<ConnectedSystemObject?> FindReplacedPendingProvisioningAsync(ConnectedSystemObject cso, Guid matchedMvoId,
        CsoPreviewContext context)
    {
        var replaced = await ObjectMatchingServer.FindReplaceablePendingProvisioningAsync(context.GuardedRepository, cso.ConnectedSystemId,
            matchedMvoId, cso.TypeId);
        if (replaced != null && !context.SystemNames.ContainsKey(replaced.ConnectedSystemId) &&
            (await context.GuardedRepository.GetConnectedSystemNamesAsync()).TryGetValue(replaced.ConnectedSystemId, out var name))
            context.SystemNames[replaced.ConnectedSystemId] = name;
        return replaced;
    }

    /// <summary>
    /// The run removes the object waiting to be provisioned a join takes the place of (#3318) before it evaluates the page's
    /// exports, so the preview's cache forgets it too, once the cache holds the matched Metaverse Object, and the joined
    /// account then takes its place there.
    /// </summary>
    private static void ForgetReplacedPendingProvisioning(ConnectedSystemObject? replaced, Guid matchedMvoId, CsoPreviewContext context)
    {
        if (replaced == null)
            return;

        var key = (matchedMvoId, replaced.ConnectedSystemId);
        if (context.Cache.CsoLookup.TryGetValue(key, out var cached) && cached.Id == replaced.Id)
            context.Cache.CsoLookup.Remove(key);
        context.Cache.Coverage?.Remove(replaced.Id);
        context.Cache.CsoIdsWithPersistedPendingExports?.Remove(replaced.Id);
    }

    /// <summary>
    /// Records a predicted join's replacement of an object waiting to be provisioned (#3318) as the run records it: a
    /// ProvisioningCancelled outcome beneath the Joined one, naming the Connected System and the waiting object's type.
    /// </summary>
    private static void AddReplacedPendingProvisioningNode(ConnectedSystemObject? replaced, SyncOutcomeNode joinedNode, CsoPreviewContext context)
    {
        if (replaced == null)
            return;

        context.SystemNames.TryGetValue(replaced.ConnectedSystemId, out var systemName);
        joinedNode.Children.Add(new SyncOutcomeNode
        {
            OutcomeType = ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
            TargetEntityDescription = systemName,
            DetailMessage = SyncOutcomeBuilder.FormatCsoLinkDetailMessage(replaced.ConnectedSystemId,
                context.ObjectTypes.FirstOrDefault(objectType => objectType.Id == replaced.TypeId)?.Name),
            Ordinal = joinedNode.Children.Count
        });
    }

    private static void DescribeMetaverseObject(SyncPreviewInboundSummary inbound, MetaverseObject mvo)
    {
        inbound.MetaverseObjectTypeId = mvo.Type?.Id;
        inbound.MetaverseObjectTypeName = mvo.Type?.Name;
        inbound.MetaverseObjectDisplayName = ObjectNaming.FirstPresent(mvo.Name);
    }

    /// <summary>
    /// Records a departing object's recall in the inbound summary (#1530), additions then removals as Attribute Flow's
    /// are, so the values withdrawn (and any surviving contributor's taking their place) can be stated per attribute.
    /// </summary>
    private static void RecordMetaverseChanges(SyncPreviewResult result, IEnumerable<MetaverseObjectAttributeValue> additions,
        IEnumerable<MetaverseObjectAttributeValue> removals)
    {
        result.Inbound ??= new SyncPreviewInboundSummary();
        result.Inbound.AttributeFlowChanges.AddRange(additions.Select(addition => BuildAttributeFlowChange(addition, isAddition: true)));
        result.Inbound.AttributeFlowChanges.AddRange(removals.Select(removal => BuildAttributeFlowChange(removal, isAddition: false)));
    }

    private static SyncPreviewAttributeFlowChange BuildAttributeFlowChange(MetaverseObjectAttributeValue value, bool isAddition)
    {
        return new SyncPreviewAttributeFlowChange
        {
            AttributeId = value.AttributeId,
            AttributeName = value.Attribute?.Name ?? string.Empty,
            IsAddition = isAddition,
            Value = RenderValue(value),
            SyncRuleId = value.ContributedBySyncRuleId ?? value.ContributedBySyncRule?.Id,
            SyncRuleName = value.ContributedBySyncRule?.Name
        };
    }

    /// <summary>
    /// Renders an attribute value for display, without the attribute-name prefix the entity's own
    /// ToString carries.
    /// </summary>
    private static string? RenderValue(MetaverseObjectAttributeValue value) => PreviewValueRenderer.Render(value);

    #endregion
}
