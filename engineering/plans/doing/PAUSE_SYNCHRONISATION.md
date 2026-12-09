# Pause Synchronisation

- **Status:** Doing (all six phases complete; final verification before the pull request outstanding)
- **Issue:** [#1619](https://github.com/TetronIO/JIM/issues/1619)
- **PRD:** [PRD_PAUSE_SYNCHRONISATION.md](../../prd/doing/PRD_PAUSE_SYNCHRONISATION.md)
- **Revised:** 2026-12-08, with the PRD. The earlier design held queued work until resume and needed the Worker to pass over held tasks; this one lets work under way finish, so the Worker's queue handling does not change. Object Matching Rule changes joined the pause offer the same day; that part waits for [#3145](https://github.com/TetronIO/JIM/issues/3145). #3145 merged on 2026-12-09, so nothing in the plan is blocked.

## Overview

Add a single, global synchronisation state: **on** or **paused**. While paused, JIM starts no synchronisation work on its own: Schedules do not run, and a run requested through the REST API or PowerShell is refused unless the request says to run while paused. Work already under way finishes. Administrators can still start Run Profiles and Schedules by hand in the portal. A status bar on every page shows administrators the state, who paused and why, and whether anything is still running.

The design leans on three facts about the code today:

1. **Every Worker Task is created through one method**, `TaskingServer.CreateWorkerTaskAsync`, which already refuses tasks by returning `WorkerTaskCreationResult.Failed`. Run requests from the portal, the REST API and PowerShell (through the API) all pass through it.
2. **Every Schedule run starts through one method**, `SchedulerServer.StartScheduleExecutionAsync`: the Scheduler service calls it for a due Schedule, and the portal and the REST API call it for "Run now". It creates every step's task up front, and later steps are released as earlier ones complete.
3. **The Worker runs what is in the queue.** Because a pause lets queued work finish, nothing about dequeuing has to change.

So the whole pause is two checks (one where a Schedule starts, one where a run is queued by hand), one skipped idle-time job, and the surfaces that show and control the state.

## Business Value

Administrators can follow their established way of making a risky change (stop the Schedules, wait for work to finish, tell each other, make the change, run things by hand, start the Schedules again) with one control instead of disabling each Schedule and guessing when the queue is empty. Other administrators and outside scripts cannot start runs mid-change by accident. A forgotten pause escalates instead of silently stopping provisioning.

## Technical Architecture

### Current state

- **Queuing.** `TaskingServer.CreateWorkerTaskAsync(WorkerTask)` is the only writer of Worker Task rows. It applies type-specific refusals (a disabled Run Profile, a Connected System being deleted), creates the task's Activity and persists the task. Callers for Run Profiles: `QueueRunProfileDialog`, `ConnectedSystemFullSynchronisationPreview`, `SynchronisationController.ExecuteRunProfileAsync`, and `SchedulerServer.BuildWorkerTask` for Schedule steps.
- **Schedules.** `Scheduler.cs` calls `SchedulerServer.StartDueSchedulesAsync` every cycle; each due Schedule goes to `StartScheduleExecutionAsync`, then `TryAdvanceNextRunTimeAsync`. "Run now" reaches the same method from `OperationsSchedulesTab.HandleRunNowAsync` and `SchedulesController` (`Start-JIMSchedule`). A started execution's step tasks exist as `WaitingForPreviousStep` and are released by `ConcludeStepGroupAsync`; no further queuing decision is made for them. A Schedule Execution has no Activity of its own; its state is on the `ScheduleExecution` row, and each step has an Activity.
- **Idle-time work.** `Worker.PerformIdleTickAsync` runs `PerformHousekeepingAsync` inline, at most once a minute: it deletes Metaverse Objects whose deletion grace period has expired (the Scheduled Metaverse Object Deletion Activity) and stages the resulting recalls. Password Synchronisation and Exchange delivery run in their own service loops.
- **Global state.** `ServiceSettings` is an unaudited single-row table of bootstrap state; `ServiceSetting` rows are audited key/value settings. Neither fits a state with several fields that change together and a history.
- **Real-time.** PostgreSQL triggers `pg_notify` on channels in `Constants.NotificationChannels`; `NotificationListenerService` fans them out to `IUiNotificationService` events in the Web. Subscribers treat a notification as a hint and re-read. Worker Task changes already notify.
- **The instance-name bar.** `MainLayout` renders `.jim-instance-bar` (fixed, 28px, `--jim-instance-bar-height`) when the `ServiceName` setting is set, and offsets the drawer and the content by that height. The name is read once at layout initialisation.
- **Activities.** Target types roll up into quick-filter categories (`ActivityTargetTypeCategories`, guarded by `GetCategory_EveryTargetType_IsCategorised`). Both enums are persisted by ordinal (append only) and translated in `EnumText.resx` (guarded by `EveryEnumWithAnyValueTranslated_HasEveryValueTranslated`). Authentication failures are already aggregated per window onto one Activity (`AggregationWindowStart`, `AttemptCount`).
- **Rule editor previews.** `SyncRulePreviewBaseline` already knows when an edit affects live data: `AttributeFlowEdited`, `ScopeEdited`, `DestructiveTogglesEdited`, `BehaviourEdited`. It has no matching kind.
- **Object Matching Rules.** In Simple mode they are edited on the Connected System's Matching tab (`ConnectedSystemObjectMatchingTab`), which saves each change as it is made and has no Save button; the Simple/Advanced switch has its own confirmation dialog. In Advanced mode they are edited on the rule's Matching tab (`SyncRuleMatchingTab`) and saved with Update. [#3145](https://github.com/TetronIO/JIM/issues/3145) stages the Simple mode changes behind a Save button and adds a matching preview, and so a matching kind, to the rule editor.

### Proposed design

#### State: a `SynchronisationPause` row that exists only while paused

A new table holding at most one row:

| Column | Notes |
|---|---|
| `Id` | Fixed value (1) as the primary key, so a second concurrent pause fails on the key and is reported as "already paused by …" |
| `PausedAt` | UTC |
| `PausedByType`, `PausedById`, `PausedByName` | The initiator triad, as Activities record it |
| `Reason` | Required, length-limited |
| `WarnAfter` | Nullable `TimeSpan`; null means never |
| `PauseActivityId` | The pause Activity, for the bar's Details link and the resume Activity |
| `SkippedScheduleRuns` | Incremented for each Schedule skipped |
| `RunsStartedByAdministrators` | Incremented for each run started while paused |

**On** is the absence of the row. Pausing inserts it, resuming deletes it, and the history lives in Activities. Concurrent pauses and resumes are race-safe on the key, and "is it paused?" is a primary-key read. A `pg_notify` trigger on insert, update and delete (`jim_synchronisation_state_change`) tells the Web to refresh the bar; an update is a counter moving, which the bar also shows.

The factory reset removes the row, so a reset returns synchronisation to on. The table goes into `DeletePathForeignKeyCoverageTests`' reset surface.

#### What counts as synchronisation work

One classification in JIM.Models, `SynchronisationWork.Includes(WorkerTask)`, answers "is this run part of what the bar counts as under way?": Run Profile executions, Temporal Scope Reconciliation, the two recall tasks (`RecallExportMappingValuesWorkerTask`, `DeleteSyncRuleWorkerTask`), Connector Space clears, Connected System deletion and schema refresh removal. Previews, auxiliary class discovery, history retention clean-up and example data are not: they change no synchronisation data, so they do not make it unsafe to start a change. A table-driven test enumerates every `WorkerTask` subtype and fails until a new one is classified. (PRD Open Question 2.)

**Runs under way** is the count of Worker Tasks of those types in any status (`Queued`, `Processing`, `WaitingForPreviousStep`, `CancellationRequested`). **Nothing is running** is a count of zero. One query serves the state endpoint, the bar and the rule editor's panel.

#### Check 1: where a Schedule starts

`StartScheduleExecutionAsync` gains a `runWhilePaused` argument, and reads the pause first.

- **Scheduler-initiated** (`StartDueSchedulesAsync`, initiator System): never runs while paused. The Schedule is recorded as skipped: a `ScheduleExecution` row with a new status `Skipped` (appended) and an error message naming who paused and why, with no step tasks; `SkippedScheduleRuns` is incremented; `TryAdvanceNextRunTimeAsync` runs as it does today. The Schedule's history then shows each skipped run.
- **Run now** from the portal or the REST API: refused while paused unless `runWhilePaused` is true; with it, the execution starts as normal and is marked as started during the pause (below).

An execution already started when the pause is applied is untouched: its remaining step tasks already exist and are released as its steps complete, which is the "finishes all its steps" behaviour the PRD asks for. `ScheduleExecutionStatus.Paused` stays unused.

#### Check 2: where a run is queued by hand

`WorkerTask` gains a transient (unmapped) `RunWhilePaused` flag, like `DeleteSyncRuleWorkerTask.ChangeReason`; it sits on the base class so that every step of a Schedule run started while paused can be marked, whatever its type. In `CreateWorkerTaskAsync`, a `SynchronisationWorkerTask` that is not a Schedule step (no `ScheduleExecutionId`) is refused while paused unless the flag is set:

- `WorkerTaskCreationResult.Failed(message)` with a new `Refusal = WorkerTaskRefusal.SynchronisationPaused`, so callers can tell this refusal apart without parsing text;
- the message is localised and names who paused and why.

Schedule step tasks are never refused here: whether the Schedule may run was decided when it started. No other task type is checked, so Delete All Objects, deletions, recalls, schema refreshes and previews queue as they do today (PRD Functional Requirement 9).

A run that starts while paused records that on its Activity and increments `RunsStartedByAdministrators`. The record is three columns of its own on the Activity (who paused, why, and the id of the pause Activity), following the columns that record a cited preview: an Activity's message is the Worker's progress line and is cleared when the run ends, so a message detail set at queue time would not survive the run.

**Refusals are recorded once, with a count.** A refused request records an Activity with target type `Synchronisation` and a new operation, `RefuseRun`, with warning status, aggregated per pause, initiator and target using the existing `AggregationWindowStart` / `AttemptCount` fields (the window is the pause's `PausedAt`), so an outside scheduler retrying every few minutes produces one row. It names the Run Profile or Schedule but is never recorded under the request's own target type: readers of run history (the last completed Full Synchronisation, for one) treat every completed Run Profile execution Activity as a run that happened, and a refusal recorded that way would be read as one. Only a request someone made is recorded as a refusal: a Schedule that falls due while paused is a skipped Schedule Execution and nothing else, including when the pause lands between the Scheduler's read and the start. No unique index backs the refusal row, as with the failed-authentication summary it is modelled on, so two first refusals arriving at the same instant for the same pause, initiator and target can leave two rows that are then both counted; that costs a duplicate line in the Activity list and was judged not worth an index and conflict handling on the Activities table.

#### Idle-time deletion

`Worker.PerformHousekeepingAsync` returns early while paused, before reading the eligible Metaverse Objects. Password Synchronisation and Exchange delivery loops are untouched.

#### Pausing and resuming: `SynchronisationStateServer`

A new server on `JimApplication` (`jim.SynchronisationState`):

- `GetAsync()`: on, or the pause (initiator, reason, when, threshold, whether the threshold has passed, counters), plus runs under way and, when on, what is running and the next due Schedule (both already available from `SystemHealth` and `Scheduler.GetNextDueScheduleAsync`).
- `PauseAsync(reason, warnAfter, initiator)`: validates the reason, inserts the row, records the pause Activity (target type `Synchronisation`, operation `Pause`). Refuses if already paused, naming who paused.
- `ResumeAsync(note, initiator)`: deletes the row, records the resume Activity (operation `Resume`: the note, how long it was paused, Schedule runs skipped, runs started by administrators). Refuses if not paused.
- `PauseAndQueueAsync(reason, workerTask, initiator)`: pauses and queues a task in one database transaction, for Delete All Objects. If the task is refused, the pause is rolled back too.

Overloads take a `MetaverseObject` or an `ApiKey`, following `ActivityServer`'s initiator conventions.

#### Activities

- `ActivityTargetType.Synchronisation` (appended), in the Sync Runs category.
- `ActivityTargetOperationType.Pause`, `Resume` and `RefuseRun` (appended).
- `EnumText` keys for all three and for `ScheduleExecutionStatus.Skipped`, with French and German.
- Portal: a target icon (`PauseCircle`) where `ActivityDetail`, `OperationsCompletedSection` and `ActivityTargetChip` switch on target type; `Synchronisation` added to the hand-listed Type filter in `ActivityList`; a display mapping for the `Skipped` Schedule status.
- Message keys in `ActivityMessages.resx` (paused, resumed, refused because paused, started while paused), added to `PublishedMessageKeys.txt`.

#### REST API

A new controller, `SynchronisationStateController`, at `api/v1/synchronisation-state`, Administrator only:

| Method and route | Purpose |
|---|---|
| `GET /` | The current state (`SynchronisationStateDto`), including runs under way |
| `POST /pause` | Pause (`PauseSynchronisationRequest`: `reason`, `warnAfter`); `409` if already paused |
| `POST /resume` | Resume (`ResumeSynchronisationRequest`: `note`); `409` if not paused |

The run endpoints (`.../run-profiles/{id}/execute` and the Schedule run endpoint) gain an optional `runWhilePaused` query parameter, default false. Refused because of the pause, they answer `409 Conflict` with a new error code, `SYNCHRONISATION_PAUSED`. Today a refused execute answers `400`; only this new refusal gets `409`, so existing behaviour is unchanged.

`POST .../connected-systems/{id}/clear` gains optional `pauseSynchronisation` and `pauseReason` query parameters.

#### PowerShell

- `Get-JIMSynchronisationState`, `Suspend-JIMSynchronisation` (`-Reason`, `-WarnAfter`; `SupportsShouldProcess` with `-Force`, through `Confirm-JIMAction`) and `Resume-JIMSynchronisation` (`-Note`), in `Public/Synchronisation/`.
- `Start-JIMRunProfile` and `Start-JIMSchedule` gain `-RunWhilePaused`.
- `Clear-JIMConnectedSystem` gains `-PauseSynchronisation` and `-PauseReason`.
- `Get-JIMActivity` gains `-TargetType` (a `ValidateSet` of the target types) and adds `Pause` and `Resume` to `-Operation`'s `ValidateSet`. That set is already a stale subset of the enum; it is brought up to date in the same change.

#### Portal

- **Status bar** (`Shared/SynchronisationStatusBar.razor`). `MainLayout` renders it in place of the instance-name `div`:
  - for an administrator, always: the instance name where set, then the state as in the PRD (on, paused and finishing, paused and nothing running, escalated), with Pause or Resume;
  - for anyone else, the instance name only, and nothing when no name is set, exactly as today.
  The layout's offset (`--jim-instance-bar-height`, the drawer's `top` and `height`, the drawer container's `padding-top`) is applied whenever the bar renders, which for an administrator is now always; the variable is renamed to match and raised to fit a button. The two fixed panels that ignore the bar today (`.jim-log-panel`, `.jim-activity-panel`) take the same offset.
  It subscribes to a new `IUiNotificationService.SynchronisationStateChanged` event and to the existing `WorkerTaskChanged` (for runs under way), and falls back to a 15-second poll, as `ServiceHealthBanner` does. The on state's "running now" and "next Schedule" come from the same reads the Operations page already makes.
- **Pause and Resume dialogs**, built on `<SectionStack>`, one filled button each.
- **Queue Run Profile dialog and Run now.** Each reads the state. While paused: for the administrator who paused, an information alert and the normal button; for anyone else (or a pause made by an API key), a warning alert naming who paused and why, and a "Queue while paused" button in the alert's colour. Both set `RunWhilePaused`.
- **Schedules tab**: a "Paused globally" chip on enabled Schedules; next run shown as skipped; the `Skipped` status in each Schedule's history.
- **Delete All Objects**: the pause offer with a prefilled reason, calling `PauseAndQueueAsync`; a line saying the delete starts when work under way finishes, when there is any.
- **The pause panel** (`Shared/PauseSynchronisationPanel.razor`), one component used wherever a change that affects live data is saved. Its host tells it whether there is such a change pending and what to prefill as the reason; it reads the state itself:
  - on: when the change takes effect, when a synchronisation is currently scheduled ("No synchronisation is currently scheduled" where none is), and a Pause Synchronisation button that opens the Pause dialog with the reason prefilled;
  - paused, runs under way: a warning naming the next run;
  - paused, nothing running: an information alert.
  It also exposes the runs under way, so a host can ask for confirmation before saving (one shared dialog, "Runs are still finishing": the runs that will use the change, Save anyway, Keep editing).
- **Synchronisation Rule editor**: the panel above Update, shown when `SyncRulePreviewBaseline` reports a live-data edit or when paused; Update asks for the confirmation while runs are under way.
- **Object Matching Rules** (after [#3145](https://github.com/TetronIO/JIM/issues/3145)):
  - the rule editor's panel also shows for a matching edit, through the matching kind #3145 adds to `SyncRulePreviewBaseline`;
  - the Connected System's Matching tab shows the panel above the Save button #3145 adds, when changes are staged or when paused, with the same confirmation on Save;
  - the Simple/Advanced switch's confirmation dialog shows the panel above its buttons, with the same confirmation on Switch.
- **Delete rule dialog** (`ContributedValuesChoiceDialog`, rule deletion only): the optional, unticked pause box with a prefilled reason, shown when synchronisation is on.

`engineering/DESIGN.md` gains the status bar: what it carries, its states and colours, who sees what, and that it is the one fixed page-level bar.

## Implementation Phases

Each phase is test-first where it carries logic, builds and passes on its own, and lands as one layer of a stacked PR in this order. With no pause row, every new check is a no-op, so each phase is safe to ship before the next.

### Phase 1: Model and persistence ✅

- `SynchronisationPause` entity, `WorkerTaskRefusal`, the appended enum members, the category mapping, `EnumText` entries with translations.
- Migration for the table and its `pg_notify` trigger; channel constant.
- `SynchronisationWork` classification with its table-driven test.
- Repository methods (get, insert, delete, increment counters, count runs under way) with `RequiresPostgres` round-trip tests, including the concurrent-insert refusal.
- Factory reset removes the row; `DeletePathForeignKeyCoverageTests` updated.

### Phase 2: Server, the two checks and idle-time deletion ✅

- `SynchronisationStateServer` (get, pause, resume, pause-and-queue) with Activities.
- Check 1 in `StartScheduleExecutionAsync` and `StartDueSchedulesAsync`: skipped runs recorded, next run time advanced, Run now refused without the option and allowed with it. Tests include a Schedule mid-run when the pause is applied completing every step.
- Check 2 in `CreateWorkerTaskAsync`: refused without the flag, allowed with it, never applied to Schedule steps or other task types; the aggregated refusal Activity; the "started while paused" mark.
- `Worker.PerformHousekeepingAsync` returns early while paused.

### Phase 3: REST API and PowerShell ✅

- `SynchronisationStateController` and DTOs; `runWhilePaused` and `409` on the run endpoints; `pauseSynchronisation` on clear. Controller tests; OpenAPI generation run locally to catch route problems.
- The three cmdlets, `-RunWhilePaused`, `Clear-JIMConnectedSystem -PauseSynchronisation`, `Get-JIMActivity -TargetType` and the `-Operation` set, with Pester tests and manifest entries.
- `docs/api/index.md` resource group row; `docs/powershell/` pages regenerated.

### Phase 4: Status bar, dialogs and run confirmations ✅

- `SynchronisationStateChanged` on `IUiNotificationService` and in `NotificationListenerService`; the five test fakes that implement the interface updated.
- The status bar in `MainLayout`, the Pause and Resume dialogs, the Queue Run Profile and Run now confirmations, the Schedules tab chip and `Skipped` status, the Activities list and detail changes.
- bUnit tests for the logic: which state the bar shows; an administrator sees the control and a non-administrator the name only; escalation at the threshold; the two forms of the run confirmation, by who paused. Operations demo data was left without a paused state: the bar lives in the layout, outside the Operations page's demo mode, and the Schedules tab's chip and caption are covered by its own tests.
- Localisation for every string (French, German, and en-US where spelling differs).
- `DESIGN.md`. Convention tests (button emphasis, alert buttons, vertical spacing at zero for new files) pass without exemptions.
- Runtime verification, done in a browser against the full stack: the bar on several pages, with and without an instance name, light and dark, at 820px and 1500px; pause, queue a run as the pauser and watch the bar read "Finishing 1 run" and then "Nothing is running"; the Schedules tab, a skipped Schedule Execution and the Activity pages; another principal's pause (an API key) on the Queue Run Profile and Run now confirmations; the escalated bar; a non-administrator; resume. A Schedule caught mid-run was not reproduced by hand (the built-in Schedules finish in under a second); the bar's wording for it is covered by its component tests.

### Phase 5: Offers at the point of action ✅

- Delete All Objects: the offer and `PauseAndQueueAsync`.
- The pause panel in its three states, and the shared save confirmation.
- Synchronisation Rule editor: the panel and the confirm-on-save while runs are under way.
- Delete rule dialog: the optional pause box.
- bUnit tests for the panel's states and for the save confirmation appearing only while runs are under way.
- **Object Matching Rules, once [#3145](https://github.com/TetronIO/JIM/issues/3145) has merged:** the matching kind in the rule editor, the Connected System's Matching tab and the mode-switch dialog, each with a bUnit test that the panel shows and that saving while runs are under way asks first. This is the only part of the plan that waits for #3145; if it has not merged when the rest of this phase is ready, it becomes the last layer of the stack.
- As built: the two destructive dialogs share `Shared/PauseSynchronisationOffer.razor` and `PauseOfferChoice`; the bar and the panel read the state through one `SynchronisationStateSnapshot`; a run under way now says whether it is being executed and how far it has got. The Delete All Objects page is too heavy to render in a component test, so its decision is tested in `PauseOfferChoice` and its wiring was checked in a browser.
- Runtime verification, done in a browser against the full stack, in all three states (on; paused with nothing running; paused with two runs held in the queue by stopping the Worker): the panel in the rule editor, on the Matching tab and in the mode-switch dialog; the Pause dialog opening with each prefilled reason; Update, Save Changes and Switch Mode each asking "Runs are still finishing" and Keep editing leaving everything unsaved; the Delete All Objects and delete-rule offers, ticked and unticked, and their absence while paused. A run being executed (the "Running" row and its percentage) was not caught by hand; the server tests cover it.

### Phase 6: Documentation, changelog and integration scenarios ✅

- New page `docs/configuration/pausing-synchronisation.md` (added to `mkdocs.yml`), linked from the pages the PRD lists.
- Changelog: one ✨ entry.
- Integration: Scenario 006 (Scheduler) gains a pause step (pause, let a Schedule fall due, assert it is `Skipped` and started nothing, run a Run Profile with `-RunWhilePaused`, assert one without it is refused, resume, assert the next Schedule runs). Scenario 007 (Clear Connected System Objects) gains the pause-and-clear path followed by a Full Import while paused. Search `test/integration` for readers of `Get-JIMActivity -Operation`, Schedule Execution statuses and the execute endpoint's error status, and update any that a new value could affect.

## Success Criteria

- Every PRD acceptance criterion passes.
- With synchronisation on, every existing unit, database and integration test passes unchanged.
- While paused, no Schedule starts and no unflagged run is queued: verified by the Phase 2 tests and by Scenario 006.
- The Worker's dequeue path is unchanged.

## Benefits

- **Fits how administrators work:** stop, wait, change, run by hand, resume, with one control.
- **Safety:** the two checks sit where every Schedule starts and every hand-queued run is created, so no path bypasses them; outside schedulers are held unless they opt in.
- **Visibility:** the state, and whether it is yet safe to start, is on every page for every administrator.
- **Simplicity:** no held queue, no new Worker behaviour, no second mode.
- **Auditability:** pauses, resumes, runs started by hand and refusals are all recorded, in one Sync Runs filter.

## Dependencies

- [#3145](https://github.com/TetronIO/JIM/issues/3145) (a Save button for Object Matching Rules on the Connected System's Matching tab, and a matching preview in the rule editor) blocks the matching part of Phase 5, and so blocks closing the issue; it is recorded as a blocked-by link on #1619. Phases 1 to 4, and the rest of Phase 5, do not depend on it and can start now.
- Otherwise uses existing infrastructure: the notification relay, the Activity model and its aggregation fields, the rule editor's preview baseline.

## Risks & Mitigations

| Risk | Mitigation |
|---|---|
| A long Schedule keeps the service "finishing" for hours after a pause | The bar says what is finishing and how much is left; the administrator can cancel the Schedule Execution or a queued run with the existing controls |
| A change saved while runs are still finishing is used by them | The pause panel warns and asks for confirmation in the rule editor, on the Matching tab and in the mode-switch dialog; the bar shows "Finishing" on every page. Other configuration pages rely on the bar; revisit if that proves too weak |
| #3145 changes shape while this is built (a different staging model, or no matching kind on the baseline) | The panel takes "a change is pending" from its host and knows nothing about matching, so only the three small host changes depend on #3145's final shape; they are written after it merges |
| The portal confirmation is skipped by a habit of clicking through | The pauser gets no confirmation at all, so the confirmation is rare and means something; every run started while paused is marked on its Activity and counted on resume |
| An outside scheduler floods Activities with refusals during a long pause | Refusals are aggregated per pause, initiator and target onto one Activity with a count |
| The always-visible bar takes height from every page and is tuned out | Neutral and quiet while on, coloured only when paused; it replaces the instance-name bar and adds no second bar |
| Fixed panels and the reconnect overlay sit under or over the bar wrongly once it is always present | The offset is applied in one place and the two fixed panels take it; checked at runtime in both drawer states |
| `IUiNotificationService` gains a member and breaks private test fakes | Five known fakes, updated in the same phase |
| Pause and queue are not atomic for Delete All Objects | `PauseAndQueueAsync` runs both in one transaction |
| A new Worker Task type is added later and miscounted as (or as not) work under way | The classification test enumerates every `WorkerTask` subtype and fails until the new one is classified |

## Decisions

Settled with the PRD:

- Global only; per-Connected System is a follow-up.
- One pause, not two modes: it stops what JIM starts on its own and what automation starts without opting in; administrators can still start runs in the portal.
- Work under way finishes, including the remaining steps of a Schedule that is mid-run. Nothing is held for resume.
- The pauser starts runs without confirmation; other administrators confirm.
- No auto-resume; the bar escalates after the chosen threshold (default 8 hours).
- The status bar is always visible to administrators and replaces the instance-name bar; non-administrators see the name only.
- The rule editor offers the pause for Attribute Flow, scope, deprovisioning and behaviour edits, with a button that pauses without saving; saving while runs are finishing warns and confirms.
- Object Matching Rule changes get the same panel and confirmation, as part of this issue; [#3145](https://github.com/TetronIO/JIM/issues/3145) lands first to give them a save step.
- Deleting a Synchronisation Rule, and the recall of its values, runs as normal while paused.
- JIM's own background Metaverse Object deletion stops while paused; Password Synchronisation and Exchange delivery do not.
- Pause and Resume Activities: target type `Synchronisation`, operations `Pause` and `Resume`, Sync Runs category.
- Every Schedule is skipped while paused, the built-in ones included (Temporal Scope Reconciliation, History Retention Cleanup). One rule is simpler to explain than a list of exceptions, and both catch up on their next run after resume.
- Only work that changes synchronisation data counts as "runs under way"; a running preview does not hold the bar at "finishing".
- A skipped Schedule run is a `ScheduleExecution` row with a new `Skipped` status, so it appears in that Schedule's history, not a silent non-event.

Decided here, open for the user to overrule:

1. **The Simple/Advanced switch gets the panel, not a tick box.** Its dialog applies the change at once, like the delete-rule dialog, but a mode switch changes how every object of that Connected System is matched, so it gets the fuller treatment: the Pause button that does not switch, the "runs are still finishing" warning, and the confirmation.
2. **The panel is one shared component**, not one per page, so the rule editor, the Matching tab and the mode-switch dialog cannot drift apart in wording or behaviour.
