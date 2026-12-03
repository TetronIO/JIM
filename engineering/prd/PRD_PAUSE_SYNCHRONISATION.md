# Pause Synchronisation

- **Status:** Planned
- **Created:** 2026-12-03
- **Author:** Jay
- **Issue:** [#1619](https://github.com/TetronIO/JIM/issues/1619)
- **Plan:** [PAUSE_SYNCHRONISATION.md](../plans/PAUSE_SYNCHRONISATION.md)
- **UI mock-ups:** [Pause Synchronisation (#1619) UI options](https://claude.ai/artifact/HKyKvUdWnHno8hhAmBdC9b) (canvas; the decisions below are the ones settled there)

## Problem Statement

Many administrative changes are unsafe while synchronisation can run: editing Synchronisation Rules, changing attribute precedence, reconfiguring a Connector, clearing a Connector Space. Today a Schedule can fire in the middle of such a change, or another administrator can start a Run Profile, and the half-finished configuration is evaluated against live objects. The consequences reach Connected Systems: joins against a half-empty Connector Space, attribute values recalled, objects provisioned or deprovisioned from a configuration nobody meant to apply yet.

There is no way to hold synchronisation across the whole service, and no way for other administrators to see that someone is in the middle of something. The only workaround is to disable every Schedule one by one and hope nobody queues a Run Profile by hand, which is slow, invisible to everyone else, and easy to forget to undo.

Traditional ILM solutions offered a partial equivalent, and its failure was discoverability: administrators learnt to use it only after something went wrong. JIM should make the hold a first-class, visible state that the dangerous actions themselves offer.

A second need sits beside this one: initialising a deployment, or onboarding a new Connected System, by importing everything first and inspecting the staged data before anything joins, projects, flows or exports. Pause covers that with a second mode that lets imports keep running.

## Goals

- An administrator can pause synchronisation for the whole service, with a reason, from the portal, the REST API and PowerShell, and resume it from all three.
- While paused, nothing new is queued: Schedules skip their steps, and manual Run Profile requests from every surface are refused with a message naming who paused and why. Verified by a Schedule firing during a pause and queuing nothing, and by a refused request on each surface.
- Runs in progress when the pause is applied finish normally, and Pending Exports are never left half-applied by the pause.
- Every administrator, on every portal page, can see that synchronisation is paused, by whom, since when and why.
- A pause left on is impossible to miss: after a configurable time the bar escalates, and JIM never resumes on its own.
- Pausing, resuming and every refusal are audited as Activities with initiator attribution.
- A pause offered at the point of a dangerous action (Delete All Objects) applies before the action, and the action runs as soon as any in-flight run finishes, with nothing starting in between.

## Non-Goals

- **Per-Connected System pause.** The pause is global. Holding one Connected System while the others keep synchronising (the onboarding case) is a follow-up; disabling a Schedule already covers part of it.
- **Automatic resume.** A pause has no expiry. It escalates; it never lifts itself.
- **Aborting work.** Pause stops new work from starting. It never cancels a run in progress; an administrator who needs that cancels the run separately, as today.
- **Running synchronisation with its rules switched off.** The "Synchronisation and Export only" mode holds those Run Profile types entirely; it does not run them with Synchronisation Rule evaluation disabled (see Functional Requirement 3).
- **Bulk enable or disable of Synchronisation Rules.** `SyncRule.Enabled` stays a per-rule setting; Pause sits over it and never rewrites it.
- **A new role.** JIM has one built-in Role, Administrator, and it may pause and resume.

## User Stories

1. As an administrator about to rework attribute precedence, I want to pause synchronisation with a reason, so that no Schedule or colleague runs a sync against my half-finished change.
2. As an administrator clearing a Connector Space, I want the Delete All Objects dialog to offer to pause synchronisation, so that nothing synchronises against a half-empty Connector Space while I re-import.
3. As an administrator signing in while a colleague is mid-change, I want every page to tell me synchronisation is paused, by whom and why, so that I don't queue a run or resume it without talking to them.
4. As an administrator initialising a new deployment, I want imports to keep running while synchronisation and exports are held, so that I can stage and inspect every Connector Space before anything joins, projects or exports.
5. As an operator automating maintenance, I want to pause, check and resume synchronisation from PowerShell and the REST API, so that my change scripts can hold synchronisation safely.
6. As an administrator who forgot to resume, I want the portal to make that obvious after a while, so that a forgotten pause does not silently stop provisioning for days.

## Requirements

### Functional Requirements

**State**

1. JIM holds a single, global synchronisation state: **on** or **paused**. While paused it records who paused it (a user or an API key), when, the reason (required, free text), the mode (Functional Requirement 3) and the warning threshold (Functional Requirement 13).
2. The state survives restarts of every service. It is read by the Web, the Worker and the Scheduler; none of them caches it beyond a short poll.
3. A pause has one of two modes:
   - **Every Run Profile**: imports, synchronisations and exports are all held.
   - **Synchronisation and Export only**: Full Import and Delta Import Run Profiles run as normal; Full Synchronisation, Delta Synchronisation and Export Run Profiles are held. No Synchronisation Rule is evaluated because no synchronisation runs, so a held rule can never be read as an object leaving scope.

**What a pause holds**

4. While paused, nothing that the mode holds is queued:
   - The Scheduler skips each step it would have queued, records the skip on that step's Activity and on the Schedule Execution with the reason (paused by whom, and why), and carries on to its next run time as normal. (A Schedule Execution has no Activity of its own; its steps do.)
   - A request to queue a held Run Profile, from the portal, the REST API or PowerShell, is refused with a message naming who paused synchronisation and why. The REST API answers `409 Conflict` with that message.
5. Runs already in progress when the pause is applied finish normally, including every step of a parallel Schedule batch already started.
6. Runs already queued (not started) when the pause is applied stay queued and do not start; they start, in queue order, when synchronisation is resumed. The pause offers no choice here: an administrator who wants them gone cancels them after pausing, with the existing Cancel on each queued run (portal) or `Stop-JIMWorkerTask` (PowerShell).
7. The Worker's dequeue passes over held tasks while paused and takes the next task that is allowed, so an allowed task (Functional Requirement 8) is never stuck behind a held one.
8. The pause holds Run Profile execution (`SynchronisationWorkerTask`) and the background tasks that change synchronisation state on their own (Temporal Scope Reconciliation, Recall Export Mapping Values). Maintenance tasks are not held: Delete All Objects (Connector Space clear), Connected System deletion, Synchronisation Rule deletion, schema refresh removals, configuration change previews, auxiliary class discovery, history retention clean-up and example data. These are the work a pause exists to make safe. The final list is confirmed in the implementation plan, task type by task type.

**Pausing and resuming in the portal**

9. The Operations page's Service Health header shows a synchronisation indicator beside "Updated live", visible whether the panel is collapsed or expanded:
   - **On**: "Synchronisation on", neutral, with a menu holding "Pause Synchronisation…".
   - **Paused**: "Synchronisation paused", amber, with a menu holding "Resume Synchronisation…".
   The Service Health cards themselves are unchanged.
10. "Pause Synchronisation…" opens the Pause Synchronisation dialog: a short explanation (including that queued runs wait until resumed); Reason (required); What to hold (Every Run Profile, the default, or Synchronisation and Export only); Warn if it is still paused after (8 hours, 24 hours, 3 days, Never; default 8 hours). Confirming pauses at once.
11. "Resume Synchronisation…" (from the indicator or the bar) opens the Resume Synchronisation dialog: who paused it (linked to their Metaverse Object), since when, the reason, what was skipped while paused, what starts on resume, and an optional note. Confirming resumes at once.

**Telling every administrator**

12. While paused, a fixed bar spans the top of every portal page for every signed-in administrator, below the instance-name bar where one is configured. It uses the portal's warning alert colours and reads, on one line: "Synchronisation paused by *name*, *time ago*: *reason*. Nothing is being queued." with a Details link (to Operations) and a Resume button. The name links to the pausing administrator's Metaverse Object (or names the API key). In the Synchronisation and Export only mode the wording says imports continue.
13. Once the pause has lasted longer than its warning threshold, the bar switches to the portal's error alert colours and leads with the duration ("Synchronisation paused for 26 hours by …"), adding how many Schedule steps have been skipped. JIM never resumes on its own.

**Run controls while paused**

14. Queue Run Profile (Operations and the Connected System page) is disabled while every Run Profile is held, and its dialog explains why, naming the pausing administrator. In the Synchronisation and Export only mode the dialog allows import Run Profiles and refuses the others with the same explanation.
15. The Operations Activity tab lists runs left queued at the pause under "Queued before the pause", marked Waiting.
16. The Schedules tab keeps each Schedule's own Enabled state, adds a "Paused globally" chip to enabled Schedules, shows their next run as skipped while paused, and disables Run now.

**Offered at the point of action**

17. The Delete All Objects dialog offers "Pause synchronisation until I resume it" (checked by default) with a reason prefilled from the action. Confirming applies the pause and queues the clear in one operation, so nothing can be queued in between. When a run is in progress, the dialog says the delete starts as soon as it finishes. If the clear fails or is cancelled, the pause stays.
18. The Synchronisation Rule editor offers the same pause when saving a change. (Exact trigger points are settled in the implementation plan.)

**REST API and PowerShell**

19. The REST API exposes the state (`GET`), pausing with a reason, mode and warning threshold, and resuming with an optional note. Exact routes follow the API conventions in `src/CLAUDE.md` and are settled in the implementation plan.
20. PowerShell gains `Get-JIMSynchronisationState`, `Suspend-JIMSynchronisation` (`-Reason`, `-Mode`, `-WarnAfter`) and `Resume-JIMSynchronisation` (`-Note`), with names confirmed against the module's conventions. `Start-JIMRunProfile` surfaces the refusal message while paused.

**Audit**

21. Pausing and resuming each record an Activity with the initiator (user or API key). The pause Activity carries the reason, mode and warning threshold; the resume Activity carries the note, how long it was paused, and how many Schedule steps were skipped.
22. Every refusal of a held request is recorded naming the pause: a refused manual request as a completed Activity with warning status, a skipped Schedule step as a step that was not run.
23. Pause and resume Activities are filterable as synchronisation state changes:
    - a new Activity target type, **Synchronisation**, for the service's synchronisation state (it is not an existing object, so it reuses neither System nor Service Setting);
    - two new Activity operations, **Pause** and **Resume**, rather than Update, so either can be filtered on its own and the list reads "Paused Synchronisation" / "Resumed Synchronisation";
    - the new target type sits in the **Sync Runs** category, so one quick-filter shows the whole story in order: runs, the pause, refused requests, the resume, runs again. It is not Configuration (a pause is not a configuration object with change history) and not System (where it would sit among housekeeping);
    - retention is the general history period, like other Sync Runs Activities.
24. `Get-JIMActivity` gains a `-TargetType` parameter, matching the REST API's existing `targetType` filter, so a script can ask for every synchronisation state change (`Get-JIMActivity -TargetType Synchronisation`) or just the pauses (`-Operation Pause`).

### Non-Functional Requirements

- **Integrity first.** The pause must never leave Pending Exports half-applied, never cause a held Synchronisation Rule to be read as an object leaving scope, and never be lost by a service restart. A failure to read the state fails closed for queuing (nothing new is queued) and is logged.
- **Responsiveness.** A pause takes effect for new queue requests at once, and for the Scheduler and Worker within one poll cycle (a few seconds).
- **Accessibility.** The bar and indicator are announced to screen readers (`role="status"`, `role="alert"` once escalated) and meet WCAG AA contrast in every theme.
- **Localisation.** Every new portal string ships in every language in `UiLanguages`.

## Examples and Scenarios

### Scenario 1: Pause before reworking precedence

**Given**: synchronisation is on, an HR System Delta Import is running and three Run Profiles are queued.
**When**: an administrator pauses with the reason "Reworking attribute precedence for the HR import", Every Run Profile.
**Then**: the Delta Import finishes; the three queued runs stay queued and show as Waiting; the next Schedule fires and queues nothing, recording a skipped step; every administrator sees the bar; a pause Activity records the reason.

### Scenario 2: Delete All Objects with the pause

**Given**: synchronisation is on and an Active Directory Export is running.
**When**: an administrator deletes all objects in the HR System Connector Space with "Pause synchronisation until I resume it" checked.
**Then**: the pause applies and the clear is queued in one operation; the Export finishes; the clear runs next, passing over any runs left queued from before; nothing else starts until someone resumes.

### Scenario 3: Staging a new deployment

**Given**: a new deployment with every Connected System configured.
**When**: the administrator pauses with Synchronisation and Export only, then runs Full Import on every Connected System.
**Then**: the imports run and populate each Connector Space; no synchronisation or export runs; queuing a Full Synchronisation is refused with the pause's reason; resuming lets synchronisation start.

### Scenario 4: A forgotten pause

**Given**: a pause applied 26 hours ago with an 8-hour warning threshold.
**When**: any administrator opens any portal page.
**Then**: the bar is in the error colours and reads "Synchronisation paused for 26 hours by …", with the count of skipped Schedule steps. Synchronisation stays paused until someone resumes it.

### Scenario 5: Automation

```powershell
Suspend-JIMSynchronisation -Reason 'Quarterly schema change (CHG-1234)'
# ... make the change ...
Get-JIMSynchronisationState   # State: Paused, PausedBy, PausedAt, Reason, Mode, SkippedScheduleSteps
Resume-JIMSynchronisation -Note 'Schema change applied and tested'
```

While paused, `Start-JIMRunProfile` fails with: `Synchronisation is paused by svc-change-automation (API key) since 14:02: Quarterly schema change (CHG-1234).`

## Constraints

- Semantic versioning: everything here is additive. No existing endpoint, cmdlet or setting changes behaviour while synchronisation is on.
- Released migrations are frozen; the state is held in a new table or setting added by a new migration.
- Air-gap deployable: no external dependencies.
- No new NuGet packages.

## Affected Areas

| Area | Impact |
|------|--------|
| Database | New migration for the synchronisation state (who, when, reason, mode, threshold) |
| Models | New `ActivityTargetType.Synchronisation` mapped to the Sync Runs category; new `ActivityTargetOperationType.Pause` and `Resume` (both enums are persisted by ordinal, so appended) |
| Application | New server methods to get, pause and resume; a single check every queuing path calls; Activities for pause, resume and refusals |
| Worker | Dequeue passes over held task types while paused |
| Scheduler | Checks the state before queuing each step; records skips |
| API | New endpoints for state, pause and resume; `409` on refused queue requests |
| PowerShell | `Get-JIMSynchronisationState`, `Suspend-JIMSynchronisation`, `Resume-JIMSynchronisation`; refusal surfaced by `Start-JIMRunProfile`; `-TargetType` on `Get-JIMActivity` |
| UI | Fixed paused bar in `MainLayout`; synchronisation indicator in the Service Health header; Pause and Resume dialogs; Queue Run Profile, Schedules tab and Activity tab changes; offer in the Delete All Objects dialog and the Synchronisation Rule editor |
| Design system | `DESIGN.md` gains the status-with-menu indicator and the fixed page-level bar |

## Documentation Impact

| Doc | Change |
|------|--------|
| `docs/configuration/` | New "Pausing synchronisation" page: when to pause, the two modes, what a pause holds and lets through, queued runs, the warning threshold, REST and PowerShell |
| `docs/configuration/run-profiles.md`, `schedules.md`, `connected-systems.md`, `operations.md`, `connector-space.md` | Link to the new page where Run Profiles are queued, Schedules fire, or a Connector Space is cleared |
| `docs/api/index.md` | New endpoints in the resource groups table |
| `docs/powershell/` | Reference for the three new cmdlets and `Get-JIMActivity -TargetType` |
| `docs/configuration/activities.md` | The Synchronisation target type, the Pause and Resume operations, and filtering for them |
| `engineering/DESIGN.md` | The status-with-menu indicator and the fixed page-level bar |

## Dependencies

- None blocking. Related: [#1605](https://github.com/TetronIO/JIM/issues/1605) (post-clear reconciliation, where the need surfaced) and [#1549](https://github.com/TetronIO/JIM/issues/1549) (stranded-value sweep).

## Open Questions

1. **Exact held task list.** Functional Requirement 8 lists the intended split; the implementation plan confirms it against every `WorkerTask` type, including whether Synchronisation Rule deletion (which can recall values) is held.
2. **Synchronisation Rule editor trigger.** Offer the pause on every save, only on saves that change flow or scope, or only on the first save of an editing session?
3. **Instance-name bar.** The paused bar sits below the instance-name bar; confirm the combined offset works on every page and in both drawer states.
4. **Per-Connected System hold.** Confirm it is a follow-up issue, and whether its design should reuse this state model.

## Acceptance Criteria

- [ ] Pause and resume work from the portal, the REST API and PowerShell, each with tests and docs.
- [ ] While paused, a Schedule firing queues nothing and records a skip; a manual queue request on each surface is refused with the pausing administrator and reason.
- [ ] A run in progress at the pause finishes; runs already queued do not start while paused, and start in order on resume.
- [ ] Delete All Objects with the pause waits for the in-flight run, then runs, with nothing starting in between, and is not blocked by held queued runs.
- [ ] Synchronisation and Export only lets imports run and holds the rest.
- [ ] The paused bar shows on every portal page for every administrator, and escalates after the threshold; JIM never resumes on its own.
- [ ] The Service Health indicator shows the state, collapsed or expanded, and holds Pause and Resume.
- [ ] Pause, resume and refusals are Activities with initiator attribution.
- [ ] Pause and resume Activities use the Synchronisation target type and the Pause and Resume operations, appear under the Sync Runs quick-filter, and can be filtered on in the portal, the REST API and PowerShell (`Get-JIMActivity -TargetType`).
- [ ] The state survives a restart of every service.
- [ ] Every integration scenario that queues Run Profiles still passes with synchronisation on.
- [ ] `DESIGN.md`, the new docs page, the API reference and the changelog are updated.

## Additional Context

- Issue [#1619](https://github.com/TetronIO/JIM/issues/1619) and its comment adding the Synchronisation Rule evaluation hold, which this PRD covers as the Synchronisation and Export only mode.
- The Worker already runs one task at a time (or one parallel Schedule batch), and a Delete All Objects is a queued Worker task; this is what makes Scenario 2 need no new orchestration beyond Functional Requirement 7.
- The existing `ServiceHealthBanner` and `IdentityProviderTrustBanner` are in-page alerts; the paused bar is deliberately a fixed bar instead, because a pause must stay visible while an administrator scrolls through the change they are making.
