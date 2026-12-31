---
title: Move Service Accounts to Workloads
description: "Move service accounts that JIM holds as Users to the Workload Object Type, keeping every account and its group memberships as they are."
type: how-to
audience: administrator
---

# Move Service Accounts to Workloads

Follow this page when JIM holds service accounts, or other accounts that software signs in with, as Users and you want them to be [Workloads](../concepts/people-and-workloads.md). At the end, each one is a Workload joined to the same accounts as before. The accounts themselves are never deleted or created again, and they keep their group memberships.

A Metaverse Object cannot change its Object Type, so the move happens in two halves: JIM deletes the User and lets go of its accounts, then creates a Workload and joins it to them.

```jim-diagram
archetype: lifecycle
title: A service account's move from User to Workload
desc: 'A service account starts as a User joined to its accounts. Leaving the scope of the User rules releases it: a Full Synchronisation deletes the User and disconnects its accounts, which stay in their Connected Systems untouched. With the Workload rules enabled, a second Full Synchronisation projects a Workload and joins it to the same accounts. Only then do you export.'
states:
- {id: user, label: User, sub: joined to its accounts}
- {id: released, label: Released, sub: 'accounts kept, not joined'}
- {id: workload, label: Workload, sub: joined to the same accounts}
transitions:
- {from: user, to: released, label: out of User scope, note: 'the User is deleted'}
- {from: released, to: workload, label: Workload rules on, note: 'do not export before this'}
```

!!! danger "Keep the steps in order"
    If you export between the two halves, JIM removes the service accounts from their groups. That cannot happen if you follow the order here, with synchronisation paused throughout. Enabling the Workload rules while the Users still exist moves nothing: JIM leaves those Users as they are and reports a [Metaverse Object Type Conflict](../administration/troubleshooting-matching.md#metaverse-object-type-conflict-this-object-is-joined-to-metaverse-object-type-but-is-in-scope-of-import-synchronisation-rules-for-another-type) for each.

## :material-swap-horizontal: What changes and what stays

| Stays as it is | Changes |
|---|---|
| Every account in every Connected System, with its identifier | The Metaverse Object, which is a new object with a new ID |
| Group memberships in every Connected System | The Metaverse history: earlier changes stay with the deleted User, in [Deleted Objects](deleted-objects.md) |
| Users that are not service accounts | Values that only the User held, such as ones JIM generated or accumulated, which the Workload does not inherit |

If anything outside JIM refers to a service account by its Metaverse Object ID, update it afterwards.

## :material-clipboard-check-outline: Before you begin

- [ ] **Find what tells your service accounts apart.** You need Scoping Criteria that match every one of them and no person: a name prefix such as `svc-`, or the container they are in. The examples here use Account Name starting with `svc-`.
- [ ] **Back up JIM**, database and encryption keys together ([Backup & Disaster Recovery](../administration/backup-recovery.md)).
- [ ] **Rehearse it** in a test environment, or on one account first, with criteria that match that account alone.
- [ ] **Clear the queue.** Run your usual imports, synchronisations and exports, and check that no Connected System has [Pending Exports](connected-systems.md) waiting or errors to resolve.
- [ ] **Write down the settings you will put back:** the User Object Type's Deletion Rule, sources and grace period, and the Deprovisioning Action of each export Synchronisation Rule for Users.

These steps call the system the service accounts are imported from the **source**, and each system JIM exports them to a **target**.

## :material-cog-outline: 1. Prepare the rules {#prepare}

1. [Pause synchronisation](pausing-synchronisation.md), and wait until the status bar says **Nothing is running**. Start each run in this procedure by hand; the pause holds back everything else, including the scheduled deletion of Users in their grace period.
2. On each export Synchronisation Rule for Users that covers the service accounts, set the [Deprovisioning Action](deprovisioning.md) to **Disconnect**. JIM then lets go of an account when its User is deleted, rather than deleting or disabling it.
3. On the User Object Type, set the [Deletion Rule](metaverse.md#deletion-behaviour) to **When Authoritative Source Disconnected**, select the source, and set the grace period to zero. The User is then deleted as soon as the source lets go of it.

    **When Last Connector Disconnected** does not work here: the account in the target still counts as a connector, so the User is never deleted.

4. Create the Synchronisation Rules for Workloads, and leave each one **disabled**:
    - an import rule from the source, for the Workload Object Type, with projection on and Scoping Criteria that match the service accounts (Account Name starts with `svc-`), and one from any target that also supplies values for them, with projection off
    - an export rule to each target, for the Workload Object Type, with the Attribute Flows the User rule has for those accounts
    - an Attribute Flow that sets **Type** to what the software is, such as `Application`
5. Add [Object Matching Rules](object-matching-rules.md) for the Workload Object Type on the source and on every target. The ones you have for Users do not apply to Workloads, and without them JIM creates second accounts instead of joining the ones you have.
6. On every import Synchronisation Rule for Users that covers the service accounts, add Scoping Criteria that leave them out (Account Name does not start with `svc-`), with the Out-of-Scope Action **Disconnect from Metaverse**. The Configuration Change Preview lists the objects that would leave scope: check that it lists every service account and no person.

## :material-link-off: 2. Release the Users

1. Open a service account in the source's Connector Space and select **Preview Sync**. [Sync Preview](sync-preview.md) should show it disconnecting, its Metaverse Object deleted, and the target's object **disconnected**. If it shows a deletion from the target, go back to step 2 of [Prepare the rules](#prepare).
2. Run a **Full Synchronisation** of the source.
3. Search the Users for your service accounts. None should be left.

!!! danger "Do not export yet"
    The targets have updates queued that remove the service accounts from their groups. The next half withdraws them. If any service account is still a User, stop here and check the Deletion Rule; do not enable the Workload rules.

## :material-robot-outline: 3. Create the Workloads

1. Enable the Workload Synchronisation Rules, import and export.
2. Preview the same service account again. It should show a new Workload, and an **update** to the target. If it shows the target's object being **created**, the target's Object Matching Rule for Workloads is missing or finds nothing: correct it before you go on.
3. Run a **Full Synchronisation** of the source. JIM projects the Workloads, joins them to their accounts and withdraws the queued group removals.

## :material-export: 4. Put the settings back and export

1. Put back the Deprovisioning Action of each export rule, and the User Object Type's Deletion Rule, sources and grace period.
2. Look through the Pending Exports of each target. For the service accounts, there should be no creates, no deletes and no members removed from groups; updates to attributes your Workload rules set differently are expected.
3. Run an **Export** to each target, then its **Full Import** and **Full Synchronisation** to confirm the result.

## :material-check-decagram-outline: Check it worked

- **Workloads** > **All Workloads**, in the portal's navigation, lists every service account, and the Users list has none.
- A Workload's **Connections** tab shows the source and every target.
- In a target, one of the accounts has the same identifier as before and is still in its groups.
- No target has Pending Exports left for the service accounts.

Then [resume synchronisation](pausing-synchronisation.md).

If someone left while synchronisation was paused, and your source run processed it, JIM deleted that User and only disconnected their accounts, because the Deprovisioning Action was set to Disconnect. The source run's Activity lists each User it deleted: deal with those accounts by hand.

## :material-arrow-right-circle-outline: Next steps

- Set the Workload Object Type's own [Deletion Rule](metaverse.md#deletion-behaviour) and grace period.
- Point any script that lists service accounts at the built-in **Workloads** search, `workloads` ([Predefined Searches](predefined-searches.md#built-in-searches)).
