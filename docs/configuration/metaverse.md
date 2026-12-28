---
title: Metaverse
description: The Metaverse's Object Types, attributes and objects, where each value comes from, and how pending deletions work.
type: object
audience: administrator
---

# Metaverse

The **Metaverse** is JIM's central identity store. It contains object types (the schema), attributes (the fields), and the Metaverse Objects themselves. All synchronisation flows through the Metaverse: import rules bring data in from [Connected Systems](connected-systems.md), and export rules push data out.

The Metaverse schema is administrator-defined. JIM does not impose a fixed schema, so you can model any identity domain that fits your organisation, from the built-in `User`, `Group` and `Workload` types through to bespoke types like `contract`, `mailbox`, or `device`.

--8<-- "assets/diagrams/metaverse-flow.svg"

<p class="jim-diagram-caption">Illustrative names. The tag beside each value names the Connected System it came from; your Synchronisation Rules decide which system supplies each value and which systems receive it. Active Directory is both a source and a target.<span class="jimdg-caption-motion"> Moving dots trace values being imported and exported.</span></p>

## :material-file-tree-outline: Object types

**Object types** define the schema categories in the Metaverse. Three are built in: `User` for people, `Group` for groups, and `Workload` for software that signs in to other systems, which most directories call a service account ([People and Workloads](../concepts/people-and-workloads.md)). You can define any others your organisation needs. Each object type has its own attribute set and configurable deletion behaviour.

--8<-- "assets/diagrams/metaverse-anatomy.svg"

<p class="jim-diagram-caption">The Metaverse's schema and objects, illustrated. Object Types define the Attributes their Objects carry; Objects are Metaverse Objects, joined to their Connected System Objects by connector links.<span class="jimdg-caption-motion"> Moving dots trace identity data crossing the links during synchronisation.</span></p>

### Deletion behaviour

Each object type has its own rules for when its objects should be deleted from the Metaverse, configured on the Object Type's detail page (and equally via [PowerShell](../powershell/metaverse-object-types.md#set-jimmetaverseobjecttype) and the [REST API](../../api/reference/)). Three Deletion Rules are available:

- **Manual**<br /> Objects are never automatically deleted; an administrator must remove them.
- **When Last Connector Disconnected**<br /> Objects are deleted once no Connected System Objects remain linked to them.
- **When Authoritative Source Disconnected**<br /> Objects are deleted when the authoritative source system(s) you select disconnect, even while target-system links remain. This is the usual choice for source-to-target topologies, where an HR system leaving should deprovision the Metaverse Object everywhere.

A new Object Type starts with **When Last Connector Disconnected**. Whatever the rule, JIM never automatically deletes an object it created itself rather than projected from a Connected System: the initial administrator it creates on first sign-in, and the objects **Example Data** generates.

An import rule whose [Out-of-Scope Action](scoping-criteria.md) is **Remain joined (stop Attribute Flow)** keeps the Metaverse Object too when the object is deleted from its source: JIM removes the Connected System Object without evaluating the Deletion Rule, so the Metaverse Object is not deleted.

An object can also reach zero connectors without any single disconnection event triggering the rule, most commonly after a [Connector Space clear](connector-space.md#clearing-the-connector-space) whose objects never returned. JIM finds these on every stranded-value sweep, and applies the rule from state rather than from an event, for **When Last Connector Disconnected** and for **When Authoritative Source Disconnected** in **All sources disconnect** mode; **Specific source(s) disconnect** is event-only and is not reached this way, because state alone cannot tell a listed source's departure from one that never joined. The [Pending Deletions](#pending-deletions) list attributes these as "No connector remains" rather than naming a system.

!!! warning "Provisioned target Connected System Objects count as connectors"
    Under **When Last Connector Disconnected**, a Connected System Object JIM has provisioned to a target system is a connector like any other. An object of a type with provisioning export Synchronisation Rules therefore outlives its last source while a target object exists, and the departed source's attribute values are preserved on it as last known state rather than recalled (see [when the winning source disconnects](../concepts/attribute-priority.md#when-the-winning-source-disconnects-or-withdraws)). Nothing is lost, but nothing is deprovisioned either. If the departure of your source of record should remove the target objects, use **When Authoritative Source Disconnected** and list the source system(s). JIM shows this advisory on the Object Type's Deletion Rules panel when the combination applies, returns it on the REST object type responses, and `New-JIMMetaverseObjectType` and `Set-JIMMetaverseObjectType` surface it as a warning.

#### Authoritative source trigger modes

When the rule is **When Authoritative Source Disconnected**, a **Deletion Trigger** choice governs how the selected sources trigger deletion:

- **All sources disconnect**<br /> Delete only once every selected source has disconnected. Resilient to a single system failing or being rebuilt; while any selected source still holds a link, the object is kept. This is the default for newly configured object types.
- **Specific source(s) disconnect**<br /> Delete when any one of the selected sources disconnects, even if others remain connected.

Systems you do not select as sources (typically targets) never block or trigger deletion in either mode. At least one source must be selected, and only contributing systems (systems with inbound Synchronisation Rules for the object type) are offered. A live summary beneath the settings restates the configured behaviour in plain language before you save. Configurations created before trigger modes existed keep the **Specific source(s) disconnect** behaviour they were built with; nothing changes on upgrade.

!!! warning "Projecting systems that are not authoritative sources"
    The authoritative sources are a list you choose, so a Connected System onboarded later is not on it until you add it. That is exactly right for a system whose inbound Synchronisation Rules only **join** (projection off): it contributes attributes without governing lifecycle, an authoritative source such as HR leaving still deletes the object, and leaving it unselected is the recommended way to add an attribute-only contributor.

    A system that **projects** into the object type is different. Objects it creates that no selected source also holds are never deleted automatically, and objects it shares with a selected source are deleted when that source disconnects, even though the projecting system still holds them. Select it as an authoritative source, or turn projection off if it should only contribute attributes.

    JIM points this out in four places. The Authoritative Sources list marks each system **Projects** or **Joins only**, and a warning beneath it names every projecting system left unselected (with an extra line when no grace period is set, since a deletion would then be immediate). Saving a Synchronisation Rule that newly projects into the object type from such a system (a new projecting rule, enabling one, or switching projection on) asks you to confirm first. The REST object type responses list these systems as `deletionSourceWarnings`, and the Synchronisation Rule create and update responses carry `deletionSourceWarning`. `New-JIMMetaverseObjectType`, `Set-JIMMetaverseObjectType`, `New-JIMSyncRule` and `Set-JIMSyncRule` write them as warnings, and `Get-JIMMetaverseObjectType -Name` returns the list for health-check scripts. None of these blocks a save.

#### Grace period

Rather than deleting immediately when the Deletion Rule triggers, a configurable **grace period** holds the object in a pending-deletion state first, giving administrators time to intervene if a deletion was triggered in error. The grace period is the right default for production: it protects against transient source-system glitches that would otherwise wipe Metaverse Objects out.

If the Metaverse Object reappears during the grace period, the scheduled deletion is cancelled; but only when the reappearance undoes what triggered it. Under **When Last Connector Disconnected**, any system reconnecting cancels. Under **When Authoritative Source Disconnected**, a reconnection from any selected source cancels in All sources mode, while in Specific mode only the system whose disconnection scheduled the deletion cancels it. An unrelated system reconnecting never rescues an object whose trigger condition still holds.

When a reconnection cancels a scheduled deletion, JIM records it on the reconnecting Connected System Object's [Lineage](activity-execution-items.md): the system that rejoined, when the deletion had been due, and the Deletion Rule that permitted the cancellation. Without this, an administrator reading the Lineage would see a deletion scheduled and then nothing, with no way to tell whether it was cancelled or has not run yet.

#### Previewing a deletion settings change

Deletion settings are the one change in JIM that can make existing Metaverse Objects eligible for deletion the moment it is saved, with no synchronisation run in between. **Preview Changes**, beside Save on the Object Type's Deletion Rules panel, answers what the change would actually do before you make it.

The preview evaluates the objects already marked for deletion (those whose last, or authoritative, connector has gone) twice: once under the settings in force and once under the ones you have entered. Where the two answers differ, it reports which of three things would happen:

- **Would become eligible for deletion**<br /> The object is safe today and would be eligible under the proposed settings. This is the number to read before saving.
- **Would cease to be eligible for deletion**<br /> The object is eligible today and would stop being so.
- **Deletion date would change**<br /> The object is neither eligible now nor under the proposal, but the date it becomes eligible on moves.

Objects carrying no disconnection mark cannot be affected by any settings change, so they are not evaluated; the preview is quick even on a large Metaverse.

The authoritative sources and the trigger mode are deliberately not part of that evaluation, and the preview says so rather than reporting a misleading zero. They are read at the moment a Connected System Object disconnects, not by the housekeeping pass that acts on objects already marked, so changing them moves no object's deletion date today; what they change is what happens the next time something disconnects.

Saving after a preview states its counts on the confirmation and records the preview against the change's [Activity](activities.md). See [Configuration changes](configuration-changes.md#previewing-a-change-before-you-make-it) for how previews work generally, and the [preview cmdlets](../powershell/previews.md) for the same evaluation from PowerShell.

### Custom object types

Alongside JIM's built-in `User`, `Group` and `Workload` types, administrators can create their own **custom object types** to model whatever categories their organisation needs (for example `Device`, `Room`, or `Contract`). Manage them from the **Object Types** tab of the Schema area, or via [PowerShell](../powershell/metaverse-object-types.md) and the [REST API](../../api/reference/).

- **Naming**<br /> Names and plural names are unique, ignoring case and leading or trailing spaces; the portal validates both as you type, and the REST API refuses a taken one with `409 Conflict`. A type's own name can change case. Names are shown exactly as you entered them.
- **Create with attributes**<br /> When creating a type you can optionally bind existing attributes to it there and then, or add them later from the type's **Attributes** tab.
- **Icon**<br /> An optional icon gives the type a recognisable glyph throughout the portal: the name of a [Material Design icon](https://fonts.google.com/icons?icon.set=Material+Icons) as one word with each word capitalised, such as `Devices` or `AccountCircle`. A name JIM does not recognise shows a default icon instead.
- **Rename and re-icon**<br /> Edit a custom type's name, plural name and icon from the Edit action on its row in the Object Types tab, or from the Edit button on its detail page.
- **Built-in protection**<br /> The `User`, `Group` and `Workload` types cannot be renamed, re-iconed or deleted; their deletion rules remain editable.
- **Export review**<br /> A type's detail page shows **Export review pending: N** while N of its Metaverse Objects are flagged for review against every export Synchronisation Rule; see [When a change to an export rule takes effect](deprovisioning.md#when-a-change-to-an-export-rule-takes-effect). Automation reads it as `ExportReviewPendingCount` from `Get-JIMMetaverseObjectType`.

Above the list, filters narrow it by Deletion Rule, whether the type has Predefined Searches, and whether it is built-in; the Attributes tab carries the equivalent filters for Type, Plurality, Built-in status and bound Object Type.

### Deleting object types

Deleting a custom object type has two hard blocks, because either would otherwise be silently destroyed with the type:

- **Metaverse Objects of the type**<br /> If any object of the type exists, deletion is refused and the portal reports the count. Delete those objects first (for example by stopping the source flows and letting them deprovision).
- **Synchronisation Rules targeting the type**<br /> If any Synchronisation Rule targets the type, deletion is refused and the rules are listed. Remove those Synchronisation Rules first.

Once both are clear, the type can be deleted. Its softer references (its Predefined Searches, Example Data Template entries, and attribute bindings) are **cascade-removed** as a single operation behind a type-the-name confirmation; the bound attributes themselves are kept. The cascade is fully audited, with each removed reference recorded as a child Activity of the deletion.

## :material-tag-text-outline: Attributes

**Attributes** define the fields available on Metaverse Objects. Examples include `displayName`, `mail`, and `employeeId`. Attributes can be:

- **Single-valued or multi-valued**<br /> A multi-valued attribute holds a list of values (e.g. group memberships, email aliases). A Boolean attribute is always single-valued: it holds true or false, and a set holding both would contradict itself. The portal offers no multi-valued plurality while Boolean is the chosen data type, and the REST API and PowerShell refuse a multi-valued Boolean, so nothing is created or changed.
- **Of various data types**<br /> String, integer, datetime, boolean, reference (a link to another Metaverse Object), and so on.

Attributes are scoped to the object types that use them: an attribute is **bound** to one or more Object Types, and only appears on objects of those types. The same attribute name can carry different meanings on different object types if you genuinely need that, though in practice most attributes are reused identically across types where they apply.

### Built-in attributes

JIM's built-in attributes use **friendly, standard-neutral names** (`First Name`, `Job Title`, `Email`) rather than adopting the naming conventions of any one directory or provisioning standard, so the same schema reads naturally whether your Metaverse Objects come from Active Directory, an HR system, or a SCIM client. The built-in set covers the common identity domain, and includes attributes that make SCIM 2.0 resources easy to map, for example the boolean `Account Enabled` (the natural home for SCIM's `active` flag), `Nickname`, `Preferred Language`, `Locale`, `Time Zone`, `Middle Name`, `Honorific Prefix`, and `Honorific Suffix`. For Exchange, `Proxy Addresses`, `Mail Nickname` and `Legacy Exchange DN` hold a recipient's addresses, alias and original Exchange identity; an export Attribute Flow can give a mail contact an `X500:` proxy address built from `Legacy Exchange DN`, so mail sent to the recipient's old address still arrives.

Built-in attributes are read-only and cannot be deleted, and JIM looks after them for you: when an upgrade introduces new built-in attributes, they are added to your deployment automatically at service startup, with no administrator action needed.

### Standard Mappings

Every built-in attribute documents how it corresponds to its counterparts in the SCIM 2.0 and LDAP/Active Directory standards, so when you connect a system that speaks either standard you can see at a glance which Metaverse Attribute to target. Where the correspondence needs care, a note explains it: for example, SCIM's `active` maps to `Account Enabled`, while Active Directory's `userAccountControl` needs a transform rather than a direct flow.

Standard Mappings are **for guidance only**; they never affect synchronisation. What flows between your systems is always exactly what your [Attribute Flows](synchronisation-rules.md) say, nothing more.

Where they earn their keep is the [Attribute Flow editor](attribute-mappings.md#standard-mapping-hints): it shows each Metaverse Attribute's counterpart name beside it in the pickers, and names the attribute the standard says your chosen source corresponds to. Suggestions only; every attribute stays selectable, and an attribute with no counterpart is not flagged as a problem. Over time the mappings will also power suggested default flows in connector wizards, and schema documentation.

View a built-in attribute's Standard Mappings from the view action on its row in the Schema area's **Attributes** tab; JIM keeps them up to date automatically. Custom attributes can carry your own Standard Mappings too: add, edit or remove them from the attribute's edit dialog, the REST API (the attribute update endpoint), or PowerShell (`Set-JIMMetaverseAttribute -StandardMappings`), so scripted configuration can record them alongside the attributes themselves. Changes are audited in the attribute's [Configuration Change History](activities.md#configuration-change-history), and the mappings are returned by the REST API's attribute detail endpoint and `Get-JIMMetaverseAttribute`.

### Custom attributes

Alongside JIM's built-in attributes (which are read-only and cannot be deleted), administrators can create their own **custom attributes** to model organisation-specific data such as `costCentre` or `buildingCode`. Manage them from the **Attributes** tab of the Schema area, or via [PowerShell](../powershell/metaverse-attributes.md) and the [REST API](../../api/reference/).

- **Naming**<br /> Attribute names are unique, ignoring case and leading or trailing spaces, so "CostCentre" is refused if "costCentre" already exists (`409 Conflict` from the REST API). The portal validates the name as you type. Names are always shown exactly as you entered them.
- **Create and bind in one step**<br /> When creating an attribute you can optionally bind it to zero or more Object Types there and then; leave the binding empty to create it unbound and assign it later. An unbound attribute collects no data until it is bound, which the list flags as "Not assigned".
- **Bindings**<br /> Bind an existing attribute to an Object Type from that Object Type's **Attributes** tab (the "Add Attribute" picker), or unbind it with the row's remove action. Built-in attributes cannot be re-bound or unbound.
- **Contribution mode**<br /> A multi-valued attribute can take values from every Synchronisation Rule that maps to it instead of from the highest-priority contributor. **Accumulate** keeps them even after the Connected System Objects that supplied them are deleted; **Merge** drops a value once no Synchronisation Rule supplies it. Choose **Contribution Mode** in the attribute's edit dialog, which reports how many Metaverse Objects the change would add values to or remove values from before you save it; see [Accumulating values from every contributor](../concepts/attribute-priority.md#accumulating-values-from-every-contributor) and [Merging values from every contributor](../concepts/attribute-priority.md#merging-values-from-every-contributor).
- **Rendering**<br /> Multi-valued attributes can carry a rendering hint (default, table, chip set, or list) controlling how their values display on object detail pages.
- **Data type and plurality**<br /> While no Metaverse Object holds a value for the attribute, you can change its data type and plurality freely. Once values exist, the one change JIM makes is **widening** the attribute from single-valued to multi-valued with its data type unchanged; see [Widening an attribute to multi-valued](#widening-an-attribute-to-multi-valued). Any other change (a different data type, or multi-valued to single-valued) is refused until the values are cleared. Submitting the data type and plurality the attribute already has is not a change: it always succeeds, and nothing is recorded in the attribute's change history.

### Widening an attribute to multi-valued

A Connected System sometimes holds several values for something you first modelled as single-valued: a directory attribute that turns out to be multi-valued, say. Widen the Metaverse Attribute to multi-valued and every value a Metaverse Object already holds is kept, so there is nothing to clear first. The next synchronisation flows every value its sources hold. A single-valued Connected System attribute it flows to still receives one value, exactly as before.

- **Portal**<br /> In the attribute's edit dialog, choose **Multi-valued** for **Plurality**. While values exist, **Data Type** stays locked, and so does **Plurality** on an attribute that is already multi-valued; each says why beneath it.
- **REST API**<br /> `PATCH /api/v1/metaverse/attributes/{id}/schema` with the attribute's current type and a plurality of `MultiValued`. A refused change answers `409 Conflict` with the number of Metaverse Objects holding values, and changes nothing. Sending the type and plurality the attribute already has answers `200 OK` with the attribute as it stands.
- **PowerShell**<br /> `Set-JIMMetaverseAttribute -Id 42 -AttributePlurality MultiValued`. A refused change is reported as an error.

The change is audited like any other change to the attribute, in its [Configuration Change History](activities.md#configuration-change-history).

### Deleting attributes and removing bindings

Deleting a custom attribute, or removing one of its Object Type bindings, is refused while either of these holds:

- **Stored data**<br /> A Metaverse Object holds a value for the attribute. The portal tells you how many objects are affected, so you clear the values first (for example by stopping the source flow and letting it deprovision).
- **Configuration reads it**<br /> A [Scoping Criterion](scoping-criteria.md) compares the attribute or reads it in an Expression, or an Expression in an Attribute Flow, Object Matching Rule or Example Data Template reads it by name. JIM names each one and links to the Synchronisation Rule or template that holds it; change or remove them first. JIM never removes them for you, because a Scoping Criterion taken out of a Synchronisation Rule changes which objects the rule manages. Removing a binding is refused only for configuration that applies to that Object Type.

When neither holds, the action is allowed even if other configuration references the attribute. Those references (the binding itself, Attribute Flows and Object Matching Rules that map the attribute directly) are **cascade-removed** as a single operation, in dependency order so nothing is left dangling. Because this changes your synchronisation configuration, it is guarded by a type-the-name confirmation, exactly as connector-space deletion is. The cascade is fully audited: each removed reference is recorded as a child Activity of the deletion.

Renaming a custom attribute is refused while an Expression reads it by its current name, for the same reason: the Expression would read nothing after the rename. JIM names each one; change them first. A rename that only changes the case of the name is allowed, because Expressions read attribute names ignoring case.

The REST API answers `409 Conflict` to a refused deletion, unassignment or rename. For a deletion or an unassignment the response is the evaluated impact, whose `readers` list names each piece of configuration that reads the attribute; for a rename the error message names them.

## :material-cube-outline: Objects

**Objects** are Metaverse Objects: a single `User`, `Group`, or whatever object types you have defined. Each object has a type, attribute values, and may be linked to one or more Connected System Objects in Connected Systems. Those links are how data flows between the external systems and the Metaverse during synchronisation.

A Metaverse Object's page shows where each of its values comes from, and why it is connected to each Connected System, or not; see [Metaverse Objects](metaverse-objects.md).

## :material-pencil-lock-outline: Confirming a configuration change

Changing an object type's deletion behaviour, or an attribute's data type or plurality, is confirmed before it saves. Deletion settings are the one place in JIM where saving alone can make existing Metaverse Objects eligible for deletion, with no synchronisation run in between; the confirmation says so. See [Configuration changes](configuration-changes.md).

## :material-history: Change history

Schema changes are recorded in [Configuration Change History](activities.md#configuration-change-history): creating, renaming or re-iconing an Object Type, changing an Object Type's deletion rules, deleting an Object Type, creating an Attribute, updating an Attribute's definition or its Object Type associations, and deleting an Attribute all capture a versioned snapshot alongside who made the change, when, and an optional reason.

Open an Object Type's history from the Changes tab on its detail page; open an Attribute's history from the history button on its row in the Schema area or on an Object Type's Attributes tab. When saving deletion rules in the admin portal, an optional "Reason for change" prompt lets you record why. Automation can pass the same reason via `-ChangeReason` on the Metaverse write cmdlets, or retrieve history with `Get-JIMConfigurationChangeHistory -Type MetaverseObjectType` / `-Type MetaverseAttribute` or the REST API.

## :material-delete-clock-outline: Pending deletions

Pending deletions track Metaverse Objects awaiting final deletion: objects whose last Connector Space link has been removed, and objects scheduled for deletion by an authoritative source disconnecting (which may still hold target-system links during their grace period). The grace period (configured per object type) gives administrators time to intervene before deletion is finalised.

To open the Pending Deletions page, select the **Pending Deletions** card under **Operations & Monitoring** on the **Administration** page. To see only one Object Type's pending deletions, open that Object Type and select **View Pending Deletions** on its Deletion Rules panel. The page shows each object's status, when it becomes eligible for deletion, and a **Triggered By** column naming the Connected System whose disconnection scheduled the deletion, recorded at the moment the deletion was scheduled, so it stays accurate even if that system is later renamed or removed. An object the [stranded-value sweep](connector-space.md#clearing-the-connector-space) found with no connector at all reads "No connector remains" in that column instead: no single system's disconnection triggered the decision, so naming one would be misleading rather than merely absent.

JIM exposes both the list of currently pending deletions and a summary view, which is useful for spotting unexpected mass-deletion events early.

## :material-magnify: Searching the Metaverse

The Metaverse supports filtering and a fast named-search API. The named-search API is driven by [predefined searches](predefined-searches.md), which let administrators create reusable search definitions that the portal and integrations can call by URI.

### Sort by when objects were created or updated

Every object list in the portal ends with a **Created** and an **Updated** column. Click a heading to put the oldest first, and again for the newest. Over the REST API and in PowerShell:

- **Created**<br /> Name no attribute to sort by: newest first, or oldest first with `sortDirection=asc` or `-SortDirection asc`.
- **Updated** (available from v1.3.0)<br /> Set `sortBy=object-updated` or `-SortBy "object-updated"`. Each object's date is its `lastUpdated` property.

**Updated** is when one of the object's attribute values was last added, removed or replaced, whether by synchronisation, an edit, a sign-in, or the deletion of an object it referred to. Synchronising an object without changing it leaves the date alone, and so does a value passing from one Connected System to another unchanged. The column shows a dash where JIM knows of no change to the object: it has not changed since it was created, or it last changed in v1.2.0 or earlier and has no change history to take the date from. A dash sorts as the least recently updated.

### Search by attribute presence

You can filter a Metaverse Object Type's list down to just the objects that **hold a value for a given Metaverse Attribute**. An object matches when it holds at least one value for the named attribute; a multi-valued attribute counts once, however many values it carries. This is the same population the deletion safeguards report as "objects with a value", so the [Object Type](#deleting-object-types) and [attribute](#deleting-attributes-and-removing-bindings) deletion and unassign flows link straight to this filter to show an administrator exactly which objects are blocking a destructive action.

The attribute name is matched case-insensitively. An unrecognised name is not an error: it returns no objects, which the portal shows as a clear empty state.

The filter is available with the same behaviour across all three interfaces:

- **JIM portal**<br /> Open the object list with a `hasAttribute:` search, for example `/t/users?search=hasAttribute:costCentre` (the path uses the Object Type's plural name). The active filter appears as a chip above the list; clear the chip to return to the unfiltered list.
- **REST API**<br /> Add the optional `hasAttribute={attributeName}` query-string parameter to the named-search endpoint, for example `GET /api/v1/metaverse/objects/search/users?hasAttribute=costCentre`. See the [interactive API reference](../../api/reference/).
- **PowerShell**<br /> Pass `-HasAttribute` to [`Search-JIMMetaverseObject`](../powershell/metaverse.md#search-jimmetaverseobject), for example `Search-JIMMetaverseObject -PredefinedSearchUri "users" -HasAttribute "costCentre"`.

## :material-cog-outline: Manage the Metaverse

- **JIM portal**<br /> Metaverse area of the admin UI for objects, object types, attributes, and pending deletions
- **PowerShell**<br /> [Metaverse cmdlets](../powershell/metaverse.md) for Metaverse Objects (`Get-JIMMetaverseObject`, `Search-JIMMetaverseObject` and the rest) and [Metaverse Object Explanations](../powershell/metaverse-object-explanations.md) for their changes, value sources and connections, with the [Metaverse Object Type](../powershell/metaverse-object-types.md) and [Metaverse Attribute](../powershell/metaverse-attributes.md) cmdlets for the schema
- **REST API**<br /> Metaverse endpoints in the [interactive API reference](../../api/reference/)

## :material-book-open-variant-outline: Related

- [Concepts: Architecture](../concepts/architecture.md): how the Metaverse fits into JIM's hub-and-spoke architecture
- [Concepts: Synchronisation Pipeline](../concepts/synchronisation-pipeline.md): how data flows through the Metaverse during import, sync, and export
- [Concepts: JML Lifecycle](../concepts/jml-lifecycle.md): joiner/mover/leaver lifecycle and how it relates to Metaverse Object state
- [Synchronisation Rules](synchronisation-rules.md): how data flows in and out of the Metaverse
- [Predefined Searches](predefined-searches.md): named, reusable searches over Metaverse Objects
