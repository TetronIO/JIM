---
title: Troubleshooting Matching and Rule Conflicts
description: What it means when an object cannot be matched, or when Synchronisation Rules disagree about it, how to fix each error, and how to check.
type: troubleshooting
audience: operator
---

# Troubleshooting Matching and Rule Conflicts

A synchronisation stops an object, rather than guess, when its [Object Matching Rules](../configuration/object-matching-rules.md) find the wrong number of objects, or when the [Synchronisation Rules](../configuration/synchronisation-rules.md) that cover it disagree. The rest of the run carries on, and nothing is joined, deleted or created in error. Each entry below is titled by the error on the object's [execution item](../configuration/activity-execution-items.md) (`Get-JIMActivityExecutionItem`), matching errors first. For every other synchronisation error, see [Troubleshooting Synchronisation](troubleshooting-synchronisation.md).

```jim-diagram
archetype: decision
title: What to correct, by the object's error
desc: "Read the error on the object's execution item. If it is Ambiguous Match, Ambiguous Provisioning Match or Could Not Join Due To Existing Join, matching stopped the object: if the message says the match is joined to an object of another Metaverse Object Type, release the matched account from that object; otherwise make the match unique, by correcting the data or the Object Matching Rule. If it is any other error on this page, the Synchronisation Rules that cover the object disagree: change their Scoping Criteria so that they do not both cover it, or, for Export Rules Overlap, have only one of them write the attribute."
start: {label: The object's error}
questions:
- {id: matching, label: 'Did matching stop it?', sub: Ambiguous or Could Not Join}
- {id: held, label: 'Held by another type?', sub: the message names it}
outcomes:
- {id: rules, label: Separate the rules, sub: by scope or by attribute}
- {id: release, label: Release the account, sub: from the object that holds it}
- {id: unique, label: Make the match unique, sub: correct the data or the rule}
answers:
- {from: matching, to: rules, label: 'no'}
- {from: matching, to: held, label: 'yes'}
- {from: held, to: release, label: 'yes'}
- {from: held, to: unique, label: 'no'}
```

## :material-vector-link: **Ambiguous Match**: `This object matches ... Metaverse Objects on ...`

**What it means.** An Object Matching Rule found more than one Metaverse Object for one Connected System Object, so JIM neither joined nor projected it. The message names the attribute and the values, and the execution item lists the Metaverse Objects that matched. Nothing is joined to the wrong person. The same error, with the message `This object's import Synchronisation Rules match ... different Metaverse Objects: ...`, means two import Synchronisation Rules for the object's type each found a different Metaverse Object; the message names each rule and what it found. A message containing `not joined yet` means [another object shares the match](../configuration/object-matching-rules.md#two-objects-sharing-a-value).

**How to fix.** Make the matched values identify one person: correct the duplicate data in the source or in the Metaverse, or change the Object Matching Rule to match on something unique, as [Matching outcomes](../configuration/object-matching-rules.md#matching-outcomes) describes. Where two rules disagree, change one rule's Object Matching Rules, or its scope, so that every rule that covers the object finds the same person.

**Check.** After a corrected source, import and synchronise as usual; after a changed Object Matching Rule, the next synchronisation processes every object of its Object Type. The object's execution item records a join or a projection.

## :material-vector-link: **Ambiguous Provisioning Match**: `This Metaverse Object matches ... Connected System Objects in '...' on ...`

**What it means.** Before provisioning, an export rule's Object Matching Rule found more than one existing Connected System Object in the target for one Metaverse Object, so JIM neither joined it to one nor provisioned another. The message names the Connected System, the rule and the values, and the execution item lists the Connected System Objects that matched. Nothing is staged for that export rule; the Metaverse Object's other export rules carry on.

**How to fix.** Make the matched values identify one Connected System Object: remove or correct the duplicate object in the target, correct the identity's data, or change the Object Matching Rule to match on something unique, as [Matching outcomes](../configuration/object-matching-rules.md#matching-outcomes) describes.

**Check.** After a corrected target, import it and synchronise as usual; after a changed Object Matching Rule, run a Full Synchronisation. The Metaverse Object's execution item records the join, or the provisioning, for that export rule.

## :material-link-variant-off: **Could Not Join Due To Existing Join**: `Cannot join this Connected System Object to Metaverse Object (...) - it already has a connector from this Connected System.`

**What it means.** The Metaverse Object this object matched is already joined to another object from the same Connected System, and a Metaverse Object has at most one Connected System Object per Connected System. Two records in the source almost always describe the same person. Neither join is changed.

**How to fix.** Find the two records (the message names the Metaverse Object, whose page lists what is joined to it) and remove or correct the duplicate in the source. If they are genuinely two people, the Object Matching Rule is matching on something they share: change it to something unique.

**Check.** After the next import and synchronisation, the object's execution item records a join or a projection.

## :material-link-variant-off: **Could Not Join Due To Existing Join**: `This Metaverse Object matches '...' in '...' on ..., but that object is already joined to '...', which is of another Metaverse Object Type (...)`

**What it means.** Before provisioning, an export rule's Object Matching Rules found one account for the Metaverse Object, and an object of another Metaverse Object Type is joined to it: a new Workload whose account a User still holds, for example. JIM neither took the account nor created a second one. It tries again on every synchronisation, and reports this until you resolve it.

**How to fix.** If the account belongs to this Metaverse Object, disconnect it from the one that holds it, or let that one be deleted; [Move Service Accounts to Workloads](../configuration/moving-to-workloads.md) does this for Users. If the two really have separate accounts, correct the data or the Object Matching Rule so that they do not match the same one.

**Check.** After the next synchronisation, the Metaverse Object's execution item records the join, or the provisioning.

## :material-shape-plus-outline: **Projection Type Conflict**: `More than one import Synchronisation Rule would project this object, into different Metaverse Object Types: ...`

**What it means.** Two or more enabled import Synchronisation Rules have this Connected System Object in scope, nothing matched it, and the rules would project it into different Metaverse Object Types. JIM will not choose between them, so it projected nothing and the object stays unjoined. The message names each rule and the type it projects into.

**How to fix.** Give the rules Scoping Criteria that never cover the same object, or have them project into one Metaverse Object Type; see [Several rules for the same objects](../configuration/scoping-criteria.md#several-rules-for-the-same-objects). Saving either rule while both are enabled warns you about the other.

**Check.** After the next synchronisation, the object's execution item records a projection.

## :material-shape-outline: **Metaverse Object Type Conflict**: `This object is joined to '...' (Metaverse Object Type ...), but is in scope of import Synchronisation Rules for another type: ...`

**What it means.** The object is joined to a Metaverse Object of one type, and an import Synchronisation Rule for another type has it in scope. A rule never writes to an object of another type, so JIM changed nothing: the Metaverse Object keeps its values and its accounts. An object that is not joined yet, but matches a Metaverse Object while a rule for another type also covers it, is stopped the same way (`This object matches '...'`). The message names each rule and its type. The object takes no updates until you resolve it.

**How to fix.** Give the rules Scoping Criteria that keep each to objects of its own type; see [Several rules for the same objects](../configuration/scoping-criteria.md#several-rules-for-the-same-objects). If the object should change type, a Metaverse Object cannot: release the object first, then let the rule for the new type project it, as [Move Service Accounts to Workloads](../configuration/moving-to-workloads.md) describes.

If you are upgrading from v1.1.1 or earlier, where such a rule did write, check the target's [Pending Exports](../configuration/connected-systems.md) before you export. The synchronisation withdraws a deletion or disable that the conflict caused.

**Check.** After the next synchronisation, the object has no Metaverse Object Type Conflict item.

## :material-swap-horizontal: **Synchronisation Failed**: `Synchronisation Rule '...' targets Connected System Object Type '...' in '...', but this Metaverse Object is already represented there by a '...' object.`

**What it means.** Two export Synchronisation Rules for the same Connected System, each for a different Object Type, both have this Metaverse Object in scope. A Metaverse Object has at most one Connected System Object per Connected System, and it already has one of the other Object Type there, so JIM staged nothing for the rule the message names. The existing object is left alone.

**How to fix.** Narrow the Scoping Criteria of one rule, so that no Metaverse Object is in scope of both. If the two Object Types genuinely belong to the same identities, give each its own Connected System over the same target. The object's **Connections** tab names the conflicting rule too (see [Metaverse Objects](../configuration/metaverse-objects.md#why-it-is-connected-and-why-it-is-not)). Saving either rule while both are enabled warns you about the other.

**Check.** After the next synchronisation, the object's execution item stages the export it expects, or records nothing for the rule it no longer matches.

## :material-call-split: **Export Rules Overlap**: `... export Synchronisation Rules that target '...' in '...' all write ...: ...`

**What it means.** Two or more enabled export Synchronisation Rules for the same Connected System and Object Type have this Metaverse Object in scope, and they write the same attribute. JIM cannot tell which value is right, so it exported neither rule's value for that attribute and corrected no drift on it; the Connected System keeps the value it holds. Their other attributes were exported. The message names the attributes and the rules; items from v1.0.0 or earlier read `This Metaverse Object is in scope of ...`.

**How to fix.** Have only one of the rules write the attribute, or give the rules Scoping Criteria that never overlap; see [Several rules for the same objects](../configuration/scoping-criteria.md#several-rules-for-the-same-objects). Saving either rule while both are enabled warns you about the shared attribute.

**Check.** After the next synchronisation, the object's execution item stages the attribute it expects and records no Export Rules Overlap item.

## :material-lifebuoy: Still stuck?

Collect these before asking for help:

- **The Activity's ID** and its status and message, from its page or `Get-JIMActivity -Id <id>`.
- **One failing execution item's error type and message,** with its stack trace if it has one: `Get-JIMActivityExecutionItem -Id <id>`.
- **The JIM version,** shown at the foot of every portal page and by `Connect-JIM`.
- **The services' logs from the time of the run:** **Logs** in the portal, or `docker logs jim.worker` and `docker logs jim.web` (`sudo podman logs jim-worker` on Podman).
