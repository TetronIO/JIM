---
title: Deprovisioning
description: "What an export rule's Deprovisioning Action and Out-of-Scope Action do when an object leaves its scope, when a change takes effect, and how to preview it."
type: object
audience: administrator
---

# Deprovisioning

Provisioning's counterpart: each export rule's **Deprovisioning Action** determines what happens to the object in the Connected System when its Metaverse Object leaves the rule's scope or is deleted (for example, when a leaver's Metaverse Object is removed by a [deletion rule](../concepts/jml-lifecycle.md#deletion-rules)). A rule applies its action only to a Connected System Object it **manages** (it provisioned the object, or matched it on export) or has **covered** (the object's Metaverse Object has been in the rule's scope while JIM was recording it). An object that was never in the rule's scope is left alone: nothing is disconnected, disabled or deleted, and nothing is reported against the object. That holds even when the object is on a Connected System the rule's own Connected System imports from. A Metaverse Object is either in or out of an export rule's scope, and the rule acts on each change of state:

```jim-diagram
archetype: lifecycle
title: An export rule's scope, as two states
desc: 'A Metaverse Object is either out of or in the scope of an export Synchronisation Rule. When it enters scope, JIM provisions a Connected System Object in the target Connected System, if the rule provisions. When it leaves scope, or is deleted, the rule''s Deprovisioning Action applies: Disconnect breaks the join and leaves the object in place, Disable disables the object and then breaks the join, both returning the object to out of scope, and Delete removes the object from the target system on the next export run.'
start: {label: Metaverse Object}
states:
- {id: out, label: Out of scope, sub: no object owed}
- {id: in, label: In scope, sub: 'object provisioned and kept current'}
transitions:
- {from: out, to: in, label: enters scope, note: provisioned if the rule provisions}
- {from: in, to: out, label: 'leaves: Disconnect, Disable', note: 'join broken; object stays'}
end: {from: in, label: 'leaves scope: Delete', state: {label: Object deleted, sub: on the next export run}}
```

What happens on leaving depends first on whether the rule manages or has covered the Connected System Object, then on whether JIM ever sent it:

```jim-diagram
archetype: decision
title: What happens when a Metaverse Object leaves an export rule's scope
desc: 'When a Metaverse Object leaves an export rule''s scope or is deleted, it matters first whether the rule managed or covered the Connected System Object, and then whether a Create was ever sent for its Connected System Object. An object the rule never managed or covered is left alone: nothing is exported and the object stays as it is. For an object it did manage or cover, if no Create was sent, JIM cancels the provisioning: the unsent Create Pending Export and the Connected System Object are removed, and nothing is exported. If a Create was sent, the Deprovisioning Action decides: that of the export rule that manages the object, or, for an object no export rule manages, the strongest of the rules that covered it: Delete, then Disable, then Disconnect. Disconnect, the default, breaks the join and leaves the object in place in the Connected System; Disable queues a disable, and once the next export run has disabled the object JIM breaks the join; Delete queues a delete that removes it on the next export run.'
start: {label: Leaves scope or is deleted}
questions:
- {id: covered, label: 'Managed or covered?', sub: by this export rule}
- {id: sent, label: 'Create sent?', sub: confirmed or not}
- {id: action, label: Deprovisioning Action, sub: "the managing rule's, else the strongest"}
outcomes:
- {id: left, label: Left alone, sub: nothing exported; object stays}
- {id: cancelled, label: Provisioning cancelled, sub: unsent Create and object removed}
- {id: disconnected, label: Disconnected, sub: join broken; object left in place}
- {id: disabled, label: Disable queued, sub: disabled next export run; then disconnected}
- {id: deleted, label: Delete queued, sub: removed on the next export run}
answers:
- {from: covered, to: left, label: 'no: never covered'}
- {from: covered, to: sent, label: 'yes'}
- {from: sent, to: cancelled, label: 'no: Pending Provisioning'}
- {from: sent, to: action, label: 'yes'}
- {from: action, to: disconnected, label: Disconnect (default)}
- {from: action, to: disabled, label: Disable}
- {from: action, to: deleted, label: Delete}
```

- **Disconnect** (default): JIM breaks the join and leaves the object in place in the Connected System. Nothing is exported: a change queued for the object while it was in scope, and not yet exported, is withdrawn by the next export run rather than written to an object JIM no longer manages.
- **Disable**: JIM queues a disable, and the next export run disables the object the way its Connected System disables an account; JIM then breaks the join and leaves the object in place, unable to sign in. If the person comes back into scope, an [Object Matching Rule](object-matching-rules.md) on the Connected System rejoins them to the disabled account, and JIM re-enables it where the rule says so ([Re-enabling a returning person's account](#re-enable)). Only offered where the Connector can disable an account: the [LDAP Connector](../connectors/jim-ldap-connector.md) on Active Directory, Samba AD, 389 Directory Server and OpenLDAP, and any LDAP directory with a Disable Attribute, and the [Microsoft Entra ID Connector](../connectors/jim-graph-connector.md) for users. A group cannot be disabled, so a rule for groups deprovisions with Delete or Disconnect.
- **Delete**: JIM queues a delete so the object is removed from the Connected System on the next export run.

A Run Profile's **Max Deletes** limit counts disables as well as deletes.

**Which rule's action applies** depends on which export rules managed or covered the Connected System Object. The export rule that provisioned it, or matched it on export, manages it, and only that rule's Deprovisioning Action applies to it, both when its Metaverse Object leaves the rule's scope and when its Metaverse Object is deleted. Another export rule covering the same object never deprovisions it, whatever its own action says. Nor can it keep the object once the managing rule stops covering it, unless it provisions too: then it takes the object over (see [Several rules for the same objects](scoping-criteria.md#several-rules-for-the-same-objects)). An object no export rule manages, such as one an import rule joined, is deprovisioned when no export rule covers it any more, and if the rules it leaves carry different actions, the strongest wins: Delete, then Disable, then Disconnect. Only rules that covered the object take part. A rule that never had the object in scope has no say.

Deleting a Metaverse Object follows the same rule. The managing rule alone decides if there is one; otherwise the strongest action among the rules that covered each Connected System Object decides. If no rule managed or covered an object, JIM disconnects it from the deleted Metaverse Object and leaves it in place.

**A rule covers a Connected System Object until its deprovisioning is settled:** the join is broken, the join is kept, or the object is deleted. While a Delete or Disable is still queued, the rule still covers the object, so a failed delete is retried, and switching the rule's action from Delete to Disconnect withdraws the queued Delete.

**Changing the action** applies to Connected System Objects the rule manages or covers, at the next synchronisation (see [below](#when-a-change-to-an-export-rule-takes-effect)), not only to future leavers. Switching from Delete or Disable to Disconnect withdraws each delete or disable the rule queued that has not been exported yet, including one waiting to be retried after a failure, and disconnects the object instead, so it stays as it is. One already exported, or being exported at that moment, goes ahead as queued. Switching between Delete and Disable replaces a queued delete or disable not yet exported with the other. Switching from Disconnect to Delete or Disable does not reach objects that left the rule's scope earlier: those were settled when they left (disconnected, or their join kept), and the rule no longer covers them. To deprovision them, see [Removing objects no rule ever covered](#removing-objects-no-rule-ever-covered).

One case sits outside the action altogether: provisioning that was **never exported**. If JIM has staged a new object for the Connected System (a Connected System Object in **Pending Provisioning** status, carrying a Create Pending Export) and the Metaverse Object leaves scope or is deleted before any export has run, there is nothing in the Connected System for either action to apply to. JIM cancels the provisioning instead: the unsent Create Pending Export and the Connected System Object are removed together, and nothing is exported. The same happens when the rule that was creating the object stops covering the person while another export rule that provisions still covers them: JIM cancels the queued creation, and the remaining rule creates the object with its own values in the same synchronisation. Once a Create has been sent, confirmed or not, the object may exist in the Connected System and the Deprovisioning Action applies as described above. The cancellation is reported on the Activity as a [**Provisioning cancelled**](activity-execution-items.md) outcome, so it is visible in the causality tree and Table view rather than only in logs.

Configure the action in the export section of the Synchronisation Rule editor. To review the deprovisioning behaviour of every export rule for an object type in one place, use the **Downstream Deprovisioning** panel on the Metaverse Object Type page (Admin, Schema, then the object type), where the action can also be changed inline.

## :material-account-lock-outline: How an LDAP directory disables an account {#ldap-disable-method}

The LDAP Connector disables an account the way its directory type does, unless the Connected System's **Disable Attribute** and **Disable Value** settings say otherwise:

| Directory | With both settings empty |
|-----------|--------------------------|
| Active Directory, Samba AD | Sets the `ACCOUNTDISABLE` bit of `userAccountControl`, keeping its other flags |
| 389 Directory Server | Sets `nsAccountLock` to `TRUE` |
| OpenLDAP | Sets `pwdAccountLockedTime` to `000001010000Z`, a lock only an administrator removes (needs the password policy overlay) |
| Any other LDAP directory | None: the disable fails, naming these settings |

With both set, JIM writes Disable Value to that attribute instead, on any directory type: `loginDisabled` and `TRUE` for NetIQ eDirectory, say. Saving refuses one without the other, `userAccountControl` (a flag word), and an attribute missing from the schema JIM last read. To re-enable a returning person's account, JIM undoes the same method: it clears the bit, removes the attribute, or, with **Enable Value** set, writes that to Disable Attribute (`FALSE`, say). Saving refuses an Enable Value with no Disable Attribute, or one the same as Disable Value.

## :material-account-lock-open-outline: Re-enabling a returning person's account {#re-enable}

An export rule set to **Disable** has a **Re-enable when the person returns** setting. With it on, JIM re-enables an account it disabled once the rule covers the person again, whether the account is rejoined or was never disconnected. The re-enable goes out with the person's other changes on the next export run.

- **It is on for a new rule, and off for a rule that existed before the setting did.** Review those rules after upgrading. A returning person's account comes back with its old password and any group memberships it still has.
- **Only accounts JIM disabled are re-enabled.** One an administrator disabled is left alone, as is one JIM disabled before the upgrade that added the setting. When an import shows an account going from disabled to enabled, JIM forgets that it disabled it, so disabling it by hand afterwards stands.
- **An Attribute Flow that sets the enabled state decides instead**, whichever covering rule it belongs to: `userAccountControl` on Active Directory, `accountEnabled` on Microsoft Entra ID, or the Disable Attribute.
- **Turning it on also covers people who have already returned** and whose accounts JIM disabled, when they are next synchronised.

JIM cannot tell these cases apart, so check them by hand:

- An administrator decides that an account JIM disabled must stay disabled. JIM re-enables it if the person returns. Turn the setting off, or flow the enabled state.
- An account was enabled between two imports, so JIM never read it as disabled. JIM still counts it as one it disabled.
- The [Connector Space](connector-space.md) was cleared. The record goes with it, so its accounts stay disabled.

## :material-backup-restore: What a rule wrote, when the object stays

An export rule also has an **Out-of-Scope Action** (**When objects fall out of scope** on its Scope tab). It applies when the rule stops covering a Connected System Object that stays: another export rule manages the object or takes it over, or the object was joined on import and another rule still covers it. Where no rule keeps the object, the Deprovisioning Action applies instead, and the Out-of-Scope Action does nothing.

```jim-diagram
archetype: decision
title: What happens to the values an export rule wrote when an object leaves its scope
desc: 'When a Metaverse Object leaves an export rule''s scope, it matters first whether another rule keeps the Connected System Object. If none does, the rule''s Deprovisioning Action applies to the object. If another rule keeps it, the rule''s Out-of-Scope Action decides what happens to the values it wrote. Recall this rule''s values, the default, clears each attribute the rule wrote on the object''s Pending Export, except any another rule still writes, and records Values recalled. Leave the values in place stages nothing, and JIM no longer manages them.'
start: {label: Object leaves the rule's scope}
questions:
- {id: keep, label: 'Does another rule keep the object?'}
- {id: action, label: Out-of-Scope Action}
outcomes:
- {id: deprovision, label: Deprovisioning Action applies, sub: to the object itself}
- {id: recalled, label: Values recalled, sub: "cleared on the object's Pending Export", good: true}
- {id: left, label: Values left in place, sub: JIM no longer manages them}
answers:
- {from: keep, to: deprovision, label: 'no'}
- {from: keep, to: action, label: 'yes'}
- {from: action, to: recalled, label: Recall this rule's values (default)}
- {from: action, to: left, label: Leave the values in place}
```

- **Recall this rule's values** (the default): the same synchronisation clears each attribute the rule wrote, on the Connected System Object's Pending Export. The object's execution item records **Values recalled**, naming the rule and the attributes.
- **Leave the values in place**: nothing is staged. The values stay as they are, and JIM no longer manages them.

Under either action, a change the rule had queued for the Connected System Object and not yet exported is withdrawn when the object leaves its scope, so the rule sends nothing after it has left. If the object has not been created yet, JIM still creates it, but without the values this rule queued for it. The exception is the rule that creates the object: its values stay, because the creation needs them. The object's execution item records **Pending Export changes withdrawn**, and [Sync Preview](sync-preview.md) and the scope-change preview list it beforehand. Changes other rules queued are untouched, and a change a Connector is already exporting, or a creation it has already attempted, is left to finish; that creation may have written the rule's values, so **Recall this rule's values** queues their clears behind it.

Recall never clears:

- an attribute another rule covering the Connected System Object still writes; that rule's value stands
- the Connected System Object's anchor or naming attribute, an attribute the Connected System accepts only when an object is created, or one written by an **Initial Export Only** mapping; saving a rule set to Recall that does not provision warns you, naming any such attribute it writes
- a [Connector-defined attribute](connected-system-schema.md#connector-defined-attributes), where no value means "let the Connected System decide"
- an attribute the Connected System Object holds no value for

Recall acts only on Connected System Objects the rule wrote to. JIM records which export rules cover each object, and a rule that does not manage an object recalls only from objects in that record, never from one it never covered, whatever that object holds. A rule recalls nothing from an object until JIM has recorded that the rule covers it; after an upgrade, [recording finishes first](../administration/upgrading.md#after-the-upgrade-export-rule-coverage). A rule that manages an object recalls when another provisioning rule takes the object over. Disabling a rule is a pause: nothing is recalled, and the values stay for when it is switched back on.

Changing the setting applies the next time an object leaves the rule's scope; no synchronisation is needed, and Connected System Objects that have already left keep what they have. The [Configuration Change Preview](configuration-changes.md) of a scope change shows the objects whose values would be recalled.

### Deleting an export rule, or one of its Attribute Flows

Deleting an export rule that wrote values to Connected System Objects, whether it covers them alongside another rule or manages them itself (it provisioned them, or joined them by export matching), shows how many objects hold each attribute it wrote, and offers the same choice as [deleting an import rule](removing-a-synchronisation-rule.md). The choice appears even when the rule is a system's only export rule:

- **Recall the attribute values** (the default): the rule is disabled at once, and a background operation clears those attributes on each Connected System Object the rule covers or manages, except any another rule covering the object still writes, stages the changes as Pending Exports, and deletes the rule as its last step. Recall never clears an anchor or naming attribute, an attribute written only on create, an **Initial Export Only** attribute, or a [Connector-defined attribute](connected-system-schema.md#connector-defined-attributes). Each object is recorded as **Values recalled** on the operation's Activity. If the recall cannot find some of the objects it expected, the Activity completes with a warning saying how many.
- **Keep the attribute values**: the rule is deleted at once and the values stay, and JIM no longer manages them. The choice is recorded on the deletion's Activity.

What happens to the Connected System Objects the rule manages is the same under both choices, and the dialog states it with counts:

- An object another enabled export rule can take over is **handed to that rule**: it provisions the same Object Type and covers the object (if several do, the one created first wins), and it manages the object from then on. Each hand-over is recorded on the Activity as **Handed to another export rule**.
- Every other object **stays joined, managed by no export rule**. JIM never deprovisions an object because its rule was deleted. To remove such objects, take them out of the rule's scope before deleting it, so that the rule's Deprovisioning Action applies to them.

Removing an export Attribute Flow offers the same choice for its attribute; with **Recall**, saving the rule queues the operation that clears it, on the objects the rule manages as well as those it covers. On the other surfaces, `Remove-JIMSyncRule` and `Remove-JIMSyncRuleMapping` take `-KeepContributedValues`, and the REST delete endpoints a `keepContributedValues` query parameter; see the [PowerShell reference](../powershell/synchronisation-rules.md) and the [interactive API reference](../../api/reference/).

## :material-link-lock: When an import rule holds the join

A join an import Synchronisation Rule made is protected from an export rule's Deprovisioning Action. When an export rule set to **Disconnect** (or set to **Disable**, once the disable has been exported) would break the join of a Connected System Object, and the join was made by an import rule that is enabled and still has the object in scope, JIM keeps the join instead:

- under Disconnect nothing is exported; under Disable only the disable is, and the attribute values stay as they are
- a change the export rule queued for the Connected System Object while the object was in scope, and not yet exported, is withdrawn
- the import rule's Out-of-Scope Action is not triggered
- the export rule stops covering the Connected System Object
- the Activity records it once as **Left export scope, join kept**, naming the export rule and the import rule that holds the join

**Disable** still disables the Connected System Object, and **Delete** is unaffected: the object is deleted. If JIM cannot decide whether the import rule still has the object in scope, it keeps the join and reports that, rather than break a join it cannot show is safe to break.

## :material-clock-outline: When a change to an export rule takes effect

JIM evaluates a Metaverse Object against the export rules whenever a synchronisation changes its values. A change to the rule is different: it can move objects whose values have not changed at all into or out of the rule's scope, or change what happens to objects already outside it. So when you save an export rule in a way that can do either, JIM marks every Metaverse Object of the rule's object type for review:

- creating an enabled export rule
- enabling a disabled export rule
- switching **Provision to Connected System** on
- changing the rule's Scoping Criteria, whether widening or narrowing them
- changing the rule's Deprovisioning Action

The next synchronisation of any Connected System reviews each marked object against the rule as it now stands, whether it is a Full or a Delta Synchronisation, and even when a Delta Synchronisation has nothing new to import. An object now in scope is provisioned (when the rule provisions), and a joined object that has left scope is deprovisioned according to the Deprovisioning Action. The review appears on that run's Activity as the **Reviewing exports** step. It records an **Export Review** execution item, named after and linking the Metaverse Object, for each object it provisioned, deprovisioned, queued an export for or delivered a changed value to; an object it found already as the rule wants it gets none, so the few objects a change actually moved are not lost among the whole type. It reviews every object of the type once, so on a large population expect that run to take longer than usual.

Some changes deliberately mark nothing:

- **Disabling a rule, or switching provisioning off**<br /> The rule stops acting from then on; nothing it already created is deprovisioned.
- **Renaming a rule, or editing its Attribute Flow**<br /> Neither can move an object into or out of scope. A changed export Attribute Flow reaches existing objects at the target system's next Full Synchronisation, which corrects every object to the new configuration while the rule [enforces state](synchronisation-rules.md#export-outbound) (the default). With Enforce State off, an object picks the change up only as its values change: an expression mapping is evaluated again whenever any of the object's values changes, and a direct mapping only when its own source does, exporting just the values that changed.

A synchronisation marks objects for the same review itself when it disconnects one from a Connected System an export rule provisions to, so a Connected System Object deleted directly in the target system is provisioned again by that run (see [Projection and provisioning](synchronisation-rules.md#projection-and-provisioning)).

A Metaverse Object that JIM creates or changes outside any synchronisation is marked for the same review, because no synchronisation visits it: the initial administrator created at first sign-in, a profile value refreshed at a later sign-in, and the objects [Example Data](example-data.md) generates. The next synchronisation of any Connected System, a Delta Synchronisation included, reviews each one against every export rule, so the outcome is the same whether the object or the rule came first. For an object whose values changed, the review also delivers those changes: a new or changed value is staged for the Connected System Objects the object already has, and a removed value is removed from them, exactly as if a synchronisation had made the change. A value the target system holds that JIM never managed is left alone. A change saved while a synchronisation is reviewing the object is kept for the next one. Upgrading from v0.17.0 or earlier marks every internal Metaverse Object (the initial administrator and any Example Data objects) for this review once, so the next synchronisation provisions any an export rule should already have reached. A value changed outside synchronisation on v0.17.0 or earlier reaches the objects the object already has only when it next changes.

The built-in [Temporal Scope Reconciliation](schedules.md#built-in-schedules) flags the Metaverse Objects a relative date has moved across an export rule's boundary for the same review.

While objects wait, the export rule and the Metaverse Object Type's page show **Export review pending: N**, and an Administrator opening a flagged Metaverse Object sees **Awaiting export review**.

A change saved while a synchronisation is already running is not lost: that run carries on with the rules as they were when it started, and leaves the review for the next one.

**Changes saved on v0.16.0 or earlier.** Only changes saved on a later release are reviewed. If an export rule was created, re-enabled, switched to provisioning or re-scoped on v0.16.0 or earlier, objects it should have provisioned or deprovisioned may still be waiting for a change of their own. On a rule that provisions, switch **Provision to Connected System** off and save, then switch it on and save again: the next synchronisation reviews every object of the rule's type. On a rule that does not provision, the next change saved to its Scoping Criteria reviews them. A Deprovisioning Action switched from Delete to Disconnect on v0.16.0 or earlier leaves the deletes it queued before the switch in place; to have them withdrawn, switch it to Delete and back to Disconnect, saving each time, before the next export runs. That reaches Connected System Objects JIM still manages; a delete v0.16.0 or earlier left queued for an object it had already disconnected is still exported.

## :material-text-box-search-outline: Seeing what a run has deprovisioned

Every delete queued by a Deprovisioning Action is reported on the Activity of the run that staged it, so you can see exactly which Connected System Objects are about to be removed before the next export runs. Each queued delete appears on the deleted Metaverse Object's execution item as a **Pending Export** outcome nested beneath the **Metaverse Object deleted** outcome that caused it, naming the Connected System the object is being removed from and the export rule whose Deprovisioning Action queued it, and is counted in the Activity's Pending Exports total. Where several export rules cover the object, that is the rule whose Delete won. A leaver's execution item therefore reads as the whole chain: disconnected, Connected System Object deleted, Metaverse Object deleted, then one Pending Export per downstream object being deprovisioned. Open the outcome to see the Pending Export's detail.

This applies wherever the deletion happens: during a Synchronisation Run Profile (when the Metaverse Object Type's [deletion rule](../concepts/jml-lifecycle.md#deletion-rules) has no grace period, so the Metaverse Object is deleted inline), and in the background [Scheduled Metaverse Object Deletion](activities.md#scheduled-metaverse-object-deletion) batch that deletes Metaverse Objects once their grace period expires.

A delete queued because an object left an export rule's scope, whether its own values changed or a [change to the rule](#when-a-change-to-an-export-rule-takes-effect) moved it, is reported the same way: as a **Deprovision queued** outcome on that object's execution item, naming the Connected System the Connected System Object is being removed from, and counted in the Activity's Pending Exports total.

Where the rule's Deprovisioning Action is **Disconnect**, the Connected System Object stays in the Connected System and nothing is queued, so the run reports a **Disconnected from target system** outcome instead, in the same place: on the execution item of the object that left scope, or beneath the **Metaverse Object deleted** outcome when the Metaverse Object was deleted. It names the Connected System and the export rule whose action left the object in place, and links the object that JIM no longer manages. It is not counted as a Pending Export. [Sync Preview](sync-preview.md) predicts both outcomes in the same place.

## :material-eye-outline: Previewing a destructive toggle change

Two of a Synchronisation Rule's settings can turn a routine scope exit into something you cannot take back: the **Deprovisioning Action** above, and an import rule's **Out-of-Scope Action** (whether objects that leave import scope keep their Metaverse Object join or are disconnected). Both are single dropdowns, and before this preview existed the first sign of what one meant was the synchronisation run that acted on it.

The **Preview Deprovisioning Impact** button, which appears beside the editor's save button once you have edited either action, starts a [Configuration Change Preview](configuration-changes.md#previewing-a-change-before-you-make-it) of the toggles as they stand on the form, evaluated against the rule's saved configuration, changing nothing. It answers two different questions and keeps them apart:

- **What the next synchronisation would do differently.** Objects the rule already has something to act on: a Connected System Object the rule manages or covers, whose Metaverse Object is already outside the rule's scope with its deprovisioning not yet settled, would be deleted from the target system rather than disconnected (or the reverse; an object whose delete has already been exported is left out, because the delete goes ahead either way). Objects the rule never covered are not counted, and a joined object outside import scope, or already marked obsolete, would be disconnected rather than keep its join (or the reverse). Where those disconnections would take a Metaverse Object's last connector, the preview follows the chain and reports which identities would become eligible for deletion.
- **What changes for every object the rule manages.** Flipping an export rule's action to Delete deletes nothing today, but it changes what every future scope exit means for every Connected System Object the rule manages or covers. The preview states that exposure as its own count ("scope-exit action changes"), so "3,400 objects in this system move from Disconnect to Delete" reads at a glance without overstating what the save itself does.

Where several import rules cover the same object type, an object that leaves the last of them keeps its join if any rule that held it says Remain joined (see [Scoping Criteria](scoping-criteria.md#several-rules-for-the-same-objects)). So switching a rule to Disconnect while another says Remain joined disconnects only the objects that other rule never held: the preview says so by name, and counts only those.

Saving with a current preview on screen states its counts on the confirmation and records the preview against the change's [Activity](activities.md); edit either toggle afterwards and the preview is marked stale and contributes nothing. Automation gets the same evaluation through [`New-JIMConfigurationChangePreview -SyncRuleId`](../powershell/previews.md) and the REST API's `POST sync-rules/{id}/destructive-toggles/preview` endpoint.

[Sync Preview](sync-preview.md#objects-outside-an-export-rules-scope) explains an object outside an export rule's scope: a note reading **Outside the scope of** the rule **: left alone** when the rule never covered it; the outcome **Left export scope, join kept** when an import rule holds the join; and, beside a deprovisioning outcome, a note reading **Managed since** or **Covered since** a date. The scope-change preview and the Deprovisioning Action change preview count only Connected System Objects the rule manages or covers. Those previews, and the preview of deleting a Connected System, list **Left export scope, join kept** for an object whose join an import rule holds, with any queued changes the run would withdraw for it. Each run also logs one summary line per rule counting the objects it left alone.

## :material-table-search: Which export rules hold a Connected System Object

A Connected System Object's page has an **Export rules for this object** panel listing each enabled export rule that targets its Object Type, with these columns:

| Column | Shows |
|--------|-------|
| **Synchronisation Rule** | The export rule |
| **Relationship** | **Manages**, **Covers**, **Never covered**, or **Leaving: delete queued** |
| **Since** | When the rule began managing or covering the Connected System Object |
| **Deprovisioning Action** | What the rule does when the Connected System Object leaves its scope |

The REST API and the PowerShell module return the same information for a Connected System Object. Check it before changing a rule's action, to see which Connected System Objects the change would reach.

## :material-update: After upgrading from v1.0.0 or earlier {#after-upgrading}

The first synchronisation, or scheduled Metaverse Object deletion, after the upgrade first finishes recording which Connected System Objects each existing export Synchronisation Rule already covers. A synchronisation shows it in its Activity as a step named **Recording export rule coverage**; it runs once per rule, and on a large deployment it adds time to that first run. If it cannot be completed, the synchronisation fails, and a scheduled deletion waits and tries again. The worker also records it in the background while idle, so it may already be complete.

Until a rule's coverage is recorded, a rule starting to cover a Connected System Object sends only changed attributes, not [everything it writes](scoping-criteria.md#several-rules-for-the-same-objects). Objects in a rule's scope when it is recorded count as covered, so a leaver in the first synchronisation after the upgrade is still deprovisioned.

Deletes and disables queued before the upgrade still export. Wherever a scoped export rule targets a Connected System that JIM also imports from, review the queued Pending Exports of type Delete before the first export after upgrading: an earlier release may have queued deletes for Connected System Objects the rule never covered.

### LDAP leavers disabled, not deleted {#ldap-delete-behaviour}

In v1.0.0, the LDAP Connector's **Delete Behaviour** setting could turn every delete JIM exported to a directory into a disable. That setting is gone: the export rule's Deprovisioning Action decides. So that an upgraded directory goes on disabling leavers, the worker converts it as it starts:

- **The rules.** For each LDAP Connected System whose Delete Behaviour was **Disable**, every export rule whose Deprovisioning Action was **Delete** becomes **Disable**. Rules set to **Disconnect** are left alone.
- **The queue.** Deletes already queued for that Connected System become disables, as v1.0.0 would have exported them.
- **The record.** Each converted rule has an Update Activity attributed to System, under that startup's **System Initialisation** Activity, with a change reason saying why; the worker also logs a warning naming each Connected System and its rules.
- **The Disable Attribute.** It is now an optional override ([how](#ldap-disable-method)). A system whose Delete Behaviour was **Disable** through an attribute other than `userAccountControl` keeps it, with Disable Value `TRUE` as v1.0.0 wrote, so leavers are disabled as before. Any other value is cleared. Each system changed has an Update Activity attributed to System saying why.

Where a disable cannot be done, on a generic LDAP directory with no Disable Attribute or for a rule that deprovisions groups, the export reports it and deletes nothing; change that rule's Deprovisioning Action to Delete or Disconnect if that is what you want.

## :material-broom: Removing objects no rule ever covered

Connected System Objects that no export rule ever managed or covered are not cleaned up automatically, by design: JIM cannot tell a stale object from one it was never meant to touch. To deprovision such objects, make a rule cover them first, then take them out of its scope:

1. Create an export Synchronisation Rule for the Connected System and Object Type, with **Provision to Connected System** off, or temporarily widen an existing one. Set its scope to include the Metaverse Objects of the stale Connected System Objects, and set its **Deprovisioning Action** to the one you want (Delete, Disable or Disconnect).
2. Run a synchronisation, so the rule covers those Connected System Objects.
3. Open a few of the Connected System Objects' Connected System Objects: the **Export rules for this object** panel should list the rule as **Covers**, with the date it began.
4. Change the rule's scope to exclude those Metaverse Objects, and synchronise again. The rule deprovisions each Connected System Object with its action.
5. Review the queued Pending Exports before the next export, then disable or delete the temporary rule.

A Connected System Object an enabled import rule joined, with that rule still holding the object in scope, keeps its join under Disconnect or Disable; see [When an import rule holds the join](#when-an-import-rule-holds-the-join).
