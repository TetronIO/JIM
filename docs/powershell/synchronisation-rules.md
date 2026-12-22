---
title: Synchronisation Rules
description: "The cmdlets that list, create, change and delete Synchronisation Rules, and what deleting one does to the values it contributed."
type: reference
audience: automation-author
---

# Synchronisation Rules

Synchronisation Rules decide how values flow between a Connected System and the Metaverse. The cmdlets on this page list, create, change and delete them. A rule's [Attribute Flows](attribute-mappings.md), [scoping criteria](scoping-criteria.md), [Object Matching Rules](object-matching-rules.md) and [initial password](initial-password.md) have pages of their own. What each setting does is covered in [Synchronisation Rules](../configuration/synchronisation-rules.md).

```jim-diagram
archetype: decision
title: What Remove-JIMSyncRule does with the values a rule contributed
desc: 'When you delete a Synchronisation Rule with Remove-JIMSyncRule, a rule that contributes no Metaverse attribute values is deleted at once. A rule that does contribute values, and is deleted with -KeepContributedValues, is also deleted at once, and its values stay with no provenance, so nothing can ever recall them. Otherwise the deletion recalls them: the rule is disabled at once and a queued task withdraws its values, re-elects the other contributors and deletes the rule as its last step. Without -Wait the command returns once the recall is queued, with the ActivityId of the Activity that records the deletion and the recall, and the rule can still be read, disabled, until the recall finishes. With -Wait it returns once the recall has finished and the rule has gone.'
start: {label: Deleting a rule}
questions:
- {id: contrib, label: 'Does it contribute values?', sub: the confirmation says how many}
- {id: keep, label: '`-KeepContributedValues`?'}
- {id: wait, label: '`-Wait`?', sub: the recall is queued; the rule is disabled}
outcomes:
- {id: none, label: Deleted at once, sub: nothing to recall}
- {id: kept, label: 'Deleted at once, values kept', sub: 'no provenance: nothing can recall them'}
- {id: queued, label: Returns once queued, sub: '`ActivityId` to follow; the rule is still readable'}
- {id: gone, label: Returns when the rule has gone, sub: 'values recalled, other contributors re-elected'}
answers:
- {from: contrib, to: none, label: 'no'}
- {from: contrib, to: keep, label: 'yes'}
- {from: keep, to: kept, label: 'yes'}
- {from: keep, to: wait, label: 'no: recall them'}
- {from: wait, to: queued, label: 'no'}
- {from: wait, to: gone, label: 'yes'}
```

---
## :material-link-variant: Get-JIMSyncRule

Gets Synchronisation Rules: every rule by default, one by ID, or those matching the filters. The filters are the ones on the portal's Synchronisation Rules page: they combine with AND, and the values given to one filter combine with OR.

<!-- BEGIN GENERATED: Get-JIMSyncRule -->
### Syntax

```powershell
# List (default)
Get-JIMSyncRule [-ConnectedSystemId <int>] [-InputObject <PSCustomObject>] [-Name <string>] [-Direction <string[]>] [-ActionType <string[]>] [-Status <string[]>]

# ById
Get-JIMSyncRule -Id <int>

# ByConnectedSystemId
Get-JIMSyncRule [-ConnectedSystemId <int>] [-Name <string>] [-Direction <string[]>] [-ActionType <string[]>] [-Status <string[]>]

# ByConnectedSystemName
Get-JIMSyncRule [-ConnectedSystemName <string>] [-Name <string>] [-Direction <string[]>] [-ActionType <string[]>] [-Status <string[]>]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Id` | `int` | Yes (ById) |  | The ID of the Synchronisation Rule to get. |
| `ConnectedSystemId` | `int` | No (List, ByConnectedSystemId) |  | Returns only the rules for the Connected System with this ID. Accepts pipeline input by property name. |
| `ConnectedSystemName` | `string` | No (ByConnectedSystemName) |  | Returns only the rules for the Connected System with this name, matched exactly. |
| `InputObject` | `PSCustomObject` | No (List) |  | A Connected System from `Get-JIMConnectedSystem`, through the pipeline: returns only its rules, as `-ConnectedSystemId` would. Accepts pipeline input. |
| `Name` | `string` | No (List, ByConnectedSystemId, ByConnectedSystemName) |  | Returns only the rules whose name matches. Supports wildcards. |
| `Direction` | `string[]` | No (List, ByConnectedSystemId, ByConnectedSystemName) |  | Returns only the rules of these directions: Import for rules that flow values into the Metaverse, Export for rules that flow them out. One of `Import` or `Export`. |
| `ActionType` | `string[]` | No (List, ByConnectedSystemId, ByConnectedSystemName) |  | Returns only the rules that do one of these: Projects for import rules that create Metaverse Objects, Provisions for export rules that create Connected System Objects, and FlowOnly for rules that create nothing and only flow values. One of `Projects`, `Provisions` or `FlowOnly`. |
| `Status` | `string[]` | No (List, ByConnectedSystemId, ByConnectedSystemName) |  | Returns only the rules that are Enabled or Disabled. One of `Enabled` or `Disabled`. |

### Output

The matching rules, or with `-Id`, the one rule. Each carries what it is waiting on: an import rule's AwaitingSynchronisationChangeCount is the saved changes waiting for its Connected System's next synchronisation to process every object of the rule's Object Type, and an export rule's ExportReviewPendingCount is the Metaverse Objects of its type flagged for review against every export rule at the next synchronisation of any Connected System. Each is zero for the other direction.

| Property | Type | Description |
|----------|------|-------------|
| `Id` | `int` | The ID of the Synchronisation Rule. |
| `Name` | `string` | The name of the Synchronisation Rule. |
| `Description` | `string` | What the Synchronisation Rule is for, for administrators; empty when none is set. |
| `Created` | `datetime` | When the Synchronisation Rule was created (UTC). |
| `ConnectedSystemId` | `int` | The ID of the Connected System the rule synchronises with. |
| `ConnectedSystemName` | `string` | The name of that Connected System. |
| `ConnectedSystemObjectTypeId` | `int` | The ID of the Connected System Object Type the rule applies to. |
| `ConnectedSystemObjectTypeName` | `string` | The name of that Connected System Object Type. |
| `MetaverseObjectTypeId` | `int` | The ID of the Metaverse Object Type the rule applies to. |
| `MetaverseObjectTypeName` | `string` | The name of that Metaverse Object Type. |
| `Direction` | `string` | Import for a rule that flows values from the Connected System into the Metaverse, Export for one that flows them out to it. One of `NotSet`, `Import` or `Export`. |
| `ProvisionToConnectedSystem` | `bool` | Whether an export rule creates a Connected System Object for each Metaverse Object in its scope that has none; empty when it has not been set. |
| `ProjectToMetaverse` | `bool` | Whether an import rule creates a Metaverse Object for each Connected System Object in its scope that matches none; empty when it has not been set. |
| `Enabled` | `bool` | Whether the rule takes part in synchronisation; a disabled rule is skipped. |
| `EnforceState` | `bool` | For an export rule, whether a change imported from the Connected System re-evaluates the rule, so the value JIM exported is put back when the target drifts from it. Only meaningful on an export rule. |
| `OutboundDeprovisionAction` | `string` | For an export rule, what happens to a Connected System Object when its Metaverse Object leaves the rule's scope or is deleted: Disconnect breaks the join and leaves the object in the Connected System, Disable disables it there and then breaks the join, and Delete removes it from there. Only meaningful on an export rule. One of `Disconnect`, `Delete` or `Disable`. |
| `ConnectorSupportsDisable` | `bool` | Whether the Connector of the rule's Connected System can disable an account, so the rule may deprovision with Disable. |
| `InboundOutOfScopeAction` | `string` | For an import rule, what happens when a Connected System Object leaves the rule's scope: Disconnect breaks the join, and RemainJoined keeps the join and stops the values flowing. Only meaningful on an import rule. One of `RemainJoined` or `Disconnect`. |
| `OutboundOutOfScopeAction` | `string` | For an export rule, what happens to the values it wrote to a Connected System Object when a Metaverse Object leaves its scope and the Connected System Object stays: RecallValues clears them, and LeaveValues leaves them in place. Only meaningful on an export rule. One of `RecallValues` or `LeaveValues`. |
| `ReEnableOnReturn` | `bool` | For an export rule that deprovisions with Disable, whether an account JIM disabled is re-enabled when the rule covers its person again. An Attribute Flow that sets the account's enabled state decides it instead. Only meaningful on such a rule. |
| `AwaitingSynchronisationChangeCount` | `int` | For an import rule, how many saved changes (to this rule or to others on the same Connected System Object Type) are waiting for the Connected System's next synchronisation, which will then process every object of the rule's Connected System Object Type. Zero when none are, and for an export rule. |
| `ExportReviewPendingCount` | `int` | For an export rule, how many Metaverse Objects of the rule's Metaverse Object Type are flagged for review against every export rule at the next synchronisation of any Connected System. Zero when none are, and for an import rule. |
<!-- END GENERATED: Get-JIMSyncRule -->

### Examples

```powershell title="List all Synchronisation Rules"
Get-JIMSyncRule
```

```powershell title="Get a specific Synchronisation Rule by ID"
Get-JIMSyncRule -Id 5
```

```powershell title="Filter by name"
Get-JIMSyncRule -Name "Inbound*"
```

```powershell title="Get Synchronisation Rules for a Connected System"
Get-JIMSyncRule -ConnectedSystemName "Active Directory"
```

```powershell title="Find enabled outbound rules"
Get-JIMSyncRule -Direction Export -Status Enabled
```

```powershell title="Find the rules that create objects"
Get-JIMSyncRule -ActionType Projects, Provisions
```

```powershell title="Combine filters to audit one system"
Get-JIMSyncRule -ConnectedSystemName "Active Directory" -Direction Export -Status Disabled
```

```powershell title="Pipeline from Connected System ID"
$cs = Get-JIMConnectedSystem -Name "HR System"
Get-JIMSyncRule -ConnectedSystemId $cs.Id
```

```powershell title="Pipe Connected Systems straight in, and filter them"
Get-JIMConnectedSystem -Name "HR*" | Get-JIMSyncRule -Direction Import -Status Enabled
```

```powershell title="Find the rules waiting on a synchronisation"
Get-JIMSyncRule |
    Where-Object { $_.AwaitingSynchronisationChangeCount -gt 0 -or $_.ExportReviewPendingCount -gt 0 } |
    Select-Object Name, Direction, AwaitingSynchronisationChangeCount, ExportReviewPendingCount
```

---

## :material-plus-circle-outline: New-JIMSyncRule

Creates a Synchronisation Rule between a Connected System Object Type and a Metaverse Object Type. Add its [Attribute Flows](attribute-mappings.md#new-jimsyncrulemapping), [scoping criteria](scoping-criteria.md) and [Object Matching Rules](object-matching-rules.md) afterwards.

<!-- BEGIN GENERATED: New-JIMSyncRule -->
### Syntax

```powershell
# ById (default)
New-JIMSyncRule [-Name] <string> -ConnectedSystemId <int> -ConnectedSystemObjectTypeId <int> -MetaverseObjectTypeId <int> -Direction <string> [-Description <string>] [-ProjectToMetaverse] [-ProvisionToConnectedSystem] [-Enabled <bool>] [-OutboundDeprovisionAction <string>] [-InboundOutOfScopeAction <string>] [-OutboundOutOfScopeAction <string>] [-ReEnableOnReturn <bool>] [-ChangeReason <string>] [-PassThru] [-WhatIf] [-Confirm]

# ByName
New-JIMSyncRule [-Name] <string> -ConnectedSystemName <string> -ConnectedSystemObjectTypeId <int> -MetaverseObjectTypeId <int> -Direction <string> [-Description <string>] [-ProjectToMetaverse] [-ProvisionToConnectedSystem] [-Enabled <bool>] [-OutboundDeprovisionAction <string>] [-InboundOutOfScopeAction <string>] [-OutboundOutOfScopeAction <string>] [-ReEnableOnReturn <bool>] [-ChangeReason <string>] [-PassThru] [-WhatIf] [-Confirm]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Name` | `string` | Yes |  | The name of the Synchronisation Rule. Must be unique across JIM, ignoring case and surrounding spaces. Can be given by position, as the first argument. |
| `Description` | `string` | No |  | What the Synchronisation Rule is for, for administrators. |
| `ConnectedSystemId` | `int` | Yes (ById) |  | The ID of the Connected System the rule synchronises with. |
| `ConnectedSystemName` | `string` | Yes (ByName) |  | The name of the Connected System the rule synchronises with, matched exactly. |
| `ConnectedSystemObjectTypeId` | `int` | Yes |  | The ID of the Connected System Object Type the rule applies to. |
| `MetaverseObjectTypeId` | `int` | Yes |  | The ID of the Metaverse Object Type the rule applies to. |
| `Direction` | `string` | Yes |  | Import to flow values from the Connected System into the Metaverse, Export to flow them out to it. One of `Import` or `Export`. |
| `ProjectToMetaverse` | `switch` | No |  | On an import rule, creates a Metaverse Object for each Connected System Object in scope that matches none. |
| `ProvisionToConnectedSystem` | `switch` | No |  | On an export rule, creates a Connected System Object for each Metaverse Object in scope that has none. |
| `Enabled` | `bool` | No | `$true` | Whether the rule takes part in synchronisation. |
| `OutboundDeprovisionAction` | `string` | No |  | On an export rule, what happens to a Connected System Object when its Metaverse Object leaves the rule's scope or is deleted: Disconnect breaks the join and leaves the object in the Connected System, Disable disables it there and then breaks the join, and Delete removes it from there. Disable needs a Connector that can disable an account (SupportsDisable on `Get-JIMConnectorDefinition`). Disconnect when omitted. One of `Disconnect`, `Disable` or `Delete`. |
| `InboundOutOfScopeAction` | `string` | No |  | On an import rule, what happens when a Connected System Object leaves the rule's scope. Disconnect breaks the join; RemainJoined keeps the join and stops the values flowing. Disconnect when omitted. Refused on an export rule. One of `Disconnect` or `RemainJoined`. |
| `OutboundOutOfScopeAction` | `string` | No |  | On an export rule, what happens to the values the rule wrote to a Connected System Object when a Metaverse Object leaves its scope and the Connected System Object stays, because another rule manages it or takes it over, or it was joined on import. RecallValues clears them, except any another rule still writes; LeaveValues leaves them in place. RecallValues when omitted. Refused on an import rule. One of `RecallValues` or `LeaveValues`. |
| `ReEnableOnReturn` | `bool` | No |  | On an export rule that deprovisions with Disable, whether an account JIM disabled is re-enabled when the rule covers its person again. The account keeps its old password and any group memberships it still has. An Attribute Flow that sets the account's enabled state decides it instead. True when omitted. Refused on an import rule. |
| `ChangeReason` | `string` | No |  | An optional reason for the change, recorded against this Synchronisation Rule's change history. |
| `PassThru` | `switch` | No |  | Returns the rule created. |

### Output

With `-PassThru`, the rule created; otherwise nothing. Either way, any warning the save raised (for example, an Attribute Flow expression that reads an attribute the Object Type does not have) and any deletion source warning are written to the warning stream. AwaitingSynchronisation lists the Connected System Object Type an enabled import rule makes its Connected System's next synchronisation process in full, with how many objects that is and about how long it takes; it is empty for an export rule and for a rule created disabled, and a warning saying the same is written to the warning stream.

| Property | Type | Description |
|----------|------|-------------|
| `Warnings` | `string[]` | Non-blocking warnings the save raised about the rule's Attribute Flows and Scoping Criteria, for example that an Attribute Flow deriving a Metaverse attribute calls a function returning a different value each time it is evaluated, or that a Scoping Criterion the save left as it was is no longer valid. The save went ahead regardless. Always present; empty when there are none. |
| `DependentDerivedFlows` | `object[]` | The Metaverse-Derived Attribute Flows the save left with a missing input (for example by disabling the rule holding the last enabled contributor of an attribute they read). The save went ahead regardless; each flow's Missing Input Behaviour now decides what it contributes. Always present. Each has `MappingId`, `TargetMetaverseAttributeName`, `SyncRuleId`, `SyncRuleName`, `ConnectedSystemId`, `ConnectedSystemName` and `MissingInputs`. |
| `DeletionSourceWarning` | `string` | Set when the save took the rule into projecting into a Metaverse Object Type deleted When Authoritative Source Disconnected, from a Connected System that is not one of its authoritative sources: objects only this system holds will never be deleted, and those it shares with an authoritative source are deleted when that source disconnects. Empty when there is nothing to warn about, including for a rule that already projected. |
| `AwaitingSynchronisation` | `object[]` | The Connected System Object Types this save recorded as awaiting synchronisation. For each, the Connected System's next synchronisation, Delta or Full, processes every object of the type, not only the changed ones; the entry gives the Connected System and Object Type, how many objects that is, and about how long it takes at the speed of the Connected System's last Full Synchronisation (empty when it has never completed one). Always present; empty when the save recorded nothing: a change that needs no synchronisation, a rule that is switched off, and an export rule, whose change reaches existing objects through the review it flags instead. Each has `ConnectedSystemId`, `ConnectedSystemName`, `ConnectedSystemObjectTypeId`, `ObjectTypeName`, `ObjectCount` and `EstimatedDuration`. |
| `Id` | `int` | The ID of the Synchronisation Rule. |
| `Name` | `string` | The name of the Synchronisation Rule. |
| `Description` | `string` | What the Synchronisation Rule is for, for administrators; empty when none is set. |
| `Created` | `datetime` | When the Synchronisation Rule was created (UTC). |
| `ConnectedSystemId` | `int` | The ID of the Connected System the rule synchronises with. |
| `ConnectedSystemName` | `string` | The name of that Connected System. |
| `ConnectedSystemObjectTypeId` | `int` | The ID of the Connected System Object Type the rule applies to. |
| `ConnectedSystemObjectTypeName` | `string` | The name of that Connected System Object Type. |
| `MetaverseObjectTypeId` | `int` | The ID of the Metaverse Object Type the rule applies to. |
| `MetaverseObjectTypeName` | `string` | The name of that Metaverse Object Type. |
| `Direction` | `string` | Import for a rule that flows values from the Connected System into the Metaverse, Export for one that flows them out to it. One of `NotSet`, `Import` or `Export`. |
| `ProvisionToConnectedSystem` | `bool` | Whether an export rule creates a Connected System Object for each Metaverse Object in its scope that has none; empty when it has not been set. |
| `ProjectToMetaverse` | `bool` | Whether an import rule creates a Metaverse Object for each Connected System Object in its scope that matches none; empty when it has not been set. |
| `Enabled` | `bool` | Whether the rule takes part in synchronisation; a disabled rule is skipped. |
| `EnforceState` | `bool` | For an export rule, whether a change imported from the Connected System re-evaluates the rule, so the value JIM exported is put back when the target drifts from it. Only meaningful on an export rule. |
| `OutboundDeprovisionAction` | `string` | For an export rule, what happens to a Connected System Object when its Metaverse Object leaves the rule's scope or is deleted: Disconnect breaks the join and leaves the object in the Connected System, Disable disables it there and then breaks the join, and Delete removes it from there. Only meaningful on an export rule. One of `Disconnect`, `Delete` or `Disable`. |
| `ConnectorSupportsDisable` | `bool` | Whether the Connector of the rule's Connected System can disable an account, so the rule may deprovision with Disable. |
| `InboundOutOfScopeAction` | `string` | For an import rule, what happens when a Connected System Object leaves the rule's scope: Disconnect breaks the join, and RemainJoined keeps the join and stops the values flowing. Only meaningful on an import rule. One of `RemainJoined` or `Disconnect`. |
| `OutboundOutOfScopeAction` | `string` | For an export rule, what happens to the values it wrote to a Connected System Object when a Metaverse Object leaves its scope and the Connected System Object stays: RecallValues clears them, and LeaveValues leaves them in place. Only meaningful on an export rule. One of `RecallValues` or `LeaveValues`. |
| `ReEnableOnReturn` | `bool` | For an export rule that deprovisions with Disable, whether an account JIM disabled is re-enabled when the rule covers its person again. An Attribute Flow that sets the account's enabled state decides it instead. Only meaningful on such a rule. |
| `AwaitingSynchronisationChangeCount` | `int` | For an import rule, how many saved changes (to this rule or to others on the same Connected System Object Type) are waiting for the Connected System's next synchronisation, which will then process every object of the rule's Connected System Object Type. Zero when none are, and for an export rule. |
| `ExportReviewPendingCount` | `int` | For an export rule, how many Metaverse Objects of the rule's Metaverse Object Type are flagged for review against every export rule at the next synchronisation of any Connected System. Zero when none are, and for an import rule. |
<!-- END GENERATED: New-JIMSyncRule -->

### Examples

```powershell title="Create an import Synchronisation Rule with projection"
New-JIMSyncRule -Name "AD User Import" `
    -Description "Imports user accounts from Active Directory and projects new joiners into the Metaverse" `
    -ConnectedSystemId 1 `
    -ConnectedSystemObjectTypeId 3 `
    -MetaverseObjectTypeId 1 `
    -Direction Import `
    -ProjectToMetaverse `
    -PassThru
```

```powershell title="Create an export Synchronisation Rule by Connected System name"
New-JIMSyncRule -Name "AD User Export" `
    -ConnectedSystemName "Active Directory" `
    -ConnectedSystemObjectTypeId 3 `
    -MetaverseObjectTypeId 1 `
    -Direction Export `
    -ProvisionToConnectedSystem
```

```powershell title="Create an export Synchronisation Rule that deletes leavers from the target system"
New-JIMSyncRule -Name "AD User Export" `
    -ConnectedSystemId 2 `
    -ConnectedSystemObjectTypeId 3 `
    -MetaverseObjectTypeId 1 `
    -Direction Export `
    -ProvisionToConnectedSystem `
    -OutboundDeprovisionAction Delete
```

```powershell title="Create a disabled Synchronisation Rule"
New-JIMSyncRule -Name "HR Import (Draft)" `
    -ConnectedSystemId 2 `
    -ConnectedSystemObjectTypeId 5 `
    -MetaverseObjectTypeId 1 `
    -Direction Import `
    -Enabled $false
```

---

## :material-pencil-outline: Set-JIMSyncRule

Changes a Synchronisation Rule: its name and description, whether it is enabled, and how it projects, provisions and deprovisions. What you leave out stays as it is. Changes that leave a [Metaverse-Derived Attribute Flow](attribute-mappings.md#derived-attribute-flow-warnings) with a missing input, or that leave objects a Metaverse Object Type's deletion rule will never delete, go ahead with a warning rather than being refused.

<!-- BEGIN GENERATED: Set-JIMSyncRule -->
### Syntax

```powershell
# ById (default)
Set-JIMSyncRule -Id <int> [-Name <string>] [-Description <string>] [-ProjectToMetaverse <bool>] [-ProvisionToConnectedSystem <bool>] [-InboundOutOfScopeAction <string>] [-OutboundDeprovisionAction <string>] [-OutboundOutOfScopeAction <string>] [-ReEnableOnReturn <bool>] [-EnforceState <bool>] [-ChangeReason <string>] [-PreviewActivityId <guid>] [-SaveAnyway] [-AcceptNewResult] [-PassThru] [-WhatIf] [-Confirm]

# Disable
Set-JIMSyncRule -Id <int> -Disable [-Name <string>] [-Description <string>] [-ProjectToMetaverse <bool>] [-ProvisionToConnectedSystem <bool>] [-InboundOutOfScopeAction <string>] [-OutboundDeprovisionAction <string>] [-OutboundOutOfScopeAction <string>] [-ReEnableOnReturn <bool>] [-EnforceState <bool>] [-ChangeReason <string>] [-PreviewActivityId <guid>] [-SaveAnyway] [-AcceptNewResult] [-PassThru] [-WhatIf] [-Confirm]

# Enable
Set-JIMSyncRule -Id <int> -Enable [-Name <string>] [-Description <string>] [-ProjectToMetaverse <bool>] [-ProvisionToConnectedSystem <bool>] [-InboundOutOfScopeAction <string>] [-OutboundDeprovisionAction <string>] [-OutboundOutOfScopeAction <string>] [-ReEnableOnReturn <bool>] [-EnforceState <bool>] [-ChangeReason <string>] [-PreviewActivityId <guid>] [-SaveAnyway] [-AcceptNewResult] [-PassThru] [-WhatIf] [-Confirm]

# ByInputObject
Set-JIMSyncRule -InputObject <PSCustomObject> [-Name <string>] [-Description <string>] [-ProjectToMetaverse <bool>] [-ProvisionToConnectedSystem <bool>] [-InboundOutOfScopeAction <string>] [-OutboundDeprovisionAction <string>] [-OutboundOutOfScopeAction <string>] [-ReEnableOnReturn <bool>] [-EnforceState <bool>] [-ChangeReason <string>] [-PreviewActivityId <guid>] [-SaveAnyway] [-AcceptNewResult] [-PassThru] [-WhatIf] [-Confirm]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Id` | `int` | Yes (ById, Disable, Enable) |  | The ID of the Synchronisation Rule to change. Accepts pipeline input by property name. |
| `InputObject` | `PSCustomObject` | Yes (ByInputObject) |  | A Synchronisation Rule from `Get-JIMSyncRule`, through the pipeline. Accepts pipeline input. |
| `Name` | `string` | No |  | The new name of the Synchronisation Rule. Must be unique across JIM, ignoring case and surrounding spaces; its own name may change case. |
| `Description` | `string` | No |  | What the Synchronisation Rule is for, for administrators. `$null` or an empty string clears it. |
| `Enable` | `switch` | Yes (Enable) |  | Enables the rule, so it takes part in synchronisation. |
| `Disable` | `switch` | Yes (Disable) |  | Disables the rule, so synchronisation skips it. |
| `ProjectToMetaverse` | `bool` | No |  | On an import rule, whether it creates a Metaverse Object for each Connected System Object in scope that matches none. |
| `ProvisionToConnectedSystem` | `bool` | No |  | On an export rule, whether it creates a Connected System Object for each Metaverse Object in scope that has none. |
| `InboundOutOfScopeAction` | `string` | No |  | On an import rule, what happens when a Connected System Object leaves the rule's scope. Disconnect breaks the join; whether the values it contributed are recalled as well depends on the Connected System Object Type's settings and the Metaverse Object Type's deletion settings. RemainJoined keeps the join and stops the values flowing. One of `Disconnect` or `RemainJoined`. |
| `OutboundDeprovisionAction` | `string` | No |  | On an export rule, what happens to a Connected System Object when its Metaverse Object leaves the rule's scope or is deleted: Disconnect breaks the join and leaves the object in the Connected System, Disable disables it there and then breaks the join, and Delete removes it from there. Disable needs a Connector that can disable an account (SupportsDisable on `Get-JIMConnectorDefinition`). One of `Disconnect`, `Disable` or `Delete`. |
| `OutboundOutOfScopeAction` | `string` | No |  | On an export rule, what happens to the values the rule wrote to a Connected System Object when a Metaverse Object leaves its scope and the Connected System Object stays, because another rule manages it or takes it over, or it was joined on import. RecallValues clears them, except any another rule still writes; LeaveValues leaves them in place. Refused on an import rule. One of `RecallValues` or `LeaveValues`. |
| `ReEnableOnReturn` | `bool` | No |  | On an export rule that deprovisions with Disable, whether an account JIM disabled is re-enabled when the rule covers its person again. The account keeps its old password and any group memberships it still has. An Attribute Flow that sets the account's enabled state decides it instead. Refused on an import rule. |
| `EnforceState` | `bool` | No |  | On an export rule, whether a change imported from the Connected System re-evaluates the rule, so the value JIM exported is put back when the target drifts from it. |
| `ChangeReason` | `string` | No |  | An optional reason for the change, recorded against this Synchronisation Rule's change history. |
| `PreviewActivityId` | `guid` | No |  | The Configuration Change Preview this change was made after reading, as returned by `New-JIMConfigurationChangePreview -SyncRuleId`. Recorded on the change's Activity so "previewed, then applied" is auditable rather than a claim. |
| `SaveAnyway` | `switch` | No |  | Saves even though the change stops configuration test cases passing. Without it, or `-AcceptNewResult`, such a change is refused, nothing is saved, and the error names each case. Configuration History records the cases saved past, by name. |
| `AcceptNewResult` | `switch` | No |  | Takes what the configuration now gives as what each configuration test case that stopped passing expects, rewriting those cases, and saves. A case whose new result cannot be expected (it needs review, could not run, or its Scope cannot be determined) still refuses the change unless `-SaveAnyway` is given too. |
| `PassThru` | `switch` | No |  | Returns the rule as changed. |

### Output

With `-PassThru`, the rule as changed; otherwise nothing. Its warnings are written to the warning stream either way. AwaitingSynchronisation lists each Connected System Object Type an import rule's change makes its Connected System's next synchronisation, Delta or Full, process in full, with how many objects that is and about how long it takes; it is empty for an export rule and for a change that needs none, and a line for each type saying the same is written to the warning stream.

Properties as under [New-JIMSyncRule](#new-jimsyncrule).
<!-- END GENERATED: Set-JIMSyncRule -->

### Examples

```powershell title="Rename a Synchronisation Rule"
Set-JIMSyncRule -Id 5 -Name "AD User Import (Production)"
```

```powershell title="Set or update a Synchronisation Rule's description"
Set-JIMSyncRule -Id 5 -Description "Imports production user accounts from Active Directory"
```

```powershell title="Clear a Synchronisation Rule's description"
Set-JIMSyncRule -Id 5 -Description $null
```

```powershell title="Enable a Synchronisation Rule"
Set-JIMSyncRule -Id 5 -Enable
```

```powershell title="Disable a Synchronisation Rule"
Set-JIMSyncRule -Id 5 -Disable
```

```powershell title="Pipeline: disable all Synchronisation Rules for a Connected System"
Get-JIMSyncRule -ConnectedSystemName "HR System" | Set-JIMSyncRule -Disable
```

```powershell title="Enable projection on an existing import rule"
Set-JIMSyncRule -Id 5 -ProjectToMetaverse $true -PassThru
```

```powershell title="Preview, then set, the Deprovisioning Action on an export rule"
$preview = New-JIMConfigurationChangePreview -SyncRuleId 5 -OutboundDeprovisionAction Delete -Wait
Set-JIMSyncRule -Id 5 -OutboundDeprovisionAction Delete -EnforceState $true -PreviewActivityId $preview.ActivityId
```

```powershell title="Disable a rule and record why (shown in the change history)"
Set-JIMSyncRule -Id 12 -Disable -ChangeReason "Pausing during HR cutover (CHG0098)"
```

---

## :material-trash-can-outline: Remove-JIMSyncRule

Deletes a Synchronisation Rule, with its Attribute Flows, scoping criteria and Object Matching Rules.

When the rule's values are still in place, the deletion recalls them by default: the rule is disabled at once, and a queued task withdraws them and deletes the rule last; the command returns its Activity. An import rule's values are in the Metaverse, and other contributors are re-elected; an export rule's are on Connected System Objects other rules keep, and are cleared. `-KeepContributedValues` deletes the rule at once and leaves the values. A rule with nothing in place is deleted at once either way. The confirmation states the impact first.

To see what the deletion would do first, run [`New-JIMConfigurationChangePreview -SyncRuleId <id> -Deletion`](previews.md#new-jimconfigurationchangepreview) (with `-KeepContributedValues` if you will keep the values) and pass its `ActivityId` to `-PreviewActivityId`. The deletion's Activity then records the preview; one made with the other choice is refused, and one that a run or configuration change has since overtaken is recorded with a warning.

<!-- BEGIN GENERATED: Remove-JIMSyncRule -->
### Syntax

```powershell
# ById (default)
Remove-JIMSyncRule -Id <int> [-ChangeReason <string>] [-KeepContributedValues] [-PreviewActivityId <guid>] [-Force] [-Wait] [-Timeout <int>] [-PassThru] [-WhatIf] [-Confirm]

# ByInputObject
Remove-JIMSyncRule -InputObject <PSCustomObject> [-ChangeReason <string>] [-KeepContributedValues] [-PreviewActivityId <guid>] [-Force] [-Wait] [-Timeout <int>] [-PassThru] [-WhatIf] [-Confirm]
```

It asks for confirmation before it acts: `-WhatIf` shows what it would do, and `-Force` or `-Confirm:$false` skips the prompt.

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Id` | `int` | Yes (ById) |  | The ID of the Synchronisation Rule to delete. Accepts pipeline input by property name. |
| `InputObject` | `PSCustomObject` | Yes (ByInputObject) |  | A Synchronisation Rule from `Get-JIMSyncRule`, through the pipeline. Accepts pipeline input. |
| `ChangeReason` | `string` | No |  | An optional reason for the deletion, recorded against the change history. |
| `KeepContributedValues` | `switch` | No |  | Keeps the Metaverse attribute values the rule contributed, instead of recalling them, and deletes the rule at once. The kept values have no provenance, so nothing can ever recall them, and the other contributors to those attributes are not re-elected. |
| `PreviewActivityId` | `guid` | No |  | The id of the deletion impact preview read before deleting (the ActivityId of `New-JIMConfigurationChangePreview -SyncRuleId` <id> `-Deletion`), recorded on the deletion's Activity so the audit trail says what the deletion was expected to do. It must be a deletion preview of this rule made with the same `-KeepContributedValues` choice, or the deletion is refused and nothing is deleted. A preview that a later run or configuration change has overtaken is still recorded, with a warning saying so. |
| `Force` | `switch` | No |  | Suppresses the confirmation prompt, and the count of contributed values it states. |
| `Wait` | `switch` | No |  | Waits for a queued recall to finish, so the rule has gone when the command returns. Without it, the command returns once the recall is queued, and the rule can still be read, disabled, until the recall finishes. Has no effect when the rule is deleted at once. |
| `Timeout` | `int` | No |  | How many seconds `-Wait` waits before reporting an error; the recall carries on regardless. Without it, `-Wait` waits until the recall finishes. At least 1. |
| `PassThru` | `switch` | No |  | Returns the rule as it stood before the deletion. |

### Output

When the deletion recalls the values the rule contributed, what is being recalled and the deletion's Activity, which records the recall. Nothing when the rule is deleted at once. With `-PassThru`, the rule as it stood before the deletion as well.

**When the deletion recalls the values the rule contributed**:

| Property | Type | Description |
|----------|------|-------------|
| `ActivityId` | `guid` | The ID of the deletion's Activity: the Synchronisation Rule's Delete, attributed to whoever deleted it. It records the recall of the rule's values as the worker does it, and the deletion of the rule as its last step. |
| `RecallActivityId` | `guid` | Deprecated: the same value as the deletion's Activity ID; it will be removed in JIM 2.0. |
| `AffectedValueCount` | `int` | How many values the Synchronisation Rule contributed when the deletion was asked for: Metaverse attribute values for an import rule, and for an export rule the values it wrote to the Connected System Objects it covers or manages. |
| `AffectedObjectCount` | `int` | How many Metaverse Objects (import rule) or Connected System Objects (export rule) held at least one of those values. |
| `DependentDerivedFlows` | `object[]` | The Metaverse-Derived Attribute Flows on other Synchronisation Rules that the deletion leaves with a missing input, because an attribute they read lost its last enabled contributor. The rule is disabled at once, so they are affected from now. The deletion goes ahead regardless. Always present. Each has `MappingId`, `TargetMetaverseAttributeName`, `SyncRuleId`, `SyncRuleName`, `ConnectedSystemId`, `ConnectedSystemName` and `MissingInputs`. |
| `Warnings` | `string[]` | What the caller should be told that did not stop the deletion, for example that the preview it cited was out of date by the time the deletion was made. Empty when there is nothing to say. Always present. |

**With `-PassThru`**: properties as under [Get-JIMSyncRule](#get-jimsyncrule).
<!-- END GENERATED: Remove-JIMSyncRule -->

### Examples

```powershell title="Delete a Synchronisation Rule with confirmation"
Remove-JIMSyncRule -Id 5
```

```powershell title="Delete without confirmation"
Remove-JIMSyncRule -Id 5 -Force
```

```powershell title="Delete a contributing rule and monitor the recall"
$recall = Remove-JIMSyncRule -Id 5 -Force
Get-JIMActivity -Id $recall.ActivityId
```

```powershell title="Preview a deletion, then delete with the same choice"
$preview = New-JIMConfigurationChangePreview -SyncRuleId 5 -Deletion -Wait
$preview.ImpactCounts
if ($preview.IsComplete) {
    Remove-JIMSyncRule -Id 5 -PreviewActivityId $preview.ActivityId -Force
}
```

```powershell title="Delete a contributing rule and wait for the recall to land"
Remove-JIMSyncRule -Id 5 -Force -Wait
```

```powershell title="Delete a contributing rule, then reorder the survivors straight away"
Remove-JIMSyncRule -Id 5 -Force
Set-JIMMetaverseAttributePriority -AttributeId 12 -ObjectTypeId 3 -MappingId @(7, 9)
```

A rule whose recall is queued drops to the bottom of every Attribute Priority order it contributes to, so the
reorder need not wait for the recall and may leave the deleted rule's mapping out.

```powershell title="Delete a rule KEEPING the values it contributed"
Remove-JIMSyncRule -Id 5 -KeepContributedValues
```

Keeping severs the values' provenance: nothing records that the rule contributed them, so no future synchronisation can recall them. Only choose this when the values should outlive the rule.

```powershell title="Delete every disabled Synchronisation Rule for a Connected System"
Get-JIMSyncRule -ConnectedSystemName "Legacy HR" -Status Disabled |
    Remove-JIMSyncRule -Force
```

This deletes every rule the filter returns. Run it with `-WhatIf` in place of `-Force` first to see which.

Deleting a rule can leave a Metaverse-Derived Attribute Flow on another rule with a missing input; each one is written to the warning stream, as [Derived Attribute Flow warnings](attribute-mappings.md#derived-attribute-flow-warnings) describes.

---

## :material-book-open-variant-outline: See also

- [Synchronisation Rules](../configuration/synchronisation-rules.md): direction, scoping, object matching, projection, and attribute mappings
- [Attribute Mappings](attribute-mappings.md): the Attribute Flows on a Synchronisation Rule
- [Scoping Criteria](scoping-criteria.md): decide which objects a Synchronisation Rule processes
- [Object Matching Rules](object-matching-rules.md): match the objects a Synchronisation Rule processes to Metaverse Objects
- [Initial Password](initial-password.md): the password a Synchronisation Rule sets on the Connected System Objects it provisions
- [Generated Values](generated-values.md): the values a generated Attribute Flow issues, and the decisions they can wait on
- [Connected Systems](connected-systems.md): PowerShell cmdlets for managing Connected Systems
- [Metaverse](metaverse.md): find and read the Metaverse Objects the rules synchronise
