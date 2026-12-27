---
title: Pausing Synchronisation
description: "How pausing stops JIM starting synchronisation work on its own, what finishes anyway, and how you run Run Profiles and Schedules by hand while paused."
type: concept
audience: administrator
---

# Pausing Synchronisation

Some changes are unsafe while a Schedule can fire in the middle of them: reworking attribute precedence, editing Synchronisation Rules, reconfiguring a Connector, clearing a Connector Space. Pausing synchronisation is one switch for the whole of JIM that stops it starting work on its own, tells every administrator why, and leaves you in control of what runs until you resume it.

```jim-diagram
archetype: comparison
title: What starts while synchronisation is paused
desc: "While synchronisation is paused, a Schedule that falls due is skipped and recorded as Skipped, and it is not made up on resume. A Run Profile or Schedule requested through the REST API or PowerShell is refused with 409 Conflict unless the request says to run while paused. An administrator in the portal can still start a Run Profile or Schedule: the administrator who paused is told and it starts, and any other administrator confirms first. Work already under way finishes in every case."
columns:
- {label: A Schedule falls due, sub: JIM on its own}
- {label: A script or REST call, sub: PowerShell or the API}
- {label: An administrator, sub: in the portal}
rows:
- label: While paused
  cells:
  - {text: skipped, sub: recorded as Skipped}
  - {text: refused, sub: "409 Conflict, naming who and why"}
  - {text: starts, sub: after a confirmation unless you paused}
- label: To run anyway
  cells:
  - {text: not possible, sub: skipped runs are not made up}
  - {text: "`-RunWhilePaused`", sub: or runWhilePaused=true}
  - {text: "**Queue while paused**", sub: or Run now}
footer: 'Work already under way finishes whichever column it came from'
```

## :material-help-circle-outline: When to pause

Pause before a change that a run would read half-finished: editing a Synchronisation Rule or its Attribute Flow, changing Object Matching Rules, reconfiguring a Connector or a Connected System, or [clearing a Connector Space](connector-space.md#clearing-the-connector-space) so that no Schedule synchronises it before you have re-imported it. Pause also when you want a quiet service for an agreed window, such as a directory migration.

A pause is for the whole of JIM. It does not hold one Connected System while the others carry on, and it does not change any Schedule's own **Enabled** setting, so resuming needs nothing switched back on. It never lifts itself: if you forget, the status bar escalates, and JIM stays paused until someone resumes it.

## :material-stop-circle-outline: What stops

While synchronisation is paused, JIM starts no synchronisation work on its own:

- **Schedules do not run.** A [Schedule](schedules.md) that falls due is recorded as a Schedule Execution with the status **Skipped**, with no steps and no Activities, and its next run time moves on as normal. Skipped runs are not made up when you resume. This covers every Schedule, the built-in ones included.
- **Requests from outside the portal are refused.** A Run Profile or Schedule started through the REST API or PowerShell is refused with `409 Conflict` and the error code `SYNCHRONISATION_PAUSED`; the message names who paused synchronisation, since when and why. Nothing is queued, and nothing is lost: the request can be sent again once you resume, or with the run-while-paused option. This is what holds a scheduler or script outside JIM, while letting a script that is part of your change opt in.
- **Idle-time deletion stops.** JIM's background deletion of Metaverse Objects whose deletion grace period has expired does not run. The objects stay marked, and are deleted after you resume.

Password Synchronisation and Exchange recipient delivery carry on, because they deliver changes already made and holding them would block users' password changes.

## :material-progress-check: What finishes

Pausing never cancels work. Runs in progress and runs already queued run to completion, and a Schedule that is part-way through runs its remaining steps, so JIM comes to rest in a consistent state with no Pending Exports left half-applied. To remove a queued run instead, cancel it with the existing controls: **Cancel** on [Operations](operations.md), `Stop-JIMWorkerTask` or `Stop-JIMScheduleExecution`.

The state tells you whether JIM has come to rest: **finishing**, with how many runs remain, or **nothing is running**. Only work that changes synchronisation data counts; a running preview does not.

## :material-play-circle-outline: Starting runs while paused

Deletions, Delete All Objects, schema refreshes and previews are not refused. Starting a Run Profile or Schedule is the one thing a pause makes deliberate, so you can apply a change and check it before you resume.

- **In the portal**<br /> The administrator who paused is told that synchronisation is paused and the run starts at once. Any other administrator is shown who paused and why, advised to check with them, and must confirm with **Queue while paused**. A pause made with an API key has no person behind it, so every administrator sees the second form.
- **In PowerShell**<br /> Add `-RunWhilePaused` to [`Start-JIMRunProfile`](../powershell/run-profiles.md#start-jimrunprofile) or [`Start-JIMSchedule`](../powershell/schedule-executions.md#start-jimschedule).
- **In the REST API**<br /> Add `runWhilePaused=true` to the execute or run request.

A run started this way records on its own [Activity](activities.md) who paused synchronisation and why, so the history shows it was a deliberate run.

## :material-dock-top: The status bar

Administrators see a bar at the top of every portal page. It carries the instance name, where one is set, and the state of synchronisation. Everyone else sees the instance name only, whatever the state, and no bar if none is set.

- **On**<br /> Neutral colours: "Synchronisation on", what is running, the next Schedule and when, and a **Pause** button. A run that counts its objects also shows a progress bar and percentage. Work still waiting to start is marked "Queued".
- **Paused, finishing**<br /> Warning colours: who paused, how long ago and why, how many runs are finishing and, where a Schedule is part-way, which step. A **Resume** button replaces Pause.
- **Paused, nothing running**<br /> The same, ending "Nothing is running." This is when it is safe to start your change.
- **Paused beyond the warning threshold**<br /> Error colours, leading with how long synchronisation has been paused and how many Schedule runs have been skipped.

The bar updates without a page refresh. **Pause** opens a dialog asking for a reason, up to 500 characters, and for how long the pause may last before the bar escalates: 8 hours (the default), 24 hours, 3 days or never. **Resume** shows who paused, since when and why, what happened meanwhile (Schedule runs skipped, runs started by administrators) and when the Schedules next run, with an optional note. The Operations Schedules tab marks each enabled Schedule **Paused globally**.

The portal offers the pause where it matters:

- **Delete All Objects**<br /> The dialog offers **Pause synchronisation until I resume it**, ticked, with a reason filled in for you. Confirming pauses and queues the clear together, and leaves the Full Import for you to run by hand. If the clear fails or is cancelled, the pause stays until you resume.
- **Editing a Synchronisation Rule or Object Matching Rules**<br /> Once you have an unsaved edit that affects live data, a panel above the save button says when the change takes effect and when the next Schedule is due, with a **Pause Synchronisation** button. Pausing there saves nothing. The switch between Simple and Advanced matching offers the same in its dialog.
- **Deleting a Synchronisation Rule**<br /> The dialog that asks whether to recall or keep the rule's values offers the same box, unticked, for when the delete is one of several changes.

While synchronisation is paused, the same panel says whether it is safe to save. If runs are still finishing, saving asks you to confirm first and lists the runs that would use your change: **Save anyway** or **Keep editing**.

## :material-api: REST API and PowerShell

Both surfaces can read, pause and resume, with the same reason and warning threshold.

```powershell title="Pause, change, check by hand, resume"
Suspend-JIMSynchronisation -Reason 'Quarterly schema change' -WarnAfter ([TimeSpan]::FromHours(8)) -Force
while ((Get-JIMSynchronisationState).RunsUnderWay -gt 0) { Start-Sleep -Seconds 10 }
Start-JIMRunProfile -ConnectedSystemName 'HR System' -RunProfileName 'Full Import' -RunWhilePaused -Wait
Resume-JIMSynchronisation -Note 'Schema change applied and checked' -Force
```

The cmdlets are on [Pausing Synchronisation (PowerShell)](../powershell/synchronisation-state.md); the endpoints, and the `409` conventions, are in the [REST API overview](../api/index.md) and the interactive API reference.

## :material-history: What is recorded

Pausing and resuming each record an Activity with the target type **Synchronisation** and the operation **Pause** or **Resume**, in the **Synchronisation** category of the Activity page, so one filter shows the runs before the pause, the pause, what was started by hand, and the resume in order. The resume Activity reports how long synchronisation was paused, how many Schedule runs were skipped and how many runs administrators started. Refused requests are counted on one Activity per pause, caller and request, with the operation **RefuseRun**, so a script that retries every hour does not flood the history.

```powershell title="Read the pause history"
Get-JIMActivity -TargetType Synchronisation
Get-JIMActivity -TargetType Synchronisation -Operation RefuseRun
Get-JIMScheduleExecution -Status Skipped
```

## :material-book-open-variant-outline: Related

- [Schedules](schedules.md): what a due Schedule does, and the **Skipped** status
- [Run Profiles](run-profiles.md): what you start by hand while paused
- [Operations](operations.md): watching work finish, and cancelling what you do not want
- [Pausing Synchronisation (PowerShell)](../powershell/synchronisation-state.md): the cmdlets
- [Activities](activities.md): the records a pause leaves
