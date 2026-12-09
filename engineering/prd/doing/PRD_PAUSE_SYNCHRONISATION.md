# Pause Synchronisation

- **Status:** Doing (Phases 1-4 and 6 of 6 complete; Phase 5, the offers at the point of action, outstanding)
- **Created:** 2026-12-03
- **Revised:** 2026-12-08 (the pause was redefined: administrators can still start work themselves, work under way finishes, and the status bar is always visible to administrators; Object Matching Rule changes joined the pause offer, which depends on [#3145](https://github.com/TetronIO/JIM/issues/3145))
- **Author:** Jay
- **Issue:** [#1619](https://github.com/TetronIO/JIM/issues/1619)
- **Plan:** [PAUSE_SYNCHRONISATION.md](../../plans/doing/PAUSE_SYNCHRONISATION.md)
- **UI mock-ups:** [Pause Synchronisation (#1619) UI options](https://claude.ai/artifact/HKyKvUdWnHno8hhAmBdC9b) (canvas; the decisions below are the ones settled there)

## Problem Statement

Many administrative changes are unsafe while synchronisation can run on its own: editing Synchronisation Rules, changing attribute precedence, reconfiguring a Connector, clearing a Connector Space. Today a Schedule can fire in the middle of such a change, and the half-finished configuration is evaluated against live objects. The consequences reach Connected Systems: joins against a half-empty Connector Space, attribute values recalled, objects provisioned or deprovisioned from a configuration nobody meant to apply yet.

The way administrators make such a change is well established:

1. Stop the Schedules.
2. Wait for the work already under way to finish.
3. Tell each other what is about to be done.
4. Make the change.
5. Run imports, synchronisations and exports by hand to apply and check it.
6. Start the Schedules again.

JIM supports none of this as a whole. The only way to stop the Schedules is to disable each one and remember to enable it again. Nothing says when the work under way has finished. Nothing tells another administrator that a change is in progress, or stops a script outside JIM from starting a run. Traditional ILM solutions offered a partial equivalent whose failure was discoverability: administrators learnt to use it only after something went wrong.

JIM should make this a first-class, visible state: one control that stops JIM starting work on its own, shows when it has come to rest, leaves the administrator in control of what runs, and is offered by the dangerous actions themselves.

## Goals

- An administrator can pause synchronisation for the whole service, with a reason, from the portal, the REST API and PowerShell, and resume it from all three.
- While paused, JIM starts no synchronisation work on its own: no Schedule runs, and no run requested through the REST API or PowerShell starts unless the request says to run while paused. Verified by a Schedule falling due during a pause and starting nothing, and by a refused request on each automation surface.
- Work already under way when the pause is applied finishes, including the remaining steps of a Schedule that is mid-run, so the service comes to rest in a consistent state.
- An administrator can still start Run Profiles and Schedules by hand while paused, so a change can be applied and checked before resuming.
- Every administrator, on every portal page, can see whether synchronisation is on or paused; while paused, who paused it, when and why, and whether anything is still running.
- A pause left on is impossible to miss: after a configurable time the bar escalates, and JIM never resumes on its own.
- Pausing, resuming, runs started during a pause and refused requests are all audited.
- The pause is offered at the point of a dangerous action: clearing a Connector Space, editing or deleting a Synchronisation Rule, and changing Object Matching Rules.

## Non-Goals

- **Per-Connected System pause.** The pause is global. Holding one Connected System while the others keep synchronising is a follow-up.
- **Automatic resume.** A pause has no expiry. It escalates; it never lifts itself.
- **Aborting work.** Pause stops JIM starting work. It never cancels a run in progress or a queued run; an administrator who needs that cancels it with the existing controls.
- **Blocking administrators.** A pause does not stop an administrator starting a run in the portal. It makes them do so knowingly.
- **A hold on imports only, or on synchronisation and export only.** An earlier draft offered a mode that let imports run. Starting runs by hand while paused covers that need: pause, then run the imports.
- **Running synchronisation with its rules switched off, or bulk enable and disable of Synchronisation Rules.** `SyncRule.Enabled` stays a per-rule setting; a pause never rewrites it, and never changes a Schedule's own Enabled setting.
- **A new role.** JIM has one stored Role, Administrator, and it may pause and resume.

## User Stories

1. As an administrator about to rework attribute precedence, I want to pause synchronisation with a reason and see when everything under way has finished, so that I know when it is safe to start.
2. As that administrator, I want to run imports, synchronisations and exports myself while it stays paused, so that I can apply and check my change before the Schedules start again.
3. As an administrator signing in while a colleague is mid-change, I want every page to tell me synchronisation is paused, by whom and why, and to be warned before I start a run, so that I don't disturb their work by accident.
4. As an administrator clearing a Connector Space, I want the Delete All Objects dialog to offer to pause synchronisation, so that no Schedule synchronises a half-empty Connector Space before I have re-imported it.
5. As an administrator editing a Synchronisation Rule or changing Object Matching Rules, I want the page to offer to pause and to tell me whether it is yet safe to save, so that a run still finishing does not pick up a half-finished change.
6. As an operator automating maintenance, I want to pause, check and resume synchronisation from PowerShell and the REST API, and to start runs during the pause deliberately, so that my change scripts can hold the service safely.
7. As an administrator who forgot to resume, I want the portal to make that obvious after a while, so that a forgotten pause does not silently stop provisioning for days.

## Requirements

### Functional Requirements

**State**

1. JIM holds a single, global synchronisation state: **on** or **paused**. While paused it records who paused it (a user or an API key), when, the reason (required, free text) and the warning threshold (Functional Requirement 14).
2. The state survives restarts of every service. The Web, the Worker and the Scheduler all honour it; none caches it for longer than a short poll.
3. While paused, the state also reports whether synchronisation work is still under way (**finishing**, with how many runs remain) or not (**nothing is running**). Only work that changes synchronisation data counts; a running preview does not.

**What a pause stops**

4. While paused, JIM starts no synchronisation work on its own:
   - **Schedules do not run.** A Schedule that falls due is recorded as skipped, naming who paused and why, and its next run time advances as normal, so nothing piles up for resume. This covers every Schedule, the built-in ones included.
   - **A Schedule's own Enabled setting is untouched.** Resuming needs nothing re-enabled.
   - **JIM's own background deletion of Metaverse Objects** whose deletion grace period has expired does not run.
5. A request through the REST API or PowerShell to start a Run Profile or a Schedule is refused while paused, with a message naming who paused synchronisation and why, unless the request explicitly says to run while paused. The REST API answers `409 Conflict`. This is what holds a scheduler or script outside JIM, while letting a script that is part of the change opt in.

**What a pause lets finish**

6. Work already under way when the pause is applied runs to completion: runs in progress, runs already queued, and every remaining step of a Schedule that has started. Nothing is cancelled and nothing is left waiting for resume.
7. An administrator who wants a queued run gone cancels it with the existing controls (Cancel on Operations, `Stop-JIMWorkerTask`, `Stop-JIMScheduleExecution`).

**What administrators can still do while paused**

8. An administrator can start a Run Profile, or run a Schedule now, from the portal:
   - **The administrator who paused** is told that synchronisation is paused and that the run starts now; there is no extra confirmation.
   - **Any other administrator** is shown who paused and why, advised to check with them, and must confirm ("Queue while paused") before the run starts.
   - A pause made with an API key has no person behind it, so every administrator gets the second form.
9. Everything else an administrator does runs as normal while paused: Delete All Objects, deleting a Connected System or a Synchronisation Rule (including the recall of its values), schema refreshes, previews, auxiliary class discovery and example data.
10. Password Synchronisation and Exchange recipient delivery are not paused. They deliver changes already made, and holding them would block users' password changes.

**The status bar**

11. A fixed bar spans the top of every portal page. It replaces the instance-name bar and carries the instance name where one is configured.
    - **Administrators** see the synchronisation status and its control on the bar, whether or not an instance name is configured.
    - **Everyone else** sees the instance name only, exactly as today, whatever the state; with no instance name configured they see no bar.
12. The bar's states for administrators:
    - **On:** neutral colours. "Synchronisation on.", what is running now, the next Schedule and when, and a **Pause** button.
    - **Paused, finishing:** the portal's warning colours. "Synchronisation paused by *name*, *time ago*: *reason*. Finishing *n* runs.", naming the Schedule and step where one is mid-run, and a **Resume** button.
    - **Paused, nothing running:** the same, ending "Nothing is running."
    - The pausing administrator's name links to their Metaverse Object, or names the API key.
13. The bar updates without a page refresh when the state changes or the work under way finishes.
14. Once the pause has lasted longer than its warning threshold, the bar switches to the portal's error colours and leads with the duration ("Synchronisation paused for 26 hours by …"), adding how many Schedule runs have been skipped. JIM never resumes on its own.

**Pausing and resuming in the portal**

15. **Pause** opens the Pause Synchronisation dialog: a short explanation (JIM starts nothing on its own, work under way finishes, administrators can still start runs themselves); Reason (required); Warn if it is still paused after (8 hours, 24 hours, 3 days, Never; default 8 hours). Confirming pauses at once.
16. **Resume** opens the Resume Synchronisation dialog: who paused it, since when, the reason, what happened while paused (Schedule runs skipped, runs started by administrators), when the Schedules next run, and an optional note. Confirming resumes at once.

**Operations while paused**

17. The Operations Activity tab shows the work under way finishing as normal queue entries, and Queue Run Profile stays available, subject to Functional Requirement 8.
18. The Schedules tab keeps each Schedule's own Enabled state, adds a "Paused globally" chip to enabled Schedules, and shows their next run as skipped while paused. Run now stays available, subject to Functional Requirement 8.

**Offered at the point of action**

19. **Delete All Objects.** The dialog offers "Pause synchronisation until I resume it" (ticked by default) with a reason prefilled from the action, and says the administrator can run the Full Import themselves while paused. Confirming applies the pause and queues the clear together. When work is under way, the dialog says the delete starts when it finishes. If the clear fails or is cancelled, the pause stays.
20. **Editing a Synchronisation Rule.** When synchronisation is on and an edit affects live data (Attribute Flow, scope, deprovisioning settings, behaviour settings, or the rule's own Object Matching Rules in Advanced mode: the edits the editor offers an impact preview for), a panel above the Update button says the change takes effect at the next synchronisation, says when that is currently scheduled, and offers a **Pause Synchronisation** button. The button opens the Pause dialog with the reason prefilled; nothing is saved. While paused, the same panel says whether it is safe to save:
    - **Runs still finishing:** a warning that they will use any change saved now, naming the next run. Update still works; saving asks for confirmation, naming the runs that will use the change.
    - **Nothing running:** a note that saved changes take effect only when the administrator runs a synchronisation, or after resume, and that previews still run.
21. **Changing Object Matching Rules.** The same panel, in the same three states, with the same confirmation on saving while runs are finishing, appears wherever matching is changed:
    - **A Connected System's Matching tab (Simple mode):** above its Save button, when there are unsaved changes (a rule added, removed, reordered, or its case sensitivity changed) or synchronisation is paused. This relies on the Save button that [#3145](https://github.com/TetronIO/JIM/issues/3145) adds; today each change is saved as it is made, which leaves nothing to attach the panel to.
    - **A Synchronisation Rule's Matching tab (Advanced mode):** the rule editor's panel from Functional Requirement 20.
    - **The switch between Simple and Advanced mode:** in its confirmation dialog, above the buttons.
22. **Deleting a Synchronisation Rule.** When synchronisation is on, the recall-or-keep dialog offers an optional, unticked "Pause synchronisation until I resume it" with a prefilled reason. The delete goes ahead as today whether or not it is ticked.

**REST API and PowerShell**

23. The REST API exposes the state (`GET`), pausing with a reason and warning threshold, and resuming with an optional note. The endpoints that start a Run Profile or a Schedule accept an explicit "run while paused" option. Exact routes follow the API conventions in `src/CLAUDE.md` and are settled in the implementation plan.
24. PowerShell gains `Get-JIMSynchronisationState`, `Suspend-JIMSynchronisation` (`-Reason`, `-WarnAfter`) and `Resume-JIMSynchronisation` (`-Note`), with names confirmed against the module's conventions. `Start-JIMRunProfile` and `Start-JIMSchedule` gain `-RunWhilePaused`; without it, a paused service refuses them with the message from Functional Requirement 5. `Clear-JIMConnectedSystem` gains the pause option from Functional Requirement 19.

**Audit**

25. Pausing and resuming each record an Activity with the initiator (user or API key). The pause Activity carries the reason and warning threshold; the resume Activity carries the note, how long it was paused, how many Schedule runs were skipped and how many runs administrators started.
26. A run started while paused says so on its own Activity, with who paused and why.
27. A skipped Schedule run is recorded in that Schedule's history as skipped, naming the pause. A refused REST or PowerShell request is recorded on an Activity naming the pause; repeated refusals of the same request by the same initiator during one pause are counted on one Activity, not recorded one each.
28. Pause and resume Activities are filterable as synchronisation state changes:
    - a new Activity target type, **Synchronisation**, for the service's synchronisation state;
    - two new Activity operations, **Pause** and **Resume**;
    - the new target type sits in the **Sync Runs** category, so one quick-filter shows the story in order: runs, the pause, what was started by hand, the resume, runs again;
    - retention is the general history period, like other Sync Runs Activities.
29. `Get-JIMActivity` gains a `-TargetType` parameter, matching the REST API's existing `targetType` filter.

### Non-Functional Requirements

- **Integrity first.** A pause never cancels work part-way, so it never leaves Pending Exports half-applied. It is never lost by a service restart. If the state cannot be read, JIM starts nothing on its own and says so in the log.
- **Responsiveness.** A pause stops new Schedule runs and refuses automation requests at once; the bar reflects a state change within a few seconds on every open page.
- **Accessibility.** The bar is announced to screen readers (`role="status"`, `role="alert"` once escalated) and meets WCAG AA contrast in every theme.
- **Localisation.** Every new portal string ships in every language in `UiLanguages`.

## Examples and Scenarios

### Scenario 1: A planned change

**Given**: synchronisation is on; the Nightly HR Schedule is on step 2 of 4 and one more run is queued.
**When**: an administrator pauses with the reason "Reworking attribute precedence for the HR import".
**Then**: the bar turns amber and reads "Finishing"; the Schedule completes its remaining steps and the queued run completes; the bar then reads "Nothing is running"; the hourly Schedule falls due and is recorded as skipped. The administrator edits the rule, saves, runs a Full Synchronisation and an Export by hand with no extra confirmation, checks the result, and resumes.

### Scenario 2: Another administrator during the pause

**Given**: Scenario 1's pause is in force.
**When**: a second administrator opens Queue Run Profile.
**Then**: the dialog names who paused and why and advises checking with them; the run starts only if they choose "Queue while paused", and its Activity records that it was started during the pause.

### Scenario 3: Delete All Objects with the pause

**Given**: synchronisation is on and an Active Directory Export is running.
**When**: an administrator deletes all objects in the HR System Connector Space with "Pause synchronisation until I resume it" ticked.
**Then**: the pause applies and the clear is queued together; the Export finishes; the clear runs; no Schedule runs afterwards. The administrator runs the Full Import by hand, checks the Connector Space, and resumes.

### Scenario 4: A script outside JIM

**Given**: a pause is in force, and an external scheduler calls `Start-JIMRunProfile` every hour.
**When**: it calls during the pause.
**Then**: the call fails with `Synchronisation is paused by Alex Morgan since 14:02: Reworking attribute precedence for the HR import.`; one Activity counts the refusals. The administrator's own change script passes `-RunWhilePaused` and its runs start.

### Scenario 5: A forgotten pause

**Given**: a pause applied 26 hours ago with an 8-hour warning threshold.
**When**: any administrator opens any portal page.
**Then**: the bar is in the error colours and reads "Synchronisation paused for 26 hours by …", with the count of skipped Schedule runs. Synchronisation stays paused until someone resumes it.

### Scenario 6: Automation

```powershell
Suspend-JIMSynchronisation -Reason 'Quarterly schema change (CHG-1234)'
do { Start-Sleep -Seconds 10 } while ((Get-JIMSynchronisationState).RunsUnderWay -gt 0)
# ... make the change ...
Start-JIMRunProfile -ConnectedSystemName 'HR System' -RunProfileName 'Full Import' -RunWhilePaused -Wait
Resume-JIMSynchronisation -Note 'Schema change applied and tested'
```

## Constraints

- Semantic versioning: everything here is additive. With synchronisation on, no existing endpoint, cmdlet or setting changes behaviour.
- Released migrations are frozen; the state is held in a new table added by a new migration.
- Air-gap deployable: no external dependencies.
- No new NuGet packages.

## Affected Areas

| Area | Impact |
|------|--------|
| Database | New migration for the synchronisation state (who, when, reason, threshold, counters) and its change notification |
| Models | New `ActivityTargetType.Synchronisation` in the Sync Runs category; new `ActivityTargetOperationType.Pause` and `Resume`; a new skipped status for a Schedule run (all appended; the enums are persisted by ordinal) |
| Application | A server to get, pause and resume; the pause check where runs are queued and where Schedules start; Activities |
| Scheduler | Skips Schedules that fall due while paused |
| Worker | Stops its own background Metaverse Object deletion while paused. Its queue handling does not change |
| API | New endpoints for state, pause and resume; the "run while paused" option and `409` on the run endpoints |
| PowerShell | `Get-JIMSynchronisationState`, `Suspend-JIMSynchronisation`, `Resume-JIMSynchronisation`; `-RunWhilePaused` on `Start-JIMRunProfile` and `Start-JIMSchedule`; the pause option on `Clear-JIMConnectedSystem`; `-TargetType` on `Get-JIMActivity` |
| UI | The status bar in `MainLayout` (replacing the instance-name bar); Pause and Resume dialogs; the confirmation on Queue Run Profile and Run now; the Schedules tab chip; the offers in the Delete All Objects dialog, the Synchronisation Rule editor, the Connected System's Matching tab and its mode-switch dialog, and the delete-rule dialog |
| Design system | `DESIGN.md` gains the status bar |

## Documentation Impact

| Doc | Change |
|------|--------|
| `docs/configuration/` | New "Pausing synchronisation" page: when to pause, what stops and what finishes, starting runs yourself, the status bar, the warning threshold, REST and PowerShell |
| `docs/configuration/run-profiles.md`, `schedules.md`, `connected-systems.md`, `operations.md`, `connector-space.md`, `synchronisation-rules.md`, `object-matching-rules.md` | Link to the new page where Run Profiles are queued, Schedules fire, a Connector Space is cleared, a rule is edited or deleted, or Object Matching Rules are changed |
| `docs/configuration/activities.md` | The Synchronisation target type, the Pause and Resume operations, and filtering for them |
| `docs/administration/troubleshooting-synchronisation.md` | "Nothing is running": check whether synchronisation is paused |
| `docs/api/index.md` | New endpoints in the resource groups table |
| `docs/powershell/` | Reference for the new cmdlets and parameters |
| `engineering/DESIGN.md` | The status bar |

## Dependencies

- **[#3145](https://github.com/TetronIO/JIM/issues/3145) must land first** (recorded as a blocked-by link on the issue). It gives the Connected System's Matching tab a Save button and gives matching changes in Advanced mode an impact preview; Functional Requirement 21 attaches the panel to both. Nothing else here depends on it, so the rest of the work can proceed while it is in flight.
- Related: [#1605](https://github.com/TetronIO/JIM/issues/1605) (post-clear reconciliation, where the need surfaced) and [#1549](https://github.com/TetronIO/JIM/issues/1549) (stranded-value sweep).

## Open Questions

1. **Per-Connected System hold.** Confirm it is a follow-up issue, and whether its design should reuse this state model.

## Acceptance Criteria

- [ ] Pause and resume work from the portal, the REST API and PowerShell, each with tests and docs.
- [ ] While paused, a Schedule that falls due starts nothing and is recorded as skipped, and its next run time advances.
- [ ] While paused, a REST or PowerShell request to start a Run Profile or a Schedule is refused with the pausing administrator and reason, and succeeds with the "run while paused" option.
- [ ] Work under way at the pause finishes, including the remaining steps of a Schedule that is mid-run, and the state then reports nothing running.
- [ ] While paused, the pausing administrator can start a Run Profile in the portal without extra confirmation; another administrator must confirm; both runs are marked as started during the pause.
- [ ] JIM's own background Metaverse Object deletion does not run while paused, and Password Synchronisation delivery does.
- [ ] Administrators see the status bar on every page in each of its states; it updates without a refresh and escalates after the threshold; non-administrators see the instance name only.
- [ ] Delete All Objects with the pause applies the pause and queues the clear together; the administrator can then run the Full Import while paused.
- [ ] The Synchronisation Rule editor's panel offers the pause for every edit that affects live data, matching included, and while paused says whether it is safe to save; saving while runs are finishing asks for confirmation.
- [ ] The Connected System's Matching tab and its mode-switch dialog show the same panel and the same confirmation.
- [ ] Pause and resume Activities use the Synchronisation target type and the Pause and Resume operations, appear under the Sync Runs quick-filter, and can be filtered on in the portal, the REST API and PowerShell.
- [ ] The state survives a restart of every service.
- [ ] Every integration scenario that queues Run Profiles still passes with synchronisation on.
- [ ] `DESIGN.md`, the new docs page, the API reference and the changelog are updated.

## Additional Context

- Issue [#1619](https://github.com/TetronIO/JIM/issues/1619) and its comment on holding Synchronisation Rule evaluation while imports run. This PRD meets that need differently: pause, then run the imports by hand.
- **Why one pause and not two modes.** A hold on Schedules alone would not stop a scheduler outside JIM starting runs through the REST API or PowerShell, and would give another administrator no warning. A hold on everything would stop the administrator doing the work from running anything. One pause that stops what JIM does on its own, and makes everything else deliberate, covers both.
- **Why work under way finishes.** Stopping a Schedule between its steps leaves imports unsynchronised and Pending Exports unexported for the length of the pause. Letting it finish brings the service to rest in a consistent state, and leaves nothing in the queue to start the moment someone resumes.
- The existing `ServiceHealthBanner` and `IdentityProviderTrustBanner` are in-page alerts and are unchanged. The status bar is a fixed bar because a pause must stay visible while an administrator scrolls through the change they are making, and because the control has to be findable from any page.
