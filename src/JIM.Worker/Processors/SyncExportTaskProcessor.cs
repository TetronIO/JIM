// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using JIM.Application.Resources;
using JIM.Application.Localisation;
using JIM.Application;
using JIM.Application.Diagnostics;
using JIM.Application.Interfaces;
using JIM.Application.Services;
using JIM.Application.Utilities;
using JIM.Connectors;
using JIM.Data;
using JIM.Data.Repositories;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Enums;
using JIM.Models.Interfaces;
using JIM.Models.Staging;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.PostgresData;
using Serilog;

namespace JIM.Worker.Processors;

/// <summary>
/// Processes Export Run Profiles by executing Pending Exports via connectors.
/// Implements Q5 (preview mode) and Q6 (retry with backoff) decisions.
/// </summary>
public class SyncExportTaskProcessor
{
    private readonly ISyncServer _syncServer;
    private readonly ISyncRepository _syncRepo;
    private readonly Func<ISyncRepositoryScope>? _syncRepoFactory;
    private readonly IConnector _connector;
    private readonly IConnectorFactory _connectorFactory;
    private readonly ConnectedSystem _connectedSystem;
    private readonly ConnectedSystemRunProfile _runProfile;
    private readonly Activity _activity;
    private readonly CancellationTokenSource _cancellationTokenSource;
    private readonly SyncRunMode _runMode;
    private readonly ActivityInitiatorType _initiatedByType;
    private readonly Guid? _initiatedById;
    private readonly string? _initiatedByName;

    /// <summary>
    /// Controls how much detail is recorded for sync outcome graphs on each RPEI.
    /// Loaded once at export start from service settings.
    /// </summary>
    private ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel _syncOutcomeTrackingLevel =
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None;

    /// <summary>
    /// Controls whether CSO change history records are created for export RPEIs.
    /// Loaded once at export start from service settings.
    /// </summary>
    private bool _csoChangeTrackingEnabled;

    /// <summary>
    /// Narrates the run as steps an administrator can follow (#454). Never null; callers that do
    /// not track phases get a reporter that records nothing.
    /// </summary>
    private readonly ActivityPhaseReporter _phases;

    /// <summary>
    /// The worker's process-wide reservation set, which values Collision Remediation draws are claimed in (Unique Value
    /// Generation, #242, release 4), so a parallel synchronisation can never issue the same value meanwhile.
    /// </summary>
    private readonly JIM.Application.UniqueValues.UniqueValueReservationSet? _uniqueValueReservations;

    /// <summary>
    /// The containers the run's Connectors created, as each connection closed (#2197): selected however the run ends.
    /// </summary>
    private readonly List<string> _containersCreated = [];
    private readonly Lock _containersCreatedLock = new();

    public SyncExportTaskProcessor(
        ISyncServer syncServer,
        ISyncRepository syncRepository,
        IConnector connector,
        ConnectedSystem connectedSystem,
        ConnectedSystemRunProfile runProfile,
        WorkerTask workerTask,
        CancellationTokenSource cancellationTokenSource,
        SyncRunMode runMode = SyncRunMode.PreviewAndSync,
        Func<ISyncRepositoryScope>? syncRepoFactory = null,
        IConnectorFactory? connectorFactory = null,
        ActivityPhaseReporter? phaseReporter = null,
        JIM.Application.UniqueValues.UniqueValueReservationSet? uniqueValueReservations = null)
    {
        _syncServer = syncServer;
        _syncRepo = syncRepository;
        _syncRepoFactory = syncRepoFactory;
        _connector = connector;
        _connectorFactory = connectorFactory ?? new ConnectorFactory();
        _connectedSystem = connectedSystem;
        _runProfile = runProfile;
        _activity = workerTask.Activity;
        _cancellationTokenSource = cancellationTokenSource;
        _runMode = runMode;
        _initiatedByType = workerTask.InitiatedByType;
        _initiatedById = workerTask.InitiatedById;
        _initiatedByName = workerTask.InitiatedByName;
        _phases = phaseReporter ?? ActivityPhaseReporter.None;
        _uniqueValueReservations = uniqueValueReservations;
    }

    /// <summary>
    /// Executes the export Run Profile.
    /// </summary>
    /// <summary>
    /// Told by the export of the containers a Connector created, as its connection closes; parallel batches call it from
    /// their own threads.
    /// </summary>
    private void RecordContainersCreated(IReadOnlyList<string> containerExternalIds)
    {
        lock (_containersCreatedLock)
            _containersCreated.AddRange(containerExternalIds.Where(id => !_containersCreated.Contains(id)));
    }

    /// <summary>
    /// Selects the containers the run created, so the accounts created in them import back and later exports there are
    /// within the managed scope.
    /// </summary>
    private async Task AutoSelectCreatedContainersAsync()
    {
        List<string> created;
        lock (_containersCreatedLock)
            created = [.. _containersCreated];
        if (created.Count == 0)
            return;

        Log.Information("PerformExportAsync: Export created {Count} new container(s), triggering auto-selection", created.Count);
        await _phases.EnterAsync(RunPhaseKeys.ExportSelectNewContainers);
        using (Diagnostics.Sync.StartSpan("AutoSelectContainers").SetTag("containerCount", created.Count))
        {
            await _syncServer.RefreshAndAutoSelectContainersWithTriadAsync(
                _connectedSystem,
                _connector,
                created,
                _initiatedByType,
                _initiatedById,
                _initiatedByName,
                _activity);
        }
    }

    /// <summary>
    /// Selects the containers a cancelled or failed run created, which it did not get to (#2197): the accounts created
    /// in them are in the Connected System all the same. Never throws, so it cannot hide why the run ended; a failure is
    /// logged, and the containers can be selected by refreshing the hierarchy.
    /// </summary>
    private async Task AutoSelectCreatedContainersAfterAnUnfinishedRunAsync()
    {
        try
        {
            await AutoSelectCreatedContainersAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "PerformExportAsync: Could not select the container(s) the unfinished export to {SystemName} created; refresh its container hierarchy to select them",
                _connectedSystem.Name);
        }
    }

    public async Task PerformExportAsync()
    {
        using var exportSpan = Diagnostics.Sync.StartSpan("Export");
        exportSpan.SetTag("connectedSystemId", _connectedSystem.Id);
        exportSpan.SetTag("connectedSystemName", _connectedSystem.Name);
        exportSpan.SetTag("connectorType", _connectedSystem.ConnectorDefinition.Name);
        exportSpan.SetTag("runMode", _runMode.ToString());

        Log.Information("PerformExportAsync: Starting export for {SystemName} (RunMode: {RunMode})",
            _connectedSystem.Name, _runMode);

        await _phases.EnterAsync(RunPhaseKeys.ExportPrepare);

        // Load settings once at start of export
        _syncOutcomeTrackingLevel = await _syncServer.GetSyncOutcomeTrackingLevelAsync();
        _csoChangeTrackingEnabled = await _syncServer.GetCsoChangeTrackingEnabledAsync();

        // Get count of executable exports for progress tracking.
        // Uses the same filtered query as ExportExecutionServer to ensure the denominator
        // (ObjectsToProcess) matches the numerator (ProcessedExports from progress callbacks).
        int pendingExportCount;
        using (Diagnostics.Sync.StartSpan("GetPendingExportsCount"))
        {
            pendingExportCount = await _syncRepo.GetExecutableExportCountAsync(_connectedSystem.Id);
        }
        _activity.ObjectsToProcess = pendingExportCount;
        _activity.ObjectsProcessed = 0;
        await _syncRepo.UpdateActivityAsync(_activity);

        if (pendingExportCount == 0)
        {
            Log.Information("PerformExportAsync: No Pending Exports for {SystemName}", _connectedSystem.Name);
            await _syncRepo.UpdateActivityMessageAsync(_activity, ActivityMessage.Create(nameof(ActivityMessages.NoExportsToProcess)));
            return;
        }

        // Check if connector supports export
        if (_connector is not (IConnectorExportUsingCalls or IConnectorExportUsingFiles))
        {
            var errorMessage = ActivityMessage.Create(nameof(ActivityMessages.ConnectorDoesNotSupportExport), _connector.Name);
            Log.Error("PerformExportAsync: {Error}", errorMessage.ToEnglish());
            await _syncServer.FailActivityWithErrorAsync(_activity, errorMessage);
            return;
        }

        // Check for cancellation before starting
        if (_cancellationTokenSource.IsCancellationRequested)
        {
            Log.Information("PerformExportAsync: Cancellation requested before export started");
            await _syncRepo.UpdateActivityMessageAsync(_activity, ActivityMessage.Create(nameof(ActivityMessages.ExportCancelledBeforeStart)));
            return;
        }

        // The Connected System's managed scope (#1250, #1255) is stated by ExportExecutionServer as it prepares each
        // connector for export, so every parallel batch's connector receives it too, not only this one (#1764).

        try
        {
            // Resolve the degree of export batch parallelism (issue #985d): an explicit
            // Max Export Parallelism setting always wins; otherwise the connector may recommend
            // a directory-aware degree of parallelism (e.g. LdapConnector, mirroring its own
            // Export Concurrency auto-tune); otherwise fall back to sequential.
            var resolvedParallelism = ExportParallelismResolver.Resolve(
                _connectedSystem.MaxExportParallelism,
                _connector,
                _connectedSystem.SettingValues,
                _connectedSystem.Name);

            // Execute exports using the ExportExecutionServer with progress reporting
            var options = new ExportExecutionOptions
            {
                BatchSize = 100,
                MaxParallelism = resolvedParallelism,
                MaxCreates = _runProfile.MaxCreates,
                MaxUpdates = _runProfile.MaxUpdates,
                MaxDeletes = _runProfile.MaxDeletes
            };

            var throughput = new ThroughputTracker();
            var enteredDeferredPass = false;
            ExportExecutionResult result;
            await _phases.EnterAsync(RunPhaseKeys.ExportExecute, ActivityMessage.Create(nameof(ActivityMessages.ProgressExporting), pendingExportCount));
            using (Diagnostics.Connector.StartSpan("ExecuteExports").SetTag("pendingExportCount", pendingExportCount))
            {
                result = await _syncServer.ExecuteExportsAsync(
                    _connectedSystem,
                    _connector,
                    _runMode,
                    options,
                    _cancellationTokenSource.Token,
                    async progressInfo =>
                    {
                        // #2895: under the export's shared context gate when batches run in parallel, so timed too.
                        using var progressSpan = Diagnostics.Sync.StartSpan("ReportExportProgress");
                        // The counters are what the portal renders the count, rate and time remaining
                        // from, so the Connector's message travels on its own; repeating the counts
                        // in it printed the same numbers twice on the Activity.
                        //
                        // The window rather than the raw totals: the deferred pass covers only what
                        // the first pass could not write, so left on the export's totals it reported
                        // itself finished from the moment it started.
                        (_activity.ObjectsToProcess, _activity.ObjectsProcessed) = progressInfo.CountingWindow;

                        // The export makes two passes, and the second one is a step of its own: what
                        // the first pass could not write for want of an object that did not exist yet
                        // is re-resolved against what now does, then written.
                        //
                        // Latched rather than mapped report by report, because the deferred pass goes
                        // back to reporting ExportPhase.Executing once it starts writing; without the
                        // latch the rail would step backwards into Exporting mid-pass. Nothing after
                        // the deferred pass belongs to the first one, so once it starts, it holds.
                        if (!enteredDeferredPass && progressInfo.Phase == ExportPhase.ResolvingReferences)
                        {
                            enteredDeferredPass = true;
                            await _phases.EnterAsync(RunPhaseKeys.ExportDeferred);
                        }

                        // A report carrying a Connector phase key is the Connector saying it has moved
                        // to one of the steps it declared, so it advances the stepper too (#454).
                        if (!string.IsNullOrEmpty(progressInfo.ConnectorPhaseKey))
                        {
                            if (progressInfo.MessageDetail is { } stepNarration)
                                await _phases.EnterConnectorPhaseAsync(progressInfo.ConnectorPhaseKey, stepNarration);
                            else
                                await _phases.EnterConnectorPhaseAsync(progressInfo.ConnectorPhaseKey, progressInfo.Message);
                            return;
                        }

                        if (progressInfo.MessageDetail is { } narration)
                            await _syncRepo.UpdateActivityMessageAsync(_activity, narration);
                        else
                            await _syncRepo.UpdateActivityMessageAsync(_activity, progressInfo.Message ?? string.Empty);
                    },
                    connectorFactory: CreateConnectorForParallelBatch,
                    repositoryFactory: _syncRepoFactory,
                    batchCompletedCallback: async (batchItems, repository) =>
                    {
                        // Stream RPEI creation per-batch instead of accumulating 100K+ items
                        // across the entire run. This bounds memory to batch size (~100 items).
                        // #2902: written on the repository the export hands over, which for a parallel batch is the
                        // batch's own, so parallel batches write their items at the same time, each on its own context.
                        using var persistSpan = Diagnostics.Sync.StartSpan("PersistBatchExecutionItems")
                            .SetTag("itemCount", batchItems.Count);
                        await PersistBatchRpeisAsync(batchItems, repository, _connectedSystem.Id);
                        persistSpan.SetSuccess();
                    },
                    uniqueValueReservations: _uniqueValueReservations,
                    containersCreated: RecordContainersCreated,
                    activityId: _activity.Id);
            }

            // The Connector has nothing left to do, so whichever step it last declared stops being
            // true here. Coarser than the import's per-call close, and deliberately so: an export
            // batches, and may run those batches in parallel, so the Connector genuinely is at work
            // for the whole of ExecuteExportsAsync. Left open, the step was closed by whatever JIM
            // entered next and took that step's time with it, which on a large export is the whole
            // of finalising the run's results (#1214).
            await _phases.ExitConnectorPhasesAsync();

            exportSpan.SetTag("successCount", result.SuccessCount);
            exportSpan.SetTag("failedCount", result.FailedCount);
            exportSpan.SetTag("deferredCount", result.DeferredCount);

            // Finalise activity stats (RPEIs already persisted per-batch). The completion message it
            // builds is written at the end of the run rather than here: the steps that follow narrate
            // into the Activity's message as they are entered, and would bury it.
            JimMessage completionMessage;
            using (Diagnostics.Sync.StartSpan("ProcessExportResult"))
            {
                completionMessage = await ProcessExportResultAsync(result, throughput);
            }

            // Auto-select any containers created during export.
            // This creates a child activity with its own message — do not update the parent's message.
            await AutoSelectCreatedContainersAsync();

            await _syncRepo.UpdateActivityMessageAsync(_activity, completionMessage);

            exportSpan.SetSuccess();
        }
        catch (OperationCanceledException) when (_cancellationTokenSource.IsCancellationRequested)
        {
            // Only a cancellation someone asked for ends the run as cancelled; one nobody asked for, such as a timeout
            // surfacing as an OperationCanceledException, fails it below (#2083).
            Log.Information("PerformExportAsync: Export cancelled for {SystemName}", _connectedSystem.Name);
            await AutoSelectCreatedContainersAfterAnUnfinishedRunAsync();
            await _syncRepo.UpdateActivityMessageAsync(_activity, ActivityMessage.Create(nameof(ActivityMessages.ExportCancelled)));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PerformExportAsync: Error during export for {SystemName}", _connectedSystem.Name);
            await AutoSelectCreatedContainersAfterAnUnfinishedRunAsync();
            await _syncServer.FailActivityWithErrorAsync(_activity, ex);
            throw;
        }
    }

    /// <summary>
    /// The name behind each provisioning Synchronisation Rule id met this run, so a create's causal edge can
    /// snapshot it (#1223). Loaded once, on the first create that names a rule: most export runs stage only
    /// updates and never pay for the lookup. Includes disabled rules deliberately; the decision was made when
    /// the rule was enabled, and the chain must still name it.
    /// </summary>
    private volatile Dictionary<int, string>? _provisioningRuleNames;

    /// <summary>
    /// Held while the provisioning rule names are first loaded: parallel batches write their execution items at the same
    /// time (#2902), so the first two to meet a create would otherwise both load them.
    /// </summary>
    private readonly SemaphoreSlim _provisioningRuleNamesLoad = new(1, 1);

    /// <summary>
    /// Held while a batch's execution items are added to the Activity's totals, or, where the repository keeps them in
    /// memory, to its item list: parallel batches write their items at the same time (#2902), and both are the run's.
    /// </summary>
    private readonly Lock _activityTotalsLock = new();

    /// <param name="provisioningSyncRuleId">The rule that provisioned the object, if the export is a create.</param>
    /// <param name="repository">The repository the batch is written on, which the names are loaded through: the
    /// caller's context is not this batch's to use while parallel batches run.</param>
    private async Task<string?> ResolveProvisioningRuleNameAsync(int? provisioningSyncRuleId, ISyncRepository repository)
    {
        if (!provisioningSyncRuleId.HasValue)
            return null;

        var names = _provisioningRuleNames;
        if (names == null)
        {
            await _provisioningRuleNamesLoad.WaitAsync();
            try
            {
                names = _provisioningRuleNames ??= (await repository.GetSyncRulesAsync(_connectedSystem.Id, includeDisabled: true))
                    .ToDictionary(rule => rule.Id, rule => rule.Name);
            }
            finally
            {
                _provisioningRuleNamesLoad.Release();
            }
        }

        return names.GetValueOrDefault(provisioningSyncRuleId.Value);
    }

    /// <summary>
    /// Creates RPEIs from a batch of processed export items, bulk-inserts them, and releases memory.
    /// Called per-batch via the batchCompletedCallback, bounding memory to batch size (~100 items)
    /// instead of accumulating 100K+ items across the entire export run.
    /// </summary>
    /// <remarks>
    /// Parallel batches call this at the same time (#2902), each with its own batch's repository: the items are built in
    /// a list of the batch's own and written through <paramref name="repository"/> alone, and only adding them to the
    /// Activity's totals touches what the batches share, under <see cref="_activityTotalsLock"/>. The totals are sums, so
    /// the order the batches add theirs in makes no difference to them.
    /// </remarks>
    private async Task PersistBatchRpeisAsync(List<ProcessedExportItem> batchItems, ISyncRepository repository, int connectedSystemId)
    {
        if (batchItems.Count == 0)
            return;

        var batchRpeis = new List<ActivityRunProfileExecutionItem>(batchItems.Count);
        foreach (var exportItem in batchItems)
        {
            // A value Collision Remediation corrected (#242, release 4) wrote nothing either: the export stays queued
            // for the next synchronisation to re-stage with the corrected value.
            var remediated = exportItem.GeneratedValueCollision?.Handling == GeneratedValueCollisionHandling.Remediated;
            // Nor did one held for a decision: it is parked, still queued, and must not count as exported.
            var heldForDecision = exportItem.GeneratedValueCollision?.Handling == GeneratedValueCollisionHandling.NeedsDecision;
            var stillQueued = exportItem.Deferred || remediated || heldForDecision;
            var executionItem = new ActivityRunProfileExecutionItem
            {
                Id = exportItem.ExecutionItemId ?? Guid.Empty,
                Activity = _activity,
                ActivityId = _activity.Id,
                // An export that wrote nothing this run (deferred whole, issue #1398) is a Pending Export
                // still staged, not something exported; its item exists to carry why it is waiting.
                ObjectChangeType = stillQueued
                    ? ObjectChangeType.PendingExport
                    : exportItem.ChangeType switch
                    {
                        PendingExportChangeType.Delete or PendingExportChangeType.Disable => ObjectChangeType.Deprovisioned,
                        _ => ObjectChangeType.Exported
                    },
                PendingExportId = stillQueued ? exportItem.PendingExportId : null
            };

            // Link to the Connected System Object if available. The id is what is persisted (#683); the object is the
            // item's working reference. An unconfirmed-provisioning Delete (ConnectedSystemObjectRemoved) whose object the
            // export server has already removed keeps the id too: an item names its object by plain id, with no foreign
            // key, so it keeps naming the object once it is gone (#2669); only a removed object is not the item's working
            // reference, as nothing later in the run may act on it. The display snapshot is taken from the in-memory
            // object the item carries, so the item keeps its name and external id.
            if (exportItem.ConnectedSystemObject != null)
            {
                if (!exportItem.ConnectedSystemObjectRemoved)
                    executionItem.ConnectedSystemObject = exportItem.ConnectedSystemObject;
                executionItem.ConnectedSystemObjectId = exportItem.ConnectedSystemObject.Id;
                executionItem.SnapshotCsoDisplayFields(exportItem.ConnectedSystemObject);
            }

            // Fallback name from the attribute value changes, using the shared naming policy so a
            // provisioning export that only carries cn still names the object.
            executionItem.DisplayNameSnapshot ??= ObjectNaming.BestRanked(
                exportItem.AttributeValueChanges.Select(avc => (avc.Attribute?.Name, avc.StringValue)),
                ObjectNaming.ConnectedSystemNameRank);

            // A provisioning retry may carry only corrected values and no naming attributes (#2397).
            // Preserve the internal Connected System Object id as the final label, including when
            // processing removed the object and its foreign key must remain null.
            if (exportItem.ConnectedSystemObject is { Id: var csoId } && csoId != Guid.Empty)
                executionItem.DisplayNameSnapshot ??= csoId.ToString();

            // Set error information if the export failed
            if (exportItem.GeneratedValueCollision?.Handling == GeneratedValueCollisionHandling.NeedsDecision)
            {
                // A rejected generated value that could not safely be corrected (#242, release 4): named for the
                // decision it waits on, not as a failed export, and worded in full by the export server.
                executionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.GeneratedValueCollisionUnresolved;
                if (exportItem.GeneratedValueCollision.MessageDetail is { } collisionDetail)
                    executionItem.ErrorMessageDetail = collisionDetail;
                else
                    executionItem.ErrorMessage = exportItem.GeneratedValueCollision.Message;
            }
            else if (!exportItem.Deferred && !exportItem.Succeeded && !string.IsNullOrEmpty(exportItem.ErrorMessage))
            {
                executionItem.ErrorType = ToExecutionItemErrorType(exportItem.ErrorType);

                // JIM's own wording is stored as the message it is; another system's words stay the text they are.
                MessageArgument cause = exportItem.ErrorMessageDetail is { } causeDetail ? causeDetail : exportItem.ErrorMessage;
                if (exportItem.ErrorCount > 1)
                    executionItem.ErrorMessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ExportFailedAfterAttempts), ActivityMessage.Plain(exportItem.ErrorCount), cause);
                else if (exportItem.ErrorCount == 1)
                    executionItem.ErrorMessageDetail = ActivityMessage.Create(nameof(ActivityMessages.ExportFailed), cause);
                else if (exportItem.ErrorMessageDetail is { } detail)
                    executionItem.ErrorMessageDetail = detail;
                else
                    executionItem.ErrorMessage = exportItem.ErrorMessage;
            }
            else if (!string.IsNullOrEmpty(exportItem.UnresolvedReferenceMessage))
            {
                // Issue #1398: the export (written in part, or deferred whole) refers to an object that has
                // no Connected System Object in this system. Reported as the import side reports its own
                // unresolved references: an Unresolved Reference error on the object, which completes the
                // Activity with a warning. Only raised under Error handling; see
                // ExportExecutionServer.BuildUnresolvedReferenceNotes.
                executionItem.ErrorType = ActivityRunProfileExecutionItemErrorType.UnresolvedReference;
                if (exportItem.UnresolvedReferenceMessageDetail is { } unresolvedDetail)
                    executionItem.ErrorMessageDetail = unresolvedDetail;
                else
                    executionItem.ErrorMessage = exportItem.UnresolvedReferenceMessage;
            }

            // Build sync outcome. A deferred item wrote nothing, so there is no export outcome to record.
            ActivityRunProfileExecutionItemSyncOutcome? exportOutcome = null;
            if (remediated && _syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            {
                // "Value corrected": the item's record is the correction, with the carrying attribute set from the
                // rejected value to the new one in its change record.
                exportOutcome = SyncOutcomeBuilder.AddRootOutcome(executionItem, ActivityRunProfileExecutionItemSyncOutcomeType.GeneratedValueRemediated,
                    detailCount: exportItem.AttributeChangeCount > 0 ? exportItem.AttributeChangeCount : null,
                    detailMessage: exportItem.GeneratedValueCollision!.Message);

                // The sentence is JIM's own, so it is stored as the message it was written from as well, for the portal
                // to show in the viewer's language (#3094); the English above stays what the REST API returns.
                if (exportItem.GeneratedValueCollision.MessageDetail is { } remediatedDetail
                    && remediatedDetail.ToEnglish() == exportOutcome.DetailMessage)
                    exportOutcome.DetailMessageDetail = remediatedDetail;
            }
            else if (!stillQueued && _syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            {
                var outcomeType = exportItem.ChangeType switch
                {
                    PendingExportChangeType.Delete or PendingExportChangeType.Disable => ActivityRunProfileExecutionItemSyncOutcomeType.Deprovisioned,
                    _ => ActivityRunProfileExecutionItemSyncOutcomeType.Exported
                };
                // The change type travels on a Deprovisioned outcome so the portal says Disabled rather than Deleted (#2085).
                exportOutcome = SyncOutcomeBuilder.AddRootOutcome(executionItem, outcomeType,
                    detailCount: exportItem.AttributeChangeCount > 0 ? exportItem.AttributeChangeCount : null,
                    stagedChangeType: exportItem.ChangeType.IsDeprovisioning() ? exportItem.ChangeType : null);
            }

            // A Disable carried out on an account an import rule holds: the join is kept, and the item says so (#3170).
            if (exportItem.JoinKept is { } joinKept && _syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            {
                SyncOutcomeBuilder.AddRootOutcome(executionItem, ActivityRunProfileExecutionItemSyncOutcomeType.ExportJoinKept,
                    targetEntityId: joinKept.ConnectedSystemObjectId,
                    targetEntityDescription: _connectedSystem.Name,
                    detailMessage: joinKept.DescribeForAdministrator(),
                    syncRuleId: joinKept.HoldingImportSyncRuleId,
                    syncRuleName: joinKept.HoldingImportSyncRuleName);
            }

            // Record why this export happened (#1223). An export run knows only that it had a queue of changes
            // to make; the synchronisation that put this one in the queue ran in a different Activity, and the
            // Pending Export carrying the link is deleted moments from now.
            ExportCausalEdgeBuilder.RecordQueueingCause(executionItem, exportItem, exportOutcome, _connectedSystem,
                await ResolveProvisioningRuleNameAsync(exportItem.ProvisioningSyncRuleId, repository));

            // Create CSO change record for export change history
            if (_csoChangeTrackingEnabled && exportItem.AttributeValueChanges.Count > 0)
            {
                var change = ExportChangeHistoryBuilder.BuildFromProcessedExportItem(
                    exportItem,
                    connectedSystemId,
                    executionItem,
                    _initiatedByType,
                    _initiatedById,
                    _initiatedByName);

                // A corrected value was not written to the Connected System: the record is of the queued change the
                // correction made, not of an export (#242, release 4).
                if (remediated)
                    change.ChangeType = ObjectChangeType.PendingExport;

                executionItem.ConnectedSystemObjectChange = change;
            }

            batchRpeis.Add(executionItem);
        }

        // Bulk insert this batch's RPEIs
        foreach (var rpei in batchRpeis)
        {
            rpei.ActivityId = _activity.Id;
            if (rpei.Id == Guid.Empty)
                rpei.Id = TimeOrderedIds.New();
            if (rpei.ConnectedSystemObjectChange != null)
                rpei.ConnectedSystemObjectChange.ActivityRunProfileExecutionItemId = rpei.Id;
            if (rpei.ConnectedSystemObject != null)
                rpei.SnapshotCsoDisplayFields(rpei.ConnectedSystemObject);
        }

        if (_syncOutcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
        {
            foreach (var rpei in batchRpeis)
                SyncOutcomeBuilder.BuildOutcomeSummary(rpei);
        }

        var hasRawSqlSupport = await repository.BulkInsertRpeisAsync(batchRpeis);

        if (_csoChangeTrackingEnabled)
            await repository.PersistRpeiCsoChangesAsync(batchRpeis);

        lock (_activityTotalsLock)
        {
            // Written by raw SQL, the items are counted into the Activity's totals now and go no further. A repository
            // without it (the in-memory one tests use) keeps them on the Activity, whose totals are counted from them when
            // the run completes.
            if (hasRawSqlSupport)
                Worker.AccumulateActivitySummaryStats(_activity, batchRpeis);
            else
                _activity.RunProfileExecutionItems.AddRange(batchRpeis);
        }
    }

    /// <summary>
    /// Finalises the export activity with completion message and stats.
    /// RPEIs are already persisted per-batch via PersistBatchRpeisAsync callback.
    /// </summary>
    /// <summary>
    /// Resolves what the export left outstanding and returns the run's completion message for the
    /// caller to write once every step has finished narrating.
    /// </summary>
    private async Task<JimMessage> ProcessExportResultAsync(ExportExecutionResult result, ThroughputTracker throughput)
    {
        // Resolve reference FKs on the change records this export wrote, plus any left over from the
        // preceding sync stage for this system (both persist reference DNs with ReferenceValueId
        // nulled for cross-batch FK safety). Paying the debt here keeps it from accumulating for the
        // next import's fixup, which previously inherited millions of unresolved rows at scale and
        // blew the bulk command timeout (Scale500k25kGroups, 2026-07-18). The fixup applies bounded
        // batches, so its statements stay inside the timeout regardless of volume.
        if (_csoChangeTrackingEnabled && _runMode != SyncRunMode.PreviewOnly)
        {
            await _phases.EnterAsync(RunPhaseKeys.ExportResolveReferences);
            var changeRecordsResolved = await _syncRepo.FixupCrossBatchChangeRecordReferenceIdsAsync(_connectedSystem.Id);
            if (changeRecordsResolved > 0)
                Log.Information("ProcessExportResultAsync: Resolved {Count} cross-batch change record reference FKs after export completion.", changeRecordsResolved);
        }

        // Update activity progress
        _activity.ObjectsProcessed = result.TotalPendingExports;

        // What the Connector said about how the run went (#1468): on the Activity itself, never as an execution item, so
        // the error counts stay what they are.
        ActivityMessage.AddConnectorWarnings(_activity, result.ConnectorWarnings);

        // Issue #1398: under Warn handling, references that could not be written because the referenced
        // object has no Connected System Object in this system are summarised on the Activity rather than
        // marked per object; under Error handling the per-object items above carry them, and under Ignore
        // they are logged only. Mirrors the import side's Warn summary.
        if (_connectedSystem.UnresolvedReferenceHandling == UnresolvedReferenceHandling.Warn && result.UnresolvableReferenceCount > 0)
        {
            AppendActivityWarning(ActivityMessage.Create(nameof(ActivityMessages.UnresolvableReferencesWarning), ActivityMessage.Plain(result.UnresolvableReferenceCount)));
        }

        // Issue #3078: queued references to a deleted Metaverse Object were withdrawn, whatever the handling, since they are
        // queued work this run removed rather than references left waiting.
        if (result.WithdrawnReferenceCount > 0)
        {
            AppendActivityWarning(ActivityMessage.Create(nameof(ActivityMessages.WithdrawnReferencesToDeletedObjectsWarning), ActivityMessage.Plain(result.WithdrawnReferenceCount)));
        }

        // Run Profile Safeguards (#1618): populated (zero when nothing was withheld) on every Export
        // run. A run that would exceed a limit attempts none of that change type; the withheld count
        // is therefore the whole of what was pending for that type at the start of the run, not a
        // partial figure.
        _activity.ExportCreatesWithheld = result.CreatesWithheld;
        _activity.ExportUpdatesWithheld = result.UpdatesWithheld;
        _activity.ExportDeletesWithheld = result.DeletesWithheld;

        if (result.CreatesWithheld > 0 && _runProfile.MaxCreates.HasValue)
            AppendActivityWarning(ActivityMessage.ExportWithheld(PendingExportChangeType.Create, _runProfile.MaxCreates.Value, result.CreatesWithheld));

        if (result.UpdatesWithheld > 0 && _runProfile.MaxUpdates.HasValue)
            AppendActivityWarning(ActivityMessage.ExportWithheld(PendingExportChangeType.Update, _runProfile.MaxUpdates.Value, result.UpdatesWithheld));

        if (result.DeletesWithheld > 0 && _runProfile.MaxDeletes.HasValue)
            AppendActivityWarning(ActivityMessage.ExportWithheld(PendingExportChangeType.Delete, _runProfile.MaxDeletes.Value, result.DeletesWithheld));

        if (result.QueuedChangesWithdrawnCount > 0)
            AppendActivityWarning(ActivityMessage.ExportWithdrawn(result.QueuedChangesWithdrawnCount, result.PendingExportsWithdrawnCount));

        // #1936: auto-confirmed exports whose values could not be recorded were left unconfirmed to be sent again.
        if (result.UnrecordedExportCount > 0)
            AppendActivityWarning(ActivityMessage.ExportUnrecorded(result.UnrecordedExportCount));

        // Contained so the exports stay successful, but never left to the service log alone (#1121, #2064).
        if (result.InitialPasswordStagingFailedCount > 0)
            AppendActivityWarning(ActivityMessage.InitialPasswordsNotStaged(result.InitialPasswordStagingFailedCount));

        if (result.InitialPasswordMarkingFailedCount > 0)
            AppendActivityWarning(ActivityMessage.InitialPasswordMarkingFailed(result.InitialPasswordMarkingFailedCount));

        // #2723: contained so the exports stay successful, but never left to the service log alone.
        if (result.PartitionRecordingFailedCount > 0)
            AppendActivityWarning(ActivityMessage.PartitionsNotRecorded(result.PartitionRecordingFailedCount));

        // #2021: contained so the exports stay successful, but never left to the service log alone.
        if (result.ExchangeChangeStagingFailedCount > 0)
            AppendActivityWarning(ActivityMessage.ExchangeChangesNotStaged(result.ExchangeChangeStagingFailedCount));

        // #2160: an Initial Password not queued because another account's change holds the queue's one row.

        // Set completion message based on mode and results
        JimMessage completionMessage;
        if (_runMode == SyncRunMode.PreviewOnly)
        {
            completionMessage = ActivityMessage.ExportPreviewComplete(result.TotalPendingExports);
        }
        else
        {
            var processed = result.SuccessCount + result.FailedCount + result.DeferredCount;
            completionMessage = ActivityMessage.ExportComplete(
                result.SuccessCount, result.FailedCount, result.DeferredCount, throughput.CompletionArgument(processed),
                result.PartiallyExportedCount);
        }

        await _syncRepo.UpdateActivityAsync(_activity);

        // Log summary
        if (result.FailedCount > 0)
        {
            Log.Warning("ProcessExportResultAsync: Export completed with failures. {Success} succeeded, {Failed} failed, {Deferred} deferred",
                result.SuccessCount, result.FailedCount, result.DeferredCount);
        }
        else
        {
            Log.Information("ProcessExportResultAsync: Export completed successfully. {Success} succeeded, {Deferred} deferred",
                result.SuccessCount, result.DeferredCount);
        }

        return completionMessage;
    }

    /// <summary>
    /// Appends a sentence to the Activity's warning message, newline-separated from anything already
    /// there. <see cref="Worker.CompleteActivityBasedOnExecutionResultsAsync"/> turns a non-empty
    /// warning message into Complete with warning once the Activity finishes.
    /// </summary>
    private void AppendActivityWarning(JimMessage additionalWarning) => ActivityMessage.AddWarning(_activity, additionalWarning);

    /// <summary>
    /// Creates a new connector instance for use by a parallel export batch.
    /// Each parallel batch needs its own connector to avoid thread-safety issues
    /// with shared connection state (e.g., LdapConnection).
    /// </summary>
    private IConnector CreateConnectorForParallelBatch()
    {
        return _connectorFactory.Create(_connectedSystem.ConnectorDefinition.Name);
    }

    /// <summary>
    /// Gets a preview of exports that would be executed without actually running them.
    /// </summary>
    public async Task<ExportExecutionResult> GetExportPreviewAsync()
    {
        Log.Information("GetExportPreviewAsync: Generating preview for {SystemName}", _connectedSystem.Name);

        // Always use preview mode for this method
        return await _syncServer.ExecuteExportsAsync(_connectedSystem, _connector, SyncRunMode.PreviewOnly);
    }

    /// <summary>
    /// The error type recorded on an export's Run Profile Execution Item for the way its Connector classified the
    /// failure. Anything unclassified is an Unhandled Error, which fails the Activity.
    /// </summary>
    internal static ActivityRunProfileExecutionItemErrorType ToExecutionItemErrorType(ConnectedSystemExportErrorType? exportErrorType) =>
        exportErrorType switch
        {
            ConnectedSystemExportErrorType.InvalidGeneratedExternalId => ActivityRunProfileExecutionItemErrorType.InvalidGeneratedExternalId,
            // A refusal JIM made deliberately (#492), naming configuration an administrator has to
            // act on; the UnhandledError bucket would read as a JIM defect and fail the Activity.
            ConnectedSystemExportErrorType.ClassMembershipRequirementsNotMet => ActivityRunProfileExecutionItemErrorType.ClassMembershipRequirementsNotMet,
            // The Connected System holds the value already: a data conflict for an administrator (or, release 4,
            // Collision Remediation) to resolve, which the Connector told apart from other failures.
            ConnectedSystemExportErrorType.UniqueValueAlreadyInUse => ActivityRunProfileExecutionItemErrorType.UniqueValueAlreadyInUse,
            // Active Directory will not enable an account with no password (#2039): the message names the
            // configuration to change, so it is not a JIM defect and must not fail the Activity as one.
            ConnectedSystemExportErrorType.PasswordRequiredToEnableAccount => ActivityRunProfileExecutionItemErrorType.PasswordRequiredToEnableAccount,
            // #2118: the Connected System said no (or JIM declined a write it could not read back), each for a reason an
            // administrator can act on. Left to the default arm they read as JIM defects and failed the Activity.
            ConnectedSystemExportErrorType.OutsideManagedScope => ActivityRunProfileExecutionItemErrorType.OutsideManagedScope,
            ConnectedSystemExportErrorType.AccessDenied => ActivityRunProfileExecutionItemErrorType.AccessDenied,
            ConnectedSystemExportErrorType.RejectedByConnectedSystem => ActivityRunProfileExecutionItemErrorType.RejectedByConnectedSystem,
            ConnectedSystemExportErrorType.PlaceholderMemberConstraintViolation => ActivityRunProfileExecutionItemErrorType.PlaceholderMemberConstraintViolation,
            ConnectedSystemExportErrorType.MissingDependency => ActivityRunProfileExecutionItemErrorType.MissingDependency,
            ConnectedSystemExportErrorType.ConcurrencyConflict => ActivityRunProfileExecutionItemErrorType.ConcurrencyConflict,
            // Only General (a failure the Connector could not classify) and no classification at all remain.
            _ => ActivityRunProfileExecutionItemErrorType.UnhandledError,
        };
}
