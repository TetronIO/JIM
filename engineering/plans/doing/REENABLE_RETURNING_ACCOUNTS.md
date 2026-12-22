# Re-enabling a Returning Person's Account

- **Status:** Doing
- **Issue:** [#3356](https://github.com/TetronIO/JIM/issues/3356)
- **Created:** 2026-12-22

## Overview

When JIM disabled an account through an export Synchronisation Rule's **Disable** Deprovisioning Action (#2085) and an export rule covers that person's account again, JIM re-enables it, by undoing what its Connector did to disable it. A checkbox on the export rule, **Re-enable when the person returns**, controls it.

## Business value

Today a returning person gets their account back only where the rule's Attribute Flows set its enabled state. On 389 Directory Server, OpenLDAP and any directory using the LDAP Disable Attribute override (#3355), an administrator must flow or clear the lock attribute, or unlock the account by hand.

## Current state

- A Disable is a Pending Export of its own change type. Once the Connector succeeds, the Pending Export is removed and the account disconnected (`ExportExecutionServer.CompleteDisablesAsync`). Nothing records that JIM disabled the account.
- An account whose join an import rule made, and still has in scope, keeps its join after the Disable (#3170).
- A returning person's account is staged as an ordinary Update, or not at all when no attribute value differs.

## Design

1. **Trigger: covered again, not rejoined.** The issue speaks of a rejoin, which misses the kept join. The trigger is an export rule covering an account that carries the mark, which takes in all three cases:

   | How the account was disabled | Join afterwards | On return |
   |---|---|---|
   | Metaverse Object deleted | Broken when the disable is queued | Rejoined |
   | Left export scope; an export rule made the join | Broken when the disable succeeds | Rejoined |
   | Left export scope; an import rule made the join and still has the account in scope | Kept | Back in scope, no rejoin |

2. **The mark.** `ConnectedSystemObject.DisabledByJimAt` (nullable timestamp), set when a Disable succeeds, in the same step that completes it. It survives disconnection. It is cleared when JIM re-enables the account, when an export writes the account's enabled state (`SetsAccountEnabledState`), and when an import shows the account enabled, so an account an administrator re-enabled and later disabled by hand is never touched.
3. **The rule setting.** `SyncRule.ReEnableOnReturn`, applying only to an export rule whose Deprovisioning Action is Disable. True for a new rule. The migration sets it false on every existing rule: v1.1.0 documents that such an account stays disabled, and an upgrade must not start switching leavers' accounts back on, with their old password and memberships.
4. **Staging.** The re-enable is a flag on the account's Update Pending Export, `ReEnablesAccount`, not a change type of its own: an account has at most one Pending Export, and the returning person's attribute changes must travel with it. An Update carrying the flag is staged even with no attribute changes, and every place that drops or withdraws an empty Update must keep one that carries it. A person who leaves again first has the Update replaced by the Disable, as now.
5. **An Attribute Flow wins.** Where an enabled mapping of a rule covering the account writes the attribute the Connector disables through, the flag is not set: the flow decides.
6. **Connectors undo their own disable**, read from the same method that disables, so the two cannot differ:
   - Active Directory, Samba AD: clear the `userAccountControl` ACCOUNTDISABLE bit, keeping the rest.
   - 389 Directory Server, OpenLDAP: remove `nsAccountLock`, `pwdAccountLockedTime`. An attribute already absent is success.
   - LDAP override: write **Enable Value**, a new optional setting, or remove the attribute when it is empty. An Enable Value without a Disable Attribute is refused on save.
   - Microsoft Entra ID: `accountEnabled: true`.
7. **Reporting.** The execution item and the previews say the account is re-enabled. Export previews show it beside the attribute changes.

## Known limit

If JIM disables an account and an administrator then decides it must stay disabled, nothing in the target system distinguishes that from JIM's own disable, so the account is re-enabled when the person returns. The documentation says so. Clearing a Connector Space removes the mark with the object, so its accounts stay disabled.

## Phases

1. Model, migration and the pure engine decision, with unit tests.
2. Setting and clearing the mark; staging the flag; workflow and real-PostgreSQL tests, the kept-join case among them.
3. Connectors: LDAP (with Enable Value) and Entra ID.
4. Previews and reporting.
5. Portal, REST and PowerShell; configuration snapshot and change history; documentation and changelog.
6. Integration: Scenario 004's rehire asserts the re-enable on Samba AD and OpenLDAP; Scenario 036 on Entra ID.

## Success criteria

- Each row of the table above ends with the account enabled when the setting is on, and disabled when it is off.
- An account with no mark is never re-enabled.
- An upgraded rule behaves as it did before until an administrator ticks the setting.
- A mapping that sets the enabled state decides it, whatever the setting.

## Risks and mitigations

| Risk | Mitigation |
|---|---|
| An empty Update is dropped by one of several paths and the re-enable is lost silently | Audit every check for an Update with no attribute changes; a workflow test with no attribute difference |
| The flag or mark is missed by a raw SQL or bulk writer | Real-PostgreSQL persistence tests, and the writer completeness tests |
| Active Directory refuses to enable an account with no password | The refusal is reported on the export and retried, as an Attribute Flow's is; the owed-password hold (#2158) applies to it too |
