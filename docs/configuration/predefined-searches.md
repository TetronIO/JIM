---
title: Predefined Searches
description: Define named, reusable searches over Metaverse Objects, choose their columns and criteria, and make one the default for an Object Type.
type: object
audience: administrator
---

# Predefined Searches

A **predefined search** is a named, reusable search over [Metaverse Objects](metaverse-objects.md). Predefined searches drive the portal's list views and back the fast named-search endpoint that end-user search consumers call.

```jim-diagram
archetype: anatomy
title: What a predefined search defines
desc: "A predefined search ties together a target Metaverse Object Type, whose objects it returns; a set of attributes, shown as the result list's columns in display order; criteria in groups, each group All or Any, with an object matching when it matches any one top-level group; and a stable URI slug such as leaving-soon, which consumers call it by. Each Metaverse Object Type may have one default search, which lists its objects; disabling a search hides it from end users; and a built-in search cannot be deleted."
subject:
  kind: object
  label: Predefined search
  parts:
    - { label: Metaverse Object Type, detail: whose objects it returns }
    - { label: Attributes, detail: "the columns, in display order" }
    - { label: Criteria, detail: "All or Any groups; any top-level one matches" }
    - { label: URI slug, detail: "such as `leaving-soon`: what consumers call" }
properties:
  - { name: Default, value: one per Metaverse Object Type }
  - { name: Enabled, value: off hides it from end users }
  - { name: Built-in, value: cannot be deleted }
```

Predefined searches are administrator-managed: end users do not author new searches, they consume the ones that already exist.

## :material-magnify: What a predefined search defines

A predefined search ties together:

- **A target Metaverse Object Type**<br /> The object type whose objects this search returns.
- **A set of attributes**<br /> The fields surfaced as columns in the result list, in display order. The portal adds **Created** and **Updated** columns after them.
- **A default sort**<br /> The column and direction the list opens sorted by (see [Default sort](#default-sort)).
- **Criteria**<br /> Conditions on attribute values, or on when an object was created or last updated, that control which objects match (see [Filtering with criteria](#filtering-with-criteria) below).
- **A stable URI slug**<br /> The human-readable identifier (e.g. `leaving-soon`, `security-groups`) that consuming code uses to invoke the search.

## :material-tag-outline: Stable URI slug

Each search has a URI that is what consumers refer to. Treat the URI as a stable identifier; even though the underlying integer ID is the canonical key for write operations, the URI is what end-user code, the portal, and integrations will call by name. Picking a sensible URI when you create a search matters more than picking a name.

## :material-account-group-outline: Built-in vs administrator-defined

Searches that ship with JIM are marked **built-in**. Their name, URI and Metaverse Object Type are fixed and they cannot be deleted; their columns, default sort and enabled state can be changed. Searches you create can be changed in every respect except their Metaverse Object Type, and can be deleted.

### The built-in searches {#built-in-searches}

| Search | URI | Finds |
|---|---|---|
| Users | `users` | Every User |
| Joining Soon | `joining-soon` | Users whose Employee Start Date is today or in the next 30 days |
| Leaving Soon | `leaving-soon` | Users whose Employee End Date is today or in the next 30 days |
| Have Left | `have-left` | Users whose Employee End Date has passed, whether or not their account is enabled |
| Left but Still Enabled | `left-but-still-enabled` | Users whose Employee End Date has passed and whose Account Enabled is true |
| Workloads | `workloads` | Every [Workload](../concepts/people-and-workloads.md): software that signs in, such as service accounts |
| Groups | `groups` | Every Group |
| Security Groups | `security-groups` | Groups whose Group Type is `Security` |
| Distribution Groups | `distribution-groups` | Groups whose Group Type is `Distribution` |
| People (deprecated) | `people` | Users whose Type is `PersonEntity` |

**People** is not in the portal's menu and will be removed in JIM 2.0. Use `users` instead, which also lists any administrator, shared or test accounts you hold as Users.

### Joiners and leavers {#joiners-and-leavers}

The four joiner and leaver searches find Users only when JIM holds the attributes they read, so [Attribute Flows](data-flow.md) must supply them:

- **Employee Start Date** and **Employee End Date**<br /> Usually from HR.
- **Account Enabled**<br /> From the directory that holds the account. A User with no value is left out of **Left but Still Enabled**, so a short list is not proof that every leaver is disabled until every User has one.

When no User has a value for an attribute a search reads, its list in the portal names that attribute.

Days run from midnight to midnight UTC.

## :material-plus-circle-outline: Create, change and delete {#create-change-delete}

Create your own searches in the portal, with [`New-JIMPredefinedSearch`](../powershell/predefined-searches.md#new-jimpredefinedsearch), or with the REST API. A search needs:

- **A name**<br /> Unique among Predefined Searches, ignoring case and leading or trailing spaces; at most 200 characters.
- **A URI**<br /> Lower case letters and digits, in words joined by single hyphens (such as `all-managers`); unique, ignoring case; at most 200 characters. `new` is reserved.
- **A Metaverse Object Type**<br /> The type of object the search returns. It cannot be changed later.
- **At least one column**<br /> Metaverse Attributes assigned to that type, in the order they are shown. Binary attributes cannot be columns.

It can also have [criteria](#filtering-with-criteria) and a [default sort](#default-sort), start disabled, and, for a Metaverse Object Type of your own, be the [default for that type](#default-for-object-type).

Give the criteria when you create the search: they are saved with it as one change, and are checked first, so a criterion that cannot be used creates nothing. A search created without criteria returns every object of its type, and is live at once unless you create it disabled. You can change the criteria later.

### Create a search in the portal

1. Go to **Administration** > **Predefined Searches** and select **New Predefined Search**.
2. Enter a **Name**. The **URI** fills in from it until you edit the URI yourself.
3. Choose the **Object Type**. Changing it after choosing criteria or columns resets them; you are asked first.
4. For an Object Type of your own, tick **Use as the default list for** the type if this search should be its list.
5. Under **Criteria**, select **Add Criteria** or **Add Criteria Group**.
6. Under **Columns and sort**, use **Add a column**, put the columns in order by dragging them or with the arrow buttons, and choose the **Default sort** and **Direction**.
7. Select **Create Predefined Search**, and give a reason for the change if you want one recorded.

### Change a search

In the portal, open the search and select **Edit**, make your changes, then select **Save Changes**. A built-in search offers only its columns and default sort. Criteria are changed on the search's own page, where [each change is saved at once](#editing-criteria).

Removing the column the list is sorted by moves the sort to Display Name if that is still a column, otherwise to the first column that can be sorted by, otherwise to Created, ascending. With PowerShell or the REST API you give the whole list of columns, in order; if it leaves out the attribute the search is sorted by, give a new default sort, or clear it, in the same change.

Changing a URI stops anything that uses the old one from finding the search, links and bookmarks included.

### Delete a search

In the portal, open the search and select **Delete**. Built-in searches do not offer it. The objects the search listed are not affected.

Deleting a search removes its columns and criteria, and cannot be undone; [disable](#enabled-flag) it instead if you may want it again. A factory reset deletes the searches you created. A built-in search whose columns were all attributes of your own is left with no columns, because the reset deletes those attributes; give it new ones.

## :material-sort: Default sort {#default-sort}

A search can name what the portal's list opens sorted by, ascending or descending: one of its columns, or the date each Metaverse Object was created or last updated (`LastUpdated` in PowerShell and the REST API, available from v1.2.0). Without one, it opens by Display Name, ascending. An attribute must be single-valued and Text, Number, Long Number, Decimal, Date/Time, Boolean or GUID. If it is deleted, or unassigned from the search's Metaverse Object Type, the search returns to Display Name.

The built-in joiner and leaver searches come sorted by their date:

| Search | Opens sorted by |
|---|---|
| Joining Soon | Employee Start Date, soonest first |
| Leaving Soon | Employee End Date, soonest first |
| Left but Still Enabled | Employee End Date, longest gone first |
| Have Left | Employee End Date, most recent leaver first |

You can change the sort of any search, built-in ones included, by selecting **Edit** on its page in the portal, with [`Set-JIMPredefinedSearch`](../powershell/predefined-searches.md#set-jimpredefinedsearch), or with the REST API. Anyone reading the list can still sort it another way.

!!! note
    The default sort applies to the portal. Results from the REST API and `Search-JIMMetaverseObject` keep their own order unless you ask for one with `sortBy` and `sortDirection` (`-SortBy` and `-SortDirection`). To get the portal's order, pass the default sort `Get-JIMPredefinedSearch` returns, giving `object-created` for Created and `object-updated` for LastUpdated.

## :material-bookmark-outline: Default for object type {#default-for-object-type}

The default Predefined Search of a Metaverse Object Type is that type's list: what the portal shows when you go to the type's objects without choosing a search. Each type has at most one.

Built-in types (User, Group and Workload) keep their built-in default. A Metaverse Object Type you created has none, and so no list, until you make one of its searches the default, when you create the search or later:

- **One per type**<br /> Making another search the default takes it from the one that had it. Both changes are saved together, and each appears in its search's change history.
- **Disabled searches**<br /> A disabled search can be the default, but the type has no list until it is enabled.
- **Removing it**<br /> Removing the default, or deleting the default search, leaves the type without a list.

## :material-toggle-switch-outline: Enabled flag {#enabled-flag}

Disabling a search hides it from end users in the portal, the end-user search API, and the sidebar navigation. It remains discoverable through the admin surfaces (this configuration view, the admin UI, and PowerShell) so it can be re-enabled at any time.

**Disable rather than delete** when you want to suppress a search temporarily, or when you want to keep its definition around for future re-enablement.

## :material-play-circle-outline: Running vs administering

There are two distinct surfaces:

- **Running** a search to get matching objects (the portal does this every time an end user opens a list view, and integrations can call it directly to retrieve a curated set of identities)
- **Administering** the catalogue of searches: listing, retrieving, enabling, disabling, creating, and editing definitions

The administrative surface is what this page describes. The running surface is part of the [Metaverse](metaverse.md) endpoints.

## :material-playlist-check: Common workflows

**Hiding a built-in search from end users:**

1. Find the search by name in the catalogue and capture its ID
2. Update the search with the enabled flag set to false
3. The search disappears from the portal immediately on the next page load

**Re-enabling a previously hidden search:**

1. Browse the catalogue (which still includes disabled searches)
2. Update the relevant search with the enabled flag set to true

## :material-filter-outline: Filtering with criteria {#filtering-with-criteria}

A predefined search can filter its results with **criteria**: conditions tested against a Metaverse Object's attribute values, or against the [dates it was created and last updated](#object-date-criteria). Criteria live in **criteria groups**; a search can have one or more groups, and each group holds one or more criteria.

Each criterion combines:

- **An attribute or an object date**<br /> Any attribute of the search's Metaverse Object Type, or a date of the Metaverse Object itself: **Created** or **Updated**.
- **A comparison operator**<br /> The operators offered depend on the data type (see below).
- **A value**<br /> Typed to match the attribute (a number for a Number attribute, a date for a DateTime attribute, and so on). *has a value* and *has no value* take none.

### Operators by attribute type

| Attribute type | Operators |
|----------------|-----------|
| Text | equals, does not equal, starts with, does not start with, ends with, does not end with, contains, does not contain, has a value, has no value |
| Number, Long Number, Decimal, Date/Time | equals, does not equal, less than, less than or equal to, greater than, greater than or equal to, has a value, has no value |
| Boolean, GUID | equals, does not equal, has a value, has no value |
| Created, Updated (object dates) | before, on or before, after, on or after, has a value, has no value |

A value means exactly what it says: `%`, `_` and `\` are ordinary characters, so *starts with* `svc_` finds `svc_backup` and not `svcXbackup`. The pattern operators [Synchronisation Rule scoping](scoping-criteria.md#operators) offers are not available here, because a Predefined Search runs in the database, which does not run JIM's regular expressions.

For **Date/Time** attributes the editor shows the operators in calendar wording: *before*, *on or before*, *after*, *on or after*, *equals*, *does not equal*. Date/Time values are stored and compared in UTC.

A Date/Time criterion can compare against either a fixed date (**Absolute**) or a date worked out **Relative** to now (a count, a unit of Hours/Days/Weeks/Months/Years, and a direction of Ago or From now). Relative criteria are re-evaluated every time the search runs, so "expiring within the next 7 days" keeps moving with time. Days and coarser units round to midnight UTC; Hours keeps exact-instant precision; month and year offsets are calendar-correct. See [relative dates in scope filters](scoping-criteria.md#relative-dates-in-scope-filters) for the shared behaviour.

### Created and Updated {#object-date-criteria}

Criteria on the dates of the Metaverse Object itself are available from v1.2.0. Name the date in place of an attribute. In the portal, open **Filter by** and choose **Created** or **Updated** under **Object dates**. Over the REST API, give `Created` or `LastUpdated` as `objectProperty`; in PowerShell, as `-ObjectProperty`. They take fixed and relative dates as a Date/Time attribute does, but not *equals* or *does not equal*.

An object that has not changed since it was created has no **Updated** date. It matches *has no value*, and is left out by *before* and *after*.

To list the Users added in the last 7 days:

```powershell
New-JIMPredefinedSearch -Name 'New Users' -Uri 'new-users' -ObjectTypeName 'User' -ColumnAttributeName 'Display Name' -CriteriaGroup @{
    Criteria = @{ ObjectProperty = 'Created'; ComparisonType = 'GreaterThanOrEquals'; RelativeCount = 7; RelativeUnit = 'Days'; RelativeDirection = 'Ago' }
}
```

To list the Users nothing has changed for 90 days, including those never changed, put both criteria in an **Any** group:

```powershell
New-JIMPredefinedSearch -Name 'Untouched Users' -Uri 'untouched-users' -ObjectTypeName 'User' -ColumnAttributeName 'Display Name' -CriteriaGroup @{
    Type     = 'Any'
    Criteria = @(
        @{ ObjectProperty = 'LastUpdated'; ComparisonType = 'LessThan'; RelativeCount = 90; RelativeUnit = 'Days'; RelativeDirection = 'Ago' }
        @{ ObjectProperty = 'LastUpdated'; ComparisonType = 'HasNoValue' }
    )
}
```

The second search also lists Users created in the last 90 days that have never changed. To leave those out, put the two criteria in a child **Any** group of an **All** group that also requires `Created` to be before 90 days ago.

**Text comparisons are case-sensitive by default.** Switch a text criterion to case-insensitive when you want, for example, `Finance` and `finance` to match the same value.

### Multi-valued attributes and missing values

A criterion is tested against **every** value the object holds for the attribute:

- **Positive operators** (*equals*, *starts with*, *contains*, *greater than* and the rest) match when **any** value matches.
- **The *does not* operators** match when the object holds at least one value and **no** value matches. An object with no value for the attribute matches neither kind; use *has no value* to find it.

So with `Groups` holding `All Staff` and `Finance Readers`, *contains* `Finance` matches the object and *does not equal* `Finance Readers` does not. These are the same rules [Synchronisation Rule scoping](scoping-criteria.md#multi-valued-attributes-in-scope) uses, so a search with an export rule's criteria lists exactly the Metaverse Objects that rule covers.

### How criteria combine

Each group has a **logic type**:

- **All (AND)**<br /> the group matches only when every criterion (and nested child group) in it matches.
- **Any (OR)**<br /> the group matches when at least one criterion (or nested child group) in it matches.

**Top-level groups are combined with OR**: an object matches the search when it matches any one of the top-level groups. A search with no criteria returns every object of its Metaverse Object Type, and an empty group matches everything.

**Nested groups** let you express mixed logic. For example, "in Finance or Sales, and active" is a top-level **All** group containing the `IsActive = true` criterion and a child **Any** group containing `Department = Finance` and `Department = Sales`, giving `(Department = Finance OR Department = Sales) AND IsActive = true`. A child group can hold child groups of its own, to any depth, for logic that needs more than one level of brackets.

### Editing criteria {#editing-criteria}

Criteria given when a search is created follow the same rules as those added later. Over the REST API they go in `criteriaGroups`, each group with a `type`, its `criteria` and its `childGroups`; in PowerShell, in [`-CriteriaGroup`](../powershell/predefined-searches.md#new-jimpredefinedsearch).

On the Predefined Search detail page in the portal, the **Criteria** panel lets you add a criteria group, then add criteria to it, each with the **Filter by**, operator and value controls above. Each change is saved at once. Within any group, at any depth, you can also add a nested child group (with its own All / Any logic). Removing a group removes everything within it. The same operations are available through the [PowerShell cmdlets](../powershell/predefined-searches.md) and the REST API.

## :material-history: Change history

Creating, changing and deleting a Predefined Search, including changes to its criteria groups and criteria, are tracked as versioned [Configuration Change History](activities.md#configuration-change-history): who changed what, and when. A **Changes** tab on the Predefined Search detail page shows each change as an audit-style field history, and lets you compare any two versions.

Retrieve the same history with `Get-JIMConfigurationChangeHistory -Type PredefinedSearch` or the equivalent `change-history` endpoint in the [interactive API reference](../../api/reference/). Enabling or disabling a search from the admin portal offers an optional "Reason for change" prompt; automation can pass the same reason with `-ChangeReason` on `Set-JIMPredefinedSearch` or the corresponding REST request field. Adding, editing, or removing a criteria group or criterion is captured as its own version rolled up into the owning search's history, without prompting for a reason on each edit.

## :material-cog-outline: Manage Predefined Searches

- **JIM portal**<br /> Predefined Searches area of the admin UI
- **PowerShell**<br /> [Predefined Searches cmdlets](../powershell/predefined-searches.md) (`Get-JIMPredefinedSearch`, `New-JIMPredefinedSearch`, `Set-JIMPredefinedSearch`, `Remove-JIMPredefinedSearch`, and the criteria cmdlets such as `New-JIMPredefinedSearchCriterion`)
- **REST API**<br /> Predefined Searches endpoints in the [interactive API reference](../../api/reference/), including the criteria-group and criteria endpoints

## :material-book-open-variant-outline: Related

- [Metaverse](metaverse.md): predefined searches return Metaverse Objects; the running endpoint lives with the Metaverse Object endpoints
