---
title: Microsoft Entra ID Object Matching Rules
description: "Which Object Matching Rules, Attribute Flows and settings to give Microsoft Entra ID users, for how your tenant's accounts are used."
type: object
audience: administrator
---

# Microsoft Entra ID Object Matching Rules

[Object Matching Rules](../configuration/object-matching-rules.md) decide which Microsoft Entra ID account belongs to which person. They matter twice: when JIM is connected to a tenant that already holds accounts, so it takes each existing account over rather than creating a second one, and when JIM loses track of an account it manages, so it finds the account again rather than creating another. This page gives the rules, Attribute Flows and settings to use with the [JIM Microsoft Entra ID Connector](jim-graph-connector.md), for each way a tenant's accounts are commonly used.

```jim-diagram
archetype: decision
title: Which Object Matching Rules to give Microsoft Entra ID users
desc: "Start from how the tenant is used. Where Entra ID is the source of people, match on the account's id, then its user principal name, with a deletion grace period. Where JIM provisions accounts to Entra ID, ask whether any secondary account, such as an administrator or test account, carries the person's employee ID. If none does, match on employeeId, then userPrincipalName. If some do, match on id, then userPrincipalName, flowing id into the Metaverse, with Remove Contributed Attributes On Obsoletion off."
start: { label: Microsoft Entra ID users }
questions:
  - { id: source, label: "Is Entra ID the source of people?" }
  - { id: shared, label: "Do secondary accounts carry the employee ID?" }
outcomes:
  - { id: c, label: "id, then userPrincipalName", sub: with a deletion grace period, good: true }
  - { id: a, label: "employeeId, then userPrincipalName", sub: flowed out by the export rule, good: true }
  - { id: b, label: "id, then userPrincipalName", sub: "id flowed in; obsoletion removal off", good: true }
answers:
  - { from: source, to: c, label: "yes" }
  - { from: source, to: shared, label: "no: JIM provisions" }
  - { from: shared, to: a, label: "no" }
  - { from: shared, to: b, label: "yes" }
```

Each configuration uses Simple mode, on the Connected System's **Matching** tab. There, the user Object Type's rules serve both decisions: whether an imported account joins a person, and whether a person JIM is about to provision already has an account. In Advanced mode, put the rules on an import Synchronisation Rule for users: rules on an export Synchronisation Rule alone never join an imported account.

The rules are tried in order. A rule the object has no value for, or that finds nothing, passes to the next one. A rule that finds more than one match stops, and nothing is joined, so a weaker rule never decides what a stronger one found ambiguous. Never match on `displayName`, which Entra ID lets any number of accounts share.

## :material-account-check-outline: Match accounts where only main accounts carry the employee ID

Use this where JIM provisions accounts to Entra ID and no administrator, test or other secondary account carries a person's employee ID.

| Order | Entra ID attribute | Metaverse attribute |
|-------|--------------------|---------------------|
| 1 | `employeeId` | Employee ID |
| 2 | `userPrincipalName` | User Principal Name |

- **Attribute Flows**<br /> The export Synchronisation Rule flows Employee ID to `employeeId` and User Principal Name to `userPrincipalName`. The user principal name must come from a Metaverse attribute: one built only by an expression on the export rule leaves the second rule nothing to compare.
- **Why this order**<br /> The employee ID survives a rename, which changes the user principal name. The user principal name catches accounts with no employee ID, such as a cloud-only administrator or a service account. Entra ID never lets two accounts share a user principal name, so the second rule can never find two.

Where even one secondary account carries a person's employee ID, use the next configuration. That person's employee ID finds two accounts, so JIM manages neither. When JIM provisions the person, it stops and creates nothing. When the tenant's accounts are synchronised, neither account is joined, and each is reported as an [Ambiguous Match](../configuration/object-matching-rules.md#two-objects-sharing-a-value) naming the other. That holds until the secondary account no longer carries the employee ID.

## :material-account-multiple-check-outline: Match accounts where secondary accounts carry the employee ID

Use this where JIM provisions accounts to Entra ID and secondary accounts carry the responsible person's employee ID, as many account models do to tie them to the person.

| Order | Entra ID attribute | Metaverse attribute |
|-------|--------------------|---------------------|
| 1 | `id` | Object Identifier |
| 2 | `userPrincipalName` | User Principal Name |

- **Attribute Flows**<br /> An import Synchronisation Rule for users flows `id` to Object Identifier, and projects nothing. The export Synchronisation Rule flows User Principal Name to `userPrincipalName`, as above. Object Identifier is also what [sign-in with Microsoft Entra ID](../administration/sso-setup/microsoft-entra-id.md) looks people up by.
- **Settings**<br /> Turn **Remove Contributed Attributes On Obsoletion** off on the user Object Type, on the Connected System's Schema tab.
- **Why this order**<br /> Entra ID assigns an account's `id` and never changes it, and JIM learns it when an account first joins. An account JIM has never joined, and a person JIM has never provisioned, have no Object Identifier to compare, so they pass to the user principal name. That is how an existing account is taken over the first time, and why a secondary account with the person's employee ID is left alone: its user principal name is no person's. The employee ID is never matched on.

Leaving **Remove Contributed Attributes On Obsoletion** on (the default) defeats the first rule when it is needed most. When an import reads that an account was deleted, JIM withdraws the values the account contributed, Object Identifier included. If the account is then restored under a new user principal name, it matches neither rule, and JIM creates a second account for the person. With the setting off, the person keeps the deleted account's Object Identifier, and the restored account is joined back by its `id`. Turning it off keeps every value the user Object Type contributed after an account is deleted, unreported, until the account returns; see [Obsoletion and contributed values](../configuration/connected-system-schema.md#obsoletion-and-contributed-values). Nothing else is lost either way: the restored account is left as it was restored.

## :material-account-arrow-left-outline: Match accounts where Entra ID is the source of people

Use this where Entra ID projects people into the Metaverse.

| Order | Entra ID attribute | Metaverse attribute |
|-------|--------------------|---------------------|
| 1 | `id` | Object Identifier |
| 2 | `userPrincipalName` | User Principal Name |

- **Attribute Flows**<br /> The import Synchronisation Rule that projects users flows `id` to Object Identifier and `userPrincipalName` to User Principal Name.
- **Settings**<br /> Give the person Metaverse Object Type a [grace period](../configuration/metaverse.md#grace-period). **Remove Contributed Attributes On Obsoletion** can stay on: while a person waits out the grace period, they keep their values, Object Identifier included.
- **Why this order**<br /> When an account is deleted, its person waits out the grace period rather than being deleted with it. If the account is restored in that time, even under a new user principal name, it rejoins the same person by its `id` instead of projecting another. The user principal name joins an account to a person who is already in the Metaverse from another Connected System, under the same user principal name.

## :material-backup-restore: Accounts deleted and restored

An administrator can delete an account JIM manages and restore it from Entra ID's deleted items, which brings back the same `id`, user principal name, groups, licences and mailbox. With either target configuration above:

- **Restored before JIM's next import**<br /> JIM never sees the account missing, and nothing changes.
- **Restored after JIM has staged creating it again**<br /> Entra ID refuses JIM's Create, because the restored account holds the user principal name. The next import reads the restored account, and the synchronisation joins it to the person in place of the account JIM was waiting to create. One export is refused along the way, and nothing is lost.
- **Restored under a new user principal name**<br /> With the second configuration, the restored account is joined back by its `id`, as long as JIM imports it before its next export. If JIM's export runs first, Entra ID accepts JIM's Create, because nobody holds the user principal name any more, and the person has two accounts. No Object Matching Rule can prevent that: the Create is accepted before JIM has seen the restore. The same happens when a person is renamed while their account is deleted. Both accounts are left as they are, and JIM manages the one it created.

## :material-book-open-variant-outline: Related

- [Object Matching Rules](../configuration/object-matching-rules.md): matching outcomes, matching on an expression, and testing a rule.
- [JIM Microsoft Entra ID Connector](jim-graph-connector.md): the Connector's setup and every setting.
- [Connected System Schema](../configuration/connected-system-schema.md): **Remove Contributed Attributes On Obsoletion** and the other Object Type settings.
