---
title: People and Workloads
description: "Which accounts belong to a person and which to a Workload, and how a Workload is described and stored in each Connected System."
type: concept
audience: implementer
---

# People and Workloads

A **Workload** is software that signs in to other systems, such as an application, a script or a scheduled task. It has a built-in [Metaverse Object Type](../configuration/metaverse.md#object-types) of its own, beside User and Group. Most directories call its account a **service account**; other names for the same thing are non-human account, non-person entity and service principal.

An account is how one system stores someone or something. The Metaverse holds the someone or something: a person is a User, and a piece of software is a Workload. Each is joined to its accounts, wherever they are. Keeping the two apart means that a rule written for people, such as one that disables leavers, never reaches the account a payroll application runs under.

```jim-diagram
archetype: decision
title: Whether an account belongs to a User or a Workload
desc: 'For each account, ask who or what signs in with it. If software does, the account belongs to a Workload. If a person does, ask whether it is their everyday account. If it is, it belongs to their User. If it is another account of theirs, such as an administrator account, or one that several people share, it is still used by people, so it is a User too, with a Type that says which kind.'
start: {label: An account}
questions:
- {id: software, label: 'Does software sign in with it?'}
- {id: everyday, label: 'Is it one person''s main account?'}
outcomes:
- {id: workload, label: Workload, sub: 'an application, script or task', good: true}
- {id: user, label: User, sub: the person}
- {id: second, label: User, sub: with a Type that says which kind}
answers:
- {from: software, to: workload, label: 'yes'}
- {from: software, to: everyday, label: 'no'}
- {from: everyday, to: user, label: 'yes'}
- {from: everyday, to: second, label: 'no'}
```

## :material-account-question-outline: Which one an account is

Ask who or what signs in with it, not where it is stored or what it is called.

| Account | Metaverse Object Type | Why |
|---|---|---|
| An employee's or contractor's main account | User | A person signs in |
| A person's separate administrator account | User | A person signs in, with more access |
| A shared mailbox or reception desk account | User | People sign in, though more than one |
| An emergency ("break glass") account | User | A person signs in, on a bad day |
| A test account | User | A person signs in to try something |
| The account an application, script or scheduled task runs under | Workload | Software signs in |
| An integration between two systems | Workload | Software signs in |

An administrator, shared or test account stays a User of its own, separate from the person's main one. Set its **Type** to say which kind it is, so that Scoping Criteria and [Predefined Searches](../configuration/predefined-searches.md) can tell it apart.

## :material-robot-outline: What a Workload holds

A Workload has the built-in attributes that describe an account rather than a person: **Display Name**, **Description**, **Account Name**, **Status**, **Type**, **Email**, **User Principal Name**, **Account Enabled**, **Account Expires** and the directory identifiers among them. It has no job title, manager or start date. Bind any other attribute you need on the Object Type's **Attributes** tab ([Metaverse](../configuration/metaverse.md#attributes)).

**Type** says what the software is, in words you choose: `Application`, `Script`, `Integration` or `Scheduled Task`, for example. It does not say how a system stores the account, because one Workload can be stored differently in each.

Groups can have Workloads as members, and references between Workloads, Users and Groups synchronise as they do for people. The deletion settings are the Workload type's own, so you can give software a longer [grace period](../configuration/metaverse.md#grace-period) than people.

## :material-file-tree-outline: Workloads stored in different ways {#stored-in-different-ways}

A directory can store a service account as an ordinary user object, or as an Object Type of its own, as Active Directory does with group Managed Service Accounts. In the Metaverse, both are Workloads: how a directory stores the account does not change what it is for.

Where JIM provisions Workloads, export Synchronisation Rules decide which Object Type each one becomes. Create a rule for each Object Type, and give each rule [Scoping Criteria](../configuration/scoping-criteria.md) that pick out its own Workloads.

```jim-diagram
archetype: comparison
title: One Metaverse Object Type provisioned as two directory Object Types
desc: 'Two export Synchronisation Rules cover the Workload Object Type in the same LDAP directory. The first is scoped to Workloads whose Type is Application, and provisions each as an applicationProcess object. The second is scoped to Workloads whose Type is Script, and provisions each as an inetOrgPerson object, an ordinary user. The criteria are illustrative.'
columns: [{label: First export rule}, {label: Second export rule}]
rows:
- label: Metaverse
  cells:
  - {text: Workload}
  - {text: Workload}
- label: Scope
  cells:
  - {text: Type equals Application}
  - {text: Type equals Script}
- label: Directory
  cells:
  - {text: applicationProcess, sub: an Object Type of its own}
  - {text: inetOrgPerson, sub: an ordinary user object}
footer: 'Illustrative criteria: scope on any attribute that tells yours apart'
```

Write the two sets of criteria so that no Workload meets both: only one of the rules can provision it, and the other records an error at every synchronisation ([Several rules for the same objects](../configuration/scoping-criteria.md#several-rules-for-the-same-objects)). Each [Connector's page](../connectors/index.md) says what it can create.

## :material-book-open-variant-outline: Related

- [Move Service Accounts to Workloads](../configuration/moving-to-workloads.md): when service accounts are already in the Metaverse as Users
- [Metaverse](../configuration/metaverse.md): Object Types, their attributes and their deletion settings
- [Predefined Searches](../configuration/predefined-searches.md): the built-in Workloads search, and searches of your own
