// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using JIM.Application.Diagnostics;
using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Application.Servers;
using JIM.Application.Services;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Exceptions;
using JIM.Models.Interfaces;
using JIM.Models.Localisation;
using JIM.Models.Staging;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace JIM.Worker.Processors;

/// <summary>
/// Pending Export reconciliation: the confirming import's check that what was exported is what the Connected System now
/// holds. It runs as each update batch of the save phase is saved (#2908), so it judges each object from the values the
/// import holds for it, exactly as saved, while they are still in memory, and writes the outcomes it merges onto that
/// batch's execution items before the next batch. An object whose held values cannot be shown to be what was saved is
/// reloaded from the database, as every object used to be. Each batch's Pending Exports are loaded as the batch is reached
/// (#2521), never every one the Connected System has at once.
/// </summary>
public partial class SyncImportTaskProcessor
{
    /// <summary>
    /// One run's reconciliation: what it was handed once, and what it has decided so far.
    /// </summary>
    private sealed class PendingExportReconciliationRun
    {
        public required bool DatabaseFoldsCaseLikeIdentifierKey { get; init; }

        public required int PageSize { get; init; }

        /// <summary>
        /// Objects with a Pending Export that the save phase holds more than once: a Delta Import can update an object and
        /// then be told it was deleted under another Object Type (#2049), on the same page or a later one. Each is reconciled
        /// once, reloaded after every batch is saved, as all objects were before #2908. No batch loads their Pending Exports;
        /// they are loaded once, when they are reconciled. A Full Import that saves each unit as it goes (#2521) sets them
        /// for each unit, and reconciles them once that unit is saved.
        /// </summary>
        public required IReadOnlySet<Guid> DeferredIds { get; set; }

        /// <summary>
        /// The Pending Exports of the save batch being reconciled, by object, loaded as the batch is reached (#2521). Every
        /// other batch's are released: at 525,000 objects the whole Connected System's held 9.8 million value changes.
        /// </summary>
        public IReadOnlyDictionary<Guid, PendingExport> BatchPendingExportsByCsoId { get; set; } = new Dictionary<Guid, PendingExport>();

        /// <summary>
        /// The next batch's Pending Exports, loading on a context of their own while the current batch is saved and
        /// reconciled, so the load overlaps the run's own work as the whole-system load once did. Null when the import was
        /// given no context factory, or there is no next batch.
        /// </summary>
        public (HashSet<Guid> CsoIds, Task<Dictionary<Guid, PendingExport>> Load)? NextBatchPendingExports { get; set; }

        /// <summary>The Pending Exports loaded for reconciliation over the run, and the most in one load.</summary>
        public int PendingExportsLoaded;
        public int LargestPendingExportLoad;

        /// <summary>
        /// For each deferred object, the first execution item from the import that names it, which its outcomes merge onto.
        /// </summary>
        public Dictionary<Guid, ActivityRunProfileExecutionItem> DeferredImportItems { get; } = [];

        /// <summary>
        /// The totals of the execution items raised for objects the import did not change (so had none of their own),
        /// already written with their batch, and still to be counted in the Activity's totals with the run's remaining
        /// items, as they always were counted. Held as counts, so the items themselves are released with their batch
        /// (#2521). Empty where the repository records items on the Activity instead (the in-memory one).
        /// </summary>
        public ExecutionItemTotals RaisedItemTotals { get; } = new();

        public Dictionary<ReconciliationReloadReason, int> ReloadsByReason { get; } = [];

        /// <summary>
        /// The objects the Connector reported the target deleted this run, and the run marks deleted: an exported removal of a
        /// reference to one, on any object, is confirmed by the deletion (#3053; <see cref="SyncEngine.IsRemovalOfReferenceToDeletedObject"/>).
        /// Empty on a Full Import, whose objects are read whole, so what they refer to is read too.
        /// </summary>
        public IReadOnlySet<Guid> DeletedObjectIds { get; init; } = new HashSet<Guid>();

        /// <summary>The objects reconciled this run, so a removal confirmed by a deletion is not judged twice.</summary>
        public ConcurrentDictionary<Guid, byte> ReconciledObjectIds { get; } = new();

        public int ReconciledCount;
        public int JudgedFromHeldValuesCount;
        public int ReloadedCount;
        public int BatchCount;
        public int TotalConfirmed;
        public int TotalRetry;
        public int TotalHeld;
        public int TotalHeldForExchange;
        public int TotalHeldForSettling;
        public int TotalReleased;
        public int ExportsDeleted;
    }

    /// <summary>
    /// The instant after which an export is still inside the settling window this Connected System's Connector declares
    /// (<see cref="IConnectorExportSettling"/>, #3210), or null when it declares none, which is every Connector whose
    /// Connected System is not eventually consistent. Null until <see cref="RecordExportSettlingCutoffAtImportStart"/> runs.
    /// </summary>
    private DateTime? _exportSettlingCutoff;

    /// <summary>
    /// When this import began reading (UTC), recorded by <see cref="RecordExportSettlingCutoffAtImportStart"/>: the instant
    /// a Pending Export's run of imports that found an exported change not confirmed is dated by (#3247), so every object
    /// the import reports is dated alike, however late in the run it is judged.
    /// </summary>
    private DateTime _importStartedAt;

    /// <summary>
    /// Works out, before the Connector reads anything, which exports this import is too early to judge (#3210). What an
    /// import returns can be as old as its start, so the Connector's settling window is measured back from here and not
    /// from when each object is reconciled: an object read nine minutes after its export is no less stale for being
    /// judged two minutes later.
    /// </summary>
    private void RecordExportSettlingCutoffAtImportStart()
    {
        var window = (_connector as IConnectorExportSettling)?.ExportSettlingWindow;
        _importStartedAt = _time.GetUtcNow().UtcDateTime;
        _exportSettlingCutoff = SyncEngine.GetExportSettlingCutoff(window, _importStartedAt);
        if (_exportSettlingCutoff is { } cutoff)
            Log.Debug("RecordExportSettlingCutoffAtImportStart: The Connector of Connected System {ConnectedSystemId} declares an export settling " +
                "window of {Window}; an exported change this import does not show is held if it was last exported after {Cutoff:o}",
                _connectedSystem.Id, window, cutoff);
    }

    /// <summary>
    /// What an object reconciliation may judge from memory held immediately before its batch was saved: its values, and the
    /// additions and removals the save was about to write.
    /// </summary>
    internal sealed record ValuesBeforeSave(
        IReadOnlyList<ConnectedSystemObjectAttributeValue> Held,
        IReadOnlyList<ConnectedSystemObjectAttributeValue> Additions,
        IReadOnlyList<ConnectedSystemObjectAttributeValue> Removals);

    /// <summary>
    /// Readies reconciliation for the run: whether the Connected System has any Pending Export at all, which objects are
    /// saved more than once, whether the database folds case as JIM does, and the page size. Null when there is nothing to
    /// reconcile. Loads no Pending Export: each save batch loads its own (<see cref="LoadBatchPendingExportsAsync"/>).
    /// </summary>
    /// <param name="updatedCsoIds">The id of each object the save phase updates, once for each time it is saved.</param>
    private async Task<PendingExportReconciliationRun?> BeginPendingExportReconciliationAsync(IReadOnlyCollection<Guid> updatedCsoIds)
    {
        var updatedCount = updatedCsoIds.Count;
        if (updatedCount == 0)
            return null;

        // Read once the run's deletes are settled: a Delta Import's withheld ones are put back before its save phase, and a
        // delete a later page superseded leaves its object as it was.
        var deletedObjectIds = _connectorReportedDeletes
            .Where(delete => delete.Cso.Status == ConnectedSystemObjectStatus.Obsolete && delete.StatusBefore != ConnectedSystemObjectStatus.Obsolete)
            .Select(delete => delete.Cso.Id)
            .ToHashSet();

        // An object the Connector reports deleted has nothing left to export to: an exported Delete is confirmed by the
        // deletion itself, and anything else staged for it is moot. Cleared as a Full Import's deletion detection clears
        // the Pending Exports of an object it finds gone (ApplyDeletionCandidatesAsync); left in place, an exported Delete
        // waited for a confirmation reconciliation never gives (it confirms attribute changes, and a Delete has none) and
        // outlived its object once synchronisation deleted it (#3053).
        //
        // A Delete JIM sent is confirmed by the deletion, and the object's deletion item records which export it confirms,
        // as reconciliation records each attribute change it confirms; without it, the walk from the import that caused
        // the Delete ends at the Delete (#3087).
        if (deletedObjectIds.Count > 0)
        {
            var cleared = await _syncRepo.DeletePendingExportsOfDeletedObjectsAsync([.. deletedObjectIds]);
            // Keyed by object, the last report winning, as the run settles a delete a later page reported again.
            var deletionItems = new Dictionary<Guid, (ActivityRunProfileExecutionItem Item, ConnectedSystemObject Cso)>();
            foreach (var delete in _connectorReportedDeletes.Where(delete => deletedObjectIds.Contains(delete.Cso.Id)))
                deletionItems[delete.Cso.Id] = (delete.ExecutionItem, delete.Cso);
            var confirmedDeletes = RecordDeletesConfirmedByObjectDeletion(cleared, deletionItems);
            if (cleared.Count > 0)
                Log.Information("BeginPendingExportReconciliationAsync: Cleared {Count} Pending Export(s) of {DeletedCount} object(s) the Connector " +
                    "reported deleted; the deletions confirmed {ConfirmedDeletes} exported Delete(s)", cleared.Count, deletedObjectIds.Count, confirmedDeletes);
        }

        // Asked of the database as the save phase starts, as the Pending Exports were once loaded here: a Pending Export
        // deletion detection, or the clearing above, has just removed is not one to reconcile.
        int pendingExportCount;
        using (Diagnostics.Sync.StartSpan("CountPendingExports"))
        {
            pendingExportCount = await _syncRepo.GetPendingExportsCountAsync(_connectedSystem.Id);
        }

        if (pendingExportCount == 0)
        {
            Log.Debug("BeginPendingExportReconciliationAsync: No Pending Exports found for Connected System {ConnectedSystemId}. Skipping reconciliation",
                _connectedSystem.Id);
            return null;
        }

        // Once per run (#2669): reconciliation asks the database to match references ignoring case only when its lower()
        // folds case as JIM's identifier comparison does; otherwise those references are loaded and compared in .NET. The
        // same plan is followed for objects judged from memory, so their verdicts and recorded values are a probe's.
        var databaseFoldsCaseLikeIdentifierKey = await _syncRepo.DoesDatabaseFoldCaseLikeIdentifierKeyAsync();
        if (!databaseFoldsCaseLikeIdentifierKey)
            Log.Warning("BeginPendingExportReconciliationAsync: The database's lower() does not fold case as JIM does; references compared " +
                "ignoring case are loaded in full for reconciliation rather than probed");

        var pageSize = await _syncServer.GetSyncPageSizeAsync();
        Log.Information("BeginPendingExportReconciliationAsync: The Connected System has {PendingExportCount} Pending Exports; those of the {UpdatedCount} " +
            "updated Connected System Objects are loaded and reconciled as each update batch is saved; objects reloaded from the database are read " +
            "in pages of {PageSize}", pendingExportCount, updatedCount, pageSize);

        var deferredIds = await FindObjectsSavedMoreThanOnceWithPendingExportsAsync(updatedCsoIds);

        return new PendingExportReconciliationRun
        {
            DeferredIds = deferredIds,
            DatabaseFoldsCaseLikeIdentifierKey = databaseFoldsCaseLikeIdentifierKey,
            PageSize = pageSize,
            DeletedObjectIds = deletedObjectIds
        };
    }

    /// <summary>
    /// The objects with a Pending Export that the save phase (or a unit's save, #2521) holds more than once, which are
    /// reconciled once each, after it.
    /// </summary>
    /// <param name="updatedCsoIds">The id of each object saved, once for each time it is saved.</param>
    private async Task<IReadOnlySet<Guid>> FindObjectsSavedMoreThanOnceWithPendingExportsAsync(IReadOnlyCollection<Guid> updatedCsoIds)
    {
        // An object saved more than once is in the list more than once, so which those are is read from the ids alone; only
        // they are asked about, and only whether each has a Pending Export (#2521).
        var savedMoreThanOnce = updatedCsoIds
            .GroupBy(id => id)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        IReadOnlySet<Guid> deferredIds = savedMoreThanOnce.Count == 0
            ? new HashSet<Guid>()
            : await _syncRepo.GetConnectedSystemObjectIdsWithPendingExportsAsync(savedMoreThanOnce);
        if (deferredIds.Count > 0)
            Log.Information("BeginPendingExportReconciliationAsync: {Count} Connected System Object(s) with Pending Exports are saved more than once " +
                "this run (updated, then reported deleted under another Object Type); each is reconciled once, after the save phase", deferredIds.Count);
        return deferredIds;
    }

    /// <summary>
    /// Loads the Pending Exports of the update batch about to be saved, so the batch can be reconciled once saved (#2521):
    /// by the ids of its objects, leaving out those reconciled after the save phase. Given the next batch, and a context
    /// factory, it starts loading the next batch's on a context of its own, to be taken up when that batch is reached.
    /// </summary>
    private async Task LoadBatchPendingExportsAsync(PendingExportReconciliationRun run, IReadOnlyCollection<ConnectedSystemObject> csoBatch,
        IReadOnlyCollection<ConnectedSystemObject>? nextBatch = null)
    {
        var csoIds = BatchPendingExportCsoIds(run, csoBatch);
        Dictionary<Guid, PendingExport> loaded;
        using (var span = Diagnostics.Sync.StartSpan("LoadBatchPendingExports").SetTag("csoCount", csoIds.Count))
        {
            var prefetched = run.NextBatchPendingExports is { } next && next.CsoIds.SetEquals(csoIds) ? next.Load : null;
            loaded = prefetched != null
                ? await prefetched
                : csoIds.Count == 0 ? [] : await _syncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(csoIds);
            span.SetTag("prefetched", prefetched != null);
            span.SetTag("pendingExportCount", loaded.Count);
            span.SetSuccess();
        }

        run.NextBatchPendingExports = null;
        run.BatchPendingExportsByCsoId = loaded;
        run.PendingExportsLoaded += loaded.Count;
        run.LargestPendingExportLoad = Math.Max(run.LargestPendingExportLoad, loaded.Count);

        if (nextBatch == null || _dbContextFactory == null)
            return;

        var nextCsoIds = BatchPendingExportCsoIds(run, nextBatch);
        if (nextCsoIds.Count > 0)
            run.NextBatchPendingExports = (nextCsoIds, LoadPendingExportsOnOwnContextAsync(_dbContextFactory, nextCsoIds));
    }

    private static HashSet<Guid> BatchPendingExportCsoIds(PendingExportReconciliationRun run, IEnumerable<ConnectedSystemObject> csoBatch) =>
        csoBatch.Select(cso => cso.Id).Where(id => !run.DeferredIds.Contains(id)).ToHashSet();

    /// <summary>
    /// Loads Pending Exports on a context of their own, so the load can run while the import's own context works. The
    /// batches are disjoint and reconciliation writes only its own batch's Pending Exports, so what is read here is what a
    /// load on the import's context would read once the batch is reached.
    /// </summary>
    private static Task<Dictionary<Guid, PendingExport>> LoadPendingExportsOnOwnContextAsync(
        IDbContextFactory<JIM.PostgresData.JimDbContext> dbContextFactory, IReadOnlyCollection<Guid> csoIds) =>
        Task.Run(async () =>
        {
            await using var context = await dbContextFactory.CreateDbContextAsync();
            var repository = new JIM.PostgresData.PostgresDataRepository(context);
            return await repository.Sync.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(csoIds);
        });

    /// <summary>
    /// Takes, for each object of the batch with a Pending Export that this run's hydration loaded whole, what it holds and
    /// what the save is about to write, so <see cref="WhyNotHeldAsSaved"/> can show afterwards that it holds exactly what
    /// was saved. Taken immediately before the save, which empties the pending lists.
    /// </summary>
    private Dictionary<ConnectedSystemObject, ValuesBeforeSave> CaptureValuesBeforeSave(PendingExportReconciliationRun run,
        IEnumerable<ConnectedSystemObject> csoBatch) =>
        csoBatch
            .Where(cso => run.BatchPendingExportsByCsoId.ContainsKey(cso.Id) && !run.DeferredIds.Contains(cso.Id) &&
                          _connectedSystemObjectsLoadedWhole.Contains(cso) && !cso.IsPartiallyLoaded)
            .ToDictionary(cso => cso,
                cso => new ValuesBeforeSave([.. cso.AttributeValues], [.. cso.PendingAttributeValueAdditions], [.. cso.PendingAttributeValueRemovals]),
                (IEqualityComparer<ConnectedSystemObject>)ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Why an object's values in memory cannot stand in for the database's once its batch is saved, or null when they can.
    /// They can when the object was loaded whole by this run and compared in no other way (<paramref name="beforeSave"/> was
    /// taken), and after the save it holds exactly what the save wrote: the values it held, less those removed by id, plus
    /// those added. The database then holds the same, because nothing else in the run writes an updated object's values,
    /// with one exception: the cross-batch reference fix-up, which resolves outstanding references after the creates and
    /// before the updates, so an object that held one is reloaded whenever the fix-up resolved anything.
    /// </summary>
    /// <param name="cso">The object, after its batch was saved.</param>
    /// <param name="beforeSave">What it held immediately before the save, or null when it was not loaded whole by this run.</param>
    /// <param name="referencesResolvedSinceHydration">Whether the cross-batch reference fix-up resolved any value this run.</param>
    internal static ReconciliationReloadReason? WhyNotHeldAsSaved(ConnectedSystemObject cso, ValuesBeforeSave? beforeSave,
        bool referencesResolvedSinceHydration)
    {
        if (beforeSave == null)
            return ReconciliationReloadReason.NotLoadedWholeByThisRun;

        if (cso.IsPartiallyLoaded)
            return ReconciliationReloadReason.LoadedInPart;

        // The database removes by id, and an addition removed again is written and then not taken back (the writer deletes
        // before it inserts), where memory drops it: neither can be shown equal, so either is reloaded.
        var additions = new HashSet<ConnectedSystemObjectAttributeValue>(beforeSave.Additions, ReferenceEqualityComparer.Instance);
        if (beforeSave.Removals.Any(removal => removal.Id == Guid.Empty || additions.Contains(removal)))
            return ReconciliationReloadReason.RemovesAValueNotSaved;

        if (referencesResolvedSinceHydration &&
            beforeSave.Held.Any(value => value.ReferenceValueId == null && value.UnresolvedReferenceValue != null))
            return ReconciliationReloadReason.HeldAnOutstandingReference;

        var removedIds = beforeSave.Removals.Select(removal => removal.Id).ToHashSet();
        var expected = new HashSet<ConnectedSystemObjectAttributeValue>(ReferenceEqualityComparer.Instance);
        expected.UnionWith(beforeSave.Held.Where(value => !removedIds.Contains(value.Id)));
        expected.UnionWith(beforeSave.Additions);
        if (cso.AttributeValues.Count != expected.Count || !cso.AttributeValues.All(expected.Contains))
            return ReconciliationReloadReason.ChangesNotAppliedAsSaved;

        // Reconciliation groups an object's values by attribute id, which the database always has.
        if (cso.AttributeValues.Any(value => value.AttributeId == 0))
            return ReconciliationReloadReason.ValueWithoutAttributeId;

        return null;
    }

    /// <summary>
    /// Reconciles the Pending Exports of one just-saved update batch: confirms the exported changes its objects now hold,
    /// marks the rest for retry, deletes or updates each Pending Export accordingly, merges the outcomes onto the batch's
    /// execution items and writes them. Objects whose held values are exactly what was saved are judged from them; any
    /// other is reloaded from the database, in pages of the sync page size, as all of them used to be.
    /// </summary>
    private async Task ReconcileSavedBatchAsync(PendingExportReconciliationRun run, List<ConnectedSystemObject> csoBatch,
        IReadOnlyDictionary<ConnectedSystemObject, ValuesBeforeSave> valuesBeforeSave,
        Dictionary<Guid, ActivityRunProfileExecutionItem> importItemsByCsoId, bool referencesResolvedSinceHydration)
    {
        // An object saved more than once is reconciled once, after the save phase (#2908), against its first item.
        foreach (var (csoId, item) in importItemsByCsoId.Where(pair => run.DeferredIds.Contains(pair.Key)))
            run.DeferredImportItems.TryAdd(csoId, item);

        var withExports = csoBatch.Where(cso => run.BatchPendingExportsByCsoId.ContainsKey(cso.Id) && !run.DeferredIds.Contains(cso.Id)).ToList();
        if (withExports.Count == 0)
            return;

        using var batchSpan = Diagnostics.Sync.StartSpan("ReconcilePendingExports").SetTag("csoCount", withExports.Count);

        var heldAsSaved = new List<ConnectedSystemObject>(withExports.Count);
        var toReload = new List<Guid>();
        foreach (var cso in withExports)
        {
            var reason = WhyNotHeldAsSaved(cso, valuesBeforeSave.GetValueOrDefault(cso), referencesResolvedSinceHydration);
            if (reason == null)
            {
                heldAsSaved.Add(cso);
                continue;
            }

            toReload.Add(cso.Id);
            run.ReloadsByReason[reason.Value] = run.ReloadsByReason.GetValueOrDefault(reason.Value) + 1;
        }

        batchSpan.SetTag("heldAsSavedCount", heldAsSaved.Count);
        batchSpan.SetTag("reloadedCount", toReload.Count);
        await ReconcileObjectsAsync(run, heldAsSaved, toReload, importItemsByCsoId, run.BatchPendingExportsByCsoId);
        batchSpan.SetSuccess();
    }

    /// <summary>
    /// Confirms the exported removals of references to the objects this run learned the target deleted, on the objects the
    /// run did not reconcile (#3053). A target that deletes an object drops it from everything that referred to it, and need
    /// report no change on those: Microsoft Entra ID reports none on a group whose member it deleted, so a Delta Import never
    /// returns the group, and its removal of the member would wait for the next Full Import. Only those removals are judged:
    /// an object the import did not return has nothing else to be judged by. Outcomes are recorded as reconciliation's are,
    /// on an execution item raised for each object.
    /// </summary>
    private async Task ConfirmRemovalsOfReferencesToDeletedObjectsAsync(PendingExportReconciliationRun run)
    {
        if (run.DeletedObjectIds.Count == 0)
            return;

        using var span = Diagnostics.Sync.StartSpan("ConfirmRemovalsOfReferencesToDeletedObjects").SetTag("deletedCount", run.DeletedObjectIds.Count);
        var pendingExports = (await _syncRepo.GetPendingExportsAwaitingRemovalOfReferencesToAsync(_connectedSystem.Id, [.. run.DeletedObjectIds]))
            .Where(pe => pe.ConnectedSystemObjectId is { } id && !run.ReconciledObjectIds.ContainsKey(id) && !run.DeletedObjectIds.Contains(id))
            .ToList();
        if (pendingExports.Count == 0)
        {
            span.SetSuccess();
            return;
        }

        var objectsById = new Dictionary<Guid, ConnectedSystemObject>();
        foreach (var page in pendingExports.Select(pe => pe.ConnectedSystemObjectId!.Value).Chunk(run.PageSize))
            foreach (var cso in await _syncRepo.GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(_connectedSystem.Id, page))
                objectsById[cso.Id] = cso;

        var pendingExportsToDelete = new ConcurrentBag<PendingExport>();
        var pendingExportsToUpdate = new ConcurrentBag<PendingExport>();
        var confirmedAttrChangesToDelete = new ConcurrentBag<PendingExportAttributeValueChange>();
        var raisedItems = new ConcurrentBag<ActivityRunProfileExecutionItem>();
        var modifiedImportItems = new ConcurrentDictionary<Guid, ActivityRunProfileExecutionItem>();
        var confirmedCount = 0;
        foreach (var pendingExport in pendingExports)
        {
            if (!objectsById.TryGetValue(pendingExport.ConnectedSystemObjectId!.Value, out var cso))
                continue;

            var result = new PendingExportReconciliationResult();
            SyncEngine.ConfirmRemovalsOfReferencesToDeletedObjects(pendingExport, run.DeletedObjectIds, result);
            if (!result.HasChanges)
                continue;

            confirmedCount += result.ConfirmedChanges.Count;
            RecordReconciliationResult(run, cso, pendingExport, result, [], pendingExportsToDelete, pendingExportsToUpdate,
                confirmedAttrChangesToDelete, raisedItems, modifiedImportItems);
            run.ReconciledObjectIds.TryAdd(cso.Id, 0);
            Interlocked.Increment(ref run.ReconciledCount);
        }

        Log.Information("ConfirmRemovalsOfReferencesToDeletedObjectsAsync: The target deleted {DeletedCount} object(s); confirmed {ConfirmedCount} " +
            "exported removal(s) of references to them on {ObjectCount} other object(s) this import did not return",
            run.DeletedObjectIds.Count, confirmedCount, raisedItems.Count);

        // The execution items first, so a Pending Export is only ever removed once what confirmed it is recorded (#2908).
        var raised = raisedItems.ToList();
        if (raised.Count > 0)
        {
            var written = raised.ToList();
            if (await FlushImportRpeisAsync(raised, countInActivityTotals: false))
                run.RaisedItemTotals.Add(written);
        }

        await FlushPendingExportChangesAsync(pendingExportsToDelete, pendingExportsToUpdate, confirmedAttrChangesToDelete);
        span.SetTag("confirmedCount", confirmedCount);
        span.SetSuccess();
    }

    /// <summary>
    /// Reconciles the objects saved more than once this run (<see cref="PendingExportReconciliationRun.DeferredIds"/>), once
    /// each, after every batch is saved: reloaded, as every object was reconciled before #2908, with their Pending Exports
    /// loaded now. No batch touched those, so they are as they stood when the save phase began.
    /// </summary>
    private async Task ReconcileDeferredAsync(PendingExportReconciliationRun run)
    {
        if (run.DeferredIds.Count == 0)
            return;

        using var span = Diagnostics.Sync.StartSpan("ReconcilePendingExports").SetTag("csoCount", run.DeferredIds.Count).SetTag("deferred", true);
        run.ReloadsByReason[ReconciliationReloadReason.SavedMoreThanOnce] = run.DeferredIds.Count;
        var pendingExportsByCsoId = await _syncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(run.DeferredIds);
        run.PendingExportsLoaded += pendingExportsByCsoId.Count;
        run.LargestPendingExportLoad = Math.Max(run.LargestPendingExportLoad, pendingExportsByCsoId.Count);
        await ReconcileObjectsAsync(run, [], [.. run.DeferredIds], run.DeferredImportItems, pendingExportsByCsoId);
        span.SetSuccess();
    }

    /// <summary>
    /// Judges each object's Pending Export, those held as saved from memory and the others reloaded, and writes the outcome:
    /// first the execution items (those reconciliation raises, and the outcomes it merges onto the import's), then the
    /// Pending Export changes. Written in that order, a failure part way can leave a recorded outcome whose Pending Export
    /// the next import judges again, never a Pending Export removed with nothing recording why.
    /// </summary>
    private async Task ReconcileObjectsAsync(PendingExportReconciliationRun run, List<ConnectedSystemObject> heldAsSaved, List<Guid> toReload,
        Dictionary<Guid, ActivityRunProfileExecutionItem> importItemsByCsoId, IReadOnlyDictionary<Guid, PendingExport> pendingExportsByCsoId)
    {
        var isFirstBatch = run.BatchCount++ == 0;
        run.JudgedFromHeldValuesCount += heldAsSaved.Count;
        run.ReloadedCount += toReload.Count;

        var csosToJudge = new List<ConnectedSystemObject>(heldAsSaved.Count + toReload.Count);
        var probedValuesByCsoId = new Dictionary<Guid, Dictionary<int, ProbedAttributeValues>>();

        // Judged from memory. The probe plan is the one a reload would follow, and its questions are answered from the values
        // held, so every verdict and every recorded imported value is the probe's (#2669) without asking the database.
        if (heldAsSaved.Count > 0)
        {
            using var heldSpan = Diagnostics.Sync.StartSpan("ReconcileHeldValues").SetTag("csoCount", heldAsSaved.Count);
            var plan = SyncEngine.PlanReconciliationProbes(heldAsSaved.Select(cso => pendingExportsByCsoId[cso.Id]),
                run.DatabaseFoldsCaseLikeIdentifierKey);
            var answers = plan.Questions.Count == 0
                ? []
                : SyncEngine.AnswerReconciliationProbes(plan.Questions,
                    heldAsSaved.ToDictionary(cso => cso.Id, cso => (IReadOnlyList<ConnectedSystemObjectAttributeValue>)cso.AttributeValues));
            IndexProbeAnswers(plan.Questions, answers, probedValuesByCsoId);
            heldSpan.SetTag("probedPairs", plan.Questions.Count);
            heldSpan.SetTag("fullLoadPairs", plan.FullLoadPairCount);
            heldSpan.SetSuccess();
            csosToJudge.AddRange(heldAsSaved);
        }

        // Reloaded, exactly as every object was before #2908.
        foreach (var pageCsoIds in toReload.Chunk(run.PageSize))
            csosToJudge.AddRange(await ReloadForReconciliationAsync(run, pageCsoIds, pendingExportsByCsoId, probedValuesByCsoId));

        // Which of the batch's accounts are still owed a password, read only when it holds a change written with an interim
        // value until an Initial Password is delivered (#2039), and which of its objects still have a change on the Exchange
        // queue, read only when it holds a connector-defined change awaiting Exchange (#2021). Null otherwise, never read.
        IReadOnlySet<Guid>? metaverseObjectIdsOwedPassword;
        IReadOnlySet<Guid>? connectedSystemObjectIdsWithExchangeChange;
        using (var lookupsSpan = Diagnostics.Sync.StartSpan("ReconcilePageLookups"))
        {
            metaverseObjectIdsOwedPassword = await GetMetaverseObjectIdsOwedPasswordForPageAsync(csosToJudge, pendingExportsByCsoId);
            connectedSystemObjectIdsWithExchangeChange = await GetConnectedSystemObjectIdsWithExchangeChangeForPageAsync(csosToJudge, pendingExportsByCsoId);
            lookupsSpan.SetTag("owedPasswordCount", metaverseObjectIdsOwedPassword?.Count ?? 0);
            lookupsSpan.SetTag("exchangeChangeCount", connectedSystemObjectIdsWithExchangeChange?.Count ?? 0);
            lookupsSpan.SetSuccess();
        }

        // Thread-safe collections for the batch's deferred writes.
        var pendingExportsToDelete = new ConcurrentBag<PendingExport>();
        var pendingExportsToUpdate = new ConcurrentBag<PendingExport>();
        var confirmedAttrChangesToDelete = new ConcurrentBag<PendingExportAttributeValueChange>();
        var raisedItems = new ConcurrentBag<ActivityRunProfileExecutionItem>();
        var modifiedImportItems = new ConcurrentDictionary<Guid, ActivityRunProfileExecutionItem>();
        var probeFailures = new ConcurrentQueue<ReconciliationProbeIncompleteException>();
        long reconcileTicksTotal = 0;
        long rpeiTicksTotal = 0;

        // Reconciliation is pure in-memory comparison: every Pending Export is loaded, each object has its own result, the
        // engine's reconciliation methods are stateless, and shared collections and counters are thread-safe.
        using (Diagnostics.Sync.StartSpan("ProcessReconciliation").SetTag("csoCount", csosToJudge.Count))
        {
            Parallel.ForEach(csosToJudge, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, cso =>
            {
                try
                {
                    var perCsoSw = isFirstBatch ? Stopwatch.StartNew() : null;
                    pendingExportsByCsoId.TryGetValue(cso.Id, out var pendingExport);

                    var result = new PendingExportReconciliationResult();
                    _syncEngine.ReconcileCsoAgainstPendingExport(cso, pendingExport, result, metaverseObjectIdsOwedPassword,
                        connectedSystemObjectIdsWithExchangeChange, probedValuesByCsoId.GetValueOrDefault(cso.Id), run.DeletedObjectIds,
                        _exportSettlingCutoff, _unreadableAttributeIdsByCsoId.GetValueOrDefault(cso.Id));
                    run.ReconciledObjectIds.TryAdd(cso.Id, 0);

                    if (isFirstBatch)
                    {
                        Interlocked.Add(ref reconcileTicksTotal, perCsoSw!.ElapsedTicks);
                        perCsoSw.Restart();
                    }

                    RecordReconciliationResult(run, cso, pendingExport, result, importItemsByCsoId, pendingExportsToDelete,
                        pendingExportsToUpdate, confirmedAttrChangesToDelete, raisedItems, modifiedImportItems);

                    if (isFirstBatch && result.HasChanges)
                        Interlocked.Add(ref rpeiTicksTotal, perCsoSw!.ElapsedTicks);

                    Interlocked.Increment(ref run.ReconciledCount);
                }
                catch (ReconciliationProbeIncompleteException ex)
                {
                    // A defect in planning or answering the probe, never a state of the data (#2669): collected and rethrown
                    // below, before anything of this batch is persisted, so the Activity fails rather than leave a change unjudged.
                    probeFailures.Enqueue(ex);
                    Interlocked.Increment(ref run.ReconciledCount);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "ReconcileSavedBatchAsync: Error reconciling Pending Exports for CSO {CsoId}", cso.Id);
                    Interlocked.Increment(ref run.ReconciledCount);
                }
            });

            if (probeFailures.TryPeek(out var firstProbeFailure))
            {
                Log.Error(firstProbeFailure, "ReconcileSavedBatchAsync: {Count} Connected System Object(s) in update batch {Batch} had a change their " +
                    "probed values could not answer; failing the import", probeFailures.Count, run.BatchCount);
                ExceptionDispatchInfo.Capture(firstProbeFailure).Throw();
            }

            if (isFirstBatch)
            {
                var tickFreq = (double)Stopwatch.Frequency;
                Log.Information("ReconcileSavedBatchAsync: First batch timing breakdown: Reconcile: {ReconcileMs:F1}ms, RPEI/Outcome: {RpeiMs:F1}ms " +
                    "(thread-aggregated across {CsoCount} CSOs)", reconcileTicksTotal / tickFreq * 1000.0, rpeiTicksTotal / tickFreq * 1000.0,
                    csosToJudge.Count);
            }
        }

        // The execution items first, so a Pending Export is only ever removed once what confirmed it is recorded (#2908).
        // Items raised here are written now, not with the run's last items: a later batch can still fail the run. They are
        // counted in the Activity's totals with the last items, as before, so the totals do not depend on the batches.
        var raised = raisedItems.ToList();
        if (raised.Count > 0)
        {
            var written = raised.ToList();
            if (await FlushImportRpeisAsync(raised, countInActivityTotals: false))
                run.RaisedItemTotals.Add(written);
        }

        await PersistMergedReconciliationOutcomesAsync(modifiedImportItems.Values.ToList());
        await FlushPendingExportChangesAsync(pendingExportsToDelete, pendingExportsToUpdate, confirmedAttrChangesToDelete);
    }

    /// <summary>
    /// Reloads one page of objects reconciliation cannot judge from memory, probing rather than loading the values of large
    /// multi-valued references (#2669), and adds the probe answers to <paramref name="probedValuesByCsoId"/>.
    /// </summary>
    private async Task<List<ConnectedSystemObject>> ReloadForReconciliationAsync(PendingExportReconciliationRun run,
        IReadOnlyCollection<Guid> pageCsoIds, IReadOnlyDictionary<Guid, PendingExport> pendingExportsByCsoId,
        Dictionary<Guid, Dictionary<int, ProbedAttributeValues>> probedValuesByCsoId)
    {
        // Probe rather than load the values of large multi-valued references (#2669): a group's member attribute would
        // otherwise bring every member's value for a handful of changes (761,000 and 1.73 million values on two pages
        // of a 500,000-user, 25,000-group run). The planner decides which attributes of which objects can be asked
        // about exactly; the database returns the rows that could match each change and, where a verdict depends on
        // it, the value count capped at two; the engine judges them with the same comparison it applies to a full load.
        // What is probed is left out of the load below, decided from the answers so the two can never disagree.
        var probePlan = SyncEngine.PlanReconciliationProbes(
            pageCsoIds.Select(id => pendingExportsByCsoId.GetValueOrDefault(id)).OfType<PendingExport>(),
            run.DatabaseFoldsCaseLikeIdentifierKey);
        using (var probeSpan = Diagnostics.Sync.StartSpan("ReconcileProbeValues"))
        {
            var answers = probePlan.Questions.Count == 0
                ? []
                : await _syncRepo.GetReconciliationProbeValuesAsync(probePlan.Questions);
            IndexProbeAnswers(probePlan.Questions, answers, probedValuesByCsoId);

            probeSpan.SetTag("probedPairs", probePlan.Questions.Count);
            probeSpan.SetTag("fullLoadPairs", probePlan.FullLoadPairCount);
            probeSpan.SetTag("tuples", probePlan.Questions.Sum(q => q.TupleCount));
            probeSpan.SetTag("candidateRows", answers.Sum(a => a.CandidateValues.Count));
            probeSpan.SetSuccess();

            // Why a page's Pending Exports took the full load (#2809): once per page that loaded any pair in full, so
            // a run's log says why its reconciliation read whole groups, without a line per object.
            if (probePlan.FullLoadPairCount > 0)
            {
                Log.Information("ReconcileSavedBatchAsync: A page of {PageCount} reloaded object(s): {FullLoadPairs} multi-valued reference " +
                    "attribute(s) loaded in full rather than probed ({Reasons}); {ProbedPairs} probed with {Tuples} tuple(s), " +
                    "{CandidateRows} candidate row(s)",
                    pageCsoIds.Count, probePlan.FullLoadPairCount,
                    string.Join(", ", probePlan.FullLoadPairCountsByReason.OrderBy(r => r.Key).Select(r => $"{r.Key}={r.Value}")),
                    probePlan.Questions.Count, probePlan.Questions.Sum(q => q.TupleCount), answers.Sum(a => a.CandidateValues.Count));
            }
        }

        // The Core load leaves out the objects a reference names (#2669): reconciliation compares a reference by its id and
        // string only, and a group would otherwise bring every member's object with it. Objects are loaded in groups sharing
        // the attributes left out of them: usually one group with the member attribute left out and one with nothing left out.
        var pageCsos = new List<ConnectedSystemObject>(pageCsoIds.Count);
        using (var loadSpan = Diagnostics.Sync.StartSpan("ReconcileLoadPageCsos"))
        {
            var loadGroups = pageCsoIds
                .GroupBy(id => probedValuesByCsoId.TryGetValue(id, out var byAttributeId)
                    ? string.Join(",", byAttributeId.Keys.Order())
                    : string.Empty)
                .ToList();
            foreach (var loadGroup in loadGroups)
            {
                var groupIds = loadGroup.ToList();
                var excludedAttributeIds = loadGroup.Key.Length == 0 ? null : probedValuesByCsoId[groupIds[0]].Keys.ToList();
                pageCsos.AddRange(await _syncRepo.GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(
                    _connectedSystem.Id, groupIds, excludedAttributeIds));
            }

            // The Core load leaves out the Object Type; an execution item reconciliation raises names it, as every
            // other import item does, so it is attached from the Connected System's own types (#2908).
            AttachObjectTypes(pageCsos);

            loadSpan.SetTag("loadGroupCount", loadGroups.Count);
            loadSpan.SetTag("csoCount", pageCsos.Count);
            loadSpan.SetTag("attributeValueCount", pageCsos.Sum(cso => cso.AttributeValues.Count));
            loadSpan.SetSuccess();
        }

        return pageCsos;
    }

    /// <summary>
    /// Files probe answers by object and attribute, failing on an attribute answered twice or a question left unanswered:
    /// either is a defect in asking, and a change judged from an incomplete answer could be confirmed wrongly.
    /// </summary>
    private static void IndexProbeAnswers(IReadOnlyCollection<ReconciliationProbeQuestion> questions, IEnumerable<ProbedAttributeValues> answers,
        Dictionary<Guid, Dictionary<int, ProbedAttributeValues>> probedValuesByCsoId)
    {
        foreach (var answer in answers)
        {
            if (!probedValuesByCsoId.TryGetValue(answer.ConnectedSystemObjectId, out var byAttributeId))
            {
                byAttributeId = new Dictionary<int, ProbedAttributeValues>();
                probedValuesByCsoId[answer.ConnectedSystemObjectId] = byAttributeId;
            }

            if (!byAttributeId.TryAdd(answer.AttributeId, answer))
                throw new ReconciliationProbeIncompleteException(
                    $"The reconciliation probe answered attribute {answer.AttributeId} of Connected System Object {answer.ConnectedSystemObjectId} twice.");
        }

        var unanswered = questions.FirstOrDefault(q =>
            !probedValuesByCsoId.TryGetValue(q.ConnectedSystemObjectId, out var byAttributeId) || !byAttributeId.ContainsKey(q.AttributeId));
        if (unanswered != null)
            throw new ReconciliationProbeIncompleteException(
                $"The reconciliation probe returned no answer for attribute {unanswered.AttributeId} of Connected System Object {unanswered.ConnectedSystemObjectId}.");
    }

    /// <summary>
    /// Records what reconciliation decided for one object: counts it, collects its Pending Export for deletion or update,
    /// and merges an ExportConfirmed or ExportFailed outcome onto the object's execution item from the import, or raises
    /// an item of its own where the import changed nothing about the object (one item per object). A change held while an
    /// eventually consistent Connected System settles (#3210) is stated on the item the same way, as information.
    /// Thread-safe.
    /// </summary>
    private void RecordReconciliationResult(PendingExportReconciliationRun run, ConnectedSystemObject cso, PendingExport? pendingExport,
        PendingExportReconciliationResult result, Dictionary<Guid, ActivityRunProfileExecutionItem> importItemsByCsoId,
        ConcurrentBag<PendingExport> pendingExportsToDelete, ConcurrentBag<PendingExport> pendingExportsToUpdate,
        ConcurrentBag<PendingExportAttributeValueChange> confirmedAttrChangesToDelete, ConcurrentBag<ActivityRunProfileExecutionItem> raisedItems,
        ConcurrentDictionary<Guid, ActivityRunProfileExecutionItem> modifiedImportItems)
    {
        // A held change changes nothing and raises no item (#2039); it is counted for the summary only.
        Interlocked.Add(ref run.TotalHeld, result.HeldChanges.Count);
        // Likewise a change Exchange still owes (#2021).
        Interlocked.Add(ref run.TotalHeldForExchange, result.HeldForExchangeChanges.Count);
        // A change held while an eventually consistent Connected System settles (#3210) changes nothing either, but it is
        // never silent: it is stated on the object's item below.
        Interlocked.Add(ref run.TotalHeldForSettling, result.HeldForSettlingChanges.Count);

        // The run of imports that found an exported change not confirmed (#3247) is counted, or ended, before anything is
        // written: the Pending Export it is kept on is persisted below with the rest of the result.
        if (pendingExport != null)
            SyncEngine.TrackNotConfirmedRun(pendingExport, result, _importStartedAt);

        if (!result.HasChanges && result.HeldForSettlingChanges.Count == 0)
            return;

        // A hold alone leaves the Pending Export exactly as it is, so there is nothing of it to write.
        if (result.HasChanges)
        {
            Interlocked.Add(ref run.TotalConfirmed, result.ConfirmedChanges.Count);
            Interlocked.Add(ref run.TotalRetry, result.RetryChanges.Count);
            // A release is persisted with the Pending Export below, but raises no item: the interim value was written on
            // purpose, so it is not an unconfirmed export (#2039).
            Interlocked.Add(ref run.TotalReleased, result.ReleasedChanges.Count);

            if (result.PendingExportToDelete != null)
            {
                pendingExportsToDelete.Add(result.PendingExportToDelete);
                Interlocked.Increment(ref run.ExportsDeleted);
            }
            else if (result.PendingExportToUpdate != null)
            {
                pendingExportsToUpdate.Add(result.PendingExportToUpdate);

                // Loaded untracked, so EF Core detects no collection removals: confirmed changes are deleted explicitly.
                foreach (var confirmedChange in result.ConfirmedChanges)
                    confirmedAttrChangesToDelete.Add(confirmedChange);
            }
        }

        // Outcomes merge onto the object's execution item from the import where it has one (one item per object);
        // otherwise (a confirming import that changed nothing about the object) reconciliation raises one.
        importItemsByCsoId.TryGetValue(cso.Id, out var existingRpei);

        // The item reconciliation raised for this object's confirmed changes, which a held change is stated on too.
        ActivityRunProfileExecutionItem? raisedForConfirmation = null;

        if (result.ConfirmedChanges.Count > 0)
        {
            if (existingRpei != null)
            {
                ActivityRunProfileExecutionItemSyncOutcome? confirmedOutcome = null;
                if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                {
                    confirmedOutcome = SyncOutcomeBuilder.AddRootOutcome(existingRpei,
                        ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed,
                        detailCount: result.ConfirmedChanges.Count);
                }
                RecordExportConfirmationCause(existingRpei, confirmedOutcome, pendingExport, cso);
                modifiedImportItems.TryAdd(existingRpei.Id, existingRpei);
            }
            else
            {
                var executionItem = new ActivityRunProfileExecutionItem
                {
                    Activity = _activity,
                    ConnectedSystemObject = cso,
                    ConnectedSystemObjectId = cso.Id,
                    ObjectChangeType = ObjectChangeType.Updated
                };
                executionItem.SnapshotCsoDisplayFields(cso);

                ActivityRunProfileExecutionItemSyncOutcome? confirmedOutcome = null;
                if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                {
                    confirmedOutcome = SyncOutcomeBuilder.AddRootOutcome(executionItem,
                        ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed,
                        detailCount: result.ConfirmedChanges.Count);
                }
                RecordExportConfirmationCause(executionItem, confirmedOutcome, pendingExport, cso);

                raisedItems.Add(executionItem);
                raisedForConfirmation = executionItem;
            }
        }

        if (result.HeldForSettlingChanges.Count > 0)
            RecordChangesHeldForSettling(cso, result.HeldForSettlingChanges, existingRpei, raisedForConfirmation, raisedItems, modifiedImportItems);

        // Changes not confirmed: reported at every import that misses them (#2119).
        if (result.RetryChanges.Count == 0)
            return;

        var errorMessage = WithNotConfirmedRun(
            ActivityMessage.Create(nameof(ActivityMessages.ExportNotConfirmedByImport), ActivityMessage.Plain(result.RetryChanges.Count), DescribeAttributes(result.RetryChanges)),
            pendingExport);

        if (existingRpei != null)
        {
            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            {
                SyncOutcomeBuilder.AddRootOutcome(existingRpei,
                    ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed,
                    detailCount: result.RetryChanges.Count);
            }
            // Set error fields only if the existing RPEI doesn't already have an error
            if (existingRpei.ErrorType is null or ActivityRunProfileExecutionItemErrorType.NotSet)
            {
                existingRpei.ErrorType = ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed;
                existingRpei.ErrorMessageDetail = errorMessage;
            }
            modifiedImportItems.TryAdd(existingRpei.Id, existingRpei);
        }
        else
        {
            var executionItem = new ActivityRunProfileExecutionItem
            {
                Activity = _activity,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                ObjectChangeType = ObjectChangeType.Updated,
                ErrorType = ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed,
                ErrorMessageDetail = errorMessage
            };
            executionItem.SnapshotCsoDisplayFields(cso);

            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            {
                SyncOutcomeBuilder.AddRootOutcome(executionItem,
                    ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed,
                    detailCount: result.RetryChanges.Count);
            }

            raisedItems.Add(executionItem);
        }
    }

    /// <summary>
    /// States on the object's execution item that exported changes the import does not show were held because the
    /// Connected System is eventually consistent and has not caught up with them (#3210). The statement is information: no
    /// error type is set, so the item is not counted as an error and the Activity does not complete with a warning on its
    /// account. It is recorded whatever the sync outcome tracking level; the ExportAwaitingConfirmation outcome, which is
    /// what the Activity's statistics count, is recorded only where outcomes are tracked. Merged onto the import's own item
    /// for the object, else onto the item raised for its confirmed changes, else onto an item raised here. Thread-safe.
    /// </summary>
    private void RecordChangesHeldForSettling(ConnectedSystemObject cso, List<PendingExportAttributeValueChange> heldChanges,
        ActivityRunProfileExecutionItem? importItem, ActivityRunProfileExecutionItem? raisedForConfirmation,
        ConcurrentBag<ActivityRunProfileExecutionItem> raisedItems, ConcurrentDictionary<Guid, ActivityRunProfileExecutionItem> modifiedImportItems)
    {
        var heldAttrNames = string.Join(", ", heldChanges
            .GroupBy(c => c.Attribute?.Name ?? "unknown")
            .Select(g => g.Count() > 1 ? $"{g.Key} (x{g.Count()})" : g.Key));
        var statement = ActivityMessage.Create(nameof(ActivityMessages.ExportAwaitingConfirmation), ActivityMessage.Plain(heldChanges.Count), heldAttrNames);

        var item = importItem ?? raisedForConfirmation;
        if (item == null)
        {
            item = new ActivityRunProfileExecutionItem
            {
                Activity = _activity,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                ObjectChangeType = ObjectChangeType.Updated
            };
            item.SnapshotCsoDisplayFields(cso);
            raisedItems.Add(item);
        }
        else if (importItem != null)
        {
            modifiedImportItems.TryAdd(importItem.Id, importItem);
        }

        item.InformationMessageDetail = statement;
        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
        {
            SyncOutcomeBuilder.AddRootOutcome(item,
                ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation,
                detailCount: heldChanges.Count);
        }
    }

    /// <summary>
    /// How many exported Creates this run held because a complete read did not list their objects and the Create was last
    /// sent inside the Connector's settling window (#3210), for the run's summary.
    /// </summary>
    private int _exportedCreatesHeldForSettling;

    /// <summary>
    /// States, on an execution item raised for each object, that its exported Create was held: a complete read did not list
    /// the object, and the Connected System is eventually consistent and was sent the Create too recently for that to mean
    /// anything (#3210). As for a held change (<see cref="RecordChangesHeldForSettling"/>), the statement is information: no
    /// error type is set, so the item is not counted as an error and the Activity does not complete with a warning on its
    /// account; it is recorded whatever the sync outcome tracking level, and the ExportAwaitingConfirmation outcome the
    /// Activity's statistics count is recorded only where outcomes are tracked. Nothing is written for the Pending Exports,
    /// which stay exactly as they were. The import raised no item of its own for these objects: it did not read them.
    /// </summary>
    private void RecordExportedCreatesHeldForSettling(List<PendingExport> heldCreates)
    {
        foreach (var pendingExport in heldCreates)
        {
            var cso = pendingExport.ConnectedSystemObject!;
            var executionItem = new ActivityRunProfileExecutionItem
            {
                Activity = _activity,
                ConnectedSystemObject = cso,
                ConnectedSystemObjectId = cso.Id,
                ObjectChangeType = ObjectChangeType.Updated,
                InformationMessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ExportedCreateAwaitingConfirmation))
            };
            executionItem.SnapshotCsoDisplayFields(cso);

            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                SyncOutcomeBuilder.AddRootOutcome(executionItem, ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation);

            _activityRunProfileExecutionItems.Add(executionItem);
        }

        _exportedCreatesHeldForSettling += heldCreates.Count;
        Log.Information("RecordExportedCreatesHeldForSettling: {Count} exported Create(s) not seen by this complete read were last sent inside the " +
            "Connector's settling window; held while the Connected System settles, not marked for retry.", heldCreates.Count);
    }

    /// <summary>
    /// How many exported changes this run held, and how many it reported as not confirmed, on objects the import did not
    /// return (#3224, #3247), for the run's summary and for tests.
    /// </summary>
    internal int ChangesHeldForSettlingOnObjectsNotReturned { get; private set; }

    /// <inheritdoc cref="ChangesHeldForSettlingOnObjectsNotReturned"/>
    internal int ChangesNotConfirmedOnObjectsNotReturned { get; private set; }

    /// <summary>
    /// Judges every exported change still to be confirmed on an object this import did not return, after ordinary
    /// reconciliation has judged the objects it did return. An import judges a change only on an object it returns, and an
    /// import need not return one: a Delta Import returns only what changed, and an eventually consistent Connected System
    /// such as Microsoft Entra ID reports a change once, so an object that then reads as it did before the change never
    /// comes back to a Delta Import, and a read by id of an object it cannot find yet returns nothing.
    /// <para>
    /// On every Connected System, a change an earlier import found not confirmed is reported again as an Export Not
    /// Confirmed error, with how many imports in a row have now found it so (#3247), and stays queued to be sent again at the
    /// next export. Where the Connector declares an export settling window, a change no import has judged since it was sent
    /// is judged too (#3224): held while it was last exported inside the window, and stated on an execution item raised for
    /// its object, exactly as reconciliation states a hold; once the window has passed it is marked not confirmed, reported
    /// and sent again at the next export (<see cref="ISyncEngine.JudgeChangesAwaitingConfirmationNotReconciled"/>). Never
    /// confirmed: the import did not read the object. An exported Create no import has confirmed is judged whole, with
    /// statements of its own that do not claim the import read every object; where the run did read every object, its
    /// Creates are left to the step that judges them by that (<see cref="RetryUnconfirmedExportedCreatesAsync"/>).
    /// </para>
    /// <para>
    /// The objects are those found with such a change when the import began reading, so the cost is bounded by what is
    /// outstanding: their Pending Exports and, for the items, the objects themselves without their reference values.
    /// Nothing is read when nothing is outstanding, and nothing more when the import returned every such object.
    /// </para>
    /// </summary>
    /// <param name="reconciledIds">The ids of the objects this import updated, which reconciliation has judged.</param>
    private async Task JudgeUnreconciledSettlingHoldsAsync(IReadOnlySet<Guid> reconciledIds)
    {
        if (_exportsAwaitingConfirmationAtImportStart.Count == 0)
            return;

        var notReturned = _exportsAwaitingConfirmationAtImportStart
            .Where(id => !reconciledIds.Contains(id) && !_csoIdsHeldUnderAnotherObjectType.Contains(id))
            .ToList();
        if (notReturned.Count == 0)
            return;

        // The items snapshot an object's External ID and name, never a reference, so reference values are left unread.
        var selectedTypeIds = (_connectedSystem.ObjectTypes ?? []).Where(type => type.Selected).Select(type => type.Id).ToHashSet();
        var referenceAttributeIds = (_connectedSystem.ObjectTypes ?? [])
            .SelectMany(type => type.Attributes)
            .Where(attribute => attribute.Type == AttributeDataType.Reference)
            .Select(attribute => attribute.Id)
            .ToHashSet();

        var pendingExportsToUpdate = new List<PendingExport>();
        var heldObjects = 0;
        var notConfirmedObjectIds = new List<Guid>();
        foreach (var page in notReturned.Chunk(UnseenExportedCreateRetryChunkSize))
        {
            var pendingExportsByConnectedSystemObjectId = await _syncRepo.GetPendingExportsLightweightByConnectedSystemObjectIdsAsync(page);
            if (pendingExportsByConnectedSystemObjectId.Count == 0)
                continue;

            var connectedSystemObjects = await _syncRepo.GetConnectedSystemObjectsCoreByIdsNoTrackingAsync(_connectedSystem.Id,
                pendingExportsByConnectedSystemObjectId.Keys.ToList(), referenceAttributeIds);
            AttachObjectTypes(connectedSystemObjects);

            foreach (var cso in connectedSystemObjects)
            {
                // An object this run marked as deleted has nothing left to confirm or send, and one of an Object Type
                // that is not selected is not this import's to judge.
                if (cso.Status == ConnectedSystemObjectStatus.Obsolete || !selectedTypeIds.Contains(cso.TypeId))
                    continue;

                // A Create this run's complete read did not list has been judged already, by the step that knows the
                // run read every object.
                var pendingExport = pendingExportsByConnectedSystemObjectId[cso.Id];
                var isCreate = pendingExport.ChangeType == PendingExportChangeType.Create;
                if (isCreate && _completeReadJudgedExportedCreates)
                    continue;

                var result = new PendingExportReconciliationResult();
                _syncEngine.JudgeChangesAwaitingConfirmationNotReconciled(pendingExport, result, _exportSettlingCutoff);
                SyncEngine.TrackNotConfirmedRun(pendingExport, result, _importStartedAt);
                if (result.HeldForSettlingChanges.Count > 0)
                {
                    heldObjects++;
                    ChangesHeldForSettlingOnObjectsNotReturned += result.HeldForSettlingChanges.Count;
                    RaiseItemForChangesHeldOnObjectNotReturned(cso, result.HeldForSettlingChanges, isCreate);
                }

                if (result.RetryChanges.Count > 0)
                {
                    notConfirmedObjectIds.Add(cso.Id);
                    ChangesNotConfirmedOnObjectsNotReturned += result.RetryChanges.Count;
                    RaiseItemForChangesNotConfirmedOnObjectNotReturned(cso, pendingExport, result.RetryChanges, isCreate);
                }

                if (result.PendingExportToUpdate != null)
                    pendingExportsToUpdate.Add(result.PendingExportToUpdate);
            }
        }

        // Persisted exactly as reconciliation persists a change it could not confirm. A hold writes nothing.
        if (pendingExportsToUpdate.Count > 0)
            await _syncRepo.UpdateUntrackedPendingExportsAsync(pendingExportsToUpdate);

        Log.Information("JudgeUnreconciledSettlingHoldsAsync: Judged the exported change(s) awaiting confirmation on {Count} Connected System " +
            "Object(s) this import did not return. Held inside the Connector's settling window: {Held} change(s) on {HeldObjects} object(s), " +
            "Not confirmed and sent again at the next export: {NotConfirmed} change(s) on {NotConfirmedObjects} object(s)",
            notReturned.Count, ChangesHeldForSettlingOnObjectsNotReturned, heldObjects, ChangesNotConfirmedOnObjectsNotReturned, notConfirmedObjectIds.Count);
        if (notConfirmedObjectIds.Count > 0)
        {
            Log.Warning("JudgeUnreconciledSettlingHoldsAsync: {Count} exported change(s) on Connected System {ConnectedSystemId} are still not confirmed, " +
                "on objects this import did not return; they will be exported again. " +
                "Connected System Objects: {ConnectedSystemObjectIds}",
                ChangesNotConfirmedOnObjectsNotReturned, _connectedSystem.Id, string.Join(", ", notConfirmedObjectIds));
        }
    }

    /// <summary>
    /// Raises the execution item that states a hold on an object the import did not return (#3224): information, with no
    /// error type, as <see cref="RecordChangesHeldForSettling"/> states one on an object the import did return.
    /// </summary>
    private void RaiseItemForChangesHeldOnObjectNotReturned(ConnectedSystemObject cso, List<PendingExportAttributeValueChange> heldChanges, bool isCreate)
    {
        var item = new ActivityRunProfileExecutionItem
        {
            Activity = _activity,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            ObjectChangeType = ObjectChangeType.Updated,
            InformationMessageDetail = isCreate
                ? ActivityMessage.Create(nameof(ActivityMessages.ExportedCreateNotReturnedAwaitingConfirmation))
                : ActivityMessage.Create(nameof(ActivityMessages.ExportAwaitingConfirmation), ActivityMessage.Plain(heldChanges.Count), DescribeAttributes(heldChanges))
        };
        item.SnapshotCsoDisplayFields(cso);

        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
        {
            if (isCreate)
                SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation);
            else
                SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.ExportAwaitingConfirmation, detailCount: heldChanges.Count);
        }

        _activityRunProfileExecutionItems.Add(item);
    }

    /// <summary>
    /// Raises the execution item that reports exported changes as not confirmed on an object the import did not return,
    /// once the Connector's settling window has passed (#3224): the same error an import raises for a change it does not
    /// show on an object it did return.
    /// </summary>
    private void RaiseItemForChangesNotConfirmedOnObjectNotReturned(ConnectedSystemObject cso, PendingExport pendingExport,
        List<PendingExportAttributeValueChange> retryChanges, bool isCreate)
    {
        var item = new ActivityRunProfileExecutionItem
        {
            Activity = _activity,
            ConnectedSystemObject = cso,
            ConnectedSystemObjectId = cso.Id,
            ObjectChangeType = ObjectChangeType.Updated,
            ErrorType = ActivityRunProfileExecutionItemErrorType.ExportNotConfirmed,
            ErrorMessageDetail = WithNotConfirmedRun(isCreate
                ? ActivityMessage.Create(nameof(ActivityMessages.ExportedCreateNotReturnedNotConfirmed))
                : ActivityMessage.Create(nameof(ActivityMessages.ExportNotConfirmedByImport), ActivityMessage.Plain(retryChanges.Count), DescribeAttributes(retryChanges)),
                pendingExport)
        };
        item.SnapshotCsoDisplayFields(cso);

        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
        {
            if (isCreate)
                SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed);
            else
                SyncOutcomeBuilder.AddRootOutcome(item, ActivityRunProfileExecutionItemSyncOutcomeType.ExportFailed, detailCount: retryChanges.Count);
        }

        _activityRunProfileExecutionItems.Add(item);
    }

    /// <summary>
    /// The names of the attributes a set of changes is to, comma separated, with '(x2)' after a name changed twice, as
    /// the statements of a held and of an unconfirmed change list them.
    /// </summary>
    private static string DescribeAttributes(IEnumerable<PendingExportAttributeValueChange> changes) =>
        string.Join(", ", changes
            .GroupBy(change => change.Attribute?.Name ?? "unknown")
            .Select(group => group.Count() > 1 ? $"{group.Key} (x{group.Count()})" : group.Key));

    /// <summary>
    /// The message reporting an exported change not confirmed, followed, once more than one import in a row has found it
    /// so, by how many have and since when (#3247; <see cref="PendingExport.NotConfirmedCount"/>), so an administrator can
    /// tell a change that has just been missed from one that has gone unconfirmed for days. The first import of a run
    /// reports the message alone, as every import did before. Call after <see cref="SyncEngine.TrackNotConfirmedRun"/>.
    /// </summary>
    internal static JimMessage WithNotConfirmedRun(JimMessage notConfirmed, PendingExport? pendingExport) =>
        pendingExport is { NotConfirmedCount: > 1, NotConfirmedSince: { } since }
            ? ActivityMessage.Spaced(notConfirmed, ActivityMessage.Create(nameof(ActivityMessages.ExportNotConfirmedRun),
                pendingExport.NotConfirmedCount, DateTime.SpecifyKind(since, DateTimeKind.Utc)))
            : notConfirmed;

    /// <summary>
    /// Writes one batch's Pending Export changes: the deletions, the confirmed changes taken off the Pending Exports kept,
    /// and the Pending Exports kept. Uses the id-based, tracker-aware methods, since the Pending Exports were loaded
    /// untracked.
    /// </summary>
    private async Task FlushPendingExportChangesAsync(IReadOnlyCollection<PendingExport> pendingExportsToDelete,
        IReadOnlyCollection<PendingExport> pendingExportsToUpdate, IReadOnlyCollection<PendingExportAttributeValueChange> confirmedAttrChangesToDelete)
    {
        using var span = Diagnostics.Sync.StartSpan("FlushPendingExportChanges")
            .SetTag("deleteCount", pendingExportsToDelete.Count)
            .SetTag("updateCount", pendingExportsToUpdate.Count)
            .SetTag("confirmedAttrChangeDeleteCount", confirmedAttrChangesToDelete.Count);

        if (pendingExportsToDelete.Count > 0)
            await _syncRepo.DeleteUntrackedPendingExportsAsync(pendingExportsToDelete);

        // Delete confirmed attribute changes before updating (AsNoTracking requires explicit child deletion)
        if (confirmedAttrChangesToDelete.Count > 0)
            await _syncRepo.DeleteUntrackedPendingExportAttributeValueChangesAsync(confirmedAttrChangesToDelete);

        if (pendingExportsToUpdate.Count > 0)
            await _syncRepo.UpdateUntrackedPendingExportsAsync(pendingExportsToUpdate);

        span.SetSuccess();
    }

    /// <summary>
    /// Writes the outcomes reconciliation merged onto one batch's execution items from the import, which were written when
    /// the batch was saved: their rebuilt outcome summaries and error fields, the new outcomes, and the causal edges. One
    /// write per batch (#2908), so the outcomes never accumulate across the run: written once at the end, the 524,997 of a
    /// 500,000-object confirming import took 26 s.
    /// </summary>
    private async Task PersistMergedReconciliationOutcomesAsync(List<ActivityRunProfileExecutionItem> modifiedImportItems)
    {
        if (modifiedImportItems.Count == 0)
            return;

        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
        {
            foreach (var rpei in modifiedImportItems)
                SyncOutcomeBuilder.BuildOutcomeSummary(rpei);
        }

        // Only the outcomes reconciliation added: those already written carry the ids the flush gave them.
        var newOutcomes = new List<ActivityRunProfileExecutionItemSyncOutcome>();
        foreach (var rpei in modifiedImportItems)
        {
            foreach (var outcome in rpei.SyncOutcomes.Where(o => o.ParentSyncOutcome == null && o.ParentSyncOutcomeId == null && o.Id == Guid.Empty))
            {
                outcome.Id = TimeOrderedIds.New();
                outcome.ActivityRunProfileExecutionItemId = rpei.Id;
                newOutcomes.Add(outcome);
            }
        }

        using (var persistSpan = Diagnostics.Sync.StartSpan("ReconcilePersistRpeiOutcomes")
            .SetTag("rpeiCount", modifiedImportItems.Count)
            .SetTag("outcomeCount", newOutcomes.Count))
        {
            await _syncRepo.BulkUpdateRpeiOutcomesAsync(modifiedImportItems, newOutcomes);
            persistSpan.SetSuccess();
        }

        Log.Debug("PersistMergedReconciliationOutcomesAsync: Updated {RpeiCount} existing RPEIs with {OutcomeCount} new reconciliation outcomes",
            modifiedImportItems.Count, newOutcomes.Count);
    }

    /// <summary>
    /// Closes the run's reconciliation: the Activity records how many Pending Exports were confirmed, and the summary is
    /// logged. The items it raised were written with their batches; they are counted in the Activity's totals with the
    /// run's last items.
    /// </summary>
    private void CompletePendingExportReconciliation(PendingExportReconciliationRun run)
    {
        // With the Deletes the run's deletions confirmed (#3087), which reconciliation never sees: their objects are gone.
        _activity.PendingExportsConfirmed = run.ExportsDeleted + _deletesConfirmedByObjectDeletion;

        Log.Information("CompletePendingExportReconciliation: Reconciled {Reconciled} Connected System Objects with Pending Exports over {Batches} " +
            "update batch(es): {Held} judged from the values the import held as saved, {Reloaded} reloaded ({ReloadReasons}). Confirmed: {Confirmed}, " +
            "Retry: {Retry}, Held awaiting Initial Password: {HeldForPassword}, Released (no Initial Password owed): {Released}, " +
            "Held awaiting Exchange: {HeldForExchange}, Held while the Connected System settles: {HeldForSettling} " +
            "(and {HeldCreates} exported Create(s) a complete read did not list), Exports deleted: {Deleted}. " +
            "Pending Exports loaded: {Loaded}, the most in one load: {LargestLoad}",
            run.ReconciledCount, run.BatchCount, run.JudgedFromHeldValuesCount, run.ReloadedCount,
            run.ReloadsByReason.Count == 0 ? "none" : string.Join(", ", run.ReloadsByReason.OrderBy(r => r.Key).Select(r => $"{r.Key}={r.Value}")),
            run.TotalConfirmed, run.TotalRetry, run.TotalHeld, run.TotalReleased, run.TotalHeldForExchange, run.TotalHeldForSettling,
            _exportedCreatesHeldForSettling, run.ExportsDeleted,
            run.PendingExportsLoaded, run.LargestPendingExportLoad);
    }

    /// <summary>
    /// Records which export execution a confirmation confirms (#1223).
    /// </summary>
    /// <remarks>
    /// This hop cannot be reconstructed afterwards, which is why it earns an edge where the other same-item
    /// hops do not. Reconciliation pairs a Pending Export with an imported object by Connected System Object id
    /// alone, and an object cycles through export and import repeatedly, so a later attempt to pair a
    /// confirmation with its export by object id can land on the wrong cycle and report a confirmation against
    /// an export that did not produce it. The Pending Export row IS the cycle, and this reconciliation is about
    /// to delete it, so the link is recorded here or not at all.
    ///
    /// No reason code: the effect outcome already distinguishes confirmed from failed, and cohorts are computed
    /// per effect, so a code here would add nothing to group on.
    /// </remarks>
    private void RecordExportConfirmationCause(
        ActivityRunProfileExecutionItem item,
        ActivityRunProfileExecutionItemSyncOutcome? confirmedOutcome,
        PendingExport? pendingExport,
        ConnectedSystemObject cso)
    {
        if (pendingExport == null)
            return;

        RecordExportConfirmationCause(item, confirmedOutcome, pendingExport.Id, cso);
    }

    /// <summary>
    /// Records which export execution a confirmation confirms (#1223), by the Pending Export's id; see the overload above.
    /// </summary>
    private void RecordExportConfirmationCause(
        ActivityRunProfileExecutionItem item,
        ActivityRunProfileExecutionItemSyncOutcome? confirmedOutcome,
        Guid pendingExportId,
        ConnectedSystemObject cso)
    {
        item.CausalEdges.Add(new CausalCause
        {
            PendingExportId = pendingExportId,
            ConnectedSystemObjectId = cso.Id,
            // Named from the object being confirmed, so the chain still reads once the Connected System Object
            // is gone; the Pending Export itself is deleted moments from now and can never supply a name.
            DisplayName = cso.Name,
            ConnectedSystemId = _connectedSystem.Id,
            ConnectedSystemName = _connectedSystem.Name
        }.ToEdge(CausalEdgeType.ExportCausedImportConfirmation, confirmedOutcome));
    }

    /// <summary>The Deletes this run recorded as confirmed by their objects' deletion (#3087).</summary>
    private int _deletesConfirmedByObjectDeletion;

    /// <summary>
    /// Records, on each deleted object's deletion item, the confirmation of the Delete JIM sent it (#3087): an
    /// <see cref="ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed"/> outcome and the edge naming the Pending
    /// Export it confirms, exactly as reconciliation records a confirmed attribute change. A cleared export the deletion does
    /// not confirm (<see cref="DeletedPendingExportSummary.IsConfirmedByObjectDeletion"/>), or one whose object has no
    /// deletion item this run, records nothing.
    /// </summary>
    /// <param name="cleared">The Pending Exports cleared from the deleted objects, as they stood.</param>
    /// <param name="deletionItems">Each object deleted this run, with the execution item that records its deletion.</param>
    /// <returns>The number of Deletes recorded as confirmed.</returns>
    /// <remarks>
    /// Called before the deletion items are saved, so the outcome and the edge are written with them.
    /// </remarks>
    private int RecordDeletesConfirmedByObjectDeletion(IReadOnlyList<DeletedPendingExportSummary> cleared,
        IReadOnlyDictionary<Guid, (ActivityRunProfileExecutionItem Item, ConnectedSystemObject Cso)> deletionItems)
    {
        var confirmed = 0;
        foreach (var export in cleared.Where(export => export.IsConfirmedByObjectDeletion))
        {
            if (!deletionItems.TryGetValue(export.ConnectedSystemObjectId, out var deletion))
            {
                // An object a previous import already found deleted raises no item now; its Delete is cleared all the same.
                Log.Debug("RecordDeletesConfirmedByObjectDeletion: Pending Export {PendingExportId} was a Delete awaiting confirmation for " +
                    "Connected System Object {CsoId}, which has no deletion item this run; no confirmation is recorded for it",
                    export.Id, export.ConnectedSystemObjectId);
                continue;
            }

            ActivityRunProfileExecutionItemSyncOutcome? confirmedOutcome = null;
            if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                confirmedOutcome = SyncOutcomeBuilder.AddRootOutcome(deletion.Item, ActivityRunProfileExecutionItemSyncOutcomeType.ExportConfirmed);

            RecordExportConfirmationCause(deletion.Item, confirmedOutcome, export.Id, deletion.Cso);
            confirmed++;
        }

        // Counted in the Activity's confirmed Pending Exports whether or not reconciliation runs, and whether it closes
        // before or after (CompletePendingExportReconciliation adds the run's total to its own).
        _deletesConfirmedByObjectDeletion += confirmed;
        _activity.PendingExportsConfirmed += confirmed;
        return confirmed;
    }

    /// <summary>
    /// Gives each object loaded without its Object Type the Connected System's own instance of it, so an execution item
    /// raised for it snapshots the type's name (#2908). An object whose type the Connected System does not hold is left as
    /// it is.
    /// </summary>
    private void AttachObjectTypes(IEnumerable<ConnectedSystemObject> connectedSystemObjects)
    {
        var objectTypesById = _connectedSystem.ObjectTypes?.ToDictionary(type => type.Id);
        if (objectTypesById == null)
            return;

        foreach (var cso in connectedSystemObjects.Where(cso => cso.Type == null && objectTypesById.ContainsKey(cso.TypeId)))
            cso.Type = objectTypesById[cso.TypeId];
    }
}
