---
title: Re-enabling accounts
description: "When JIM re-enables an account it disabled for a leaver who has returned, how to turn it on for an existing rule, and what to check by hand."
type: object
audience: administrator
---

# Re-enabling accounts

An export rule set to **Disable** has a **Re-enable when the person returns** setting. With it on, JIM re-enables an account it disabled once the rule covers the person again, whether the account is rejoined or was never disconnected. The re-enable goes out with the person's other changes on the next export run.

```jim-diagram
archetype: decision
title: Whether JIM re-enables a returning person's account
desc: 'When an export rule covers a person again, JIM first asks whether it was JIM that disabled their account. If not, the account is left alone. If an Attribute Flow sets the account''s enabled state, the flow decides. Otherwise the rule''s Re-enable when the person returns setting decides: on, the next export run re-enables the account; off, it stays disabled.'
start: {label: Rule covers the person again}
questions:
- {id: jim, label: 'Did JIM disable the account?'}
- {id: flow, label: 'Does a flow set the enabled state?'}
- {id: setting, label: Re-enable when the person returns}
outcomes:
- {id: alone, label: Left alone}
- {id: flowdecides, label: The flow decides}
- {id: stays, label: Stays disabled}
- {id: enabled, label: Re-enabled, sub: on the next export run, good: true}
answers:
- {from: jim, to: alone, label: 'no'}
- {from: jim, to: flow, label: 'yes'}
- {from: flow, to: flowdecides, label: 'yes'}
- {from: flow, to: setting, label: 'no'}
- {from: setting, to: stays, label: 'off'}
- {from: setting, to: enabled, label: 'on'}
```

- **It is on for a new rule, and off for a rule that existed before the setting did.** Review those rules after upgrading. A returning person's account comes back with its old password and any group memberships it still has.
- **Only accounts JIM disabled are re-enabled.** One an administrator disabled is left alone, as is one JIM disabled before the upgrade that added the setting. When an import shows an account going from disabled to enabled, JIM forgets that it disabled it, so disabling it by hand afterwards stands.
- **An Attribute Flow that sets the enabled state decides instead**, whichever covering rule it belongs to: `userAccountControl` on Active Directory, `accountEnabled` on Microsoft Entra ID, or the Disable Attribute.
- **Turning it on also covers people who have already returned** and whose accounts JIM disabled, when they are next synchronised.

JIM cannot tell these cases apart, so check them by hand:

- An administrator decides that an account JIM disabled must stay disabled. JIM re-enables it if the person returns. Turn the setting off, or flow the enabled state.
- An account was enabled between two imports, so JIM never read it as disabled. JIM still counts it as one it disabled.
- The [Connector Space](connector-space.md) was cleared. JIM's note that it disabled an account is deleted with it, so those accounts stay disabled when the person returns.
