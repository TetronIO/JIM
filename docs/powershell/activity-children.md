---
title: Activity Children
description: "The cmdlet that lists the child Activities an operation spawned, such as each step of a Schedule Execution."
type: reference
audience: automation-author
---

# Activity Children

An operation such as a Schedule Execution spawns a child Activity for each step it runs. This cmdlet lists them, so you can inspect each step on its own. To list or read Activities in general, see [Activities](activities.md).

```jim-diagram
archetype: map
title: A parent Activity and the child Activities it spawned
desc: "A Schedule Execution's Activity is the parent of one child Activity for each step it runs. Get-JIMActivity reads the parent, and Get-JIMActivityChildren lists its children, each of which Get-JIMActivityStats can then read the statistics of."
nodes:
  - { id: parent, label: Parent Activity, row: 0, col: 0 }
  - { id: children, label: Child Activities, row: 0, col: 1 }
  - { id: stats, label: Statistics, row: 0, col: 2 }
edges:
  - { from: parent, to: children, label: spawned }
  - { from: children, to: stats, label: counted in }
```

---

## :material-file-tree-outline: Get-JIMActivityChildren

Retrieves child activities spawned by a parent activity. For example, a schedule execution activity creates child activities for each individual Run Profile step within that schedule. This cmdlet is useful for drilling into multi-step operations to inspect each step independently.

The API pages its response; this cmdlet unwraps the pages and emits one object per child Activity to the pipeline.

<!-- BEGIN GENERATED: Get-JIMActivityChildren -->
### Syntax

```powershell
# Page (default)
Get-JIMActivityChildren -Id <guid> [-Page <int>] [-PageSize <int>]

# All
Get-JIMActivityChildren -Id <guid> -All [-Force] [-PageSize <int>]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Id` | `guid` | Yes |  | The parent Activity. Accepts pipeline input by property name. |
| `All` | `switch` | Yes (All) |  | Returns every child Activity, fetching page after page. Stops with a warning after 1,000 pages unless `-Force` is given. |
| `Force` | `switch` | No (All) |  | With `-All`, fetches every page however many there are, up to the API's limit of 1,000,000 rows. |
| `Page` | `int` | No (Page) | `1` | The page of child Activities to return. At least 1. |
| `PageSize` | `int` | No | `50` | How many child Activities per page. From 1 to 100. |

### Output

Each child Activity's header.

| Property | Type | Description |
|----------|------|-------------|
| `Id` | `guid` | The unique identifier of the Activity. |
| `Created` | `datetime` | When the Activity was created. |
| `Executed` | `datetime` | When the Activity started executing. |
| `Status` | `string` | The current status of the Activity. One of `NotSet`, `InProgress`, `Complete`, `CompleteWithWarning`, `CompleteWithError`, `FailedWithError` or `Cancelled`. |
| `TargetType` | `string` | The type of target this Activity operates on. One of `NotSet`, `ExampleDataTemplate`, `ConnectedSystem`, `ConnectedSystemRunProfile`, `SynchronisationRule`, `MetaverseObject`, `TrustedCertificate`, `ObjectMatchingRule`, `MetaverseAttribute`, `ServiceSetting`, `HistoryRetentionCleanup`, `MetaverseObjectType`, `System`, `Schedule`, `TemporalScopeReconciliation`, `ApiKey`, `Role`, `PredefinedSearch`, `ConnectorDefinition`, `ExampleDataSet`, `SystemInitialisation`, `DataGeneration`, `Authentication`, `MetaverseObjectHousekeeping`, `ConnectedSystemObject`, `PasswordSynchronisation`, `ScimRequests`, `ExchangeRecipient` or `Synchronisation`. |
| `TargetOperationType` | `string` | The operation being performed. One of `Create`, `Read`, `Update`, `Delete`, `Clear`, `Execute`, `ImportHierarchy`, `ImportSchema`, `Revert`, `Reset`, `Authenticate`, `Preview`, `SetPassword`, `SchemaRefreshRemoval`, `RetryPasswordDelivery`, `CancelPasswordDelivery`, `DiscoverAuxiliaryClasses`, `RecallAttributeValues`, `Deprovision`, `RestartGeneratedValues`, `AllowGeneratedValueRename`, `RetryGeneratedValue`, `Receive`, `SetExchangeRecipient`, `WithdrawExchangeRecipient`, `ReplaceExchangeRecipient`, `RetryExchangeRecipient`, `Pause`, `Resume` or `RefuseRun`. |
| `TargetName` | `string` | The name of the target object. |
| `TargetContext` | `string` | Additional context for the target, such as the parent entity name. For example, for a Run Profile Activity this would be the Connected System name. |
| `Message` | `string` | Progress message for the Activity. |
| `MessageKey` | `string` | The message's key, for showing it in another language. |
| `MessageArguments` | `object[]` | The message's values, in order. Each has `Text`, `Number`, `Date` and `Message`. |
| `MessageCount` | `long` | Picks a counted message's singular or plural form. |
| `InitiatedByType` | `string` | The type of security principal that initiated this Activity. One of `NotSet`, `User`, `ApiKey`, `System` or `Anonymous`. |
| `InitiatedById` | `guid` | The unique identifier of the security principal that initiated this Activity. |
| `InitiatedByName` | `string` | Name of the user or API key that initiated this Activity. |
| `ObjectsToProcess` | `int` | Number of objects to process (for progress tracking). |
| `ObjectsProcessed` | `int` | Number of objects processed so far (for progress tracking). |
| `ExecutionTime` | `string` | How long the Activity took to execute (once complete). |
| `TotalActivityTime` | `string` | Total time from creation to completion. |
| `ConnectedSystemRunType` | `string` | The run type, for a Run Profile execution. One of `NotSet`, `FullImport`, `DeltaImport`, `FullSynchronisation`, `DeltaSynchronisation` or `Export`. |
| `TotalAdded` | `int` | Count of new Connected System Objects added to the Connector Space during import. |
| `TotalUpdated` | `int` | Count of existing Connected System Objects updated during import. |
| `TotalDeleted` | `int` | Count of Connected System Objects marked as deleted (source system deletion detected). |
| `TotalProjected` | `int` | Count of new Metaverse Objects created via projection. |
| `TotalJoined` | `int` | Count of Connected System Objects joined to existing Metaverse Objects. |
| `TotalAttributeFlows` | `int` | Count of Attribute Flow operations. |
| `TotalDisconnected` | `int` | Count of Connected System Objects disconnected from Metaverse Objects. |
| `TotalDisconnectedOutOfScope` | `int` | Count of Connected System Objects disconnected because they fell out of scope of import Synchronisation Rule scoping criteria. |
| `TotalOutOfScopeRetainJoin` | `int` | Count of Connected System Objects that fell out of scope but remained joined (InboundOutOfScopeAction = RemainJoined). |
| `TotalDriftCorrections` | `int` | Count of Connected System Objects where drift was detected and corrective Pending Exports were created. |
| `TotalProvisioned` | `int` | Count of Connected System Objects provisioned to target Connected Systems during synchronisation. |
| `TotalExported` | `int` | Count of objects exported to target systems (includes both initial creation and subsequent updates). |
| `TotalDeprovisioned` | `int` | Count of objects deprovisioned from target systems. |
| `TotalCreated` | `int` | Count of Metaverse Objects created directly (by example data generation or in the portal) rather than by projection. |
| `TotalPendingExports` | `int` | Count of Pending Exports staged for the next export run. |
| `TotalErrors` | `int` | Count of Run Profile Execution Items with errors. |
| `ChildActivityCount` | `int` | The number of direct child Activities linked to this Activity. Zero for Activities with no children. |
| `ScheduleExecutionId` | `guid` | If a Schedule Execution produced this Activity, the execution's unique identifier. Empty otherwise. |
| `ScheduleStepIndex` | `int` | The step within the Schedule Execution that produced this Activity (0-based). Read with `ScheduleExecutionId` to identify exactly which step ran. Empty when no Schedule produced it. |
| `ScheduledByScheduleId` | `guid` | If a Schedule produced this Activity, the Schedule's unique identifier. Empty otherwise. |
| `ScheduledByScheduleName` | `string` | The producing Schedule's name, as a snapshot taken when the Activity was created, so history still reads correctly after the Schedule has been renamed or deleted. Empty when no Schedule produced this Activity. |
| `SecurityEventReason` | `string` | Security audit events only: why the authentication failed, as a short sanitised reason such as "Access token expired" or "API key not found". Empty for every other Activity, and for a successful sign-in. |
| `ClientIpAddress` | `string` | Security audit events only: the client IP address the attempt came from, where one was available. |
| `ApiKeyPrefix` | `string` | Security audit events only: the identifying prefix of the API key involved, for example `jim_ak_7f3a`. Never the key itself. Empty when no API key was involved. |
| `AttemptCount` | `int` | Failed authentication events only: how many matching attempts (same reason, client IP and API key prefix) this Activity counts within its 15-minute window. For a refused run: how many times it was refused. |
| `FirstSeen` | `datetime` | Failed authentication events, SCIM request summaries and refused runs only: when the first attempt or request this Activity counts was made (UTC). |
| `LastSeen` | `datetime` | Failed authentication events, SCIM request summaries and refused runs only: when the most recent attempt or request this Activity counts was made (UTC). It advances as more arrive, so a poller can pick up a changed count by watching it. |
| `AggregationWindowStart` | `datetime` | Failed authentication events and SCIM request summaries only: the start of the 15-minute UTC window this Activity aggregates. Anything after the window ends is counted on a new Activity, so once the window has passed this one no longer changes. For a refused run it is when the pause began. |
| `ScimRequests` | `object` | SCIM request summaries only: what a SCIM client's requests did within the window. Empty for every other Activity. It has `Created`, `Updated`, `Deleted` and `Rejected`. |
| `StartedWhilePausedBy` | `string` | Who paused synchronisation, when this run was started while it was paused. Empty otherwise. |
| `StartedWhilePausedReason` | `string` | The reason given for that pause. Empty when `StartedWhilePausedBy` is. |
| `StartedWhilePausedActivityId` | `guid` | The Activity that recorded that pause, which history retention may have removed. Empty when `StartedWhilePausedBy` is. |
<!-- END GENERATED: Get-JIMActivityChildren -->

### Examples

```powershell title="Get the first page of child activities by parent ID"
Get-JIMActivityChildren -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890"
```

```powershell title="Get every child activity, paginating automatically"
Get-JIMActivityChildren -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" -All
```

```powershell title="Pipeline from Get-JIMActivity"
Get-JIMActivity -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" |
    Get-JIMActivityChildren
```

```powershell title="Inspect each step of a schedule execution"
Get-JIMActivity -Search "Nightly Sync Schedule" |
    Select-Object -First 1 |
    Get-JIMActivityChildren -All |
    Format-Table TargetName, Status, Created, Executed
```

```powershell title="Find failed child activities"
Get-JIMActivityChildren -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" -All |
    Where-Object { $_.Status -eq "FailedWithError" }
```

For each child's statistics, pipe the children to [`Get-JIMActivityStats`](activity-statistics.md#get-jimactivitystats):

```powershell title="Get statistics for each child activity"
Get-JIMActivityChildren -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" -All |
    ForEach-Object { Get-JIMActivityStats -Id $_.Id }
```
