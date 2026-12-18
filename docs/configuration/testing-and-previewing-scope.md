---
title: Testing and Previewing Scope
description: "Test whether one object would be in a Synchronisation Rule's scope, and preview which objects a change to its Scoping Criteria would move in or out."
type: object
audience: administrator
---

# Testing and Previewing Scope

Before a Scoping Criterion decides which objects a Synchronisation Rule manages, you can ask two questions of it: would this one object be in scope, and which objects would move if I changed the criteria. Both answer without running a synchronisation or changing anything. This page covers each; [Scoping Criteria](scoping-criteria.md) explains how criteria are built and evaluated.

```jim-diagram
archetype: flow
title: Checking a scope change before saving it
desc: An administrator edits the Scoping Criteria on the Scope tab, tests whether one object would be in scope with Test this scope, previews which objects would move with Preview Scope Impact, then saves. Neither check changes anything.
steps:
  - { id: edit, label: Edit criteria, badge: 1 }
  - { id: test, label: Test this scope, badge: 2, note: one object }
  - { id: preview, label: Preview Scope Impact, badge: 3, note: every object }
  - { id: save, label: Save, badge: 4 }
```

## :material-flask-outline: Testing a scope

The **Test this scope** panel at the foot of the Scope tab answers whether one object would be in scope, before anything runs. It evaluates the criteria as they stand on the form, saved or not, with the same evaluation a synchronisation uses, so a test cannot pass where a synchronisation would not.

- **Values**<br /> Each attribute the criteria compare gets an editor for its type: a date for a date/time attribute, True or False for a Boolean, several values for a multi-valued attribute. An attribute left untouched, or with **No value** ticked, holds no value. **From an object** loads a real object's values instead (a Connected System Object for an import rule, a Metaverse Object for an export rule), which you can then edit to try a variation.
- **Connections**<br /> For an export rule with a [connection criterion](scoping-criteria.md#scoping-by-connection), each connection the criteria name has a tick box: tick the ones the tested object has. **From an object** ticks the object's own, which you can then change, to try a leaver who has lost one.
- **Run as of**<br /> Relative dates resolve against the date and time you choose (UTC), or the current time when you leave it empty. Use it to check a leaver rule on the day it should let go.
- **Result**<br /> Whether the object is in scope, each group and criterion with what the object held, and when the outcome next changes as time passes, the values staying the same. For example, a leave date of 1 November under *after* `30 days ago` reports that the object leaves scope at midnight UTC on 1 December.

To keep a test and run it again after later changes, choose **Save as test case**: the case keeps the values and the connections you tested. See [Configuration Tests](configuration-tests.md).

Automation gets the same test through [`Test-JIMScope`](../powershell/scoping-criteria.md#test-jimscope) (`-ConnectedObjectTypeId` for the connections) and the REST API's `POST sync-rules/{id}/scoping-criteria/test` endpoint (`connectedObjectTypeIds`), which test the saved criteria.

## :material-eye-outline: Previewing a scope change

Changing a Scoping Criterion decides which objects the rule manages at all, and what that costs is decided by a different setting sitting beside it: narrowing an import rule takes objects out of scope, and the **Out-of-Scope Action** then decides whether their Metaverse Object joins survive; narrowing an export rule can delete the Connected System Objects that leave from the target system, per the **Deprovisioning Action**, but only objects the rule manages or has covered; an object it never covered is left alone. Widening pulls objects in, projecting and provisioning identities nobody has counted.

The **Preview Scope Impact** button, which appears beside the editor's save button once you have edited the criteria, starts a [Configuration Change Preview](configuration-changes.md#previewing-a-change-before-you-make-it) of the criteria as they stand on the form, evaluated against the rule's saved criteria, changing nothing. It reports each object that would move, split by what the move actually costs it:

- **Leaving an import rule's scope**<br /> A joined object whose join would break, taking whatever it contributed out of the Metaverse with it; a joined object that would keep its join and stop receiving Attribute Flow; and an unjoined object that stops matching and loses nothing. Where a broken join would take a Metaverse Object's last connector, the preview follows the chain and reports which identities would become eligible for deletion.
- **Leaving an export rule's scope**<br /> A Metaverse Object with a Connected System Object in the target system that the rule manages or has covered, which the **Deprovisioning Action** then removes from the target or disconnects and leaves in place (an object the rule never covered is left alone and not counted, and one whose join an enabled import rule holds keeps its join under Disconnect and Disable); a Metaverse Object with no target object that a provisioning rule would have created a Connected System Object for and now will not; and a Metaverse Object with no target object under a rule that does not provision, which leaves scope with nothing to remove. Where another export rule that provisions still covers the person, the object is not removed: the preview shows it as **Handed to another rule**, naming the rule that takes it over, or, for an object not created yet, cancels the creation and shows the object the named rule provisions in its place.
- **Entering scope**<br /> What each object would become, by the evaluation a synchronisation runs: a Metaverse Object projected, a join to an existing one, or an object provisioned into the target Connected System. An export rule that does not provision, or whose target object already exists, creates nothing: it reports the object entering export scope and, per attribute it would update, the old and new values.

Two answers are deliberately negative rather than reassuring. Removing every criterion is called out as a warning, because it hands the rule every object of its type and is one click away from tidying up. And where another import Synchronisation Rule covers the same object type with **no** criteria of its own, that rule keeps every object in scope whatever this one says, so narrowing this rule disconnects nobody: the preview names that rule and counts no departures, rather than reporting a disconnection wave that would never happen.

## :material-book-open-variant-outline: Related

- [Scoping Criteria](scoping-criteria.md): building criteria, and how they are evaluated
- [Configuration Tests](configuration-tests.md): keeping a scope test and running it again
- [Configuration changes](configuration-changes.md#previewing-a-change-before-you-make-it): previewing any proposed configuration edit
- [Scoping Criteria cmdlets](../powershell/scoping-criteria.md#test-jimscope): `Test-JIMScope` and the other scoping cmdlets
