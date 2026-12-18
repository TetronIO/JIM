# Entra ID Source of Authority: how the Connector reads it, and why tracking was retired

## Status: Retired (2026-12-15). Revisit only with new evidence.

The JIM Microsoft Entra ID Connector had a setting, **Track Source of Authority Changes**, that asked Microsoft Graph which synchronised objects had been switched to cloud management. It was built on an assumption that live testing against a hybrid tenant showed to be wrong, and it was removed before the Connector's first release ([#3029](https://github.com/TetronIO/JIM/issues/3029)). This note records what was built, what the tenant showed, and what to check first if JIM ever reads `onPremisesSyncBehavior` again or goes further and manages Source of Authority itself.

Nothing here is needed to use or maintain the Connector as it stands. It exists so the next person does not rebuild the same thing on the same assumption.

## Background

In a hybrid tenant, a user or group synchronised from Active Directory is managed there: Entra ID refuses most writes to it ("on-premises mastered"). Microsoft lets an administrator switch one object's **Source of Authority** to Entra ID, and back again, through one Graph property:

```
PATCH https://graph.microsoft.com/v1.0/users/{id}/onPremisesSyncBehavior     { "isCloudManaged": true }
PATCH https://graph.microsoft.com/v1.0/groups/{id}/onPremisesSyncBehavior    { "isCloudManaged": false }
```

JIM needs to know where each object is managed, because that decides whether a write through Graph will be accepted. The Connector derives an attribute for it, `sourceOfAuthority` (`cloud`, `onPremisesDirectory` or `externalEntraDirectory`), which an administrator flows into the Metaverse and scopes export Synchronisation Rules on. The derivation is `GraphSourceOfAuthority.Derive`.

## The states an object moves through

Two properties describe it. `onPremisesSyncEnabled` is on the object and comes back with an ordinary read. `isCloudManaged` sits on a separate resource, `onPremisesSyncBehavior`, and needs its own permission.

```mermaid
flowchart LR
    accTitle: The states an object moves through when its Source of Authority is switched
    accDescr: A synchronised object has isCloudManaged false and onPremisesSyncEnabled true, and JIM reads it as onPremisesDirectory. An administrator switching it to Entra ID makes it cloud-managed, with isCloudManaged true and onPremisesSyncEnabled null, and JIM reads cloud. Switching back leaves it awaiting takeover, with isCloudManaged false and onPremisesSyncEnabled still null, and JIM still reads cloud. When Cloud Sync takes the object over on a later cycle it is synchronised again.
    S["<b>Synchronised</b><br/>isCloudManaged: false<br/>onPremisesSyncEnabled: true<br/><br/>JIM reads: onPremisesDirectory<br/>Entra ID refuses writes"]
    C["<b>Cloud-managed</b><br/>isCloudManaged: true<br/>onPremisesSyncEnabled: null<br/><br/>JIM reads: cloud<br/>Entra ID accepts writes"]
    A["<b>Switched back,<br/>awaiting takeover</b><br/>isCloudManaged: false<br/>onPremisesSyncEnabled: null<br/><br/>JIM reads: cloud<br/>Entra ID still accepts writes"]

    S -->|"administrator switches<br/>to Entra ID"| C
    C -->|"administrator<br/>switches back"| A
    A -->|"Cloud Sync takes the object<br/>over on a later cycle"| S
```

The third state is the one that surprises. A switch back does not return the object to Active Directory there and then. Until the synchronisation client takes it over, Entra ID treats it exactly as a cloud object, so reading it as `cloud` is correct, and a write to it succeeds. Microsoft says the same: "The rollback of SOA is finished only after both the API call and the next scheduled or forced run of Connect Sync are complete."

The property values in the diagram are Microsoft's own table ([users](https://learn.microsoft.com/entra/identity/hybrid/how-to-user-source-of-authority-configure#status-of-attributes-after-you-transfer-soa), and the same table on the [groups page](https://learn.microsoft.com/entra/identity/hybrid/how-to-group-source-of-authority-configure)), and every one of them was observed in the lab's hybrid tenant.

## What was built

The design (decision 19 of [`MICROSOFT_GRAPH_CONNECTOR_DESIGN.md`](../plans/doing/MICROSOFT_GRAPH_CONNECTOR_DESIGN.md)) rested on one sentence from the design review of July 2026: a synchronised object whose Source of Authority is switched **still reads `onPremisesSyncEnabled` as true**, so Graph "does not show the switch on the object itself". If that were so, `onPremisesSyncEnabled` alone would read a switched object as `onPremisesDirectory`, and JIM would wrongly leave it out of the export rules for cloud objects. It was never checked against a tenant before the code was written, because no hybrid tenant existed to check it against.

So, with the setting on, every import did this:

```mermaid
sequenceDiagram
    accTitle: How an import worked with Track Source of Authority Changes turned on
    accDescr: The Connector first asked Microsoft Graph for the ids of every cloud-managed user and group, hashed them and compared the hash with the one kept from the last import. If the hash was unchanged it ran an ordinary delta round. If the hash had changed, or the setting had been turned on or off, it read every user and group and put a warning on the Activity. Any object whose id was in the set read as cloud.
    participant J as Connector (import)
    participant G as Microsoft Graph

    J->>G: List users whose isCloudManaged is true, ids only
    G-->>J: The ids of every cloud-managed user, in pages
    J->>G: The same for groups
    G-->>J: The ids of every cloud-managed group, in pages
    Note over J: Hash the ids. Compare with the hash<br/>kept from the last import.

    alt Hash unchanged
        J->>G: Delta round from the kept delta link
        G-->>J: Changed objects only
    else Hash changed, or the setting was turned on or off
        J->>G: List every user and every group
        G-->>J: Every object
        Note over J: Warning on the Activity:<br/>"Source of Authority ... has been switched"
    end

    Note over J: An object whose id is in the set reads as cloud,<br/>whatever its onPremisesSyncEnabled says.
```

The query, one per Object Type, sent with the header `ConsistencyLevel: eventual`:

```
GET /users?$filter=onPremisesSyncBehavior/isCloudManaged eq true&$count=true&$select=id
```

The parts, all removed:

| Part | Where it was |
|---|---|
| The **Track Source of Authority Changes** setting (Import, default off) | `GraphConnector.GetSettings`, `GraphConnectorConstants.SettingTrackSourceOfAuthority` |
| The cloud-managed query and its hash | `GraphConnectorImport.LoadCloudManagedAsync`, `GraphImportState.CloudManagedHashes` |
| The Delta Import's fall back to a full read | `GraphConnectorImport.ReadAllChangesAsync`, message `Import_SourceOfAuthoritySwitched` |
| The warning when Graph refused the query | message `Import_SourceOfAuthorityUnreadable` |
| The third argument of the derivation | `GraphSourceOfAuthority.Derive(graphObject, isUser, isCloudManaged)` |
| The permissions and the check for them | `GraphPermissions.UserSourceOfAuthority`, `GroupSourceOfAuthority` |
| The setup command's switch | `Register-JIMEntraIdConnector -TrackSourceOfAuthority` |

The last commit on `main` that holds all of it is `a14341519`. It arrived in `91ae88506` (#3024) and `c587748cd` (#3026). To read it as it was: `git show a14341519:src/JIM.Connectors/Graph/GraphConnectorImport.cs`.

## What the hybrid tenant showed

Scenario 038 runs against a dedicated tenant that Entra Cloud Sync synchronises from the lab forest `MERIDIAN.LOCAL` (`test/integration/ad-lab/README.md`, The hybrid forest). The tenant is new and at its defaults. From the runs of 2026-12-13 to 2026-12-15:

| Stage | `onPremisesSyncEnabled` read directly | JIM, with the setting **off** |
|---|---|---|
| Synchronised | `true`, user and group | `onPremisesDirectory` |
| Switched to Entra ID | `null`, user and group. In one run the user still read `true` straight after the switch, and `null` soon after | `cloud` after one Delta Import, from Graph's changes alone |
| Switched back, not yet taken over | `null`, user and group | `cloud` |
| Taken over by Cloud Sync again | `true`, user and group | `onPremisesDirectory` (see Open items for how soon) |

Three findings follow.

**1. The assumption was false.** Entra ID clears `onPremisesSyncEnabled` when an object is switched, and Graph's delta reports the object as changed. The Connector, with the setting off and so using neither permission, read a switched user (run 49502102151) and a switched user and group (run 49530099216) as `cloud` on the next Delta Import. The setting added nothing in this direction.

**2. The setting could not see a switch back complete.** Its signal was the set of cloud-managed objects. That set changes when the administrator switches back, which is the moment nothing changes for JIM: the object is still a cloud object. The moment that matters is the takeover, when `onPremisesSyncEnabled` becomes `true` again, and the set does not change then.

```mermaid
sequenceDiagram
    accTitle: What the retired tracking saw, and what JIM reads today, through a switch and back
    accDescr: When an administrator switches an object to Entra ID, the set of cloud-managed objects changes, so tracking read every object, while Graph's delta reports the object and JIM reads it as cloud. When the administrator switches back, the set changes again and tracking read every object again, but nothing has changed for JIM, since the object is still a cloud object. When Cloud Sync later takes the object over, onPremisesSyncEnabled becomes true, which JIM must read as onPremisesDirectory, and tracking had no signal because the set did not change.
    autonumber
    actor Ad as Administrator
    participant E as Entra ID
    participant CS as Cloud Sync
    participant T as Retired tracking<br/>(watched isCloudManaged)
    participant J as JIM today<br/>(reads onPremisesSyncEnabled)

    Note over E: isCloudManaged false · onPremisesSyncEnabled true
    Ad->>E: Switch to Entra ID
    Note over E: isCloudManaged true · onPremisesSyncEnabled null
    E-->>T: Set changed: read every object
    E-->>J: Delta reports the object: reads cloud

    Ad->>E: Switch back
    Note over E: isCloudManaged false · onPremisesSyncEnabled null
    E-->>T: Set changed: read every object (nothing to find)
    Note over J: Nothing changed for JIM: still cloud, and rightly

    CS->>E: Takes the object over, on a later cycle
    Note over E: isCloudManaged false · onPremisesSyncEnabled true
    Note over T: No signal: the set did not change
    E-->>J: Object changed: must read onPremisesDirectory
```

In the scenario, "tracking on again" appeared to fix the reading after a takeover. It did not: turning the setting on or off forced a full read, and the full read picked up `onPremisesSyncEnabled`.

**3. A takeover does not happen by itself in minutes.** In each run that recorded it, Cloud Sync had not taken a switched-back user and group over six minutes after the switch back, and did so only after the scenario then changed both in Active Directory: about a minute after the change in run 49530099216 (428 seconds after the switch back), and about twelve minutes after it in run 49548587136 (1,069 seconds). Cloud Sync reads changes, and a switch back changes nothing in Active Directory. Whether it would have come unprompted on a longer wait is not known. After the takeover, Active Directory's value won wherever it held one: the group's description, which the scenario had changed in Active Directory, replaced the one JIM wrote while Entra ID managed the group. The user's department, which Active Directory did not hold, was still as JIM wrote it. [Microsoft documents](https://learn.microsoft.com/entra/identity/hybrid/concept-group-source-of-authority-how-it-works) that changes made in the cloud are overridden once the object is taken over.

## Why it was retired

| Keeping it cost | Detail |
|---|---|
| Two write-capable permissions | Microsoft offers no read-only form. `User-OnPremisesSyncBehavior.ReadWrite.All` and `Group-OnPremisesSyncBehavior.ReadWrite.All` also let the holder switch any object's Source of Authority, which JIM never does. The first real-tenant setup proved it: Graph refused the `.Read.All` names the plan first assumed. |
| A full read of the tenant after every switch | In either direction, and again whenever the setting was toggled. On a large tenant that is the difference between seconds and a long import. |
| A setting to understand | With documentation that told administrators a switched object reads wrongly without it, which was untrue. |

It bought nothing the tenant could show. The Connector was unreleased (the JIM Microsoft Entra ID Connector is first listed under `[Unreleased]` in the changelog), so removing it broke no customer, and its two message keys were withdrawn from `PublishedMessageKeys.txt` before any release published them.

## What the Connector does now

`sourceOfAuthority` comes from the object alone, in this order:

1. A guest, or an account invited from another organisation (`userType`, `creationType`, `externalUserState`): `externalEntraDirectory`.
2. `onPremisesSyncEnabled` is `true`: `onPremisesDirectory`.
3. Anything else: `cloud`.

No query beyond the import's own reads, no setting, no extra permission. Two unit tests hold the line: `FullImport_SourceOfAuthority_NeverReadsOnPremisesSyncBehaviourAsync` fails if the Connector asks Graph for `onPremisesSyncBehavior`, and the permission tests fail if it asks for either permission.

Scenario 038 proves it live on every nightly. From this change on, the Connector's app registration in the hybrid tenant holds only the three default permissions, and the harness switches Source of Authority as a different application.

## Open items at the time of writing

- **How soon a Delta Import reads a takeover.** It is not dependable yet. In run 49530099216, where the import ran about a minute after the objects were changed in Active Directory, three Delta Imports after the takeover still read the user and the group as `cloud`, and a Full Import then read both correctly. In run 49548587136, where Cloud Sync took some twelve minutes to take them over, the first Delta Import read both correctly. The derivation is not at fault. A Delta Import reads again, by id, each object Graph's delta reports, and either that read returned the object as it was before the takeover or Graph's delta had not reported it yet. It applies to any attribute changed in Entra ID, and tracking would not have helped.

  *Settled later the same day.* It was the read. Run 49530099216's worker log shows the first Delta Import after the takeover being told of one changed user and one changed group and staging both as they were before it, and the two that followed being told of nothing. Run 49618019311 recorded what Graph's delta says of a taken-over object: its selected properties as they stand after the change (`onPremisesSyncEnabled: true`), not only its id. The Connector now compares each read with the change Graph reported and reads again where they differ (`GraphReportedChange`, and decision 22 in the Connector's design), and Scenario 038 fails if a switch or a takeover is not read by Delta Imports alone.
- **Entra Connect Sync.** The lab uses Cloud Sync. Microsoft's documentation describes the same properties for Connect Sync, and nothing suggests a difference, but it has not been run.
- **The takeover block.** Microsoft's procedure for switching a user back first turns the tenant's `blockCloudObjectTakeoverThroughHardMatchEnabled` off, saying it blocks a switch back by default. The lab's tenant was found with it off, though nobody changed it. Turned on by hand on 2026-12-18, it was proven: the CI app may turn it off for a switch back and on again (run 50350936926), though Microsoft's page for the call says only a Global Administrator may. Nothing in JIM depends on it.

## If Source of Authority is explored again

There are three different things someone might ask for. They have different answers.

```mermaid
flowchart TD
    accTitle: Three things a future request about Source of Authority might mean
    accDescr: If JIM is asked to tell an object awaiting takeover apart from an ordinary cloud object, first ask whether anything JIM does differs between the two. If not, do not build it, since that is what tracking was. If so, isCloudManaged is false in both states and cannot tell them apart, so another signal is needed. If JIM is asked to switch objects itself, that is a new feature needing a PRD and the checklist below. If JIM is asked to write cloud-only attributes of an object Active Directory owns, that is attribute-level authority, out of scope for v1 and needing its own design.
    Q{"What is being asked for?"}

    Q -->|"JIM should tell 'switched back, awaiting takeover'<br/>apart from an ordinary cloud object"| R["<b>Read isCloudManaged</b>"]
    Q -->|"JIM should switch objects itself,<br/>as part of moving them to the cloud"| M["<b>Manage Source of Authority</b>"]
    Q -->|"JIM should write cloud-only attributes<br/>of an object Active Directory owns"| X["<b>Attribute-level authority</b>"]

    R --> R1{"Does anything JIM does<br/>differ between the two?"}
    R1 -->|"No: Entra ID treats both<br/>as cloud objects"| R2["Do not build it.<br/>This is what tracking was."]
    R1 -->|"Yes: name the behaviour first"| R3["Then: isCloudManaged is false in both states,<br/>so it cannot tell them apart either.<br/>Look for another signal."]

    M --> M1["New feature, new PRD.<br/>See the checklist below."]
    X --> X1["Out of scope for v1 by design.<br/>Needs its own design: Entra ID decides<br/>per attribute, and says so only on refusal."]
```

**Reading `isCloudManaged`.** The retired design is the reference, and its mechanics worked: the filtered query answers in one paged request per Object Type with `ConsistencyLevel: eventual`, and a hash of the ids keeps the persisted state small. What it lacked was a reason. Note the trap in the middle branch above: an object awaiting takeover and a cloud object that was never synchronised both read `isCloudManaged` false and `onPremisesSyncEnabled` null, so `isCloudManaged` does not distinguish them. The only thing it adds to `onPremisesSyncEnabled` is nothing, in a tenant that behaves as Microsoft's table says.

**Managing Source of Authority from JIM.** This would be a real capability: an organisation moving groups or users to cloud management in phases could have JIM make the switch when a rule says so, then take over writing the object. Before designing it, settle these:

1. **Permissions.** The same two `ReadWrite.All` permissions, now for their intended purpose. They are tenant-wide: there is no scoping to an Administrative Unit or a set of objects.
2. **The model.** A switch is a write to a sub-resource, not an attribute of the object. It would need to be exposed as something a Synchronisation Rule can drive (a writable `sourceOfAuthority`, or an action), and ordered before the attribute writes it enables, since those are refused until the switch has taken effect.
3. **Timing.** A switch to Entra ID was readable at once on a group and after a short delay on a user. The export that follows a switch must tolerate the old state for a while.
4. **Switching back.** It is finished only at the takeover, which the lab never saw happen unprompted within six minutes, and what JIM wrote in between is overwritten from Active Directory. Microsoft also requires that an object being switched back has no cloud references (cloud users as members of a group, access packages), and that the takeover block is off for users.
5. **The other end.** After a switch to Entra ID the synchronisation client stops writing the object, but the Active Directory object remains. Whether JIM should then stop writing it through the LDAP Connector, delete it, or provision the cloud object back to Active Directory is a design decision of its own. Microsoft's [guidance for groups](https://learn.microsoft.com/entra/identity/hybrid/concept-group-source-of-authority-guidance) covers what its own tooling does.
6. **Client versions.** The switch is honoured only by recent clients: the lab's setup asks for Cloud Sync's provisioning agent 1.1.1370.0 or later. A customer on an older client would have the switch undone.
7. **Proof.** Scenario 038 already has a hybrid tenant, a harness that switches objects in both directions, and records of what Graph reports at each stage. Extend it; do not reason from documentation alone. That is the lesson of this note.

## References

- [Embrace cloud-first posture: convert Group Source of Authority to the cloud](https://learn.microsoft.com/entra/identity/hybrid/concept-source-of-authority-overview) (overview)
- [Configure user Source of Authority](https://learn.microsoft.com/entra/identity/hybrid/how-to-user-source-of-authority-configure) and [Configure Group Source of Authority](https://learn.microsoft.com/entra/identity/hybrid/how-to-group-source-of-authority-configure): the procedures, the roll back, and the table of the two properties
- [How to audit and monitor Group Source of Authority](https://learn.microsoft.com/entra/identity/hybrid/how-to-source-of-authority-auditing-monitoring): the filtered query the retired design used
- [onPremisesSyncBehavior resource type](https://learn.microsoft.com/graph/api/resources/onpremisessyncbehavior)
- Issue [#3029](https://github.com/TetronIO/JIM/issues/3029); Scenario 038 in [`INTEGRATION_TESTING.md`](../INTEGRATION_TESTING.md); decisions 19 and 21 in [`MICROSOFT_GRAPH_CONNECTOR_DESIGN.md`](../plans/doing/MICROSOFT_GRAPH_CONNECTOR_DESIGN.md)
