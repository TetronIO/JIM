---
title: Pausing Synchronisation
description: "The cmdlets that pause and resume synchronisation for the whole of JIM, and read whether it is paused."
type: reference
audience: automation-author
---

# Pausing Synchronisation

[Pausing synchronisation](../configuration/pausing-synchronisation.md) stops JIM starting new runs until you resume it, so you can work on a directory or reload a Connected System without a run touching it. Runs already under way finish. These cmdlets pause it, resume it and read its state. To run one Run Profile or Schedule while synchronisation is paused, give `-RunWhilePaused` to [`Start-JIMRunProfile`](run-profiles.md#start-jimrunprofile) or [`Start-JIMSchedule`](schedule-executions.md#start-jimschedule); to pause as you clear a Connected System, give `-PauseSynchronisation` to [`Clear-JIMConnectedSystem`](connected-systems.md#clear-jimconnectedsystem).

Every pause, resume and refused run is recorded as an Activity. Find them with `Get-JIMActivity -TargetType Synchronisation`, or the runs turned away with `Get-JIMActivity -Operation RefuseRun`.

```jim-diagram
archetype: lifecycle
title: Synchronisation, paused and resumed
desc: "Synchronisation starts running. Suspend-JIMSynchronisation pauses it, with a reason, and Resume-JIMSynchronisation returns it to running. While it is paused, no new run starts: due Schedules are skipped and a run requested through the REST API or PowerShell is refused unless it is started with -RunWhilePaused. Get-JIMSynchronisationState reads which state it is in at any time."
container: { label: Synchronisation, note: "`Suspend-JIMSynchronisation` pauses, `Resume-JIMSynchronisation` resumes" }
states:
  - { id: running, label: Running, sub: runs start as normal }
  - { id: paused, label: Paused, sub: no new run starts }
transitions:
  - { from: running, to: paused, label: pause }
  - { from: paused, to: running, label: resume }
```

---

## :material-pause-circle-outline: Get-JIMSynchronisationState

Reads whether synchronisation is paused, and if so by whom, why and for how long, with how many runs are under way and which Schedule is next due.

<!-- BEGIN GENERATED: Get-JIMSynchronisationState -->
### Syntax

```powershell
Get-JIMSynchronisationState
```

### Parameters

None.

### Output

The synchronisation state. Its Pause is empty while synchronisation is running.

| Property | Type | Description |
|----------|------|-------------|
| `IsPaused` | `bool` | True while synchronisation is paused. While it is, JIM starts no synchronisation work on its own: due Schedules are recorded as skipped, and a Run Profile or Schedule requested through the REST API or PowerShell is refused unless the request says to run while paused. |
| `Pause` | `object` | The pause in force; empty when synchronisation is on. It has `PausedAt`, `PausedByType`, `PausedById`, `PausedByName`, `Reason`, `WarnAfter`, `WarningThresholdPassed`, `PauseActivityId`, `SkippedScheduleRuns` and `RunsStartedByAdministrators`. |
| `RunsUnderWay` | `int` | How many synchronisation Worker Tasks exist in any status. Zero means nothing is running, which is when it is safe to change what synchronisation reads. |
| `NextDueSchedule` | `object` | The enabled Schedule that will next add its steps to the queue; empty when there is none. It has `Id`, `Name` and `NextRunTime`. |
<!-- END GENERATED: Get-JIMSynchronisationState -->

### Examples

```powershell title="Check whether synchronisation is paused"
Get-JIMSynchronisationState
```

```powershell title="Read the reason for a pause"
(Get-JIMSynchronisationState).Pause.Reason
```

---

## :material-pause: Suspend-JIMSynchronisation

Pauses synchronisation for the whole of JIM. It is refused if synchronisation is already paused.

<!-- BEGIN GENERATED: Suspend-JIMSynchronisation -->
### Syntax

```powershell
Suspend-JIMSynchronisation -Reason <string> [-WarnAfter <timespan>] [-Force] [-WhatIf] [-Confirm]
```

It asks for confirmation before it acts: `-WhatIf` shows what it would do, and `-Force` or `-Confirm:$false` skips the prompt.

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Reason` | `string` | Yes |  | Why synchronisation is being paused, up to 500 characters. It is recorded on the pause's Activity and shown to anyone whose run is refused. |
| `WarnAfter` | `timespan` | No |  | How long the pause may last before JIM warns that it has gone on longer than expected, for example ([TimeSpan]::FromHours(8)). The pause is not ended when it passes. Omit it for no warning. |
| `Force` | `switch` | No |  | Suppresses the confirmation prompt. |

### Output

The synchronisation state once paused.

Properties as under [Get-JIMSynchronisationState](#get-jimsynchronisationstate).
<!-- END GENERATED: Suspend-JIMSynchronisation -->

### Examples

```powershell title="Pause synchronisation, with a reason"
Suspend-JIMSynchronisation -Reason 'Directory migration weekend'
```

```powershell title="Pause without prompting, and warn after eight hours"
Suspend-JIMSynchronisation -Reason 'Reloading HR' -WarnAfter ([TimeSpan]::FromHours(8)) -Force
```

---

## :material-play-circle-outline: Resume-JIMSynchronisation

Ends a pause so runs can start again. Schedule runs skipped during the pause are not made up. It is refused if synchronisation is not paused.

<!-- BEGIN GENERATED: Resume-JIMSynchronisation -->
### Syntax

```powershell
Resume-JIMSynchronisation [-Note <string>] [-Force] [-WhatIf] [-Confirm]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Note` | `string` | No |  | A note on why synchronisation is being resumed, up to 500 characters, recorded on the resume's Activity. |
| `Force` | `switch` | No |  | Suppresses the confirmation prompt. |

### Output

The synchronisation state once resumed.

Properties as under [Get-JIMSynchronisationState](#get-jimsynchronisationstate).
<!-- END GENERATED: Resume-JIMSynchronisation -->

### Examples

```powershell title="Resume synchronisation"
Resume-JIMSynchronisation
```

```powershell title="Resume, recording why"
Resume-JIMSynchronisation -Note 'Migration complete and verified' -Force
```
