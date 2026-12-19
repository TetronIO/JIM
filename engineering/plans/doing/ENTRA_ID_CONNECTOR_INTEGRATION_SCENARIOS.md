# Microsoft Entra ID Connector Integration Scenarios

- **Status:** Doing (Phases 1 to 3 complete; Scenario 038, hybrid, passes live under #3029 in the configuration customers run; #3029 stays open until it has passed several nights running)
- **Issue:** [#361](https://github.com/TetronIO/JIM/issues/361) (Phase 9 of the Connector's design plan)
- **Related Issues:** [#3028](https://github.com/TetronIO/JIM/issues/3028) (import limited to Administrative Units, a possible later add-on), [#3029](https://github.com/TetronIO/JIM/issues/3029) (Scenario 038)
- **Related Plans:** [`MICROSOFT_GRAPH_CONNECTOR_DESIGN.md`](MICROSOFT_GRAPH_CONNECTOR_DESIGN.md), whose Testing Strategy this replaces in detail
- **Created:** 2026-11-22

## Overview

Integration scenarios that run the JIM Microsoft Entra ID Connector against a real tenant, in both directions:

1. **Entra ID as a target** (Scenario 036): JIM provisions, updates, disables and deletes users and groups in Entra ID.
2. **Entra ID as a source** (Scenario 037): JIM imports users and groups from Entra ID and projects them into the Metaverse.
3. **Hybrid and Source of Authority** (Scenario 038, later): objects synchronised from Active Directory by Entra Cloud Sync, whose Source of Authority is switched both ways.

Each scenario then adds the cases that break naive synchronisation: accounts that must never be touched (the tenant's administrators), guests, nested and hidden-membership groups, members outside scope, deletions, and Graph's eventual consistency.

## Business Value

Unit tests run every Graph call against a stateful fake tenant, which proves JIM's logic against what we believe Graph does. The first run against the real tenant (2026-11-22) found two bugs the fake could not: Graph refusing a certificate end date with fractional seconds, and a `-WhatIf` preview reading nothing back. Graph's real behaviour (validation, eventual consistency, sensitive-action rules on privileged accounts, delta semantics) is only observable live, and customers will run this Connector against production tenants.

## Decisions (agreed 2026-11-22)

1. **CI never grants permissions.** The scenarios use a permanent, pre-made app registration for the Connector, created once by an administrator with `Register-JIMEntraIdConnector`. No CI credential holds `AppRoleAssignment.ReadWrite.All`. The setup command stays covered by Pester and a manual run at release.
2. **Hybrid goes in a second, dedicated tenant**, after Scenarios 036 and 037. Turning on directory synchronisation is hard to reverse (switching it off takes up to 72 hours and leaves objects behind), and `tetronjim` also serves the Entra ID sign-in checks (Scenario 035).
3. **Administrators are excluded by Synchronisation Rule scoping for now.** The Connector has no import filter: it reads every user in the tenant. Limiting import to Administrative Units is a possible later add-on, [#3028](https://github.com/TetronIO/JIM/issues/3028).

4. **No stored credential for the Connector app.** Scenario 035 shows the way, already working in this tenant: its CI app signs in with GitHub's OIDC token through a federated credential, holds only `Application.ReadWrite.OwnedBy`, and owns the registration it manages, replacing that registration's credential on every run. The same here:
   - The CI app is made an owner of the Connector's app registration and its service principal, once, by an administrator.
   - Each run, the CI app gives the Connector app a fresh certificate, hands it to JIM, and removes the previous one. Nothing long-lived exists to leak, and nothing needs renewing by hand.
   - `Application.ReadWrite.OwnedBy` manages credentials of owned applications but cannot grant Microsoft Graph permissions, so decision 1 still holds.
   - Where its read paths work under that permission, the rotation is `Register-JIMEntraIdConnector -AccessToken <CI token> -ResetCertificate`, which also exercises the setup command's repair path in CI. If the tenant has drifted so that a permission needs granting, the run fails, which is the right signal.
5. **No Administrative Units** (design plan decision 20). Password management assigns User Administrator across the tenant, so the scenarios need no Administrative Unit, and the users JIM creates are covered by the role like any other.

## Technical Architecture

### Identities

| Identity | Signs in with | Holds | Used for |
|---|---|---|---|
| CI app (existing) | GitHub OIDC, federated credential | `Application.ReadWrite.OwnedBy` | Rotating the Connector app's certificate each run |
| Connector app "JIM Entra ID Connector (CI)" (new, permanent) | The certificate minted for this run | `User.ReadWrite.All`, `Group.ReadWrite.All`, `Member.Read.Hidden`, `User-PasswordProfile.ReadWrite.All`; User Administrator across the tenant | JIM's Connected System, and the harness's own Graph reads and writes |
| Administrator | Interactive, once | Global Administrator | Creating the Connector app and its role, and making the CI app an owner |

The harness seeds and checks data as the Connector app, but through its own Graph requests written in PowerShell, not through JIM. A mistake mirrored in JIM's import and export (an attribute mapped wrongly both ways) would cancel out if JIM created the data it then read. Writing it independently catches that.

### Harness

A new `test/integration/utils/EntraIdConnectorLab-Helpers.ps1`, with Pester tests beside it like `EntraIdLab-Helpers.Tests.ps1`:

- **Token:** a certificate client assertion built with the .NET base class library (no Graph SDK or MSAL). `Register-JIMEntraIdConnector` hands its certificate's private key only to JIM, so the harness adds a short-lived certificate of its own to the Connector app (named "JIM integration harness", valid two days), signs in with it, and removes it at the end; the next run removes one a failed run stranded. The setup command manages only certificates named after the app, so neither touches the other's.
- **Run prefix:** every object the run creates is named `jimit-<run id>-<name>` (UPN, `mailNickname`, display name), so runs never collide and cleanup never reaches anything else.
- **Waiting:** Graph is eventually consistent. A read straight after a write can miss it, and a delta query can lag. Every wait polls Graph until the expected state is visible or a timeout expires, never a fixed sleep. Before a Delta Import, the harness waits until a direct read shows the change; if the Delta Import still misses it, one bounded retry follows, and the lag is logged.
- **Snapshot of untouchable accounts:** before the run, the harness records every property of each account it did not create (the tenant's administrators and Scenario 035's test people). After the run it compares them, and any difference fails the run.
- **Cleanup:** delete everything carrying the run's prefix at the end, and at the start sweep anything with the scenario prefix older than 24 hours, left by a failed run.

### Deleted objects

Entra ID keeps a deleted user or group for 30 days, holding its UPN and counting in full towards the tenant's object quota while it can be restored (Microsoft's service limits page; 50,000 for a tenant with no verified domain, as `tetronjim` is). At about 40 objects a nightly run, deleted objects peak at about 1,200, well within it. Unique per-run names mean a soft-deleted object never blocks a later run. Permanent deletion needs a further permission and is deferred to the scale test, which would otherwise fill the quota.

### Where it runs

In the AD lab (`ad-lab.yml`, the `jim-ad-lab` environment), as its own harness step after the suite like Scenario 035, posting a commit status of its own, `jim-entra-connector`. An Entra ID outage then never colours the rest of the lab. It becomes a release gate (`JIM_ENTRA_CONNECTOR_GATE_ENFORCED`) only after a run of green nights, like the other gates. It also runs from the devcontainer, given a Graph token for the CI app in an environment variable, as Scenario 035 does.

## Scenarios

### Scenario 036: Entra ID as a target

Source: a CSV HR source projecting people and their departments, as Scenario 001 does; a group per department, with one nested group.

1. **Provision:** a Full Synchronisation and an Export create the users and groups. A confirming import, then the harness's own Graph reads, check every exported attribute and membership. One Export sends all of it, the nested group's member groups included: a Pending Export still unsent after the first round fails the step, unless it is the enable an Initial Password's delivery released (#3221).
2. **Initial Password:** each new user's Initial Password is set through the password channel after the create, and the harness signs nobody in (the tenant's sign-in policy is Scenario 035's concern); it checks `passwordProfile` was accepted and the Pending Export completed.
3. **Update:** an attribute change, a UPN change, and a manager reference.
4. **Membership:** add and remove members; add a member beyond the 20 Graph takes on a create.
5. **Leaver:** with the rule's Deprovisioning Action Disable, a leaver is disabled and disconnected (#2085); with Delete, deleted, and the harness finds it in deleted items.
6. **Idempotence:** a second synchronisation and export with nothing changed produce no Pending Exports.
7. **Back to back:** an attribute and a membership change are exported and confirmed by a Delta Import straight after, with no wait for Graph to show the export, as a Schedule runs an Export, a Delta Import and a Delta Synchronisation. Every other step waits and confirms with a Full Import. JIM must settle within a few such rounds with no warning in any of them: the Connector declares a settling window of ten minutes, so a change a Delta Import does not show that soon after its export is held, not reported as not confirmed and not sent again, and the object's execution item states it (`ExportAwaitingConfirmation`, #3210). The step records how many rounds it took and how many execution items carried that statement. The steps that confirm with a Full Import hold to the same rule: no round's import may complete with a warning, because a change the import does not show, or an object JIM created that it does not list, is held inside the window in the same way, and each step records how many execution items said so. A held export must also stay held through the round's synchronisation and not be sent again by the next round's export: each step records the Pending Exports each round left, fails if one the import left Exported is queued again by the synchronisation, and, where only Exported ones are left, fails if the next export writes to anything.
8. **Restored outside JIM:** a department heads account is deleted in Entra ID by the harness and restored from deleted items, as the CI app, before JIMs next run. Entra ID gives the user back under the same id with their memberships, so JIM takes the account back as the one it manages: no Create, which would collide with the restored accounts user principal name, and it puts back whatever the restore did not bring back of the reports manager and the groups. Whether the restore gave the reports their manager back is recorded. The order between this step and the next, an account restored after JIM has staged creating it again, cannot be timed on a live tenant; `EntraIdRestoredAccountWorkflowTests` runs it against the simulated tenant: with a matching rule the import join consults (simple mode, as Scenario 037 sets up, or an import rule in advanced mode), Graph refuses the Create once, and the next Delta Import and Delta Synchronisation join the restored account in place of the object awaiting its Create, which is removed with the Create (#3318). With the rule on an export rule only, nothing joins the account and every export is refused. `EntraIdMatchingGuidanceWorkflowTests` proves the Object Matching Rules the Connector's matching page recommends for each way a tenant is used, including an account restored under a new user principal name, which only the `id` rule takes back.
9. **Deleted outside JIM:** the other department heads account is deleted in Entra ID by the harness. The person is still in scope, so the import obsoletes the Connected System Object, the synchronisation stages one Create, and the export creates the account again, with a new id and an Initial Password. JIMs Connector Space held the old account on both groups members and on every reports manager; each must point at the new account (#3220, the kept identifier #3205 found with Entra ID as a source).
10. **Untouchable accounts:** the tenant's own accounts are imported, out of every rule's scope, and the snapshot comparison shows them unchanged.

Not tested live: a deliberate write to an administrator. Graph refuses sensitive actions (disabling, renaming, password, deletion) on privileged accounts even with `User.ReadWrite.All`, but a property that is not sensitive (a job title) would be written, and the tenant's administrators are shared with Scenario 035. That refusal stays covered by the Connector's unit tests of error classification.

### Scenario 037: Entra ID as a source

The harness seeds, through Graph: member users, a guest, security groups (one nested), a Microsoft 365 group with hidden membership, and a group with a member outside scope (one of the tenant's own accounts).

1. **Full Import and projection:** a Full Import, then synchronisation projects the run's objects into the Metaverse. The check covers attributes, `sourceOfAuthority` (`cloud`, and `externalEntraDirectory` for the guest), memberships, the nested group, and the hidden-membership group's members read through `Member.Read.Hidden`.
2. **Scoping:** projection is scoped to the run's prefix, and the tenant's own accounts never project.
3. **Delta Import:** the harness changes an attribute, adds and removes a member, and deletes a user and a group. A Delta Import picks each up, and the Metaverse follows its deletion rules. The deleted user is a member of a group nothing else changes, which must no longer list them: Graph's changes do not name a member removed by being deleted, so the group loses the member through the user's own deletion. The harness then reads Graph's own changes for the group, which must name the member added and the member removed (`members@delta`), since a Delta Import compares the members it reads with them.
4. **Restore:** the harness restores the deleted user from Entra ID's deleted items, as the CI app, which gives the user back their membership of the group. A Delta Import and Delta Synchronisation project the user again and give the group its member back: the group kept the member's id without an object to name, and the import links it to the restored object and marks the group (#3205). What Graph's changes say of the group is recorded.
5. **Surviving member:** with a grace period on the User types Deletion Rule, the harness deletes a user who is a member of several groups. A Delta Import and Delta Synchronisation keep the Metaverse Object, pending deletion, and take the member out of every group, since Graphs changes do not name the groups (#3205, as where another system still holds the person). Restored, the user joins the same Metaverse Object through the matching rule, no longer pending deletion, and is back in every group; the grace period is then taken off.
6. **Delta integrity:** a Delta Import with nothing changed reads nothing, with the delta link reused (`readEveryObjectInScope=False`).

A true invited guest (`creationType` `Invitation`) needs `User.Invite.All`, which the Connector app does not hold, so the guest case uses a user created with `userType` `Guest`; the Connector reads either as `externalEntraDirectory`.

### Scenario 038: hybrid and Source of Authority

In a second tenant, with the Entra Cloud Sync agent on the AD lab's Windows domain controller (outbound connections only):

1. Objects created in the lab's Active Directory arrive in Entra ID with `onPremisesSyncEnabled` true and read as `onPremisesDirectory`.
2. Export to such an object is refused under the Connector's protection, and reported as an error.
3. A user and a group switched to cloud management (`isCloudManaged` true) read as `cloud`; switched back, and taken over by Cloud Sync again, they read as `onPremisesDirectory` again. This answers the open question of what `onPremisesSyncEnabled` reads after a switch back.

Tracked by [#3029](https://github.com/TetronIO/JIM/issues/3029), since it needs new infrastructure.

## Implementation Phases

### Phase 1: Tenant, identities and harness ✅

- ✅ The Connector app "JIM Entra ID Connector (CI)" was created on 2026-11-22 with `Register-JIMEntraIdConnector -PasswordManagement`: four Microsoft Graph permissions and User Administrator across the tenant. The CI app owns the app and its service principal, and a `-WhatIf` re-run found nothing to change. The run found two bugs in the setup command, both fixed: a new service principal Graph did not yet know (`Authorization_IdentityNotFound`) was not waited out, and existing certificates were sent back without `customKeyIdentifier` (`KeyNotUpdatable`).
- ✅ `Application.ReadWrite.OwnedBy` covers the rotation, by Microsoft's permissions reference: it lists every application and service principal, reads an owned service principal's app role assignments, and changes an owned app's credentials. Without `-PasswordManagement` the setup command reads no role assignments, so the CI run needs nothing more. The first AD lab run confirms it.
- ✅ Deleted objects count towards the quota (see Deleted objects).
- ✅ The harness helpers, `test/integration/utils/EntraIdConnectorLab-Helpers.ps1`, with Pester tests beside them.
- The scenarios registered with the runner, and the `ad-lab.yml` step and its `jim-entra-connector` status, arrive with Scenario 036, the first thing they run.

### Phase 2: Scenario 036 ✅

The scenario, its registration with the runner, and the `ad-lab.yml` step and status. It passed end to end in the AD lab on 2026-11-23, after fixes the live runs found: a retried Create no longer duplicates an object, a refused certificate is asked about again while Entra ID applies it, a Disable resolves the references other exports still owe its account, and removing a member deleted from the tenant counts as done. `entra-connector.yml` runs both scenarios from any branch on a GitHub-hosted runner, in the approval-gated `jim-entra-tenant` environment, so a Connector change can be run live before it merges.

### Phase 3: Scenario 037 ✅

The scenario, its registration with the runner, and the `ad-lab.yml` step, which runs Scenarios 036 and 037 one after the other (each replaces the certificate JIM holds) and reports both as `jim-entra-connector`. A tenant that refuses the Microsoft 365 group with hidden membership skips that check and says so. It passed in the AD lab on its first run, on 2026-11-23, the hidden-membership group included.

### Phase 4: Scenario 038 ([#3029](https://github.com/TetronIO/JIM/issues/3029))

Passed end to end in the AD lab on 2026-12-14, on its third live run. The first found that an export rule scoped to one person disconnected the other people the import rule projects ([#3170](https://github.com/TetronIO/JIM/issues/3170)); that is fixed, the scenario's rule is scoped to one person again, and a live run on 2026-12-15 showed the people outside it left joined with nothing staged. The second found the scenario reading a switch back too early. The plan's open question is answered: `onPremisesSyncEnabled` reads `null` after a switch to Entra ID and stays `null` after a switch back until Cloud Sync takes the object over again, and until then Entra ID treats the object as a cloud object and JIM reads it as `cloud`; the scenario waits for the takeover, changing the objects in Active Directory if Cloud Sync has not come within six minutes, as it had not on either run of 2026-12-15.

Extended on 2026-12-15, since the first pass stopped short of what a customer's tenant needs:

- **The documented configuration.** The setup now makes what the Connector's documentation recommends: `sourceOfAuthority` flowed into a Metaverse Attribute, and outbound rules for users and groups scoped to it equalling `cloud`. Live, JIM wrote to a switched user and group, Entra ID accepted it, and once they were switched back they left the rules' scope and stayed joined with nothing staged and nothing refused (`ExportJoinKept`).
- **Without Track Source of Authority Changes.** The Connector's code, tests and documentation say a switched object still reads as `onPremisesDirectory` unless the setting is on, because Graph does not show a switch on the object. Live, with the setting off, a switched user read as `cloud` after one Delta Import, from Graph's changes alone: Graph clears `onPremisesSyncEnabled` on a switch, as Microsoft's table of the two properties says, and reports that as a change. The same was then recorded for a group. Settled the same day: the setting, its switch on the setup command and the two permissions were retired, the Connector being unreleased, and the documentation, comments, tests and fake tenant corrected. The evidence is in [`engineering/notes/ENTRA_ID_SOURCE_OF_AUTHORITY_TRACKING.md`](../../notes/ENTRA_ID_SOURCE_OF_AUTHORITY_TRACKING.md). The harness now switches Source of Authority as the CI app, so the Connector's app holds only what a customer's does.
- **The takeover block.** Microsoft's procedure for a switch back turns the tenant's `blockCloudObjectTakeoverThroughHardMatchEnabled` off first. The lab's tenant was found with it off and switched back without it being touched. Turned on by hand on 2026-12-18, the scenario's path for turning it off, and on again in its cleanup, was proven (run 50350936926, after #3307 made each change wait for Graph to show it). Nothing in JIM depends on it: the Connector never switches an object.

- **A Delta Import answered from before the change.** One run of four on 2026-12-15 passed only because the scenario then ran a Full Import: Graph reported the takeover of a user and a group to a Delta Import once, the Connector's read of each by its id was answered as it was before the takeover, JIM staged them still as `cloud`, and no later Delta Import was told of them again. A customer running Delta Imports would have kept the wrong Source of Authority until the next Full Import. Fixed the same day ([#3198](https://github.com/TetronIO/JIM/pull/3198), [#3200](https://github.com/TetronIO/JIM/pull/3200); decision 22 of the Connector's design): a Delta Import compares what it reads of each changed object, its members, owners and manager included, with the change Graph reported, reads again those that disagree, and carries to the next Delta Import any that never agree. The scenario now fails if the switch or the takeover is read by anything but Delta Imports from Graph's changes alone. Live on the fix, Scenario 038 read both after one Delta Import and Scenario 037 a member added and one removed, with no read disagreeing: Graph's changes and its reads write every selected property alike, so the comparison costs a run nothing when Graph does not lag. Graph did not lag on those runs, so the reading again is proven by the unit suite, whose fake tenant answers a read from before a change, and not yet live.

- **A new group whose members cannot be read yet.** The nightly of 2026-12-16 failed Scenario 038 while it waited for Cloud Sync: Graph listed a group Cloud Sync had just made, then answered 404 when the scenario asked for its members. The scenario now waits, as Scenario 036 already did. The Connector asks Graph the same question of every group it imports, and reported such a group's members as unreadable with nothing to bring them in before the next Full Import; it now asks again and, failing that, has the next Delta Import read the group again (decision 22).

**Not tested.** Microsoft Entra Connect Sync (the lab runs Cloud Sync; what the Connector reads of an object is the same Graph properties either way), and a tenant whose takeover block is on (above).

Checked against Microsoft's documentation (2026-11-24): Cloud Sync from Active Directory and the Source of Authority switch both need only Entra ID Free, and no custom domain is needed (an unverified UPN suffix becomes the tenant's `onmicrosoft.com`). The agent runs on a domain-joined Windows Server with Desktop Experience, a domain controller included, and needs outbound HTTPS to Microsoft, which the lab's `Lab` switch does not give. The forest, `dc-hybrid`, is never reverted, since a revert would undo what Cloud Sync has copied and the agent's credentials. The setup is in `test/integration/ad-lab/README.md`, The hybrid forest; the scenario reports as `jim-entra-hybrid`.

### Phase 5: scale ([#3053](https://github.com/TetronIO/JIM/issues/3053))

Decided 2026-11-23: test up to the tenant's limit, in two parts.

**Part 1: Scenario 039, against the test tenant.** Implemented.
- **Shape:** the template's population is provisioned, changed, partly deprovisioned and imported again, and every step is timed.
- **Sizing:** the run first checks the template fits in the tenant's object limit with a tenth free.
- **Cleanup:** the CI app purges the run's users afterwards. It was granted `User.DeleteRestore.All` and `Organization.Read.All` for this.
- **The tenant:**
  - Its limit is 300,000 objects, after `tetronjim.tetron.io` was verified. A subdomain of a domain verified in another tenant can be verified with a TXT record of its own.
  - Measured: a purged user still counts for a quarter for 30 days.
  - Groups cannot be purged with an application permission, so runs keep groups to the template's few hundred.
- **Running it:** on request only, from `entra-connector.yml`.

**Part 2: Scenario 040, against a stand-in Microsoft Graph service, at every template up to Scale1m.** Implemented. It measures JIM reading a large tenant.
- **Reading, not writing (changed 2026-11-24):** the Connector writes no faster than Graph's 20 writes a second per application whatever answers it, so provisioning a million users would take days against any tenant. The stand-in is seeded in process with Scenario 039's population, and the scenario measures Full Import, Delta Import and their synchronisations, the shape a customer connecting an existing large tenant meets. Writing at scale stays Scenario 039's, against the real tenant.
- **How JIM reaches it:** the integration network resolves `login.microsoftonline.com` and `graph.microsoft.com` to the stand-in, whose certificate JIM's certificate store trusts, so JIM runs unchanged.
- **One implementation:** the stand-in (`test/JIM.TestGraphService`) serves `MockGraphTenant`, the unit tests' simulated tenant, indexed for a million objects, as the SCIM test provider shares `MockScimProvider` with the unit suite.
- **Answering late, on purpose (#3220, added 2026-12-16):** Scenarios 036 to 038 meet a Graph that answers late only when the tenant happens to, so they show that JIM copes and cannot show it every time. The stand-in can now be told to lag (`/_stand-in/lag`: a changed object reads as it was, a created object is in no list, a group's members read as they were or are not found), to catch up and to fall behind again. What JIM does then is proven in process, by workflow tests that run the Connector itself against the same tenant through JIM's import, synchronisation and export (`EntraIdAnswersLateWorkflowTests`): a held export through the synchronisation and export that follow, for an attribute, a membership and a created object; the Connector reading an object and a group's members again, and asking again for a new group's members answered 404; and the window passing. No scenario uses the controls yet. The tests found one gap: a change held for settling was judged again only by an import that read its object afresh, so a Full Import answered with the same earlier value (which it skipped as unchanged) and a Delta Import that was not told of the object never reported it once the window had passed. It is closed (#3224): every import now judges every change it holds, a Delta Import reads each such object by its id, and the same tests prove it for an attribute, a membership, a created object and a new group's members. Decided on 2026-12-19: the hold ends when a change is confirmed. A later import that reads a confirmed value as it was before is drift, and a rule that enforces state writes the same value once more. That is a documented limit (Troubleshooting Exports, Export Pending), not extended, since a longer hold would hide a real change made in the tenant just after confirmation. `EntraIdAnswersLateWorkflowTests` proves the behaviour, and Scenario 036 records such a re-write in its step detail without failing; it still fails a held change that is sent again.

## Success Criteria

- Scenarios 036 and 037 pass three nights running in the AD lab, and their failures name the step and the Graph response.
- Scenario 038 passes three nights running as `jim-entra-hybrid`, each reading the switch and the takeover by Delta Imports alone.
- No run changes an object it did not create (the snapshot comparison).
- No run leaves objects behind for more than 24 hours.
- No credential is stored for the Connector app.

## Dependencies

- No new packages: the harness uses `Invoke-RestMethod` and the .NET base class library.
- For Scenario 038: a second tenant, and the Cloud Sync agent on the lab's domain controller.

## Risks and Mitigations

| Risk | Mitigation |
|---|---|
| Graph lag makes the scenarios flaky | Poll for visible state with timeouts; one bounded Delta retry, with the lag logged. A read that lags the change it was reported with is the Connector's to handle, and it does (Phase 4) |
| A run corrupts the shared tenant | Per-run prefix; snapshot comparison of everything else; cleanup and a leftover sweep |
| A Graph or tenant outage fails the lab | Its own status, outside the suite, as Scenario 035 does |
| Throttling | The Connector's write pacing; the scenarios stay small |
| The tenant drifts (a permission removed by hand) | The per-run repair fails loudly and says what drifted |
