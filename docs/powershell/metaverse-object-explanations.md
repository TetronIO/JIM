---
title: Metaverse Object Explanations
description: "The cmdlets that explain a Metaverse Object: what changed it, where its values came from, and why it is connected where it is."
type: reference
audience: automation-author
---

# Metaverse Object Explanations

These cmdlets explain how a Metaverse Object came to be as it is: every change made to it, the source of each of its values, and why it is connected to some Connected Systems and not to others. Each takes the object's ID, or the object piped from [`Get-JIMMetaverseObject`](metaverse.md#get-jimmetaverseobject). To find or read Metaverse Objects, see [Metaverse](metaverse.md).

```jim-diagram
archetype: map
title: The cmdlets that explain a Metaverse Object
desc: 'From a Metaverse Object, which Get-JIMMetaverseObject finds, Get-JIMMetaverseObjectProvenance shows the source of each value, the Connected System and Synchronisation Rule it came from; Get-JIMMetaverseObjectConnection explains its joins, covering each Connected System Object joined to it, and with -IncludeNotConnected why it is not connected elsewhere; and Get-JIMMetaverseObjectChangeHistory lists its changes, newest first. Each box links to the cmdlet or page that covers it.'
nodes:
- {id: provenance, label: Provenance, link: '#get-jimmetaverseobjectprovenance', row: 0, col: 0}
- {id: mvo, label: Metaverse Object, link: 'metaverse.md#get-jimmetaverseobject', row: 0, col: 1}
- {id: connection, label: Connections, link: '#get-jimmetaverseobjectconnection', row: 0, col: 2}
- {id: cso, label: Connected System Objects, link: connected-system-objects.md, row: 0, col: 3}
- {id: history, label: Change history, link: '#get-jimmetaverseobjectchangehistory', row: 1, col: 1}
edges:
- {from: mvo, to: provenance, label: sources in}
- {from: mvo, to: connection, label: joins in}
- {from: connection, to: cso, label: cover its}
- {from: mvo, to: history, label: changes in}
```

---

## :material-history: Get-JIMMetaverseObjectChangeHistory

Gets a Metaverse Object's change history, newest first: who or what made each change, the Synchronisation Rule and Run Profile behind it, and the values it changed.

<!-- BEGIN GENERATED: Get-JIMMetaverseObjectChangeHistory -->
### Syntax

```powershell
# Page (default)
Get-JIMMetaverseObjectChangeHistory -Id <guid> [-Page <int>] [-PageSize <int>]

# All
Get-JIMMetaverseObjectChangeHistory -Id <guid> -All [-Force] [-PageSize <int>]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Id` | `guid` | Yes |  | The ID of the Metaverse Object. Accepts pipeline input by property name. |
| `All` | `switch` | Yes (All) |  | Returns every page of changes rather than one. It stops after 1,000 pages, about 50,000 changes at the default page size, with a warning; `-Force` reads on. Cannot be used with `-Page`. |
| `Force` | `switch` | No (All) |  | With `-All`, reads every page, past the 1,000-page limit. |
| `Page` | `int` | No (Page) | `1` | The page of changes to return, counting from 1. At least 1. |
| `PageSize` | `int` | No | `50` | How many changes each page holds. From 1 to 100. |

### Output

One object per change, newest first.

| Property | Type | Description |
|----------|------|-------------|
| `Id` | `guid` | The unique identifier of the change. |
| `ChangeType` | `string` | What the change did to the Metaverse Object. One of `NotSet`, `Added`, `Updated`, `Deleted`, `Projected`, `Joined`, `AttributeFlow`, `Disconnected`, `DisconnectedOutOfScope`, `OutOfScopeRetainJoin`, `DriftCorrection`, `Exported`, `Deprovisioned`, `NoChange`, `PendingExport`, `PendingExportConfirmed`, `Created` or `ExportScopeReview`. |
| `ChangeTime` | `datetime` | When the change was made (UTC). |
| `InitiatedByType` | `string` | The kind of principal that made the change: a User, an API key, or JIM itself (System). One of `NotSet`, `User`, `ApiKey`, `System` or `Anonymous`. |
| `InitiatedById` | `guid` | The unique identifier of the principal that made the change; empty for System. |
| `InitiatedByName` | `string` | The name of the principal that made the change, as it was then. |
| `ChangeInitiatorType` | `string` | What within JIM made the change, such as a Synchronisation Rule, a User or Example Data. One of `NotSet`, `User`, `WorkflowInstance`, `GroupMembershipRuleEvaluation`, `SynchronisationRule`, `ExampleData` or `System`. |
| `SyncRuleId` | `int` | The unique identifier of the Synchronisation Rule that made the change, when one did. |
| `SyncRuleName` | `string` | That Synchronisation Rule's name. |
| `ActivityRunProfileExecutionItemId` | `guid` | The Activity execution item that recorded the change, when a Run Profile made it. |
| `ActivityId` | `guid` | The Activity the change was made in, such as a synchronisation, a scheduled deletion or a sign-in. Empty when the Activity has since been removed by history retention, or for a change recorded before Activities were linked to changes. |
| `CsoId` | `guid` | The unique identifier of the Connected System Object whose synchronisation made the change, when one did. |
| `CsoExternalId` | `string` | That Connected System Object's external id, as it was then; kept after the object is deleted. |
| `ConnectedSystemId` | `int` | The unique identifier of the Connected System the Run Profile belonged to, when one made the change. |
| `ConnectedSystemName` | `string` | That Connected System's name. |
| `RunProfileName` | `string` | The name of the Run Profile that made the change, when one did. |
| `ConnectedSystemRunType` | `string` | The kind of Run Profile that made the change, when one did. One of `NotSet`, `FullImport`, `DeltaImport`, `FullSynchronisation`, `DeltaSynchronisation` or `Export`. |
| `AttributeChanges` | `object[]` | The attributes the change touched, each with the values it added and removed. Each has `AttributeName`, `AttributeType`, `AttributePlurality`, `AttributeId`, `ValueChanges` and `ValueChangeTotal`. |
<!-- END GENERATED: Get-JIMMetaverseObjectChangeHistory -->

Each value change under `AttributeChanges` names the Synchronisation Rule that contributed it, in `ContributedBySyncRuleId` and `ContributedBySyncRuleName`, because one change can carry values from several rules; both are empty when no rule contributed the value. `ContributedBySystemId` and `ContributedBySystemName` name that rule's Connected System, and are empty once the rule has been deleted, though its name survives. `IsGeneratedValue` is `$true` when a Generated Value Attribute Flow produced the value. `ContributedByKind` says what kind of source set the value (`SynchronisationRule`, `SignInClaim`, `System` or `Person`), and `ContributedByClaimType` names the claim for a value read from a sign-in token; both are empty for a change that recorded no source.

### Examples

```powershell title="Get the most recent page of changes"
Get-JIMMetaverseObjectChangeHistory -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890"
```

```powershell title="Page through every change for a Metaverse Object"
Get-JIMMetaverseObjectChangeHistory -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" -All
```

```powershell title="Pipe a Metaverse Object into the cmdlet"
Get-JIMMetaverseObject -ObjectTypeName "Group" -Search "Project-Alpha" |
    Get-JIMMetaverseObjectChangeHistory -All
```

---

## :material-map-marker-path: Get-JIMMetaverseObjectProvenance

Shows where a Metaverse Object's attribute values came from: which Connected System and Synchronisation Rule contributed each one, or that no contributor is recorded.

With just `-Id`, it summarises every attribute that holds a value. With `-AttributeName` or `-AttributeId`, it returns everything the portal's attribute inspector shows for that one attribute.

<!-- BEGIN GENERATED: Get-JIMMetaverseObjectProvenance -->
### Syntax

```powershell
# Summary (default)
Get-JIMMetaverseObjectProvenance -Id <guid>

# ByAttributeName
Get-JIMMetaverseObjectProvenance -Id <guid> -AttributeName <string>

# ByAttributeId
Get-JIMMetaverseObjectProvenance -Id <guid> -AttributeId <int>
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Id` | `guid` | Yes |  | The ID of the Metaverse Object. Accepts pipeline input by property name. |
| `AttributeName` | `string` | Yes (ByAttributeName) |  | The name of the attribute to inspect, matched exactly but ignoring case among the attributes the object holds a value for. An attribute it holds no value for is an error. Cannot be used with `-AttributeId`. |
| `AttributeId` | `int` | Yes (ByAttributeId) |  | The ID of the attribute to inspect. Cannot be used with `-AttributeName`. |

### Output

With just `-Id`, a summary: each attribute that holds a value, with the distinct origins of its values. With `-AttributeName` or `-AttributeId`, everything the portal's attribute inspector shows for that attribute.

**By default**:

| Property | Type | Description |
|----------|------|-------------|
| `MetaverseObjectId` | `guid` | The unique identifier of the Metaverse Object. |
| `Attributes` | `object[]` | One entry per attribute that holds a value, each with the distinct origins of its values, the most common first. Each has `AttributeId`, `AttributeName` and `Origins`. |

**With `-AttributeName` or `-AttributeId`**:

| Property | Type | Description |
|----------|------|-------------|
| `MetaverseObjectId` | `guid` | The unique identifier of the Metaverse Object. |
| `MetaverseObjectTypeId` | `int` | The unique identifier of the Metaverse Object's Object Type. |
| `AttributeId` | `int` | The unique identifier of the attribute. |
| `AttributeName` | `string` | The attribute's name. |
| `AttributeType` | `string` | The kind of value the attribute holds. One of `NotSet`, `Text`, `Number`, `DateTime`, `Binary`, `Reference`, `Guid`, `Boolean`, `LongNumber` or `Decimal`. |
| `AttributePlurality` | `string` | Whether the attribute holds one value or many. One of `SingleValued` or `MultiValued`. |
| `CurrentValues` | `object[]` | The values the attribute holds now, each with its origin; at most 50, CurrentValueTotalCount giving the full count. Each has `DisplayValue`, `ReferenceMetaverseObjectId`, `ReferenceTypeName`, `ReferenceTypePluralName` and `Origin`. |
| `CurrentValueTotalCount` | `int` | How many values the attribute holds, including any beyond the 50 CurrentValues lists. |
| `ContributingConnectedSystemObject` | `object` | The joined Connected System Object the current value came from; empty when none can be identified. It has `Id`, `ConnectedSystemId`, `ConnectedSystemName`, `TypeName`, `DisplayName` and `ExternalId`. |
| `LastSet` | `object` | The most recent recorded change that set the current value, with its Activity; empty when no change is recorded. It has `ChangeTime`, `ActivityId`, `ActivityRunProfileExecutionItemId`, `ActivityDescription`, `InitiatedByName` and `ChangeInitiatorType`. |
| `Sources` | `object[]` | Every Attribute Flow that can contribute to the attribute on this Object Type, in priority order, each with the value it would supply now and how that compares with the value in use. Each has `Rank`, `MappingId`, `SyncRuleId`, `SyncRuleName`, `ConnectedSystemId`, `ConnectedSystemName`, `IsExpression`, `IsGeneratedValue`, `Expression`, `State`, `CandidateValues` and `Note`. |
| `History` | `object[]` | The attribute's change history, newest first: at most 50 entries, HistoryTruncated saying whether there were more. Each has `Kind`, `Value`, `PreviousValue`, `SyncRuleId`, `SyncRuleName`, `ContributedByKind`, `ClaimType`, `IsGeneratedValue` and `Change`. |
| `HistoryTruncated` | `bool` | Whether History stops short of the attribute's full history. |
<!-- END GENERATED: Get-JIMMetaverseObjectProvenance -->

In the summary, each origin's `Kind` is `NotRecorded`, `SynchronisationRule`, `GeneratedValue`, `SignInClaim`, `System` or `SetByPerson`. A `GeneratedValue` origin still names its Connected System and Synchronisation Rule, and its `Corrected` is `$true` once JIM revised the value after a collision. A `SignInClaim` origin is a value JIM read from a sign-in token, and its `ClaimType` names the claim, such as `given_name`; a `System` origin is a value JIM set itself, such as the initial administrator's Type. Each `History` entry carries the same source as `ContributedByKind`, with `ClaimType` for a sign-in claim. For one attribute, each entry in `Sources` has a `State` saying how its value stands against the one in use: `InUse`, `Outranked`, `NoValue`, `NotJoined`, `Disabled` or `NotEvaluated`.

### Examples

```powershell title="Get the origin of every attribute holding a value"
Get-JIMMetaverseObjectProvenance -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890"
```

```powershell title="Get full provenance for one attribute by name"
Get-JIMMetaverseObjectProvenance -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" -AttributeName Department
```

```powershell title="List the Synchronisation Rules that could contribute to an attribute but are currently losing Attribute Priority"
(Get-JIMMetaverseObjectProvenance -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" -AttributeId 42).Sources |
    Where-Object State -eq 'Outranked'
```

```powershell title="Pipe a Metaverse Object into the cmdlet"
Get-JIMMetaverseObject -AttributeName "Account Name" -AttributeValue jsmith |
    Get-JIMMetaverseObjectProvenance
```

---

## :material-link-variant: Get-JIMMetaverseObjectConnection

Explains why a Metaverse Object is connected where it is, and why it is not connected elsewhere. It answers the same question as the Metaverse Object's Connections tab in the portal, in the same words; see [Why it is connected, and why it is not](../configuration/metaverse-objects.md#why-it-is-connected-and-why-it-is-not) for what each reason means.

For each Connected System Object joined to the Metaverse Object, it returns how the object was joined (the method, the Synchronisation Rule responsible, the date and the Activity) and the scoping of every relevant enabled Synchronisation Rule, evaluated now against current values. With `-IncludeNotConnected`, it also returns one entry per enabled export Synchronisation Rule whose Connected System holds no object joined to this one, with the reason, a one-line hint, what would change it, and a plain-text summary to paste into a ticket.

<!-- BEGIN GENERATED: Get-JIMMetaverseObjectConnection -->
### Syntax

```powershell
Get-JIMMetaverseObjectConnection -Id <guid> [-ConnectedSystemName <string>] [-IncludeNotConnected]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Id` | `guid` | Yes |  | The ID of the Metaverse Object. Accepts pipeline input by property name. |
| `ConnectedSystemName` | `string` | No |  | Returns only the entries for the Connected System with this name, matched exactly but ignoring case. Nothing matching is an error. |
| `IncludeNotConnected` | `switch` | No |  | Also explains each enabled export Synchronisation Rule whose Connected System holds no object joined to this one. |

### Output

One object per entry: each joined Connected System Object and, with `-IncludeNotConnected`, each export Synchronisation Rule that has not connected. Every entry has the same properties, so the two can be listed, filtered and sorted together. Values of credential attributes are withheld.

| Property | Type | Description |
|----------|------|-------------|
| `MetaverseObjectId` | `guid` | The unique identifier of the Metaverse Object. |
| `MetaverseObjectName` | `string` | The Metaverse Object's display name. |
| `ConnectedSystem` | `string` | The Connected System's name. |
| `ConnectedSystemId` | `int` | The unique identifier of the Connected System. |
| `Connected` | `bool` | `$true` for a joined Connected System Object, `$false` for an export Synchronisation Rule that has not connected. |
| `Object` | `string` | The joined Connected System Object's identifier as the portal's Connections tab shows it: its Secondary External ID (for an LDAP Connected System, its distinguished name) where it has one, otherwise its External ID, falling back to the value a queued Pending Export will assign; empty when not connected. |
| `ConnectedSystemObjectId` | `guid` | The unique identifier of the joined Connected System Object; empty when not connected. |
| `ExternalId` | `string` | The joined object's External ID; empty when it has none yet or when not connected. |
| `SecondaryExternalId` | `string` | The joined object's Secondary External ID; empty when its Connected System has none, it has no value yet, or when not connected. |
| `PendingExternalId` | `string` | The External ID a queued Pending Export will give the joined object, where it has none yet; empty otherwise. |
| `PendingSecondaryExternalId` | `string` | The Secondary External ID a queued Pending Export will give the joined object, where it has none yet; empty otherwise. |
| `ObjectType` | `string` | The Connected System Object Type's name. |
| `Role` | `string` | Source, Target, Source and Target or None, from the enabled Synchronisation Rules for that Connected System and Object Type; always Target when not connected. |
| `State` | `string` | For a connection, its state, such as InSync or UpdatePending; when not connected, why: NotInScope, ProvisioningDisabled, RuleMisconfigured or NotYetProvisioned. |
| `SyncRule` | `string` | The export Synchronisation Rule that has not connected; empty for a connection. |
| `Join` | `object` | For a connection, how it was joined: JoinType, Method, DateJoined, SyncRuleId, SyncRuleName, Source, Description, ActivityId and RunProfileExecutionItemId. |
| `Hint` | `string` | When not connected, a one-line hint at what would change it. |
| `BulletsTitle` | `string` | When not connected, the heading for Bullets. |
| `Bullets` | `string[]` | When not connected, what would change it, a line each. |
| `Summary` | `string` | When not connected, a plain-text summary to paste into a ticket. |
| `Scoping` | `object[]` | One explanation per relevant Synchronisation Rule, evaluated now against current values: SyncRuleName, Direction, Outcome, Hint, Groups and Criteria, each criterion with Path, Met, Outcome, AttributeName, ComparisonType, Expected, Actual, ValueCount, Description and ActualDescription; an expression criterion adds Expression, ExpressionInputs (each attribute it read, with Accessor, Values, ValueCount and Masked) and, when it could not be evaluated, FailureReason. |
| `Conflicts` | `object[]` | For a connection, the export Synchronisation Rules that cannot connect because it holds the slot. |
| `EvaluatedAt` | `datetime` | When JIM evaluated the explanations (UTC). |
<!-- END GENERATED: Get-JIMMetaverseObjectConnection -->

`Join.Method` is `Projection`, `Provisioning`, `InboundMatching` or `ExportMatching`, and `Join.Source` says whether JIM recorded the join (`Recorded`), worked it out from Activity history (`Derived`), or has no record of it (`NotRecorded`). A join made by matching also carries `ObjectMatchingRuleId` and `MatchValue`, what it matched on. Each `Scoping` entry's `Outcome` is `InScope`, `OutOfScope` or `Undetermined`.

A criterion's `Path` locates it in the criteria tree: the top-level group's position, then each child's position within its group, counting from 1 and criteria before child groups, so `1.3.2` is the second child of the third child of the first top-level group. A criterion on a credential attribute has `Masked` set to `$true`, and its `Expected` and `Actual` are empty.

### Examples

```powershell title="See where a Metaverse Object is connected, and why it is not connected elsewhere"
Get-JIMMetaverseObjectConnection -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" -IncludeNotConnected |
    Format-Table ConnectedSystem, Connected, State, Hint
```

```powershell title="Copy the explanation for one Connected System into a ticket"
(Get-JIMMetaverseObjectConnection -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" -IncludeNotConnected -ConnectedSystemName "Finance App").Summary
```

```powershell title="List every scoping criterion the Metaverse Object currently fails"
Get-JIMMetaverseObjectConnection -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890" -IncludeNotConnected |
    ForEach-Object { $_.Scoping } |
    ForEach-Object { $_.Criteria } |
    Where-Object { -not $_.Met } |
    Format-Table Path, Description, ActualDescription
```

```powershell title="See how each connection was joined"
Get-JIMMetaverseObject -AttributeName "Account Name" -AttributeValue jsmith |
    Get-JIMMetaverseObjectConnection |
    Format-Table ConnectedSystem, Object, @{ Name = 'Joined'; Expression = { $_.Join.Description } }
```

```powershell title="Report everyone of a type who is out of scope of an export rule, and why"
Get-JIMMetaverseObject -ObjectTypeName "User" -All |
    Get-JIMMetaverseObjectConnection -IncludeNotConnected -ConnectedSystemName "Finance App" -ErrorAction SilentlyContinue |
    Where-Object { $_.State -eq 'NotInScope' } |
    Format-Table MetaverseObjectName, SyncRule, Hint
```

---

## :material-book-open-variant-outline: See also

- [Metaverse](metaverse.md): find and read the Metaverse Objects these cmdlets explain
- [Metaverse Objects](../configuration/metaverse-objects.md): the same explanations in the portal
- [Attribute Priority](../concepts/attribute-priority.md): how JIM chooses between sources for the same attribute
- [Connected System Objects](connected-system-objects.md): read the objects a Metaverse Object is joined to, and their own change history
- [History](history.md): search changes across Metaverse Objects, and read every value a large change recorded
- [Execution Items](execution-items.md): what one run did to an object, and why
