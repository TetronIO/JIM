---
title: Removing a Synchronisation Rule
description: "What deleting a Synchronisation Rule does to the values it contributed, and how to preview the impact first."
type: object
audience: administrator
---

# Removing a Synchronisation Rule

Deleting a rule removes all of its configuration: Attribute Flow mappings, scoping criteria and Object Matching Rules. The deletion lives on the rule's **Danger Zone** tab, and what the confirmation asks depends on whether the rule contributed Metaverse attribute values that are still in place.

A rule contributing nothing deletes immediately after a plain confirmation. A rule that did contribute values shows the impact first (how many values, across how many Metaverse Objects, per attribute) and asks what should happen to them:

- **Recall the attribute values** (the default): the rule is disabled immediately and the recall runs as a background operation. Where another Attribute Flow also contributes an attribute, its value takes over; where none does, the attribute is cleared, and resulting changes are staged as [Pending Exports](../concepts/synchronisation-pipeline.md) for mapped target systems. An object the recall takes out of an export rule's scope is handled as a synchronisation handles it: the rule's [Deprovisioning Action](deprovisioning.md) applies, or its Out-of-Scope Action where another rule keeps the Connected System Object. The confirmation links the rule's Delete Activity, attributed to whoever deleted the rule: it records the recall's items as the work happens, and deleting the rule is its final step.
- **Keep the attribute values**: the rule is deleted at once and the values remain in place. Each still records the Connected System it came from, and its change history still names the rule, but nothing can recall them any more; a new inbound Attribute Flow, or manual removal, is the only way to change them later. The choice is recorded on the deletion's Activity.

```jim-diagram
archetype: comparison
title: The two ways to delete a Synchronisation Rule
desc: "Recall the attribute values, the default, disables the rule at once and recalls its contributed values as a background operation: another contributor takes over or the attribute is cleared, resulting changes are staged for other Connected Systems, and the rule is deleted as the recall's final step. Keep the attribute values deletes the rule at once and leaves the values in place, still recording the Connected System they came from, but nothing can recall them any more. The deletion impact preview describes whichever choice you ask it about."
columns:
  - { label: Recall the attribute values, sub: the default }
  - { label: Keep the attribute values, sub: delete at once }
rows:
  - label: Contributed values
    cells:
      - { text: recalled, sub: "another contributor takes over, or the attribute is cleared" }
      - { text: stay in place, sub: never recalled }
  - label: Other systems
    cells:
      - { text: receive the resulting changes }
      - { text: not corrected }
  - label: The rule
    cells:
      - { text: disabled at once, sub: deleted as the recall's final step }
      - { text: deleted at once }
footer: "Preview impact, on the Danger Zone tab, previews either choice"
```

Deleting an export rule, or one of its Attribute Flows, offers the choice for what it wrote to the Connected System Objects it covers or manages, and says what becomes of the objects it manages (handed to another export rule, or left joined and unmanaged, never deprovisioned); an Attribute Flow's recall is listed in the Activity list under the rule's update that removed it: see [Deprovisioning](deprovisioning.md#deleting-an-export-rule-or-one-of-its-attribute-flows).

Removing a single import **Attribute Flow mapping** from the editor offers the same choice when the mapping contributed values, with one difference in timing: a recalled mapping's values are withdrawn at the contributing Connected System's next synchronisation, Delta included, rather than by a background operation (the rule survives, so the ordinary recall machinery covers it). The choice is made when you remove the mapping and takes effect when you save the rule.

The same options exist on the other surfaces: `Remove-JIMSyncRule` and `Remove-JIMSyncRuleMapping` take `-KeepContributedValues` and state the impact in their confirmations, and the REST delete endpoints take a `keepContributedValues` query parameter. For an export rule, the contributed-values summary also reports `managedObjects` (the Connected System Objects the rule manages) and `objectsToHandOver` (how many another export rule would take over). A deletion that completes straight away answers `200 OK` with what it affected; a rule deletion that queues a recall answers `202 Accepted` with the deletion's Activity id as `activityId` (`recallActivityId` carries the same value and is deprecated). Both name any [derived Attribute Flow](derived-attributes.md) the deletion leaves with a missing input, and carry a `warnings` list (empty when there is nothing to say). See the [PowerShell reference](../powershell/synchronisation-rules.md) and the [interactive API reference](../../api/reference/).

For the full recall semantics (re-election, Value cleared outcomes, and how disabling differs from deleting), see [Attribute Priority](../concepts/attribute-priority.md).

## :material-eye-outline: Previewing a deletion

The impact summary above counts values. A **deletion impact preview** goes further: it works out, against the objects as they stand and changing nothing, what the deletion would do to each Metaverse Object and Connected System Object, so you can read it before you commit. It runs in the background like any other [Configuration Change Preview](configuration-changes.md#previewing-a-change-before-you-make-it), and it previews the choice you will make: **Recall** (the default) or **Keep**, because the two do different things.

| Rule and choice | What the preview reports |
|---|---|
| Import rule, Recall | Each Metaverse attribute value that another contributor would take over (following [Attribute Priority](../concepts/attribute-priority.md)) or that would be cleared because nothing else contributes it; the updates, removals and disconnections that would be staged for other Connected Systems as a result; and the Metaverse Objects that would become eligible for deletion. An object the recall cannot safely decide is listed as one that would fail: the real deletion would then stop and leave the rule disabled. |
| Import rule, Keep | Each Metaverse Object whose contributed values would stay in place with no provenance (**Contributed values kept**). Nothing is re-elected or cleared. |
| Export rule, Recall | Each Connected System Object the rule covers, naming the attributes that would be cleared (**Values recalled**). A value another export rule still writes is not recalled. |
| Export rule, Keep | Only the withdrawn queued changes below. |

Every preview, whichever rule and choice, also lists the changes the rule has queued as [Pending Exports](../concepts/synchronisation-pipeline.md) that would be withdrawn, because the rule is disabled first and nothing then authorises them (**Pending Export changes withdrawn**). Deleting an export rule does not hand its Connected System Objects to another export rule; the preview says how many would be left managed by no export rule, and where a [derived Attribute Flow](derived-attributes.md) reads a value the deletion clears or changes, it carries a warning naming the flow.

In the portal, choose **Preview impact** in the rule's **Danger Zone**, or in the delete dialog. The dialog shows the latest preview beside the Recall and Keep choices, and the deletion cites it only when its choice matches the one previewed. As with a Connected System, a preview goes stale when a run or a configuration change overtakes it, and the deletion's [Activity](activities.md) records the preview that informed it, and whether it was out of date and what overtook it. A deletion with no usable preview is recorded as "Went ahead without a preview".

Automation gets the same evaluation: [`New-JIMConfigurationChangePreview -SyncRuleId <id> -Deletion`](../powershell/previews.md#new-jimconfigurationchangepreview) (add `-KeepContributedValues` to preview Keep), or `POST sync-rules/{syncRuleId}/deletion/preview` in the [REST API](../../api/reference/). Pass the preview's Activity id to [`Remove-JIMSyncRule -PreviewActivityId`](../powershell/synchronisation-rules.md#remove-jimsyncrule), or as `previewActivityId` on the REST deletion, to record it. JIM refuses a deletion (`400`, deleting nothing) that cites anything other than a deletion preview of that same rule made with the same `keepContributedValues` choice. A stale preview is accepted: the deletion goes ahead, records that the preview was out of date, and returns a warning saying what overtook it.
