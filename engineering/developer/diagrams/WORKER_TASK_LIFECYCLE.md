# Worker Task Lifecycle

> Last updated: 2026-12-21, JIM v1.1.0

This diagram shows how the JIM Worker service picks up, executes, and completes tasks. It covers the main polling loop, task dispatch, heartbeat management, cancellation handling, the memory guard, and housekeeping.

## Worker Main Loop

```mermaid
flowchart TD
    Start([Worker Starts]) --> InitLog[Initialise logging<br/>Create JimApplication for main loop]
    InitLog --> WaitDb[Wait for the database server, #1808<br/>Retry with increasing delay, logging each attempt<br/>Health-check file kept fresh meanwhile]
    WaitDb -.->|Not reachable within 5 minutes,<br/>or credentials rejected| ExitFail([Worker exits non-zero])
    WaitDb --> InitDb[Initialise database<br/>Migrate and seed]
    InitDb --> CancelOrphans[Process orphaned cancellation requests<br/>from previous crash]
    CancelOrphans --> ReadCrash[Read the newest crash report<br/>.NET wrote to the log volume, #3339<br/>Log the crash as an Error<br/>Ignore the memory guard's own FailFast<br/>Keep the ten newest reports]
    ReadCrash --> RecoverStale[Recover ALL stale tasks<br/>TimeSpan.Zero = recover immediately<br/>All Processing tasks are orphaned at startup<br/>Their failed Activities say where the Worker<br/>crashed, from the crash report, #3339<br/>or else that it most likely ran out of memory<br/>when its last heartbeat showed memory low, #2487]
    RecoverStale --> RecoverExports[Recover Pending Exports stranded<br/>in Executing by a crash mid-export<br/>Back to Exported if any change was sent,<br/>otherwise back to Pending]
    RecoverExports --> RemoveIncomplete[Remove Pending Exports a staging<br/>call was still writing, #2919<br/>Remove Metaverse Objects a page projected<br/>and never published, #2848]

    RemoveIncomplete --> StartGuard[Start the memory guard<br/>on a loop of its own, #2487<br/>See Memory Guard below]
    StartGuard --> MainLoop{Shutdown<br/>requested?}
    MainLoop -->|Yes| ShutdownCancel[Cancel all current tasks<br/>via CancellationTokenSource]
    ShutdownCancel --> End([Worker Stopped])

    MainLoop -->|No| TouchHealth[Write UTC timestamp to<br/>/tmp/healthcheck file<br/>Write service heartbeat to the database<br/>with current work, throttled, #1636]
    TouchHealth --> HasTasks{CurrentTasks<br/>count > 0?}

    %% --- Active tasks: defunct sweep, heartbeat + cancellation ---
    HasTasks -->|Yes| SweepDefunct[Drop entries whose Task ended<br/>without its own epilogue, #1586<br/>Logged as an error; the task row<br/>is left for stale-task recovery]
    SweepDefunct --> StillActive{Any tasks<br/>left?}
    StillActive -->|No| MainLoop
    StillActive -->|Yes| Heartbeat[Update heartbeats for<br/>all active task IDs]
    Heartbeat --> CheckCancel[Check database for<br/>cancellation requests<br/>matching active task IDs]
    CheckCancel --> AnyCancel{Tasks to<br/>cancel?}
    AnyCancel -->|Yes| DoCancel[For each: trigger CancellationToken<br/>CancelWorkerTaskAsync<br/>Remove from CurrentTasks]
    AnyCancel -->|No| BusySleep
    DoCancel --> BusySleep[Sleep 2 seconds<br/>paces the busy branch, #1005]
    BusySleep --> MainLoop

    %% --- No active tasks: poll for new work ---
    HasTasks -->|No| PollQueue[GetNextWorkerTasksToProcessAsync<br/>Returns the first queued task alone, or<br/>every queued task of its parallel Schedule<br/>step: same execution and step index, #2556]
    PollQueue --> HasNew{New tasks<br/>found?}
    HasNew -->|No| Housekeeping[Idle tick: perform housekeeping<br/>on a JimApplication of its own, #1689<br/>See Housekeeping section below]
    Housekeeping --> ClearTracker[Clear the main loop context's<br/>change tracker, #1690]
    ClearTracker --> Sleep[Sleep 2 seconds]
    Sleep --> MainLoop

    HasNew -->|Yes| Dispatch[For each task: spawn Task.Run<br/>with dedicated JimApplication + DbContext]
    Dispatch --> MainLoop
```

The Worker process also hosts a second `BackgroundService`, the **Password Delivery Service** (`PasswordDeliveryService`, #1638). It is not a Worker Task and never enters this loop: it delivers the Password Synchronisation queue on its own clock (woken by the queue's database notification, by the earliest scheduled retry, and by a 30-second safety poll) so a password change never waits behind a running Run Profile, and it writes its own service heartbeat.

## Task Execution (per spawned task)

Each task runs in its own `Task.Run` with an isolated `JimApplication`, `JimDbContext`, `ISyncRepository`, and `ISyncServer` to avoid EF Core connection sharing issues. Sync/delta sync processors also receive a stateless `ISyncEngine` for pure domain decisions.

```mermaid
flowchart TD
    Spawned([Task.Run starts]) --> CreateJim[Create dedicated JimApplication<br/>with fresh JimDbContext<br/>Create ISyncRepository + ISyncServer +<br/>ISyncEngine scoped to this task]
    CreateJim --> ReRetrieve[Re-retrieve WorkerTask<br/>using task-specific JimApplication<br/>Avoid cross-instance issues]
    ReRetrieve --> SetExecuted[Set Activity.Executed = UtcNow]

    SetExecuted --> TaskType{WorkerTask<br/>type?}

    %% --- Sync task ---
    TaskType -->|SynchronisationWorkerTask| ResolveConnector[Resolve connector<br/>LDAP / File / SCIM / SQL]
    ResolveConnector --> ResolveRP[Get RunProfile from<br/>ConnectedSystem.RunProfiles]
    ResolveRP --> Refusals{Run Profile disabled, #2740?<br/>Or a synchronisation of a<br/>Connected System whose import<br/>stopped part-way, #2521?}
    Refusals -->|Yes| Refused[Fail the Activity, saying why<br/>Nothing declared, nothing run<br/>A Schedule moves on under<br/>its failure rules]
    Refused --> CompleteTask
    Refusals -->|No| DeclarePhases[ActivityPhaseReporter.StartAsync<br/>Declare the run's steps on the Activity<br/>including any the connector declares]
    DeclarePhases --> RunType{RunProfile<br/>RunType?}

    RunType -->|FullImport| FI[SyncImportTaskProcessor<br/>PerformImportAsync<br/>Uses ISyncEngine + ISyncServer + ISyncRepository]
    RunType -->|DeltaImport| DI[SyncImportTaskProcessor<br/>PerformImportAsync<br/>Connector handles delta filtering<br/>Uses ISyncEngine + ISyncServer + ISyncRepository]
    RunType -->|FullSynchronisation| FS[SyncFullSyncTaskProcessor<br/>PerformFullSyncAsync<br/>Uses ISyncEngine + ISyncServer + ISyncRepository]
    RunType -->|DeltaSynchronisation| DS[SyncDeltaSyncTaskProcessor<br/>PerformDeltaSyncAsync<br/>Uses ISyncEngine + ISyncServer + ISyncRepository]
    RunType -->|Export| EX[SyncExportTaskProcessor<br/>PerformExportAsync<br/>Uses ISyncServer + ISyncRepository]

    FS --> StrandedSweep[Stranded-value sweep, #1549<br/>only when a Connector Space clear<br/>armed it for this system]

    FI --> CompleteActivity
    DI --> CompleteActivity
    StrandedSweep --> CompleteActivity
    DS --> CompleteActivity
    EX --> CompleteActivity

    %% --- Data generation task ---
    TaskType -->|ExampleDataTemplate<br/>WorkerTask| DataGen[Execute template<br/>with progress callback]
    DataGen --> DataGenResult{Success?}
    DataGenResult -->|Yes| DataGenComplete[CompleteActivityAsync]
    DataGenResult -->|No| DataGenFail[FailActivityWithErrorAsync]
    DataGenComplete --> CompleteTask
    DataGenFail --> CompleteTask

    %% --- Clear CSOs task ---
    TaskType -->|ClearConnectedSystem<br/>ObjectsWorkerTask| ClearCSOs[ClearConnectedSystemObjectsAsync<br/>Removal counts recorded on the Activity]
    ClearCSOs --> ClearResult{Success?}
    ClearResult -->|Yes| ClearComplete[CompleteActivityAsync]
    ClearResult -->|No| ClearFail[FailActivityWithErrorAsync]
    ClearComplete --> CompleteTask
    ClearFail --> CompleteTask

    %% --- Delete CS task ---
    TaskType -->|DeleteConnected<br/>SystemWorkerTask| DeleteMode{Synchronised<br/>Deprovisioning?}
    DeleteMode -->|Yes, #809| Deprovision[ExecuteSynchronisedDeprovisioningAsync<br/>Per-object obsoletion, residue recall,<br/>checkpointing, then deletes CS]
    Deprovision --> DeprovResult{Success?}
    DeprovResult -->|Yes| DeleteComplete[CompleteActivityAsync]
    DeprovResult -->|No| KeepFence[Keep Status = Deleting fence<br/>Run is retryable from its checkpoint]
    KeepFence --> DeleteFail

    DeleteMode -->|No| DeleteCS[ExecuteDeletionAsync<br/>Marks orphaned MVOs<br/>then deletes CS]
    DeleteCS --> DeleteResult{Success?}
    DeleteResult -->|Yes| DeleteComplete
    DeleteResult -->|No| Abandons{Abandons a<br/>deprovisioning run?}
    Abandons -->|Yes| KeepFenceImmediate[Keep Status = Deleting fence<br/>a half-deprovisioned system<br/>never returns to service]
    Abandons -->|No| ResetStatus[Reset CS status to Active<br/>for retry]
    KeepFenceImmediate --> DeleteFail
    ResetStatus --> DeleteFail[FailActivityWithErrorAsync]
    DeleteComplete --> CompleteTask
    DeleteFail --> CompleteTask

    %% --- Temporal Scope Reconciliation task ---
    TaskType -->|TemporalScopeReconciliation<br/>WorkerTask| Temporal[ScopeReconciliation.ReconcileAsync<br/>Failure-safe watermark from last<br/>completed sweep<br/>Flags objects for scope review]
    Temporal --> TemporalResult{Success?}
    TemporalResult -->|Yes| TemporalComplete[CompleteActivityAsync, with a<br/>warning when an object's scope<br/>could not be decided, #2054]
    TemporalResult -->|No| TemporalFail[FailActivityWithErrorAsync]
    TemporalComplete --> CompleteTask
    TemporalFail --> CompleteTask

    %% --- Server-owned tasks: the server does the work, the Worker owns the Activity's fate ---
    TaskType -->|HistoryRetention<br/>CleanupWorkerTask| Retention[Read retention cutoffs from<br/>Service Settings at run time<br/>DeleteExpiredChangeHistoryAsync<br/>Summary on the Activity message]
    TaskType -->|SchemaRefresh<br/>RemovalWorkerTask| SchemaRemoval[ExecuteSchemaRefreshRemovalAsync<br/>Removes data for Object Types and<br/>attributes a schema refresh removed]
    TaskType -->|DeleteSyncRule<br/>WorkerTask| DeleteRule[ExecuteSyncRuleDeletionRecallAsync<br/>Recalls contributed values,<br/>then deletes the rule<br/>On failure the rule stays disabled]
    TaskType -->|AuxiliaryClass<br/>DiscoveryWorkerTask| AuxDiscovery[RunAuxiliaryClassDiscoveryAsync<br/>Connector narrates via messages<br/>A run that ends Failed fails the Activity]
    Retention --> ServerResult{Success?}
    SchemaRemoval --> ServerResult
    DeleteRule --> ServerResult
    AuxDiscovery --> ServerResult
    ServerResult -->|Yes| ServerComplete[CompleteActivityAsync]
    ServerResult -->|No| ServerFail[FailActivityWithErrorAsync]
    ServerComplete --> CompleteTask
    ServerFail --> CompleteTask

    %% --- Configuration Change Preview task ---
    TaskType -->|ConfigurationChange<br/>PreviewWorkerTask| Preview[ConfigurationChangePreviewTaskProcessor<br/>Activity was created at request time<br/>The preview server records its own failures]
    Preview -->|Could not start| ServerFail
    Preview --> CompleteTask

    %% --- Activity completion for sync tasks ---
    CompleteActivity[CompleteActivityBasedOnExecutionResultsAsync<br/>Calculate summary stats from RPEIs<br/>skipped if the task was cancelled]
    CompleteActivity --> DetermineStatus{ActivityOutcomeEvaluator:<br/>RPEI error counts<br/>from the database}
    DetermineStatus -->|Every RPEI errored, refused<br/>Object Type changes aside, #2049,<br/>and an import read no more<br/>objects than it errored, #2066| FailActivity[FailActivityWithErrorAsync]
    DetermineStatus -->|Any UnhandledError| ErrorActivity[CompleteActivityWithErrorAsync]
    DetermineStatus -->|Other RPEI errors, or a<br/>warning on the Activity| WarnActivity[CompleteActivityWithWarningAsync]
    DetermineStatus -->|No errors| SuccessActivity[CompleteActivityAsync]

    FailActivity --> FullImportGate
    ErrorActivity --> FullImportGate
    WarnActivity --> FullImportGate
    SuccessActivity --> FullImportGate
    FullImportGate{Genuinely successful<br/>Full Import?}
    FullImportGate -->|Yes| RecordFullImport[RecordSuccessfulFullImportAsync<br/>arms the stranded-value sweep gate, #1605]
    FullImportGate -->|No| PhasesDone
    RecordFullImport --> PhasesDone[phaseReporter.FinishAsync<br/>close out the run's steps]
    PhasesDone --> CompleteTask

    %% --- Sync exception handling ---
    ResolveConnector -.->|Exception| SafeFail[SafeFailActivityAsync<br/>Persistence failure: fail on a fresh<br/>DbContext first, then fall back<br/>3-level fallback:<br/>1. Normal FailActivity<br/>2. Direct repository update<br/>3. Emergency new DbContext]
    SafeFail --> CompleteTask

    %% --- Task completion ---
    CompleteTask{Stopped by the<br/>memory guard?}
    CompleteTask -->|Yes, Activity still InProgress| MemoryFail[SafeFailActivityAsync with<br/>the guard's reason, #2487<br/>then complete the task as below]
    MemoryFail --> DoComplete
    CompleteTask -->|No| Cancelled{Cancelled by<br/>the main loop?}
    Cancelled -->|Yes: CancelWorkerTaskAsync<br/>already deleted the task| RemoveFromList
    Cancelled -->|No| DoComplete[CompleteWorkerTaskAsync<br/>Complete the Activity only if still InProgress<br/>a failed run stays failed, #1874<br/>Delete WorkerTask from database<br/>If scheduled: TryAdvanceScheduleExecution]
    DoComplete --> MemoryWarning[Memory was low while it ran,<br/>and it was not stopped: add the<br/>guard's warning to its Activity, #2487]
    DoComplete -.->|Throws, e.g. a poisoned DbContext| RetryFresh[Retry the completion on a<br/>fresh JimApplication, #1586<br/>If that fails too: log, and leave<br/>the row for stale-task recovery]
    RetryFresh --> MemoryWarning
    MemoryWarning --> RemoveFromList
    RemoveFromList[Remove from CurrentTasks<br/>thread-safe lock] --> TrimHeap[Trim the heap after<br/>memory-heavy tasks, #917]
    TrimHeap --> Disposed([JimApplication disposed<br/>Database connection released])
```

## Memory Guard (#2487)

The operating system stops a process that runs its host or container out of memory without a word, part-way through whatever it was doing. The Worker's memory guard (`GuardMemoryAsync`, deciding through `WorkerMemoryGuard`) acts first, so the reason reaches the Activity and the logs. It runs on a loop of its own, started once startup recovery is done, rather than on the main loop: under memory pressure the main loop's database round trips slow down just when the guard most needs to act. Its thresholds are `MemoryPressure`'s, shared with the Operations page's **Memory low** condition and `Get-JIMServiceHealth`: a warning at 85% of the memory available, a stop at 92% and an abort at 97%, where "the Worker holds most of it" means more than half of the memory in use.

```mermaid
flowchart TD
    Tick([Every second]) --> Running{Any tasks<br/>running?}
    Running -->|No| Reset([Reset the guard's state])
    Running -->|Yes| Read[Read host or container memory<br/>and the Worker's own use]
    Read --> Stopped{Already stopped<br/>the running work?}
    Stopped -->|Yes| StopTook{Memory at the abort share,<br/>or still at the stop share after<br/>30 seconds, with the Worker<br/>holding most of it?}
    StopTook -->|No| Tick
    StopTook -->|Yes| Abort[Abort: write the reading to the heartbeat<br/>Fail each running task's Activity<br/>with the reason, then end the process<br/>The container restarts the Worker]
    Stopped -->|No| AtStop{At the stop share, and<br/>the Worker holds most<br/>of what is in use?}
    AtStop -->|Yes| Stop[Stop: write the reading to the heartbeat<br/>Note the reason on each running task<br/>and cancel it; the task fails its<br/>Activity with the reason when it ends]
    AtStop -->|No| AtWarn{At the warning share,<br/>not yet warned?}
    AtWarn -->|Yes| Warn[Warn: note it on each running task<br/>Added to its Activity as a warning<br/>once the task completes]
    AtWarn -->|No| Tick
    Stop --> Tick
    Warn --> Tick
```

A stop needs the Worker to hold most of the memory in use: when something else is filling memory, stopping a synchronisation frees nothing, and the operating system would not pick the Worker. A warning goes out whoever holds it, since the run is at risk either way. A task blocked inside one call cannot see its cancellation, which is what the abort is for; the reading written to the heartbeat first is what lets startup recovery say the Worker most likely ran out of memory, with the figures, if the process is killed anyway.

## Housekeeping (idle time)

Runs at most every 60 seconds when the worker has no active tasks. Each tick runs on a `JimApplication` of its own rather than the main loop's (#1689): the main loop's context lives for the Worker's lifetime, and EF Core serves a tracked entity back as it first stood, so housekeeping on it acted on stale Synchronisation Rule and Metaverse Object Type configuration.

```mermaid
flowchart TD
    Check{Last housekeeping<br/>< 60 seconds ago?}
    Check -->|Yes| Skip([Skip])
    Check -->|No| FreshJim[Create a JimApplication for this tick<br/>reads configuration as it stands now]
    FreshJim --> MvoCleanup[Find MVOs eligible for deletion<br/>Grace period has passed<br/>Max 50 per cycle]
    MvoCleanup --> HasMvos{MVOs<br/>found?}
    HasMvos -->|No| Quiet([Done: a quiet tick<br/>records no Activity])
    HasMvos -->|Yes| CreateActivity[Create a Metaverse Object<br/>Housekeeping Activity, #1020]
    CreateActivity --> DeleteLoop[For each MVO:<br/>1. Evaluate export rules: stage delete exports,<br/>or cancel never-exported provisioning<br/>2. Delete MVO with original initiator info<br/>A per-object failure is recorded, not fatal]
    DeleteLoop --> Recall[Stage reference recall Pending Exports<br/>for objects that referenced the<br/>deleted MVOs, #908]
    Recall --> CompleteActivity[Record execution items<br/>and complete the Activity]
    CompleteActivity --> Done([Done])
```

History retention cleanup no longer runs here: it is a step on the built-in **History Retention Cleanup** Schedule (#1118), queued as a `HistoryRetentionCleanupWorkerTask` (see [Schedule Execution Lifecycle](SCHEDULE_EXECUTION_LIFECYCLE.md)). Password delivery is not requested from here either; it is the Password Delivery Service's own loop.

## Docker Healthcheck (#185)

Both Worker and Scheduler write a heartbeat file each main-loop iteration. Docker's `HEALTHCHECK` instruction compares the file's modification timestamp against a staleness threshold.

Both also keep the file fresh while they start (#1808): while waiting for the database server, and in the Worker's case every 15 seconds through migrations, seeding and startup recovery (`HealthcheckFile.KeepFreshWhileAsync`). A large upgrade can outlast the threshold, and Podman restarts a container whose liveness check fails, which would otherwise kill a migration part-way. A service whose loop fails exits with code 1 (`HostRunner`), so the container runtime or systemd sees a failure rather than a clean stop.

```mermaid
flowchart LR
    Loop([Main loop iteration]) --> WriteFile["Write DateTime.UtcNow to<br/>/tmp/healthcheck"]
    WriteFile --> NextIteration([Continue loop])

    Docker([Docker HEALTHCHECK<br/>every 30s]) --> StatFile["stat -c %Y /tmp/healthcheck"]
    StatFile --> Compare{"(now - mtime)<br/>< threshold?"}
    Compare -->|Yes| Healthy([Container healthy])
    Compare -->|No| Unhealthy([Container unhealthy after retries<br/>Docker reports it<br/>Podman 5 restarts it])
```

| Service   | Staleness threshold | Start period | Rationale                                  |
|-----------|--------------------:|-----------:|----------------------------------------------|
| Worker    | 60 s                | 60 s       | 2 s polling cycle; 60 s tolerates brief stalls |
| Scheduler | 120 s               | 120 s      | Longer cycle; waits for application readiness  |

Alongside the file, each service writes a heartbeat row to the database (`ServiceHeartbeatWriter`, #1636) for the Operations page's Service Health view: the Worker's main loop as `WorkerSync` (including what it is running and since when), the Password Delivery Service as `WorkerDelivery`, and the Scheduler as `Scheduler`. Writes are throttled to one every 5 seconds, a heartbeat older than three intervals reads as overdue, and a failed write never interrupts the loop that made it.

## Key Design Decisions

- **Three-layer sync DI architecture (#394)**<br /> Worker processors use three collaborating interfaces injected at task spawn time:
  - **ISyncEngine:** Pure domain logic (projection decisions, Attribute Flow, deletion rules, export confirmation). Stateless, synchronous, zero-dependency, I/O-free, fully unit-testable. Its methods cover projection, Attribute Flow, attribute recall, export confirmation and reconciliation, deletion rules, out-of-scope action, applying pending attribute changes, and the outbound decisions extracted into it under #288 (Metaverse Object deletion exports, out-of-scope deprovisioning, outbound staging and delta computation, reference recall, export matching rule selection). Used by import, full sync, and delta sync processors.
  - **ISyncServer:** Orchestration facade that delegates to existing application-layer servers (ExportEvaluationServer, ExportExecutionServer, ScopingEvaluationServer, DriftDetectionService) and ISyncRepository. All processors use this.
  - **ISyncRepository:** Dedicated data access boundary for sync operations (bulk CSO/MVO writes, Pending Exports, RPEIs). Replaces scattered access through multiple server properties.

- **Per-task DI scope (#394)**<br /> Each spawned task gets its own `JimApplication` (via `IJimApplicationFactory.Create()`), `JimDbContext`, `ISyncRepository`, `ISyncServer`, and `ISyncEngine`, fully isolated from the main loop and other tasks. This avoids EF Core connection sharing issues and ensures each task can be disposed independently. The main loop has its own instance for polling and heartbeats.

- **Heartbeat-based liveness (three levels)**<br /> Task-level: Active tasks have their database heartbeats updated every polling cycle (2 seconds). The scheduler uses heartbeat timestamps to detect crashed workers and recover stale tasks. Container-level (#185): The main loop writes a UTC timestamp to `/tmp/healthcheck` each iteration. Docker's `HEALTHCHECK` instruction compares file age against a staleness threshold (60 s for Worker, 120 s for Scheduler) to detect stalled service loops and trigger container restarts. Service-level (#1636): each service writes a throttled heartbeat row to the database, which the Operations page reads to show whether each service is up, what it is running, and which version it is.

- **Both loop branches are paced (#1005)**<br /> The active-task branch sleeps for 2 seconds after its heartbeat update and cancellation check, matching the idle branch. It previously looped straight back, so for the whole duration of any long-running task the loop spun as fast as its two round trips allowed (measured at 500k scale: ~200 iterations/s, 6.7M heartbeat updates and 16.4M connection-pool resets over one run). Stale-task recovery tolerates far coarser heartbeats, and up to 2 seconds of cancellation latency is acceptable.

- **Startup recovery**<br /> On startup, ALL `Processing` tasks are immediately recovered, since the worker just started and nothing can genuinely be processing: each one's Activity is failed with a crash-recovery message and the task row is deleted to free the queue. When the Worker crashed in native code and .NET wrote a crash report (`DOTNET_DbgEnableMiniDump` with `DOTNET_EnableCrashReportOnly`, to the log volume; stacks only, no memory contents), the message says where it crashed, such as `libgssapi_krb5.so.2 (gss_unwrap_iov)`, and names the report (#3339); a report the memory guard's own `FailFast` produced is not treated as a crash. Otherwise, when the Worker's last heartbeat showed memory low, the message says the Worker most likely ran out of memory, with the figures (#2487); an Activity the memory guard's abort already failed is no longer in progress and is left alone. A Schedule Execution left waiting on a recovered task is then settled by the Scheduler's stuck-execution safety net, which sees the failed Activity and advances or fails the execution according to the step's effective failure behaviour (`ScheduleFailureHandling`, #1787). Pending Exports left in `Executing` by an export the crash interrupted are recovered at the same point: at startup nothing can genuinely be exporting, so each goes back to `Exported` if any of its changes had already been sent, or to `Pending` otherwise.

- **Task deletion on completion**<br /> Worker tasks are deleted from the database upon completion (not kept). The Activity record serves as the permanent audit trail.

- **A failed task cannot wedge the queue (#1586)**<br /> An exception escaping a dispatch case (a completion write failing on a DbContext poisoned earlier in the task was the observed trigger, #1568) used to leave the task's entry in `CurrentTasks` for ever, pinning the loop on the busy branch so it never polled for new work while it heartbeated a dead task. Two guards now close this: the busy branch drops any entry whose `Task` has already terminated, logging the fault, and a failed `CompleteWorkerTaskAsync` is retried once on a fresh `JimApplication` before the entry is released regardless. Either way the task row itself is left for stale-task recovery.

- **The main loop's context decides nothing (#1689, #1690)**<br /> The main loop's `JimApplication` lives for the Worker's lifetime, so it is used only for dequeueing, heartbeats and cancellation, all of which are SQL predicates or direct updates. Housekeeping runs on a `JimApplication` created for the tick, and each idle tick clears the main loop's change tracker so it does not retain every Worker Task and Activity it has ever loaded.

- **SafeFailActivityAsync**<br /> Three-level fallback ensures activities are never left stuck in `InProgress` status, even if EF tracking is corrupted or the DbContext is disposed.

- **Parallel dispatch**<br /> When `GetNextWorkerTasksToProcessAsync` returns multiple tasks, they are all spawned via `Task.Run` simultaneously, each with their own DbContext. A batch is the first queued task alone, or every queued parallel task of the same Schedule Execution and step index as it (#2556). A task queued by hand behind a parallel step used to join that step's batch and run alongside it, so a hand-queued Full Import could run at the same time as the Schedule's Full Import of the same Connected System, and two Schedules' parallel steps at the same index merged into one batch.
