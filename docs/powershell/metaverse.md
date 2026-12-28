---
title: Metaverse
description: "The cmdlets that find and read Metaverse Objects, remove values an attribute has kept, and list pending deletions."
type: reference
audience: automation-author
---

# Metaverse

The Metaverse is the central identity store in JIM. These cmdlets find and read Metaverse Objects, remove values an Accumulate attribute has kept, and review the Metaverse Objects pending deletion. To see what changed a Metaverse Object, where its values came from, or why it is connected where it is, use the [Metaverse Object Explanations](metaverse-object-explanations.md) cmdlets. A Metaverse Object's password is set with the [Password Synchronisation](password-synchronisation.md#set-jimmetaverseobjectpassword) cmdlets, and the values JIM generated for it are listed with the [Generated Values](generated-values.md) cmdlets. The Metaverse schema is managed with the [Metaverse Object Type](metaverse-object-types.md) and [Metaverse Attribute](metaverse-attributes.md) cmdlets.

```jim-diagram
archetype: map
title: The cmdlets that find a Metaverse Object, and what to do with it next
desc: 'Search-JIMMetaverseObject runs a Predefined Search and returns each match in summary, quickly at scale; pick one, and Get-JIMMetaverseObject gets that Metaverse Object in full. A Metaverse Object may hold kept values, which an Accumulate attribute has kept and Remove-JIMMetaverseObjectAttributeValue removes; it may await deletion, which Get-JIMPendingDeletion lists; and it is explained by the cmdlets on Metaverse Object Explanations, which show its changes, the source of its values and its connections. Each box links to the cmdlet or page that covers it.'
nodes:
- {id: search, label: Predefined Search, link: predefined-searches.md, row: 0, col: 0}
- {id: results, label: Search results, link: '#search-jimmetaverseobject', row: 0, col: 1}
- {id: kept, label: Kept values, link: '#remove-jimmetaverseobjectattributevalue', row: 1, col: 0}
- {id: mvo, label: Metaverse Object, link: '#get-jimmetaverseobject', row: 1, col: 1}
- {id: explanations, label: Explanations, link: metaverse-object-explanations.md, row: 1, col: 2}
- {id: pending, label: Pending deletion, link: '#get-jimpendingdeletion', row: 2, col: 1}
edges:
- {from: search, to: results, label: returns}
- {from: results, to: mvo, label: pick one}
- {from: mvo, to: kept, label: may hold}
- {from: mvo, to: explanations, label: explained by}
- {from: mvo, to: pending, label: may await}
```

---

## :material-magnify: Search-JIMMetaverseObject

Runs a [Predefined Search](predefined-searches.md), returning each match in summary with the attributes the search lists. It stays fast beyond 100,000 objects, so use it for lists; use [`Get-JIMMetaverseObject`](#get-jimmetaverseobject) for full objects or chosen attributes.

<!-- BEGIN GENERATED: Search-JIMMetaverseObject -->
### Syntax

```powershell
# List (default)
Search-JIMMetaverseObject -PredefinedSearchUri <string> [-Search <string>] [-HasAttribute <string>] [-SortBy <string>] [-SortDirection <string>] [-Page <int>] [-PageSize <int>]

# ListAll
Search-JIMMetaverseObject -PredefinedSearchUri <string> -All [-Search <string>] [-HasAttribute <string>] [-SortBy <string>] [-SortDirection <string>] [-Force] [-PageSize <int>]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `PredefinedSearchUri` | `string` | Yes |  | The URI of the Predefined Search to run, such as users or groups. It decides which Object Type is searched and which attributes are returned. |
| `Search` | `string` | No |  | Text to look for in the objects' text attribute values, ignoring case; part of a value is enough. |
| `HasAttribute` | `string` | No |  | Returns only the objects that hold a value for this Metaverse Attribute, named exactly but ignoring case. A multi-valued attribute counts once. A name JIM does not recognise returns nothing. |
| `SortBy` | `string` | No |  | The attribute to sort by, or object-updated for when objects last changed. Objects sort by creation date without it. |
| `SortDirection` | `string` | No | `'desc'` | The sort order. desc is the default. One of `asc` or `desc`. |
| `All` | `switch` | Yes (ListAll) |  | Returns every page of results rather than one. It stops after 1,000 pages, about 100,000 objects at the default page size, with a warning; `-Force` reads on. Cannot be used with `-Page`. |
| `Force` | `switch` | No (ListAll) |  | With `-All`, reads every page, past the 1,000-page limit. |
| `Page` | `int` | No (List) | `1` | The page of results to return, counting from 1. At least 1. |
| `PageSize` | `int` | No | `100` | How many objects each page holds. From 1 to 100. |

### Output

One object in summary per match, with its display name, Object Type and the attributes the Predefined Search lists.

| Property | Type | Description |
|----------|------|-------------|
| `Id` | `guid` | The unique identifier (GUID) of the Metaverse Object. |
| `Created` | `datetime` | When the object was created. |
| `LastUpdated` | `datetime` | When an attribute value last changed (UTC); empty for no known change. |
| `DisplayName` | `string` | The display name of the object (always included). |
| `Status` | `string` | The current status of the object. One of `Normal` or `Obsolete`. |
| `Type` | `object` | The Metaverse Object Type, with its Id and Name. It has `Id` and `Name`. |
| `Attributes` | `object` | The object's other attribute values, keyed by attribute name: the attributes the request named, or for a Predefined Search, the attributes the search lists. Each value has its natural type: text, a number, a boolean, an ISO-8601 date and time, a GUID, or base64 for Binary; a Reference holds the referenced Metaverse Object's ID as a GUID. A multi-valued attribute shows one of its values (the last). DisplayName is not included, as it has its own property. |
<!-- END GENERATED: Search-JIMMetaverseObject -->

### Examples

```powershell title="Search for users"
Search-JIMMetaverseObject -PredefinedSearchUri "users"
```

```powershell title="Search with a query"
Search-JIMMetaverseObject -PredefinedSearchUri "users" -Search "Smith"
```

```powershell title="Get all users with auto-pagination"
Search-JIMMetaverseObject -PredefinedSearchUri "users" -All
```

```powershell title="Get all users, overriding the -All safety cap for a very large result set"
# -All stops after 1000 pages (~100,000 objects) by default; -Force fetches everything up to the
# API's maximum retrieval depth of 1,000,000 rows.
Search-JIMMetaverseObject -PredefinedSearchUri "users" -All -Force
```

```powershell title="Find users that hold a value for an attribute"
Search-JIMMetaverseObject -PredefinedSearchUri "users" -HasAttribute "costCentre"
```

```powershell title="Sort groups by display name"
Search-JIMMetaverseObject -PredefinedSearchUri "groups" -SortBy "Display Name" -SortDirection asc
```

```powershell title="List the users that changed most recently"
Search-JIMMetaverseObject -PredefinedSearchUri "users" -SortBy "object-updated"
```

---

## :material-hub-outline: Get-JIMMetaverseObject

Gets Metaverse Objects: one by ID, or a page of them filtered by Object Type, display name or an attribute's value, or how many match.

<!-- BEGIN GENERATED: Get-JIMMetaverseObject -->
### Syntax

```powershell
# List (default)
Get-JIMMetaverseObject [-ObjectTypeId <int>] [-ObjectTypeName <string>] [-Search <string>] [-AttributeName <string>] [-AttributeValue <string>] [-Attributes <string[]>] [-Page <int>] [-PageSize <int>]

# ById
Get-JIMMetaverseObject -Id <guid>

# Count
Get-JIMMetaverseObject -Count [-ObjectTypeId <int>] [-ObjectTypeName <string>] [-Search <string>] [-AttributeName <string>] [-AttributeValue <string>]

# ListAll
Get-JIMMetaverseObject -All [-ObjectTypeId <int>] [-ObjectTypeName <string>] [-Search <string>] [-AttributeName <string>] [-AttributeValue <string>] [-Attributes <string[]>] [-Force] [-PageSize <int>]
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `Id` | `guid` | Yes (ById) |  | The ID of the Metaverse Object to get. Accepts pipeline input by property name. |
| `ObjectTypeId` | `int` | No (List, Count, ListAll) |  | Returns only the objects of the Object Type with this ID. |
| `ObjectTypeName` | `string` | No (List, Count, ListAll) |  | Returns only the objects of the Object Type with this name. |
| `Search` | `string` | No (List, Count, ListAll) |  | Returns only the objects whose display name matches. Supports wildcards. |
| `AttributeName` | `string` | No (List, Count, ListAll) |  | Returns only the objects whose value for this attribute matches `-AttributeValue`. Give both together. |
| `AttributeValue` | `string` | No (List, Count, ListAll) |  | The value `-AttributeName` must match: exactly, but ignoring case. The _ and % characters match only themselves. |
| `Attributes` | `string[]` | No (List, ListAll) |  | The attributes to include with each object, by name; "*" includes them all. DisplayName is always included. |
| `All` | `switch` | Yes (ListAll) |  | Returns every page of results rather than one. It stops after 1,000 pages, about 100,000 objects at the default page size, with a warning; `-Force` reads on. Cannot be used with `-Page`. |
| `Force` | `switch` | No (ListAll) |  | With `-All`, reads every page, past the 1,000-page limit. |
| `Count` | `switch` | Yes (Count) |  | Returns only the number of matching objects. |
| `Page` | `int` | No (List) | `1` | The page of results to return, counting from 1. At least 1. |
| `PageSize` | `int` | No (List, ListAll) | `100` | How many objects each page holds. From 1 to 100. |

### Output

By default, one page of matching objects, each in summary. With `-Id`, the Metaverse Object in full: its values, where each came from, and the Connected System Objects joined to it. With `-Count`, the number of matching objects.

The object in full also carries ExportReviewPending: whether it is flagged for review against every export Synchronisation Rule, which the next synchronisation of any Connected System carries out.

**By default, or with `-All`**: properties as under [Search-JIMMetaverseObject](#search-jimmetaverseobject).

**With `-Id`**:

| Property | Type | Description |
|----------|------|-------------|
| `Id` | `guid` | The unique identifier of the Metaverse Object. |
| `Created` | `datetime` | When the Metaverse Object was created (UTC). |
| `LastUpdated` | `datetime` | When the Metaverse Object last changed (UTC). |
| `CreatedByType` | `string` | The kind of principal behind the earliest recorded change (User, ApiKey or System), with CreatedById and CreatedByName; empty when no change history is recorded, as when change tracking is off or the history has been purged. One of `NotSet`, `User`, `ApiKey`, `System` or `Anonymous`. |
| `CreatedById` | `guid` | The unique identifier of the principal behind the earliest recorded change; empty when no change history is recorded. |
| `CreatedByName` | `string` | The name of the principal behind the earliest recorded change, as it was then. |
| `LastUpdatedByType` | `string` | The kind of principal behind the latest recorded change (User, ApiKey or System), with LastUpdatedById and LastUpdatedByName; empty when no change history is recorded. One of `NotSet`, `User`, `ApiKey`, `System` or `Anonymous`. |
| `LastUpdatedById` | `guid` | The unique identifier of the principal behind the latest recorded change; empty when no change history is recorded. |
| `LastUpdatedByName` | `string` | The name of the principal behind the latest recorded change, as it was then. |
| `DisplayName` | `string` | The Metaverse Object's display name; empty when it has none. |
| `Status` | `string` | Whether the Metaverse Object is in use (Normal) or has been marked Obsolete. One of `Normal` or `Obsolete`. |
| `Origin` | `string` | How the Metaverse Object came to exist: Projected from a Connected System Object, or Internal, created in JIM itself. JIM never deletes an Internal object automatically. One of `Projected` or `Internal`. |
| `LastConnectorDisconnectedDate` | `datetime` | When the last Connected System Object was disconnected from the Metaverse Object (UTC); empty while one is still joined. |
| `IsPendingDeletion` | `bool` | Whether the Metaverse Object is due to be deleted under its Object Type's deletion rule. |
| `ExportReviewPending` | `bool` | Whether the Metaverse Object is flagged for review against every export Synchronisation Rule. The next synchronisation of any Connected System carries the review out, whichever Connected System it is for. |
| `DeletionEligibleDate` | `datetime` | When the Metaverse Object becomes due for deletion, once its grace period ends (UTC); empty when it is not pending deletion. |
| `DeletionTriggeredBySystemName` | `string` | The Connected System whose disconnection made the Metaverse Object pending deletion. Empty when it is not pending deletion, when no single system triggered it (its last connection went without one), or when the deletion was scheduled before JIM recorded the trigger. |
| `Type` | `object` | The Metaverse Object Type, with its Id and Name. It has `Id` and `Name`. |
| `AttributeValues` | `object[]` | Every value the Metaverse Object holds, one entry per value, each with the attribute it belongs to and the Connected System and Synchronisation Rule that contributed it. Each has `Id`, `AttributeId`, `AttributeName`, `AttributeType`, `AttributePlurality`, `StringValue`, `DateTimeValue`, `IntValue`, `LongValue`, `DecimalValue`, `ByteValue`, `GuidValue`, `BoolValue`, `ReferenceValueId`, `ReferenceValueDisplayName`, `ContributedBySystemId`, `ContributedBySystemName`, `ContributedBySyncRuleId`, `ContributedBySyncRuleName`, `ContributedByKind`, `ContributedByClaimType` and `NullValue`. |
| `ConnectedSystemObjects` | `object[]` | Every Connected System Object joined to the Metaverse Object, with how it was joined and the state of its connection, as the portal's Connections tab shows them. Each has `Id`, `ConnectedSystemId`, `ConnectedSystemName`, `DisplayName`, `ExternalId`, `SecondaryExternalId`, `PendingExternalId`, `PendingSecondaryExternalId`, `ObjectTypeName`, `JoinType`, `DateJoined`, `Status`, `State`, `IsSource`, `IsTarget`, `PendingAttributeChangeCount`, `Created` and `LastUpdated`. |

**With `-Count`**: an `int`.
<!-- END GENERATED: Get-JIMMetaverseObject -->

With `-Id`, each entry in `AttributeValues` says where its value came from: `ContributedBySystemId` and `ContributedBySystemName` name the Connected System, and `ContributedBySyncRuleId` and `ContributedBySyncRuleName` the Synchronisation Rule that won [Attribute Priority](../concepts/attribute-priority.md). A value set outside synchronisation says so in `ContributedByKind`: `SignInClaim` for a value read from a sign-in token, with the claim in `ContributedByClaimType`, or `System` for a value JIM set itself. An entry whose `NullValue` is `$true` is an asserted null: a source's deliberate statement that the attribute has no value, carrying provenance only. Treat it as no value, though it is not the same as the attribute having no entry at all.

Each entry in `ConnectedSystemObjects` carries what the portal's Connections tab shows. `IsSource` and `IsTarget` say whether an enabled import or export Synchronisation Rule exists for that object's Connected System and Object Type, so an object can be both, or neither. `State` combines the object's status with any queued Pending Export: `InSync`, `UpdatePending`, `ProvisioningExportPending`, `ProvisioningAwaitingConfirmation`, `DeletePending`, `ExportFailed` or `Obsolete`. `PendingAttributeChangeCount` is filled in only for `UpdatePending`.

### Examples

```powershell title="Get a Metaverse Object by ID"
Get-JIMMetaverseObject -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890"
```

```powershell title="Search for Users by display name"
Get-JIMMetaverseObject -ObjectTypeName "User" -Search "Smith*" -Attributes @("Display Name", "Mail")
```

```powershell title="Find objects by attribute value"
Get-JIMMetaverseObject -AttributeName "Employee Id" -AttributeValue "12345" -Attributes @("Display Name", "Department")
```

```powershell title="Retrieve all Group objects with auto-pagination"
Get-JIMMetaverseObject -ObjectTypeName "Group" -All -Attributes @("Display Name", "Member")
```

```powershell title="Fetch a very large Metaverse, overriding the -All safety cap"
# -All stops after 1000 pages (~100,000 objects) by default; -Force fetches everything up to the
# API's maximum retrieval depth of 1,000,000 rows.
Get-JIMMetaverseObject -ObjectTypeName "User" -All -Force
```

```powershell title="See which Connected Systems a Metaverse Object is joined to, and how"
(Get-JIMMetaverseObject -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890").ConnectedSystemObjects |
    Format-Table ConnectedSystemName, ObjectTypeName, JoinType, State, IsSource, IsTarget
```

```powershell title="Find a Metaverse Object's Connected System Objects whose export has failed"
(Get-JIMMetaverseObject -Id "a1b2c3d4-e5f6-7890-abcd-ef1234567890").ConnectedSystemObjects |
    Where-Object { $_.State -eq "ExportFailed" }
```

```powershell title="Page through results manually"
Get-JIMMetaverseObject -ObjectTypeName "User" -Page 3 -PageSize 50
```

---

## :material-playlist-remove: Remove-JIMMetaverseObjectAttributeValue

Removes values an [Accumulate](../concepts/attribute-priority.md#removing-values-an-accumulate-attribute-has-kept) attribute has kept, such as entries for deleted accounts. A value a Synchronisation Rule still supplies is refused, naming the rule. The removal is all or nothing and recorded under an Activity.

<!-- BEGIN GENERATED: Remove-JIMMetaverseObjectAttributeValue -->
### Syntax

```powershell
# ByAttributeName (default)
Remove-JIMMetaverseObjectAttributeValue -MetaverseObjectId <guid> -AttributeName <string> [-Value <string[]>] [-ValueId <guid[]>] [-Force] [-WhatIf] [-Confirm]

# ByAttributeId
Remove-JIMMetaverseObjectAttributeValue -MetaverseObjectId <guid> -AttributeId <int> [-Value <string[]>] [-ValueId <guid[]>] [-Force] [-WhatIf] [-Confirm]
```

It asks for confirmation before it acts: `-WhatIf` shows what it would do, and `-Force` or `-Confirm:$false` skips the prompt.

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `MetaverseObjectId` | `guid` | Yes |  | The ID of the Metaverse Object. |
| `AttributeName` | `string` | Yes (ByAttributeName) |  | The name of the attribute in Accumulate mode. |
| `AttributeId` | `int` | Yes (ByAttributeId) |  | The ID of the attribute in Accumulate mode. |
| `Value` | `string[]` | No |  | The values to remove, by their text: text exactly as held, including case; numbers in invariant form; dates as ISO 8601; a Guid in its hyphenated form; True or False. |
| `ValueId` | `guid[]` | No |  | The values to remove, by the value id shown on each of the Metaverse Object's attribute values. |
| `Force` | `switch` | No |  | Suppresses the confirmation prompt. |

### Output

The values removed and the Activity recording the removal.

| Property | Type | Description |
|----------|------|-------------|
| `ActivityId` | `guid` | The Activity recording the removal. |
| `RemovedValues` | `string[]` | The values removed, as text. |
| `Removed` | `object[]` | The removed values, each with the Synchronisation Rule and Connected System that contributed it, as JIM held it. Each has `Id`, `Value`, `ContributedBySyncRuleId` and `ContributedBySystemId`. |
<!-- END GENERATED: Remove-JIMMetaverseObjectAttributeValue -->

### Examples

```powershell title="Remove one kept entry from an audit log"
Remove-JIMMetaverseObjectAttributeValue -MetaverseObjectId 'b5e1c1a2-3f4d-4e5f-8a9b-0c1d2e3f4a5b' -AttributeName 'Account Audit Log' -Value 'AD|S-1-5-21-1004|sAMAccountName=jsmith'
```

---

## :material-delete-clock-outline: Get-JIMPendingDeletion

Gets the Metaverse Objects pending deletion: a page of them, how many there are, or a summary of where their deletions stand.

<!-- BEGIN GENERATED: Get-JIMPendingDeletion -->
### Syntax

```powershell
# List (default)
Get-JIMPendingDeletion [-ObjectTypeId <int>] [-Page <int>] [-PageSize <int>]

# Count
Get-JIMPendingDeletion -Count [-ObjectTypeId <int>]

# Summary
Get-JIMPendingDeletion -Summary
```

### Parameters

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `ObjectTypeId` | `int` | No (List, Count) |  | Returns only the Metaverse Objects of the Object Type with this ID. |
| `Page` | `int` | No (List) | `1` | The page of results to return, counting from 1. At least 1. |
| `PageSize` | `int` | No (List) | `25` | How many objects each page holds. From 1 to 100. |
| `Count` | `switch` | Yes (Count) |  | Returns only the number of Metaverse Objects pending deletion. |
| `Summary` | `switch` | Yes (Summary) |  | Returns how many are pending deletion, and where their deletions stand, across every Object Type. |

### Output

By default, one page of Metaverse Objects pending deletion. With `-Count`, how many there are. With `-Summary`, the counts by where each deletion stands.

**By default**:

| Property | Type | Description |
|----------|------|-------------|
| `Id` | `guid` | The unique identifier of the Metaverse Object. |
| `DisplayName` | `string` | The display name of the Metaverse Object. |
| `Type` | `object` | The Metaverse Object Type, with its Id and Name. It has `Id` and `Name`. |
| `LastConnectorDisconnectedDate` | `datetime` | When the last Connected System Object was disconnected from the Metaverse Object (UTC). |
| `DeletionEligibleDate` | `datetime` | When the Metaverse Object becomes due for deletion, once its grace period ends (UTC). |
| `DaysUntilDeletion` | `int` | How many days remain until the Metaverse Object is due for deletion; negative once it is overdue. |
| `GracePeriod` | `string` | The grace period its Object Type sets. |
| `ConnectedSystemObjectCount` | `int` | How many Connected System Objects are still joined to the Metaverse Object. |
| `Status` | `string` | Where the deletion stands: Deprovisioning while Connected System Objects remain joined, AwaitingGracePeriod once none remain but the grace period is still running, and ReadyForDeletion once it has ended. |
| `DeletionTriggeredBySystemId` | `int` | The unique identifier of the Connected System whose disconnection scheduled the deletion; empty when no single system triggered it, or when it was scheduled before JIM recorded the trigger. |
| `DeletionTriggeredBySystemName` | `string` | That Connected System's name, captured when the deletion was scheduled so it survives the system's own deletion. |
| `ReasonCode` | `string` | Why the deletion rule marked the Metaverse Object for deletion. NoConnectorRemainsStateConvergence means JIM found it with nothing joined rather than through one system's disconnection, which is why DeletionTriggeredBySystemName is empty; NotSet when the deletion was scheduled before JIM recorded a reason. One of `NotSet`, `LastConnectorDisconnected`, `LastConnectorDisconnectedNoSourcesConfigured`, `AllAuthoritativeSourcesDisconnected`, `AuthoritativeSourceDisconnected`, `ExportCreateStaged`, `ExportUpdateStaged`, `ExportDeleteStaged`, `NoConnectorRemainsStateConvergence`, `GeneratedValueAlreadyInUse`, `GeneratedValueAnchoredElsewhere`, `GeneratedValueRenameAuthorised` or `ExportDisableStaged`. |

**With `-Count`**: an `int`.

**With `-Summary`**:

| Property | Type | Description |
|----------|------|-------------|
| `TotalCount` | `int` | How many Metaverse Objects are pending deletion. |
| `DeprovisioningCount` | `int` | How many still have Connected System Objects joined, awaiting deprovisioning. |
| `AwaitingGracePeriodCount` | `int` | How many have nothing joined but are still within their grace period. |
| `ReadyForDeletionCount` | `int` | How many are due for deletion: their grace period has ended and nothing is joined. |
<!-- END GENERATED: Get-JIMPendingDeletion -->

### Examples

```powershell title="List pending deletions"
Get-JIMPendingDeletion
```

```powershell title="List pending deletions for one Object Type"
$userType = Get-JIMMetaverseObjectType -Name "User"
Get-JIMPendingDeletion -ObjectTypeId $userType.Id -PageSize 50
```

```powershell title="Count pending deletions"
Get-JIMPendingDeletion -Count
```

```powershell title="Summarise where pending deletions stand"
Get-JIMPendingDeletion -Summary
```

---

## :material-book-open-variant-outline: See also

- [Metaverse Object Explanations](metaverse-object-explanations.md): what changed a Metaverse Object, where its values came from, and why it is connected where it is
- [Metaverse Object Types](metaverse-object-types.md): the Object Types Metaverse Objects belong to
- [Metaverse Attributes](metaverse-attributes.md): the attributes they hold, and Attribute Priority
- [Metaverse](../configuration/metaverse.md): Object Types, attributes, Metaverse Objects and pending deletions
- [Metaverse Objects](../configuration/metaverse-objects.md): where a value comes from, and why a Metaverse Object is connected where it is
- [Password Synchronisation](password-synchronisation.md): set a Metaverse Object's password, and follow its delivery
- [Generated Values](generated-values.md): the values JIM generated for a Metaverse Object
- [Synchronisation Rules](synchronisation-rules.md): the Attribute Flows that contribute values
