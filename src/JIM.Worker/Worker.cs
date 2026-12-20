// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using JIM.Models.Localisation;
using JIM.Application.Resources;
using JIM.Application.Localisation;
using JIM.Application;
using JIM.Application.Hosting;
using JIM.Application.Diagnostics;
using JIM.Application.Utilities;
using JIM.Application.Servers;
using JIM.Application.Services;
using JIM.Data.Repositories;
using JIM.Application.Interfaces;
using JIM.Connectors;
using JIM.Models.Activities;
using JIM.Models.Core;
using JIM.Models.Operations;
using JIM.Models.Exceptions;
using JIM.Models.Interfaces;
using JIM.Models.Enums;
using Microsoft.EntityFrameworkCore;
using JIM.Models.Staging;
using JIM.Models.Sync;
using JIM.Models.Tasking;
using JIM.Models.Transactional;
using JIM.Models.Utility;
using JIM.PostgresData;
using JIM.Utilities;
using JIM.Worker.Processors;
using Serilog;
using Serilog.Formatting.Compact;
using Serilog.Formatting.Json;
namespace JIM.Worker;

// **************************************************************************************
// Junctional Identity Manager - Background Worker
//
// Needs to:
// - Loop until asked to close down
// - Check the database for manual synchronisation tasks
// - Check the database for scheduled synchronisation tasks
// - Check the database for data generation template tasks
// - Create tasks for the jobs, keeping track of cancellation tokens
// - Execute the tasks
//
// The sync tasks will need to perform:
// - Import data from Connected Systems via connectors
// - Reconcile updates to objects internally, i.e. connector space and Metaverse Objects
// - Export data to Connected Systems via connectors
//
// Required environment variables:
// -------------------------------
// JIM_LOG_LEVEL
// JIM_LOG_PATH
// JIM_DB_HOSTNAME - validated by data layer
// JIM_DB_NAME - validated by data layer
// JIM_DB_USERNAME - validated by data layer
// JIM_DB_PASSWORD - validated by data layer
//
// Design Pattern:
// https://docs.microsoft.com/en-us/dotnet/core/extensions/workers
//
// **************************************************************************************

public class Worker : BackgroundService
{
    private readonly IJimApplicationFactory _jimFactory;
    private readonly IConnectorFactory _connectorFactory;
    private readonly IDbContextFactory<JIM.PostgresData.JimDbContext> _dbContextFactory;

    /// <summary>
    /// The worker tasks currently being executed.
    /// </summary>
    private List<TaskTask> CurrentTasks { get; } = new();
    private readonly object _currentTasksLock = new();

    /// <summary>
    /// Unique Value Generation (#242, Phase 2 work package G): one reservation set for the worker's whole
    /// process lifetime, handed to every <see cref="SyncFullSyncTaskProcessor"/> and
    /// <see cref="SyncDeltaSyncTaskProcessor"/> this worker constructs, so two schedule steps racing in
    /// parallel can never both claim the same generated candidate before either has written it to the database
    /// (plan decision 13). Each run releases its own claims in a <c>finally</c> at the end of
    /// <c>PerformFullSyncAsync</c> / <c>PerformDeltaSyncAsync</c>; this set itself outlives every individual run.
    /// </summary>
    private readonly JIM.Application.UniqueValues.UniqueValueReservationSet _uniqueValueReservations = new();

    /// <summary>How often the memory guard reads memory while tasks run.</summary>
    private static readonly TimeSpan MemoryGuardInterval = TimeSpan.FromSeconds(1);

    private readonly HostMemoryProbe _memoryProbe = new();
    private readonly WorkerMemoryGuard _memoryGuard = new();

    /// <summary>
    /// The synchronisation loop's heartbeat writer; the memory guard also writes through it, out of turn, when it stops
    /// work. Set before the guard's loop starts.
    /// </summary>
    private ServiceHeartbeatWriter? _heartbeat;

    public Worker(IJimApplicationFactory jimFactory, IConnectorFactory connectorFactory, IDbContextFactory<JIM.PostgresData.JimDbContext> dbContextFactory)
    {
        _jimFactory = jimFactory;
        _connectorFactory = connectorFactory;
        _dbContextFactory = dbContextFactory;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        InitialiseLogging();
        DatabaseTransportSecurity.LogConfiguration();
        Log.Information("ExecuteAsync: {FipsMode}", FipsModeGuard.Describe(FipsModeGuard.Current));

        // Enable performance diagnostics - logs span completions with timing info
        // Threshold of 100ms means operations taking longer will be logged at Warning level
        using var diagnosticListener = Diagnostics.EnableLogging(slowOperationThresholdMs: 100);

        Log.Information("Starting JIM.Worker — connection pool: Min={MinPoolSize}, Max={MaxPoolSize}",  5, 30);

        // Log the effective GC configuration once at startup (#917): memory behaviour at scale
        // depends on Server GC and dynamic adaptation (DATAS) being what we think they are, and
        // this is the only reliable way to see the resolved values inside the container.
        Log.Information("GC configuration: {GcConfiguration}",
            string.Join(", ", GC.GetConfigurationVariables().Select(kvp => $"{kvp.Key}={kvp.Value}")));

        // as JIM.Worker is the first JimApplication client to start, it's responsible for ensuring the database is initialised.
        // other JimApplication clients will need to check if the app is ready before completing their initialisation.
        // JimApplication instances are ephemeral and should be disposed as soon as a request/batch of work is complete (for database tracking reasons).
        using var mainLoopJim = _jimFactory.Create();

        // Wait for the database server before the first database call, rather than failing and relying on the
        // supervisor to have started PostgreSQL first (a pod starts all its containers at once). The health-check
        // heartbeat is kept fresh meanwhile, so the container is not judged unhealthy for waiting.
        await mainLoopJim.WaitForDatabaseAsync(JimApplication.DefaultDatabaseWaitBudget,
            _ => HealthcheckFile.TouchAsync(), stoppingToken);

        // Migrations and cache warming can outlast the health check's threshold on a large installation, and Podman
        // restarts a container whose liveness check fails, which would kill a migration part-way, over and over. The
        // heartbeat is kept fresh until the main loop takes over.
        await HealthcheckFile.KeepFreshWhileAsync(async () =>
        {
            await mainLoopJim.InitialiseDatabaseAsync();

            // first of all check if there's any tasks that have been requested for cancellation but have not yet been processed.
            // this scenario is expected to be for when the worker unexpectedly quits and can't execute cancellations.
            foreach (var taskToCancel in await mainLoopJim.Tasking.GetWorkerTasksThatNeedCancellingAsync())
                await mainLoopJim.Tasking.CancelWorkerTaskAsync(taskToCancel);

            // Recover any tasks stuck in Processing status from a previous crash.
            // At startup, ALL Processing tasks are orphaned (the worker just started, nothing is genuinely processing),
            // so we use TimeSpan.Zero to recover them all immediately without waiting for the stale timeout.
            // A crash report from the last crash, if .NET wrote one, says where it crashed (#3339).
            var recoveredCount = await mainLoopJim.Tasking.RecoverStaleWorkerTasksAsync(TimeSpan.Zero, ReadLastCrash());
            if (recoveredCount > 0)
                Log.Warning("ExecuteAsync: Recovered {Count} stale worker task(s) from previous crash", recoveredCount);

            // Recover any Pending Exports left stranded in Status Executing by a worker crash or restart
            // mid-export. At startup nothing can genuinely be exporting, so every Executing row is a leftover;
            // without this it is picked up by neither the export queue nor import reconciliation (which now
            // deliberately excludes Executing) and would be stranded forever.
            var recoveredExportCount = await mainLoopJim.ExportExecution.RecoverStrandedExecutingPendingExportsAsync();
            if (recoveredExportCount > 0)
                Log.Warning("ExecuteAsync: Recovered {Count} stranded Executing Pending Export(s) from previous crash", recoveredExportCount);

            // Remove Pending Exports a large staging call was still writing when the Worker stopped (#2919). They are not
            // yet in effect: no reader sees them and nothing would finish them.
            var incompleteCount = await mainLoopJim.ExportExecution.RemoveIncompletePendingExportsAsync();
            if (incompleteCount > 0)
                Log.Warning("ExecuteAsync: Removed {Count} Pending Export(s) left unfinished by a previous crash", incompleteCount);

            // Remove Metaverse Objects a synchronisation page projected and never published because the Worker stopped
            // mid-page (#2848). Left in place, nothing is joined to them, and the next run projects their sources again.
            var unpublished = await mainLoopJim.Metaverse.RemoveUnpublishedMetaverseObjectsAsync();
            if (unpublished.RemovedIds.Count > 0)
                Log.Warning("ExecuteAsync: Removed {Count} Metaverse Object(s) a synchronisation projected and never published before a previous crash",
                    unpublished.RemovedIds.Count);
            if (unpublished.KeptJoinedIds.Count > 0)
                Log.Warning("ExecuteAsync: Kept {Count} unpublished Metaverse Object(s) another synchronisation joined; their sources will be projected again: {MvoIds}",
                    unpublished.KeptJoinedIds.Count, unpublished.KeptJoinedIds.Take(20));
        });

        // The same liveness as the health-check heartbeat file, written to the database for administrators: the
        // Operations page reads it to show whether the Worker is up, what it is running and since when, and which
        // version. Written wherever the file is touched; the writer throttles itself and never lets a failed write
        // into this loop.
        var heartbeat = ServiceHeartbeatWriter.ForThisProcess(JimService.WorkerSync);
        _heartbeat = heartbeat;

        // The memory guard runs on its own loop rather than this one: under memory pressure this loop's database round
        // trips slow down just when the guard most needs to act, and a run that is growing fast is seconds from being
        // killed.
        var memoryGuard = Task.Run(() => GuardMemoryAsync(stoppingToken), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Touch the health-check heartbeat file each iteration, so the container runtime knows the loop is alive
            await HealthcheckFile.TouchAsync();

            var (currentWork, currentWorkStartedAt) = WorkerCurrentWork.Describe(SnapshotCurrentTasks());
            await heartbeat.WriteAsync(mainLoopJim, currentWork, currentWorkStartedAt, null, stoppingToken);

            // if processing no tasks:
            //      get the next batch of parallel tasks and execute them all at once or the next sequential task and execute that
            // if processing tasks:
            //      get the worker tasks for those being processed
            //      foreach: if the status is cancellation requested, then cancel the task

            if (CurrentTasks.Count > 0)
            {
                // Sweep entries whose Task has terminated without running its own epilogue: an exception
                // escaping a dispatch case (a completion write failing on a poisoned DbContext was the
                // observed trigger, #1568) leaves the entry here forever, which pins this branch and stops
                // the loop ever polling for new work again, while heartbeating a dead task. Observe the
                // fault loudly and drop the entry so the worker lives; the task row itself is left to
                // stale-task recovery.
                foreach (var defunctTaskEntry in GetDefunctTaskEntries(CurrentTasks))
                {
                    Log.Error(defunctTaskEntry.Task.Exception,
                        "ExecuteAsync: Worker task {TaskId} terminated without completing its own epilogue; dropping it from the in-flight list so the worker keeps processing. Its task row is left for stale-task recovery.",
                        defunctTaskEntry.TaskId);
                    lock (_currentTasksLock)
                        CurrentTasks.Remove(defunctTaskEntry);
                }

                if (CurrentTasks.Count == 0)
                    continue;

                try
                {
                    // Update heartbeats for all tasks we're currently processing so the scheduler
                    // (and future worker restarts) know these tasks are still alive
                    var activeTaskIds = CurrentTasks.Select(t => t.TaskId).ToArray();
                    await mainLoopJim.Tasking.UpdateWorkerTaskHeartbeatsAsync(activeTaskIds);

                    // check the database to see if we need to cancel any tasks we're currently processing...
                    var workerTaskIds = activeTaskIds;
                    var workerTasksToCancel = await mainLoopJim.Tasking.GetWorkerTasksThatNeedCancellingAsync(workerTaskIds);
                    foreach (var workerTaskToCancel in workerTasksToCancel)
                    {
                        var taskTask = CurrentTasks.SingleOrDefault(t => t.TaskId == workerTaskToCancel.Id);
                        if (taskTask != null)
                        {
                            Log.Information($"ExecuteAsync: Cancelling task {workerTaskToCancel.Id}...");
                            taskTask.CancellationTokenSource.Cancel();
                            await mainLoopJim.Tasking.CancelWorkerTaskAsync(workerTaskToCancel);
                            lock (_currentTasksLock)
                                CurrentTasks.Remove(taskTask);
                        }
                        else
                        {
                            Log.Debug($"ExecuteAsync: No need to cancel task id {workerTaskToCancel.Id} as it seems to have finished processing.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "ExecuteAsync: Error during heartbeat update or cancellation check. Will retry on next cycle.");
                }

                // Pace the busy loop. Without this delay the loop spins as fast as the two round
                // trips above allow (~200 iterations/s measured at Scale500k25kGroups: 6.7M
                // heartbeat UPDATEs, 6.7M cancellation SELECTs and 16.4M connection-pool resets
                // over one run), hammering the database throughout every long-running task.
                // 2s matches the idle branch; stale-task recovery tolerates far coarser
                // heartbeats, and cancellation latency of up to 2s is acceptable.
                await Task.Delay(2000, stoppingToken);
            }
            else
            {
                // look for new tasks to process...
                var newWorkerTasksToProcess = await mainLoopJim.Tasking.GetNextWorkerTasksToProcessAsync();
                if (newWorkerTasksToProcess.Count == 0)
                {
                    Log.Debug("ExecuteAsync: No tasks on queue. Sleeping...");

                    await PerformIdleTickAsync(mainLoopJim);

                    await Task.Delay(2000, stoppingToken);
                }
                else
                {
                    // Log parallel execution when multiple tasks are dispatched together
                    if (newWorkerTasksToProcess.Count > 1)
                    {
                        Log.Information("ExecuteAsync: Starting PARALLEL execution of {Count} tasks", newWorkerTasksToProcess.Count);
                        for (var i = 0; i < newWorkerTasksToProcess.Count; i++)
                        {
                            var t = newWorkerTasksToProcess[i];
                            var taskDescription = t is SynchronisationWorkerTask syncTask
                                ? $"ConnectedSystem={syncTask.ConnectedSystemId}, RunProfile={syncTask.ConnectedSystemRunProfileId}"
                                : t.GetType().Name;
                            Log.Information("ExecuteAsync:   Parallel task {Index}/{Total}: {TaskId} ({Description})",
                                i + 1, newWorkerTasksToProcess.Count, t.Id, taskDescription);
                        }
                    }

                    foreach (var mainLoopNewWorkerTask in newWorkerTasksToProcess)
                    {
                        var cancellationTokenSource = new CancellationTokenSource();
                        var memoryNotes = new TaskMemoryNotes();
                        var isParallel = newWorkerTasksToProcess.Count > 1;
                        var task = Task.Run(async () =>
                        {
                            // create an instance of JIM, specific to the processing of this task.
                            // we can't use the main-loop instance, due to Entity Framework having connection sharing issues.
                            // IMPORTANT: taskJim must be disposed to release database connections and prevent deadlocks.
                            using var taskJim = _jimFactory.Create();
                            var syncRepo = taskJim.SyncRepository;
                            var syncServer = new JIM.Application.Servers.SyncServer(taskJim);

                            // we want to re-retrieve the worker task using this instance of JIM, so there's no chance of any cross-JIM-instance issues
                            var newWorkerTask = await taskJim.Tasking.GetWorkerTaskAsync(mainLoopNewWorkerTask.Id) ??
                                                throw new InvalidDataException($"WorkerTask '{mainLoopNewWorkerTask.Id}' could not be retrieved.");

                            newWorkerTask.Activity.Executed = DateTime.UtcNow;
                            await taskJim.Activities.UpdateActivityAsync(newWorkerTask.Activity);

                            switch (newWorkerTask)
                            {
                                case ExampleDataTemplateWorkerTask dataGenTemplateServiceTask:
                                {
                                    Log.Information("ExecuteAsync: ExampleDataTemplateServiceTask received for template id: " + dataGenTemplateServiceTask.TemplateId);
                                    var dataGenerationTemplate = await taskJim.ExampleData.GetTemplateAsync(dataGenTemplateServiceTask.TemplateId);
                                    if (dataGenerationTemplate == null)
                                    {
                                        Log.Warning($"ExecuteAsync: data generation template {dataGenTemplateServiceTask.TemplateId} not found.");
                                    }
                                    else
                                    {
                                        try
                                        {
                                            // Progress callback to update activity with generation progress and message
                                            async Task ProgressCallback(int totalObjects, int objectsProcessed, string? message)
                                            {
                                                newWorkerTask.Activity.ObjectsToProcess = totalObjects;
                                                newWorkerTask.Activity.ObjectsProcessed = objectsProcessed;
                                                newWorkerTask.Activity.Message = message;
                                                await taskJim.Activities.UpdateActivityAsync(newWorkerTask.Activity);
                                            }

                                            // Get settings for progress updates and batch size
                                            var progressUpdateInterval = await taskJim.ServiceSettings.GetSettingValueAsync(
                                                Constants.SettingKeys.ProgressUpdateInterval,
                                                TimeSpan.FromSeconds(1));
                                            var batchSize = await taskJim.ServiceSettings.GetSyncPageSizeAsync();
                                            Log.Information("ExecuteAsync: Data generation progress update interval: {Interval}, batch size: {BatchSize}",
                                                progressUpdateInterval, batchSize);

                                            var objectsCreated = await taskJim.ExampleData.ExecuteTemplateAsync(
                                                dataGenTemplateServiceTask.TemplateId,
                                                cancellationTokenSource.Token,
                                                ProgressCallback,
                                                progressUpdateInterval,
                                                batchSize,
                                                dataGenTemplateServiceTask.InitiatedByType,
                                                dataGenTemplateServiceTask.InitiatedById,
                                                dataGenTemplateServiceTask.InitiatedByName,
                                                newWorkerTask.Activity.Id,
                                                _uniqueValueReservations);
                                            newWorkerTask.Activity.TotalCreated = objectsCreated;
                                            // Clear the transient progress message ("Persisting to database... batch X/Y")
                                            // so the completed Activity does not retain a stale in-progress status line.
                                            newWorkerTask.Activity.Message = null;
                                            await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);
                                        }
                                        catch (Exception ex)
                                        {
                                            await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                            Log.Error(ex, "ExecuteAsync: Unhandled exception whilst executing data generation template: " + dataGenTemplateServiceTask.TemplateId);
                                        }
                                        finally
                                        {
                                            Log.Information($"ExecuteAsync: Completed data generation template ({dataGenTemplateServiceTask.TemplateId}) execution in {newWorkerTask.Activity.ExecutionTime}.");
                                        }
                                    }

                                    break;
                                }
                                case SynchronisationWorkerTask syncWorkerTask:
                                {
                                    var initiatedByDisplay = newWorkerTask.InitiatedByName ?? "Unknown";
                                    if (isParallel)
                                    {
                                        Log.Information("ExecuteAsync: SynchronisationWorkerTask received for Run Profile id: {RunProfileId}, initiated by: {InitiatedBy} [PARALLEL execution]",
                                            syncWorkerTask.ConnectedSystemRunProfileId, initiatedByDisplay);
                                    }
                                    else
                                    {
                                        Log.Information("ExecuteAsync: SynchronisationWorkerTask received for Run Profile id: {RunProfileId}, initiated by: {InitiatedBy}",
                                            syncWorkerTask.ConnectedSystemRunProfileId, initiatedByDisplay);
                                    }
                                    {
                                        // Loaded with change tracking (see LoadConnectedSystemForSynchronisationAsync), after the ids of the
                                        // configuration changes awaiting synchronisation are read (#2615): that order is what lets the
                                        // processor claim them safely.
                                        var (connectedSystem, eligibleConfigurationChangeIds) = await LoadConnectedSystemForSynchronisationAsync(taskJim, syncRepo, syncWorkerTask.ConnectedSystemId);
                                        if (connectedSystem != null)
                                        {
                                            // Resolve the connector for this Connected System's connector definition
                                            var connector = _connectorFactory.Create(connectedSystem.ConnectorDefinition.Name);

                                            // work out what type of Run Profile we're being asked to run
                                            var runProfile = connectedSystem.RunProfiles?.SingleOrDefault(rp => rp.Id == syncWorkerTask.ConnectedSystemRunProfileId);
                                            if (runProfile != null)
                                            {
                                                // A Run Profile disabled since this task was queued does not run (#2740): a
                                                // Schedule queues every step when it starts, so the queue's own refusal cannot
                                                // catch it. Refused before any step is declared; the task still completes below,
                                                // so a Schedule moves on under its failure rules.
                                                if (await RefuseIfRunProfileDisabledAsync(taskJim, newWorkerTask.Activity, runProfile))
                                                    break;

                                                // An import of this Connected System stopped part-way (#2521): a synchronisation would read the
                                                // half-saved import. Refused the same way, before any step is declared.
                                                if (await RefuseIfImportIncompleteAsync(taskJim, newWorkerTask.Activity, connectedSystem, runProfile))
                                                    break;

                                                // Record the steps this run can perform before it starts, so the
                                                // Activity shows the whole journey rather than only the step it has
                                                // reached (#454). Owned here because every run type needs it declared
                                                // the same way, and closed out in the finally below whatever happens.
                                                var phaseReporter = await ActivityPhaseReporter.StartAsync(
                                                    syncRepo, newWorkerTask.Activity, connector, connectedSystem, runProfile);
                                                var runFailed = false;

                                                try
                                                {
                                                    switch (runProfile.RunType)
                                                    {
                                                        // hand processing of the sync task to a dedicated task processor to keep the worker abstract of specific tasks
                                                        case ConnectedSystemRunType.FullImport:
                                                        {
                                                            var syncEngine = new JIM.Application.Servers.SyncEngine();
                                                            var importProcessor = new SyncImportTaskProcessor(taskJim, syncRepo, syncServer, syncEngine, connector, connectedSystem, runProfile, newWorkerTask, cancellationTokenSource, _dbContextFactory, phaseReporter);
                                                            await importProcessor.PerformImportAsync();
                                                            break;
                                                        }
                                                        case ConnectedSystemRunType.DeltaImport:
                                                        {
                                                            // Delta Import uses the same import processor as Full Import.
                                                            // The connector's ImportAsync method checks the Run Profile type
                                                            // to determine whether to do full or delta import.
                                                            var syncEngine = new JIM.Application.Servers.SyncEngine();
                                                            var importProcessor = new SyncImportTaskProcessor(taskJim, syncRepo, syncServer, syncEngine, connector, connectedSystem, runProfile, newWorkerTask, cancellationTokenSource, _dbContextFactory, phaseReporter);
                                                            await importProcessor.PerformImportAsync();
                                                            break;
                                                        }
                                                        case ConnectedSystemRunType.FullSynchronisation:
                                                        {
                                                            await EnsureExportRuleCoverageForSynchronisationAsync(syncRepo, newWorkerTask.Activity, phaseReporter, cancellationTokenSource.Token);
                                                            var syncEngine = new JIM.Application.Servers.SyncEngine();
                                                            var syncFullSyncTaskProcessor = new SyncFullSyncTaskProcessor(syncEngine, syncServer, syncRepo, connectedSystem, runProfile, newWorkerTask.Activity, cancellationTokenSource, phaseReporter, _uniqueValueReservations,
                                                                new JIM.Worker.UniqueValues.WorkerUniquenessProbeSessionHost(_jimFactory, _connectorFactory),
                                                                eligibleConfigurationChangeIds);
                                                            await syncFullSyncTaskProcessor.PerformFullSyncAsync();

                                                            // Stranded-value sweep (#1549): runs only when an earlier Connector Space clear armed
                                                            // this system (StrandedValueSweepPending); every other Full Synchronisation run pays
                                                            // one boolean read. Delta Synchronisation deliberately does not call this.
                                                            await taskJim.ConnectedSystems.ExecuteStrandedValueSweepIfArmedAsync(connectedSystem, newWorkerTask.Activity);
                                                            break;
                                                        }
                                                        case ConnectedSystemRunType.Export:
                                                        {
                                                            var syncExportTaskProcessor = new SyncExportTaskProcessor(syncServer, syncRepo, connector, connectedSystem, runProfile, newWorkerTask, cancellationTokenSource,
                                                                                        syncRepoFactory: () => {
                                                                                            // The scope owns the per-batch JimApplication; the batch disposes it,
                                                                                            // releasing the context's pooled connection (issue: Scale200k10kGroups
                                                                                            // export exhausted the pool with one pinned connection per batch).
                                                                                            var parallelJim = _jimFactory.Create();
                                                                                            return new SyncRepositoryScope(parallelJim.SyncRepository, parallelJim);
                                                                                        },
                                                                                        connectorFactory: _connectorFactory,
                                                                                        phaseReporter: phaseReporter,
                                                                                        uniqueValueReservations: _uniqueValueReservations);
                                                            await syncExportTaskProcessor.PerformExportAsync();
                                                            break;
                                                        }
                                                        case ConnectedSystemRunType.DeltaSynchronisation:
                                                        {
                                                            await EnsureExportRuleCoverageForSynchronisationAsync(syncRepo, newWorkerTask.Activity, phaseReporter, cancellationTokenSource.Token);
                                                            var syncEngine = new JIM.Application.Servers.SyncEngine();
                                                            var syncDeltaSyncTaskProcessor = new SyncDeltaSyncTaskProcessor(syncEngine, syncServer, syncRepo, connectedSystem, runProfile, newWorkerTask.Activity, cancellationTokenSource, phaseReporter, _uniqueValueReservations,
                                                                new JIM.Worker.UniqueValues.WorkerUniquenessProbeSessionHost(_jimFactory, _connectorFactory),
                                                                eligibleConfigurationChangeIds);
                                                            await syncDeltaSyncTaskProcessor.PerformDeltaSyncAsync();
                                                            break;
                                                        }
                                                        default:
                                                            Log.Error($"ExecuteAsync: Unsupported run type: {runProfile.RunType}");
                                                            break;
                                                    }

                                                    // Task completed. Determine final status based on execution results.
                                                    // Skip if cancelled — the activity is already marked Cancelled by CancelWorkerTaskAsync.
                                                    if (!cancellationTokenSource.IsCancellationRequested)
                                                    {
                                                        var completionResult = await CompleteActivityBasedOnExecutionResultsAsync(taskJim, newWorkerTask.Activity);

                                                        // #1605: a Full Import that genuinely completed successfully arms the stranded-value
                                                        // sweep's gate, so the next Full Synchronisation of this system can tell a re-imported
                                                        // Connector Space apart from an empty or half-rebuilt one. Delta Import shares this case
                                                        // but must never stamp this: the gate exists precisely because only a Full Import proves
                                                        // every object that should be present was looked for.
                                                        if (runProfile.RunType == ConnectedSystemRunType.FullImport &&
                                                            FullImportSuccessEvaluator.IsSuccessfulFullImport(completionResult.Status, completionResult.ObjectLevelErrorCount, newWorkerTask.Activity.DetectedDeletionsWithheld ?? 0))
                                                        {
                                                            await taskJim.ConnectedSystems.RecordSuccessfulFullImportAsync(connectedSystem, DateTime.UtcNow);
                                                        }
                                                    }
                                                }
                                                catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
                                                {
                                                    // Connector threw OperationCanceledException in response to the CTS being cancelled.
                                                    // Activity is already marked Cancelled by CancelWorkerTaskAsync — nothing more to do.
                                                    runFailed = true;
                                                    Log.Information("ExecuteAsync: Task {TaskId} cancelled during processing.", newWorkerTask.Id);
                                                }
                                                catch (Exception ex)
                                                {
                                                    // we log unhandled exceptions to the history to enable sync operators/admins to be able to easily view
                                                    // issues with connectors through JIM, rather than an admin having to dig through server logs.
                                                    runFailed = true;
                                                    await SafeFailActivityAsync(taskJim, newWorkerTask.Activity, ex, "Unhandled exception whilst executing sync run", ActivityMessage.ContextSyncRunUnhandled());
                                                }
                                                finally
                                                {
                                                    // Close the run's steps out: whatever was running is completed, or recorded as
                                                    // the step the run failed in, which is where an administrator needs to look.
                                                    await phaseReporter.FinishAsync(runFailed || cancellationTokenSource.IsCancellationRequested);

                                                    // record how long the sync run took, whether it was successful, or not.
                                                    var parallelSuffix = isParallel ? " [PARALLEL]" : "";
                                                    Log.Information("ExecuteAsync: Completed processing of {TargetName} sync run in {ExecutionTime}{ParallelSuffix}",
                                                        newWorkerTask.Activity.TargetName, newWorkerTask.Activity.ExecutionTime, parallelSuffix);
                                                }
                                            }
                                            else
                                            {
                                                Log.Warning($"ExecuteAsync: sync task specifies Run Profile id {syncWorkerTask.ConnectedSystemRunProfileId} but no such profile found on Connected System id {syncWorkerTask.ConnectedSystemId}.");
                                            }
                                        }
                                        else
                                        {
                                            Log.Warning($"ExecuteAsync: sync task specifies Connected System id {syncWorkerTask.ConnectedSystemId} but no such Connected System found.");
                                        }
                                    }
                                    break;
                                }
                                case ClearConnectedSystemObjectsWorkerTask clearConnectedSystemObjectsTask:
                                {
                                    Log.Information("ExecuteAsync: ClearConnectedSystemObjectsTask received for Connected System id: " + clearConnectedSystemObjectsTask.ConnectedSystemId);
                                    if (clearConnectedSystemObjectsTask.InitiatedByType == ActivityInitiatorType.NotSet)
                                    {
                                        Log.Error($"ExecuteAsync: ClearConnectedSystemObjectsTask {clearConnectedSystemObjectsTask.Id} is missing initiator information. Cannot continue processing worker task.");
                                    }
                                    else
                                    {
                                        // we just need to verify the Connected System exists; ClearConnectedSystemObjectsAsync
                                        // operates on the ID directly, so Core is sufficient here.
                                        var connectedSystem = await taskJim.ConnectedSystems.GetConnectedSystemCoreAsync(clearConnectedSystemObjectsTask.ConnectedSystemId, withChangeTracking: true);
                                        if (connectedSystem == null)
                                        {
                                            Log.Warning($"ExecuteAsync: Connected System id {clearConnectedSystemObjectsTask.ConnectedSystemId} doesn't exist. Cannot continue.");
                                            return;
                                        }

                                        try
                                        {
                                            // initiate clearing the Connected System
                                            var clearResult = await taskJim.ConnectedSystems.ClearConnectedSystemObjectsAsync(
                                                clearConnectedSystemObjectsTask.ConnectedSystemId,
                                                clearConnectedSystemObjectsTask.DeleteChangeHistory);

                                            // store removal stats on the activity before completing
                                            newWorkerTask.Activity.ClearedPendingExportCount = clearResult.PendingExportsRemoved;
                                            newWorkerTask.Activity.ClearedConnectedSystemObjectCount = clearResult.ConnectedSystemObjectsRemoved;
                                            newWorkerTask.Activity.ClearedJoinRecordCount = clearResult.JoinRecordsWritten;

                                            // the Delta Import starting points the clear removed (#2724); null when there were none
                                            newWorkerTask.Activity.MessageDetail = ActivityMessage.DeltaImportReset(clearResult);

                                            // task completed successfully, complete the activity
                                            await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);
                                        }
                                        catch (Exception ex)
                                        {
                                            await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                            Log.Error(ex, "ExecuteAsync: Unhandled exception whilst executing clear Connected System task.");
                                        }
                                        finally
                                        {
                                            // record how long the sync run took, whether it was successful, or not.
                                            Log.Information($"ExecuteAsync: Completed clearing the Connected System ({clearConnectedSystemObjectsTask.ConnectedSystemId}) in {newWorkerTask.Activity.ExecutionTime}.");
                                        }
                                    }

                                    break;
                                }
                                case SchemaRefreshRemovalWorkerTask schemaRefreshRemovalTask:
                                {
                                    Log.Information("ExecuteAsync: SchemaRefreshRemovalWorkerTask received for Connected System id: {ConnectedSystemId} ({TypeCount} removed Object Type(s), {AttributeCount} removed attribute(s))",
                                        schemaRefreshRemovalTask.ConnectedSystemId, schemaRefreshRemovalTask.RemovedObjectTypeIds.Count, schemaRefreshRemovalTask.RemovedAttributeIds.Count);
                                    if (schemaRefreshRemovalTask.InitiatedByType == ActivityInitiatorType.NotSet)
                                    {
                                        Log.Error($"ExecuteAsync: SchemaRefreshRemovalWorkerTask {schemaRefreshRemovalTask.Id} is missing initiator information. Cannot continue processing worker task.");
                                    }
                                    else
                                    {
                                        try
                                        {
                                            // the server owns the removal itself (obsoletion, Pending Export and value
                                            // deletion, per-object results); this boundary owns the Activity's fate.
                                            await taskJim.ConnectedSystems.ExecuteSchemaRefreshRemovalAsync(schemaRefreshRemovalTask);
                                            await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);
                                        }
                                        catch (Exception ex)
                                        {
                                            await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                            Log.Error(ex, "ExecuteAsync: Unhandled exception whilst executing schema refresh removal task.");
                                        }
                                        finally
                                        {
                                            Log.Information($"ExecuteAsync: Completed the schema refresh removal for Connected System ({schemaRefreshRemovalTask.ConnectedSystemId}) in {newWorkerTask.Activity.ExecutionTime}.");
                                        }
                                    }

                                    break;
                                }
                                case RecallExportMappingValuesWorkerTask recallExportMappingValuesTask:
                                {
                                    Log.Information("ExecuteAsync: RecallExportMappingValuesWorkerTask received for Synchronisation Rule id: {SyncRuleId}, attribute id: {AttributeId}",
                                        recallExportMappingValuesTask.SyncRuleId, recallExportMappingValuesTask.ConnectedSystemAttributeId);
                                    try
                                    {
                                        // The server clears the values and records each account; this boundary owns the Activity's fate.
                                        await taskJim.ConnectedSystems.ExecuteExportMappingRecallAsync(recallExportMappingValuesTask);
                                        // A recall that could not find some of the objects it was to visit carries a warning (#3294): complete with it.
                                        if (string.IsNullOrEmpty(newWorkerTask.Activity.WarningMessage))
                                            await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);
                                        else
                                            await taskJim.Activities.CompleteActivityWithWarningAsync(newWorkerTask.Activity);
                                    }
                                    catch (Exception ex)
                                    {
                                        // Log before failing the Activity, for the reason the deletion recall below gives.
                                        Log.Error(ex, "ExecuteAsync: Unhandled exception whilst recalling the values of a removed export mapping.");
                                        try
                                        {
                                            await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                        }
                                        catch (Exception failEx)
                                        {
                                            Log.Error(failEx, "ExecuteAsync: Additionally failed to mark the export mapping recall Activity as failed.");
                                        }
                                    }

                                    break;
                                }
                                case DeleteSyncRuleWorkerTask deleteSyncRuleTask:
                                {
                                    Log.Information("ExecuteAsync: DeleteSyncRuleWorkerTask received for Synchronisation Rule id: {SyncRuleId} (RecallContributedValues: {Recall})",
                                        deleteSyncRuleTask.SyncRuleId, deleteSyncRuleTask.RecallContributedValues);
                                    if (deleteSyncRuleTask.InitiatedByType == ActivityInitiatorType.NotSet)
                                    {
                                        Log.Error($"ExecuteAsync: DeleteSyncRuleWorkerTask {deleteSyncRuleTask.Id} is missing initiator information. Cannot continue processing worker task.");
                                    }
                                    else
                                    {
                                        try
                                        {
                                            // the server owns the recall and the final rule deletion (value
                                            // withdrawal by provenance, re-election, Pending Export staging,
                                            // per-object results, all recorded on the rule's Delete Activity);
                                            // this boundary owns the Activity's fate.
                                            await EnsureExportRuleCoverageRecordedAsync("DeleteSyncRuleWorkerTask", cancellationTokenSource.Token);
                                            await taskJim.ConnectedSystems.ExecuteSyncRuleDeletionRecallAsync(deleteSyncRuleTask);
                                            // A recall that could not find some of the objects it was to visit carries a warning (#3294): complete with it.
                                            if (string.IsNullOrEmpty(newWorkerTask.Activity.WarningMessage))
                                                await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);
                                            else
                                                await taskJim.Activities.CompleteActivityWithWarningAsync(newWorkerTask.Activity);
                                        }
                                        catch (Exception ex)
                                        {
                                            // On failure the rule survives, still disabled with its
                                            // deletion-in-progress reason, so the deletion can be retried.
                                            // Log BEFORE attempting to fail the Activity: the failure that
                                            // lands here can leave the task's DbContext unusable, in which
                                            // case FailActivityWithErrorAsync throws too and an
                                            // await-first ordering would swallow both errors, escape the
                                            // task body unobserved, and leave the task row stuck InProgress
                                            // with nothing in the logs (observed at runtime, #1537).
                                            Log.Error(ex, "ExecuteAsync: Unhandled exception whilst executing Synchronisation Rule deletion recall task.");
                                            try
                                            {
                                                await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                            }
                                            catch (Exception failEx)
                                            {
                                                Log.Error(failEx, "ExecuteAsync: Additionally failed to mark the Synchronisation Rule deletion Activity as failed.");
                                            }
                                        }
                                        finally
                                        {
                                            Log.Information($"ExecuteAsync: Completed the deletion recall for Synchronisation Rule ({deleteSyncRuleTask.SyncRuleId}) in {newWorkerTask.Activity.ExecutionTime}.");
                                        }
                                    }

                                    break;
                                }
                                case DeleteConnectedSystemWorkerTask deleteConnectedSystemTask:
                                {
                                    Log.Information("ExecuteAsync: DeleteConnectedSystemWorkerTask received for Connected System id: {ConnectedSystemId}, EvaluateMvoDeletionRules: {EvaluateMvo}, DeleteChangeHistory: {DeleteHistory}, SynchronisedDeprovisioning: {Deprovision}",
                                        deleteConnectedSystemTask.ConnectedSystemId, deleteConnectedSystemTask.EvaluateMvoDeletionRules, deleteConnectedSystemTask.DeleteChangeHistory, deleteConnectedSystemTask.SynchronisedDeprovisioning);

                                    if (deleteConnectedSystemTask.SynchronisedDeprovisioning)
                                    {
                                        try
                                        {
                                            // the server owns the deprovisioning run itself (per-object obsoletion,
                                            // residue recall, checkpointing, the final deletion, per-object results);
                                            // this boundary owns the Activity's fate.
                                            await EnsureExportRuleCoverageRecordedAsync("DeleteConnectedSystemWorkerTask", cancellationTokenSource.Token);
                                            await taskJim.ConnectedSystems.ExecuteSynchronisedDeprovisioningAsync(deleteConnectedSystemTask);
                                            await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);
                                        }
                                        catch (Exception ex)
                                        {
                                            // On failure the Connected System survives, still fenced (Status stays
                                            // Deleting so nothing synchronises a half-deprovisioned system), and the
                                            // run is retryable from its checkpoint. Deliberately NOT resetting the
                                            // status to Active here, unlike the immediate path below.
                                            // Log BEFORE attempting to fail the Activity: the failure that lands here
                                            // can leave the task's DbContext unusable, in which case
                                            // FailActivityWithErrorAsync throws too and an await-first ordering would
                                            // swallow both errors, escape the task body unobserved, and leave the task
                                            // row stuck InProgress with nothing in the logs (observed at runtime, #1537).
                                            Log.Error(ex, "ExecuteAsync: Unhandled exception whilst executing Connected System Synchronised Deprovisioning task.");
                                            try
                                            {
                                                await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                            }
                                            catch (Exception failEx)
                                            {
                                                Log.Error(failEx, "ExecuteAsync: Additionally failed to mark the Synchronised Deprovisioning Activity as failed.");
                                            }
                                        }
                                        finally
                                        {
                                            Log.Information("ExecuteAsync: Completed the Synchronised Deprovisioning for Connected System ({ConnectedSystemId}) in {ExecutionTime}",
                                                deleteConnectedSystemTask.ConnectedSystemId, newWorkerTask.Activity.ExecutionTime);
                                        }

                                        break;
                                    }

                                    try
                                    {
                                        // Execute the deletion (captures the tombstone snapshot onto the task's
                                        // Activity, then marks orphaned MVOs for deletion before deleting the CS).
                                        // changeReason is null here: any reason was recorded on the Activity when the
                                        // task was queued.
                                        await taskJim.ConnectedSystems.ExecuteDeletionAsync(
                                            deleteConnectedSystemTask.ConnectedSystemId,
                                            newWorkerTask.Activity,
                                            changeReason: null,
                                            deleteConnectedSystemTask.EvaluateMvoDeletionRules,
                                            deleteConnectedSystemTask.DeleteChangeHistory);

                                        // Task completed successfully, complete the activity
                                        await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);
                                    }
                                    catch (Exception ex)
                                    {
                                        // Reset Connected System status so deletion can be retried
                                        // (Core: only Status is read and updated on the tracked entity.)
                                        try
                                        {
                                            var connectedSystem = await taskJim.ConnectedSystems.GetConnectedSystemCoreAsync(deleteConnectedSystemTask.ConnectedSystemId, withChangeTracking: true);
                                            if (deleteConnectedSystemTask.AbandonsDeprovisioningRun)
                                            {
                                                // Finish-immediately (#809): the system was fenced by a Synchronised Deprovisioning
                                                // run before this deletion was requested, so the fence must hold on failure; a
                                                // half-deprovisioned system never returns to service. The deletion stays retryable
                                                // through the fenced-system exits.
                                                Log.Warning("ExecuteAsync: Connected System {Id} deletion failed; keeping the Deleting fence (the system was part-way through Synchronised Deprovisioning).",
                                                    deleteConnectedSystemTask.ConnectedSystemId);
                                            }
                                            else if (connectedSystem != null && connectedSystem.Status == ConnectedSystemStatus.Deleting)
                                            {
                                                // Status is runtime state, not configuration: the status-only update avoids
                                                // recording a spurious configuration-change version for the reset.
                                                await taskJim.ConnectedSystems.UpdateConnectedSystemStatusAsync(connectedSystem, ConnectedSystemStatus.Active);
                                                Log.Warning("ExecuteAsync: Reset Connected System {Id} status to Active after deletion failure", deleteConnectedSystemTask.ConnectedSystemId);
                                            }
                                        }
                                        catch (Exception resetEx)
                                        {
                                            Log.Error(resetEx, "ExecuteAsync: Failed to reset Connected System {Id} status after deletion failure", deleteConnectedSystemTask.ConnectedSystemId);
                                        }

                                        await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                        Log.Error(ex, "ExecuteAsync: Unhandled exception whilst executing delete Connected System task.");
                                    }
                                    finally
                                    {
                                        Log.Information("ExecuteAsync: Completed deleting Connected System ({ConnectedSystemId}) in {ExecutionTime}",
                                            deleteConnectedSystemTask.ConnectedSystemId, newWorkerTask.Activity.ExecutionTime);
                                    }

                                    break;
                                }
                                case ConfigurationChangePreviewWorkerTask previewWorkerTask:
                                {
                                    Log.Information("ExecuteAsync: ConfigurationChangePreviewWorkerTask received for {Surface}, initiated by: {InitiatedBy}",
                                        previewWorkerTask.Surface, LogSanitiser.Sanitise(previewWorkerTask.InitiatedByName) ?? "Unknown");

                                    try
                                    {
                                        // The preview server owns every failure path here: it records the failure
                                        // on the preview's stages and on the Activity, and never leaves a partial
                                        // result looking complete. What reaches this catch is a failure to start
                                        // at all, typically a proposal that cannot be reconstructed.
                                        await ConfigurationChangePreviewTaskProcessor.ProcessAsync(taskJim, previewWorkerTask, cancellationTokenSource.Token);

                                        Log.Information("ExecuteAsync: Configuration change preview for {Surface} finished in {ExecutionTime}",
                                            previewWorkerTask.Surface, newWorkerTask.Activity.ExecutionTime);
                                    }
                                    catch (Exception ex)
                                    {
                                        await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                        Log.Error(ex, "ExecuteAsync: Unhandled exception whilst running a configuration change preview.");
                                    }

                                    break;
                                }
                                case AuxiliaryClassDiscoveryWorkerTask auxiliaryClassDiscoveryTask:
                                {
                                    Log.Information("ExecuteAsync: AuxiliaryClassDiscoveryWorkerTask received for Connected System id: {ConnectedSystemId}, scope: {Scope}, initiated by: {InitiatedBy}",
                                        auxiliaryClassDiscoveryTask.ConnectedSystemId, auxiliaryClassDiscoveryTask.Scope, auxiliaryClassDiscoveryTask.InitiatedByName ?? "Unknown");

                                    try
                                    {
                                        // A discovery run declares no phases: it is one activity (reading objects)
                                        // repeated per Object Type, so the Connector's narration reaches the
                                        // Activity as messages rather than as phase changes.
                                        var progress = ActivityPhaseReporter.None.CreateConnectorProgress(
                                            reportMessage: async message =>
                                            {
                                                newWorkerTask.Activity.Message = message;
                                                await taskJim.Activities.UpdateActivityAsync(newWorkerTask.Activity);
                                            },
                                            reportMessageDetail: async message =>
                                            {
                                                newWorkerTask.Activity.MessageDetail = message;
                                                await taskJim.Activities.UpdateActivityAsync(newWorkerTask.Activity);
                                            });

                                        var run = await taskJim.ConnectedSystems.RunAuxiliaryClassDiscoveryAsync(
                                            auxiliaryClassDiscoveryTask, newWorkerTask.Activity, progress, stoppingToken);

                                        // A failed run records why on itself; the Activity has to say so too, or an
                                        // administrator sees a completed Activity sitting over a failed run.
                                        if (run.Status == AuxiliaryClassDiscoveryStatus.Failed)
                                        {
                                            await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity,
                                                new Exception(run.ErrorMessage ?? "Auxiliary class discovery failed."));
                                        }
                                        else
                                        {
                                            newWorkerTask.Activity.MessageDetail = ActivityMessage.Create(nameof(ActivityMessages.AuxiliaryClassDiscoveryCompleted), ActivityMessage.Plain(run.EntriesRead), ActivityMessage.Plain(run.Results.Count));
                                            await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);
                                        }

                                        Log.Information("ExecuteAsync: Auxiliary class discovery for Connected System {ConnectedSystemId} finished {Status} in {ExecutionTime}: {EntriesRead} object(s) read, {ResultCount} suggestion(s).",
                                            auxiliaryClassDiscoveryTask.ConnectedSystemId, run.Status, newWorkerTask.Activity.ExecutionTime, run.EntriesRead, run.Results.Count);
                                    }
                                    catch (Exception ex)
                                    {
                                        await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                        Log.Error(ex, "ExecuteAsync: Unhandled exception whilst discovering auxiliary class usage.");
                                    }

                                    break;
                                }
                                case TemporalScopeReconciliationWorkerTask:
                                {
                                    Log.Information("ExecuteAsync: TemporalScopeReconciliationWorkerTask received, initiated by: {InitiatedBy}",
                                        newWorkerTask.InitiatedByName ?? "Unknown");

                                    try
                                    {
                                        // Failure-safe watermark: the previous successfully completed sweep's start time,
                                        // so a failed sweep never advances the watermark and no window is skipped (issue #892).
                                        // Null (bootstrap) when triggered outside a schedule or before any prior completion.
                                        DateTime? afterUtc = null;
                                        if (newWorkerTask.ScheduleExecutionId.HasValue)
                                            afterUtc = await taskJim.Scheduler.GetTemporalScopeReconciliationWatermarkAsync(newWorkerTask.ScheduleExecutionId.Value);

                                        var reconciliationResult = await taskJim.ScopeReconciliation.ReconcileAsync(afterUtc, DateTime.UtcNow);
                                        // The cost of any full pass, and any object left undecided (#2054); null otherwise.
                                        newWorkerTask.Activity.MessageDetail = ActivityMessage.ScopeReconciliation(reconciliationResult);
                                        if (reconciliationResult.UndecidableObjects > 0)
                                            await taskJim.Activities.CompleteActivityWithWarningAsync(newWorkerTask.Activity);
                                        else
                                            await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);

                                        Log.Information("ExecuteAsync: Temporal Scope Reconciliation completed in {ExecutionTime}: {RulesEvaluated} rule(s), {InboundFlagged} inbound + {OutboundFlagged} outbound object(s) flagged for scope review.",
                                            newWorkerTask.Activity.ExecutionTime, reconciliationResult.RulesEvaluated, reconciliationResult.InboundFlagged, reconciliationResult.OutboundFlagged);
                                    }
                                    catch (Exception ex)
                                    {
                                        await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                        Log.Error(ex, "ExecuteAsync: Unhandled exception whilst executing Temporal Scope Reconciliation.");
                                    }

                                    break;
                                }
                                case HistoryRetentionCleanupWorkerTask:
                                {
                                    Log.Information("ExecuteAsync: HistoryRetentionCleanupWorkerTask received, initiated by: {InitiatedBy}",
                                        newWorkerTask.InitiatedByName ?? "Unknown");

                                    try
                                    {
                                        // Every cutoff is read here rather than carried on the task, so an
                                        // administrator's change to a retention period takes effect on the next
                                        // pass without the built-in Schedule needing to be touched.
                                        var cutoffs = await taskJim.ChangeHistory.GetRetentionCutoffsAsync(DateTime.UtcNow);
                                        var cleanupResult = await taskJim.ChangeHistory.DeleteExpiredChangeHistoryAsync(newWorkerTask.Activity, cutoffs);

                                        newWorkerTask.Activity.MessageDetail = ActivityMessage.RetentionCleanup(cleanupResult);
                                        await taskJim.Activities.CompleteActivityAsync(newWorkerTask.Activity);

                                        Log.Information("ExecuteAsync: History retention cleanup completed in {ExecutionTime}: {Summary}",
                                            newWorkerTask.Activity.ExecutionTime, newWorkerTask.Activity.Message);
                                    }
                                    catch (Exception ex)
                                    {
                                        await taskJim.Activities.FailActivityWithErrorAsync(newWorkerTask.Activity, ex);
                                        Log.Error(ex, "ExecuteAsync: Unhandled exception whilst executing History Retention Cleanup.");
                                    }

                                    break;
                                }
                            }
                        
                            // A run the memory guard stopped ends cancelled, but nobody has recorded why: unlike an
                            // administrator's cancellation, nothing has touched its Activity or its task row. It is
                            // failed with the guard's reason and then completed, as any other failed run is.
                            var stoppedForMemory = memoryNotes.StopReason != null;
                            if (stoppedForMemory && newWorkerTask.Activity.Status == ActivityStatus.InProgress)
                                await SafeFailActivityAsync(taskJim, newWorkerTask.Activity, new MemoryExhaustedException(memoryNotes.StopReason!), "Stopped by the Worker's memory guard", ActivityMessage.ContextMemoryGuard());

                            // Mark the task as complete — unless it was already cancelled by the main loop's
                            // CancelWorkerTaskAsync (which deletes the DB record and marks the activity Cancelled).
                            if (!cancellationTokenSource.IsCancellationRequested || stoppedForMemory)
                            {
                                try
                                {
                                    await taskJim.Tasking.CompleteWorkerTaskAsync(newWorkerTask);
                                }
                                catch (Exception completionEx)
                                {
                                    // The task's own context can be unusable by now (a failed SaveChanges earlier in
                                    // the task poisons it), and an escaping failure here previously wedged the whole
                                    // worker queue (#1568). Retry the completion on a fresh scope; if even that
                                    // fails, log and fall through so the in-flight entry is still released below —
                                    // the task row is then left for stale-task recovery.
                                    Log.Error(completionEx,
                                        "ExecuteAsync: Completing worker task {TaskId} failed on the task's own context; retrying on a fresh scope.",
                                        newWorkerTask.Id);
                                    try
                                    {
                                        using var completionJim = _jimFactory.Create();
                                        var freshWorkerTask = await completionJim.Tasking.GetWorkerTaskAsync(newWorkerTask.Id);
                                        if (freshWorkerTask != null)
                                            await completionJim.Tasking.CompleteWorkerTaskAsync(freshWorkerTask);
                                    }
                                    catch (Exception freshScopeEx)
                                    {
                                        Log.Error(freshScopeEx,
                                            "ExecuteAsync: Completing worker task {TaskId} failed on a fresh scope too; its row is left for stale-task recovery.",
                                            newWorkerTask.Id);
                                    }
                                }
                            }

                            // A run that finished while memory was low says so on its Activity. Recorded after
                            // completion, which would otherwise replace the verdict, and never for a stopped run, whose
                            // failure already says it.
                            if (!stoppedForMemory && memoryNotes.Warning is { } memoryWarning)
                                await RecordMemoryWarningAsync(newWorkerTask.Activity.Id, memoryWarning);

                            // remove from the current tasks list after locking it for thread safety
                            lock (_currentTasksLock)
                                CurrentTasks.RemoveAll(q => q.TaskId == newWorkerTask.Id);

                            // Trim the heap after memory-heavy tasks (#917). Server GC retains its
                            // high-water committed heap between tasks (an 11.8 GiB floor was observed
                            // after a 100k-object full synchronisation), which leaves no headroom for
                            // the next task's spike on smaller hosts. Mirrors the in-run precedent in
                            // SyncImportTaskProcessor's save phase. Thresholded so small, frequent
                            // tasks do not pay for a blocking full collection.
                            TrimHeapAfterHeavyTask(newWorkerTask.Id);

                        }, cancellationTokenSource.Token);

                        CurrentTasks.Add(new TaskTask(mainLoopNewWorkerTask.Id, task, cancellationTokenSource,
                            WorkerCurrentWork.DescribeTask(mainLoopNewWorkerTask), DateTime.UtcNow) { MemoryNotes = memoryNotes });
                    }
                }
            }
        }

        if (stoppingToken.IsCancellationRequested)
        {
            foreach (var currentTask in CurrentTasks)
            {
                Log.Debug($"ExecuteAsync: Cancelling task {currentTask.TaskId} as worker has been cancelled.");
                currentTask.CancellationTokenSource.Cancel();
            }
        }

        // The guard's loop ends on the same stopping token; awaited so a shutdown does not leave it running unobserved.
        await memoryGuard;
    }

    #region private methods

    /// <summary>
    /// The memory guard's loop: reads memory every <see cref="MemoryGuardInterval"/> and acts on what
    /// <see cref="WorkerMemoryGuard"/> decides. A warning is noted on each running task, to be recorded on its
    /// Activity when it ends. A stop cancels each running task with the reason noted, and the task fails its Activity
    /// with it. An abort, when the stop has not taken effect and the operating system is about to kill the process,
    /// fails each running task's Activity from here and ends the process, so the reason is recorded first; the
    /// container restarts the Worker, and startup recovery leaves an Activity that is no longer in progress alone.
    /// </summary>
    private async Task GuardMemoryAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(MemoryGuardInterval, stoppingToken);

                var tasks = SnapshotCurrentTasks();
                var reading = _memoryProbe.Read();
                switch (_memoryGuard.Evaluate(reading, tasks.Count > 0, DateTime.UtcNow))
                {
                    case MemoryGuardAction.Warn:
                    {
                        var warning = WorkerMemoryOutcome.Warning(reading);
                        Log.Warning("GuardMemoryAsync: {Warning}", warning.ToEnglish());
                        foreach (var task in tasks)
                            task.MemoryNotes.RecordWarning(warning);
                        break;
                    }
                    case MemoryGuardAction.Stop:
                    {
                        var reason = WorkerMemoryOutcome.Stop(reading);
                        Log.Error("GuardMemoryAsync: Stopping {Count} running task(s). {Reason}", tasks.Count, reason.ToEnglish());
                        await RecordMemoryEvidenceAsync(tasks, reading, "Stopping running work: memory nearly exhausted");
                        foreach (var task in tasks)
                        {
                            task.MemoryNotes.RecordStop(reason);
                            await task.CancellationTokenSource.CancelAsync();
                        }
                        break;
                    }
                    case MemoryGuardAction.Abort:
                        await RecordMemoryEvidenceAsync(tasks, reading, "Restarting: memory nearly exhausted and running work did not stop");
                        await AbortForMemoryAsync(tasks, WorkerMemoryOutcome.Abort(reading));
                        break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Deliberately broad (filtered form): this loop guards the process, and a reading or a log write that
                // fails once must not end the guarding. It tries again on the next interval.
                Log.Error(ex, "GuardMemoryAsync: The memory guard failed to act on a reading; it tries again in {Interval}.", MemoryGuardInterval);
            }
        }
    }

    /// <summary>
    /// Writes the heartbeat now, with the reading that made the guard act. The operating system can kill the process
    /// within the second, before the task records anything, and the regular heartbeat may be several seconds old; this
    /// is what lets startup recovery say the Worker most likely ran out of memory, with the figures, if it is.
    /// </summary>
    private async Task RecordMemoryEvidenceAsync(List<TaskTask> tasks, MemoryReading reading, string detail)
    {
        if (_heartbeat == null)
            return;

        try
        {
            using var evidenceJim = _jimFactory.Create();
            var (currentWork, currentWorkStartedAt) = WorkerCurrentWork.Describe(tasks);
            await _heartbeat.WriteNowAsync(evidenceJim, currentWork, currentWorkStartedAt, detail, reading, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Evidence, not action: the stop goes ahead whether or not it could be written.
            Log.Error(ex, "RecordMemoryEvidenceAsync: Could not write the memory reading to the heartbeat.");
        }
    }

    /// <summary>
    /// Reads the crash report .NET wrote when the Worker last crashed, logs where it crashed, and returns what the
    /// interrupted Activities should say; null when there is no new report, or the last stop was the Worker ending
    /// itself (the memory guard records why on the Activities before it does). See <see cref="WorkerCrashReports"/>.
    /// </summary>
    private static JimMessage? ReadLastCrash()
    {
        if (WorkerCrashReports.DirectoryOf(Environment.GetEnvironmentVariable("DOTNET_DbgMiniDumpName")) is not { } directory)
            return null;

        var report = WorkerCrashReports.TakeNewest(directory, (path, error) =>
            Log.Warning(error, "ReadLastCrash: Could not read or tidy the crash report {Path}; it is left for a person to look at.", path));
        if (report == null)
            return null;

        if (report.Deliberate)
        {
            Log.Information("ReadLastCrash: The Worker ended itself at {WrittenAt:o}, as its memory guard does; crash report {Path}.",
                report.WrittenAtUtc, report.Path);
            return null;
        }

        // An Error: the process died without a word, and this is the only place its logs will ever say so.
        Log.Error("ReadLastCrash: The Worker crashed at {WrittenAt:o} in {Location} and has restarted. Crash report: {Path}",
            report.WrittenAtUtc, report.Location ?? "an unknown place", report.Path);
        return ActivityMessage.WorkerCrashed(report.Location, report.Path);
    }

    /// <summary>
    /// Records why on each running task's Activity, on a context of its own, then ends the process. Ended rather than
    /// exited: an orderly exit waits for the running tasks, and a task blocked inside one call is the reason for the
    /// abort in the first place.
    /// </summary>
    private async Task AbortForMemoryAsync(List<TaskTask> tasks, JimMessage reason)
    {
        Log.Fatal("GuardMemoryAsync: {Count} running task(s) did not stop when asked; recording why and ending the Worker. {Reason}", tasks.Count, reason.ToEnglish());

        foreach (var task in tasks)
        {
            try
            {
                using var abortJim = _jimFactory.Create();
                var workerTask = await abortJim.Tasking.GetWorkerTaskAsync(task.TaskId);
                if (workerTask?.Activity is { Status: ActivityStatus.InProgress } activity)
                    await abortJim.Activities.FailActivityWithErrorAsync(activity, reason);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Deliberately broad (filtered form): whatever stops one Activity being recorded must not stop the
                // next, nor the exit; an Activity left in progress is recovered at the next start.
                Log.Error(ex, "AbortForMemoryAsync: Could not record the abort on the Activity of task {TaskId}.", task.TaskId);
            }
        }

        await Log.CloseAndFlushAsync();
        Environment.FailFast(reason.ToEnglish());
    }

    /// <summary>
    /// Adds the memory guard's warning to a finished task's Activity, read on a context of its own: the task's own may
    /// be unusable by now, and its copy of the Activity may be stale once completion has run.
    /// </summary>
    private async Task RecordMemoryWarningAsync(Guid activityId, JimMessage warning)
    {
        try
        {
            using var warningJim = _jimFactory.Create();
            var activity = await warningJim.Activities.GetActivityAsync(activityId);
            if (activity != null)
                await WorkerMemoryOutcome.AddWarningAsync(warningJim, activity, warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The warning is advice, already in the log; a run that finished is not failed for want of it.
            Log.Error(ex, "RecordMemoryWarningAsync: Could not add the memory warning to Activity {ActivityId}.", activityId);
        }
    }

    /// <summary>
    /// A copy of the in-flight task list taken under its lock, for readers that must not observe a task thread
    /// removing its own entry mid-enumeration.
    /// </summary>
    private List<TaskTask> SnapshotCurrentTasks()
    {
        lock (_currentTasksLock)
            return CurrentTasks.ToList();
    }

    /// <summary>
    /// Tracks when the last housekeeping run occurred to avoid running too frequently.
    /// </summary>
    private DateTime _lastHousekeepingRun = DateTime.MinValue;

    /// <summary>
    /// One idle tick of the main loop: housekeeping, then the release of everything the main loop's context has
    /// tracked. That context lives for the Worker's lifetime, and every Worker Task and Activity it dequeues or
    /// checks for cancellation stays tracked in it; nothing in the loop needs those copies past the iteration that
    /// loaded them (dispatch re-reads the task on its own context, heartbeats are direct updates, cancellation
    /// re-loads by id), so without this a busy Worker's memory grows with every task it has ever run. Decisions are
    /// never made from those tracked copies either: a long-lived context serves an entity back as it first stood,
    /// which is what moved housekeeping onto a context of its own. Internal for testability.
    /// </summary>
    internal async Task PerformIdleTickAsync(JimApplication mainLoopJim)
    {
        await PerformHousekeepingAsync();
        await PerformExportRuleCoverageBaselineAsync();
        mainLoopJim.SyncRepo.ClearChangeTracker();
    }

    private readonly ExportRuleCoverageBaselineCursor _exportRuleCoverageBaselineCursor = new();
    private bool _exportRuleCoverageBaselineMayHaveWork = true;
    private DateTime _lastExportRuleCoverageBaselineCheck = DateTime.MinValue;

    /// <summary>
    /// Records, a page per idle tick, the accounts each export rule from before the coverage record already covers (#2826),
    /// so the rule can tell an account it starts covering from one it always has. Runs every idle tick while there is work;
    /// once there is none, it looks again every five minutes, which is how a rule switched to the export direction is
    /// picked up. Internal for testability.
    /// </summary>
    internal async Task PerformExportRuleCoverageBaselineAsync()
    {
        if (!_exportRuleCoverageBaselineMayHaveWork && (DateTime.UtcNow - _lastExportRuleCoverageBaselineCheck).TotalMinutes < 5)
            return;

        _lastExportRuleCoverageBaselineCheck = DateTime.UtcNow;

        // A JimApplication of its own, as housekeeping has, so each page reads the configuration as it stands now.
        using var jim = _jimFactory.Create();
        try
        {
            _exportRuleCoverageBaselineMayHaveWork =
                await jim.ExportEvaluation.AdvanceExportRuleCoverageBaselineAsync(_exportRuleCoverageBaselineCursor, ExportRuleCoverageBaselinePageSize);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nothing is lost: the page is repeated at the next look, and until then the rule records coverage without a
            // full send, as it did before the record existed.
            Log.Error(ex, "PerformExportRuleCoverageBaselineAsync: Error recording export rule coverage; will retry");
            _exportRuleCoverageBaselineMayHaveWork = false;
        }
    }

    /// <summary>
    /// Finishes recording export rule coverage before a Full or Delta Synchronisation reads a Synchronisation Rule (#3170).
    /// While an enabled export rule is waiting, an account no rule manages is left alone when its Metaverse Object leaves
    /// the rule's scope, so the first run after an upgrade would otherwise miss the very leavers it exists to deprovision.
    /// Shown as its own step, only when something is waiting; a failure propagates and fails the Activity.
    /// </summary>
    /// <remarks>
    /// Runs on a JimApplication of its own, not the task's: the task's context tracks every rule it reads, a tracked rule is
    /// not refreshed from a later query, and the processor would then see <c>CoverageRecordedAt</c> still null. The
    /// baseline's own reads (tracked Connected System Object values) also stay out of the run's change tracker. Disposed
    /// here, so the processor, which loads its rules after this returns, reads the recorded state.
    /// </remarks>
    internal async Task EnsureExportRuleCoverageForSynchronisationAsync(ISyncRepository syncRepo, Activity activity,
        ActivityPhaseReporter phaseReporter, CancellationToken cancellationToken)
    {
        using var coverageJim = _jimFactory.Create();
        if (await coverageJim.SyncRepository.CountExportRulesAwaitingCoverageAsync() == 0)
            return;

        await phaseReporter.EnterAsync(RunPhaseKeys.SyncRecordCoverage);
        var recording = await coverageJim.ExportEvaluation.EnsureExportRuleCoverageRecordedAsync(cancellationToken, async accountsLookedAt =>
        {
            activity.ObjectsProcessed = accountsLookedAt;
            await syncRepo.UpdateActivityAsync(activity);
        });
        activity.ObjectsProcessed = 0;
        Log.Information("EnsureExportRuleCoverageForSynchronisationAsync: Recorded the existing coverage of {RuleCount} export rule(s) from {AccountCount} account(s) before synchronising",
            recording.RulesRecorded, recording.AccountsLookedAt);
    }

    /// <summary>
    /// Finishes recording export rule coverage before work that evaluates a scope exit or a Metaverse Object deletion
    /// outside a synchronisation run (#3170), on a JimApplication of its own so the caller's context, which tracks every
    /// rule it reads, never holds a stale <c>CoverageRecordedAt</c>. Logs what it recorded; throws on failure so the caller
    /// fails its task or skips its batch.
    /// </summary>
    internal async Task EnsureExportRuleCoverageRecordedAsync(string caller, CancellationToken cancellationToken = default)
    {
        using var coverageJim = _jimFactory.Create();
        var recording = await coverageJim.ExportEvaluation.EnsureExportRuleCoverageRecordedAsync(cancellationToken);
        if (!recording.NothingRecorded)
            Log.Information("{Caller}: Recorded the existing coverage of {RuleCount} export rule(s) from {AccountCount} account(s) before evaluating scope exits and deletions",
                caller, recording.RulesRecorded, recording.AccountsLookedAt);
    }

    /// <summary>
    /// Accounts the coverage baseline looks at per idle tick: a synchronisation page's worth, so a tick stays short and a
    /// queued task waits no longer for it than for one page.
    /// </summary>
    private const int ExportRuleCoverageBaselinePageSize = 500;

    /// <summary>
    /// Performs housekeeping tasks during worker idle time.
    /// Currently includes: orphaned MVO cleanup based on deletion rules.
    /// Internal for testability (JIM.Worker.Tests exercises the housekeeping path directly).
    /// </summary>
    internal async Task PerformHousekeepingAsync()
    {
        // Only run housekeeping every 60 seconds to avoid unnecessary database queries
        if ((DateTime.UtcNow - _lastHousekeepingRun).TotalSeconds < 60)
            return;

        _lastHousekeepingRun = DateTime.UtcNow;

        // Each tick runs on a JimApplication (and so a DbContext) of its own, never the main loop's. That instance
        // lives for the worker's lifetime on a change-tracking context, and EF Core serves a tracked entity back
        // from its identity map rather than refreshing it from a later query, so a Synchronisation Rule or
        // Metaverse Object Type loaded for one batch was being reused, as it then stood, by every batch after it:
        // an export rule switched to Disconnect after the first batch still had its directory objects deleted
        // (found by Scenario 004, Test 9). A fresh instance reads the configuration as it stands now, and releases
        // everything the batch tracked when it is done.
        using var jim = _jimFactory.Create();

        try
        {
            // While synchronisation is paused (#1619) idle-time deletion stops too: a background job must not act on
            // changes made during the pause. If the pause cannot be read the catch below logs it and nothing is deleted;
            // the next tick asks again.
            if (await jim.SynchronisationState.IsPausedAsync())
            {
                Log.Debug("PerformHousekeepingAsync: Synchronisation is paused; skipping idle-time deletion");
                return;
            }

            // Get MVOs that are eligible for deletion (grace period has passed)
            var mvosToDelete = await jim.Metaverse.GetMetaverseObjectsEligibleForDeletionAsync(maxResults: 50);

            // Only a batch with work to do is recorded as an Activity (#1020); a quiet idle tick stays silent.
            if (mvosToDelete.Count > 0)
            {
                // A Metaverse Object deleted while an export rule is still waiting to have its coverage recorded leaves
                // the account no rule manages behind for good (#3170), so the batch waits for the baseline. A failure
                // skips this batch, never deletes without it; the next tick tries both again.
                try
                {
                    await EnsureExportRuleCoverageRecordedAsync(nameof(PerformHousekeepingAsync));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Error(ex, "PerformHousekeepingAsync: Could not finish recording export rule coverage; skipping this batch of {Count} Metaverse Object deletion(s) and retrying on the next tick", mvosToDelete.Count);
                    return;
                }

                await PerformMetaverseObjectHousekeepingAsync(jim, mvosToDelete);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PerformHousekeepingAsync: Error during housekeeping");
        }

        // Password Synchronisation delivery used to be requested from here as a Worker Task, on a sixty-second tick
        // that was the only thing catching a retry. It is now the Password Delivery Service's own loop (#1635):
        // woken by the queue's row changes, by the earliest scheduled retry, and by a safety poll of its own.

        // History retention cleanup used to run here, on a six-hourly timer. It now runs as a step on the built-in
        // History Retention Cleanup Schedule (#1118), which gives it an execution history, a next run time, and the
        // same cancel and observability affordances every other scheduled step has. Nothing replaces it in
        // housekeeping: two mechanisms trimming the same tables is exactly the state this change removed.
    }

    /// <summary>
    /// Deletes a batch of grace-period-expired Metaverse Objects and stages the resulting reference-recall
    /// Pending Exports, recording the batch as a Metaverse Object Housekeeping Activity (#1020) with one
    /// Run Profile Execution Item per deleted Metaverse Object, per failed deletion, and per staged recall
    /// Pending Export, so the work is auditable in the UI. Housekeeping runs in the worker idle loop with no
    /// WorkerTask, so this method owns the Activity lifecycle itself.
    /// </summary>
    private async Task PerformMetaverseObjectHousekeepingAsync(JimApplication jim, List<MetaverseObject> mvosToDelete)
    {
        Log.Information("PerformMetaverseObjectHousekeepingAsync: Found {Count} MVOs eligible for deletion", mvosToDelete.Count);

        var activity = new Activity
        {
            TargetName = Constants.ActivityTargetNames.ScheduledMetaverseObjectDeletion,
            TargetType = ActivityTargetType.MetaverseObjectHousekeeping,
            TargetOperationType = ActivityTargetOperationType.Execute,
            ObjectsToProcess = mvosToDelete.Count
        };
        await jim.Activities.CreateActivityWithTriadAsync(activity, ActivityInitiatorType.System, null, null);

        try
        {
            var outcomeTrackingLevel = await jim.ServiceSettings.GetSyncOutcomeTrackingLevelAsync();
            var csoChangeTrackingEnabled = await jim.ServiceSettings.GetCsoChangeTrackingEnabledAsync();
            var executionItems = new List<ActivityRunProfileExecutionItem>();
            // Queueing provenance (#1223): the item reporting each staged Pending Export is the item that
            // queued it, and the export must record that or the export run that carries it out has nothing to
            // walk back along. The rows are persisted by the staging calls below before their reporting items
            // exist, so the stamps are applied as a set-once fix-up at the end of the batch.
            var queueingStamps = new List<(Guid PendingExportId, Guid QueuedByRunProfileExecutionItemId)>();

            // Reference recall (#908): capture referencing objects and resolved reference values
            // BEFORE deletion nulls the reference FKs and disconnects the candidates' CSOs.
            var recallContext = await jim.ExportEvaluation.CaptureReferenceRecallContextAsync(
                mvosToDelete.Select(m => m.Id).ToList());
            var deletedMvoIds = new List<Guid>();

            // What each deletion will be recorded as having caused (#1223). Housekeeping is the grace-period
            // path, and it runs in its own Activity long after the run that scheduled the deletion, so nothing
            // else connects the removals below to the objects whose deletion caused them. Populated as each
            // object is deleted, so the cause carries the very execution item and outcome recording it.
            var deletionCauses = new Dictionary<Guid, CausalCause>();

            // One export evaluation cache for the batch, so per-MVO deletion evaluation (issue #655)
            // and reference recall staging do not re-load Synchronisation Rules for every object.
            var exportEvaluationCache = await jim.ExportEvaluation.BuildExportEvaluationCacheAsync();

            // Connected System id to name, so each staged export names the system it targets (the convention for
            // every PendingExportCreated outcome; the object concerned is named by the execution item beside it).
            var csNameLookup = exportEvaluationCache.ExportRulesByMvoTypeId.Values
                .SelectMany(rules => rules)
                .Where(sr => sr.ConnectedSystem != null)
                .GroupBy(sr => sr.ConnectedSystemId)
                .ToDictionary(g => g.Key, g => g.First().ConnectedSystem!.Name);

            // Target object type names, so the causality panel can name a staged export's target "type: name"
            // instead of the bare name or id, matching the sync engine's own naming.
            var typeNames = ExportTargetTypeNames.From(exportEvaluationCache);

            // The accounts each export rule left alone because it never covered them (#3170), by rule, for one line per rule
            var neverCoveredAccountsByRule = new Dictionary<int, (string Name, HashSet<Guid> AccountIds)>();

            foreach (var mvo in mvosToDelete)
            {
                try
                {
                    Log.Information("PerformMetaverseObjectHousekeepingAsync: Deleting MVO {MvoId} - disconnected at {DisconnectedDate}, rule: {DeletionRule}",
                        mvo.Id, mvo.LastConnectorDisconnectedDate, mvo.Type?.DeletionRule);

                    // Evaluate export rules for the MVO deletion: delete Pending Exports are created for
                    // CSOs whose export Synchronisation Rule's OutboundDeprovisionAction is Delete (issue #655).
                    // WhenAuthoritativeSourceDisconnected MVOs may still have target CSOs that need delete exports.
                    // The per-MVO working set also records any provisioning cancelled outright (a
                    // target CSO still Pending Provisioning with no export ever sent), reported
                    // below alongside the delete exports.
                    var mvoWorkingSet = new ExportEvaluationWorkingSet();
                    var deletePendingExports = await jim.ExportEvaluation.EvaluateMvoDeletionAsync(mvo, exportEvaluationCache, mvoWorkingSet);
                    foreach (var neverCovered in mvoWorkingSet.NeverCoveredAccounts)
                    {
                        if (!neverCoveredAccountsByRule.TryGetValue(neverCovered.SyncRuleId, out var tally))
                            neverCoveredAccountsByRule[neverCovered.SyncRuleId] = tally = (neverCovered.SyncRuleName, []);
                        tally.AccountIds.Add(neverCovered.ConnectedSystemObjectId);
                    }

                    // The item recording this deletion is created after it, but its id is fixed now so the Deleted
                    // change record can name it (#2460).
                    var deletionItemId = TimeOrderedIds.New();
                    mvo.DeletingRunProfileExecutionItemId = deletionItemId;

                    // Delete the MVO using the initiator info captured when it was marked for deletion
                    // This preserves the audit trail - the original initiator is recorded, not housekeeping
                    await jim.Metaverse.DeleteMetaverseObjectAsync(
                        mvo,
                        mvo.DeletionInitiatedByType,
                        mvo.DeletionInitiatedById,
                        mvo.DeletionInitiatedByName,
                        activityId: activity.Id);
                    deletedMvoIds.Add(mvo.Id);

                    var deletionItem = new ActivityRunProfileExecutionItem
                    {
                        Id = deletionItemId,
                        ObjectChangeType = ObjectChangeType.Deleted,
                        DisplayNameSnapshot = mvo.Name,
                        ObjectTypeSnapshot = mvo.Type?.Name,
                        // Decision-time policy snapshot carry-through (#119): the snapshot captured when
                        // the deletion was scheduled rides on the MVO; copying it onto the final deletion
                        // record keeps the record reflecting the policy that scheduled the deletion (and
                        // its triggering system), not the configuration at execution time.
                        DeletionPolicySnapshotJson = mvo.DeletionPolicySnapshotJson
                    };
                    var reportableDeleteExports = deletePendingExports.Where(pe => pe.ConnectedSystemObjectId.HasValue).ToList();
                    // The decision-time snapshot is the only surviving record of WHY this object is being
                    // deleted: the deciding run ended in a previous Activity, and only the snapshot rode across
                    // on the object. Cohorts group on the code it carries, never on the reason sentence.
                    var policySnapshot = MvoDeletionPolicySnapshot.FromJson(mvo.DeletionPolicySnapshotJson);
                    ActivityRunProfileExecutionItemSyncOutcome? mvoDeletedOutcome = null;
                    if (outcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
                    {
                        mvoDeletedOutcome = SyncOutcomeBuilder.AddRootOutcome(deletionItem,
                            ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted,
                            targetEntityId: mvo.Id,
                            targetEntityDescription: mvo.NameOrId);
                        deletionCauses[mvo.Id] = BuildDeletionCause(mvo, policySnapshot, deletionItem, mvoDeletedOutcome);

                        // Deletion cascade (#1044): record each delete Pending Exports this deletion staged as a
                        // consequence of it, so the item reads as action and consequences: MVO Deleted, then one
                        // Pending Export per downstream account being deprovisioned. Deprovisioning a real account
                        // is the most consequential thing housekeeping stages, so it must be visible and countable
                        // on the Activity, not just in the service log.
                        foreach (var deletePendingExport in reportableDeleteExports)
                        {
                            // Named so the outcome says why the account is being removed rather than left in place (#1811).
                            mvoWorkingSet.TryGetDeprovisioningRule(deletePendingExport.ConnectedSystemObjectId!.Value, out var deprovisioningRule);
                            AddPendingExportOutcome(deletionItem, mvoDeletedOutcome, deletePendingExport,
                                csNameLookup.GetValueOrDefault(deletePendingExport.ConnectedSystemId),
                                activity, csoChangeTrackingEnabled,
                                typeNames.ForPendingExport(deletePendingExport, syncRuleId: deprovisioningRule?.Id, metaverseObjectTypeId: mvo.Type?.Id),
                                deprovisioningRule?.Id, deprovisioningRule?.Name);
                            deletePendingExport.RecordStager(deletionItem.Id);
                            queueingStamps.Add((deletePendingExport.Id, deletionItem.Id));
                        }

                        // Provisioning cancellations: a target CSO cancelled outright rather
                        // than deprovisioned, because nothing was ever exported for it. Reported the same way
                        // as a genuinely staged delete export, nested beneath the deletion that caused it.
                        foreach (var cancellation in mvoWorkingSet.CancelledProvisionings)
                        {
                            SyncOutcomeBuilder.AddChildOutcome(deletionItem, mvoDeletedOutcome,
                                ActivityRunProfileExecutionItemSyncOutcomeType.ProvisioningCancelled,
                                targetEntityDescription: csNameLookup.GetValueOrDefault(cancellation.ConnectedSystemId),
                                detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(
                                    cancellation.ConnectedSystemId,
                                    typeNames.Resolve(cancellation.ConnectedSystemId, objectTypeId: cancellation.ConnectedSystemObjectTypeId)));
                        }

                        // Accounts left in place: a Disconnect Deprovisioning Action broke the join and queued
                        // nothing, so this is the only record that the deletion did anything to them (#1811).
                        foreach (var disconnection in mvoWorkingSet.Disconnections)
                        {
                            SyncOutcomeBuilder.AddChildOutcome(deletionItem, mvoDeletedOutcome,
                                ActivityRunProfileExecutionItemSyncOutcomeType.TargetDisconnected,
                                targetEntityId: disconnection.ConnectedSystemObjectId,
                                targetEntityDescription: csNameLookup.GetValueOrDefault(disconnection.ConnectedSystemId),
                                detailMessage: SyncOutcomeBuilder.FormatCsoLinkDetailMessage(
                                    disconnection.ConnectedSystemId,
                                    typeNames.Resolve(disconnection.ConnectedSystemId, syncRuleId: disconnection.SyncRuleId)),
                                syncRuleId: disconnection.SyncRuleId,
                                syncRuleName: disconnection.SyncRuleName);
                        }
                    }
                    else
                    {
                        // Outcome tracking is off, so there is no deletion outcome to hang the exports off. They
                        // are still staged work an administrator must see: record one execution item each.
                        // With no outcome tree to express it, the deprovisioning's cause is recorded as an edge
                        // instead; this is the standalone case that edge type exists for (#1223).
                        var deprovisionCause = BuildDeletionCause(mvo, policySnapshot, rpei: null, outcome: null);
                        deletionCauses[mvo.Id] = deprovisionCause;
                        foreach (var pendingExport in reportableDeleteExports)
                        {
                            mvoWorkingSet.TryGetDeprovisioningRule(pendingExport.ConnectedSystemObjectId!.Value, out var deprovisioningRule);
                            var deprovisionItem = BuildPendingExportExecutionItem(pendingExport, mvo.NameOrId, mvo.Type?.Name,
                                csNameLookup.GetValueOrDefault(pendingExport.ConnectedSystemId),
                                activity, outcomeTrackingLevel, csoChangeTrackingEnabled,
                                typeNames.ForPendingExport(pendingExport, syncRuleId: deprovisioningRule?.Id, metaverseObjectTypeId: mvo.Type?.Id));
                            deprovisionItem.CausalEdges.Add(deprovisionCause.ToEdge(
                                CausalEdgeType.MetaverseObjectDeletionCausedDeprovision,
                                deprovisionItem.SyncOutcomes.FirstOrDefault()));
                            pendingExport.RecordStager(deprovisionItem.Id);
                            queueingStamps.Add((pendingExport.Id, deprovisionItem.Id));
                            executionItems.Add(deprovisionItem);
                        }
                    }

                    // The run that scheduled this deletion sits in another Activity, days or weeks ago; the object
                    // carried its item across, and this edge is the only thing connecting the two (#1811). Objects
                    // scheduled before the item was recorded carry none, and their deletion simply has no such cause.
                    if (mvo.DeletionScheduledByRunProfileExecutionItemId.HasValue)
                    {
                        var schedulingCause = BuildDeletionCause(mvo, policySnapshot, rpei: null, outcome: null,
                            rpeiId: mvo.DeletionScheduledByRunProfileExecutionItemId);
                        deletionItem.CausalEdges.Add(schedulingCause.ToEdge(
                            CausalEdgeType.MetaverseObjectDeletionScheduleCausedDeletion, mvoDeletedOutcome));
                    }

                    executionItems.Add(deletionItem);

                    Log.Information("PerformMetaverseObjectHousekeepingAsync: Successfully deleted MVO {MvoId}", mvo.Id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Per-object error isolation: one bad object must not sink the batch. The failure is
                    // recorded as an error execution item so it is visible on the Activity, not just in logs.
                    Log.Error(ex, "PerformMetaverseObjectHousekeepingAsync: Failed to delete MVO {MvoId}", mvo.Id);
                    executionItems.Add(new ActivityRunProfileExecutionItem
                    {
                        Id = TimeOrderedIds.New(),
                        ErrorType = ActivityRunProfileExecutionItemErrorType.UnhandledError,
                        ErrorMessage = ex.Message,
                        ErrorMessageDetailJson = ex.DetailOf() is { } detail && detail.ToEnglish() == ex.Message ? MessageJson.Serialise(detail) : null,
                        ErrorStackTrace = ex.StackTrace,
                        DisplayNameSnapshot = mvo.Name,
                        ObjectTypeSnapshot = mvo.Type?.Name
                    });
                }
            }

            foreach (var (ruleId, (ruleName, accountIds)) in neverCoveredAccountsByRule.OrderBy(entry => entry.Key))
                Log.Information("PerformMetaverseObjectHousekeepingAsync: Export Synchronisation Rule {SyncRuleName} ({SyncRuleId}) left {Count} account(s) alone, " +
                    "because it has never covered them and no export Synchronisation Rule manages them",
                    LogSanitiser.Sanitise(ruleName), ruleId, accountIds.Count);

            // Reference recall (#908): stage membership-removal Pending Exports for objects that
            // referenced the deleted MVOs, so targets without referential integrity converge too.
            if (deletedMvoIds.Count > 0)
            {
                var recallResult = await jim.ExportEvaluation.StageReferenceRecallExportsAsync(recallContext, deletedMvoIds, exportEvaluationCache);
                Log.Information(
                    "PerformMetaverseObjectHousekeepingAsync: Reference recall for {DeletedCount} deleted MVO(s): " +
                    "{ReferencingCount} referencing MVO(s) evaluated, {PeCount} Pending Export(s) staged with " +
                    "{ChangeCount} removal change(s), {DroppedCount} unresolvable change(s) dropped",
                    deletedMvoIds.Count, recallResult.ReferencingObjectsEvaluated, recallResult.PendingExportsStaged,
                    recallResult.RemovalChangesStaged, recallResult.UnresolvableChangesDropped);

                // A referencing object whose export scope could not be decided received no recall: its error.
                executionItems.AddRange(recallResult.ScopingFailureExecutionItems());

                // Fold the staged recall exports into Activity reporting: one execution item per staged
                // Pending Export with a PendingExportCreated outcome, mirroring the sync-run recall reporting.
                // Which deleted objects each referencing object lost, from the recall context captured before
                // deletion nulled the reference foreign keys. This is the only record of the linkage, and the
                // recall item belongs to the referencing group rather than to anything deleted, so without the
                // edges below the group's removal reads as having no cause whatsoever (#1223).
                var deletedMvoIdSet = deletedMvoIds.ToHashSet();
                var causesByReferencingMvoId = recallContext.Candidates
                    .Where(c => deletedMvoIdSet.Contains(c.ReferencedMetaverseObjectId))
                    .GroupBy(c => c.ReferencingMetaverseObjectId)
                    .ToDictionary(
                        g => g.Key,
                        g => g.Select(c => c.ReferencedMetaverseObjectId).Distinct()
                            .Select(id => deletionCauses.GetValueOrDefault(id))
                            .Where(cause => cause != null)
                            .Select(cause => cause!)
                            .ToList());

                foreach (var pendingExport in recallResult.StagedPendingExports)
                {
                    var recallItem = BuildPendingExportExecutionItem(
                        pendingExport,
                        ResolveReferencingObjectDisplayName(pendingExport, recallResult),
                        objectTypeSnapshot: null,
                        csNameLookup.GetValueOrDefault(pendingExport.ConnectedSystemId),
                        activity, outcomeTrackingLevel, csoChangeTrackingEnabled,
                        typeNames.ForPendingExport(pendingExport));

                    if (pendingExport.SourceMetaverseObjectId.HasValue
                        && causesByReferencingMvoId.TryGetValue(pendingExport.SourceMetaverseObjectId.Value, out var causes))
                    {
                        var effectOutcome = recallItem.SyncOutcomes.FirstOrDefault();
                        foreach (var cause in causes)
                            recallItem.CausalEdges.Add(cause.ToEdge(CausalEdgeType.MetaverseObjectDeletionCausedReferenceRemoval, effectOutcome));
                    }

                    pendingExport.RecordStager(recallItem.Id);
                    queueingStamps.Add((pendingExport.Id, recallItem.Id));
                    executionItems.Add(recallItem);
                }
            }

            await jim.SyncRepo.SetPendingExportQueueingItemsAsync(queueingStamps);

            if (outcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            {
                foreach (var item in executionItems)
                    SyncOutcomeBuilder.BuildOutcomeSummary(item);
            }

            activity.ObjectsProcessed = mvosToDelete.Count;
            await jim.Activities.AddRunProfileExecutionItemsAsync(activity, executionItems);

            // Recomputes summary stats from the execution items and completes with the status their errors warrant.
            await CompleteActivityBasedOnExecutionResultsAsync(jim, activity);
        }
        catch (Exception ex)
        {
            // Activity execution boundary: an unexpected failure must be recorded on the Activity, never left
            // InProgress. The caller's catch keeps the worker's idle loop alive if this recording fails too.
            Log.Error(ex, "PerformMetaverseObjectHousekeepingAsync: Error during Metaverse Object housekeeping batch");
            await jim.Activities.FailActivityWithErrorAsync(activity, ex);
        }
    }

    /// <summary>
    /// Describes a housekeeping deletion as the cause of whatever it goes on to trigger (#1223), so a removal
    /// recorded against a different object can still name the object whose deletion caused it. Also describes the
    /// scheduling of the deletion as the cause of the deletion itself (#1811), which carries the same object, reason
    /// and triggering system and differs only in the item it points at.
    /// </summary>
    /// <param name="mvo">The Metaverse Object being deleted. Read for its name and the triggering system
    /// recorded on it when the deletion was scheduled.</param>
    /// <param name="policySnapshot">The decision-time policy snapshot carried across from the run that
    /// scheduled the deletion, and the only surviving source of the reason code. Null on objects scheduled
    /// before snapshots were captured, or whose snapshot no longer parses, in which case the cause is recorded
    /// without a reason: an unattributed cause is still far better than none.</param>
    /// <param name="rpei">The execution item recording the deletion, where one carries a deletion outcome.</param>
    /// <param name="outcome">The <c>MvoDeleted</c> outcome node, where outcome tracking recorded one.</param>
    /// <param name="rpeiId">The id of an item persisted in an earlier run, for a cause known only by id: the item
    /// that scheduled the deletion, when the cause is the scheduling rather than the deletion itself (#1811).</param>
    private static CausalCause BuildDeletionCause(
        MetaverseObject mvo,
        MvoDeletionPolicySnapshot? policySnapshot,
        ActivityRunProfileExecutionItem? rpei,
        ActivityRunProfileExecutionItemSyncOutcome? outcome,
        Guid? rpeiId = null)
    {
        return new CausalCause
        {
            RunProfileExecutionItem = rpei,
            RunProfileExecutionItemId = rpeiId,
            SyncOutcome = outcome,
            MetaverseObjectId = mvo.Id,
            // Name, not NameOrId: the id is carried above, and the fallback would render the chain as
            // "<guid> was deleted" for an unnamed object.
            DisplayName = mvo.Name,
            // Both nouns, curated on the type rather than derived: the chain says "1 User" or "10 Users"
            // depending on a cohort size computed at read time, which this edge cannot know.
            ObjectTypeName = mvo.Type?.Name,
            ObjectTypePluralName = mvo.Type?.PluralName,
            ReasonCode = policySnapshot?.ReasonCode ?? CausalReasonCode.NotSet,
            // Prefer the snapshot's triggering system: it is the decision-time fact, whereas the object's own
            // marker fields are cleared by a cancelled deletion and re-set by a later one.
            ConnectedSystemId = policySnapshot?.TriggeringSystemId ?? mvo.DeletionTriggeredBySystemId,
            ConnectedSystemName = policySnapshot?.TriggeringSystemName ?? mvo.DeletionTriggeredBySystemName
        };
    }

    /// <summary>
    /// Resolves the display name of the Metaverse Object a reference-recall Pending Export was staged for,
    /// so the execution item can name the group whose membership is being corrected.
    /// </summary>
    private static string? ResolveReferencingObjectDisplayName(PendingExport pendingExport, ReferenceRecallResult recallResult)
    {
        if (!pendingExport.SourceMetaverseObjectId.HasValue)
            return null;

        var referencingMvoId = pendingExport.SourceMetaverseObjectId.Value;
        return recallResult.ReferencingObjectDisplayNames.GetValueOrDefault(referencingMvoId);
    }

    /// <summary>
    /// Builds the Run Profile Execution Item that reports a Pending Export staged by a Metaverse Object
    /// Housekeeping batch: either a reference-recall membership removal (#1020) or a deletion-cascade
    /// account delete (#1044). Both carry the Pending Export id, the target Connected System Object, and a
    /// PendingExportCreated outcome whose detail message names the target Connected System, so the staged
    /// work is countable and filterable on the Activity.
    /// </summary>
    /// <param name="pendingExport">The staged Pending Export to report.</param>
    /// <param name="displayNameSnapshot">The display name to label the item with: the referencing object for a
    /// recall export, the deleted identity for a deletion cascade. Snapshotted because neither may survive.</param>
    /// <param name="objectTypeSnapshot">The object type to label the item with, when known.</param>
    /// <param name="targetConnectedSystemName">The Connected System the export targets, named on the outcome.</param>
    /// <param name="activity">The housekeeping Activity, for initiator attribution on the change snapshot.</param>
    /// <param name="outcomeTrackingLevel">The configured sync outcome tracking level.</param>
    /// <param name="csoChangeTrackingEnabled">Whether Connected System Object change tracking is enabled.</param>
    /// <param name="csoTypeName">The target Connected System Object's own type, where known, so the outcome's
    /// "csId|csoTypeName" link channel can name it.</param>
    private static ActivityRunProfileExecutionItem BuildPendingExportExecutionItem(
        PendingExport pendingExport,
        string? displayNameSnapshot,
        string? objectTypeSnapshot,
        string? targetConnectedSystemName,
        Activity activity,
        ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel outcomeTrackingLevel,
        bool csoChangeTrackingEnabled,
        string? csoTypeName = null)
    {
        var executionItem = new ActivityRunProfileExecutionItem
        {
            Id = TimeOrderedIds.New(),
            ObjectChangeType = ObjectChangeType.PendingExport,
            ConnectedSystemObjectId = pendingExport.ConnectedSystemObjectId,
            PendingExportId = pendingExport.Id,
            DisplayNameSnapshot = displayNameSnapshot,
            ObjectTypeSnapshot = objectTypeSnapshot
        };

        if (outcomeTrackingLevel != ActivityRunProfileExecutionItemSyncOutcomeTrackingLevel.None)
            AddPendingExportOutcome(executionItem, parent: null, pendingExport, targetConnectedSystemName, activity, csoChangeTrackingEnabled, csoTypeName);

        return executionItem;
    }

    /// <summary>
    /// Records a PendingExportCreated outcome for a staged Pending Export, either as the root outcome of its own
    /// execution item or, when <paramref name="parent"/> is supplied, as a consequence nested beneath it (a
    /// deprovisioning delete under the MvoDeleted outcome that caused it, #1044). Also snapshots the Pending
    /// Export's attribute changes so the Causality Tree can render attribute detail even after the Pending Export
    /// is deleted during export confirmation.
    /// </summary>
    private static void AddPendingExportOutcome(
        ActivityRunProfileExecutionItem executionItem,
        ActivityRunProfileExecutionItemSyncOutcome? parent,
        PendingExport pendingExport,
        string? displayNameSnapshot,
        Activity activity,
        bool csoChangeTrackingEnabled,
        string? csoTypeName = null,
        int? syncRuleId = null,
        string? syncRuleName = null)
    {
        var detailMessage = SyncOutcomeBuilder.FormatCsoLinkDetailMessage(pendingExport.ConnectedSystemId, csoTypeName);
        var outcome = parent == null
            ? SyncOutcomeBuilder.AddRootOutcome(executionItem,
                SyncOutcomeTypes.ForPendingExport(pendingExport),
                targetEntityId: pendingExport.Id,
                targetEntityDescription: displayNameSnapshot,
                detailCount: pendingExport.AttributeValueChanges.Count,
                detailMessage: detailMessage,
                syncRuleId: syncRuleId,
                syncRuleName: syncRuleName,
                stagedChangeType: pendingExport.ChangeType)
            : SyncOutcomeBuilder.AddChildOutcome(executionItem, parent,
                SyncOutcomeTypes.ForPendingExport(pendingExport),
                targetEntityId: pendingExport.Id,
                targetEntityDescription: displayNameSnapshot,
                detailCount: pendingExport.AttributeValueChanges.Count,
                detailMessage: detailMessage,
                syncRuleId: syncRuleId,
                syncRuleName: syncRuleName,
                stagedChangeType: pendingExport.ChangeType);

        if (csoChangeTrackingEnabled && pendingExport.AttributeValueChanges.Count > 0)
        {
            var change = ExportChangeHistoryBuilder.BuildFromPendingExport(
                pendingExport, activity.InitiatedByType, activity.InitiatedById, activity.InitiatedByName);
            change.ConnectedSystemObjectId ??= pendingExport.ConnectedSystemObjectId;
            outcome.ConnectedSystemObjectChange = change;
        }
    }

    /// <summary>
    /// The in-flight entries whose Task has terminated (faulted, cancelled or completed) while still listed:
    /// an exception that escapes a dispatch case skips the case's own list removal, and a terminated entry
    /// left in place pins the main loop's in-flight branch forever, so it never polls for new work again
    /// (#1568). The main loop sweeps these each cycle, logging any fault, so a single bad task can never
    /// silently wedge the worker.
    /// </summary>
    internal static List<TaskTask> GetDefunctTaskEntries(IEnumerable<TaskTask> currentTasks) =>
        currentTasks.Where(entry => entry.Task.IsCompleted).ToList();

    /// <summary>
    /// Refuses a run of a Run Profile that is disabled (#2740), failing the run's Activity with the reason, the same one
    /// the queue gives. Returns true when the run was refused; false when the Run Profile is enabled and the run goes
    /// ahead.
    /// </summary>
    internal static async Task<bool> RefuseIfRunProfileDisabledAsync(JimApplication taskJim, Activity activity, ConnectedSystemRunProfile runProfile)
    {
        if (runProfile.Enabled)
            return false;

        Log.Warning("RefuseIfRunProfileDisabledAsync: Run Profile {RunProfileId} is disabled ({DisabledReason}); its run is refused.",
            runProfile.Id, runProfile.DisabledReason);
        await taskJim.Activities.FailActivityWithErrorAsync(activity, ActivityMessage.RunRefusal(runProfile));
        return true;
    }

    /// <summary>
    /// Refuses a Full or Delta Synchronisation of a Connected System marked import incomplete (#2521): an import stopped
    /// part-way through writing what it read, and a synchronisation reading the half-saved Connector Space would remove
    /// every Metaverse reference whose target the import had not yet saved, and export the removals. Fails the run's
    /// Activity with the reason and the remedy, as <see cref="RefuseIfRunProfileDisabledAsync"/> does, so a Schedule
    /// moves on under its failure rules with the step recorded as failed. Imports (the remedy) and exports run.
    /// </summary>
    /// <returns>True when the run was refused; false when it goes ahead.</returns>
    internal static async Task<bool> RefuseIfImportIncompleteAsync(JimApplication taskJim, Activity activity, ConnectedSystem connectedSystem, ConnectedSystemRunProfile runProfile)
    {
        if (connectedSystem.ImportIncompleteSince is not { } since || !ImportCompleteness.RefusesWhileImportIncomplete(runProfile.RunType))
            return false;

        Log.Warning("RefuseIfImportIncompleteAsync: Connected System {ConnectedSystemId} is marked import incomplete (since {Since:o}); Run Profile {RunProfileId} ({RunType}) is refused until a Full Import completes.",
            connectedSystem.Id, since, runProfile.Id, runProfile.RunType);
        await taskJim.Activities.FailActivityWithErrorAsync(activity, ActivityMessage.ImportIncompleteRefusal(connectedSystem, runProfile));
        return true;
    }

    /// <summary>
    /// Loads the Connected System a synchronisation task runs against, having first read the ids of the configuration
    /// changes awaiting synchronisation for it (#2615). The order is the point. A change's row is written only after the
    /// change is saved, so every row read here was committed before anything the run uses is loaded: the Connected System
    /// with its Object Types and their Simple Mode Object Matching Rules, here, and the Synchronisation Rules, later. The
    /// processor claims only these ids, so a change committed after this read waits for the next run however close to the
    /// claim it lands. Done for every synchronisation task, import runs included, which simply ignore the ids: it is one
    /// indexed read.
    /// </summary>
    /// <returns>The Connected System (null where it no longer exists) and the ids the run may claim.</returns>
    internal static async Task<(ConnectedSystem? ConnectedSystem, IReadOnlyList<long> EligibleConfigurationChangeIds)> LoadConnectedSystemForSynchronisationAsync(
        JimApplication taskJim, ISyncRepository syncRepo, int connectedSystemId)
    {
        var eligibleIds = await syncRepo.GetConfigurationChangeSynchronisationIdsAwaitingAsync(connectedSystemId);

        // Load with change tracking so EF Core identity-fixes overlapping entities across the multiple queries used
        // during sync (object types, Synchronisation Rules, etc.)
        var connectedSystem = await taskJim.ConnectedSystems.GetConnectedSystemAsync(connectedSystemId, withChangeTracking: true);
        return (connectedSystem, eligibleIds);
    }

    /// <summary>
    /// Summarises one retention pass for its Activity's message (requirement 30): what it removed, per class of
    /// record, in a form an administrator reading the Activities list can act on. A pass that removed nothing
    /// says so rather than rendering a row of zeroes, because "there was nothing to remove" and "the pass never
    /// ran" are the two answers that must not look alike.
    /// </summary>
    internal static string DescribeRetentionCleanup(ChangeHistoryServer.ChangeHistoryCleanupResult result) =>
        ActivityMessage.RetentionCleanup(result).ToEnglish();

    /// <summary>
    /// Completes an activity based on the execution results of its Run Profile execution items.
    /// Determines whether to mark as complete, complete with warning, or failed based on error counts.
    /// Also calculates and persists summary stats for display in the activity list view.
    /// This method is wrapped in robust error handling to ensure activities are always finalised.
    ///
    /// Summary stats may already be computed by the processor (e.g., sync processors pre-compute
    /// from their accumulated RPEI list). If RunProfileExecutionItems is populated, stats are
    /// recomputed from the collection. If empty but TotalErrors is already set, the pre-computed
    /// stats are used directly.
    /// </summary>
    /// <returns>
    /// The Activity's final status, and how many Run Profile Execution Items recorded an object-level
    /// error: the pair the #1605 Full Import gate needs (<see cref="FullImportSuccessEvaluator"/>) to decide
    /// whether a Full Import run counts as successful, without that caller re-deriving the same counts.
    /// </returns>
    private async Task<(ActivityStatus Status, int ObjectLevelErrorCount)> CompleteActivityBasedOnExecutionResultsAsync(JimApplication jim, Activity activity)
    {
        var objectLevelErrorCount = 0;
        try
        {
            // Summary stats are accumulated incrementally during FlushHistoryAsync calls.
            // In test environments (EF fallback), RPEIs may remain in the Activity's collection —
            // recompute stats from them to ensure consistency (assignment overwrites incremental values).
            if (activity.RunProfileExecutionItems.Count > 0)
            {
                CalculateActivitySummaryStats(activity);
            }

            // Query the database for precise RPEI error counts.
            // This avoids loading RPEIs into memory (which causes OOM at scale) and provides
            // precise has-errors/all-errors detection for all processor types uniformly.
            var counts = await jim.Activities.GetActivityRpeiErrorCountsAsync(activity.Id);
            objectLevelErrorCount = counts.TotalWithErrors;

            // Connector-level warnings (e.g., DeltaImportFallbackToFullImport) are stored on the Activity, not as
            // RPEIs, and still complete it with a warning.
            switch (ActivityOutcomeEvaluator.Evaluate(counts, hasWarningMessage: !string.IsNullOrEmpty(activity.WarningMessage),
                        activity.ConnectedSystemRunType, activity.ObjectsProcessed))
            {
                case ActivityStatus.FailedWithError:
                    await jim.Activities.FailActivityWithErrorAsync(activity, ActivityMessage.Create(nameof(ActivityMessages.AllItemsFailed)));
                    Log.Information("CompleteActivityBasedOnExecutionResultsAsync: Activity {ActivityId} failed - all items had errors", activity.Id);
                    break;
                case ActivityStatus.CompleteWithError:
                    // UnhandledError RPEIs indicate code/logic bugs, not data issues.
                    // These must escalate to CompleteWithError to ensure visibility and investigation.
                    await jim.Activities.CompleteActivityWithErrorAsync(activity, ActivityMessage.Create(nameof(ActivityMessages.UnhandledErrors), ActivityMessage.Plain(counts.TotalUnhandledErrors)));
                    Log.Warning("CompleteActivityBasedOnExecutionResultsAsync: Activity {ActivityId} completed with error - {UnhandledErrorCount} unhandled error(s) detected", activity.Id, counts.TotalUnhandledErrors);
                    break;
                case ActivityStatus.CompleteWithWarning:
                    await jim.Activities.CompleteActivityWithWarningAsync(activity);
                    Log.Information("CompleteActivityBasedOnExecutionResultsAsync: Activity {ActivityId} completed with warnings ({ErrorCount} item error(s), {RefusedObjectTypeChanges} refused Object Type change(s), warning message: {WarningMessage})",
                        activity.Id, counts.TotalWithErrors, counts.TotalObjectTypeChangeRefusals, activity.WarningMessage);
                    break;
                default:
                    await jim.Activities.CompleteActivityAsync(activity);
                    Log.Debug("CompleteActivityBasedOnExecutionResultsAsync: Activity {ActivityId} completed successfully", activity.Id);
                    break;
            }
        }
        catch (Exception ex)
        {
            // If completing the activity fails, try to fail it with the error
            Log.Error(ex, "CompleteActivityBasedOnExecutionResultsAsync: Failed to complete activity {ActivityId}, attempting to mark as failed", activity.Id);
            await SafeFailActivityAsync(jim, activity, ex, "Failed to complete activity after sync run", ActivityMessage.ContextCompleteFailed());
        }

        return (activity.Status, objectLevelErrorCount);
    }

    /// <summary>
    /// Calculates granular summary stats from Run Profile Execution Items for activity list display.
    /// When RPEIs have sync outcome data, stats are derived from outcome nodes for richer counting
    /// (e.g., multi-system exports count each target system separately). For legacy RPEIs without
    /// outcomes, falls back to counting by ObjectChangeType.
    /// </summary>
    /// <summary>
    /// Overload that accepts an explicit list of RPEIs, avoiding the need to load them
    /// into Activity.RunProfileExecutionItems (which would trigger EF change tracking).
    /// Used by sync processors that persist RPEIs via bulk insert and accumulate them separately.
    /// </summary>
    internal static void CalculateActivitySummaryStats(Activity activity, IReadOnlyList<ActivityRunProfileExecutionItem> rpeis)
    {
        CalculateActivitySummaryStatsInternal(activity, rpeis);
    }

    internal static void CalculateActivitySummaryStats(Activity activity)
    {
        CalculateActivitySummaryStatsInternal(activity, activity.RunProfileExecutionItems);
    }

    /// <summary>
    /// Incrementally accumulates summary stats from a batch of RPEIs into the Activity's running totals.
    /// Called during each flush to avoid accumulating all RPEIs in memory for a final calculation.
    /// This is the memory-efficient alternative to calling CalculateActivitySummaryStats with the
    /// full list at the end — stats are added per-batch and RPEIs can be released immediately.
    /// </summary>
    internal static void AccumulateActivitySummaryStats(Activity activity, IReadOnlyList<ActivityRunProfileExecutionItem> rpeis)
    {
        if (rpeis.Count == 0)
            return;

        ExecutionItemTotals.Of(rpeis).AddTo(activity);
    }

    private static void CalculateActivitySummaryStatsInternal(Activity activity, IReadOnlyList<ActivityRunProfileExecutionItem> rpeis)
    {
        // Check if any RPEIs have sync outcomes — if so, derive stats from outcome nodes
        var hasOutcomes = rpeis.Any(r => r.SyncOutcomes.Count > 0);

        if (hasOutcomes)
        {
            // Collect all outcome nodes across all RPEIs for counting.
            // SyncOutcomes is already a flat list of all outcomes (root + children) — both
            // AddRootOutcome and AddChildOutcome add to rpei.SyncOutcomes directly.
            var allOutcomes = rpeis.SelectMany(r => r.SyncOutcomes).ToList();

            // Import stats from outcomes
            activity.TotalAdded = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.CsoAdded);
            activity.TotalUpdated = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.CsoUpdated);
            // Deletions: CsoDeleted (sync-phase actual deletions) + DeletionDetected (import-phase
            // detection) + MvoDeleted (Metaverse Object Housekeeping batches)
            activity.TotalDeleted = allOutcomes.Count(o => o.OutcomeType is
                ActivityRunProfileExecutionItemSyncOutcomeType.CsoDeleted
                or ActivityRunProfileExecutionItemSyncOutcomeType.DeletionDetected
                or ActivityRunProfileExecutionItemSyncOutcomeType.MvoDeleted);

            // Sync stats from outcomes
            activity.TotalProjected = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Projected);
            activity.TotalJoined = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Joined);
            activity.TotalAttributeFlows = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.AttributeFlow);
            activity.TotalDisconnected = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Disconnected);
            activity.TotalDisconnectedOutOfScope = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.DisconnectedOutOfScope);

            // Export stats from outcomes
            activity.TotalExported = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Exported);
            activity.TotalDeprovisioned = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Deprovisioned);

            // Pending Export stats from outcomes; a queued deprovision is a Pending Export too
            activity.TotalPendingExports = allOutcomes.Count(o => SyncOutcomeTypes.IsPendingExport(o.OutcomeType));

            // Drift correction from outcomes
            activity.TotalDriftCorrections = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.DriftCorrection);

            // Provisioned from outcomes (outcome-only concept, no legacy fallback)
            activity.TotalProvisioned = allOutcomes.Count(o => o.OutcomeType == ActivityRunProfileExecutionItemSyncOutcomeType.Provisioned);
        }
        else
        {
            // Legacy fallback: derive stats from RPEI ObjectChangeType
            activity.TotalAdded = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.Added);
            activity.TotalUpdated = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.Updated);
            activity.TotalDeleted = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.Deleted);

            activity.TotalProjected = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.Projected);
            activity.TotalJoined = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.Joined);

            // Attribute Flows: count objects whose primary change was AttributeFlow only.
            // Joins, projections, and disconnections inherently include Attribute Flow but are
            // already counted in their own stats — counting them again here would be redundant.
            activity.TotalAttributeFlows = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.AttributeFlow);

            activity.TotalDisconnected = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.Disconnected);
            activity.TotalDisconnectedOutOfScope = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.DisconnectedOutOfScope);

            activity.TotalExported = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.Exported);
            activity.TotalDeprovisioned = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.Deprovisioned);

            activity.TotalPendingExports = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.PendingExport);

            activity.TotalDriftCorrections = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.DriftCorrection);
        }

        // Stats that always come from RPEIs. Created has no outcome type equivalent; OutOfScopeRetainJoin has had one
        // since #1649, but items recorded before then carry a stray AttributeFlow root instead, so the item's own
        // change type is the only count that is right for every Activity.
        activity.TotalOutOfScopeRetainJoin = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.OutOfScopeRetainJoin);
        activity.TotalCreated = rpeis.Count(r => r.ObjectChangeType is ObjectChangeType.Created);

        // Errors: any RPEI with an error type set (always per-RPEI, not per-outcome)
        activity.TotalErrors = rpeis.Count(r =>
            r.ErrorType.HasValue && r.ErrorType != ActivityRunProfileExecutionItemErrorType.NotSet);

        Log.Verbose("CalculateActivitySummaryStats: Activity {ActivityId} (outcomes={HasOutcomes}) - " +
            "Added={Added}, Updated={Updated}, Deleted={Deleted}, " +
            "Projected={Projected}, Joined={Joined}, AttributeFlows={AttributeFlows}, " +
            "Disconnected={Disconnected}, DisconnectedOutOfScope={DisconnectedOutOfScope}, " +
            "OutOfScopeRetainJoin={OutOfScopeRetainJoin}, DriftCorrections={DriftCorrections}, " +
            "Provisioned={Provisioned}, " +
            "Exported={Exported}, Deprovisioned={Deprovisioned}, " +
            "Created={Created}, PendingExports={PendingExports}, Errors={Errors}",
            activity.Id, hasOutcomes,
            activity.TotalAdded, activity.TotalUpdated, activity.TotalDeleted,
            activity.TotalProjected, activity.TotalJoined, activity.TotalAttributeFlows,
            activity.TotalDisconnected, activity.TotalDisconnectedOutOfScope,
            activity.TotalOutOfScopeRetainJoin, activity.TotalDriftCorrections,
            activity.TotalProvisioned,
            activity.TotalExported, activity.TotalDeprovisioned,
            activity.TotalCreated, activity.TotalPendingExports, activity.TotalErrors);
    }

    /// <summary>
    /// Safely attempts to fail an activity with an error. If the primary failure attempt fails,
    /// it will attempt a direct database update as a last resort to ensure the activity is not left in InProgress state.
    /// Activities must never be left in InProgress state as this blocks the integration test scripts and monitoring systems.
    /// </summary>
    internal async Task SafeFailActivityAsync(JimApplication jim, Activity activity, Exception originalException, string context, JimMessage? contextMessage = null)
    {
        Log.Error(originalException, "SafeFailActivityAsync: {Context} for activity {ActivityId}", context, activity.Id);

        // A persistence failure leaves the DbContext's change tracker still holding the very entities
        // that failed to save; any further SaveChanges on that context re-attempts the same doomed
        // write and fails identically. This applies whether the failure surfaced as an EF
        // DbUpdateException (the SaveChanges path) or as a provider DbException such as Npgsql's
        // PostgresException (the raw bulk-SQL path used on the sync hot path): the raw statement
        // bypasses the change tracker, but the tracked join/attribute changes it was flushing are
        // still pending, so the next SaveChanges re-issues them and throws again. It applies equally
        // to a SyncPersistenceException, the sync processors' wrapper for a page that failed part-way
        // through persisting, whatever its inner cause (an integrity guard throws before any database
        // call, and the page's entities are still pending all the same). Record the failure
        // via a fresh context straight away instead of fighting the poisoned one. If the fresh context
        // fails too (for example the database is down), fall through to the in-context attempts as a
        // long shot before declaring the activity stuck.
        if (ShouldFailOnFreshContextFirst(originalException) &&
            await TryFailActivityOnFreshContextAsync(activity, originalException, context, contextMessage))
            return;

        try
        {
            // First attempt: Use the normal activity failure method
            await jim.Activities.FailActivityWithErrorAsync(activity, originalException);
            Log.Information("SafeFailActivityAsync: Successfully marked activity {ActivityId} as failed", activity.Id);
        }
        catch (Exception failEx)
        {
            Log.Error(failEx, "SafeFailActivityAsync: Failed to mark activity {ActivityId} as failed via normal method, attempting direct update", activity.Id);

            try
            {
                // Second attempt: Try to update the activity status directly
                // This handles EF Core tracking issues or DbContext disposal problems
                activity.Status = ActivityStatus.FailedWithError;
                SetFailureInContext(activity, context, contextMessage, originalException);

                // Only persist stack traces for unexpected errors (bugs), not for operational errors
                if (originalException is not OperationalException)
                    activity.ErrorStackTrace = originalException.ToString();

                activity.ExecutionTime = DateTime.UtcNow - activity.Executed;
                activity.TotalActivityTime = DateTime.UtcNow - activity.Created;

                await jim.Activities.UpdateActivityAsync(activity);
                Log.Warning("SafeFailActivityAsync: Marked activity {ActivityId} as failed via direct repository update", activity.Id);
            }
            catch (Exception directEx)
            {
                Log.Error(directEx, "SafeFailActivityAsync: Direct update also failed for activity {ActivityId}, attempting fresh-context update. " +
                    "Original error: {OriginalError}. Failure error: {FailError}",
                    activity.Id, originalException.Message, failEx.Message);

                // Last resort: a fresh DbContext, unaffected by whatever poisoned the original one.
                // Only log Fatal once this genuinely fails - a premature Fatal here previously claimed
                // the activity was stuck while the fresh-context attempt below then succeeded.
                if (!await TryFailActivityOnFreshContextAsync(activity, originalException, context, contextMessage))
                {
                    Log.Fatal("SafeFailActivityAsync: CRITICAL - Could not update activity {ActivityId} status by any method. " +
                        "Activity will remain stuck in InProgress state. Manual database intervention required. Original error: {OriginalError}",
                        activity.Id, originalException.Message);
                }
            }
        }
    }

    /// <summary>
    /// Whether a failure leaves the run's own DbContext unfit to record it, so the Activity must be failed through a
    /// fresh context first rather than after two doomed attempts on the poisoned one (see
    /// <see cref="SafeFailActivityAsync"/>).
    /// </summary>
    internal static bool ShouldFailOnFreshContextFirst(Exception exception) =>
        exception is DbUpdateException or System.Data.Common.DbException or SyncPersistenceException;

    /// <summary>
    /// Attempts to mark an Activity as failed using a freshly created JimApplication (and therefore a fresh
    /// DbContext), for when the original context's change tracker is poisoned by a failed SaveChanges.
    /// Returns true when the Activity is confirmed in a terminal state (updated now, or already terminal).
    /// </summary>
    private async Task<bool> TryFailActivityOnFreshContextAsync(Activity activity, Exception originalException, string context, JimMessage? contextMessage)
    {
        try
        {
            using var freshJim = _jimFactory.Create();
            var freshActivity = await freshJim.Activities.GetActivityAsync(activity.Id);
            if (freshActivity == null)
            {
                Log.Warning("TryFailActivityOnFreshContextAsync: Activity {ActivityId} not found on fresh context", activity.Id);
                return false;
            }

            if (freshActivity.Status != ActivityStatus.InProgress)
            {
                Log.Information("TryFailActivityOnFreshContextAsync: Activity {ActivityId} is already in terminal state {Status}",
                    activity.Id, freshActivity.Status);
                AdoptTerminalState(activity, freshActivity);
                return true;
            }

            freshActivity.Status = ActivityStatus.FailedWithError;
            SetFailureInContext(freshActivity, context, contextMessage, originalException);
            freshActivity.ErrorDetail = ActivityErrorDetail.TryDescribe(originalException);

            // Only persist stack traces for unexpected errors (bugs), not for operational errors
            if (originalException is not OperationalException)
                freshActivity.ErrorStackTrace = originalException.ToString();

            freshActivity.ExecutionTime = DateTime.UtcNow - freshActivity.Executed;
            freshActivity.TotalActivityTime = DateTime.UtcNow - freshActivity.Created;
            await freshJim.Activities.UpdateActivityAsync(freshActivity);
            AdoptTerminalState(activity, freshActivity);

            Log.Warning("TryFailActivityOnFreshContextAsync: Marked activity {ActivityId} as failed via a fresh context", activity.Id);
            return true;
        }
        catch (Exception freshEx)
        {
            Log.Error(freshEx, "TryFailActivityOnFreshContextAsync: Fresh-context update failed for activity {ActivityId}", activity.Id);
            return false;
        }
    }

    /// <summary>
    /// Brings the caller's copy of an Activity into line with the terminal state a fresh context has just persisted
    /// or found (#1874). The Worker goes on to complete the task with the caller's copy, and
    /// <c>TaskingServer.CompleteWorkerTaskAsync</c> completes any Activity that copy still says is in progress, with a
    /// full-row update; left alone, that turned a failed run into a Complete one and erased its error. The other two
    /// ways <see cref="SafeFailActivityAsync"/> records a failure already write through the caller's copy.
    /// </summary>
    private static void AdoptTerminalState(Activity activity, Activity persisted)
    {
        activity.Status = persisted.Status;
        activity.ErrorMessage = persisted.ErrorMessage;
        activity.ErrorDetail = persisted.ErrorDetail;
        activity.ErrorStackTrace = persisted.ErrorStackTrace;
        activity.ExecutionTime = persisted.ExecutionTime;
        activity.TotalActivityTime = persisted.TotalActivityTime;
    }

    /// <summary>
    /// Trims the managed heap after a task completes when it is holding a large committed heap (#917).
    /// Server GC retains its high-water committed memory between tasks, so a 100k-object run leaves
    /// gigabytes committed while the worker idles, starving the next task's spike on smaller hosts.
    /// The threshold keeps small, frequent tasks (scheduler steps, housekeeping) from paying for a
    /// blocking full collection they do not need.
    /// </summary>
    private static void TrimHeapAfterHeavyTask(Guid workerTaskId)
    {
        // 1 GiB: comfortably above any housekeeping task's heap, comfortably below the multi-GiB
        // floors observed after scale synchronisation runs.
        const long trimThresholdBytes = 1024L * 1024 * 1024;

        var heapBefore = GC.GetTotalMemory(false);
        if (heapBefore < trimThresholdBytes)
            return;

        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        Log.Information("TrimHeapAfterHeavyTask: Trimmed heap after task {TaskId}: {BeforeMb:N0} MB -> {AfterMb:N0} MB (working set {WorkingSetMb:N0} MB)",
            workerTaskId,
            heapBefore / 1024 / 1024,
            GC.GetTotalMemory(false) / 1024 / 1024,
            Environment.WorkingSet / 1024 / 1024);
    }

    /// <summary>
    /// Builds a complete error message by unwrapping inner exceptions.
    /// Many exceptions (e.g. DbUpdateException) have generic messages with details in InnerException.
    /// </summary>
    private static string GetFullExceptionMessage(Exception exception)
    {
        if (exception.InnerException == null)
            return exception.Message;

        return $"{exception.Message} --> {GetFullExceptionMessage(exception.InnerException)}";
    }

    /// <summary>
    /// Records a failure with what the Worker was doing when it happened ("{context}: {failure}") on an Activity, with
    /// the message beside it where the caller supplied one and it says exactly the English written here (#3039).
    /// </summary>
    private static void SetFailureInContext(Activity activity, string context, JimMessage? contextMessage, Exception exception)
    {
        var english = $"{context}: {GetFullExceptionMessage(exception)}";
        activity.ErrorMessage = english;
        var detail = contextMessage == null ? null : ActivityMessage.FailureInContext(contextMessage, exception);
        activity.ErrorMessageDetailJson = detail != null && detail.ToEnglish() == english ? MessageJson.Serialise(detail) : null;
    }

    private static void InitialiseLogging()
    {
        var loggerConfiguration = new LoggerConfiguration();
        var loggingMinimumLevel = Environment.GetEnvironmentVariable(Constants.Config.LogLevel);
        var loggingPath = Environment.GetEnvironmentVariable(Constants.Config.LogPath);

        if (loggingMinimumLevel == null)
            throw new ApplicationException($"{Constants.Config.LogLevel} environment variable not found. Cannot continue");
        if (loggingPath == null)
            throw new ApplicationException($"{Constants.Config.LogPath} environment variable not found. Cannot continue");

        switch (loggingMinimumLevel)
        {
            case "Verbose":
                loggerConfiguration.MinimumLevel.Verbose();
                break;
            case "Debug":
                loggerConfiguration.MinimumLevel.Debug();
                break;
            case "Information":
                loggerConfiguration.MinimumLevel.Information();
                break;
            case "Warning":
                loggerConfiguration.MinimumLevel.Warning();
                break;
            case "Error":
                loggerConfiguration.MinimumLevel.Error();
                break;
            case "Fatal":
                loggerConfiguration.MinimumLevel.Fatal();
                break;
        }

        // Suppress EF Core SQL query logging — these are noise with no diagnostic value
        loggerConfiguration.MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", Serilog.Events.LogEventLevel.Fatal);

        loggerConfiguration.Enrich.FromLogContext();
        loggerConfiguration.WriteTo.File(
            formatter: new RenderedCompactJsonFormatter(),
            path: Path.Combine(loggingPath, "jim.worker..log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 100,
            fileSizeLimitBytes: 50 * 1024 * 1024,  // 50MB per file — keeps files manageable for analysis
            rollOnFileSizeLimit: true);
        loggerConfiguration.WriteTo.Console();
        Log.Logger = loggerConfiguration.CreateLogger();
    }
    #endregion
}
