# Pause Synchronisation

- **Status:** Planned
- **Issue:** [#1619](https://github.com/TetronIO/JIM/issues/1619)
- **PRD:** [PRD_PAUSE_SYNCHRONISATION.md](../prd/PRD_PAUSE_SYNCHRONISATION.md)

## Overview

Add a single, global synchronisation state: **on** or **paused**. While paused, nothing the pause holds is queued, the Worker passes over anything held that was queued before the pause, and every administrator sees who paused it and why. Runs in progress finish. Maintenance work (Delete All Objects, Connected System deletion and similar) still runs, so the pause makes it safe rather than blocking it.

The design leans on two facts about the code today:

1. **Every Worker Task is created through one method**, `TaskingServer.CreateWorkerTaskAsync`: the portal, the REST API, PowerShell (through the API) and every Schedule step. It already refuses tasks (a disabled Run Profile, a Connected System being deleted) by returning `WorkerTaskCreationResult.Failed`. The pause is one more refusal there, so no queuing path can bypass it.
2. **The Worker runs one task at a time** (or one parallel Schedule batch), dequeued by `TaskingRepository.GetNextWorkerTasksToProcessAsync`. Passing over held tasks there is enough to make "runs queued before the pause wait" and "a Delete All Objects waits for the in-flight run, then runs" both true, with no new orchestration.

## Business Value

Administrators can make unsafe changes (Synchronisation Rules, precedence, Connector reconfiguration, clearing a Connector Space) without a Schedule or a colleague synchronising half-finished configuration into Connected Systems. Every other administrator can see the hold. Deployments and new Connected Systems can be staged by importing first and synchronising only once the data has been inspected. A forgotten pause escalates instead of silently stopping provisioning.

## Technical Architecture

### Current state

- **Queuing.** `TaskingServer.CreateWorkerTaskAsync(WorkerTask)` is the only writer of Worker Task rows. It branches by task type, applies type-specific refusals, creates the task's Activity (`CreateActivityFromWorkerTaskAsync`, which copies Schedule context onto it) and persists the task. A refusal creates no Activity, except for Schedule steps, where `SchedulerServer.RecordStepNotQueuedAsync` records a Failed Activity (`ActivityMessages.NotQueued`) and `ScheduleFailureHandling.ContinuesOnFailure` decides whether the Schedule carries on.
- **Callers by task type.** Run Profiles: `QueueRunProfileDialog`, `ConnectedSystemFullSynchronisationPreview`, `SynchronisationController.ExecuteRunProfileAsync`, `SchedulerServer.BuildWorkerTask`. Connector Space clear: `ConnectedSystemObjectList.HandleClearConfirmedAsync`, `SynchronisationController.ClearConnectorSpaceAsync`. Temporal Scope Reconciliation and History Retention Cleanup: Schedule steps only. Recall Export Mapping Values: `ConnectedSystemServer.QueueExportMappingRecallAsync` (result discarded). Synchronisation Rule deletion, Connected System deletion, schema refresh removal, auxiliary class discovery, configuration change preview and example data each have their own caller.
- **Dequeue.** `GetNextWorkerTasksToProcessAsync` loads every `Queued` row, orders Schedule step tasks first (by step index) then everything else by age, and takes the first task, or the whole parallel batch it belongs to. `WaitingForPreviousStep` tasks are never selected. The portal's queue view mirrors this ordering in `QueueRunSlot.Plan` ("change both together").
- **Scheduler.** `SchedulerServer.StartDueSchedulesAsync` starts each due Schedule through `StartScheduleExecutionAsync`, which creates every step's task up front (`WaitingForPreviousStep`) and releases the first step group. Later groups are released by `ConcludeStepGroupAsync` when the previous group's tasks complete. A Schedule with an active execution is skipped and keeps its due time. There is no Activity for a Schedule Execution itself; its state is on the `ScheduleExecution` row, and each step has its own Activity. `ScheduleExecutionStatus.Paused = 5` exists, has portal display mappings and counts as active, but nothing sets it.
- **Cancelling queued work.** `TaskingServer.RequestWorkerTaskCancellationAsync` (portal Cancel on each queued run, `POST /api/v1/worker-tasks/{id}/cancel`, `Stop-JIMWorkerTask`) cancels the task's Activity and deletes the task.
- **Global state.** `ServiceSettings` is a single-row table of bootstrap state (SSO, maintenance mode, the session epoch). It is not audited and is the wrong home for a state with a history. `ServiceSetting` rows are audited key/value settings; a pause has several fields that must change together, so it does not fit there either.
- **Real-time.** PostgreSQL triggers `pg_notify` on named channels (`Constants.NotificationChannels`); `NotificationListenerService` fans them out to `IUiNotificationService` events in the Web, and the Scheduler listens on the Worker Task channel. Subscribers treat a notification as a hint and re-read.
- **Activities.** Target types roll up into quick-filter categories (`ActivityTargetTypeCategories`, guarded by `GetCategory_EveryTargetType_IsCategorised`). Both enums are persisted by ordinal (append only) and translated in `EnumText.resx` (guarded by `EveryEnumWithAnyValueTranslated_HasEveryValueTranslated`). `docs/powershell/activities.md` lists every value and is regenerated from OpenAPI.
- **Roles.** Every admin API controller and the portal's admin surfaces require the Administrator Role. (`User` is a virtual basic-access role, not a stored one.)

### Proposed design

#### State: a `SynchronisationPause` row that exists only while paused

A new table holding at most one row:

| Column | Notes |
|---|---|
| `Id` | Fixed value (1) as the primary key, so a second concurrent pause fails on the key and is reported as "already paused by …" |
| `PausedAt` | UTC |
| `PausedByType`, `PausedById`, `PausedByName` | The initiator triad, as Activities record it |
| `Reason` | Required, length-limited |
| `Mode` | `SynchronisationPauseMode`: `EveryRunProfile` or `SynchronisationAndExportOnly` |
| `WarnAfter` | Nullable `TimeSpan`; null means never |
| `PauseActivityId` | The pause Activity, so the bar's Details and the resume Activity can link to it |
| `SkippedScheduleSteps` | Counter incremented by the queue gate for each held Schedule step |

**On** is the absence of the row. Pausing inserts it, resuming deletes it, and the history lives in Activities. This makes the state trivially consistent (no half-cleared fields), makes concurrent pauses and resumes race-safe on the key, and keeps "is it paused?" to a primary-key read. A `pg_notify` trigger on insert and delete (`jim_synchronisation_state_change`) tells the Web to refresh the bar.

The factory reset removes the row, so a reset returns synchronisation to on. The table goes into `DeletePathForeignKeyCoverageTests`' reset surface.

#### The hold policy: one place decides what a pause holds

`SynchronisationPausePolicy.Holds(WorkerTask task, SynchronisationPauseMode mode)` in JIM.Models, used by the queue gate, the dequeue and the portal's queue view:

| Task | Every Run Profile | Synchronisation and Export only |
|---|---|---|
| `SynchronisationWorkerTask`, import Run Profile | Held | Runs |
| `SynchronisationWorkerTask`, synchronisation or export Run Profile | Held | Held |
| `TemporalScopeReconciliationWorkerTask` | Held | Held |
| `RecallExportMappingValuesWorkerTask` | Held | Held |
| Every other task type (clear, deletions, schema refresh removal, previews, auxiliary class discovery, history retention, example data) | Runs | Runs |

The policy needs the Run Profile's run type for a `SynchronisationWorkerTask`. The gate already loads the Run Profile; the dequeue gets it from a join (see below).

`DeleteSyncRuleWorkerTask` stays on the "runs" side: deleting a Synchronisation Rule is the kind of change a pause protects, and its recall work is part of the deletion itself. This is Open Question 1 in the PRD; the decision is recorded under Decisions below, and a test pins the table so a change to it is deliberate.

#### The queue gate

At the top of `CreateWorkerTaskAsync`, before the type-specific refusals, read the pause and, if the policy holds the task:

- return `WorkerTaskCreationResult.Failed(message)` with a new `Refusal = WorkerTaskRefusal.SynchronisationPaused` (the result type gains a nullable refusal kind, so callers can tell this refusal from the others without parsing text);
- the message is localised and names who paused and why: "Synchronisation is paused by Alex Morgan since 14:02: Reworking attribute precedence for the HR import.";
- for a task not from a Schedule, record a completed Activity of the task's own target type and operation, with warning status and that message (`CreateCompletedActivityWithTriadAsync`), so a refused manual request is audited (PRD Functional Requirement 22).

Schedule steps are handled by the Scheduler (next section), which owns their Activities.

#### Schedules

The Scheduler needs no pause check of its own; the gate refuses held steps. What changes is how a refusal of kind `SynchronisationPaused` is recorded:

- **Starting an execution.** In `StartScheduleExecutionAsync`, a held step is recorded through the existing "not run" path (its Activity is cancelled with a new reason, `ScheduleStepNotRunReasons.SynchronisationPaused`, "Not run: synchronisation was paused"), not as a Failed Activity. It never triggers stop-on-failure, and the gate increments `SkippedScheduleSteps`.
- **Every step held** (always so in Every Run Profile mode): the execution finishes immediately with a new status, `ScheduleExecutionStatus.Skipped` (appended), and the error message naming the pause. The Schedule's next run time advances as normal, so nothing piles up for resume.
- **Some steps held** (Synchronisation and Export only, a Schedule that imports then synchronises): the import steps run; the held steps are not run; the execution concludes `Complete` with a message saying how many steps the pause held. `ScheduleFailureHandling` gains the rule that a step not run because of the pause is neither a success nor a failure for stop decisions.
- **An execution already in progress when the pause is applied.** Its next step group is released as usual, the dequeue passes over the held tasks, and the execution stays active. It is set to the existing `ScheduleExecutionStatus.Paused` while it has held tasks and nothing running, and back to `InProgress` on resume. Because `Paused` counts as active, the Schedule does not start a second execution over it; when it falls due during the pause it is skipped and keeps its due time, so it fires once after resume. The Scheduler's safety net (`RecoverStuckExecutionsAsync`, `ConcludeIfNothingIsRunningAsync`, the stale-start check) must leave a `Paused` execution alone; tests pin this.

#### The dequeue

`GetNextWorkerTasksToProcessAsync` reads the pause row in the same round trip and filters held tasks out of the candidate list before choosing the first task or batch. For `SynchronisationWorkerTask` rows the query projects the Run Profile's run type so the policy can decide in Synchronisation and Export only mode. Ordering and batching are otherwise unchanged. `QueueRunSlot.Plan` takes the same filter, so the portal's "Next" label and estimated start times never point at a held task.

A task dequeued (marked Processing) before the pause commits runs to completion: the pause applies to anything not yet started.

#### Pausing and resuming: `SynchronisationStateServer`

A new server on `JimApplication` (`jim.SynchronisationState`):

- `GetAsync()`: the current state (on, or the pause row with the initiator, reason, mode, threshold, duration, skipped count and whether the threshold has passed).
- `PauseAsync(reason, mode, warnAfter, initiator triad)`: validates the reason, inserts the row, records the pause Activity (target type `Synchronisation`, operation `Pause`, reason, mode and threshold in the message detail), and returns the state. Refuses with a clear message if already paused.
- `ResumeAsync(note, initiator triad)`: deletes the row, records the resume Activity (operation `Resume`, the note, how long it was paused, how many Schedule steps were skipped), and returns the state. Refuses if not paused.
- `PauseAndQueueAsync(reason, workerTask, initiator triad)`: pauses and queues a task in one database transaction, for the point-of-action offers. If the task is refused (for example, a Connected System being deleted), the pause is rolled back as well.

Overloads take a `MetaverseObject` or an `ApiKey`, following `ActivityServer`'s initiator conventions.

#### Activities

- `ActivityTargetType.Synchronisation` (appended), in the Sync Runs category.
- `ActivityTargetOperationType.Pause` and `Resume` (appended).
- `EnumText` keys for all three, with French and German.
- Portal: a target icon (`PauseCircle`) in `ActivityDetail`, the `OperationsCompletedSection` side panel and `ActivityTargetChip` where they switch on target type; `Synchronisation` added to the hand-listed Type filter in `ActivityList`.
- Message keys in `ActivityMessages.resx` (pause, resume, refused because paused), added to `PublishedMessageKeys.txt`.

#### REST API

A new controller, `SynchronisationStateController`, at `api/v1/synchronisation-state`, Administrator only:

| Method and route | Purpose |
|---|---|
| `GET /` | The current state (`SynchronisationStateDto`) |
| `POST /pause` | Pause (`PauseSynchronisationRequest`: `reason`, `mode`, `warnAfter`); `409` if already paused |
| `POST /resume` | Resume (`ResumeSynchronisationRequest`: `note`); `409` if not paused |

A queue request refused because of the pause answers `409 Conflict` with a new error code, `SYNCHRONISATION_PAUSED`, and the message naming who paused and why. Today a refused execute answers `400`; only the new refusal kind gets `409`, so existing behaviour is unchanged.

`POST .../connected-systems/{id}/clear` gains optional `pauseSynchronisation` and `pauseReason` query parameters for the point-of-action pause.

#### PowerShell

- `Get-JIMSynchronisationState`, `Suspend-JIMSynchronisation` (`-Reason`, `-Mode`, `-WarnAfter`; `SupportsShouldProcess` with `-Force`, through `Confirm-JIMAction`) and `Resume-JIMSynchronisation` (`-Note`), in `Public/Synchronisation/`.
- `Start-JIMRunProfile` already surfaces the API's message; a Pester test pins the paused wording.
- `Clear-JIMConnectedSystem` gains `-PauseSynchronisation` and `-PauseReason`.
- `Get-JIMActivity` gains `-TargetType` (a `ValidateSet` of the target types) and adds `Pause` and `Resume` to `-Operation`'s `ValidateSet`. That set is already a stale subset of the enum; it is brought up to date in the same change.

#### Portal

- **Paused bar** (`Shared/SynchronisationPausedBar.razor`, rendered by `MainLayout` for Administrators): a fixed bar under the instance-name bar, in the warning alert colours, escalating to the error colours once `WarnAfter` has passed. It subscribes to a new `IUiNotificationService.SynchronisationStateChanged` event and falls back to a 15-second poll, as `ServiceHealthBanner` does. A new CSS variable, `--jim-paused-bar-height`, is added to the offsets the instance-name bar already applies (the drawer's `top` and `height`, the drawer container's `padding-top`) so content never sits under it.
- **Indicator** in the Service Health header, beside "Updated live": "Synchronisation on" (neutral) or "Synchronisation paused" (warning), a `MudMenu` with Pause or Resume. It uses the menu's own button, not an `ActivatorContent`, to avoid the double tab stop noted in `ConnectedSystemObjectList`.
- **Pause and Resume dialogs** as in the mock-ups, built on `<SectionStack>`, with the one filled button each (`Pause Synchronisation` in warning, `Resume Synchronisation` in primary).
- **Queue Run Profile**: the dialog reads the state; while every Run Profile is held, Queue is disabled and a warning alert explains why. In Synchronisation and Export only, held Run Profiles are disabled in the list with the same explanation, as disabled Run Profiles already are.
- **Operations queue**: runs queued before the pause are grouped under "Queued before the pause" with a Waiting chip.
- **Schedules tab**: enabled Schedules get a "Paused globally" chip, their next run reads as skipped, and Run now is disabled with an explanation.
- **Delete All Objects**: the dialog gains "Pause synchronisation until I resume it" (checked) and a prefilled reason, calls `PauseAndQueueAsync`, and says the delete starts after the current run when one is in progress.

`engineering/DESIGN.md` gains two patterns: the status indicator with a menu, and the fixed page-level bar (when to use one instead of an in-page alert).

## Implementation Phases

Each phase is test-first, builds and passes on its own, and lands as one layer of a stacked PR in this order. Nothing is visible to administrators until Phase 4, but every earlier phase is safe to ship: with no pause row, every new check is a no-op.

### Phase 1: Model, persistence and policy

- `SynchronisationPause` entity, `SynchronisationPauseMode`, `WorkerTaskRefusal`, the appended enum members (`ActivityTargetType.Synchronisation`, `ActivityTargetOperationType.Pause` and `Resume`, `ScheduleExecutionStatus.Skipped`), the category mapping, `EnumText` entries with translations.
- Migration for the table and its `pg_notify` trigger; channel constant.
- `SynchronisationPausePolicy` with a table-driven test over every `WorkerTask` type and run type, so a new task type must be classified.
- Repository methods (get, insert, delete, increment skipped steps) with `RequiresPostgres` round-trip tests, including the concurrent-insert refusal.
- Factory reset removes the row; `DeletePathForeignKeyCoverageTests` updated.

### Phase 2: Server, gate, dequeue and Scheduler

- `SynchronisationStateServer` (get, pause, resume, pause-and-queue) with Activities.
- The gate in `CreateWorkerTaskAsync`, the refusal Activity for manual requests, and the skipped-step counter.
- The dequeue filter, with `RequiresPostgres` tests: held tasks passed over, an allowed task behind a held one is taken, a parallel batch of held tasks is skipped as a whole, ordering otherwise unchanged. `QueueRunSlot.Plan` mirrored, with its existing tests extended.
- Scheduler: held steps recorded as not run, `Skipped` executions, the mixed case concluding `Complete`, `Paused` set and cleared for an execution held mid-way, and the safety net leaving a `Paused` execution alone.
- Worker: no change beyond the dequeue; a test pins that a task already Processing when the pause applies completes.

### Phase 3: REST API and PowerShell

- `SynchronisationStateController` and DTOs; `409` with `SYNCHRONISATION_PAUSED` from execute and clear; `pauseSynchronisation` on clear. Controller tests; OpenAPI generation run locally to catch route problems.
- The three cmdlets, `Clear-JIMConnectedSystem -PauseSynchronisation`, `Get-JIMActivity -TargetType` and the `-Operation` set, with Pester tests (structure and `Invoke-JIMApi` behaviour) and manifest entries.
- `docs/api/index.md` resource group row; `docs/powershell/` pages regenerated.

### Phase 4: Portal

- `SynchronisationStateChanged` on `IUiNotificationService` and in `NotificationListenerService`; the five test fakes that implement the interface updated.
- Paused bar, indicator, dialogs, Queue Run Profile, Operations queue grouping, Schedules tab, Delete All Objects offer, Activities list and detail changes.
- bUnit tests for the logic: bar shown only while paused, escalation at the threshold, indicator state and menu item, Queue disabled and explained per mode, held Schedules marked, the Delete All Objects offer calling pause-and-queue. Operations demo data gains a paused state (`OperationsDemoDataTests`).
- Localisation: every string in French, German and en-US where spelling differs (`LayoutText`, `OperationsText`, `ConnectorSpaceText`, `ActivityText`).
- `DESIGN.md` patterns. Convention tests (button emphasis, alert buttons, vertical spacing at zero for new files) pass without exemptions.
- Runtime verification on the light stack: pause, check the bar on several pages and with the instance-name bar set, queue a run and see the refusal, resume.

### Phase 5: Synchronisation Rule editor offer

- Settle PRD Open Question 2 first (see Decisions). Then add the offer to the editor's save, calling `PauseAsync` before the save. Portal only: the REST and PowerShell surfaces already have `Suspend-JIMSynchronisation`, which a script calls before its change, so parity is met without a parameter on the Synchronisation Rule endpoints.

### Phase 6: Documentation, changelog and integration scenarios

- New page `docs/configuration/pausing-synchronisation.md` (added to `mkdocs.yml`), linked from Run Profiles, Schedules, Connected Systems, Operations, Connector Space and Activities pages; `docs/administration/troubleshooting-synchronisation.md` gains "nothing is running: check whether synchronisation is paused".
- Changelog: one ✨ entry.
- Integration: Scenario 006 (Scheduler) gains a pause step (pause, let a Schedule fire, assert it is `Skipped` and queued nothing, resume, assert the next fire runs); Scenario 007 (Clear Connected System Objects) gains the pause-and-clear path. Search `test/integration` for readers of `Get-JIMActivity -Operation`, Schedule Execution statuses and the execute endpoint's error status, and update any that a new value could affect.

## Success Criteria

- Every PRD acceptance criterion passes.
- With synchronisation on, every existing unit, database and integration test passes unchanged.
- While paused, no held task reaches `Processing`: verified by the dequeue tests and by Scenario 006.
- The Worker's dequeue cost is unchanged within noise (one primary-key read added per loop).

## Benefits

- **Safety:** a hold that covers every queuing path by construction, because there is only one.
- **Visibility:** the state is on every page, attributed and explained, and escalates when forgotten.
- **Architecture:** no new orchestration; the queue's existing serialisation does the sequencing. The hold policy is one tested table.
- **Auditability:** pauses, resumes and refusals are Activities in one Sync Runs filter, on every surface.

## Dependencies

- None blocking. Uses existing infrastructure: the notification relay, the Activity model, the Scheduler's not-run path.

## Risks & Mitigations

| Risk | Mitigation |
|---|---|
| A held task blocks an allowed one behind it, deadlocking the clear | The dequeue filters before choosing; a database test queues held tasks ahead of a clear and asserts the clear is taken |
| A Schedule execution held mid-way is failed by the Scheduler's safety net as stuck | Tests over `RecoverStuckExecutionsAsync`, `ConcludeIfNothingIsRunningAsync` and the stale-start check with a `Paused` execution |
| Refusal Activities from an hourly Schedule add noise over a long pause | One cancelled step Activity per step per fire, all in the Sync Runs filter and grouped under the Schedule Execution; the escalation keeps long pauses rare. Revisit with aggregation if it proves noisy |
| A new task type is added later and silently not held, or held | The policy test enumerates every `WorkerTask` subtype and fails until the new one is classified |
| The paused bar and the instance-name bar overlap content | One shared offset variable; runtime check with and without a service name, drawer open and closed |
| `IUiNotificationService` gains a member and breaks private test fakes | Five known fakes, updated in the same phase |
| Pause and queue are not atomic, so a sync slips in between | `PauseAndQueueAsync` runs both in one transaction; the Worker only sees the clear after commit, when the pause is already in force |

## Decisions

Settled in the PRD and on the canvas, recorded here for the implementer:

- Global only; per-Connected System is a follow-up.
- Two modes: Every Run Profile (default) and Synchronisation and Export only, which holds those run types rather than running synchronisation with its rules off.
- Queued runs always wait; administrators cancel them with the existing controls if they want them gone.
- No auto-resume; the bar escalates after the chosen threshold (default 8 hours).
- The control is the Service Health header indicator; the fixed bar carries Resume on every page.
- Pause and Resume Activities: target type `Synchronisation`, operations `Pause` and `Resume`, Sync Runs category.

Decided here, open for the user to overrule:

1. **Synchronisation Rule deletion is not held** (PRD Open Question 1). Deleting a rule is a configuration change the pause protects; holding it would block the very work a pause is for. Its recall runs as part of the deletion.
2. **The editor offers the pause on the first save in an editing session that changes flow, scope or matching** (PRD Open Question 2), not on every save and not on cosmetic edits such as the name or description. Confirm before Phase 5.

Clarifications made to the PRD from what the code showed (already applied there):

- **Schedule skips are recorded on the step's Activity and the Schedule Execution**, not "on the Schedule's Activity" (PRD Functional Requirement 4): a Schedule Execution has no Activity of its own.
- **A refused manual request is recorded as a completed Activity with warning status** of the request's own target type, and a refused Schedule step as a not-run step (PRD Functional Requirement 22).
- **`409` only for the new refusal**; the execute endpoint's existing refusals stay `400`.
